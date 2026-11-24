using System;
using System.Collections.Generic;

namespace SampleApp;

class Order
{
    public int Id;
    public string Customer = "";
    public List<LineItem> Items = new();
    public Address? ShipTo;

    // A property with a side effect: snap should NOT evaluate this by default.
    public static int TotalCalls;
    public decimal Total
    {
        get { TotalCalls++; decimal t = 0; foreach (var i in Items) t += i.Price * i.Qty; return t; }
    }
}

class LineItem
{
    public string Sku = "";
    public decimal Price;
    public int Qty;
}

class Address
{
    public string City = "";
    public string Zip = "";
}

struct Point { public int X; public int Y; }

static class Program
{
    static decimal ApplyDiscount(Order order, decimal rate)
    {
        var p = new Point { X = 3, Y = 4 };
        decimal before = order.Total;
        decimal after = before * (1 - rate);
        Console.WriteLine($"order {order.Id}: {before} -> {after}");   // breakpoint here
        return after;
    }

    static void Main(string[] args)
    {
        var orders = new List<Order>();
        for (int i = 1; i <= 3; i++)
        {
            var o = new Order { Id = i, Customer = "cust" + i };
            o.Items.Add(new LineItem { Sku = "A" + i, Price = 9.99m, Qty = i });
            o.Items.Add(new LineItem { Sku = "B" + i, Price = 1.50m, Qty = 2 });
            if (i != 2) o.ShipTo = new Address { City = "Toronto", Zip = "M5V" };
            orders.Add(o);
        }
        int[] numbers = { 1, 2, 3 };
        var tags = new Dictionary<string, int> { ["vip"] = 1, ["new"] = 2 };
        foreach (var o in orders)
            ApplyDiscount(o, 0.1m);
        Console.WriteLine($"Total getter calls: {Order.TotalCalls}, {numbers.Length}, {tags.Count}");
    }
}
