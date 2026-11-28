// The ICorDebug engine: launches the app under the CLR debugging API directly (no netcoredbg),
// binds file:line breakpoints from portable PDBs, and captures state when a breakpoint or exception hits.
// It never runs code inside the debuggee: values are read straight from fields (auto-properties through
// their backing fields), so there is no func eval, no side effect and no GC during a capture.
//
// Startup paths:
//   * .NET (Core/5+), any OS: dbgshim CreateProcessForLaunch + RegisterForRuntimeStartup  (tested on Linux)
//   * .NET Framework 4.x, Windows: mscoree CLRCreateInstance -> ICLRMetaHost -> ICorDebug.CreateProcess  (untested)

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text.Json.Nodes;

namespace Snap.CorDebug;

record CorOptions(string Program, List<string> AppArgs, bool IsFramework, List<string> Breakpoints, string? OnException,
    int Hits, Settings Settings, string? DbgShimPath, string? DotnetPath);

sealed class BoundBreakpoint(string spec, string modulePath, uint methodToken, uint ilOffset, int line, ICorDebugFunctionBreakpoint bp)
{
    public string Spec = spec; public string ModulePath = modulePath; public uint MethodToken = methodToken;
    public uint ILOffset = ilOffset; public int Line = line; public ICorDebugFunctionBreakpoint Bp = bp;
}

sealed unsafe partial class CorEngine
{
    readonly CorOptions _o;
    readonly List<(string File, int Line, string Spec)> _wanted = [];
    readonly List<BoundBreakpoint> _bound = [];
    readonly string[]? _exceptionFilter;
    public readonly JsonArray Hits = [];
    public readonly SortedSet<string> SourceFiles = [];
    readonly ManualResetEventSlim _exited = new();
    readonly ManualResetEventSlim _attached = new();
    Exception? _startupError;
    int _captured;
    public int ExitCode { get; private set; } = -1;
    ICorDebug? _cordb;
    ICorDebugProcess? _process;
    ManagedCallback? _callback; // keep alive while native code holds it
    readonly Stopwatch _sw = Stopwatch.StartNew();

    public CorEngine(CorOptions o)
    {
        _o = o;
        foreach (var b in o.Breakpoints)
        {
            var i = b.LastIndexOf(':');
            if (i <= 0 || !int.TryParse(b[(i + 1)..], out var line)) throw new SnapException($"bad breakpoint '{b}', expected File.cs:LINE");
            _wanted.Add((b[..i], line, b));
        }
        _exceptionFilter = o.OnException is null or "*" ? null
            : o.OnException.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public int Run()
    {
        _callback = new ManagedCallback(this);
        if (_o.IsFramework) LaunchFramework(); else LaunchCore();
        if (!_attached.Wait(TimeSpan.FromSeconds(60)))
            throw new SnapException(_startupError?.Message ?? "the .NET runtime did not start within 60 s (is this a .NET app?)");
        if (_startupError != null) throw new SnapException(_startupError.Message);
        _exited.Wait();
        try { _cordb?.Terminate(); } catch { }
        foreach (var w in _wanted.Where(w => !_bound.Any(b => b.Spec == w.Spec)))
            Console.Error.WriteLine($"snap: breakpoint {w.Spec} never bound (no loaded module has that file/line in its PDB)");
        return _captured;
    }

    // ------------------------------------------------------------------ startup: .NET (dbgshim)

    static IntPtr _dbgshim;
    static CorEngine? _startupOwner;

    void LaunchCore()
    {
        var shim = FindDbgShim() ?? throw new SnapException("dbgshim not found: pass --dbgshim PATH or set DBGSHIM (netcoredbg ships one)");
        _dbgshim = NativeLibrary.Load(shim);
        var createProcessForLaunch = (delegate* unmanaged[Stdcall]<char*, int, IntPtr, char*, uint*, IntPtr*, int>)NativeLibrary.GetExport(_dbgshim, "CreateProcessForLaunch");
        var registerForRuntimeStartup = (delegate* unmanaged[Stdcall]<uint, delegate* unmanaged<IntPtr, IntPtr, int, void>, IntPtr, IntPtr*, int>)NativeLibrary.GetExport(_dbgshim, "RegisterForRuntimeStartup");
        var resumeProcess = (delegate* unmanaged[Stdcall]<IntPtr, int>)NativeLibrary.GetExport(_dbgshim, "ResumeProcess");
        var closeResumeHandle = (delegate* unmanaged[Stdcall]<IntPtr, int>)NativeLibrary.GetExport(_dbgshim, "CloseResumeHandle");

        var dotnet = _o.DotnetPath ?? Util.FindOnPath("dotnet") ?? throw new SnapException("dotnet not found on PATH (use --dotnet)");
        var cmd = string.Join(' ', new[] { dotnet, _o.Program }.Concat(_o.AppArgs).Select(QuoteArg));
        var cwd = Path.GetDirectoryName(_o.Program)!;
        uint pid; IntPtr resume, unregister;
        int hr;
        fixed (char* pCmd = cmd + "\0") fixed (char* pCwd = cwd + "\0")
            hr = createProcessForLaunch(pCmd, 1, IntPtr.Zero, pCwd, &pid, &resume);
        if (!HR.Ok(hr)) throw new SnapException($"CreateProcessForLaunch failed: 0x{hr:X8}");

        _startupOwner = this;
        hr = registerForRuntimeStartup(pid, &OnRuntimeStartup, IntPtr.Zero, &unregister);
        if (!HR.Ok(hr)) throw new SnapException($"RegisterForRuntimeStartup failed: 0x{hr:X8}");
        resumeProcess(resume);
        closeResumeHandle(resume);
        _pid = pid;
    }

    uint _pid;

    [UnmanagedCallersOnly]
    static void OnRuntimeStartup(IntPtr pCordb, IntPtr parameter, int hr)
    {
        var self = _startupOwner!;
        try
        {
            if (!HR.Ok(hr) || pCordb == IntPtr.Zero) throw new Exception($"runtime startup notification failed: 0x{hr:X8}");
            var cordb = (ICorDebug)ComWrappersHolder.Instance.GetOrCreateObjectForComInstance(pCordb, CreateObjectFlags.None);
            self.Attach(cordb, () =>
            {
                Check(cordb.DebugActiveProcess(self._pid, 0, out var p), "DebugActiveProcess");
                return p;
            });
        }
        catch (Exception e) { self._startupError = e; self._attached.Set(); self._exited.Set(); }
    }

    void Attach(ICorDebug cordb, Func<ICorDebugProcess> start)
    {
        _cordb = cordb;
        Check(cordb.Initialize(), "ICorDebug.Initialize");
        Check(cordb.SetManagedHandler(_callback!), "SetManagedHandler");
        _process = start();
        _attached.Set();
    }

    string? FindDbgShim()
    {
        var name = OperatingSystem.IsWindows() ? "dbgshim.dll" : OperatingSystem.IsMacOS() ? "libdbgshim.dylib" : "libdbgshim.so";
        var candidates = new List<string?>
        {
            _o.DbgShimPath,
            Environment.GetEnvironmentVariable("DBGSHIM"),
            Environment.GetEnvironmentVariable("NETCOREDBG") is string n ? Path.Combine(Path.GetDirectoryName(n) ?? "", name) : null,
            Path.Combine(AppContext.BaseDirectory, name),
        };
        if (Util.FindOnPath("netcoredbg") is string ncdb) candidates.Add(Path.Combine(Path.GetDirectoryName(ncdb)!, name));
        return candidates.FirstOrDefault(c => c != null && File.Exists(c));
    }

    static string QuoteArg(string a) => a.Length > 0 && !a.Any(c => char.IsWhiteSpace(c) || c == '"') ? a : "\"" + a.Replace("\"", "\\\"") + "\"";

    // ------------------------------------------------------------------ startup: .NET Framework (Windows only)

    static readonly Guid CLSID_CLRMetaHost = new("9280188d-0e8e-4867-b30c-7fa83884e8de");
    static readonly Guid IID_ICLRMetaHost = new("D332DB9E-B9B3-4125-8207-A14884F53216");
    static readonly Guid IID_ICLRRuntimeInfo = new("BD39D1D2-BA2F-486a-89B0-B4B0CB466891");
    static readonly Guid CLSID_CLRDebuggingLegacy = new("DF8395B5-A4BA-450b-A77C-A9A47762C520");
    static readonly Guid IID_ICorDebug = new("3d6f5f61-7538-11d3-8d5b-00104b35e7ef");

    void LaunchFramework()
    {
        if (!OperatingSystem.IsWindows()) throw new SnapException(".NET Framework programs can only be debugged on Windows");
        var mscoree = NativeLibrary.Load("mscoree.dll");
        var clrCreateInstance = (delegate* unmanaged[Stdcall]<Guid*, Guid*, IntPtr*, int>)NativeLibrary.GetExport(mscoree, "CLRCreateInstance");
        IntPtr pMetaHost, pRuntime, pCordb;
        Guid clsid = CLSID_CLRMetaHost, iid = IID_ICLRMetaHost;
        Check(clrCreateInstance(&clsid, &iid, &pMetaHost), "CLRCreateInstance");
        var metaHost = (ICLRMetaHost)ComWrappersHolder.Instance.GetOrCreateObjectForComInstance(pMetaHost, CreateObjectFlags.None);
        var version = Marshal.StringToHGlobalUni("v4.0.30319");
        try { Check(metaHost.GetRuntime(version, IID_ICLRRuntimeInfo, out pRuntime), "ICLRMetaHost.GetRuntime(v4.0.30319)"); }
        finally { Marshal.FreeHGlobal(version); }
        var runtime = (ICLRRuntimeInfo)ComWrappersHolder.Instance.GetOrCreateObjectForComInstance(pRuntime, CreateObjectFlags.None);
        Check(runtime.GetInterface(CLSID_CLRDebuggingLegacy, IID_ICorDebug, out pCordb), "ICLRRuntimeInfo.GetInterface(ICorDebug)");
        var cordb = (ICorDebug)ComWrappersHolder.Instance.GetOrCreateObjectForComInstance(pCordb, CreateObjectFlags.None);

        Attach(cordb, () =>
        {
            // STARTUPINFOW is 104 bytes and PROCESS_INFORMATION 24 bytes on x64 (68 / 16 on x86).
            int siSize = IntPtr.Size == 8 ? 104 : 68, piSize = IntPtr.Size == 8 ? 24 : 16;
            var si = Marshal.AllocHGlobal(siSize); var pi = Marshal.AllocHGlobal(piSize);
            new Span<byte>((void*)si, siSize).Clear(); new Span<byte>((void*)pi, piSize).Clear();
            Marshal.WriteInt32(si, siSize);
            var cmdLine = Marshal.StringToHGlobalUni(string.Join(' ', new[] { _o.Program }.Concat(_o.AppArgs).Select(QuoteArg)));
            var cwd = Marshal.StringToHGlobalUni(Path.GetDirectoryName(_o.Program)!);
            try
            {
                Check(cordb.CreateProcess(IntPtr.Zero, cmdLine, IntPtr.Zero, IntPtr.Zero, 1, 0, IntPtr.Zero, cwd, si, pi, 0, out var p), "ICorDebug.CreateProcess");
                CloseHandle(Marshal.ReadIntPtr(pi, 0));            // hProcess
                CloseHandle(Marshal.ReadIntPtr(pi, IntPtr.Size));  // hThread
                return p;
            }
            finally { Marshal.FreeHGlobal(si); Marshal.FreeHGlobal(pi); Marshal.FreeHGlobal(cmdLine); Marshal.FreeHGlobal(cwd); }
        });
    }

    [DllImport("kernel32.dll")] static extern int CloseHandle(IntPtr h);

    static void Check(int hr, string what)
    {
        if (!HR.Ok(hr))
        {
            // CORDBG_E_UNCOMPATIBLE_PLATFORMS (target and debugger bitness differ) / ERROR_NOT_SUPPORTED (same, from a 32-bit debugger)
            var hint = hr is unchecked((int)0x80131C30) or unchecked((int)0x80070032) && what.Contains("CreateProcess")
                ? " (is the target's bitness different from snap's? run a 32-bit target with an x86 'dotnet', a 64-bit one with the x64 'dotnet')" : "";
            throw new SnapException($"{what} failed: 0x{hr:X8}{hint}");
        }
    }

    // ------------------------------------------------------------------ callbacks (called on the debugger's callback thread)

    internal void OnLoadModule(ICorDebugModule module)
    {
        var path = CorUtil.ModuleName(module);
        if (path == null) return;
        var syms = ModuleSymbols.Get(path);
        if (syms == null) return;
        if (syms.Pdb == null)
        {
            if (syms.HasWindowsPdb && !syms.IsFramework)
                Console.Error.WriteLine($"snap: {Path.GetFileName(path)} has a Windows PDB, which is not supported: build it with <DebugType>portable</DebugType>");
            return;
        }
        module.EnableJITDebugging(1, 0);
        foreach (var w in _wanted)
        {
            if (_bound.Any(b => b.Spec == w.Spec)) continue;
            var loc = syms.FindBreakpoint(w.File, w.Line);
            if (loc == null) continue;
            if (!HR.Ok(module.GetFunctionFromToken(loc.Value.MethodToken, out var fn)) || fn == null) continue;
            if (!HR.Ok(fn.GetILCode(out var code)) || code == null) continue;
            if (!HR.Ok(code.CreateBreakpoint(loc.Value.ILOffset, out var bp)) || bp == null) continue;
            bp.Activate(1);
            _bound.Add(new BoundBreakpoint(w.Spec, path, loc.Value.MethodToken, loc.Value.ILOffset, loc.Value.Line, bp));
            if (loc.Value.Line != w.Line)
                Console.Error.WriteLine($"snap: breakpoint {w.Spec} moved to line {loc.Value.Line} (first line with code)");
        }
    }

    internal void OnBreakpoint(ICorDebugThread thread, ICorDebugBreakpoint bp)
    {
        if (_captured >= _o.Hits) return;
        string spec = "?";
        if (bp is ICorDebugFunctionBreakpoint fbp && HR.Ok(fbp.GetOffset(out var off)) && HR.Ok(fbp.GetFunction(out var fn)) && fn != null
            && HR.Ok(fn.GetToken(out var tok)))
            spec = _bound.FirstOrDefault(b => b.MethodToken == tok && b.ILOffset == off)?.Spec ?? "?";
        Capture(thread, new JsonObject { ["trigger"] = "breakpoint", ["breakpoint"] = spec });
    }

    ulong _lastExceptionAddress;

    internal void OnException(ICorDebugThread thread)
    {
        if (_o.OnException == null || _captured >= _o.Hits) return;
        var reader = new ValueReader(_o.Settings);
        string typeName = "?", message = "";
        if (HR.Ok(thread.GetCurrentException(out var ex)) && ex != null)
        {
            (typeName, message) = reader.ExceptionSummary(ex);
            // the same exception object thrown again (rethrow, async ExceptionDispatchInfo.Throw): capture it once
            var addr = reader.ObjectAddress(ex);
            if (addr != 0 && addr == _lastExceptionAddress) return;
            if (addr != 0) _lastExceptionAddress = addr;
        }
        if (_exceptionFilter != null && !_exceptionFilter.Any(f => typeName == f || typeName.EndsWith("." + f))) return;
        Capture(thread, new JsonObject
        {
            ["trigger"] = "exception",
            ["exception"] = new JsonObject { ["type"] = typeName, ["message"] = Util.Truncate(message, _o.Settings.MaxString), ["stage"] = "throw" },
        });
    }

    readonly FrameIdentity _identity = new();
    internal void OnStepComplete(ICorDebugThread thread, ICorDebugStepper stepper, int reason) => _identity.OnStepComplete(thread, stepper, reason);

    internal void OnExitProcess()
    {
        ExitCode = 0;
        _exited.Set();
    }

    void Capture(ICorDebugThread thread, JsonObject head)
    {
        _captured++;
        var t0 = _sw.ElapsedMilliseconds;
        JsonObject hit;
        try
        {
            hit = new Capturer(_o.Settings, _process!, _identity).CaptureHit(thread, _captured, head, SourceFiles);
        }
        catch (Exception e)
        {
            hit = new JsonObject { ["index"] = _captured, ["error"] = e.ToString() };
        }
        Hits.Add(hit);
        Console.Error.WriteLine($"snap: captured #{_captured} ({head["trigger"]}) at {hit["location"]} in {_sw.ElapsedMilliseconds - t0} ms");
        if (_captured >= _o.Hits)
        {
            Console.Error.WriteLine($"snap: reached --hits {_o.Hits}, removing breakpoints and letting the app finish");
            foreach (var b in _bound) b.Bp.Activate(0);
        }
    }

    // ------------------------------------------------------------------ capture of one stop

    sealed class Capturer(Settings s, ICorDebugProcess process, FrameIdentity identity)
    {
        public JsonObject CaptureHit(ICorDebugThread thread, int index, JsonObject head, SortedSet<string> sourceFiles)
        {
            thread.GetID(out var tid);
            var frames = CorUtil.Frames(thread);
            var framesJson = new JsonArray();
            int level = 0;
            JsonNode? exception = null;
            if (head["trigger"]?.ToString() == "exception" && HR.Ok(thread.GetCurrentException(out var ex)) && ex != null)
                exception = new ValueReader(s).Capture(ex, "$exception", null);

            int userFrames = 0, external = 0;
            string? externalTop = null;
            void FlushExternal()
            {
                if (external == 0) return;
                framesJson.Add(new JsonObject { ["externalCode"] = external, ["top"] = externalTop });
                external = 0; externalTop = null;
            }
            foreach (var f in frames)
            {
                if (f.File == null) // framework / no-PDB frames: fold runs into one entry, like the IDE's "External Code"
                {
                    if (external++ == 0) externalTop = f.Function;
                    level++;
                    continue;
                }
                FlushExternal();
                var fj = new JsonObject
                {
                    ["level"] = level,
                    ["frameId"] = identity.IdOf(f, tid, new ValueReader(s)),
                    ["function"] = f.Function,
                    ["file"] = f.File,
                    ["line"] = f.Line,
                };
                sourceFiles.Add(f.File);
                if (userFrames < s.Frames && f.ILFrame != null && f.Symbols != null) // --frames counts frames with source
                {
                    var locals = new JsonObject();
                    if (userFrames == 0 && exception != null) locals["$exception"] = exception;
                    var reader = new ValueReader(s);
                    foreach (var (name, value) in CorUtil.FlattenGenerated(CorUtil.FrameVariables(f), reader, f))
                        if (!locals.ContainsKey(name)) locals[name] = reader.Capture(value, name, f);
                    fj["locals"] = locals;
                }
                userFrames++;
                framesJson.Add(fj);
                level++;
            }
            FlushExternal();

            var hit = new JsonObject { ["index"] = index };
            foreach (var (k, v) in head) hit[k] = v?.DeepClone();
            hit["time"] = DateTimeOffset.Now.ToString("o");
            var top = frames.FirstOrDefault(f => f.File != null);
            hit["location"] = top != null ? $"{Path.GetFileName(top.File!)}:{top.Line}" : frames.FirstOrDefault()?.Function ?? "?";
            hit["threadId"] = tid.ToString();
            hit["frames"] = framesJson;

            if (s.Watches.Count > 0)
            {
                var w = new JsonObject();
                var topFrame = frames.FirstOrDefault(f => f.ILFrame != null && f.Symbols != null);
                foreach (var expr in s.Watches)
                    w[expr] = topFrame == null ? "<error: no managed frame>" : new ValueReader(s).Watch(expr, topFrame, exception);
                hit["watches"] = w;
            }
            hit["threads"] = Threads(tid);
            return hit;
        }

        JsonArray Threads(uint current)
        {
            var arr = new JsonArray();
            if (!HR.Ok(process.EnumerateThreads(out var e)) || e == null) return arr;
            while (HR.Ok(e.Next(1, out var t, out var fetched)) && fetched == 1 && t != null)
            {
                t.GetID(out var id);
                var frames = new JsonArray();
                foreach (var f in CorUtil.Frames(t).Take(8))
                    frames.Add(f.Function + (f.File != null ? $"  {Path.GetFileName(f.File)}:{f.Line}" : ""));
                arr.Add(new JsonObject
                {
                    ["id"] = id.ToString(),
                    ["name"] = new ValueReader(s).ThreadName(t),
                    ["current"] = id == current,
                    ["frames"] = frames,
                });
            }
            return arr;
        }
    }

    // ------------------------------------------------------------------ the managed callback object

    [GeneratedComClass]
    sealed partial class ManagedCallback(CorEngine engine) : ICorDebugManagedCallback, ICorDebugManagedCallback2
    {
        static int Go(ICorDebugController? c) { c?.Continue(0); return 0; }
        static void Safe(Action a) { try { a(); } catch (Exception e) { Console.Error.WriteLine("snap: callback error: " + e.Message); } }

        public int Breakpoint(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugBreakpoint bp) { Safe(() => engine.OnBreakpoint(t, bp)); return Go(ad); }
        public int StepComplete(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugStepper s, int r) { Safe(() => engine.OnStepComplete(t, s, r)); return Go(ad); }
        public int Break(ICorDebugAppDomain ad, ICorDebugThread t) => Go(ad);
        public int Exception(ICorDebugAppDomain ad, ICorDebugThread t, int unhandled) => Go(ad); // handled via callback2
        public int EvalComplete(ICorDebugAppDomain ad, ICorDebugThread t, IntPtr e) => Go(ad);
        public int EvalException(ICorDebugAppDomain ad, ICorDebugThread t, IntPtr e) => Go(ad);
        public int CreateProcess(ICorDebugProcess p) => Go(p);
        public int ExitProcess(ICorDebugProcess p) { engine.OnExitProcess(); return 0; }
        public int CreateThread(ICorDebugAppDomain ad, ICorDebugThread t) => Go(ad);
        public int ExitThread(ICorDebugAppDomain ad, ICorDebugThread t) => Go(ad);
        public int LoadModule(ICorDebugAppDomain ad, ICorDebugModule m) { Safe(() => engine.OnLoadModule(m)); return Go(ad); }
        public int UnloadModule(ICorDebugAppDomain ad, ICorDebugModule m) => Go(ad);
        public int LoadClass(ICorDebugAppDomain ad, ICorDebugClass c) => Go(ad);
        public int UnloadClass(ICorDebugAppDomain ad, ICorDebugClass c) => Go(ad);
        public int DebuggerError(ICorDebugProcess p, int hr, uint code)
        {
            Console.Error.WriteLine($"snap: debugger error 0x{hr:X8} ({code})");
            engine.OnExitProcess();
            return 0;
        }
        public int LogMessage(ICorDebugAppDomain ad, ICorDebugThread t, int level, IntPtr sw, IntPtr msg) => Go(ad);
        public int LogSwitch(ICorDebugAppDomain ad, ICorDebugThread t, int level, uint reason, IntPtr sw, IntPtr parent) => Go(ad);
        public int CreateAppDomain(ICorDebugProcess p, ICorDebugAppDomain ad) { ad?.Attach(); return Go(p); }
        public int ExitAppDomain(ICorDebugProcess p, ICorDebugAppDomain ad) => Go(p);
        public int LoadAssembly(ICorDebugAppDomain ad, IntPtr a) => Go(ad);
        public int UnloadAssembly(ICorDebugAppDomain ad, IntPtr a) => Go(ad);
        public int ControlCTrap(ICorDebugProcess p) => Go(p);
        public int NameChange(ICorDebugAppDomain ad, ICorDebugThread t)
        {
            if (ad != null) return Go(ad);
            if (t != null && HR.Ok(t.GetAppDomain(out var d))) return Go(d);
            return 0;
        }
        public int UpdateModuleSymbols(ICorDebugAppDomain ad, ICorDebugModule m, IntPtr s) => Go(ad);
        public int EditAndContinueRemap(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugFunction f, int a) => Go(ad);
        public int BreakpointSetError(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugBreakpoint bp, uint e) => Go(ad);

        public int FunctionRemapOpportunity(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugFunction o, ICorDebugFunction n, uint off) => Go(ad);
        public int CreateConnection(ICorDebugProcess p, uint id, IntPtr name) => Go(p);
        public int ChangeConnection(ICorDebugProcess p, uint id) => Go(p);
        public int DestroyConnection(ICorDebugProcess p, uint id) => Go(p);
        public int Exception(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugFrame f, uint off, int type, uint flags)
        {
            const int DEBUG_EXCEPTION_FIRST_CHANCE = 1;
            if (type == DEBUG_EXCEPTION_FIRST_CHANCE) Safe(() => engine.OnException(t));
            return Go(ad);
        }
        public int ExceptionUnwind(ICorDebugAppDomain ad, ICorDebugThread t, int type, uint flags) => Go(ad);
        public int FunctionRemapComplete(ICorDebugAppDomain ad, ICorDebugThread t, ICorDebugFunction f) => Go(ad);
        public int MDANotification(ICorDebugController c, ICorDebugThread t, IntPtr mda) => Go(c);
    }
}

// "Which invocation is this frame?"  A frameId stays the same across captures while it is the same call.
//   * ordinary frames: (thread, stack address) is unique only while the frame is alive; after a return the
//     next call from the same place usually gets the same address. So the first time a frame is seen, a
//     StepOut stepper is attached to it; when the frame returns the stepper completes and the address is retired.
//   * async / iterator frames: after an await the continuation may run on another thread and stack, so the
//     invocation is identified by its state machine object, tracked through a weak GC handle (objects move
//     during GC; handles follow them). The same mechanism is what "object identity" needs in general.
sealed class FrameIdentity
{
    sealed class Guard
    {
        public required ICorDebugStepper Stepper;
        public required (uint Thread, ulong Stack) Key;
        public required uint Token;
        public string? Module;
        public bool InHandler;   // the stepper sits on a catch/finally funclet of this frame, not on the frame itself
    }

    readonly Dictionary<(uint Thread, ulong Stack), string> _live = new();
    readonly List<Guard> _guards = [];
    readonly List<(ICorDebugHandleValue Handle, string Id)> _stateMachines = [];
    int _next;

    string NewId() => $"f{++_next}";
    static bool Debug => Environment.GetEnvironmentVariable("SNAP_DEBUG_IDS") != null;

    public string? IdOf(FrameInfo f, uint thread, ValueReader reader)
    {
        try
        {
            if (f.Function.EndsWith("[async]") || f.Function.EndsWith("[iterator]")) return StateMachineId(f, reader);
            if (f.StackStart == 0 || f.ILFrame == null) return null;
            var key = (thread, f.StackStart);
            if (_live.TryGetValue(key, out var id)) return id;
            id = NewId();
            _live[key] = id;
            Arm(f, key, inHandler: false);
            return id;
        }
        catch { return null; }
    }

    bool Arm(FrameInfo f, (uint, ulong) key, bool inHandler)
    {
        if (f.ILFrame == null || !HR.Ok(f.ILFrame.CreateStepper(out var stepper)) || stepper == null) return false;
        stepper.SetUnmappedStopMask(0);   // STOP_NONE
        stepper.SetInterceptMask(0);      // INTERCEPT_NONE
        if (!HR.Ok(stepper.StepOut())) return false;
        _guards.Add(new Guard { Stepper = stepper, Key = key, Token = f.MethodToken, Module = f.Symbols?.Path, InHandler = inHandler });
        return true;
    }

    string? StateMachineId(FrameInfo f, ValueReader reader)
    {
        if (f.ILFrame == null || !HR.Ok(f.ILFrame.GetArgument(0, out var self)) || self == null) return null;
        var addr = reader.ObjectAddress(self);
        if (addr == 0) return null;
        foreach (var (h, id) in _stateMachines)
            if (reader.ObjectAddress(h) == addr) return id;
        var newId = NewId();
        if (reader.CreateWeakHandle(self) is ICorDebugHandleValue handle) _stateMachines.Add((handle, newId));
        return newId;
    }

    // A StepOut stepper completes on return (STEP_RETURN), but also when an exception handler is reached
    // (STEP_EXCEPTION_HANDLER / _FILTER), including a catch inside the frame itself. Catch blocks run as funclets
    // with their own stack address, so then: follow the funclet until it returns to the frame body, and re-arm.
    public void OnStepComplete(ICorDebugThread thread, ICorDebugStepper stepper, int reason)
    {
        const int STEP_RETURN = 1;
        var i = _guards.FindIndex(x => ReferenceEquals(x.Stepper, stepper));
        if (i < 0) return;
        var g = _guards[i];
        _guards.RemoveAt(i);
        var top = CorUtil.Frames(thread).FirstOrDefault(f => f.ILFrame != null);
        bool sameMethod = top != null && top.MethodToken == g.Token && top.Symbols?.Path == g.Module;
        if (Debug) Console.Error.WriteLine($"[ids] step complete reason={reason} inHandler={g.InHandler} key=0x{g.Key.Stack:X} top={top?.Function}@0x{top?.StackStart:X} sameMethod={sameMethod}");

        if (!g.InHandler && reason == STEP_RETURN) { _live.Remove(g.Key); return; }   // plain return: retired
        if (sameMethod && top!.StackStart == g.Key.Stack) { if (Arm(top, g.Key, inHandler: false)) return; } // back in the body
        else if (sameMethod) { if (Arm(top!, g.Key, inHandler: true)) return; }       // in this frame's catch funclet
        _live.Remove(g.Key);                                                           // unwound past this frame
    }
}

static class ComWrappersHolder
{
    public static readonly StrategyBasedComWrappers Instance = new();
}

// ------------------------------------------------------------------ helpers shared by engine and reader

sealed record FrameInfo(ICorDebugILFrame? ILFrame, ModuleSymbols? Symbols, uint MethodToken, uint ILOffset, string Function, string? File, int? Line, ulong StackStart = 0);

static unsafe class CorUtil
{
    public static string? ModuleName(ICorDebugModule m)
    {
        if (!HR.Ok(m.GetName(0, out var len, IntPtr.Zero)) || len == 0) return null;
        var buf = new char[len];
        fixed (char* p = buf)
            if (!HR.Ok(m.GetName(len, out len, (IntPtr)p))) return null;
        return new string(buf, 0, (int)Math.Max(0, len - 1));
    }

    public static List<FrameInfo> Frames(ICorDebugThread thread)
    {
        var list = new List<FrameInfo>();
        if (!HR.Ok(thread.EnumerateChains(out var chains)) || chains == null) return list;
        while (HR.Ok(chains.Next(1, out var chain, out var got)) && got == 1 && chain != null)
        {
            if (!HR.Ok(chain.IsManaged(out var managed)) || managed == 0) continue;
            if (!HR.Ok(chain.EnumerateFrames(out var frames)) || frames == null) continue;
            while (HR.Ok(frames.Next(1, out var frame, out var gotF)) && gotF == 1 && frame != null)
            {
                if (frame is not ICorDebugILFrame il) continue; // native / internal frames
                if (!HR.Ok(frame.GetFunction(out var fn)) || fn == null) continue;
                fn.GetToken(out var token);
                fn.GetModule(out var module);
                var path = module != null ? ModuleName(module) : null;
                var syms = path != null ? ModuleSymbols.Get(path) : null;
                il.GetIP(out var ip, out _);
                string function = "?";
                try { if (syms != null) function = syms.Method(token).Name; } catch { }
                var src = syms?.SourceAt(token, ip);
                frame.GetStackRange(out var stackStart, out _);
                list.Add(new FrameInfo(il, syms, token, ip, function, src?.File, src?.Line, stackStart));
            }
        }
        return list;
    }

    // The C# compiler moves locals into generated objects:
    //   async/iterator methods: MoveNext() runs on a state machine; `this` holds hoisted locals as <name>5__N,
    //     parameters under their own names and the real `this` as <>4__this
    //   lambdas: captured variables live on a display class (`this` inside the lambda, CS$<>8__locals0 outside)
    // Replace such containers with their meaningful fields, as the IDEs do.
    //   * a hoisted local is shown only while the current IL offset is inside its scope (PDB
    //     StateMachineHoistedLocalScopes), so two `x` from sibling blocks of an async method don't collide
    //   * if names still collide, the frame's own variable keeps the name and captured ones get " (captured)"
    public static List<(string Name, ICorDebugValue Value)> FlattenGenerated(List<(string Name, ICorDebugValue Value)> vars, ValueReader reader, FrameInfo? frame = null)
    {
        var raw = new List<(string Name, ICorDebugValue Value, bool Captured)>();
        Flatten(vars, reader, frame, raw, captured: false, top: true);
        var result = new List<(string, ICorDebugValue)>();
        var taken = new HashSet<string>(raw.Where(r => !r.Captured).Select(r => r.Name));
        var used = new HashSet<string>();
        foreach (var (name, value, captured) in raw)
        {
            var final = name;
            if (captured && taken.Contains(name)) final = name + " (captured)";
            for (int n = 2; used.Contains(final); n++) final = $"{name} ({n})";
            used.Add(final);
            result.Add((final, value));
        }
        return result;
    }

    static void Flatten(List<(string Name, ICorDebugValue Value)> vars, ValueReader reader, FrameInfo? frame,
        List<(string, ICorDebugValue, bool)> output, bool captured, bool top)
    {
        foreach (var (name, value) in vars)
        {
            var typeName = reader.TypeFullName(value) ?? "";
            bool generatedThis = name == "this" && typeName.Contains('<');
            bool closureLocal = name.StartsWith("CS$<>8__locals");
            if (!generatedThis && !closureLocal) { output.Add((name, value, captured)); continue; }

            bool stateMachine = generatedThis && typeName.Contains(">d__");
            bool fieldsAreCaptured = captured || closureLocal || (generatedThis && !stateMachine); // display class = captured variables
            var scopes = top && stateMachine && frame?.Symbols != null ? frame.Symbols.HoistedScopes(frame.MethodToken) : null;

            foreach (var (field, fv) in reader.GeneratedFields(value))
            {
                if (field.StartsWith("<>8__") || field.StartsWith("CS$<>8__locals"))
                {
                    // a closure display class hoisted into the state machine: its fields are captured variables
                    Flatten([("CS$<>8__locals", fv)], reader, frame, output, captured: true, top: false);
                    continue;
                }
                string? local = field switch
                {
                    "<>4__this" => "this",
                    _ when field.StartsWith("<>") => null,                       // state, builder, awaiters
                    _ when field.StartsWith('<') && field.Contains(">5__") => field[1..field.IndexOf('>')], // hoisted local
                    _ when field.StartsWith('<') => null,
                    _ => field,                                                   // parameter / captured variable
                };
                if (local == null) continue;
                if (scopes != null && field.StartsWith('<') && field.Contains(">5__")
                    && int.TryParse(field[(field.IndexOf(">5__") + 4)..], out var slot) && slot >= 1 && slot <= scopes.Count)
                {
                    var (st, len) = scopes[slot - 1];
                    if (len > 0 && (frame!.ILOffset < st || frame.ILOffset >= st + len)) continue; // out of scope here
                }
                if (local == "this" && reader.TypeFullName(fv)?.Contains('<') == true)
                {
                    // nested: a lambda inside a lambda, or an async lambda: keep flattening
                    Flatten([("this", fv)], reader, frame, output, fieldsAreCaptured, top: false);
                    continue;
                }
                output.Add((local, fv, fieldsAreCaptured && local != "this"));
            }
        }
    }

    // Arguments first (as the IDEs show them), then named locals in slot order.
    public static List<(string Name, ICorDebugValue Value)> FrameVariables(FrameInfo f)
    {
        var result = new List<(string, ICorDebugValue)>();
        if (f.ILFrame == null || f.Symbols == null) return result;
        var (_, isStatic, ps) = f.Symbols.Method(f.MethodToken);
        if (HR.Ok(f.ILFrame.EnumerateArguments(out var args)) && args != null)
        {
            int i = 0;
            while (HR.Ok(args.Next(1, out var v, out var got)) && got == 1)
            {
                string name = !isStatic ? (i == 0 ? "this" : ps.ElementAtOrDefault(i - 1) ?? $"arg{i}") : ps.ElementAtOrDefault(i) ?? $"arg{i}";
                if (v != null) result.Add((name, v));
                i++;
            }
        }
        var names = f.Symbols.LocalNames(f.MethodToken, f.ILOffset);
        if (HR.Ok(f.ILFrame.EnumerateLocalVariables(out var locals)) && locals != null)
        {
            int slot = 0;
            while (HR.Ok(locals.Next(1, out var v, out var got)) && got == 1)
            {
                if (v != null && names.TryGetValue(slot, out var name)) result.Add((name, v));
                slot++;
            }
        }
        return result;
    }
}
