using Microsoft.EntityFrameworkCore;
using Papey.Data;
using Papey.Models;

namespace Papey.Services;

public sealed record OrderCancellationResult(bool Success, string Message);

public sealed class OrderCancellationService(IDbContextFactory<AppDbContext> factory, ZarinpalService zarinpal)
{
    public static bool IsZarinpalOrder(Order order) =>
        string.Equals(order.PaymentMethod?.Trim(), PaymentMethods.Zarinpal, StringComparison.OrdinalIgnoreCase);

    public static string? ZarinpalAuthority(Order order)
    {
        if (!IsZarinpalOrder(order)) return null;
        var authority = order.PaymentAuthority?.Trim();
        if (order.IsPaymentTest && authority is not null && authority.StartsWith("test:", StringComparison.Ordinal))
            authority = authority["test:".Length..];
        return ZarinpalService.ValidAuthority(authority) ? authority : null;
    }

    public static bool CanCancel(Order order) =>
        IsZarinpalOrder(order)
        && order.PaidAt is not null
        && order.Status is (OrderStatus.Paid or OrderStatus.Processing or OrderStatus.Shipped or OrderStatus.Delivered)
        && ZarinpalAuthority(order) is not null;

    public async Task<OrderCancellationResult> CancelAsync(int orderId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Orders.FromSqlInterpolated($"SELECT * FROM \"Orders\" WHERE \"Id\" = {orderId} FOR UPDATE").ToListAsync(ct);
        var order = rows.SingleOrDefault();
        if (order is null) return new(false, "سفارش پیدا نشد.");
        if (!IsZarinpalOrder(order))
            return new(false, "لغو سفارش و بازگشت وجه فقط برای سفارش‌های زرین‌پال در دسترس است.");
        if (order.Status == OrderStatus.Cancelled)
            return new(false, "این سفارش قبلاً لغو شده است.");
        if (!CanCancel(order))
            return new(false, "فقط سفارش پرداخت‌شده زرین‌پال با شناسه پرداخت معتبر قابل لغو است.");
        var reverse = await zarinpal.ReversePaymentAsync(ZarinpalAuthority(order)!);
        if (!reverse.Success)
            return new(false, reverse.Error ?? "بازگشت وجه زرین‌پال انجام نشد.");
        order.Status = OrderStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, $"سفارش {order.OrderNumber} لغو شد و مبلغ از طریق زرین‌پال به پرداخت‌کننده بازگردانده شد.");
    }
}
