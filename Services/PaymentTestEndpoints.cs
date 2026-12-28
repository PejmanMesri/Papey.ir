using System.Globalization;
using System.Security.Cryptography;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Papey.Data;
using Papey.Models;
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
    // The shared PEC test terminal can already contain low numeric order IDs.
    private const long ParsianTestOrderOffset = 19_091_000_000_000_000L;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);
    private sealed record Attempt(string Gateway, long Amount, int OrderId, string Authority, string User, long? ProviderOrderId);
    private static readonly string[] DigiPayCallbackFields = ["result", "amount", "providerId", "trackingCode", "type"];

    public static string? ZarinpalCallback(IConfiguration config) =>
        Uri.TryCreate(config["PAYMENT_TEST_ORIGIN"] ?? config["ZARINPAL_CALLBACK_URL"] ?? config["SITE_URL"], UriKind.Absolute, out var origin)
        && origin.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(origin.UserInfo)
            ? new Uri(origin, Return).AbsoluteUri : null;

    public static string? DigiPayCallback(IConfiguration config) =>
        Uri.TryCreate(config["PAYMENT_TEST_ORIGIN"] ?? config["ZARINPAL_CALLBACK_URL"] ?? config["SITE_URL"], UriKind.Absolute, out var origin)
        && origin.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(origin.UserInfo)
            ? new Uri(origin, DigiPayService.CallbackPath).AbsoluteUri : null;

    public static void Map(WebApplication app)
    {
        app.MapMethods(DigiPayService.CallbackPath, new[] { HttpMethods.Get, HttpMethods.Post }, async (HttpRequest request,
            IDbContextFactory<AppDbContext> factory) =>
        {
            var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (HttpMethods.IsGet(request.Method))
            {
                foreach (var key in DigiPayCallbackFields)
                    fields[key] = request.Query[key].ToString();
            }
            else if (request.HasFormContentType)
            {
                var form = await request.ReadFormAsync();
                foreach (var key in DigiPayCallbackFields)
                    fields[key] = form[key].ToString();
            }
            else if (request.HasJsonContentType())
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(request.Body);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var key in DigiPayCallbackFields)
                        {
                            if (!doc.RootElement.TryGetProperty(key, out var value)) continue;
                            fields[key] = value.ValueKind switch
                            {
                                JsonValueKind.String => value.GetString(),
                                JsonValueKind.Number => value.GetRawText(),
                                JsonValueKind.True => "true",
                                JsonValueKind.False => "false",
                                _ => null
                            };
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }

            var query = fields.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value);
            var providerId = fields.TryGetValue("providerId", out var rawProviderId) ? rawProviderId?.Trim() : null;
            var isCheckout = false;
            if (!string.IsNullOrWhiteSpace(providerId) && !providerId.StartsWith("PT-", StringComparison.Ordinal))
            {
                await using var db = await factory.CreateDbContextAsync();
                var authority = DigiPayService.CheckoutAuthority(providerId);
                isCheckout = await db.Orders.AsNoTracking().AnyAsync(o =>
                    o.PaymentMethod == PaymentMethods.DigiPay
                    && o.PaymentAuthority == authority
                    && !o.OrderNumber.StartsWith("PT-"));
            }
            return Results.Redirect(QueryHelpers.AddQueryString(isCheckout ? DigiPayService.ReturnPath : Return, query));
        }).DisableAntiforgery();

        var endpoints = app.MapGroup(Page).RequireAuthorization(policy => policy.RequireRole("Admin"));
        endpoints.MapPost("/start", async (HttpContext http, [FromForm] long amount, [FromForm] string gateway, [FromForm] int variantId,
            IConfiguration config, ZarinpalService zarinpal, ParsianService parsian, DigiPayService digipay,
            IDataProtectionProvider protection, IDbContextFactory<AppDbContext> factory) =>
        {
            if (amount is < 1000 or > 100_000_000 || amount % 10 != 0 || gateway is not ("parsian" or "zarinpal" or "digipay"))
                return Message("مبلغ یا درگاه معتبر نیست.");

            var user = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!int.TryParse(user, out var userId)) return Results.Unauthorized();

            await using var db = await factory.CreateDbContextAsync();
            var address = await db.Addresses.Where(a => a.UserId == userId)
                .OrderByDescending(a => a.IsDefault).ThenBy(a => a.Id).FirstOrDefaultAsync();
            if (address is null) return Message("ابتدا یک آدرس در حساب خود ثبت کنید.");

            var callback = ZarinpalCallback(config);
            var digiPayCallback = DigiPayCallback(config);
            var cellNumber = SmsService.NormalizePhone(address.ReceiverPhone);
            if (gateway == "digipay")
            {
                if (!digipay.IsConfigured) return Message("درگاه دیجی‌پی پیکربندی نشده است.");
                if (digiPayCallback is null) return Message("آدرس HTTPS بازگشت تست تنظیم نشده است.");
                if (cellNumber is null) return Message("شماره موبایل آدرس ذخیره‌شده برای دیجی‌پی معتبر نیست.");
            }

            await using var transaction = await db.Database.BeginTransactionAsync();
            var variant = await db.ProductVariants.AsNoTracking().Include(v => v.Product)
                .SingleOrDefaultAsync(v => v.Id == variantId);
            if (variant is null || !ProductInventory.CanOrder(variant, 1)) return Message("این مدل در حال حاضر موجود نیست.");

            var price = amount / 10m;
            var order = new Order
            {
                OrderNumber = "PT-" + Guid.NewGuid().ToString("N")[..16],
                PaymentMethod = gateway,
                UserId = userId,
                CustomerName = address.ReceiverName,
                CustomerPhone = address.ReceiverPhone,
                Province = address.Province,
                City = address.City,
                FullAddress = address.FullAddress,
                PostalCode = address.PostalCode,
                TotalAmount = price,
                GrandTotal = price,
                Items = [new OrderItem
                {
                    ProductId = variant.ProductId,
                    ProductVariantId = variant.Id,
                    ProductName = variant.Product.Name,
                    Color = variant.Color,
                    Size = variant.Size,
                    Quantity = 1,
                    UnitPrice = price,
                    LineTotal = price
                }]
            };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            var providerOrderId = ParsianTestOrderOffset + order.Id;
            var payment = gateway switch
            {
                "parsian" => await parsian.RequestAsync(amount, providerOrderId),
                "digipay" => await digipay.RequestAsync(amount, cellNumber!, order.OrderNumber, digiPayCallback!,
                    variant.Id.ToString(CultureInfo.InvariantCulture), brand: null, categoryId: variant.Product.CategoryId.ToString(CultureInfo.InvariantCulture)),
                _ => callback is null
                    ? new PaymentRequestResult(false, null, null, "آدرس HTTPS بازگشت تست تنظیم نشده است.")
                    : await zarinpal.RequestPaymentAsync(amount, "تست درگاه مدیریت پاپی", callbackUrl: callback)
            };
            if (!payment.Success) return Message(payment.Error ?? "درخواست پرداخت پذیرفته نشد.");

            order.PaymentAuthority = "test:" + payment.Authority;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            var attempt = new Attempt(gateway, amount, order.Id, payment.Authority!, user!, providerOrderId);
            http.Response.Cookies.Append(Cookie, Protector(protection).Protect(JsonSerializer.Serialize(attempt), Lifetime),
                new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = Page, MaxAge = Lifetime });
            return Results.Redirect(payment.PaymentUrl!);
        });

        endpoints.MapGet("/return", async (HttpContext http, ZarinpalService zarinpal, ParsianService parsian, DigiPayService digipay,
            IDataProtectionProvider protection, IDbContextFactory<AppDbContext> factory) =>
        {
            if (!http.Request.Cookies.TryGetValue(Cookie, out var state))
                return Message("نشست تست پیدا نشد. تست را در همین مرورگر شروع کنید.");

            Attempt? attempt;
            try { attempt = JsonSerializer.Deserialize<Attempt>(Protector(protection).Unprotect(state)); }
            catch (CryptographicException) { return Message("مهلت تست به پایان رسیده است."); }
            if (attempt is null || attempt.User != http.User.FindFirstValue(ClaimTypes.NameIdentifier)) return Results.Forbid();

            var query = http.Request.Query;
            var isParsian = attempt.Gateway == "parsian";
            var isDigiPay = attempt.Gateway == "digipay";
            var token = 0L;
            var digiPayTrackingCode = string.Empty;
            var digiPayType = 0;

            if (isDigiPay)
            {
                var callbackProviderId = query["providerId"].ToString().Trim();
                if (!string.IsNullOrEmpty(callbackProviderId) && !string.Equals(callbackProviderId, attempt.Authority, StringComparison.Ordinal))
                    return Message("شناسه پرداخت با تست فعال مطابقت ندارد.");
                var callbackResult = query["result"].ToString().Trim();
                if (!string.IsNullOrEmpty(callbackResult) && !string.Equals(callbackResult, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                    return Message("پرداخت تست لغو شد یا ناموفق بود.");
                digiPayTrackingCode = query["trackingCode"].ToString().Trim();
                if (string.IsNullOrWhiteSpace(digiPayTrackingCode))
                    return Message("پرداخت تست لغو شد یا ناموفق بود.");
                var callbackAmount = query["amount"].ToString().Trim();
                if (!string.IsNullOrEmpty(callbackAmount)
                    && (!long.TryParse(callbackAmount, NumberStyles.None, CultureInfo.InvariantCulture, out var rawAmount) || rawAmount != attempt.Amount))
                    return Message("مبلغ پرداخت با تست فعال مطابقت ندارد.");
                var callbackType = query["type"].ToString().Trim();
                if (!string.IsNullOrEmpty(callbackType)
                    && (!int.TryParse(callbackType, NumberStyles.None, CultureInfo.InvariantCulture, out digiPayType) || digiPayType < 0))
                    return Message("نوع پرداخت دیجی‌پی معتبر نیست.");
            }
            else
            {
                var authority = isParsian
                    ? ParsianService.TryToken(query["Token"], out token) ? ParsianService.Authority(token) : null
                    : query["Authority"].ToString();
                if (attempt.Authority != authority) return Message("شناسه پرداخت با تست فعال مطابقت ندارد.");
                if (query["Status"] != (isParsian ? "0" : "OK")) return Message("پرداخت تست لغو شد یا ناموفق بود.");
            }

            await using var db = await factory.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var orders = await db.Orders.FromSqlInterpolated(
                $"SELECT * FROM \"Orders\" WHERE \"Id\" = {attempt.OrderId} FOR UPDATE").ToListAsync();
            var order = orders.SingleOrDefault();
            if (order is null || !order.IsPaymentTest || order.PaymentAuthority != "test:" + attempt.Authority)
                return Message("سفارش تست پیدا نشد.");
            if (order.PaidAt is not null) return Results.Redirect($"/account/orders/{order.Id}");

            var variantId = await db.OrderItems.Where(item => item.OrderId == order.Id)
                .Select(item => item.ProductVariantId).SingleAsync();
            if (await ProductInventory.ReserveAsync(db, variantId, 1) is null)
                return Message("موجودی محصول تغییر کرده است؛ پرداخت سفارش تأیید نشد.");

            string paymentRefId;
            if (isDigiPay)
            {
                var result = await digipay.VerifyAsync(digiPayTrackingCode, attempt.Authority, digiPayType, attempt.Amount);
                if (!result.Success) return Message(result.Error ?? "تأیید پرداخت انجام نشد.");
                paymentRefId = result.TrackingCode!;
            }
            else if (isParsian)
            {
                var result = await parsian.VerifyAsync(token, attempt.ProviderOrderId ?? attempt.OrderId, attempt.Amount);
                if (!result.Success) return Message(result.Error ?? "تأیید پرداخت انجام نشد.");
                paymentRefId = result.RefId.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var result = await zarinpal.VerifyPaymentAsync(attempt.Authority, attempt.Amount);
                if (!result.Success) return Message(result.Error ?? "تأیید پرداخت انجام نشد.");
                paymentRefId = result.RefId.ToString(CultureInfo.InvariantCulture);
            }

            order.Status = OrderStatus.Paid;
            order.PaidAt = DateTime.UtcNow;
            order.PaymentMethod = attempt.Gateway;
            order.PaymentRefId = paymentRefId;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            http.Response.Cookies.Delete(Cookie, new CookieOptions { Path = Page, Secure = true });
            return Results.Redirect($"/account/orders/{order.Id}");
        });
    }

    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider) =>
        provider.CreateProtector("Papey.Admin.PaymentTest.v1").ToTimeLimitedDataProtector();

    private static IResult Message(string message) => Results.Redirect(QueryHelpers.AddQueryString(Page, "message", message));
}
