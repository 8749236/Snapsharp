using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ids;

static class Program
{
    static void Loop()
    {
        for (int i = 0; i < 3; i++)
        {
            var x = i * 10;
            Console.Write("");                       // L14: same invocation, 3 hits -> same frameId
        }
    }

    static void Work(int n)
    {
        var w = n;
        Console.Write("");                           // L21: 3 invocations, same stack address -> 3 frameIds
    }

    static int Fact(int n)
    {
        if (n <= 1)
        {
            Console.Write("");                       // L28: deepest recursion level
            return 1;
        }
        return n * Fact(n - 1);
    }

    static async Task<int> Hop(int seed)
    {
        var a = seed;
        Console.Write("");                           // L37: before await
        await Task.Delay(20);
        var b = a + 1;
        Console.Write("");                           // L40: after await (maybe another thread) -> same frameId
        return b;
    }

    static async Task Scopes()
    {
        {
            var x = "first";
            await Task.Yield();
            Console.Write(x.Length > 0 ? "" : "");   // L49: only this x in scope
        }
        {
            var x = "second";
            await Task.Yield();
            Console.Write(x.Length > 0 ? "" : "");   // L54: only this x in scope
        }
    }

    static void Thrower(int k)
    {
        var t = k;
        Console.Write("");                           // L61: frame unwound by an exception afterwards
        throw new InvalidOperationException("t" + k);
    }

    static int Catcher(int k)
    {
        int r = k;
        try { if (k >= 0) throw new InvalidOperationException("c" + k); }
        catch (InvalidOperationException) { r += 100; }
        return r;                                     // CATCHER: frame caught its own exception, then returns
    }

    static void Main()
    {
        for (int k = 0; k < 3; k++) Catcher(k);
        Loop();
        for (int k = 0; k < 3; k++) Work(k);
        Fact(3);
        Hop(1).GetAwaiter().GetResult();
        Scopes().GetAwaiter().GetResult();
        for (int k = 0; k < 2; k++) { try { Thrower(k); } catch (InvalidOperationException) { } }
        int y = 5;
        Func<int, int> f = v => { var y2 = v + y; return y2; };
        Console.WriteLine(f(1));
    }
}
