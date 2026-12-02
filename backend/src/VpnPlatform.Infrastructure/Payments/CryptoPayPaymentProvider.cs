using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VpnPlatform.Application.Abstractions;
using VpnPlatform.Application.Common;
using VpnPlatform.Application.DTOs;
using VpnPlatform.Application.Services;
using VpnPlatform.Domain.Entities;
using VpnPlatform.Domain.Enums;

namespace VpnPlatform.Infrastructure.Payments;

public sealed class CryptoPayPaymentProvider(
    IHttpClientFactory clients,
    PaymentProviderAccountService accounts,
    IClock clock) : IPaymentProvider, IPaymentWebhookVerifier, IPaymentStatusMapper
{
    public PaymentProvider Provider => PaymentProvider.CryptoPay;

    public async Task<PaymentInitResult> CreatePaymentAsync(PaymentCreateRequest request, CancellationToken cancellationToken)
    {
        if (request.Order.Channel != ChannelType.Web || PaymentProviderConfigurationRules.GetCheckoutConfigurationIssue(request.Account) is not null)
        {
            throw new InvalidOperationException("Crypto Pay is available only through a configured web checkout.");
        }

        var order = request.Order;
        var seconds = Math.Floor((order.ExpiresAt - clock.UtcNow).TotalSeconds);
        if (order.Amount <= 0 || seconds < 1 || order.Currency == "XTR" || order.Currency.Length != 3
            || !order.Currency.All(char.IsAsciiLetterUpper))
        {
            throw new InvalidOperationException("Crypto Pay requires a positive fiat order with time remaining to pay.");
        }

        var assets = PaymentProviderConfigurationRules.ReadExtraSetting(request.Account.ExtraSettingsJson, "acceptedAssets");
        var payload = new
        {
            currency_type = "fiat",
            fiat = order.Currency,
            amount = order.Amount.ToString(CultureInfo.InvariantCulture),
            accepted_assets = string.IsNullOrWhiteSpace(assets) ? "USDT,TON,BTC" : assets.Trim(),
            description = $"VPN order {order.Id:N}",
            payload = order.Id.ToString("N"),
            expires_in = (int)Math.Min(seconds, 900),
            allow_comments = false
        };
        request.Payment.RawRequest = JsonSerializer.Serialize(payload);
        var result = await CallAsync(request.Account, "createInvoice", payload, cancellationToken);
        var invoice = ReadInvoice(result);
        if (invoice.Id <= 0 || invoice.OrderId != order.Id.ToString("N") || invoice.Amount != order.Amount
            || invoice.Currency != order.Currency || invoice.Status != "active"
            || !TryReadInvoiceUrl(result, request.Account.Mode, out var checkoutUrl))
        {
            throw new InvalidOperationException("Crypto Pay did not return a matching web invoice.");
        }

        return new PaymentInitResult(invoice.Id.ToString(CultureInfo.InvariantCulture), checkoutUrl, Sanitize(invoice));
    }

    public Task<PaymentWebhookParseResult> ParseWebhookAsync(string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(rawBody);
        var root = json.RootElement;
        if (ReadString(root, "update_type") != "invoice_paid" || !root.TryGetProperty("payload", out var payload))
        {
            throw new FormatException("Crypto Pay webhook event is not an invoice payment.");
        }

        var invoice = ReadInvoice(payload);
        if (invoice.Status != "paid" || invoice.Id <= 0 || !Guid.TryParseExact(invoice.OrderId, "N", out _)
            || !root.TryGetProperty("update_id", out var updateId) || !updateId.TryGetInt64(out var eventId) || eventId <= 0)
        {
            throw new FormatException("Crypto Pay webhook is missing payment identity.");
        }

        return Task.FromResult(new PaymentWebhookParseResult(
            eventId.ToString(CultureInfo.InvariantCulture), "invoice_paid", invoice.Id.ToString(CultureInfo.InvariantCulture),
            PaymentStatus.Succeeded, Sanitize(invoice), false, invoice.Amount, invoice.Currency, true, InternalOrderId: invoice.OrderId));
    }

    public async Task<PaymentWebhookVerificationResult> VerifyAsync(PaymentProviderAccount account, PaymentWebhookParseResult parsed,
        string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        const string method = "crypto-pay-hmac-and-invoice";
        var token = accounts.GetSecretKey(account);
        if (string.IsNullOrWhiteSpace(token) || !headers.TryGetValue("crypto-pay-api-signature", out var received)
            || received.Length != 64 || !received.All(Uri.IsHexDigit))
        {
            return new PaymentWebhookVerificationResult(false, method, "Crypto Pay signature is missing or malformed.");
        }

        var key = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(rawBody));
        if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(received)))
        {
            return new PaymentWebhookVerificationResult(false, method, "Crypto Pay signature does not match.");
        }

        var invoice = await GetInvoiceAsync(account, parsed.PaymentId, cancellationToken);
        var matches = invoice.Status == "paid" && invoice.Amount == parsed.Amount && invoice.Currency == parsed.Currency
            && invoice.OrderId == parsed.InternalOrderId;
        return new PaymentWebhookVerificationResult(matches, method, matches ? null : "Crypto Pay invoice does not match the payment notification.");
    }

    public async Task<PaymentStatusResult> GetStatusAsync(PaymentAttempt payment, PaymentProviderAccount account, CancellationToken cancellationToken)
    {
        var invoice = await GetInvoiceAsync(account, payment.ProviderPaymentId, cancellationToken);
        var paid = invoice.Status == "paid";
        return new PaymentStatusResult(payment.ProviderPaymentId, MapPaymentStatus(invoice.Status, paid), Sanitize(invoice),
            Amount: invoice.Amount, Currency: invoice.Currency, InternalOrderId: invoice.OrderId, Paid: paid);
    }

    public PaymentStatus MapPaymentStatus(string providerStatus, bool paid) => providerStatus switch
    {
        "active" => PaymentStatus.Pending,
        "paid" when paid => PaymentStatus.Succeeded,
        "expired" => PaymentStatus.Cancelled,
        _ => PaymentStatus.Unknown
    };

    public RefundStatus MapRefundStatus(string providerStatus) => RefundStatus.Unknown;

    public Task<PaymentRefundResult> RefundAsync(PaymentAttempt payment, PaymentProviderAccount account, decimal amount, string reason, CancellationToken cancellationToken)
        => throw new NotSupportedException("Crypto Pay invoice refunds require manual reconciliation.");

    private async Task<Invoice> GetInvoiceAsync(PaymentProviderAccount account, string invoiceId, CancellationToken cancellationToken)
    {
        var result = await CallAsync(account, "getInvoices", new { invoice_ids = invoiceId }, cancellationToken);
        if (!result.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1)
        {
            throw new InvalidOperationException("Crypto Pay invoice lookup did not return one invoice.");
        }
        var invoice = ReadInvoice(items[0]);
        if (invoice.Id.ToString(CultureInfo.InvariantCulture) != invoiceId)
        {
            throw new InvalidOperationException("Crypto Pay returned an unexpected invoice id.");
        }
        return invoice;
    }

    private async Task<JsonElement> CallAsync(PaymentProviderAccount account, string method, object payload, CancellationToken cancellationToken)
    {
        if (account.Provider != Provider || account.Mode is not (PaymentProviderMode.Production or PaymentProviderMode.Sandbox))
        {
            throw new InvalidOperationException("Crypto Pay account configuration is invalid.");
        }

        var token = accounts.GetSecretKey(account);
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Crypto Pay API token is missing.");
        var baseUrl = PaymentProviderConfigurationRules.CryptoPayApiBaseUrl(account.Mode);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/{method}") { Content = JsonContent.Create(payload) };
        message.Headers.Add("Crypto-Pay-API-Token", token);
        using var response = await clients.CreateClient("CryptoPay").SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Crypto Pay {method} failed with HTTP {(int)response.StatusCode}.");
        }
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Crypto Pay {method} returned an invalid result.");
        }
        return result.Clone();
    }

    private static Invoice ReadInvoice(JsonElement item)
    {
        if (ReadString(item, "currency_type") != "fiat" || !item.TryGetProperty("invoice_id", out var id) || !id.TryGetInt64(out var invoiceId)
            || !decimal.TryParse(ReadString(item, "amount"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0
            || ReadString(item, "fiat") is not { Length: 3 } currency)
        {
            throw new FormatException("Crypto Pay invoice must contain a positive fiat amount and invoice id.");
        }
        return new Invoice(invoiceId, ReadString(item, "status"), amount, currency, ReadString(item, "payload"));
    }

    private static bool TryReadInvoiceUrl(JsonElement item, PaymentProviderMode mode, out string url)
    {
        var expectedHost = new Uri(PaymentProviderConfigurationRules.CryptoPayApiBaseUrl(mode)).Host;
        if (Uri.TryCreate(ReadString(item, "web_app_invoice_url"), UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttps && parsed.Host == expectedHost && parsed.IsDefaultPort && string.IsNullOrEmpty(parsed.UserInfo))
        {
            url = parsed.AbsoluteUri;
            return true;
        }
        url = string.Empty;
        return false;
    }

    private static string ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;

    private static string Sanitize(Invoice invoice) => JsonSerializer.Serialize(new { invoice.Id, invoice.Status, invoice.Amount, invoice.Currency });

    private sealed record Invoice(long Id, string Status, decimal Amount, string Currency, string OrderId);
}
