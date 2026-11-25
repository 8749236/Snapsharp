using System;
using System.Collections.Generic;

namespace Edge5;

public struct Counter
{
    public int Count;
    public string Label { get; set; }
    public void Bump(ref int total, out bool overflow)
    {
        Count++;
        total += Count;
        overflow = total > 100;
        Console.WriteLine(Label);                 // line 15: struct this + ref/out
    }
}

public record struct Pair(int Left, string Right);

public static class Util
{
    public static T Echo<T>(T value, List<T> history)
    {
        history.Add(value);
        var copy = value;
        return copy;                              // line 27: generic method
    }

    public static IEnumerable<int> Squares(int n)
    {
        for (int i = 0; i < n; i++)
        {
            var sq = i * i;
            yield return sq;                      // line 35: iterator
        }
    }
}

static class Program
{
    static void Main()
    {
        var c = new Counter { Label = "ctr" };
        int total = 5;
        c.Bump(ref total, out var of);
        var p = new Pair(1, "one");
        var grid = new int[2, 3] { { 1, 2, 3 }, { 4, 5, 6 } };
        var jag = new[] { new[] { 1 }, new[] { 2, 3 } };
        var s = Util.Echo(p, new List<Pair>());
        foreach (var q in Util.Squares(3)) Console.Write(q);
        Console.WriteLine($" {total} {of} {s} {grid.Length} {jag.Length}");   // line 52
    }
}
