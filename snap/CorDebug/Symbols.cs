// Symbols and metadata for the ICorDebug engine, read with System.Reflection.Metadata (part of the BCL):
//   * portable PDB: file:line -> (method token, IL offset), IL offset -> file:line, local variable names
//   * metadata: type names, fields, properties (with the auto-property rule), enum constants

using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Snap.CorDebug;

sealed class FieldDesc(string name, uint token, bool isStatic, bool isPublic, object? constant)
{
    public string Name = name; public uint Token = token; public bool IsStatic = isStatic; public bool IsPublic = isPublic;
    public object? Constant = constant; // enum members
}

sealed class PropDesc(string name, bool isPublic, bool isStatic, FieldDesc? backing, bool isAuto)
{
    public string Name = name; public bool IsPublic = isPublic; public bool IsStatic = isStatic;
    public FieldDesc? Backing = backing; public bool IsAuto = isAuto;
}

sealed class TypeDesc
{
    public required string FullName;       // "Shop.Outer.Inner", "System.Collections.Generic.List`1"
    public required string DisplayName;    // without generic arity: "System.Collections.Generic.List"
    public required string Namespace;
    public bool IsEnum, IsFramework;
    public List<FieldDesc> Fields = [];
    public List<PropDesc> Props = [];
    public FieldDesc? Field(string name) => Fields.FirstOrDefault(f => f.Name == name);
    public FieldDesc? FirstField(params string[] names) => names.Select(Field).FirstOrDefault(f => f != null);
}

sealed class ModuleSymbols : IDisposable
{
    public readonly string Path;
    readonly PEReader _pe;
    public readonly MetadataReader Md;
    readonly MetadataReaderProvider? _pdbProvider;
    public readonly MetadataReader? Pdb;
    public readonly bool IsFramework;
    public readonly bool HasWindowsPdb;
    readonly ConcurrentDictionary<uint, TypeDesc> _types = new();

    ModuleSymbols(string path, bool isFramework)
    {
        Path = path;
        IsFramework = isFramework;
        _pe = new PEReader(File.OpenRead(path));
        Md = _pe.GetMetadataReader();
        try
        {
            if (_pe.TryOpenAssociatedPortablePdb(path, p => File.Exists(p) ? File.OpenRead(p) : null, out _pdbProvider, out _))
                Pdb = _pdbProvider?.GetMetadataReader();
        }
        catch (BadImageFormatException) { HasWindowsPdb = true; } // Windows (native) PDB: not supported
        if (Pdb == null && !HasWindowsPdb && File.Exists(System.IO.Path.ChangeExtension(path, ".pdb")))
            HasWindowsPdb = true; // a .pdb that is not portable
    }

    static readonly ConcurrentDictionary<string, ModuleSymbols?> Cache = new(StringComparer.Ordinal);

    public static ModuleSymbols? Get(string path) => Cache.GetOrAdd(path, p =>
    {
        try
        {
            if (!File.Exists(p)) return null;
            var dir = System.IO.Path.GetDirectoryName(p) ?? "";
            bool fw = dir.Contains("Microsoft.NETCore.App") || dir.Contains("Microsoft.AspNetCore.App")
                      || dir.Contains(System.IO.Path.Combine("Microsoft.NET", "Framework")) || dir.Contains("GAC_");
            return new ModuleSymbols(p, fw);
        }
        catch { return null; }
    });

    public void Dispose() { _pdbProvider?.Dispose(); _pe.Dispose(); }

    // ---- PDB ----

    static bool SameFile(string pdbPath, string wanted)
    {
        var a = pdbPath.Replace('\\', '/');
        var b = wanted.Replace('\\', '/');
        if (b.Contains('/')) return a.EndsWith(b, StringComparison.OrdinalIgnoreCase);
        return string.Equals(System.IO.Path.GetFileName(a), b, StringComparison.OrdinalIgnoreCase);
    }

    // Finds the first sequence point at or after `line` in a document whose path ends with `file`.
    public (uint MethodToken, uint ILOffset, int Line)? FindBreakpoint(string file, int line)
    {
        if (Pdb == null) return null;
        (uint, uint, int)? best = null;
        foreach (var h in Pdb.MethodDebugInformation)
        {
            var mdi = Pdb.GetMethodDebugInformation(h);
            if (mdi.SequencePointsBlob.IsNil) continue;
            foreach (var sp in mdi.GetSequencePoints())
            {
                if (sp.IsHidden || sp.StartLine < line) continue;
                var doc = Pdb.GetDocument(sp.Document);
                if (!SameFile(Pdb.GetString(doc.Name), file)) continue;
                var token = (uint)MetadataTokens.GetToken(h.ToDefinitionHandle());
                if (best == null || sp.StartLine < best.Value.Item3 || (sp.StartLine == best.Value.Item3 && (uint)sp.Offset < best.Value.Item2))
                    best = (token, (uint)sp.Offset, sp.StartLine);
            }
        }
        return best;
    }

    public (string File, int Line)? SourceAt(uint methodToken, uint ilOffset)
    {
        if (Pdb == null) return null;
        var h = MetadataTokens.MethodDebugInformationHandle((int)(methodToken & 0x00FFFFFF));
        MethodDebugInformation mdi;
        try { mdi = Pdb.GetMethodDebugInformation(h); } catch { return null; }
        if (mdi.SequencePointsBlob.IsNil) return null;
        SequencePoint? last = null;
        foreach (var sp in mdi.GetSequencePoints())
        {
            if (sp.IsHidden) continue;
            if (sp.Offset > ilOffset) break;
            last = sp;
        }
        if (last == null) return null;
        return (Pdb.GetString(Pdb.GetDocument(last.Value.Document).Name), last.Value.StartLine);
    }

    public Dictionary<int, string> LocalNames(uint methodToken, uint ilOffset)
    {
        var names = new Dictionary<int, string>();
        if (Pdb == null) return names;
        var mh = MetadataTokens.MethodDefinitionHandle((int)(methodToken & 0x00FFFFFF));
        foreach (var sh in Pdb.GetLocalScopes(mh))
        {
            var scope = Pdb.GetLocalScope(sh);
            if (ilOffset < scope.StartOffset || ilOffset >= scope.EndOffset) continue;
            foreach (var vh in scope.GetLocalVariables())
            {
                var v = Pdb.GetLocalVariable(vh);
                if ((v.Attributes & LocalVariableAttributes.DebuggerHidden) != 0) continue;
                names[v.Index] = Pdb.GetString(v.Name);
            }
        }
        return names;
    }

    static readonly Guid StateMachineHoistedLocalScopesKind = new("6DA9A61E-F8C7-4874-BE62-68BC5630DF71");

    // For an async/iterator MoveNext: IL range in which each hoisted local (field <x>5__N, index N-1) is in scope.
    public List<(uint Start, uint Length)> HoistedScopes(uint moveNextToken)
    {
        var list = new List<(uint, uint)>();
        if (Pdb == null) return list;
        var mh = MetadataTokens.MethodDefinitionHandle((int)(moveNextToken & 0x00FFFFFF));
        foreach (var ch in Pdb.GetCustomDebugInformation(mh))
        {
            var cdi = Pdb.GetCustomDebugInformation(ch);
            if (Pdb.GetGuid(cdi.Kind) != StateMachineHoistedLocalScopesKind) continue;
            var r = Pdb.GetBlobReader(cdi.Value);
            while (r.RemainingBytes >= 8) list.Add((r.ReadUInt32(), r.ReadUInt32()));
        }
        return list;
    }

    // ---- metadata ----

    public (string Name, bool IsStatic, List<string> Params) Method(uint token)
    {
        var mh = MetadataTokens.MethodDefinitionHandle((int)(token & 0x00FFFFFF));
        var m = Md.GetMethodDefinition(mh);
        var type = TypeName(m.GetDeclaringType());
        var ps = new List<string>();
        foreach (var ph in m.GetParameters())
        {
            var p = Md.GetParameter(ph);
            if (p.SequenceNumber == 0) continue; // return value
            while (ps.Count < p.SequenceNumber - 1) ps.Add($"arg{ps.Count}");
            ps.Add(Md.GetString(p.Name));
        }
        int count = m.DecodeSignature(new ArityProvider(), null).ParameterTypes.Length;
        while (ps.Count < count) ps.Add($"arg{ps.Count}");
        return (Pretty(type, Md.GetString(m.Name), IsIterator(m.GetDeclaringType())), (m.Attributes & MethodAttributes.Static) != 0, ps);
    }

    bool IsIterator(TypeDefinitionHandle th)
    {
        foreach (var ih in Md.GetTypeDefinition(th).GetInterfaceImplementations())
        {
            var i = Md.GetInterfaceImplementation(ih).Interface;
            string? name = i.Kind switch
            {
                HandleKind.TypeReference => Md.GetString(Md.GetTypeReference((TypeReferenceHandle)i).Name),
                HandleKind.TypeDefinition => Md.GetString(Md.GetTypeDefinition((TypeDefinitionHandle)i).Name),
                _ => null,
            };
            if (name is "IEnumerator" or "IAsyncEnumerator`1") return name == "IEnumerator";
        }
        return false;
    }

    // Compiler-generated names -> what the source says:
    //   Ns.Service.<LoadAsync>d__3.MoveNext()            -> Ns.Service.LoadAsync() [async]
    //   Ns.Program.<>c__DisplayClass0_0.<Main>b__0()     -> Ns.Program.Main.lambda()
    //   Ns.Program.<>c.<Main>b__1_0()                    -> Ns.Program.Main.lambda()
    //   Ns.Program.<Main>()  (async Main entry stub)      -> Ns.Program.Main() [entry]
    static string Pretty(string type, string method, bool iterator = false)
    {
        // "<LoadAsync>d__3" -> "LoadAsync";  "<<Main>$>b__0_0" -> "Main" (top-level statements' Main is "<Main>$")
        static string? Inner(string n)
        {
            if (!n.StartsWith('<')) return null;
            int depth = 0;
            for (int i = 0; i < n.Length; i++)
            {
                if (n[i] == '<') depth++;
                else if (n[i] == '>' && --depth == 0)
                {
                    var inner = n[1..i];
                    if (inner.StartsWith('<') && inner.EndsWith(">$")) inner = inner[1..^2];
                    return inner.Length > 0 ? inner : null;
                }
            }
            return null;
        }
        var lastDot = type.LastIndexOf('.');
        var outer = lastDot > 0 ? type[..lastDot] : "";
        var last = lastDot > 0 ? type[(lastDot + 1)..] : type;
        if (method == "MoveNext" && Inner(last) is string sm && last.Contains(">d__"))
            return $"{outer}.{sm}() [{(iterator ? "iterator" : "async")}]";
        if (Inner(method) is string lambdaOwner && method.Contains(">b__"))
        {
            var owner = last.StartsWith("<>c") ? outer : type;
            return $"{owner}.{lambdaOwner}.lambda()";
        }
        if (Inner(method) is string stub && method == $"<{stub}>") return $"{type}.{stub}() [entry]";
        return $"{type}.{method}()";
    }

    string TypeName(TypeDefinitionHandle th)
    {
        var t = Md.GetTypeDefinition(th);
        var name = StripArity(Md.GetString(t.Name));
        var outer = t.GetDeclaringType();
        if (!outer.IsNil) return TypeName(outer) + "." + name;
        var ns = Md.GetString(t.Namespace);
        return ns.Length > 0 ? ns + "." + name : name;
    }

    static string StripArity(string n) { var i = n.IndexOf('`'); return i >= 0 ? n[..i] : n; }

    public TypeDesc Type(uint typeDefToken) => _types.GetOrAdd(typeDefToken, BuildType);

    TypeDesc BuildType(uint token)
    {
        var th = MetadataTokens.TypeDefinitionHandle((int)(token & 0x00FFFFFF));
        var t = Md.GetTypeDefinition(th);
        string rawName = Md.GetString(t.Name), ns = Md.GetString(t.Namespace);
        string full = rawName;
        for (var outer = t.GetDeclaringType(); !outer.IsNil; outer = Md.GetTypeDefinition(outer).GetDeclaringType())
        {
            var o = Md.GetTypeDefinition(outer);
            full = Md.GetString(o.Name) + "." + full;
            ns = Md.GetString(o.Namespace);
        }
        if (ns.Length > 0) full = ns + "." + full;

        var desc = new TypeDesc
        {
            FullName = full,
            DisplayName = TypeName(th),
            Namespace = ns,
            IsFramework = IsFramework || ns.StartsWith("System") || ns.StartsWith("Microsoft"),
            IsEnum = BaseTypeName(t) == "System.Enum",
        };
        foreach (var fh in t.GetFields())
        {
            var f = Md.GetFieldDefinition(fh);
            var attrs = f.Attributes;
            object? constant = null;
            if ((attrs & FieldAttributes.HasDefault) != 0)
                try { constant = ReadConstant(f.GetDefaultValue()); } catch { }
            desc.Fields.Add(new FieldDesc(Md.GetString(f.Name), (uint)MetadataTokens.GetToken(fh),
                (attrs & FieldAttributes.Static) != 0, (attrs & FieldAttributes.FieldAccessMask) == FieldAttributes.Public, constant));
        }
        foreach (var ph in t.GetProperties())
        {
            var p = Md.GetPropertyDefinition(ph);
            var getter = p.GetAccessors().Getter;
            if (getter.IsNil) continue;
            var g = Md.GetMethodDefinition(getter);
            if (g.GetParameters().Count > 0 && HasIndexParameters(g)) continue; // indexers
            var name = Md.GetString(p.Name);
            var backing = desc.Field($"<{name}>k__BackingField");
            bool generated = HasAttribute(g.GetCustomAttributes(), "System.Runtime.CompilerServices", "CompilerGeneratedAttribute");
            desc.Props.Add(new PropDesc(name,
                (g.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public,
                (g.Attributes & MethodAttributes.Static) != 0,
                backing, backing != null && generated));
        }
        return desc;
    }

    bool HasIndexParameters(MethodDefinition g)
    {
        foreach (var ph in g.GetParameters()) if (Md.GetParameter(ph).SequenceNumber > 0) return true;
        return false;
    }

    string? BaseTypeName(TypeDefinition t)
    {
        var b = t.BaseType;
        if (b.IsNil) return null;
        return b.Kind switch
        {
            HandleKind.TypeReference => QualifiedName(Md.GetTypeReference((TypeReferenceHandle)b)),
            HandleKind.TypeDefinition => TypeName((TypeDefinitionHandle)b),
            _ => null,
        };
    }

    string QualifiedName(TypeReference r)
    {
        var ns = Md.GetString(r.Namespace);
        var n = Md.GetString(r.Name);
        return ns.Length > 0 ? ns + "." + n : n;
    }

    bool HasAttribute(CustomAttributeHandleCollection attrs, string ns, string name)
    {
        foreach (var ah in attrs)
        {
            var a = Md.GetCustomAttribute(ah);
            EntityHandle typeHandle = default;
            if (a.Constructor.Kind == HandleKind.MemberReference) typeHandle = Md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent;
            else if (a.Constructor.Kind == HandleKind.MethodDefinition) typeHandle = Md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor).GetDeclaringType();
            if (typeHandle.Kind == HandleKind.TypeReference)
            {
                var r = Md.GetTypeReference((TypeReferenceHandle)typeHandle);
                if (Md.StringComparer.Equals(r.Name, name) && Md.StringComparer.Equals(r.Namespace, ns)) return true;
            }
            else if (typeHandle.Kind == HandleKind.TypeDefinition)
            {
                var d = Md.GetTypeDefinition((TypeDefinitionHandle)typeHandle);
                if (Md.StringComparer.Equals(d.Name, name) && Md.StringComparer.Equals(d.Namespace, ns)) return true;
            }
        }
        return false;
    }

    object? ReadConstant(ConstantHandle ch)
    {
        var c = Md.GetConstant(ch);
        var r = Md.GetBlobReader(c.Value);
        return c.TypeCode switch
        {
            ConstantTypeCode.Boolean => r.ReadBoolean(),
            ConstantTypeCode.Char => r.ReadChar(),
            ConstantTypeCode.SByte => (long)r.ReadSByte(),
            ConstantTypeCode.Byte => (long)r.ReadByte(),
            ConstantTypeCode.Int16 => (long)r.ReadInt16(),
            ConstantTypeCode.UInt16 => (long)r.ReadUInt16(),
            ConstantTypeCode.Int32 => (long)r.ReadInt32(),
            ConstantTypeCode.UInt32 => (long)r.ReadUInt32(),
            ConstantTypeCode.Int64 => r.ReadInt64(),
            ConstantTypeCode.UInt64 => (long)r.ReadUInt64(),
            _ => null,
        };
    }

    // Only used to count a method's parameters.
    sealed class ArityProvider : ISignatureTypeProvider<int, object?>
    {
        public int GetArrayType(int e, ArrayShape s) => 0; public int GetByReferenceType(int e) => 0;
        public int GetFunctionPointerType(MethodSignature<int> s) => 0; public int GetGenericInstantiation(int g, System.Collections.Immutable.ImmutableArray<int> a) => 0;
        public int GetGenericMethodParameter(object? c, int i) => 0; public int GetGenericTypeParameter(object? c, int i) => 0;
        public int GetModifiedType(int m, int u, bool r) => 0; public int GetPinnedType(int e) => 0; public int GetPointerType(int e) => 0;
        public int GetPrimitiveType(PrimitiveTypeCode t) => 0; public int GetSZArrayType(int e) => 0;
        public int GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => 0;
        public int GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => 0;
        public int GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k) => 0;
    }
}
