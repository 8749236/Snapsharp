using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Shop;

public class Customer
{
    public string Name { get; set; } = "";
    public int Age { get; init; }
    private string _secret = "hidden";
    internal int InternalCounter = 7;
    public int LoyaltyPoints = 120;
    public string Upper => Name.ToUpper();
    private int PrivateAuto { get; set; } = 5;
    public string Bio { get; set; } = new string('x', 3000);
    public Address? Home { get; set; }
    public List<string> Tags { get; } = new() { "vip", "early" };
    public Dictionary<string, int> Scores { get; } = new() { ["q1"] = 10, ["q2"] = 20 };
    public Task<int> Pending { get; set; } = new TaskCompletionSource<int>().Task;   // never completes
    public Lazy<string> Expensive { get; } = new(() => { Console.WriteLine("LAZY FACTORY RAN"); return "computed"; });
    public string Secret => _secret;
}

public record Address(string City, string Zip);

public class Node { public int Value { get; set; } public Node? Next { get; set; } }

static class Program
{
    static void Process(Customer c, int attempt)
    {
        var greeting = $"hi {c.Name}";
        var list = new Node { Value = 1, Next = new Node { Value = 2, Next = new Node { Value = 3 } } };
        list.Next.Next.Next = list;  // cycle
        if (attempt == 2) throw new InvalidOperationException($"attempt {attempt} failed for {c.Name}");
        Console.WriteLine(greeting + list.Value);   // BREAK
    }

    static void Main()
    {
        var bg = new Thread(() => Thread.Sleep(60000)) { IsBackground = true, Name = "worker-1" };
        bg.Start();
        var c = new Customer { Name = "Alice", Age = 30, Home = new Address("Toronto", "M5V") };
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try { Process(c, attempt); }
            catch (InvalidOperationException e) { Console.WriteLine("caught: " + e.Message); }
        }
        Console.WriteLine("done");
    }
}
