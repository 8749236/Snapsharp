// snap — save the debugger's view (call stack + locals) at breakpoints to JSON, view it later.
// Drives netcoredbg (https://github.com/Samsung/netcoredbg) through its GDB/MI interface.
//
//   snap run  <app.dll> --break File.cs:LINE [--break ...] [options] [-- app args...]
//   snap view <snapshot.json> [--hit N]
//
// Why MI and not DAP: netcoredbg's MI interface accepts --evalFlags 128, which turns off
// implicit function evaluation (property getters). Over DAP every expanded property getter
// runs inside the debuggee, side effects included.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Snap;

static class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 0) return Usage();
        try
        {
            return args[0] switch
            {
                "run" => RunCommand.Execute(args[1..]),
                "view" => ViewCommand.Execute(args[1..]),
                _ => Usage(),
            };
        }
        catch (SnapException e)
        {
            Console.Error.WriteLine($"snap: {e.Message}");
            return 2;
        }
    }

    static int Usage()
    {
        Console.Error.WriteLine("""
            usage:
              snap run  <app.dll> --break File.cs:LINE [--break ...] [options] [-- app args...]
              snap view <snapshot.json> [--hit N]

            run options:
              --out FILE          output file (default: snap-<timestamp>.json)
              --hits N            stop capturing after N breakpoint hits, then let the app finish (default 20)
              --depth N           how deep to expand objects (default 3)
              --frames N          capture locals for the top N stack frames (default 3; whole stack is always listed)
              --max-children N    max children per object/array (default 50)
              --props             also evaluate property getters (runs code inside the app — side effects!)
              --netcoredbg PATH   path to netcoredbg (default: $NETCOREDBG, then PATH)
              --dotnet PATH       path to dotnet host (default: dotnet on PATH)
            """);
        return 1;
    }
}

class SnapException(string message) : Exception(message);

// ---------------------------------------------------------------------------------------------
// run
// ---------------------------------------------------------------------------------------------

static class RunCommand
{
    const int NoFuncEval = 128; // netcoredbg EvalFlags: disable implicit function evaluation

    public static int Execute(string[] args)
    {
        string? dll = null, outFile = null, ncdbPath = null, dotnetPath = null;
        var breaks = new List<string>();
        var appArgs = new List<string>();
        int hits = 20, depth = 3, frames = 3, maxChildren = 50;
        bool props = false;

        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new SnapException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--break": breaks.Add(Next()); break;
                case "--out": outFile = Next(); break;
                case "--hits": hits = int.Parse(Next()); break;
                case "--depth": depth = int.Parse(Next()); break;
                case "--frames": frames = int.Parse(Next()); break;
                case "--max-children": maxChildren = int.Parse(Next()); break;
                case "--props": props = true; break;
                case "--netcoredbg": ncdbPath = Next(); break;
                case "--dotnet": dotnetPath = Next(); break;
                case "--": appArgs.AddRange(args[(i + 1)..]); i = args.Length; break;
                default:
                    if (dll == null && !args[i].StartsWith("--")) dll = args[i];
                    else throw new SnapException($"unknown option {args[i]}");
                    break;
            }
        }
        if (dll == null) throw new SnapException("missing <app.dll>");
        if (breaks.Count == 0) throw new SnapException("need at least one --break File.cs:LINE");
        dll = Path.GetFullPath(dll);
        if (!File.Exists(dll)) throw new SnapException($"not found: {dll}");

        ncdbPath ??= Environment.GetEnvironmentVariable("NETCOREDBG") ?? FindOnPath("netcoredbg")
            ?? throw new SnapException("netcoredbg not found (use --netcoredbg or set NETCOREDBG)");
        dotnetPath ??= FindOnPath("dotnet") ?? throw new SnapException("dotnet not found on PATH (use --dotnet)");
        outFile ??= $"snap-{DateTime.Now:yyyyMMdd-HHmmss}.json";

        var evalFlags = props ? 0 : NoFuncEval;
        var hitsArr = new JsonArray();
        var sourceFiles = new SortedSet<string>();

        using var mi = new MiSession(ncdbPath, Path.GetDirectoryName(dll)!);
        mi.Command($"-file-exec-and-symbols {MiQuote(dotnetPath)}");
        mi.Command($"-exec-arguments {string.Join(' ', new[] { dll }.Concat(appArgs).Select(MiQuote))}");
        var bpNames = new Dictionary<string, string>();
        foreach (var b in breaks)
        {
            var r = mi.Command($"-break-insert {MiQuote(b)}");
            var num = (r.Results.GetValueOrDefault("bkpt") as MiTuple)?.Str("number") ?? "?";
            bpNames[num] = b;
        }

        mi.Command("-exec-run");
        int captured = 0;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var stop = mi.WaitForStop();
            var reason = stop.Str("reason");
            if (reason == "exited" || reason == "exited-normally" || reason == "exited-signalled")
            {
                Console.Error.WriteLine($"snap: program exited (code {stop.Str("exit-code") ?? "?"})");
                break;
            }
            if (reason == "breakpoint-hit")
            {
                captured++;
                var t0 = sw.ElapsedMilliseconds;
                var hit = CaptureHit(mi, stop, captured, bpNames, depth, frames, maxChildren, evalFlags, sourceFiles);
                hitsArr.Add(hit);
                Console.Error.WriteLine($"snap: captured hit {captured} at {hit["location"]} ({sw.ElapsedMilliseconds - t0} ms)");
                if (captured >= hits)
                {
                    Console.Error.WriteLine($"snap: reached --hits {hits}, removing breakpoints and letting the app finish");
                    foreach (var n in bpNames.Keys) mi.Command($"-break-delete {n}");
                }
            }
            // entry-point-hit, exception, signal, end-stepping-range, ...: just keep going
            mi.Command("-exec-continue");
        }

        var doc = new JsonObject
        {
            ["tool"] = "snap",
            ["formatVersion"] = 1,
            ["createdAt"] = DateTimeOffset.Now.ToString("o"),
            ["program"] = new JsonObject { ["path"] = dll, ["sha256"] = Sha256(dll), ["args"] = ToJsonArray(appArgs) },
            ["git"] = GitInfo(Path.GetDirectoryName(dll)!),
            ["settings"] = new JsonObject
            {
                ["breakpoints"] = ToJsonArray(breaks),
                ["depth"] = depth, ["frames"] = frames, ["maxChildren"] = maxChildren, ["propertyEval"] = props,
            },
            ["sources"] = new JsonObject(sourceFiles.Where(File.Exists)
                .Select(f => KeyValuePair.Create(f, (JsonNode?)JsonValue.Create(Sha256(f))))),
            ["hits"] = hitsArr,
        };
        File.WriteAllText(outFile, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.Error.WriteLine($"snap: wrote {captured} hit(s) to {Path.GetFullPath(outFile)}");
        return 0;
    }

    static JsonObject CaptureHit(MiSession mi, MiTuple stop, int index, Dictionary<string, string> bpNames,
        int depth, int maxFrames, int maxChildren, int evalFlags, SortedSet<string> sourceFiles)
    {
        var thread = stop.Str("thread-id") ?? throw new SnapException("stop without thread-id");
        var stack = mi.Command($"-stack-list-frames --thread {thread}").Results.GetValueOrDefault("stack") as List<object?> ?? [];
        var framesJson = new JsonArray();
        foreach (var f in stack.OfType<MiTuple>())
        {
            int level = int.Parse(f.Str("level") ?? "0");
            var file = f.Str("fullname") ?? f.Str("file");
            if (file != null) sourceFiles.Add(file);
            var fj = new JsonObject
            {
                ["level"] = level,
                ["function"] = f.Str("func"),
                ["file"] = file,
                ["line"] = int.TryParse(f.Str("line"), out var ln) ? ln : null,
            };
            if (level < maxFrames && file != null) // frames without source (framework code) get no locals
            {
                var locals = new JsonArray();
                var vars = mi.Command($"-stack-list-variables --thread {thread} --frame {level} --no-values")
                    .Results.GetValueOrDefault("variables") as List<object?> ?? [];
                foreach (var v in vars.OfType<MiTuple>())
                {
                    var name = v.Str("name");
                    if (name == null) continue;
                    var created = mi.TryCommand($"-var-create - * {MiQuote(name)} --thread {thread} --frame {level} --evalFlags {evalFlags}");
                    if (created == null) { locals.Add(new JsonObject { ["name"] = name, ["error"] = "could not read" }); continue; }
                    // No -var-delete: netcoredbg 3.2 names new variable objects "var<count+1>", so deleting a
                    // root (which leaves its children behind) makes the next name collide with a live child.
                    locals.Add(BuildNode(mi, created.Results, name, depth, maxChildren, evalFlags));
                }
                fj["locals"] = locals;
            }
            framesJson.Add(fj);
        }
        var top = stack.OfType<MiTuple>().FirstOrDefault();
        return new JsonObject
        {
            ["index"] = index,
            ["time"] = DateTimeOffset.Now.ToString("o"),
            ["breakpoint"] = bpNames.GetValueOrDefault(stop.Str("bkptno") ?? "", stop.Str("bkptno") ?? "?"),
            ["location"] = top == null ? "?" : $"{Path.GetFileName(top.Str("fullname") ?? top.Str("file") ?? "?")}:{top.Str("line")}",
            ["threadId"] = thread,
            ["frames"] = framesJson,
        };
    }

    // Builds a JSON node for one MI variable object and (recursively) its children.
    static JsonObject BuildNode(MiSession mi, MiTuple v, string displayName, int depthLeft, int maxChildren, int evalFlags)
    {
        var value = v.Str("value") ?? "";
        var type = v.Str("type") ?? "";
        var node = new JsonObject { ["name"] = displayName, ["type"] = type, ["value"] = value };

        // With implicit func eval disabled, netcoredbg reports property getters as value "<error>" with no type.
        if (evalFlags != 0 && value == "<error>" && type == "")
        {
            node["value"] = null;
            node["notEvaluated"] = "property getter (run with --props to evaluate)";
            return node;
        }

        int numChild = int.TryParse(v.Str("numchild"), out var n) ? n : 0;
        if (numChild == 0 || value == "null") return node;
        if (depthLeft <= 0) { node["truncated"] = "depth"; return node; }

        var varName = v.Str("name")!;
        var res = mi.TryCommand($"-var-list-children --all-values --evalFlags {evalFlags} {varName} 0 {maxChildren}");
        if (res == null) { node["error"] = "could not expand"; return node; }

        var kids = (res.Results.GetValueOrDefault("children") as List<object?> ?? []).OfType<MiTuple>().ToList();

        // List<T>: show the logical items (_items[0.._size)) instead of the raw backing array.
        if (type.StartsWith("System.Collections.Generic.List<"))
        {
            var items = kids.FirstOrDefault(k => k.Str("exp") == "_items");
            var size = kids.FirstOrDefault(k => k.Str("exp") == "_size");
            if (items != null && size != null && int.TryParse(size.Str("value"), out var count))
            {
                node["count"] = count;
                var itemsRes = mi.TryCommand($"-var-list-children --all-values --evalFlags {evalFlags} {items.Str("name")} 0 {Math.Min(count, maxChildren)}");
                var arr = new JsonArray();
                foreach (var k in (itemsRes?.Results.GetValueOrDefault("children") as List<object?> ?? []).OfType<MiTuple>())
                    arr.Add(BuildNode(mi, k, k.Str("exp") ?? "?", depthLeft - 1, maxChildren, evalFlags));
                node["children"] = arr;
                if (count > maxChildren) node["truncated"] = $"{count - maxChildren} more items";
                return node;
            }
        }

        // Dictionary<K,V>: show live entries (_entries[0.._count) with next >= -1) as [key] = value.
        if (type.StartsWith("System.Collections.Generic.Dictionary<"))
        {
            var entries = kids.FirstOrDefault(k => k.Str("exp") == "_entries");
            var cnt = kids.FirstOrDefault(k => k.Str("exp") == "_count");
            var free = kids.FirstOrDefault(k => k.Str("exp") == "_freeCount");
            if (entries != null && cnt != null && int.TryParse(cnt.Str("value"), out var used))
            {
                int.TryParse(free?.Str("value"), out var freeCount);
                node["count"] = used - freeCount;
                var arr = new JsonArray();
                if (entries.Str("value") != "null")
                {
                    var entRes = mi.TryCommand($"-var-list-children --all-values --evalFlags {evalFlags} {entries.Str("name")} 0 {Math.Min(used, maxChildren)}");
                    foreach (var e in (entRes?.Results.GetValueOrDefault("children") as List<object?> ?? []).OfType<MiTuple>())
                    {
                        var fields = (mi.TryCommand($"-var-list-children --all-values --evalFlags {evalFlags} {e.Str("name")}")
                            ?.Results.GetValueOrDefault("children") as List<object?> ?? []).OfType<MiTuple>().ToList();
                        var next = fields.FirstOrDefault(f => f.Str("exp") == "next");
                        var key = fields.FirstOrDefault(f => f.Str("exp") == "key");
                        var val = fields.FirstOrDefault(f => f.Str("exp") == "value");
                        if (key == null || val == null) continue;
                        if (int.TryParse(next?.Str("value"), out var nx) && nx < -1) continue; // free slot
                        var entryNode = BuildNode(mi, val, $"[{key.Str("value")}]", depthLeft - 1, maxChildren, evalFlags);
                        if (key.Str("numchild") is string kn && kn != "0" && key.Str("value") != "null")
                            entryNode["key"] = BuildNode(mi, key, "key", depthLeft - 1, maxChildren, evalFlags);
                        arr.Add(entryNode);
                    }
                }
                node["children"] = arr;
                if (used > maxChildren) node["truncated"] = $"{used - maxChildren} more entries";
                return node;
            }
        }

        var children = new JsonArray();
        foreach (var k in kids)
        {
            var exp = k.Str("exp") ?? "?";
            children.Add(BuildNode(mi, k, exp, depthLeft - 1, maxChildren, evalFlags));
        }
        node["children"] = children;
        if (res.Results.Str("has_more") == "1") node["truncated"] = $"more than {maxChildren} children";
        return node;
    }

    static string MiQuote(string s) =>
        s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || "/._-:+".Contains(c))
            ? s
            : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    static string? FindOnPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var name in OperatingSystem.IsWindows() ? new[] { exe + ".exe", exe } : new[] { exe })
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        return null;
    }

    static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    static JsonArray ToJsonArray(IEnumerable<string> xs) => new(xs.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    static JsonNode? GitInfo(string dir)
    {
        string? Git(string a)
        {
            try
            {
                var psi = new ProcessStartInfo("git", a) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
                using var p = Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                return p.ExitCode == 0 ? o : null;
            }
            catch { return null; }
        }
        var commit = Git("rev-parse HEAD");
        if (commit == null) return null;
        return new JsonObject { ["commit"] = commit, ["dirty"] = (Git("status --porcelain") ?? "") != "" };
    }
}

// ---------------------------------------------------------------------------------------------
// view
// ---------------------------------------------------------------------------------------------

static class ViewCommand
{
    public static int Execute(string[] args)
    {
        string? file = null; int? onlyHit = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--hit" && i + 1 < args.Length) onlyHit = int.Parse(args[++i]);
            else file ??= args[i];
        }
        if (file == null) throw new SnapException("missing <snapshot.json>");
        var doc = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new SnapException("not a snap file");

        var prog = doc["program"];
        Console.WriteLine($"program : {prog?["path"]} {string.Join(' ', prog?["args"]?.AsArray().Select(a => a?.ToString()) ?? [])}");
        Console.WriteLine($"captured: {doc["createdAt"]}" + (doc["git"] is JsonObject g ? $"   git {g["commit"]?.ToString()[..10]}{((bool?)g["dirty"] == true ? " (dirty)" : "")}" : ""));
        if (prog?["path"]?.ToString() is string p && File.Exists(p) && prog["sha256"]?.ToString() is string h
            && !string.Equals(h, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))), StringComparison.OrdinalIgnoreCase))
            Console.WriteLine("warning : the program binary has changed since this snapshot was taken");
        foreach (var (src, hash) in doc["sources"]?.AsObject() ?? new JsonObject())
            if (File.Exists(src) && !string.Equals(hash?.ToString(), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(src))), StringComparison.OrdinalIgnoreCase))
                Console.WriteLine($"warning : source changed since snapshot: {src}  (line numbers may be stale)");

        foreach (var hit in doc["hits"]?.AsArray() ?? [])
        {
            if (onlyHit != null && (int?)hit?["index"] != onlyHit) continue;
            Console.WriteLine();
            Console.WriteLine($"=== hit {hit?["index"]}  {hit?["breakpoint"]}  thread {hit?["threadId"]}  {hit?["time"]}");
            foreach (var f in hit?["frames"]?.AsArray() ?? [])
            {
                var loc = f?["file"] is null ? "[no source]" : $"{Path.GetFileName(f["file"]!.ToString())}:{f["line"]}";
                Console.WriteLine($"#{f?["level"]}  {f?["function"]}  {loc}");
                foreach (var l in f?["locals"]?.AsArray() ?? []) Print(l!, 1);
            }
        }
        return 0;
    }

    static void Print(JsonNode n, int indent)
    {
        var pad = new string(' ', indent * 3);
        var type = n["type"]?.ToString();
        var value = n["value"]?.ToString();
        string line;
        if (n["error"] != null) line = $"{n["name"]} = <{n["error"]}>";
        else if (string.IsNullOrEmpty(type) && string.IsNullOrEmpty(value)) line = $"{n["name"]}";
        else line = $"{n["name"]}{(string.IsNullOrEmpty(type) ? "" : " : " + type)} = {value}" + (n["count"] != null ? $"  (Count = {n["count"]})" : "");
        if (n["truncated"] != null) line += $"   … {n["truncated"]}";
        Console.WriteLine(pad + line);
        if (n["key"] is JsonNode key) Print(key, indent + 1);

        var children = n["children"]?.AsArray().Where(c => c != null).Select(c => c!).ToList() ?? [];
        foreach (var c in children.Where(c => c["notEvaluated"] == null)) Print(c, indent + 1);
        // Collapse property getters that were not evaluated into one line; hide explicit interface implementations.
        var skipped = children.Where(c => c["notEvaluated"] != null).Select(c => c["name"]!.ToString()).ToList();
        var shown = skipped.Where(s => !s.Contains('.')).ToList();
        if (skipped.Count > 0)
            Console.WriteLine(pad + "   " + $"(properties not evaluated: {(shown.Count > 0 ? string.Join(", ", shown) : "")}"
                + (skipped.Count > shown.Count ? $"{(shown.Count > 0 ? " " : "")}+{skipped.Count - shown.Count} interface impls" : "") + ")");
    }
}

// ---------------------------------------------------------------------------------------------
// GDB/MI plumbing
// ---------------------------------------------------------------------------------------------

record MiResult(string Class, MiTuple Results);

class MiTuple : Dictionary<string, object?>
{
    public string? Str(string key) => TryGetValue(key, out var v) ? v as string : null;
}

sealed class MiSession : IDisposable
{
    readonly Process _proc;
    readonly BlockingCollection<string> _results = new();
    readonly BlockingCollection<string> _stops = new();
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public MiSession(string netcoredbg, string workDir)
    {
        var psi = new ProcessStartInfo(netcoredbg, "--interpreter=mi")
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = false,
            UseShellExecute = false,
        };
        _proc = Process.Start(psi) ?? throw new SnapException("failed to start netcoredbg");
        new Thread(ReadLoop) { IsBackground = true }.Start();
    }

    void ReadLoop()
    {
        string? line;
        while ((line = _proc.StandardOutput.ReadLine()) != null)
        {
            if (line.StartsWith('^')) _results.Add(line);
            else if (line.StartsWith("*stopped")) _stops.Add(line);
            else if (line.StartsWith("=message,"))  // debuggee stdout/stderr arrives as =message,text="..."
            {
                var text = MiParser.ParseRecord(line[1..]).Results.Str("text");
                if (text != null) foreach (var l in text.TrimEnd('\n').Split('\n')) Console.Error.WriteLine("[app] " + l);
            }
            else if (line.StartsWith("(gdb)") || line.StartsWith('=') || line.StartsWith('*') || line.StartsWith('&')) { }
            else if (line.StartsWith('~') || line.StartsWith('@')) Console.Error.Write(MiParser.ParseCString(line, 1).value);
            else Console.Error.WriteLine("[app] " + line); // debuggee output passes through
        }
        _results.CompleteAdding(); _stops.CompleteAdding();
    }

    public MiResult Command(string cmd) =>
        TryCommand(cmd, out var r) ?? throw new SnapException($"netcoredbg: {cmd} -> {r}");

    public MiResult? TryCommand(string cmd) => TryCommand(cmd, out _);

    MiResult? TryCommand(string cmd, out string raw)
    {
        _proc.StandardInput.WriteLine(cmd);
        _proc.StandardInput.Flush();
        if (!_results.TryTake(out raw!, Timeout)) throw new SnapException($"timeout waiting for reply to: {cmd}");
        var r = MiParser.ParseRecord(raw[1..]);
        return r.Class is "done" or "running" or "connected" or "exit" ? r : null;
    }

    public MiTuple WaitForStop()
    {
        if (!_stops.TryTake(out var line, TimeSpan.FromMinutes(30)))
            throw new SnapException("timeout waiting for the program to stop or exit");
        return MiParser.ParseRecord(line[1..]).Results;
    }

    public void Dispose()
    {
        try { _proc.StandardInput.WriteLine("-gdb-exit"); _proc.StandardInput.Flush(); } catch { }
        if (!_proc.WaitForExit(5000)) try { _proc.Kill(true); } catch { }
        _proc.Dispose();
    }
}

static class MiParser
{
    // "done,name=\"var1\",children=[child={...}]"  ->  MiResult("done", {name: "var1", children: [...]})
    public static MiResult ParseRecord(string s)
    {
        int i = 0;
        while (i < s.Length && s[i] != ',') i++;
        var cls = s[..i];
        var t = new MiTuple();
        while (i < s.Length && s[i] == ',') { i++; var (k, v) = ParseResult(s, ref i); t[k] = v; }
        return new MiResult(cls, t);
    }

    static (string, object?) ParseResult(string s, ref int i)
    {
        int start = i;
        while (i < s.Length && s[i] != '=') i++;
        var key = s[start..i];
        i++; // '='
        return (key, ParseValue(s, ref i));
    }

    static object? ParseValue(string s, ref int i)
    {
        if (i >= s.Length) return null;
        switch (s[i])
        {
            case '"':
                var (str, end) = ParseCString(s, i);
                i = end;
                return str;
            case '{':
                {
                    i++;
                    var t = new MiTuple();
                    while (i < s.Length && s[i] != '}')
                    {
                        var (k, v) = ParseResult(s, ref i);
                        t[k] = v;
                        if (i < s.Length && s[i] == ',') i++;
                    }
                    i++;
                    return t;
                }
            case '[':
                {
                    i++;
                    var list = new List<object?>();
                    while (i < s.Length && s[i] != ']')
                    {
                        // list items are either values or key=value results (we keep just the value)
                        if (s[i] is '"' or '{' or '[') list.Add(ParseValue(s, ref i));
                        else list.Add(ParseResult(s, ref i).Item2);
                        if (i < s.Length && s[i] == ',') i++;
                    }
                    i++;
                    return list;
                }
            default:
                int st = i;
                while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']') i++;
                return s[st..i];
        }
    }

    public static (string value, int end) ParseCString(string s, int i)
    {
        var sb = new StringBuilder();
        i++; // opening quote
        while (i < s.Length && s[i] != '"')
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                sb.Append(s[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '0' => '\0', _ => s[i] });
            }
            else sb.Append(s[i]);
            i++;
        }
        return (sb.ToString(), i + 1);
    }
}
