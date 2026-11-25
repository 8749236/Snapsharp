namespace Lib;
public class Pricing
{
    public decimal TaxRate { get; set; } = 0.13m;
    public decimal WithTax(decimal amount)
    {
        var tax = amount * TaxRate;
        return amount + tax;   // LIB BREAK (line 7)
    }
}
