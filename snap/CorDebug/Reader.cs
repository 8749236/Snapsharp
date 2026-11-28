// Turns ICorDebug values into compact JSON without running any code in the debuggee.
// Same output format and budget rules as the netcoredbg engine (see Capturer in Program.cs).

using System.Globalization;
using System.Text.Json.Nodes;

namespace Snap.CorDebug;

sealed unsafe class ValueReader(Settings s)
{
    sealed class Budget(int limit) { public int Used; public bool Exhausted => Used >= limit; }

    enum Kind { Object, Array, List, Dictionary, HashSet }

    record Work(JsonNode Container, ICorDebugValue Value, ICorDebugType? Type, Kind Kind, int Depth);

    // A value after following references and unboxing.
    sealed class Resolved
    {
        public JsonNode? Leaf;          // set for null / primitives / strings / errors
        public bool IsLeaf;
        public ICorDebugValue? Value;   // object or array value
        public ICorDebugType? Type;
        public int ElementType;
    }

    // ------------------------------------------------------------------ public entry points

    public JsonNode? Capture(ICorDebugValue v, string path, FrameInfo? frame)
    {
        var budget = new Budget(s.Budget);
        var queue = new Queue<Work>();
        var root = MakeValue(v, 0, budget, queue);
        while (queue.Count > 0)
        {
            var w = queue.Dequeue();
            if (budget.Exhausted) { MarkTruncated(w.Container, "budget"); continue; }
            if (w.Depth >= s.Depth) { MarkTruncated(w.Container, "depth"); continue; }
            try { Expand(w, budget, queue); }
            catch (Exception e) { if (w.Container is JsonObject o) o["$error"] = e.Message; }
        }
        if (root != null) CollapsePlaceholders(root);
        return root;
    }

    public (string Type, string Message) ExceptionSummary(ICorDebugValue ex)
    {
        var r = Resolve(ex);
        var type = r.Type != null ? TypeName(r.Type) : "?";
        string message = "";
        if (r.Value is ICorDebugObjectValue o && r.Type != null
            && FieldInChain(o, r.Type, "_message") is ICorDebugValue m && Resolve(m).Leaf is JsonValue jv && jv.TryGetValue<string>(out var str))
            message = str;
        return (type, message);
    }

    public string? ThreadName(ICorDebugThread t)
    {
        try
        {
            if (!HR.Ok(t.GetObject(out var v)) || v == null) return null;
            var r = Resolve(v);
            if (r.Value is ICorDebugObjectValue o && r.Type != null && FieldInChain(o, r.Type, "_name", "m_Name") is ICorDebugValue n)
                return Resolve(n).Leaf?.GetValue<string>();
        }
        catch { }
        return null;
    }

    // Watch expressions: a member path like  order.Items[0].Sku  or  map["key"].  Fields (any visibility) and
    // auto-properties only: this engine never runs getters.
    public JsonNode? Watch(string expr, FrameInfo frame, JsonNode? exception)
    {
        var tokens = ParsePath(expr);
        if (tokens == null) return "<error: only member paths like a.b[0].c are supported>";
        var root = tokens[0];
        var vars = CorUtil.FrameVariables(frame);
        var cur = vars.FirstOrDefault(x => x.Name == root).Value;
        if (cur == null) return $"<error: no variable '{root}' in the top frame>";
        foreach (var tok in tokens.Skip(1))
        {
            var r = Resolve(cur);
            if (r.IsLeaf) return $"<error: '{tok}' applied to a value without members>";
            ICorDebugValue? next = null;
            if (tok.StartsWith('['))
            {
                var inner = tok[1..^1];
                next = Index(r, inner);
                if (next == null) return $"<error: index {inner} not found>";
            }
            else
            {
                if (r.Value is not ICorDebugObjectValue o || r.Type == null) return $"<error: '{tok}' applied to a non-object>";
                next = FieldInChain(o, r.Type, tok, $"<{tok}>k__BackingField");
                if (next == null)
                    return IsComputedProperty(r.Type, tok)
                        ? $"<error: '{tok}' is a computed property; the cordebug engine never runs getters>"
                        : $"<error: no field or auto-property '{tok}'>";
            }
            cur = next;
        }
        return Capture(cur, expr, frame);
    }

    // Fields of a compiler-generated object (async state machine / closure display class), for flattening into locals.
    public List<(string Field, ICorDebugValue Value)> GeneratedFields(ICorDebugValue v)
    {
        var list = new List<(string, ICorDebugValue)>();
        var r = Resolve(v);
        if (r.Value is not ICorDebugObjectValue o || DescOf(r.Type) is not var (desc, cls)) return list;
        foreach (var f in desc.Fields)
            if (!f.IsStatic && HR.Ok(o.GetFieldValue(cls, f.Token, out var fv)) && fv != null) list.Add((f.Name, fv));
        return list;
    }

    public string? TypeFullName(ICorDebugValue v) => DescOf(Resolve(v).Type)?.Desc.FullName;

    public ICorDebugHandleValue? CreateWeakHandle(ICorDebugValue v)
    {
        const int HANDLE_WEAK_TRACK_RESURRECTION = 2;
        var r = Resolve(v);
        return r.Value is ICorDebugHeapValue2 h && HR.Ok(h.CreateHandle(HANDLE_WEAK_TRACK_RESURRECTION, out var handle)) ? handle : null;
    }

    public ulong ObjectAddress(ICorDebugValue v)
    {
        var r = Resolve(v);
        return r.Value != null && HR.Ok(r.Value.GetAddress(out var a)) ? a : 0;
    }

    // ------------------------------------------------------------------ resolution

    Resolved Resolve(ICorDebugValue v)
    {
        var r = new Resolved();
        try
        {
            for (int guard = 0; guard < 8; guard++)
            {
                v.GetType(out var et);
                if (v is ICorDebugReferenceValue rv && et is not (CorElementType.ValueType))
                {
                    rv.IsNull(out var isNull);
                    if (isNull != 0) { r.IsLeaf = true; r.Leaf = null; return r; }
                    if (!HR.Ok(rv.Dereference(out var d)) || d == null) { r.IsLeaf = true; r.Leaf = "<error: cannot dereference>"; return r; }
                    v = d;
                    continue;
                }
                if (v is ICorDebugBoxValue box && HR.Ok(box.GetObject(out var unboxed)) && unboxed != null) { v = unboxed; continue; }
                break;
            }
            v.GetType(out var elementType);
            r.ElementType = elementType;
            if (v is ICorDebugValue2 v2 && HR.Ok(v2.GetExactType(out var t))) r.Type = t;
            if (IsPrimitive(elementType) && v is ICorDebugGenericValue g) { r.IsLeaf = true; r.Leaf = ReadPrimitive(g, elementType); return r; }
            if (v is ICorDebugStringValue sv) { r.IsLeaf = true; r.Leaf = Util.Truncate(ReadString(sv), s.MaxString); return r; }
            r.Value = v;
        }
        catch (Exception e) { r.IsLeaf = true; r.Leaf = $"<error: {e.Message}>"; }
        return r;
    }

    static bool IsPrimitive(int et) => et is >= CorElementType.Boolean and <= CorElementType.R8 or CorElementType.I or CorElementType.U;

    static JsonNode? ReadPrimitive(ICorDebugGenericValue g, int et)
    {
        g.GetSize(out var size);
        var buf = stackalloc byte[16];
        if (size > 16 || !HR.Ok(g.GetValue((IntPtr)buf))) return "<error>";
        return et switch
        {
            CorElementType.Boolean => JsonValue.Create(*buf != 0),
            CorElementType.Char => JsonValue.Create(((char)*(ushort*)buf).ToString()),
            CorElementType.I1 => JsonValue.Create((long)*(sbyte*)buf),
            CorElementType.U1 => JsonValue.Create((long)*buf),
            CorElementType.I2 => JsonValue.Create((long)*(short*)buf),
            CorElementType.U2 => JsonValue.Create((long)*(ushort*)buf),
            CorElementType.I4 => JsonValue.Create((long)*(int*)buf),
            CorElementType.U4 => JsonValue.Create((long)*(uint*)buf),
            CorElementType.I8 => JsonValue.Create(*(long*)buf),
            CorElementType.U8 => JsonValue.Create(*(ulong*)buf),
            CorElementType.R4 => Num(*(float*)buf),
            CorElementType.R8 => Num(*(double*)buf),
            CorElementType.I => JsonValue.Create(size == 8 ? *(long*)buf : *(int*)buf),
            CorElementType.U => JsonValue.Create(size == 8 ? *(ulong*)buf : *(uint*)buf),
            _ => "<?>",
        };
    }

    static JsonNode Num(double d) =>
        double.IsNaN(d) ? "NaN" : double.IsPositiveInfinity(d) ? "Infinity" : double.IsNegativeInfinity(d) ? "-Infinity" : JsonValue.Create(d);

    static string ReadString(ICorDebugStringValue sv)
    {
        sv.GetLength(out var len);
        if (len == 0) return "";
        var buf = new char[len + 1];
        fixed (char* p = buf) sv.GetString(len + 1, out len, (IntPtr)p);
        return new string(buf, 0, (int)Math.Min(len, (uint)buf.Length));
    }

    // ------------------------------------------------------------------ types

    static (TypeDesc Desc, ICorDebugClass Class)? DescOf(ICorDebugType? t)
    {
        if (t == null || !HR.Ok(t.GetClass(out var cls)) || cls == null) return null;
        if (!HR.Ok(cls.GetModule(out var m)) || m == null || !HR.Ok(cls.GetToken(out var token))) return null;
        var path = CorUtil.ModuleName(m);
        var syms = path != null ? ModuleSymbols.Get(path) : null;
        if (syms == null) return null;
        return (syms.Type(token), cls);
    }

    static List<ICorDebugType> TypeArgs(ICorDebugType t)
    {
        var list = new List<ICorDebugType>();
        if (HR.Ok(t.EnumerateTypeParameters(out var e)) && e != null)
            while (HR.Ok(e.Next(1, out var a, out var got)) && got == 1 && a != null) list.Add(a);
        return list;
    }

    public static string TypeName(ICorDebugType t)
    {
        t.GetType(out var et);
        switch (et)
        {
            case CorElementType.Boolean: return "bool";
            case CorElementType.Char: return "char";
            case CorElementType.I1: return "sbyte";
            case CorElementType.U1: return "byte";
            case CorElementType.I2: return "short";
            case CorElementType.U2: return "ushort";
            case CorElementType.I4: return "int";
            case CorElementType.U4: return "uint";
            case CorElementType.I8: return "long";
            case CorElementType.U8: return "ulong";
            case CorElementType.R4: return "float";
            case CorElementType.R8: return "double";
            case CorElementType.I: return "nint";
            case CorElementType.U: return "nuint";
            case CorElementType.String: return "string";
            case CorElementType.Object: return "object";
            case CorElementType.SzArray:
                return (HR.Ok(t.GetFirstTypeParameter(out var e1)) && e1 != null ? TypeName(e1) : "?") + "[]";
            case CorElementType.Array:
                t.GetRank(out var rank);
                return (HR.Ok(t.GetFirstTypeParameter(out var e2)) && e2 != null ? TypeName(e2) : "?") + "[" + new string(',', (int)Math.Max(0, rank - 1)) + "]";
        }
        var d = DescOf(t);
        if (d == null) return "?";
        var args = TypeArgs(t);
        if (args.Count == 0) return d.Value.Desc.DisplayName;
        var argNames = args.Select(TypeName).ToList();
        if (d.Value.Desc.FullName == "System.Nullable`1") return argNames[0] + "?";
        return $"{d.Value.Desc.DisplayName}<{string.Join(", ", argNames)}>";
    }

    // Finds a field by (any of several) names in the type or its base types.
    static ICorDebugValue? FieldInChain(ICorDebugObjectValue o, ICorDebugType t, params string[] names)
    {
        for (var cur = t; cur != null;)
        {
            var d = DescOf(cur);
            if (d == null) break;
            var f = d.Value.Desc.FirstField(names);
            if (f != null && !f.IsStatic && HR.Ok(o.GetFieldValue(d.Value.Class, f.Token, out var v)) && v != null) return v;
            if (!HR.Ok(cur.GetBase(out var b))) break;
            cur = b;
        }
        return null;
    }

    static bool IsComputedProperty(ICorDebugType t, string name)
    {
        for (var cur = t; cur != null;)
        {
            var d = DescOf(cur);
            if (d == null) return false;
            if (d.Value.Desc.Props.Any(p => p.Name == name)) return true;
            if (!HR.Ok(cur.GetBase(out var b))) return false;
            cur = b;
        }
        return false;
    }

    long? ReadLong(ICorDebugValue? v)
    {
        if (v == null) return null;
        var leaf = Resolve(v).Leaf as JsonValue;
        if (leaf == null) return null;
        if (leaf.TryGetValue<long>(out var l)) return l;
        if (leaf.TryGetValue<ulong>(out var u)) return (long)u;
        if (leaf.TryGetValue<bool>(out var b)) return b ? 1 : 0;
        return null;
    }

    // ------------------------------------------------------------------ values

    JsonNode? MakeValue(ICorDebugValue v, int depth, Budget budget, Queue<Work> queue)
    {
        var r = Resolve(v);
        if (r.IsLeaf)
        {
            budget.Used += r.Leaf?.ToJsonString().Length ?? 4;
            return r.Leaf;
        }
        if (r.Value is ICorDebugArrayValue)
        {
            var arr = new JsonArray();
            budget.Used += 12;
            queue.Enqueue(new Work(arr, r.Value, r.Type, Kind.Array, depth));
            return arr;
        }
        var d = DescOf(r.Type);
        if (r.Value is ICorDebugObjectValue o && d != null)
        {
            var leaf = WellKnown(o, r.Type!, d.Value.Desc, depth, budget, queue, out var handled);
            if (handled) { budget.Used += leaf?.ToJsonString().Length ?? 4; return leaf; }

            var kind = d.Value.Desc.FullName switch
            {
                "System.Collections.Generic.List`1" => Kind.List,
                "System.Collections.Generic.Dictionary`2" => Kind.Dictionary,
                "System.Collections.Generic.HashSet`1" => Kind.HashSet,
                _ => Kind.Object,
            };
            JsonNode container = kind is Kind.List or Kind.HashSet ? new JsonArray() : new JsonObject();
            var typeName = TypeName(r.Type!);
            if (kind == Kind.Object) ((JsonObject)container)["$type"] = typeName;
            budget.Used += typeName.Length + 12;
            queue.Enqueue(new Work(container, o, r.Type, kind, depth));
            return container;
        }
        budget.Used += 8;
        return r.Type != null ? $"{{{TypeName(r.Type)}}}" : "<unreadable>";
    }

    // DateTime, TimeSpan, Guid, DateTimeOffset, decimal, Nullable<T>, enums, boxed primitives.
    // Field names differ between .NET (Core) and .NET Framework, so both are tried.
    JsonNode? WellKnown(ICorDebugObjectValue o, ICorDebugType t, TypeDesc d, int depth, Budget budget, Queue<Work> queue, out bool handled)
    {
        handled = true;
        ICorDebugValue? F(params string[] names) => FieldInChain(o, t, names);
        try
        {
            switch (d.FullName)
            {
                case "System.DateTime":
                    if (ReadLong(F("_dateData", "dateData")) is long dd) return DecodeDateTime((ulong)dd).ToString("o");
                    break;
                case "System.TimeSpan":
                    if (ReadLong(F("_ticks")) is long ticks) return new TimeSpan(ticks).ToString("c");
                    break;
                case "System.Guid":
                    {
                        long? L(string n) => ReadLong(F(n));
                        if (L("_a") is long a && L("_b") is long b && L("_c") is long c)
                        {
                            byte B(string n) => (byte)(L(n) ?? 0);
                            return new Guid((int)a, (short)b, (short)c, B("_d"), B("_e"), B("_f"), B("_g"), B("_h"), B("_i"), B("_j"), B("_k")).ToString();
                        }
                        break;
                    }
                case "System.DateTimeOffset":
                    {
                        var inner = F("_dateTime", "m_dateTime");
                        var offset = ReadLong(F("_offsetMinutes", "m_offsetMinutes")) ?? 0;
                        if (inner != null && Resolve(inner).Value is ICorDebugObjectValue io && Resolve(inner).Type is ICorDebugType it
                            && ReadLong(FieldInChain(io, it, "_dateData", "dateData")) is long data)
                        {
                            var utc = (long)((ulong)data & 0x3FFFFFFFFFFFFFFF);
                            var off = TimeSpan.FromMinutes(offset);
                            return new DateTimeOffset(utc + off.Ticks, off).ToString("o");
                        }
                        break;
                    }
                case "System.Decimal":
                    {
                        var flags = ReadLong(F("_flags", "flags"));
                        var hi = ReadLong(F("_hi32", "hi"));
                        int lo, mid;
                        if (ReadLong(F("_lo64")) is long lo64) { lo = (int)lo64; mid = (int)(lo64 >> 32); }
                        else { lo = (int)(ReadLong(F("lo")) ?? 0); mid = (int)(ReadLong(F("mid")) ?? 0); }
                        if (flags is long fl && hi is long h)
                            return JsonValue.Create(new decimal(lo, mid, (int)h, (fl & 0x80000000) != 0, (byte)((fl >> 16) & 0xFF)));
                        break;
                    }
                case "System.Nullable`1":
                    {
                        var has = ReadLong(F("hasValue"));
                        if (has == 0) return null;
                        if (F("value") is ICorDebugValue inner)
                        {
                            handled = true;
                            return MakeValue(inner, depth, budget, queue);
                        }
                        break;
                    }
                case "System.Boolean" or "System.Char" or "System.SByte" or "System.Byte" or "System.Int16" or "System.UInt16"
                    or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"
                    or "System.IntPtr" or "System.UIntPtr":
                    if (F("m_value", "_value") is ICorDebugValue pv) return Resolve(pv).Leaf;
                    break;
            }
            if (d.IsEnum && F("value__") is ICorDebugValue ev && ReadLong(ev) is long n)
            {
                var name = d.Fields.FirstOrDefault(f => f.IsStatic && f.Constant is long c && c == n)?.Name;
                if (name != null) return name;
                var parts = d.Fields.Where(f => f.IsStatic && f.Constant is long c && c != 0 && (n & c) == c).Select(f => f.Name).ToList();
                return parts.Count > 0 && parts.Aggregate(0L, (acc, p) => acc | (long)d.Field(p)!.Constant!) == n
                    ? string.Join(", ", parts) : JsonValue.Create(n);
            }
        }
        catch { }
        handled = false;
        return null;
    }

    static DateTime DecodeDateTime(ulong data)
    {
        var ticks = (long)(data & 0x3FFFFFFFFFFFFFFF);
        var kind = (data >> 62) switch { 1 => DateTimeKind.Utc, 2 or 3 => DateTimeKind.Local, _ => DateTimeKind.Unspecified };
        return new DateTime(ticks, kind);
    }

    // ------------------------------------------------------------------ expansion

    void Expand(Work w, Budget budget, Queue<Work> queue)
    {
        switch (w.Kind)
        {
            case Kind.Array: ExpandArray((JsonArray)w.Container, (ICorDebugArrayValue)w.Value, w.Depth, budget, queue); break;
            case Kind.List: ExpandList(w, budget, queue); break;
            case Kind.Dictionary: ExpandDictionary(w, budget, queue); break;
            case Kind.HashSet: ExpandHashSet(w, budget, queue); break;
            default: ExpandObject(w, budget, queue); break;
        }
    }

    void ExpandArray(JsonArray arr, ICorDebugArrayValue a, int depth, Budget budget, Queue<Work> queue, int? limit = null)
    {
        a.GetCount(out var count);
        a.GetRank(out var rank);
        if (rank > 1 && limit == null && count <= s.MaxChildren) { ExpandMultiDim(arr, a, rank, count, depth, budget, queue); return; }
        int n = (int)Math.Min((uint)(limit ?? (int)count), count);
        int shown = Math.Min(n, s.MaxChildren);
        for (int i = 0; i < shown; i++)
        {
            if (budget.Exhausted) { arr.Add($"…({n - i} more items, budget)"); return; }
            if (HR.Ok(a.GetElementAtPosition((uint)i, out var e)) && e != null) arr.Add(MakeValue(e, depth + 1, budget, queue));
            else arr.Add("<error>");
        }
        if (n > shown) arr.Add($"…({n - shown} more items)");
    }

    // int[2,3] -> [[1,2,3],[4,5,6]] (elements are stored row-major).
    void ExpandMultiDim(JsonArray arr, ICorDebugArrayValue a, uint rank, uint count, int depth, Budget budget, Queue<Work> queue)
    {
        var dims = new uint[rank];
        fixed (uint* p = dims) a.GetDimensions(rank, (IntPtr)p);
        int pos = 0;
        void Fill(JsonArray target, int dim)
        {
            for (int i = 0; i < dims[dim]; i++)
            {
                if (dim == rank - 1)
                    target.Add(HR.Ok(a.GetElementAtPosition((uint)pos++, out var e)) && e != null ? MakeValue(e, depth + 1, budget, queue) : "<error>");
                else { var sub = new JsonArray(); target.Add(sub); Fill(sub, dim + 1); }
            }
        }
        Fill(arr, 0);
    }

    void ExpandList(Work w, Budget budget, Queue<Work> queue)
    {
        var o = (ICorDebugObjectValue)w.Value;
        var size = ReadLong(FieldInChain(o, w.Type!, "_size")) ?? 0;
        var items = FieldInChain(o, w.Type!, "_items");
        if (items != null && Resolve(items).Value is ICorDebugArrayValue a)
            ExpandArray((JsonArray)w.Container, a, w.Depth, budget, queue, (int)size);
    }

    void ExpandDictionary(Work w, Budget budget, Queue<Work> queue)
    {
        var obj = (JsonObject)w.Container;
        var o = (ICorDebugObjectValue)w.Value;
        bool core = FieldInChain(o, w.Type!, "_entries") != null || DescOf(w.Type)?.Desc.Field("_entries") != null;
        var entries = FieldInChain(o, w.Type!, "_entries", "entries");
        var used = ReadLong(FieldInChain(o, w.Type!, "_count", "count")) ?? 0;
        if (entries == null || Resolve(entries).Value is not ICorDebugArrayValue a || used == 0) return;
        int limit = (int)Math.Min(used, s.MaxChildren);
        for (int i = 0; i < limit; i++)
        {
            if (budget.Exhausted) { obj["$more"] = $"{used - i} more entries (budget)"; return; }
            if (!HR.Ok(a.GetElementAtPosition((uint)i, out var ev)) || ev == null) continue;
            var er = Resolve(ev);
            if (er.Value is not ICorDebugObjectValue eo || er.Type == null) continue;
            var next = ReadLong(FieldInChain(eo, er.Type, "next"));
            var hash = ReadLong(FieldInChain(eo, er.Type, "hashCode"));
            if (core ? next < -1 : hash < 0) continue; // free slot
            var key = FieldInChain(eo, er.Type, "key");
            var val = FieldInChain(eo, er.Type, "value");
            if (key == null || val == null) continue;
            var kr = Resolve(key);
            var keyText = kr.IsLeaf ? (kr.Leaf is JsonValue kv && kv.TryGetValue<string>(out var ks) ? ks : kr.Leaf?.ToJsonString() ?? "null")
                : $"[{i}] {(kr.Type != null ? TypeName(kr.Type) : "?")}";
            budget.Used += keyText.Length + 4;
            obj[keyText] = MakeValue(val, w.Depth + 1, budget, queue);
        }
        if (used > limit) obj["$more"] = $"{used - limit} more entries";
    }

    void ExpandHashSet(Work w, Budget budget, Queue<Work> queue)
    {
        var arr = (JsonArray)w.Container;
        var o = (ICorDebugObjectValue)w.Value;
        bool core = DescOf(w.Type)?.Desc.Field("_entries") != null;
        var entries = FieldInChain(o, w.Type!, "_entries", "m_slots");
        var used = ReadLong(FieldInChain(o, w.Type!, "_count", "m_lastIndex")) ?? 0;
        if (entries == null || Resolve(entries).Value is not ICorDebugArrayValue a || used == 0) return;
        int limit = (int)Math.Min(used, s.MaxChildren);
        for (int i = 0; i < limit; i++)
        {
            if (budget.Exhausted) { arr.Add($"…({used - i} more items, budget)"); return; }
            if (!HR.Ok(a.GetElementAtPosition((uint)i, out var ev)) || ev == null) continue;
            var er = Resolve(ev);
            if (er.Value is not ICorDebugObjectValue eo || er.Type == null) continue;
            if (core ? ReadLong(FieldInChain(eo, er.Type, "Next")) < -1 : ReadLong(FieldInChain(eo, er.Type, "hashCode")) < 0) continue;
            if (FieldInChain(eo, er.Type, "Value", "value") is ICorDebugValue val) arr.Add(MakeValue(val, w.Depth + 1, budget, queue));
        }
        if (used > limit) arr.Add($"…({used - limit} more items)");
    }

    void ExpandObject(Work w, Budget budget, Queue<Work> queue)
    {
        var obj = (JsonObject)w.Container;
        var o = (ICorDebugObjectValue)w.Value;
        var notEvaluated = new JsonArray();
        var seen = new HashSet<string>();
        int skipped = 0;
        for (var cur = w.Type; cur != null;)
        {
            var d = DescOf(cur);
            if (d == null) break;
            var (desc, cls) = d.Value;
            if (desc.FullName is "System.Object" or "System.ValueType" or "System.Enum") break;

            void Add(string name, uint fieldToken)
            {
                if (!seen.Add(name)) return;
                if (budget.Exhausted) { skipped++; return; }
                budget.Used += name.Length + 4;
                obj[name] = HR.Ok(o.GetFieldValue(cls, fieldToken, out var fv)) && fv != null ? MakeValue(fv, w.Depth + 1, budget, queue) : "<error>";
            }

            foreach (var f in desc.Fields)
                if (!f.IsStatic && f.IsPublic && !f.Name.StartsWith('<')) Add(f.Name, f.Token);
            foreach (var p in desc.Props)
            {
                if (p.IsStatic || !p.IsPublic || seen.Contains(p.Name)) continue;
                if (p.IsAuto && p.Backing != null) Add(p.Name, p.Backing.Token);
                else if (!desc.IsFramework) notEvaluated.Add(p.Name);
            }
            // Framework members worth showing, read from their private fields (no getter runs).
            foreach (var (prop, fields) in TrustedFields(desc.FullName))
            {
                var f = desc.FirstField(fields);
                if (f != null) Add(prop, f.Token);
            }
            // ...or recomputed from private fields exactly like the BCL getter does.
            if (desc.FullName == "System.Threading.Tasks.Task" && seen.Add("Status")
                && desc.Field("m_stateFlags") is FieldDesc sf && HR.Ok(o.GetFieldValue(cls, sf.Token, out var sfv)) && ReadLong(sfv) is long flags)
                obj["Status"] = TaskStatus(flags);
            if (desc.FullName == "System.Lazy`1" && seen.Add("IsValueCreated"))
            {
                if (desc.Field("_state") is FieldDesc st && HR.Ok(o.GetFieldValue(cls, st.Token, out var stv)) && stv != null)
                    obj["IsValueCreated"] = Resolve(stv).IsLeaf && Resolve(stv).Leaf == null;      // .NET: created when _state == null
                else if (desc.Field("m_boxed") is FieldDesc mb && HR.Ok(o.GetFieldValue(cls, mb.Token, out var mbv)) && mbv != null)
                    obj["IsValueCreated"] = !(Resolve(mbv).IsLeaf && Resolve(mbv).Leaf == null); // Framework: created when m_boxed != null
            }

            if (!HR.Ok(cur.GetBase(out var b))) break;
            cur = b;
        }
        if (skipped > 0) obj["$more"] = $"{skipped} more members (budget)";
        if (notEvaluated.Count > 0) obj["$notEvaluated"] = notEvaluated;
    }

    // Mirrors Task.Status (same flag values in .NET and .NET Framework).
    static string TaskStatus(long f) =>
        (f & 0x200000) != 0 ? "Faulted" : (f & 0x400000) != 0 ? "Canceled" : (f & 0x1000000) != 0 ? "RanToCompletion"
        : (f & 0x800000) != 0 ? "WaitingForChildrenToComplete" : (f & 0x20000) != 0 ? "Running"
        : (f & 0x10000) != 0 ? "WaitingToRun" : (f & 0x2000000) != 0 ? "WaitingForActivation" : "Created";

    static IEnumerable<(string Prop, string[] Fields)> TrustedFields(string fullName) => fullName switch
    {
        "System.Exception" => [("Message", ["_message"]), ("InnerException", ["_innerException"])],
        "System.Threading.Thread" => [("Name", ["_name", "m_Name"]), ("ManagedThreadId", ["_managedThreadId", "m_ManagedThreadId"])],
        "System.Collections.Generic.KeyValuePair`2" => [("Key", ["key"]), ("Value", ["value"])],
        _ => [],
    };

    ICorDebugValue? Index(Resolved r, string inner)
    {
        if (r.Value is ICorDebugArrayValue a && int.TryParse(inner, out var i))
            return HR.Ok(a.GetElementAtPosition((uint)i, out var e)) ? e : null;
        if (r.Value is not ICorDebugObjectValue o || r.Type == null) return null;
        var d = DescOf(r.Type)?.Desc;
        if (d?.FullName == "System.Collections.Generic.List`1" && int.TryParse(inner, out var li))
        {
            if (li >= (ReadLong(FieldInChain(o, r.Type, "_size")) ?? 0)) return null;
            if (FieldInChain(o, r.Type, "_items") is ICorDebugValue items && Resolve(items).Value is ICorDebugArrayValue ia)
                return HR.Ok(ia.GetElementAtPosition((uint)li, out var e)) ? e : null;
        }
        if (d?.FullName == "System.Collections.Generic.Dictionary`2")
        {
            var key = inner.Trim('"');
            var entries = FieldInChain(o, r.Type, "_entries", "entries");
            var used = ReadLong(FieldInChain(o, r.Type, "_count", "count")) ?? 0;
            if (entries != null && Resolve(entries).Value is ICorDebugArrayValue ea)
                for (int k = 0; k < used; k++)
                {
                    if (!HR.Ok(ea.GetElementAtPosition((uint)k, out var ev)) || ev == null) continue;
                    var er = Resolve(ev);
                    if (er.Value is not ICorDebugObjectValue eo || er.Type == null) continue;
                    var kv = FieldInChain(eo, er.Type, "key");
                    var leaf = kv != null ? Resolve(kv).Leaf : null;
                    var text = leaf is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : leaf?.ToJsonString();
                    if (text == key) return FieldInChain(eo, er.Type, "value");
                }
        }
        return null;
    }

    static List<string>? ParsePath(string expr)
    {
        var tokens = new List<string>();
        int i = 0;
        string Ident()
        {
            int st = i;
            while (i < expr.Length && (char.IsLetterOrDigit(expr[i]) || expr[i] is '_' or '$')) i++;
            return expr[st..i];
        }
        var root = Ident();
        if (root.Length == 0) return null;
        tokens.Add(root);
        while (i < expr.Length)
        {
            if (expr[i] == '.') { i++; var id = Ident(); if (id.Length == 0) return null; tokens.Add(id); }
            else if (expr[i] == '[')
            {
                var end = expr.IndexOf(']', i);
                if (end < 0) return null;
                tokens.Add(expr[i..(end + 1)]);
                i = end + 1;
            }
            else return null;
        }
        return tokens;
    }

    // ------------------------------------------------------------------ output tidying (same as the netcoredbg engine)

    static void MarkTruncated(JsonNode container, string why)
    {
        if (container is JsonObject o) o["$truncated"] = why;
        else if (container is JsonArray a) a.Add($"…(not expanded: {why})");
    }

    static void CollapsePlaceholders(JsonNode node)
    {
        bool IsPlaceholder(JsonNode? n) => n is JsonObject po && po.Count == 2 && po["$truncated"]?.ToString() == "budget";
        if (node is JsonObject o)
        {
            foreach (var (_, v) in o.ToList()) if (v != null) CollapsePlaceholders(v);
            if (o.ContainsKey("$type")) return;
            var keys = o.Where(kv => IsPlaceholder(kv.Value)).Select(kv => kv.Key).ToList();
            if (keys.Count == 0) return;
            foreach (var k in keys) o.Remove(k);
            var note = $"{keys.Count} more entries not expanded (budget)";
            o["$more"] = o["$more"] is JsonNode prev ? $"{prev}; {note}" : note;
            return;
        }
        if (node is not JsonArray a) return;
        foreach (var v in a.ToList()) if (v != null) CollapsePlaceholders(v);
        int count = a.Count(IsPlaceholder);
        if (count == 0) return;
        for (int i = a.Count - 1; i >= 0; i--) if (IsPlaceholder(a[i])) a.RemoveAt(i);
        a.Add($"…({count} more items not expanded, budget)");
    }
}
