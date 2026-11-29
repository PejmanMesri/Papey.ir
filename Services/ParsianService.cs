using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Papey.Services;

public sealed class ParsianService(HttpClient client, IConfiguration config, ILogger<ParsianService> logger)
{
    private const string Prefix = "pec:";
    private const string BaseUrl = "https://pec.shaparak.ir";
    public const long MinimumRials = 1000;
    public const string CallbackPath = "/payment/parsian/callback";

    private readonly string? _pin = config["PARSIAN_PIN"];
    private readonly string? _callback = config["PARSIAN_CALLBACK_URL"];

    public bool IsConfigured => config.GetValue<bool>("PARSIAN_ENABLED")
        && !string.IsNullOrWhiteSpace(_pin)
        && Uri.TryCreate(_callback, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.AbsolutePath == CallbackPath;

    public static bool TryToken(string? value, out long token) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out token) && token > 0;

    public static string Authority(long token) => Prefix + token.ToString(CultureInfo.InvariantCulture);

    public async Task<PaymentRequestResult> RequestAsync(long amount, long orderId)
    {
        if (!IsConfigured || amount < MinimumRials)
            return new(false, null, null, "درگاه پارسیان برای این مبلغ در دسترس نیست.");

        var result = await CallAsync("Sale", "SalePaymentRequest",
            ("Amount", amount), ("OrderId", orderId), ("CallBackUrl", _callback!));
        if (Field(result, "Status") == "0" && TryToken(Field(result, "Token"), out var token))
            return new(true, Authority(token), $"{BaseUrl}/NewIPG/?Token={token}", null);

        var status = Field(result, "Status");
        return new(false, null, null, short.TryParse(status, out var code)
            ? $"درخواست پرداخت پارسیان پذیرفته نشد (کد {code})."
            : "پاسخ معتبر از درگاه پارسیان دریافت نشد.");
    }

    public async Task<PaymentVerifyResult> VerifyAsync(long token, long orderId, long amount)
    {
        if (!IsConfigured) return new(false, 0, "درگاه پارسیان در دسترس نیست.");

        var result = await CallAsync("Confirm", "ConfirmPaymentWithAmount",
            ("Token", token), ("OrderId", orderId), ("Amount", amount));
        if (Field(result, "Status") == "0" && TryToken(Field(result, "Token"), out var confirmedToken)
            && confirmedToken == token && TryToken(Field(result, "RRN"), out var rrn))
            return new(true, rrn, null);

        return new(false, 0, "تأیید پرداخت پارسیان انجام نشد.");
    }

    private static string? Field(XElement? result, string field) => result?.Element(result.Name.Namespace + field)?.Value;

    private async Task<XElement?> CallAsync(string service, string operation, params (string Name, object Value)[] fields)
    {
        XNamespace ns = $"https://pec.Shaparak.ir/NewIPGServices/{service}/{service}Service";
        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
        var envelope = new XElement(soap + "Envelope", new XElement(soap + "Body",
            new XElement(ns + operation, new XElement(ns + "requestData",
                new XElement(ns + "LoginAccount", _pin),
                fields.Select(field => new XElement(ns + field.Name, field.Value))))));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/NewIPGServices/{service}/{service}Service.asmx");
        request.Headers.Add("SOAPAction", $"\"{ns}/{operation}\"");
        request.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), System.Text.Encoding.UTF8, "text/xml");

        try
        {
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var xml = XDocument.Parse(await response.Content.ReadAsStringAsync());
            return xml.Root?.Element(soap + "Body")?.Element(ns + (operation + "Response"))?.Element(ns + (operation + "Result"));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or XmlException)
        {
            logger.LogWarning("Parsian {Operation} request failed ({ErrorType}).", operation, ex.GetType().Name);
            return null;
        }
    }
}
