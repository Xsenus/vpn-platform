using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using VpnPlatform.Api.Security;
using VpnPlatform.Application.Abstractions;
using VpnPlatform.Application.Common;
using VpnPlatform.Application.DTOs;
using VpnPlatform.Application.Services;
using VpnPlatform.Domain.Enums;

namespace VpnPlatform.Api.Controllers.Me;

public sealed record MiniAppTariffDto(Guid Id, string Name, string Description, int DurationDays, int Stars);
public sealed record MiniAppInvoiceRequest(Guid TariffId, Guid? SubscriptionId = null);

[ApiController]
[Authorize]
[Route("api/me/telegram/mini-app")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TelegramMiniAppController(
    IApplicationDbContext db,
    TelegramStarsPricing pricing,
    CatalogService catalog,
    TelegramBotService bot,
    TelegramBotRuntimeSettingsService settings,
    OrderService orders) : ControllerBase
{
    [HttpGet("tariffs")]
    public async Task<IActionResult> GetTariffs(CancellationToken cancellationToken)
    {
        if (ResolveUserId() is not { } userId)
        {
            return Unauthorized();
        }

        if (!await CanPayAsync(userId, cancellationToken))
        {
            return Ok(Array.Empty<MiniAppTariffDto>());
        }

        var prices = await pricing.LoadAsync(cancellationToken);
        var tariffs = await catalog.GetPublicTariffsAsync(cancellationToken);
        return Ok(tariffs.Where(tariff => prices.ContainsKey(tariff.Slug))
            .Select(tariff => new MiniAppTariffDto(tariff.Id, tariff.Name, tariff.Description, tariff.DurationDays, prices[tariff.Slug]))
            .ToArray());
    }

    [HttpPost("invoice")]
    [EnableRateLimiting(ApiRateLimitPolicies.PublicCheckout)]
    public async Task<IActionResult> CreateInvoice(MiniAppInvoiceRequest request, CancellationToken cancellationToken)
    {
        if (ResolveUserId() is not { } userId)
        {
            return Unauthorized();
        }

        if (!await CanPayAsync(userId, cancellationToken))
        {
            return Conflict(new { error = "Оплата Telegram Stars сейчас недоступна." });
        }

        var slug = request.SubscriptionId.HasValue
            ? await db.Tariffs.Where(tariff => tariff.Id == request.TariffId && tariff.IsActive)
                .Select(tariff => tariff.Slug).SingleOrDefaultAsync(cancellationToken)
            : (await catalog.GetPublicTariffsAsync(cancellationToken)).FirstOrDefault(tariff => tariff.Id == request.TariffId)?.Slug;
        var prices = await pricing.LoadAsync(cancellationToken);
        if (slug is null || !prices.TryGetValue(slug, out var stars))
        {
            return NotFound(new { error = "Тариф недоступен для оплаты Stars." });
        }

        var type = request.SubscriptionId.HasValue ? OrderType.Renewal : OrderType.NewSubscription;
        var order = await orders.CreateOrderAsync(new CreateOrderCommand(userId, request.TariffId,
            type, ChannelType.Telegram, PaymentProvider.TelegramStars, null, false,
            RenewalSubscriptionId: request.SubscriptionId, TelegramStarsPrice: stars), cancellationToken);
        if (!order.IsSuccess || order.Value is null)
        {
            return order.IsRetryable
                ? Conflict(new { error = "Заказ изменился. Повторите запрос." })
                : BadRequest(new { error = "Не удалось создать заказ для выбранного тарифа или подписки." });
        }

        var invoice = await bot.PrepareMiniAppInvoiceAsync(userId, order.Value.Id, cancellationToken);
        return invoice.IsSuccess ? Ok(invoice.Value) : Conflict(new { error = invoice.Error });
    }

    [HttpPost("orders/{orderId:guid}/invoice")]
    [EnableRateLimiting(ApiRateLimitPolicies.PublicCheckout)]
    public async Task<IActionResult> OpenExistingInvoice(Guid orderId, CancellationToken cancellationToken)
    {
        if (ResolveUserId() is not { } userId)
        {
            return Unauthorized();
        }

        if (!await CanPayAsync(userId, cancellationToken))
        {
            return Conflict(new { error = "Оплата Telegram Stars сейчас недоступна." });
        }

        var invoice = await bot.PrepareMiniAppInvoiceAsync(userId, orderId, cancellationToken);
        return invoice.IsSuccess ? Ok(invoice.Value) : Conflict(new { error = invoice.Error });
    }

    private async Task<bool> CanPayAsync(Guid userId, CancellationToken cancellationToken)
    {
        var runtime = await settings.LoadAsync(cancellationToken);
        return runtime.Enabled && !string.IsNullOrWhiteSpace(runtime.BotToken) && TelegramMiniAppLaunch.NormalizeUrl(runtime.WebAppUrl) is not null
            && await db.TelegramAccounts.AnyAsync(account => account.UserId == userId && !account.IsBlocked, cancellationToken)
            && await bot.IsStarsCheckoutAvailableAsync(cancellationToken);
    }

    private Guid? ResolveUserId()
        => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"), out var userId) ? userId : null;
}
