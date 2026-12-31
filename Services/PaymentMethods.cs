namespace Papey.Services;

public static class PaymentMethods
{
    public const string Zarinpal = "zarinpal";
    public const string Parsian = "parsian";
    public const string DigiPay = "digipay";
    public const string Free = "free";

    public static string Label(string? method) => method?.Trim().ToLowerInvariant() switch
    {
        Zarinpal => "زرین‌پال",
        Parsian => "تجارت الکترونیک پارسیان",
        DigiPay => "پرداخت قسطی دیجی‌پی",
        Free => "رایگان",
        null or "" => "نامشخص",
        _ => method!
    };
}
