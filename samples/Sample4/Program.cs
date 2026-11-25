using System;
using System.Linq;
using System.Threading.Tasks;
using Lib;

namespace Async;

public class Service
{
    public string Name { get; } = "svc";
    public async Task<int> LoadAsync(int id, string user)
    {
        var start = id * 10;
        await Task.Delay(10);
        var loaded = start + user.Length;
        var label = $"{Name}:{loaded}";
        Console.WriteLine(label);            // ASYNC BREAK (line 17)
        return loaded;
    }
}

static class Program
{
    static async Task Main()
    {
        var svc = new Service();
        var r = await svc.LoadAsync(4, "alice");
        int threshold = 3;
        var picked = new[] { 1, 5, 2, 8 }.Where(x =>
        {
            var doubled = x * 2;
            return doubled > threshold + r;      // LAMBDA BREAK (line 32)
        }).ToList();
        var total = new Pricing().WithTax(100m);
        Console.WriteLine($"{r} {picked.Count} {total}");
        throw new InvalidOperationException("boom: unhandled");  // UNHANDLED (line 36)
    }
}
