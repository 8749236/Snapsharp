// snap — save what the debugger shows at a breakpoint or exception (call stack, locals, watches, threads)
// as AI-readable JSON, and view it later. Drives netcoredbg (https://github.com/Samsung/netcoredbg) over GDB/MI.
//
//   snap run  <app.dll> [--break File.cs:LINE ...] [--on-exception [Type,...]] [options] [-- app args...]
//   snap view <snapshot.json> [--hit N] [--json]
//   snap diff <snapshot.json> [<other.json>] --hit A --hit B
//
// What gets captured for an object (the "safe by default, whitelist the rest" rule):
//   * public fields
//   * public auto-properties: a <Name>k__BackingField exists AND the getter is [CompilerGenerated].
//     Such a getter is just `return field;`, so evaluating it cannot have side effects.
//   * List<T>, Dictionary<K,V> and arrays are read through their internal storage.
// Everything else is skipped: private members, hand-written getters (their names are listed in
// "$notEvaluated" so you know what exists), and therefore most framework types (Task.Result, Lazy.Value, ...).
// Anything skipped can still be captured explicitly with --watch EXPR (evaluated with getters enabled).

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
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
                "diff" => DiffCommand.Execute(args[1..]),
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
              snap run  <app.dll> [--break File.cs:LINE ...] [--on-exception [Type,...]] [options] [-- app args...]
              snap view <snapshot.json> [--hit N] [--json]
              snap diff <snapshot.json> [<other.json>] --hit A --hit B

            triggers (at least one):
              --break File.cs:LINE   capture when this line is hit (repeatable)
              --on-exception [T,..]  capture when an exception is thrown (first chance); optionally only these types

            what to capture:
              --watch EXPR           extra expression evaluated at every capture, getters allowed (repeatable)
              --frames N             locals for the top N frames of the stopped thread (default 3)
              --budget N             max JSON characters per variable, expanded breadth-first (default 2000)
              --max-string N         truncate strings to N chars + "…TRUNCATED" (default 1000)
              --max-children N       max items per collection (default 50)
              --depth N              hard limit on nesting depth (default 6)
              --no-eval              never run any getter, not even auto-properties

            other:
              --hits N               stop capturing after N captures, then let the app finish (default 20)
              --out FILE             output file (default: snap-<timestamp>.json)
              --netcoredbg PATH      path to netcoredbg (default: $NETCOREDBG, then PATH)
              --dotnet PATH          path to dotnet host (default: dotnet on PATH)
              --engine E             cordebug (default: ICorDebug directly, never runs getters, supports .NET Framework)
                                     or netcoredbg (drives netcoredbg over MI; evaluates auto-property getters)
              --dbgshim PATH         dbgshim library for the cordebug engine (default: $DBGSHIM, next to netcoredbg)
              --framework            treat the program as .NET Framework (auto-detected: .exe without runtimeconfig.json)
            """);
        return 1;
    }
}

class SnapException(string message) : Exception(message);

record Settings(int Frames, int Budget, int MaxString, int MaxChildren, int Depth, bool NoEval, List<string> Watches);

// ---------------------------------------------------------------------------------------------
// run
// ---------------------------------------------------------------------------------------------

static class RunCommand
{
    public static int Execute(string[] args)
    {
        string? dll = null, outFile = null, ncdbPath = null, dotnetPath = null, onException = null, dbgshim = null;
        string engine = "cordebug";
        bool? framework = null;
        var breaks = new List<string>();
        var watches = new List<string>();
        var appArgs = new List<string>();
        int hits = 20, depth = 6, frames = 3, maxChildren = 50, budget = 2000, maxString = 1000;
        bool noEval = false;

        for (int i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new SnapException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "--break": breaks.Add(Next()); break;
                case "--watch": watches.Add(Next()); break;
                case "--on-exception":
                    onException = i + 1 < args.Length && !args[i + 1].StartsWith("--") && !args[i + 1].EndsWith(".dll") ? args[++i] : "*";
                    break;
                case "--out": outFile = Next(); break;
                case "--hits": hits = int.Parse(Next()); break;
                case "--depth": depth = int.Parse(Next()); break;
                case "--frames": frames = int.Parse(Next()); break;
                case "--budget": budget = int.Parse(Next()); break;
                case "--max-string": maxString = int.Parse(Next()); break;
                case "--max-children": maxChildren = int.Parse(Next()); break;
                case "--no-eval": noEval = true; break;
                case "--netcoredbg": ncdbPath = Next(); break;
                case "--dotnet": dotnetPath = Next(); break;
                case "--engine": engine = Next(); break;
                case "--dbgshim": dbgshim = Next(); break;
                case "--framework": framework = true; break;
                case "--": appArgs.AddRange(args[(i + 1)..]); i = args.Length; break;
                default:
                    if (dll == null && !args[i].StartsWith("--")) dll = args[i];
                    else throw new SnapException($"unknown option {args[i]}");
                    break;
            }
        }
        if (dll == null) throw new SnapException("missing <app.dll>");
        if (breaks.Count == 0 && onException == null) throw new SnapException("need --break File.cs:LINE and/or --on-exception");
        dll = Path.GetFullPath(dll);
        if (!File.Exists(dll)) throw new SnapException($"not found: {dll}");

        if (engine is not ("cordebug" or "netcoredbg")) throw new SnapException("--engine must be cordebug or netcoredbg");
        // .NET Framework programs are .exe files without a runtimeconfig.json next to them.
        framework ??= dll.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json"));
        if (framework == true && engine == "netcoredbg") throw new SnapException("netcoredbg cannot debug .NET Framework programs; use --engine cordebug");
        outFile ??= $"snap-{DateTime.Now:yyyyMMdd-HHmmss}.json";

        var settings = new Settings(frames, budget, maxString, maxChildren, depth, noEval, watches);
        JsonArray hitsArr;
        SortedSet<string> sourceFiles;
        int captured;
        if (engine == "cordebug")
        {
            var cor = new Snap.CorDebug.CorEngine(new Snap.CorDebug.CorOptions(dll, appArgs, framework == true, breaks, onException,
                hits, settings, dbgshim, dotnetPath));
            captured = cor.Run();
            Console.Error.WriteLine("snap: program exited");
            hitsArr = cor.Hits;
            sourceFiles = cor.SourceFiles;
        }
        else
            (hitsArr, sourceFiles, captured) = RunNetcoredbg(dll, appArgs, breaks, onException, hits, settings, ncdbPath, dotnetPath);

        WriteDoc(outFile, dll, appArgs, breaks, onException, watches, settings, engine, hitsArr, sourceFiles, captured);
        return 0;
    }

    static (JsonArray, SortedSet<string>, int) RunNetcoredbg(string dll, List<string> appArgs, List<string> breaks, string? onException,
        int hits, Settings settings, string? ncdbPath, string? dotnetPath)
    {
        ncdbPath ??= Environment.GetEnvironmentVariable("NETCOREDBG") ?? Util.FindOnPath("netcoredbg")
            ?? throw new SnapException("netcoredbg not found (use --netcoredbg or set NETCOREDBG)");
        dotnetPath ??= Util.FindOnPath("dotnet") ?? throw new SnapException("dotnet not found on PATH (use --dotnet)");
        var rules = new TypeRules(dll);
        var hitsArr = new JsonArray();
        var sourceFiles = new SortedSet<string>();
        using var mi = new MiSession(ncdbPath, Path.GetDirectoryName(dll)!);
        mi.Command($"-file-exec-and-symbols {Util.MiQuote(dotnetPath)}");
        mi.Command($"-exec-arguments {string.Join(' ', new[] { dll }.Concat(appArgs).Select(Util.MiQuote))}");
        var bpNames = new Dictionary<string, string>();
        foreach (var b in breaks)
        {
            var r = mi.Command($"-break-insert {Util.MiQuote(b)}");
            var bkpt = r.Results.GetValueOrDefault("bkpt") as MiTuple;
            bpNames[bkpt?.Str("number") ?? "?"] = b;
        }
        string? exceptionBp = null;
        // netcoredbg only matches full type names, so stop on every exception and filter here
        // ("InvalidOperationException" matches "System.InvalidOperationException").
        var exceptionFilter = onException is null or "*" ? null : onException.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (onException != null)
        {
            var r = mi.Command("-break-exception-insert throw *");
            exceptionBp = (r.Results.GetValueOrDefault("bkpt") as MiTuple)?.Str("number");
        }
        bool Wanted(MiTuple stop)
        {
            if (stop.Str("reason") != "exception-received") return true;
            if (exceptionFilter == null) return true;
            var name = stop.Str("exception-name") ?? "";
            return exceptionFilter.Any(f => name == f || name.EndsWith("." + f));
        }

        var capturer = new Capturer(mi, rules, settings);
        mi.Command("-exec-run");
        int captured = 0;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var stop = mi.WaitForStop();
            var reason = stop.Str("reason");
            if (reason is "exited" or "exited-normally" or "exited-signalled")
            {
                Console.Error.WriteLine($"snap: program exited (code {stop.Str("exit-code") ?? "?"})");
                break;
            }
            if (captured < hits && reason is "breakpoint-hit" or "exception-received" && Wanted(stop))
            {
                captured++;
                var t0 = sw.ElapsedMilliseconds;
                var hit = capturer.CaptureHit(stop, captured, bpNames, sourceFiles);
                hitsArr.Add(hit);
                Console.Error.WriteLine($"snap: captured #{captured} ({hit["trigger"]}) at {hit["location"]} in {sw.ElapsedMilliseconds - t0} ms");
                if (captured >= hits)
                {
                    Console.Error.WriteLine($"snap: reached --hits {hits}, removing breakpoints and letting the app finish");
                    foreach (var n in bpNames.Keys) mi.TryCommand($"-break-delete {n}");
                    if (exceptionBp != null) mi.TryCommand($"-break-exception-delete {exceptionBp}");
                }
            }
            mi.Command("-exec-continue");
        }
        return (hitsArr, sourceFiles, captured);
    }

    static void WriteDoc(string outFile, string dll, List<string> appArgs, List<string> breaks, string? onException, List<string> watches,
        Settings st, string engine, JsonArray hitsArr, SortedSet<string> sourceFiles, int captured)
    {
        var doc = new JsonObject
        {
            ["tool"] = "snap",
            ["formatVersion"] = 2,
            ["createdAt"] = DateTimeOffset.Now.ToString("o"),
            ["program"] = new JsonObject { ["path"] = dll, ["sha256"] = Util.Sha256(dll), ["args"] = Util.ToJsonArray(appArgs) },
            ["git"] = Util.GitInfo(Path.GetDirectoryName(dll)!),
            ["settings"] = new JsonObject
            {
                ["breakpoints"] = Util.ToJsonArray(breaks),
                ["onException"] = onException,
                ["watches"] = Util.ToJsonArray(watches),
                ["engine"] = engine,
                ["frames"] = st.Frames, ["budget"] = st.Budget, ["maxString"] = st.MaxString,
                ["maxChildren"] = st.MaxChildren, ["depth"] = st.Depth, ["noEval"] = st.NoEval,
            },
            ["sources"] = new JsonObject(sourceFiles.Where(File.Exists)
                .Select(f => KeyValuePair.Create(f, (JsonNode?)JsonValue.Create(Util.Sha256(f))))),
            ["hits"] = hitsArr,
        };
        File.WriteAllText(outFile, doc.ToJsonString(Util.JsonIndented));
        Console.Error.WriteLine($"snap: wrote {captured} capture(s) to {Path.GetFullPath(outFile)}");
        if (captured == 0)
            Console.Error.WriteLine("snap: nothing was captured: check the breakpoint file name/line (the code must be reached), or the exception filter");
    }
}

// ---------------------------------------------------------------------------------------------
// capture: turns debugger state into compact JSON values
// ---------------------------------------------------------------------------------------------

sealed class Capturer(MiSession mi, TypeRules rules, Settings s)
{
    const int NoFuncEval = 128; // netcoredbg EvalFlags: disable implicit function evaluation (found empirically)

    public JsonObject CaptureHit(MiTuple stop, int index, Dictionary<string, string> bpNames, SortedSet<string> sourceFiles)
    {
        var thread = stop.Str("thread-id") ?? throw new SnapException("stop without thread-id");
        var trigger = stop.Str("reason") == "exception-received" ? "exception" : "breakpoint";
        var stack = Frames(thread);

        var framesJson = new JsonArray();
        int userFrames = 0, external = 0;
        string? externalTop = null;
        void FlushExternal()
        {
            if (external == 0) return;
            framesJson.Add(new JsonObject { ["externalCode"] = external, ["top"] = externalTop });
            external = 0; externalTop = null;
        }
        foreach (var f in stack)
        {
            int level = int.Parse(f.Str("level") ?? "0");
            var file = f.Str("fullname") ?? f.Str("file");
            if (file == null) { if (external++ == 0) externalTop = f.Str("func"); continue; } // fold "External Code"
            FlushExternal();
            sourceFiles.Add(file);
            var fj = new JsonObject
            {
                ["level"] = level,
                ["function"] = f.Str("func"),
                ["file"] = file,
                ["line"] = int.TryParse(f.Str("line"), out var ln) ? ln : null,
            };
            if (userFrames++ < s.Frames) // --frames counts frames with source
            {
                var locals = new JsonObject();
                var vars = mi.Command($"-stack-list-variables --thread {thread} --frame {level} --no-values")
                    .Results.GetValueOrDefault("variables") as List<object?> ?? [];
                foreach (var v in vars.OfType<MiTuple>())
                    if (v.Str("name") is string name && !(name == "$exception" && userFrames > 1))
                        locals[name] = CaptureRoot(name, thread, level, NoFuncEval);
                fj["locals"] = locals;
            }
            framesJson.Add(fj);
        }
        FlushExternal();

        var hit = new JsonObject
        {
            ["index"] = index,
            ["trigger"] = trigger,
            ["time"] = DateTimeOffset.Now.ToString("o"),
        };
        if (trigger == "breakpoint")
            hit["breakpoint"] = bpNames.GetValueOrDefault(stop.Str("bkptno") ?? "", stop.Str("bkptno") ?? "?");
        else
            hit["exception"] = new JsonObject
            {
                ["type"] = stop.Str("exception-name"),
                ["message"] = Util.Truncate(stop.Str("exception") ?? "", s.MaxString),
                ["stage"] = stop.Str("exception-stage"),
            };
        var top = stack.FirstOrDefault();
        hit["location"] = top == null ? "?" : $"{Path.GetFileName(top.Str("fullname") ?? top.Str("file") ?? "?")}:{top.Str("line")}";
        hit["threadId"] = thread;
        hit["frames"] = framesJson;

        if (s.Watches.Count > 0)
        {
            var w = new JsonObject();
            foreach (var expr in s.Watches) w[expr] = CaptureRoot(expr, thread, 0, s.NoEval ? NoFuncEval : 0);
            hit["watches"] = w;
        }
        hit["threads"] = Threads(thread);
        return hit;
    }

    List<MiTuple> Frames(string thread) =>
        (mi.TryCommand($"-stack-list-frames --thread {thread}")?.Results.GetValueOrDefault("stack") as List<object?> ?? [])
        .OfType<MiTuple>().ToList();

    JsonArray Threads(string current)
    {
        var arr = new JsonArray();
        var threads = mi.TryCommand("-thread-info")?.Results.GetValueOrDefault("threads") as List<object?> ?? [];
        foreach (var t in threads.OfType<MiTuple>())
        {
            var id = t.Str("id");
            var frames = new JsonArray();
            if (id != null)
                foreach (var f in Frames(id).Take(8))
                {
                    var file = f.Str("file");
                    frames.Add($"{f.Str("func")}" + (file != null ? $"  {Path.GetFileName(file)}:{f.Str("line")}" : ""));
                }
            arr.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = t.Str("name"),
                ["current"] = id == current,
                ["frames"] = frames,
            });
        }
        return arr;
    }

    // ---- one root (a local or a watch) with its own character budget, expanded breadth-first ----

    sealed class Budget(int limit) { public int Used; public bool Exhausted => Used >= limit; }

    // A node that still has to be expanded. Container is the JSON object/array that will receive its members.
    record Work(JsonNode Container, string Path, string VarName, string Type, int Depth);

    string _frameArg = "";  // --thread/--frame of the root being captured, for path evaluations

    JsonNode? CaptureRoot(string expr, string thread, int frame, int flags)
    {
        _frameArg = $"--thread {thread} --frame {frame}";
        var created = mi.TryCommand($"-var-create - * {Util.MiQuote(expr)} --thread {thread} --frame {frame} --evalFlags {flags}", out var raw);
        if (created == null) return JsonValue.Create("<error: " + Util.MiError(raw) + ">");

        var budget = new Budget(s.Budget);
        var queue = new Queue<Work>();
        var root = MakeValue(created.Results, expr, 0, budget, queue);
        while (queue.Count > 0)
        {
            var w = queue.Dequeue();
            if (budget.Exhausted) { MarkTruncated(w.Container, "budget"); continue; }
            if (w.Depth >= s.Depth) { MarkTruncated(w.Container, "depth"); continue; }
            Expand(w, budget, queue);
        }
        if (root != null) CollapsePlaceholders(root);
        return root;
    }

    // Array items that never got expanded ({"$type":..,"$truncated":"budget"}) carry no information: fold them.
    static void CollapsePlaceholders(JsonNode node)
    {
        bool IsPlaceholder(JsonNode? n) => n is JsonObject po && po.Count == 2 && po["$truncated"]?.ToString() == "budget";
        if (node is JsonObject o)
        {
            foreach (var (_, v) in o.ToList()) if (v != null) CollapsePlaceholders(v);
            if (o.ContainsKey("$type")) return; // a real object: keep {"$type":..} members, they tell what is there
            var keys = o.Where(kv => IsPlaceholder(kv.Value)).Select(kv => kv.Key).ToList(); // a dictionary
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

    static void MarkTruncated(JsonNode container, string why)
    {
        if (container is JsonObject o) o["$truncated"] = why;
        else if (container is JsonArray a) a.Add($"…(not expanded: {why})");
    }

    // Converts an MI variable into a JSON value. Expandable values become an empty container plus a queued Work item.
    JsonNode? MakeValue(MiTuple v, string path, int depth, Budget budget, Queue<Work> queue)
    {
        var value = v.Str("value") ?? "";
        var type = v.Str("type") ?? "";
        int.TryParse(v.Str("numchild"), out var numChild);
        var varName = v.Str("name") ?? "";

        if (value == "null") { budget.Used += 4; return null; }

        if (value == "{" + type + "}" && numChild > 0 && IsPrimitive(type)) // boxed primitive: {int} with one m_value child
        {
            var inner = Children(varName).FirstOrDefault();
            if (inner != null) { var leaf = Leaf(inner.Str("value") ?? "", type); budget.Used += leaf?.ToJsonString().Length ?? 4; return leaf; }
        }
        if (value == "{" + type + "}" && WellKnown(type, varName) is string known)
        {
            budget.Used += known.Length + 2;
            return JsonValue.Create(known);
        }

        var kind = Kind(type);
        if (numChild == 0 && kind is ValueKind.Array or ValueKind.List or ValueKind.HashSet) { budget.Used += 2; return new JsonArray(); }
        bool expandable = numChild > 0 && (kind != ValueKind.Object || value == "{" + type + "}");
        if (!expandable)
        {
            var leaf = Leaf(value, type);
            budget.Used += leaf?.ToJsonString().Length ?? 4;
            return leaf;
        }

        JsonNode container = kind is ValueKind.Array or ValueKind.List or ValueKind.HashSet ? new JsonArray() : new JsonObject();
        if (container is JsonObject obj && kind == ValueKind.Object) obj["$type"] = type;
        budget.Used += type.Length + 12;
        queue.Enqueue(new Work(container, path, varName, type, depth));
        return container;
    }

    void Expand(Work w, Budget budget, Queue<Work> queue)
    {
        switch (Kind(w.Type))
        {
            case ValueKind.Array: ExpandArray(w, budget, queue); break;
            case ValueKind.List: ExpandList(w, budget, queue); break;
            case ValueKind.Dictionary: ExpandDictionary(w, budget, queue); break;
            case ValueKind.HashSet: ExpandHashSet(w, budget, queue); break;
            default: ExpandObject(w, budget, queue); break;
        }
    }

    List<MiTuple> Children(string varName, int from = -1, int to = -1, int evalFlags = NoFuncEval)
    {
        var range = from >= 0 ? $" {from} {to}" : "";
        var r = mi.TryCommand($"-var-list-children --all-values --evalFlags {evalFlags} {varName}{range}");
        return (r?.Results.GetValueOrDefault("children") as List<object?> ?? []).OfType<MiTuple>().ToList();
    }

    void ExpandArray(Work w, Budget budget, Queue<Work> queue)
    {
        var arr = (JsonArray)w.Container;
        var kids = Children(w.VarName, 0, s.MaxChildren);
        AddItems(arr, kids, i => $"{w.Path}[{i}]", w.Depth, budget, queue);
        if (kids.Count >= s.MaxChildren) arr.Add($"…(more items, --max-children {s.MaxChildren})");
    }

    void ExpandList(Work w, Budget budget, Queue<Work> queue)
    {
        var arr = (JsonArray)w.Container;
        var kids = Children(w.VarName);
        var items = kids.FirstOrDefault(k => k.Str("exp") == "_items");
        var size = kids.FirstOrDefault(k => k.Str("exp") == "_size");
        if (items == null || !int.TryParse(size?.Str("value"), out var count)) { arr.Add("<unreadable list>"); return; }
        var shown = count == 0 ? [] : Children(items.Str("name")!, 0, Math.Min(count, s.MaxChildren));
        AddItems(arr, shown, i => $"{w.Path}._items[{i}]", w.Depth, budget, queue);
        if (count > shown.Count && !budget.Exhausted) arr.Add($"…({count - shown.Count} more items)");
    }

    void AddItems(JsonArray arr, List<MiTuple> kids, Func<int, string> pathOf, int depth, Budget budget, Queue<Work> queue)
    {
        for (int i = 0; i < kids.Count; i++)
        {
            if (budget.Exhausted) { arr.Add($"…({kids.Count - i} more items, budget)"); return; }
            arr.Add(MakeValue(kids[i], pathOf(i), depth + 1, budget, queue));
        }
    }

    void ExpandDictionary(Work w, Budget budget, Queue<Work> queue)
    {
        var obj = (JsonObject)w.Container;
        var kids = Children(w.VarName);
        var entries = kids.FirstOrDefault(k => k.Str("exp") == "_entries");
        int.TryParse(kids.FirstOrDefault(k => k.Str("exp") == "_count")?.Str("value"), out var used);
        if (entries == null || entries.Str("value") == "null" || used == 0) return;
        var entryVars = Children(entries.Str("name")!, 0, Math.Min(used, s.MaxChildren));
        for (int i = 0; i < entryVars.Count; i++)
        {
            if (budget.Exhausted) { obj["$more"] = $"{used - i} more entries (budget)"; return; }
            var fields = Children(entryVars[i].Str("name")!);
            var next = fields.FirstOrDefault(f => f.Str("exp") == "next");
            var key = fields.FirstOrDefault(f => f.Str("exp") == "key");
            var val = fields.FirstOrDefault(f => f.Str("exp") == "value");
            if (key == null || val == null) continue;
            if (int.TryParse(next?.Str("value"), out var nx) && nx < -1) continue; // free slot
            var keyText = Leaf(key.Str("value") ?? "", key.Str("type") ?? "")?.ToString() ?? "null";
            budget.Used += keyText.Length + 4;
            obj[keyText] = MakeValue(val, $"{w.Path}._entries[{i}].value", w.Depth + 1, budget, queue);
        }
        if (used > entryVars.Count) obj["$more"] = $"{used - entryVars.Count} more entries";
    }

    void ExpandHashSet(Work w, Budget budget, Queue<Work> queue)
    {
        var arr = (JsonArray)w.Container;
        var kids = Children(w.VarName);
        var entries = kids.FirstOrDefault(k => k.Str("exp") == "_entries");
        int.TryParse(kids.FirstOrDefault(k => k.Str("exp") == "_count")?.Str("value"), out var used);
        if (entries == null || entries.Str("value") == "null" || used == 0) return;
        var entryVars = Children(entries.Str("name")!, 0, Math.Min(used, s.MaxChildren));
        for (int i = 0; i < entryVars.Count; i++)
        {
            if (budget.Exhausted) { arr.Add($"…({used - i} more items, budget)"); return; }
            var fields = Children(entryVars[i].Str("name")!);
            var next = fields.FirstOrDefault(f => f.Str("exp") is "Next" or "next");
            var val = fields.FirstOrDefault(f => f.Str("exp") is "Value" or "value");
            if (val == null) continue;
            if (int.TryParse(next?.Str("value"), out var nx) && nx < -1) continue; // free slot
            arr.Add(MakeValue(val, $"{w.Path}._entries[{i}].Value", w.Depth + 1, budget, queue));
        }
        if (used > entryVars.Count) arr.Add($"…({used - entryVars.Count} more items)");
    }

    void ExpandObject(Work w, Budget budget, Queue<Work> queue)
    {
        var obj = (JsonObject)w.Container;
        var info = rules.Info(w.Type);
        var members = info?.Members;
        var notEvaluated = new JsonArray();
        var kids = Children(w.VarName);
        for (int i = 0; i < kids.Count; i++)
        {
            var k = kids[i];
            var name = k.Str("exp") ?? "?";
            if (name == "Static members" || name.Contains(' ')) continue; // statics, hidden base members

            MemberKind kind;
            if (members != null) kind = members.GetValueOrDefault(name, MemberKind.Private);
            else // type not resolvable: fall back to naming conventions, never evaluate
                kind = char.IsUpper(name[0]) && k.Str("value") != "<error>" ? MemberKind.PublicField : MemberKind.Private;

            if (kind is MemberKind.Private) continue;
            if (kind is MemberKind.ComputedProperty || (kind is MemberKind.AutoProperty && s.NoEval)) { notEvaluated.Add(name); continue; }
            if (budget.Exhausted) { obj["$more"] = $"{kids.Count - i} more members (budget)"; break; }

            var path = $"{w.Path}.{name}";
            budget.Used += name.Length + 4;
            if (kind is MemberKind.PublicField)
                obj[name] = MakeValue(k, path, w.Depth + 1, budget, queue);
            else // auto-property: evaluate just this getter
            {
                var r = mi.TryCommand($"-var-create - * {Util.MiQuote(path)} {_frameArg} --evalFlags 0", out var raw);
                obj[name] = r == null ? $"<error: {Util.MiError(raw)}>" : MakeValue(r.Results, path, w.Depth + 1, budget, queue);
            }
        }
        if (notEvaluated.Count > 0 && info?.IsFramework != true) obj["$notEvaluated"] = notEvaluated;
    }

    // DateTime/TimeSpan/Guid/DateTimeOffset show as "{System.DateTime}" with no summary; rebuild them from fields.
    string? WellKnown(string type, string varName)
    {
        if (type is not ("System.DateTime" or "System.TimeSpan" or "System.Guid" or "System.DateTimeOffset")) return null;
        try
        {
            var f = Children(varName).ToDictionary(k => k.Str("exp") ?? "", k => k.Str("value") ?? "");
            long L(string n) => long.Parse(f![n], CultureInfo.InvariantCulture);
            switch (type)
            {
                case "System.TimeSpan": return new TimeSpan(L("_ticks")).ToString("c");
                case "System.DateTime": return DecodeDateTime(ulong.Parse(f["_dateData"], CultureInfo.InvariantCulture)).ToString("o");
                case "System.Guid":
                    byte B(string n) => (byte)L(n);
                    return new Guid((int)L("_a"), (short)L("_b"), (short)L("_c"), B("_d"), B("_e"), B("_f"), B("_g"), B("_h"), B("_i"), B("_j"), B("_k")).ToString();
                case "System.DateTimeOffset":
                    var inner = Children(varName).First(k => k.Str("exp") == "_dateTime");
                    var dt = Children(inner.Str("name")!).First(k => k.Str("exp") == "_dateData").Str("value")!;
                    var offset = TimeSpan.FromMinutes(L("_offsetMinutes"));
                    var utcTicks = (long)(ulong.Parse(dt, CultureInfo.InvariantCulture) & 0x3FFFFFFFFFFFFFFF);
                    return new DateTimeOffset(utcTicks + offset.Ticks, offset).ToString("o");
            }
        }
        catch { }
        return null;
    }

    static DateTime DecodeDateTime(ulong data)
    {
        var ticks = (long)(data & 0x3FFFFFFFFFFFFFFF);
        var kind = (data >> 62) switch { 1 => DateTimeKind.Utc, 2 or 3 => DateTimeKind.Local, _ => DateTimeKind.Unspecified };
        return new DateTime(ticks, kind);
    }

    // ---- leaves ----

    enum ValueKind { Object, Array, List, Dictionary, HashSet }

    static bool IsPrimitive(string type) => type.TrimEnd('?') is "int" or "uint" or "long" or "ulong" or "short" or "ushort"
        or "byte" or "sbyte" or "decimal" or "float" or "double" or "bool" or "char";

    static ValueKind Kind(string type) =>
        type.EndsWith(']') ? ValueKind.Array
        : type.StartsWith("System.Collections.Generic.List<") ? ValueKind.List
        : type.StartsWith("System.Collections.Generic.Dictionary<") ? ValueKind.Dictionary
        : type.StartsWith("System.Collections.Generic.HashSet<") ? ValueKind.HashSet
        : ValueKind.Object;

    JsonNode? Leaf(string value, string type)
    {
        if (value == "null") return null;
        type = type.TrimEnd('?');
        if (type is "float" or "double")
            switch (value.TrimStart('-', '+').ToLowerInvariant())
            {
                case "nan": return JsonValue.Create("NaN");
                case "inf" or "infinity": return JsonValue.Create(value.StartsWith('-') ? "-Infinity" : "Infinity");
            }
        switch (type)
        {
            case "string":
                return JsonValue.Create(Util.Truncate(Util.UnquoteCSharp(value), s.MaxString));
            case "bool":
                return value == "true" ? JsonValue.Create(true) : value == "false" ? JsonValue.Create(false) : JsonValue.Create(value);
            case "char":
                var q = value.IndexOf('\'');
                return JsonValue.Create(q >= 0 && value.LastIndexOf('\'') > q ? value[(q + 1)..value.LastIndexOf('\'')] : value);
            case "int" or "uint" or "long" or "ulong" or "short" or "ushort" or "byte" or "sbyte" or "decimal":
                return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d) : JsonValue.Create(value);
            case "float" or "double":
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dbl) && double.IsFinite(dbl)
                    ? JsonValue.Create(dbl) : JsonValue.Create(value);
        }
        // enums, nullables, DebuggerDisplay summaries like {11/25/2026 09:00:00}, unexpandable objects
        if (value.StartsWith('{') && value.EndsWith('}')) value = value[1..^1];
        return JsonValue.Create(Util.Truncate(value, s.MaxString));
    }
}

// ---------------------------------------------------------------------------------------------
// type rules: which members of a type are captured (reads the app's metadata in this process)
// ---------------------------------------------------------------------------------------------

enum MemberKind { PublicField, AutoProperty, ComputedProperty, Private }

record TypeInfo(Dictionary<string, MemberKind> Members, bool IsFramework);

sealed class TypeRules
{
    readonly AssemblyLoadContext _alc = new("snap-metadata", isCollectible: true);
    readonly string _appDir;
    readonly List<Assembly> _assemblies = [];
    bool _loadedAll;
    readonly Dictionary<string, TypeInfo?> _cache = new();

    // Framework getters known to be cheap and side-effect free; evaluated like auto-properties.
    static readonly (Type Type, string[] Names)[] TrustedGetters =
    [
        (typeof(Exception), ["Message", "InnerException"]),
        (typeof(System.Threading.Tasks.Task), ["Status"]),
        (typeof(Lazy<>), ["IsValueCreated"]),
        (typeof(Thread), ["Name", "ManagedThreadId"]),
        (typeof(KeyValuePair<,>), ["Key", "Value"]),
    ];

    public TypeRules(string mainDll)
    {
        _appDir = Path.GetDirectoryName(mainDll)!;
        _alc.Resolving += (ctx, name) =>
        {
            var p = Path.Combine(_appDir, name.Name + ".dll");
            return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null;
        };
        try { _assemblies.Add(_alc.LoadFromAssemblyPath(mainDll)); } catch { }
        _assemblies.Add(typeof(object).Assembly);
    }

    // Returns member classification for a debugger type name, or null if the type can't be resolved.
    public TypeInfo? Info(string miType)
    {
        if (_cache.TryGetValue(miType, out var cached)) return cached;
        TypeInfo? result = null;
        try
        {
            var t = Resolve(miType);
            if (t != null) result = new TypeInfo(Classify(t), IsFramework(t));
        }
        catch { result = null; }
        return _cache[miType] = result;
    }

    static bool IsFramework(Type t) =>
        t.Assembly == typeof(object).Assembly || (t.Namespace ?? "").StartsWith("System") || (t.Namespace ?? "").StartsWith("Microsoft");

    static bool IsOrDerives(Type t, Type baseType)
    {
        for (var c = t; c != null; c = c.BaseType)
            if (c == baseType || (baseType.IsGenericTypeDefinition && c.IsGenericType && c.GetGenericTypeDefinition() == baseType)) return true;
        return false;
    }

    static Dictionary<string, MemberKind> Classify(Type t)
    {
        const BindingFlags pub = BindingFlags.Public | BindingFlags.Instance;
        var map = new Dictionary<string, MemberKind>();
        foreach (var f in t.GetFields(pub)) map[f.Name] = MemberKind.PublicField;
        foreach (var p in t.GetProperties(pub))
        {
            if (p.GetIndexParameters().Length > 0 || map.ContainsKey(p.Name)) continue;
            var get = p.GetGetMethod(nonPublic: false);
            if (get == null) continue;
            var backing = p.DeclaringType?.GetField($"<{p.Name}>k__BackingField",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            map[p.Name] = backing != null && get.IsDefined(typeof(CompilerGeneratedAttribute))
                ? MemberKind.AutoProperty : MemberKind.ComputedProperty;
        }
        foreach (var (type, names) in TrustedGetters)
            if (IsOrDerives(t, type))
                foreach (var n in names)
                    if (map.ContainsKey(n)) map[n] = MemberKind.AutoProperty;
        return map;
    }

    Type? Resolve(string miType)
    {
        foreach (var name in ClrNameCandidates(miType))
        {
            foreach (var a in _assemblies) if (a.GetType(name) is Type t) return t;
            if (Type.GetType(name) is Type bt) return bt;
        }
        if (!_loadedAll) // load the rest of the app's assemblies once, then retry
        {
            _loadedAll = true;
            foreach (var f in Directory.GetFiles(_appDir, "*.dll"))
                try { _assemblies.Add(_alc.LoadFromAssemblyPath(f)); } catch { }
            return Resolve(miType);
        }
        // framework types outside CoreLib: try loading an assembly named after the namespace
        var ns = miType.Split('<')[0];
        for (int dot = ns.LastIndexOf('.'); dot > 0; dot = ns.LastIndexOf('.', dot - 1))
            try
            {
                var a = Assembly.Load(new AssemblyName(ns[..dot]));
                foreach (var name in ClrNameCandidates(miType)) if (a.GetType(name) is Type t) return t;
            }
            catch { }
        return null;
    }

    // "Ns.Outer<int, string>.Inner" -> "Ns.Outer`2.Inner", "Ns.Outer`2+Inner", ...
    static IEnumerable<string> ClrNameCandidates(string miType)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < miType.Length; i++)
        {
            if (miType[i] != '<') { sb.Append(miType[i]); continue; }
            int depth = 0, args = 1;
            for (; i < miType.Length; i++)
            {
                if (miType[i] == '<') depth++;
                else if (miType[i] == '>' && --depth == 0) break;
                else if (miType[i] == ',' && depth == 1) args++;
            }
            sb.Append('`').Append(args);
        }
        var name = sb.ToString().TrimEnd('?');
        yield return name;
        var chars = name.ToCharArray();
        for (int i = chars.Length - 1, replaced = 0; i > 0 && replaced < 3; i--)
            if (chars[i] == '.') { chars[i] = '+'; replaced++; yield return new string(chars); }
    }
}

// ---------------------------------------------------------------------------------------------
// view
// ---------------------------------------------------------------------------------------------

static class ViewCommand
{
    public static int Execute(string[] args)
    {
        string? file = null; int? onlyHit = null; bool json = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--hit" && i + 1 < args.Length) onlyHit = int.Parse(args[++i]);
            else if (args[i] == "--json") json = true;
            else file ??= args[i];
        }
        if (file == null) throw new SnapException("missing <snapshot.json>");
        var doc = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new SnapException("not a snap file");

        if (json) // compact JSON, optionally a single hit, without the per-file metadata noise
        {
            var hitsOut = new JsonArray((doc["hits"]?.AsArray() ?? [])
                .Where(h => onlyHit == null || (int?)h?["index"] == onlyHit)
                .Select(h => h?.DeepClone()).ToArray());
            var outDoc = new JsonObject { ["program"] = doc["program"]?["path"]?.DeepClone(), ["git"] = doc["git"]?.DeepClone(), ["hits"] = hitsOut };
            Console.WriteLine(outDoc.ToJsonString(Util.JsonCompact));
            return 0;
        }

        var prog = doc["program"];
        Console.WriteLine($"program : {prog?["path"]} {string.Join(' ', prog?["args"]?.AsArray().Select(a => a?.ToString()) ?? [])}");
        Console.WriteLine($"captured: {doc["createdAt"]}" + (doc["git"] is JsonObject g ? $"   git {g["commit"]?.ToString()[..10]}{((bool?)g["dirty"] == true ? " (dirty)" : "")}" : ""));
        if (prog?["path"]?.ToString() is string p && File.Exists(p) && prog["sha256"]?.ToString() is string h && h != Util.Sha256(p))
            Console.WriteLine("warning : the program binary has changed since this snapshot was taken");
        foreach (var (src, hash) in doc["sources"]?.AsObject() ?? new JsonObject())
            if (File.Exists(src) && hash?.ToString() != Util.Sha256(src))
                Console.WriteLine($"warning : source changed since snapshot: {src}  (line numbers may be stale)");

        foreach (var hit in doc["hits"]?.AsArray() ?? [])
        {
            if (hit == null || (onlyHit != null && (int?)hit["index"] != onlyHit)) continue;
            Console.WriteLine();
            var what = hit["trigger"]?.ToString() == "exception"
                ? $"exception {hit["exception"]?["type"]}: {hit["exception"]?["message"]}"
                : $"breakpoint {hit["breakpoint"]}";
            Console.WriteLine($"=== #{hit["index"]}  {what}  (thread {hit["threadId"]}, {hit["time"]})");
            foreach (var f in hit["frames"]?.AsArray() ?? [])
            {
                if (f?["externalCode"] is JsonNode ext) { Console.WriteLine($"    [external code: {ext} frame(s), top: {f["top"]}]"); continue; }
                var loc = f?["file"] is null ? "[no source]" : $"{Path.GetFileName(f["file"]!.ToString())}:{f["line"]}";
                Console.WriteLine($"#{f?["level"]}  {f?["function"]}  {loc}" + (f?["frameId"] is JsonNode fid ? $"  [{fid}]" : ""));
                foreach (var (name, value) in f?["locals"]?.AsObject() ?? new JsonObject()) PrintVar(name, value, "     ");
            }
            if (hit["watches"] is JsonObject watches)
            {
                Console.WriteLine("watches:");
                foreach (var (expr, value) in watches) PrintVar(expr, value, "     ");
            }
            if (hit["threads"] is JsonArray threads)
            {
                Console.WriteLine("threads:");
                foreach (var t in threads)
                    Console.WriteLine($"     {((bool?)t?["current"] == true ? "*" : " ")} {t?["id"]} {t?["name"]}: {t?["frames"]?.AsArray().FirstOrDefault()?.ToString() ?? "(no managed frames)"}");
            }
        }
        return 0;
    }

    static void PrintVar(string name, JsonNode? value, string pad)
    {
        var compact = value?.ToJsonString(Util.JsonCompact) ?? "null";
        if (compact.Length <= 110) { Console.WriteLine($"{pad}{name} = {compact}"); return; }
        var lines = value!.ToJsonString(Util.JsonIndented).Split('\n');
        Console.WriteLine($"{pad}{name} = {lines[0]}");
        foreach (var l in lines.Skip(1)) Console.WriteLine(pad + new string(' ', name.Length + 3) + l);
    }
}

// ---------------------------------------------------------------------------------------------
// diff: what changed between two captures (same file or two files)
// ---------------------------------------------------------------------------------------------

static class DiffCommand
{
    public static int Execute(string[] args)
    {
        var files = new List<string>(); var hits = new List<int>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--hit" && i + 1 < args.Length) hits.Add(int.Parse(args[++i]));
            else files.Add(args[i]);
        }
        if (files.Count is 0 or > 2 || hits.Count != 2) throw new SnapException("usage: snap diff <a.json> [<b.json>] --hit A --hit B");
        var a = Load(files[0], hits[0]);
        var b = Load(files.Count == 2 ? files[1] : files[0], hits[1]);
        Console.WriteLine($"--- #{hits[0]} {a.Label}");
        Console.WriteLine($"+++ #{hits[1]} {b.Label}");
        if (a.TopFrameId != null && b.TopFrameId != null && a.TopFunction == b.TopFunction)
            Console.WriteLine(a.TopFrameId == b.TopFrameId
                ? $"(same invocation of {a.TopFunction}: frame {a.TopFrameId})"
                : $"(different invocations of {a.TopFunction}: frame {a.TopFrameId} vs {b.TopFrameId})");
        int changes = 0;
        foreach (var key in a.Leaves.Keys.Union(b.Leaves.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            var inA = a.Leaves.TryGetValue(key, out var va);
            var inB = b.Leaves.TryGetValue(key, out var vb);
            if (inA && inB && va == vb) continue;
            changes++;
            if (inA && inB) Console.WriteLine($"~ {key}: {va} -> {vb}");
            else if (inB) Console.WriteLine($"+ {key}: {vb}");
            else Console.WriteLine($"- {key}: {va}");
        }
        if (changes == 0) Console.WriteLine("(no differences in captured values)");
        return 0;
    }

    record Flat(string Label, Dictionary<string, string> Leaves, string? TopFunction = null, string? TopFrameId = null);

    static Flat Load(string file, int index)
    {
        var doc = JsonNode.Parse(File.ReadAllText(file));
        var hit = doc?["hits"]?.AsArray().FirstOrDefault(h => (int?)h?["index"] == index)
            ?? throw new SnapException($"{file}: no hit #{index}");
        var leaves = new Dictionary<string, string>();
        // frames are matched by function name (the n-th occurrence), not by level, so recursion depth changes still line up
        var seen = new Dictionary<string, int>();
        foreach (var f in hit["frames"]?.AsArray() ?? [])
        {
            if (f?["locals"] is not JsonObject locals) continue;
            var fn = f["function"]?.ToString() ?? "?";
            var n = seen[fn] = seen.GetValueOrDefault(fn) + 1;
            var prefix = n == 1 ? fn : $"{fn}#{n}";
            foreach (var (name, v) in locals) Walk(v, $"{prefix}: {name}", leaves);
        }
        foreach (var (expr, v) in hit["watches"]?.AsObject() ?? new JsonObject()) Walk(v, $"watch: {expr}", leaves);
        var what = hit["trigger"]?.ToString() == "exception" ? $"exception {hit["exception"]?["type"]}" : $"breakpoint {hit["breakpoint"]}";
        var top = hit["frames"]?.AsArray().FirstOrDefault(f => f?["function"] != null);
        return new Flat($"{what} at {hit["location"]}", leaves, top?["function"]?.ToString(), top?["frameId"]?.ToString());
    }

    static void Walk(JsonNode? n, string path, Dictionary<string, string> leaves)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                    if (k is not "$notEvaluated") Walk(v, k == "$type" ? path + " (type)" : $"{path}.{k}", leaves);
                break;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++) Walk(a[i], $"{path}[{i}]", leaves);
                if (a.Count == 0) leaves[path] = "[]";
                break;
            default:
                leaves[path] = n?.ToJsonString(Util.JsonCompact) ?? "null";
                break;
        }
    }
}

// ---------------------------------------------------------------------------------------------
// helpers
// ---------------------------------------------------------------------------------------------

static class Util
{
    public static readonly JsonSerializerOptions JsonCompact = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(), Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static readonly JsonSerializerOptions JsonIndented = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(), WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Truncate(string s, int max) => s.Length > max ? s[..max] + "…TRUNCATED" : s;

    // netcoredbg shows strings as C# literals: "\"a\\nb\""
    public static string UnquoteCSharp(string v)
    {
        if (v.Length < 2 || v[0] != '"' || v[^1] != '"') return v;
        var sb = new StringBuilder();
        for (int i = 1; i < v.Length - 1; i++)
        {
            if (v[i] != '\\' || i + 1 >= v.Length - 1) { sb.Append(v[i]); continue; }
            var c = v[++i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case '0': sb.Append('\0'); break;
                case 'u' when i + 4 < v.Length - 1 && int.TryParse(v.AsSpan(i + 1, 4), NumberStyles.HexNumber, null, out var cp):
                    sb.Append((char)cp); i += 4; break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    public static string MiQuote(string s) =>
        s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || "/._-:+".Contains(c))
            ? s
            : "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string MiError(string raw)
    {
        try { return MiParser.ParseRecord(raw[1..]).Results.Str("msg")?.Trim() ?? raw; } catch { return raw; }
    }

    public static string? FindOnPath(string exe)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var name in OperatingSystem.IsWindows() ? new[] { exe + ".exe", exe } : new[] { exe })
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        return null;
    }

    public static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public static JsonArray ToJsonArray(IEnumerable<string> xs) => new(xs.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    public static JsonNode? GitInfo(string dir)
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
            else Console.Error.WriteLine("[app] " + line);
        }
        _results.CompleteAdding(); _stops.CompleteAdding();
    }

    public MiResult Command(string cmd) =>
        TryCommand(cmd, out var r) ?? throw new SnapException($"netcoredbg: {cmd} -> {r}");

    public MiResult? TryCommand(string cmd) => TryCommand(cmd, out _);

    public MiResult? TryCommand(string cmd, out string raw)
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
        i++;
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
        i++;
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
