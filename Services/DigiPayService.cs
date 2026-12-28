using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Papey.Services;

public sealed record DigiPayVerifyResult(bool Success, string? TrackingCode, string? Error);
public sealed record DigiPayBasketItem(string ProductCode, int Count = 1, string? Brand = null, string? CategoryId = null);

public sealed class DigiPayService
{
    private const string BaseUrl = "https://api.mydigipay.com/digipay/api";
    public const string CallbackPath = "/payment/digipay/callback";
    public const string ReturnPath = "/payment/digipay/return";
    public const string CheckoutAuthorityPrefix = "digipay:";
    public static string CheckoutAuthority(string providerId) => CheckoutAuthorityPrefix + providerId;
    private const int VerifyMaxRetries = 4;
    private const int VerifyRetryDelaySeconds = 3;
    private static readonly TimeSpan TokenSafetyMargin = TimeSpan.FromMinutes(1);

    private readonly HttpClient _http;
    private readonly ILogger<DigiPayService> _logger;
    private readonly string _username;
    private readonly string _password;
    private readonly string _clientId;
    private readonly string _clientSecret;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _tokenExpiresAt;

    public DigiPayService(IConfiguration config, ILogger<DigiPayService> logger, HttpClient? http = null)
    {
        _logger = logger;
        _username = config["DIGIPAY_USERNAME"]?.Trim() ?? "";
        _password = config["DIGIPAY_PASSWORD"] ?? "";
        _clientId = config["DIGIPAY_CLIENT_ID"]?.Trim() ?? "";
        _clientSecret = config["DIGIPAY_CLIENT_SECRET"] ?? "";
        _http = http ?? new HttpClient();
        _http.Timeout = TimeSpan.FromSeconds(20);
        IsConfigured = config.GetValue<bool>("DIGIPAY_ENABLED")
            && !string.IsNullOrWhiteSpace(_username)
            && !string.IsNullOrWhiteSpace(_password)
            && !string.IsNullOrWhiteSpace(_clientId)
            && !string.IsNullOrWhiteSpace(_clientSecret);
    }

    public bool IsConfigured { get; }

    public Task<PaymentRequestResult> RequestAsync(long amountRials, string cellNumber, string providerId, string callbackUrl,
        string productCode, string? brand = null, string? categoryId = null) =>
        RequestAsync(amountRials, cellNumber, providerId, callbackUrl,
            new[] { new DigiPayBasketItem(productCode, 1, brand, categoryId) });

    public async Task<PaymentRequestResult> RequestAsync(long amountRials, string cellNumber, string providerId, string callbackUrl,
        IReadOnlyList<DigiPayBasketItem> items)
    {
        if (!IsConfigured)
            return new(false, null, null, "درگاه دیجی‌پی پیکربندی نشده است.");
        if (amountRials < 1000 || !Regex.IsMatch(cellNumber, @"^09[0-9]{9}$") || string.IsNullOrWhiteSpace(providerId)
            || providerId.Length > 100 || items is null || items.Count == 0
            || items.Any(item => string.IsNullOrWhiteSpace(item.ProductCode) || item.Count <= 0)
            || !Uri.TryCreate(callbackUrl, UriKind.Absolute, out var callbackUri) || callbackUri.Scheme != Uri.UriSchemeHttps)
            return new(false, null, null, "مشخصات درخواست پرداخت دیجی‌پی معتبر نیست.");

        var payload = new
        {
            amount = amountRials,
            cellNumber,
            providerId,
            callbackUrl,
            basketDetailsDto = new
            {
                basketId = providerId.Length <= 30 ? providerId : providerId[..30],
                items = items.Select(item => new
                {
                    sellerId = 1,
                    supplierId = 1,
                    productCode = item.ProductCode,
                    brand = item.Brand ?? string.Empty,
                    productType = 1,
                    count = item.Count,
                    categoryId = string.IsNullOrWhiteSpace(item.CategoryId) ? "0" : item.CategoryId
                }).ToArray()
            }
        };

        var response = await SendAuthorizedJsonAsync("/tickets/business?type=11", JsonSerializer.Serialize(payload), "create ticket");
        if (response.Error is not null)
            return new(false, null, null, response.Error);
        if (response.StatusCode == (int)HttpStatusCode.Unauthorized)
            return new(false, null, null, AuthFailure(response.Body));

        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            var root = doc.RootElement;
            if (response.StatusCode is >= 200 and < 300
                && TryResultStatus(root, out var status) && status == 0
                && root.TryGetProperty("redirectUrl", out var redirect) && redirect.ValueKind == JsonValueKind.String
                && Uri.TryCreate(redirect.GetString(), UriKind.Absolute, out var redirectUri)
                && redirectUri.Scheme == Uri.UriSchemeHttps)
                return new(true, providerId, redirect.GetString(), null);

            var detail = ExtractMessage(root);
            return new(false, null, null, Math.Abs(response.StatusCode) is >= 300 and < 600
                ? $"درخواست پرداخت دیجی‌پی پذیرفته نشد (کد {response.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}")}"
                : string.IsNullOrWhiteSpace(detail) ? "درخواست پرداخت دیجی‌پی پذیرفته نشد." : $"درخواست پرداخت دیجی‌پی پذیرفته نشد: {detail}");
        }
        catch (JsonException)
        {
            return new(false, null, null, "پاسخ درگاه دیجی‌پی معتبر نیست.");
        }
    }

    public async Task<DigiPayVerifyResult> VerifyAsync(string trackingCode, string providerId, int type, long amountRials)
    {
        if (!IsConfigured)
            return new(false, null, "درگاه دیجی‌پی در دسترس نیست.");
        if (string.IsNullOrWhiteSpace(trackingCode) || string.IsNullOrWhiteSpace(providerId) || amountRials <= 0 || type < 0)
            return new(false, null, "مشخصات تأیید پرداخت معتبر نیست.");

        var path = "/purchases/verify?type=" + type.ToString(CultureInfo.InvariantCulture);
        var json = JsonSerializer.Serialize(new { trackingCode, providerId });

        for (var attempt = 0; attempt <= VerifyMaxRetries; attempt++)
        {
            var response = await SendAuthorizedJsonAsync(path, json, "verify payment");
            if (response.Error is not null)
                return new(false, null, response.Error);
            if (response.StatusCode == (int)HttpStatusCode.Unauthorized)
                return new(false, null, AuthFailure(response.Body));
            if (response.StatusCode is < 200 or >= 300)
            {
                var detail = TryMessage(response.Body);
                return new(false, null, $"تأیید پرداخت دیجی‌پی انجام نشد (کد {response.StatusCode}){(string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}")}");
            }

            try
            {
                using var doc = JsonDocument.Parse(response.Body);
                var root = doc.RootElement;
                if (!TryResultStatus(root, out var status))
                    return new(false, null, "پاسخ تأیید پرداخت دیجی‌پی معتبر نیست.");
                if (status == 9011)
                {
                    if (attempt < VerifyMaxRetries)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(VerifyRetryDelaySeconds));
                        continue;
                    }
                    return new(false, null, "پرداخت در انتظار تأیید دیجی‌پی است؛ کمی بعد دوباره تلاش کنید.");
                }
                if (status != 0)
                {
                    var detail = ExtractMessage(root);
                    return new(false, null, string.IsNullOrWhiteSpace(detail) ? "تأیید پرداخت دیجی‌پی انجام نشد." : $"تأیید پرداخت دیجی‌پی انجام نشد: {detail}");
                }

                var returnedTracking = root.TryGetProperty("trackingCode", out var tracking) && tracking.ValueKind == JsonValueKind.String
                    ? tracking.GetString() : null;
                var returnedProvider = root.TryGetProperty("providerId", out var provider) && provider.ValueKind == JsonValueKind.String
                    ? provider.GetString() : null;
                long? returnedAmount = null;
                if (root.TryGetProperty("amount", out var amount))
                {
                    if (amount.ValueKind == JsonValueKind.Number && amount.TryGetInt64(out var value))
                        returnedAmount = value;
                    else if (amount.ValueKind == JsonValueKind.String
                        && long.TryParse(amount.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAmount))
                        returnedAmount = parsedAmount;
                }
                if (!string.Equals(returnedTracking, trackingCode, StringComparison.Ordinal)
                    || !string.Equals(returnedProvider, providerId, StringComparison.Ordinal)
                    || returnedAmount != amountRials)
                {
                    _logger.LogWarning("DigiPay verify response did not match the stored order for providerId {ProviderId}.", providerId);
                    return new(false, null, "تأیید پرداخت دیجی‌پی با اطلاعات سفارش مطابقت ندارد.");
                }
                return new(true, trackingCode, null);
            }
            catch (JsonException)
            {
                return new(false, null, "پاسخ تأیید پرداخت دیجی‌پی معتبر نیست.");
            }
        }

        return new(false, null, "تأیید پرداخت دیجی‌پی انجام نشد.");
    }

    private async Task<ApiResponse> SendAuthorizedJsonAsync(string pathAndQuery, string json, string operation)
    {
        var token = await EnsureTokenAsync();
        if (token.AccessToken is null)
            return new(0, "", token.Error ?? "احراز هویت دیجی‌پی ناموفق بود.");

        var first = await SendJsonAsync(pathAndQuery, json, token.AccessToken, operation);
        if (first.StatusCode != (int)HttpStatusCode.Unauthorized)
            return first;

        var renewed = await EnsureTokenAsync(token.AccessToken);
        if (renewed.AccessToken is null)
            return new(0, "", renewed.Error ?? "احراز هویت دیجی‌پی ناموفق بود.");
        if (string.Equals(renewed.AccessToken, token.AccessToken, StringComparison.Ordinal))
            return first;
        return await SendJsonAsync(pathAndQuery, json, renewed.AccessToken, operation);
    }

    private async Task<ApiResponse> SendJsonAsync(string pathAndQuery, string json, string accessToken, string operation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + pathAndQuery);
            request.Headers.TryAddWithoutValidation("Agent", "WEB");
            request.Headers.TryAddWithoutValidation("Digipay-Version", "2022-02-02");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("DigiPay {Operation} failed with HTTP {StatusCode}.", operation, (int)response.StatusCode);
            return new((int)response.StatusCode, body, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("DigiPay {Operation} request failed ({Failure}).", operation, ex.GetType().Name);
            return new(0, "", "ارتباط با درگاه دیجی‌پی برقرار نشد؛ کمی بعد دوباره تلاش کنید.");
        }
    }

    private async Task<TokenResult> EnsureTokenAsync(string? staleToken = null)
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt
                && (staleToken is null || !string.Equals(_accessToken, staleToken, StringComparison.Ordinal)))
                return new(true, _accessToken, null);

            if (!string.IsNullOrWhiteSpace(_refreshToken))
            {
                var refreshed = await RequestTokenAsync(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = _refreshToken!
                }, "refresh token");
                if (refreshed.Success)
                {
                    StoreToken(refreshed);
                    return refreshed;
                }
                _accessToken = null;
                _refreshToken = null;
                _tokenExpiresAt = DateTimeOffset.MinValue;
            }

            var result = await RequestTokenAsync(new Dictionary<string, string>
            {
                ["username"] = _username,
                ["password"] = _password,
                ["grant_type"] = "password"
            }, "login");
            if (result.Success)
                StoreToken(result);
            return result;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void StoreToken(TokenResult token)
    {
        _accessToken = token.AccessToken;
        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
            _refreshToken = token.RefreshToken;
        var seconds = Math.Max(0, token.ExpiresIn - (int)TokenSafetyMargin.TotalSeconds);
        _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
    }

    private async Task<TokenResult> RequestTokenAsync(Dictionary<string, string> form, string operation)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/oauth/token");
            request.Headers.TryAddWithoutValidation("Agent", "WEB");
            request.Headers.TryAddWithoutValidation("Digipay-Version", "2022-02-02");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_clientId}:{_clientSecret}")));
            request.Content = new FormUrlEncodedContent(form);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded") { CharSet = "utf-8" };

            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            JsonElement root = default;
            var parsed = false;
            try
            {
                using var doc = JsonDocument.Parse(body);
                root = doc.RootElement.Clone();
                parsed = true;
            }
            catch (JsonException)
            {
            }

            if (response.IsSuccessStatusCode && parsed
                && root.TryGetProperty("access_token", out var access) && access.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(access.GetString()))
            {
                var refresh = root.TryGetProperty("refresh_token", out var refreshValue) && refreshValue.ValueKind == JsonValueKind.String
                    ? refreshValue.GetString() : null;
                var expiresIn = root.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds) ? seconds : 3599;
                return new(true, access.GetString(), null, refresh, expiresIn);
            }

            _logger.LogWarning("DigiPay {Operation} failed with HTTP {StatusCode}.", operation, (int)response.StatusCode);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var detail = parsed ? ExtractAuthDetail(root) : null;
                return new(false, null, string.IsNullOrWhiteSpace(detail)
                    ? "احراز هویت دیجی‌پی ناموفق بود (کد 401)؛ Client ID/Secret یا فعال بودن حساب پذیرنده را بررسی کنید."
                    : $"ورود به دیجی‌پی ناموفق بود: {detail}");
            }

            var message = parsed ? ExtractMessage(root) : null;
            return new(false, null, $"دریافت توکن دیجی‌پی ناموفق بود (کد {(int)response.StatusCode}){(string.IsNullOrWhiteSpace(message) ? "." : $": {message}")}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            _logger.LogWarning("DigiPay {Operation} request failed ({Failure}).", operation, ex.GetType().Name);
            return new(false, null, "ارتباط با درگاه دیجی‌پی برقرار نشد؛ کمی بعد دوباره تلاش کنید.");
        }
    }

    private static bool TryResultStatus(JsonElement root, out int status)
    {
        status = 0;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("status", out var value) && value.TryGetInt32(out status);
    }

    private static string? TryMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ExtractMessage(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractAuthDetail(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("message", out var resultMessage) && resultMessage.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(resultMessage.GetString()))
            return resultMessage.GetString()!.Trim();
        if (root.TryGetProperty("error_description", out var description) && description.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(description.GetString()))
            return description.GetString()!.Trim();
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(error.GetString()))
        {
            var value = error.GetString()!.Trim();
            // The gateway's generic Spring 401 envelope only says "Unauthorized";
            // let the callers show the actionable credentials hint instead.
            if (!string.Equals(value, "Unauthorized", StringComparison.OrdinalIgnoreCase))
                return value;
        }
        return null;
    }

    private static string? ExtractMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("message", out var resultMessage) && resultMessage.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(resultMessage.GetString()))
            return resultMessage.GetString()!.Trim();
        if (root.TryGetProperty("error_description", out var description) && description.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(description.GetString()))
            return description.GetString()!.Trim();
        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(message.GetString()))
            return message.GetString()!.Trim();
        return null;
    }

    private static string AuthFailure(string body)
    {
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var detail = ExtractAuthDetail(doc.RootElement);
                if (!string.IsNullOrWhiteSpace(detail))
                    return $"احراز هویت دیجی‌پی ناموفق بود: {detail}";
            }
            catch (JsonException)
            {
            }
        }
        return "احراز هویت دیجی‌پی ناموفق بود؛ دوباره تلاش کنید.";
    }

    private sealed record ApiResponse(int StatusCode, string Body, string? Error);
    private sealed record TokenResult(bool Success, string? AccessToken, string? Error, string? RefreshToken = null, int ExpiresIn = 0);
}
