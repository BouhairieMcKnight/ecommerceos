using System.Text.Json.Serialization;

namespace ECommerceOS.Shared.ValueObjects;

public sealed record Money
{
    // Parameter names must match the properties: System.Text.Json (HTTP bodies, MassTransit) rebuilds Money through it.
    [JsonConstructor]
    private Money(Currency currencyValue, decimal amount)
    {
        CurrencyValue = currencyValue;
        Amount = amount;
    }

    public decimal Amount { get; set; }
    
    public Currency CurrencyValue { get; }

    public static Money? Create(Currency currency, decimal amount)
    {
        return amount < 0 ? null : new Money(currency, amount);
    }

    public override string ToString()
    {
        return $"{Amount}_{CurrencyValue.Code}_{CurrencyValue.Symbol}_{CurrencyValue.DecimalPlaces}";
    }

    public static Money Create(string moneyValue)
    {
        var parts = moneyValue.Split('_');
        
        var amount = decimal.Parse(parts[0]);
        var currency = Currency.Create(parts[1]);
        
        return Money.Create(currency, amount)!;
    }

    public static Money? Create(string currencyString, decimal amount)
    {
        if (string.IsNullOrEmpty(currencyString) || amount < 0)
        {
            return null;
        }
        
        var currency = Currency.Create(currencyString);
        
        return new Money(currency, amount);
    }
    
    public static Money operator+(Money a, Money b)
    {
        return new Money(a.CurrencyValue, a.Amount + b.Amount);
    }
}