using System;
using System.Collections.Generic;

namespace Edge;

public enum Color { Red, Green, Blue }
public interface IShape { double Area { get; } }
public abstract class Entity { public Guid Id { get; set; } = Guid.Parse("8a1f0000-0000-0000-0000-000000000001"); public DateTime CreatedAt { get; set; } = new DateTime(2026, 11, 25, 9, 30, 0); }
public class Circle : Entity, IShape { public double Radius { get; set; } = 2; public double Area => Math.PI * Radius * Radius; public Color Fill { get; set; } = Color.Blue; }
public struct Vec { public float X { get; set; } public float Y; }
public class Box<T> { public T? Item { get; set; } public List<T> History { get; } = new(); public static int Created = 99; }
public class Outer { public class Inner { public string Tag { get; set; } = "inner"; } public Inner Child { get; set; } = new(); }
public class Order { public int Id { get; set; } public decimal Price { get; set; } public string Note { get; set; } = ""; }

static class Program
{
    static void Main()
    {
        IShape shape = new Circle();
        var vec = new Vec { X = 1.5f, Y = -2 };
        int? maybe = 5; int? nothing = null;
        var span = TimeSpan.FromMinutes(90);
        var tuple = (Name: "bob", Count: 3);
        var box = new Box<Circle> { Item = new Circle { Radius = 3 } };
        box.History.Add(new Circle());
        var outer = new Outer();
        var text = "line1\nline2\t\"quoted\" 中文 ✓";
        char ch = 'Z'; double nan = double.NaN; long big = 9007199254740993;
        var empty = new List<int>(); List<int>? nullList = null;
        var set = new HashSet<string> { "a", "b" };
        var vecs = new[] { new Vec { X = 1 }, new Vec { X = 2 } };
        var orders = new List<Order>();
        for (int i = 0; i < 300; i++) orders.Add(new Order { Id = i, Price = i * 1.5m, Note = "note " + i });
        var byId = new Dictionary<int, Order>(); foreach (var o in orders) byId[o.Id] = o;
        var nested = new Dictionary<string, List<int>> { ["x"] = new() { 1, 2 } };
        object boxed = 42;
        Console.WriteLine(shape.Area + vec.Y + maybe + span.TotalHours + tuple.Count + box.Item.Radius + outer.Child.Tag + text + ch + nan + big + empty.Count + set.Count + vecs.Length + orders.Count + nested.Count + boxed + (nothing ?? 0) + (nullList?.Count ?? 0)); // BREAK
    }
}
