using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Papey.Services;

public static class PaymentTestEndpoints
{
    public const string Page = "/admin/payment-tests";
    private const string Return = Page + "/return";
    private const string Cookie = "PapeyGatewayTest";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);
    private sealed record Attempt(string Gateway, long Amount, long OrderId, string Authority, string User);

    public static string? ZarinpalCallback(IConfiguration config) =>
        Uri.TryCreate(config["PAYMENT_TEST_ORIGIN"] ?? config["ZARINPAL_CALLBACK_URL"] ?? config["SITE_URL"], UriKind.Absolute, out var origin)
        && origin.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(origin.UserInfo)
            ? new Uri(origin, Return).AbsoluteUri : null;

    public static void Map(WebApplication app)
    {
        var endpoints = app.MapGroup(Page).RequireAuthorization(policy => policy.RequireRole("Admin"));
        endpoints.MapPost("/start", async (HttpContext http, [FromForm] long amount, [FromForm] string gateway,
            IConfiguration config, ZarinpalService zarinpal, ParsianService parsian, IDataProtectionProvider protection) =>
        {
            if (amount is < 1000 or > 100_000_000 || gateway is not ("parsian" or "zarinpal"))
                return Message("مبلغ یا درگاه معتبر نیست.");

            var user = http.User.Identity?.Name;
            if (string.IsNullOrEmpty(user)) return Results.Unauthorized();

            // Use a separate numeric range from storefront order IDs.
            var orderId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000 + RandomNumberGenerator.GetInt32(1_000);
            var callback = ZarinpalCallback(config);
            var payment = gateway == "parsian"
                ? await parsian.RequestAsync(amount, orderId)
                : callback is null
                    ? new PaymentRequestResult(false, null, null, "آدرس HTTPS بازگشت تست تنظیم نشده است.")
                    : await zarinpal.RequestPaymentAsync(amount, "تست درگاه مدیریت پاپی", callbackUrl: callback);
            if (!payment.Success) return Message(payment.Error ?? "درخواست پرداخت پذیرفته نشد.");

            var attempt = new Attempt(gateway, amount, orderId, payment.Authority!, user);
            http.Response.Cookies.Append(Cookie, Protector(protection).Protect(JsonSerializer.Serialize(attempt), Lifetime),
                new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = Page, MaxAge = Lifetime });
            return Results.Redirect(payment.PaymentUrl!);
        });

        endpoints.MapGet("/return", async (HttpContext http, ZarinpalService zarinpal, ParsianService parsian,
            IDataProtectionProvider protection) =>
        {
            if (!http.Request.Cookies.TryGetValue(Cookie, out var state))
                return Message("نشست تست پیدا نشد. تست را در همین مرورگر شروع کنید.");

            Attempt? attempt;
            try { attempt = JsonSerializer.Deserialize<Attempt>(Protector(protection).Unprotect(state)); }
            catch (CryptographicException) { return Message("مهلت تست به پایان رسیده است."); }
            if (attempt is null || attempt.User != http.User.Identity?.Name) return Results.Forbid();

            var query = http.Request.Query;
            var isParsian = attempt.Gateway == "parsian";
            var token = 0L;
            var authority = isParsian
                ? ParsianService.TryToken(query["Token"], out token) ? ParsianService.Authority(token) : null
                : query["Authority"].ToString();
            if (attempt.Authority != authority) return Message("شناسه پرداخت با تست فعال مطابقت ندارد.");
            if (query["Status"] != (isParsian ? "0" : "OK")) return Message("پرداخت تست لغو شد یا ناموفق بود.");

            var result = isParsian
                ? await parsian.VerifyAsync(token, attempt.OrderId, attempt.Amount)
                : await zarinpal.VerifyPaymentAsync(attempt.Authority, attempt.Amount);
            if (!result.Success) return Message(result.Error ?? "تأیید پرداخت انجام نشد.");

            http.Response.Cookies.Delete(Cookie, new CookieOptions { Path = Page, Secure = true });
            return Message($"پرداخت تست به مبلغ {attempt.Amount:N0} ریال تأیید شد. کد پیگیری {result.RefId}.");
        });
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector("Papey.Admin.PaymentTest.v1").ToTimeLimitedDataProtector();

    private static IResult Message(string message) => Results.Redirect(QueryHelpers.AddQueryString(Page, "message", message));
}
