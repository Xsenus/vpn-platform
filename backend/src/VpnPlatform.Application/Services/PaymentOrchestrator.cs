using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VpnPlatform.Application.Abstractions;
using VpnPlatform.Application.Common;
using VpnPlatform.Application.DTOs;
using VpnPlatform.Domain.Entities;
using VpnPlatform.Domain.Enums;

namespace VpnPlatform.Application.Services;

public class PaymentOrchestrator : IPaymentWebhookProcessor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly OrderStatus[] TerminalOrderStatuses =
    {
        OrderStatus.Completed,
        OrderStatus.Cancelled,
        OrderStatus.Expired,
        OrderStatus.Refunded
    };

    private static readonly RefundStatus[] UnresolvedRefundStatuses =
    {
        RefundStatus.New,
        RefundStatus.Pending,
        RefundStatus.Unknown
    };

    private static readonly PaymentStatus[] OpenCheckoutAttemptStatuses =
    {
        PaymentStatus.New,
        PaymentStatus.Pending,
        PaymentStatus.WaitingConfirmation
    };

    private static readonly PaymentStatus[] RetryableCheckoutAttemptStatuses =
    {
        PaymentStatus.Failed,
        PaymentStatus.Cancelled
    };

    private readonly IApplicationDbContext _db;
    private readonly IPaymentProviderFactory _paymentProviderFactory;
    private readonly IEnumerable<IPaymentWebhookVerifier> _webhookVerifiers;
    private readonly PaymentProviderAccountService _providerAccounts;
    private readonly SubscriptionService _subscriptionService;
    private readonly IClock _clock;
    private readonly IRuntimeEnvironment? _runtimeEnvironment;

    public PaymentOrchestrator(
        IApplicationDbContext db,
        IPaymentProviderFactory paymentProviderFactory,
        IEnumerable<IPaymentWebhookVerifier> webhookVerifiers,
        PaymentProviderAccountService providerAccounts,
        SubscriptionService subscriptionService,
        IClock clock,
        IRuntimeEnvironment? runtimeEnvironment = null)
    {
        _db = db;
        _paymentProviderFactory = paymentProviderFactory;
        _webhookVerifiers = webhookVerifiers;
        _providerAccounts = providerAccounts;
        _subscriptionService = subscriptionService;
        _clock = clock;
        _runtimeEnvironment = runtimeEnvironment;
    }

    public async Task<Result<PaymentInitResult>> InitPaymentAsync(PaymentInitCommand command, CancellationToken cancellationToken = default)
    {
        var order = await _db.Orders.FirstOrDefaultAsync(x => x.Id == command.OrderId, cancellationToken);
        if (order is null)
        {
            return Result<PaymentInitResult>.Failure("Order not found.");
        }

        await using var processingGate = await PaymentProcessingGate.AcquireOrderAsync(order.Id, cancellationToken);
        var currentOrder = await _db.Orders.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.OrderId, cancellationToken);
        if (currentOrder is null)
        {
            return Result<PaymentInitResult>.Failure("Order not found.");
        }

        RestoreTrackedOrder(order, currentOrder);
        if (HasReceivedPayment(currentOrder))
        {
            return Result<PaymentInitResult>.Failure("Order is already paid.");
        }

        if (currentOrder.Status == OrderStatus.Cancelled)
        {
            return Result<PaymentInitResult>.Failure("Order is cancelled.");
        }

        if (currentOrder.Status == OrderStatus.Expired || currentOrder.ExpiresAt <= _clock.UtcNow)
        {
            if (currentOrder.Status != OrderStatus.Failed)
            {
                StatusStateMachine.SetOrderStatus(order, OrderStatus.Expired, _clock.UtcNow);
                await _db.SaveChangesAsync(cancellationToken);
            }

            return Result<PaymentInitResult>.Failure("Order expired.");
        }

        if (currentOrder.UserId == Guid.Empty)
        {
            return Result<PaymentInitResult>.Failure("Order must be bound to a user before payment initialization.");
        }

        if (currentOrder.PaymentProvider != command.Provider)
        {
            return Result<PaymentInitResult>.Failure("Payment provider does not match the order payment provider snapshot.");
        }

        var accountResult = await _providerAccounts.GetWebCheckoutAccountEntityAsync(command.Provider, cancellationToken);
        if (!accountResult.IsSuccess || accountResult.Value is null)
        {
            return Result<PaymentInitResult>.Failure(accountResult.Error ?? "Payment provider account is not configured.");
        }

        var account = accountResult.Value;
        var provider = _paymentProviderFactory.Get(command.Provider);
        var now = _clock.UtcNow;
        var requestedReturnUrl = !string.IsNullOrWhiteSpace(command.ReturnUrl)
            ? command.ReturnUrl.Trim()
            : !string.IsNullOrWhiteSpace(account.ReturnUrl)
                ? account.ReturnUrl
                : "http://localhost:5174/payments";
        if (!TryNormalizeHttpUrl(requestedReturnUrl, out var returnUrl))
        {
            return Result<PaymentInitResult>.Failure("Payment return URL must be an absolute http/https URL without embedded credentials.");
        }

        var orderPayments = _db.Payments.Where(x => x.OrderId == currentOrder.Id);
        var existingPendingCandidates = await orderPayments
            .Where(x => OpenCheckoutAttemptStatuses.Contains(x.Status))
            .ToListAsync(cancellationToken);
        if (existingPendingCandidates.Any(x => x.Provider != command.Provider || x.PaymentProviderAccountId != account.Id)
            || await orderPayments.AnyAsync(x => !OpenCheckoutAttemptStatuses.Contains(x.Status)
                && !RetryableCheckoutAttemptStatuses.Contains(x.Status), cancellationToken))
        {
            return Result<PaymentInitResult>.Failure("An earlier payment must be reconciled before starting another checkout.");
        }

        var existingPending = existingPendingCandidates
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefault();

        if (existingPending is not null && !string.IsNullOrWhiteSpace(existingPending.ConfirmationUrl))
        {
            if (!TryNormalizeHttpUrl(existingPending.ConfirmationUrl, out var existingConfirmationUrl))
            {
                existingPending.StatusReason = "Stored payment confirmation URL failed the http/https safety check.";
                existingPending.UpdatedAt = now;
                await TrySavePaymentStateAsync();
                return Result<PaymentInitResult>.Failure("Stored payment confirmation URL is invalid; contact support before retrying.");
            }

            return Result<PaymentInitResult>.Success(SanitizeProviderResult(
                new PaymentInitResult(existingPending.ProviderPaymentId, existingConfirmationUrl, existingPending.RawResponse)));
        }

        var retryCount = existingPending is null
            ? await orderPayments.CountAsync(x => x.Provider == command.Provider
                && x.PaymentProviderAccountId == account.Id
                && RetryableCheckoutAttemptStatuses.Contains(x.Status), cancellationToken)
            : 0;
        var payment = existingPending ?? new PaymentAttempt
        {
            OrderId = currentOrder.Id,
            PaymentProviderAccountId = account.Id,
            Provider = command.Provider,
            ProviderMode = account.Mode,
            Amount = currentOrder.Amount,
            Currency = currentOrder.Currency,
            Status = PaymentStatus.New,
            ProviderPaymentId = $"local_{Guid.NewGuid():N}",
            IdempotencyKey = BuildPaymentIdempotencyKey(currentOrder.Id, command.Provider, account.Id, retryCount),
            ReturnUrl = returnUrl,
            RawRequest = "{}",
            RawResponse = "{}",
            CreatedAt = now,
            UpdatedAt = now
        };

        if (existingPending is null)
        {
            try
            {
                var reservation = await ReservePaymentAttemptAsync(order, currentOrder, payment, now, cancellationToken);
                if (!reservation.IsSuccess)
                {
                    return Result<PaymentInitResult>.Failure(reservation.Error!, reservation.IsRetryable);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DetachUnreservedPayment(order, currentOrder, payment);
                throw;
            }
            catch (Exception ex) when (ex is DbUpdateException or DbException)
            {
                DetachUnreservedPayment(order, currentOrder, payment);
                try
                {
                    var concurrentPayment = await _db.Payments.AsNoTracking()
                        .FirstOrDefaultAsync(x => x.IdempotencyKey == payment.IdempotencyKey
                            && OpenCheckoutAttemptStatuses.Contains(x.Status), cancellationToken);
                    if (concurrentPayment is not null && !string.IsNullOrWhiteSpace(concurrentPayment.ConfirmationUrl))
                    {
                        if (!TryNormalizeHttpUrl(concurrentPayment.ConfirmationUrl, out var concurrentConfirmationUrl))
                        {
                            return Result<PaymentInitResult>.Failure("Stored payment confirmation URL is invalid; contact support before retrying.");
                        }

                        return Result<PaymentInitResult>.Success(SanitizeProviderResult(
                            new PaymentInitResult(concurrentPayment.ProviderPaymentId, concurrentConfirmationUrl, concurrentPayment.RawResponse)));
                    }

                    if (concurrentPayment is not null)
                    {
                        return Result<PaymentInitResult>.Failure("Payment initialization is already in progress; retry shortly.");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // No provider call has happened, so a failed conflict lookup remains fail-closed.
                }

                return Result<PaymentInitResult>.Failure("Payment reservation could not be saved; the payment provider was not called.");
            }
        }
        else
        {
            payment.ReturnUrl = returnUrl;
            payment.UpdatedAt = now;
        }

        PaymentInitResult init;
        try
        {
            init = await provider.CreatePaymentAsync(new PaymentCreateRequest(currentOrder, payment, account, returnUrl), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            payment.RawRequest = SafeRawPayload(payment.RawRequest);
            payment.StatusReason = "Payment provider call was cancelled before its outcome could be confirmed.";
            payment.UpdatedAt = now;
            await TrySavePaymentStateAsync();
            throw;
        }
        catch (Exception ex)
        {
            payment.RawRequest = SafeRawPayload(payment.RawRequest);
            var safeError = SafeError(ex.Message);
            payment.StatusReason = safeError;
            payment.UpdatedAt = now;
            await TrySavePaymentStateAsync();
            return Result<PaymentInitResult>.Failure(safeError);
        }

        payment.RawRequest = SafeRawPayload(payment.RawRequest);
        init = SanitizeProviderResult(init);

        if (string.IsNullOrWhiteSpace(init.PaymentId))
        {
            payment.RawResponse = init.RawResponse;
            payment.ConfirmationUrl = string.Empty;
            payment.StatusReason = "Payment provider returned an empty payment ID.";
            payment.UpdatedAt = now;
            await TrySavePaymentStateAsync();
            return Result<PaymentInitResult>.Failure("Payment provider returned an empty payment ID; no external link was exposed.");
        }

        init = init with { PaymentId = init.PaymentId.Trim() };

        if (!TryNormalizeHttpUrl(init.RedirectUrl, out var redirectUrl))
        {
            payment.ProviderPaymentId = string.IsNullOrWhiteSpace(init.PaymentId) ? payment.ProviderPaymentId : init.PaymentId.Trim();
            payment.RawResponse = init.RawResponse;
            payment.ConfirmationUrl = string.Empty;
            payment.StatusReason = "Payment provider returned an invalid confirmation URL.";
            payment.UpdatedAt = now;
            await TrySavePaymentStateAsync();
            return Result<PaymentInitResult>.Failure("Payment provider returned an invalid confirmation URL; no external link was exposed.");
        }

        init = new PaymentInitResult(init.PaymentId, redirectUrl, init.RawResponse);

        payment.ProviderPaymentId = init.PaymentId;
        payment.RawResponse = init.RawResponse;
        payment.ConfirmationUrl = init.RedirectUrl;
        payment.StatusReason = string.Empty;
        StatusStateMachine.SetPaymentStatus(payment, PaymentStatus.Pending, now);
        payment.ProviderMode = account.Mode;
        payment.PaymentProviderAccountId = account.Id;
        RestoreTrackedOrder(order, currentOrder);
        StatusStateMachine.SetOrderStatus(order, OrderStatus.PendingPayment, now);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return Result<PaymentInitResult>.Success(init);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TrySavePaymentStateAsync();
            throw;
        }
        catch
        {
            if (await TrySavePaymentStateAsync())
            {
                return Result<PaymentInitResult>.Success(init);
            }

            return Result<PaymentInitResult>.Failure("Payment was created by the provider but its local outcome could not be finalized; retry with the same order before creating another payment.");
        }
    }

    private async Task<Result<bool>> ReservePaymentAttemptAsync(Order order, Order snapshot, PaymentAttempt payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!StatusStateMachine.CanTransition(snapshot.Status, OrderStatus.PendingPayment))
        {
            return Result<bool>.Failure("This order cannot be returned to pending payment.");
        }

        var relationalDb = _db is DbContext dbContext && dbContext.Database.IsRelational() ? dbContext : null;
        await using var transaction = relationalDb is not null
            ? await relationalDb.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (snapshot.Status == OrderStatus.Failed && snapshot.PromoCodeId.HasValue)
        {
            // A failed order no longer counts toward promo limits. Reserve the promo before making it pending.
            var promo = await new OrderService(_db, _clock).ReservePromoForOrderRetryAsync(snapshot, cancellationToken);
            if (!promo.IsSuccess)
            {
                return promo;
            }
        }

        if (relationalDb is not null)
        {
            // Serialize reservations for the same order, even when the default merchant account changes.
            var reserved = await _db.Orders
                .Where(x => x.Id == snapshot.Id && x.Status == snapshot.Status && x.PaidAt == null
                    && x.UpdatedAt == snapshot.UpdatedAt && x.ExpiresAt == snapshot.ExpiresAt
                    && x.PaymentProvider == snapshot.PaymentProvider)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, OrderStatus.PendingPayment)
                    .SetProperty(x => x.UpdatedAt, now), cancellationToken);
            if (reserved != 1 || await _db.Payments.AnyAsync(x => x.OrderId == snapshot.Id
                    && !RetryableCheckoutAttemptStatuses.Contains(x.Status), cancellationToken))
            {
                throw new DbUpdateConcurrencyException("The order changed before its payment attempt could be reserved.");
            }
        }
        else
        {
            StatusStateMachine.SetOrderStatus(order, OrderStatus.PendingPayment, now);
        }

        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            StatusStateMachine.SetOrderStatus(order, OrderStatus.PendingPayment, now);
            AcceptCheckoutOrderState(relationalDb!, order);
        }
        StatusStateMachine.SetOrderStatus(snapshot, OrderStatus.PendingPayment, now);
        return Result<bool>.Success(true);
    }

    private void DetachUnreservedPayment(Order order, Order snapshot, PaymentAttempt payment)
    {
        if (_db is DbContext dbContext)
        {
            dbContext.Entry(payment).State = EntityState.Detached;
            RestoreTrackedOrder(order, snapshot);
            AcceptCheckoutOrderState(dbContext, order);
        }
        else
        {
            _db.Payments.Remove(payment);
            RestoreTrackedOrder(order, snapshot);
        }
    }

    private static void AcceptCheckoutOrderState(DbContext dbContext, Order order)
    {
        var entry = dbContext.Entry(order);
        var status = entry.Property(x => x.Status);
        status.OriginalValue = order.Status;
        status.IsModified = false;
        var updatedAt = entry.Property(x => x.UpdatedAt);
        updatedAt.OriginalValue = order.UpdatedAt;
        updatedAt.IsModified = false;
    }

    private async Task<bool> TrySavePaymentStateAsync()
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasReceivedPayment(Order order)
        => order.PaidAt.HasValue
            || order.Status is OrderStatus.PaymentReceived
                or OrderStatus.FulfillmentInProgress
                or OrderStatus.PartiallyProcessed
                or OrderStatus.Completed
                or OrderStatus.Refunded;

    private static bool TryNormalizeHttpUrl(string? value, out string normalized)
    {
        normalized = value?.Trim() ?? string.Empty;
        return Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && string.IsNullOrEmpty(uri.UserInfo)
            && !string.IsNullOrWhiteSpace(uri.Host);
    }

    private static void RestoreTrackedOrder(Order order, Order currentOrder)
    {
        order.Status = currentOrder.Status;
        order.PaymentProvider = currentOrder.PaymentProvider;
        order.PaidAt = currentOrder.PaidAt;
        order.UpdatedAt = currentOrder.UpdatedAt;
    }

    public Task<Result<string>> HandleWebhookAsync(PaymentProvider provider, string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken = default)
        => ProcessAsync(provider, rawBody, headers, cancellationToken);

    public async Task<Result<string>> ProcessAsync(PaymentProvider providerType, string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        var provider = _paymentProviderFactory.Get(providerType);
        PaymentWebhookParseResult parsed;
        try
        {
            parsed = await provider.ParseWebhookAsync(rawBody, headers, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await SaveRejectedWebhookAsync(providerType, string.Empty, "parse_error", string.Empty, rawBody, headers, ex.Message, cancellationToken);
            return Result<string>.Failure("Webhook parse failed.");
        }

        var payloadSha = Sha256(rawBody);
        var webhookEventId = BuildWebhookEventId(parsed, payloadSha);
        await using var webhookGate = await PaymentProcessingGate.AcquireWebhookAsync(providerType.ToString(), webhookEventId, parsed.PaymentId, cancellationToken);
        var now = _clock.UtcNow;
        var existingEvent = await _db.PaymentWebhookEvents
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Provider == providerType && x.ExternalEventId == webhookEventId && x.ProviderPaymentId == parsed.PaymentId, cancellationToken);
        PaymentWebhookEvent webhookEvent;
        if (existingEvent is not null)
        {
            if (PaymentWebhookEventRules.IsTerminal(existingEvent.Status))
            {
                return Result<string>.Success("Webhook already processed.");
            }

            if (!await TryClaimWebhookEventAsync(existingEvent, now, cancellationToken))
            {
                return await ResolveUnclaimedWebhookAsync(existingEvent.Id, cancellationToken);
            }

            webhookEvent = await GetTrackedWebhookEventAsync(existingEvent.Id, cancellationToken);
        }
        else
        {
            webhookEvent = new PaymentWebhookEvent
            {
                Provider = providerType,
                ProviderPaymentId = parsed.PaymentId,
                ExternalEventId = webhookEventId,
                EventType = parsed.EventType,
                PayloadSha256 = payloadSha,
                RawPayload = rawBody,
                HeadersJson = SerializeSafeHeaders(headers),
                SignatureValidated = false,
                Status = PaymentWebhookEventStatus.Received,
                ReceivedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.PaymentWebhookEvents.Add(webhookEvent);
            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _db.PaymentWebhookEvents.Remove(webhookEvent);
                existingEvent = await _db.PaymentWebhookEvents
                    .AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Provider == providerType && x.ExternalEventId == webhookEventId && x.ProviderPaymentId == parsed.PaymentId, cancellationToken);
                if (existingEvent is null)
                {
                    throw;
                }

                if (PaymentWebhookEventRules.IsTerminal(existingEvent.Status))
                {
                    return Result<string>.Success("Webhook already processed.");
                }

                if (!await TryClaimWebhookEventAsync(existingEvent, now, cancellationToken))
                {
                    return await ResolveUnclaimedWebhookAsync(existingEvent.Id, cancellationToken);
                }

                webhookEvent = await GetTrackedWebhookEventAsync(existingEvent.Id, cancellationToken);
            }
        }

        webhookEvent.EventType = parsed.EventType;
        webhookEvent.PayloadSha256 = payloadSha;
        webhookEvent.RawPayload = rawBody;
        webhookEvent.HeadersJson = SerializeSafeHeaders(headers);
        webhookEvent.SignatureValidated = false;
        webhookEvent.ProcessedAt = null;
        webhookEvent.ErrorText = string.Empty;

        var paymentQuery = _db.Payments
            .Include(x => x.Order)
            .Include(x => x.PaymentProviderAccount)
            .Where(x => x.Provider == providerType && x.ProviderPaymentId == parsed.PaymentId);
        if (!string.IsNullOrWhiteSpace(parsed.ProviderAccountExternalId))
        {
            paymentQuery = paymentQuery.Where(x => x.PaymentProviderAccount != null && x.PaymentProviderAccount.ShopId == parsed.ProviderAccountExternalId);
        }
        var payment = await paymentQuery.FirstOrDefaultAsync(cancellationToken);
        webhookEvent.PaymentAttemptId = payment?.Id;
        webhookEvent.PaymentProviderAccountId = payment?.PaymentProviderAccountId;

        if (payment is null || payment.Order is null || payment.PaymentProviderAccount is null)
        {
            var providerAccountMismatch = !string.IsNullOrWhiteSpace(parsed.ProviderAccountExternalId)
                && await _db.Payments.AsNoTracking()
                    .AnyAsync(x => x.Provider == providerType && x.ProviderPaymentId == parsed.PaymentId, cancellationToken);
            webhookEvent.Status = providerAccountMismatch
                ? PaymentWebhookEventStatus.Rejected
                : PaymentWebhookEventStatus.Failed;
            webhookEvent.ErrorText = providerAccountMismatch
                ? "Payment provider account does not match payment attempt."
                : "Payment attempt not found.";
            webhookEvent.ProcessedAt = _clock.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<string>.Failure(webhookEvent.ErrorText, isRetryable: !providerAccountMismatch);
        }

        var validation = ValidateParsedWebhook(payment, parsed);
        if (!validation.IsSuccess)
        {
            webhookEvent.Status = PaymentWebhookEventStatus.Rejected;
            webhookEvent.ErrorText = validation.Error ?? "Webhook does not match payment attempt.";
            webhookEvent.ProcessedAt = _clock.UtcNow;
            payment.WebhookPayload = rawBody;
            payment.StatusReason = validation.Error ?? string.Empty;
            payment.UpdatedAt = _clock.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<string>.Failure(validation.Error ?? "Webhook rejected.");
        }

        var verifier = _webhookVerifiers.FirstOrDefault(x => x.Provider == providerType);
        if (verifier is null)
        {
            webhookEvent.Status = PaymentWebhookEventStatus.Failed;
            webhookEvent.ErrorText = "Webhook verifier is not registered.";
            webhookEvent.ProcessedAt = _clock.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<string>.Failure("Webhook verifier is not registered.", isRetryable: true);
        }

        PaymentWebhookVerificationResult verification;
        try
        {
            verification = await verifier.VerifyAsync(payment.PaymentProviderAccount, parsed, rawBody, headers, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkWebhookFailed(webhookEvent, "Webhook verification was cancelled before its outcome could be confirmed.");
            await TrySavePaymentStateAsync();
            throw;
        }
        catch (Exception ex)
        {
            MarkWebhookFailed(webhookEvent, ex.Message);
            await TrySavePaymentStateAsync();
            return Result<string>.Failure("Webhook verification failed.", isRetryable: true);
        }

        webhookEvent.SignatureValidated = verification.IsValid;
        payment.SignatureValidated = verification.IsValid;

        if (!verification.IsValid)
        {
            var safeVerificationError = SafeError(verification.Error);
            webhookEvent.Status = PaymentWebhookEventStatus.Rejected;
            webhookEvent.ErrorText = string.IsNullOrWhiteSpace(safeVerificationError)
                ? "Invalid webhook authenticity."
                : safeVerificationError;
            webhookEvent.ProcessedAt = _clock.UtcNow;
            payment.WebhookPayload = rawBody;
            payment.StatusReason = safeVerificationError;
            payment.UpdatedAt = _clock.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<string>.Failure("Invalid webhook authenticity.");
        }

        webhookEvent.Status = PaymentWebhookEventStatus.Verified;
        Result<string> result;
        try
        {
            var effectiveStatus = parsed.Status;
            var effectivePayload = rawBody;
            if (provider is IPaymentApprovedOrderCaptureProvider captureProvider && captureProvider.RequiresCapture(parsed))
            {
                var capture = await captureProvider.CaptureApprovedOrderAsync(payment, payment.PaymentProviderAccount, cancellationToken);
                if (!capture.IsSuccess || capture.Value is null)
                {
                    result = Result<string>.Failure(capture.Error ?? "Approved payment capture failed.", capture.IsRetryable);
                }
                else if (!string.Equals(capture.Value.PaymentId, payment.ProviderPaymentId, StringComparison.Ordinal))
                {
                    result = Result<string>.Failure("Captured payment id does not match payment attempt.");
                }
                else if (capture.Value.Status == PaymentStatus.Unknown)
                {
                    result = Result<string>.Failure(
                        SafeErrorOrDefault(capture.Value.StatusReason, "Captured payment status is unknown."),
                        isRetryable: true);
                }
                else
                {
                    var safeCapture = SanitizeProviderResult(capture.Value);
                    effectiveStatus = safeCapture.Status;
                    effectivePayload = safeCapture.RawResponse;
                    result = await ApplyPaymentStatusAsync(payment, effectiveStatus, effectivePayload, webhookEventId, cancellationToken);
                }
            }
            else
            {
                result = await ApplyPaymentStatusAsync(payment, effectiveStatus, effectivePayload, webhookEventId, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkWebhookFailed(webhookEvent, "Webhook status application was cancelled before its outcome could be confirmed.");
            await TrySavePaymentStateAsync();
            throw;
        }
        catch (Exception ex)
        {
            MarkWebhookFailed(webhookEvent, ex.Message);
            await TrySavePaymentStateAsync();
            return Result<string>.Failure("Webhook processing failed.", isRetryable: true);
        }

        webhookEvent.Status = result.IsSuccess
            ? PaymentWebhookEventStatus.Processed
            : result.IsRetryable
                ? PaymentWebhookEventStatus.Failed
                : PaymentWebhookEventStatus.Rejected;
        var safeResultError = SafeError(result.Error);
        webhookEvent.ErrorText = safeResultError;
        webhookEvent.ProcessedAt = _clock.UtcNow;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TrySavePaymentStateAsync();
            throw;
        }
        catch
        {
            if (!await TrySavePaymentStateAsync())
            {
                return Result<string>.Failure("Webhook outcome could not be finalized; retry the same event.", isRetryable: true);
            }
        }

        return result.IsSuccess
            ? Result<string>.Success("Webhook processed.")
            : Result<string>.Failure(
                string.IsNullOrWhiteSpace(safeResultError) ? "Webhook processing failed." : safeResultError,
                result.IsRetryable);
    }

    private async Task<bool> TryClaimWebhookEventAsync(PaymentWebhookEvent existingEvent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var staleBefore = now - PaymentWebhookEventRules.ClaimTimeout;
        IQueryable<PaymentWebhookEvent> claimable;
        if (existingEvent.Status == PaymentWebhookEventStatus.Failed)
        {
            claimable = _db.PaymentWebhookEvents.Where(x => x.Id == existingEvent.Id && x.Status == PaymentWebhookEventStatus.Failed);
        }
        else if (existingEvent.Status is PaymentWebhookEventStatus.Received or PaymentWebhookEventStatus.Verified
            && existingEvent.ReceivedAt <= staleBefore)
        {
            claimable = _db.PaymentWebhookEvents.Where(x => x.Id == existingEvent.Id
                && x.Status == existingEvent.Status
                && x.ReceivedAt == existingEvent.ReceivedAt);
        }
        else
        {
            return false;
        }

        var claimed = await claimable
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, PaymentWebhookEventStatus.Received)
                .SetProperty(x => x.SignatureValidated, false)
                .SetProperty(x => x.ReceivedAt, now)
                .SetProperty(x => x.ProcessedAt, (DateTimeOffset?)null)
                .SetProperty(x => x.ErrorText, string.Empty)
                .SetProperty(x => x.UpdatedAt, now), cancellationToken);
        return claimed == 1;
    }

    private async Task<PaymentWebhookEvent> GetTrackedWebhookEventAsync(Guid webhookEventId, CancellationToken cancellationToken)
    {
        var webhookEvent = _db.PaymentWebhookEvents.Local.FirstOrDefault(x => x.Id == webhookEventId)
            ?? await _db.PaymentWebhookEvents.FirstAsync(x => x.Id == webhookEventId, cancellationToken);
        webhookEvent.Status = PaymentWebhookEventStatus.Received;
        webhookEvent.SignatureValidated = false;
        webhookEvent.ReceivedAt = _clock.UtcNow;
        webhookEvent.ProcessedAt = null;
        webhookEvent.ErrorText = string.Empty;
        return webhookEvent;
    }

    private async Task<Result<string>> ResolveUnclaimedWebhookAsync(Guid webhookEventId, CancellationToken cancellationToken)
    {
        var status = await _db.PaymentWebhookEvents.AsNoTracking()
            .Where(x => x.Id == webhookEventId)
            .Select(x => (PaymentWebhookEventStatus?)x.Status)
            .FirstOrDefaultAsync(cancellationToken);
        return status.HasValue && PaymentWebhookEventRules.IsTerminal(status.Value)
            ? Result<string>.Success("Webhook already processed.")
            : Result<string>.Failure("Webhook processing is already in progress; retry shortly.", isRetryable: true);
    }

    private void MarkWebhookFailed(PaymentWebhookEvent webhookEvent, string error)
    {
        webhookEvent.Status = PaymentWebhookEventStatus.Failed;
        webhookEvent.ErrorText = SafeError(error);
        webhookEvent.ProcessedAt = _clock.UtcNow;
    }

    public async Task<Result<PaymentStatusResult>> RecheckPaymentAsync(Guid paymentId, CancellationToken cancellationToken = default)
    {
        var payment = await _db.Payments
            .Include(x => x.Order)
            .Include(x => x.PaymentProviderAccount)
            .FirstOrDefaultAsync(x => x.Id == paymentId, cancellationToken);
        if (payment is null)
        {
            return Result<PaymentStatusResult>.Failure("Payment attempt not found.");
        }

        if (!PaymentProviderConfigurationRules.SupportsManualRecheck(payment.Provider))
        {
            return Result<PaymentStatusResult>.Failure($"Payment provider {payment.Provider} does not support manual status recheck.");
        }

        var configurationIssues = PaymentProviderConfigurationRules.GetManualRecheckConfigurationIssues(
            payment,
            payment.PaymentProviderAccount,
            _runtimeEnvironment?.EnvironmentName);
        if (configurationIssues.Count > 0)
        {
            return Result<PaymentStatusResult>.Failure(string.Join(" ", configurationIssues.Select(x => x.Message)));
        }

        try
        {
            var provider = _paymentProviderFactory.Get(payment.Provider);
            var statusResult = SanitizeProviderResult(
                await provider.GetStatusAsync(payment, payment.PaymentProviderAccount!, cancellationToken));
            var validation = ValidatePaymentStatusResult(payment, statusResult);
            if (!validation.IsSuccess)
            {
                return Result<PaymentStatusResult>.Failure(validation.Error ?? "Payment provider status does not match payment attempt.");
            }

            if (statusResult.Status == PaymentStatus.Unknown)
            {
                return Result<PaymentStatusResult>.Failure(
                    SafeErrorOrDefault(statusResult.StatusReason, "Payment provider status is unknown."),
                    isRetryable: true);
            }

            var apply = await ApplyPaymentStatusAsync(payment, statusResult.Status, statusResult.RawResponse, $"manual-recheck:{payment.Id}:{statusResult.Status}", cancellationToken);
            return apply.IsSuccess ? Result<PaymentStatusResult>.Success(statusResult) : Result<PaymentStatusResult>.Failure(apply.Error ?? "Status recheck failed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (NotSupportedException ex)
        {
            return Result<PaymentStatusResult>.Failure(SafeError(ex.Message));
        }
        catch (Exception ex)
        {
            return Result<PaymentStatusResult>.Failure(SafeError(ex.Message), isRetryable: true);
        }
    }

    public async Task<Result<RefundDto>> RefundPaymentAsync(Guid paymentId, decimal amount, string reason, CancellationToken cancellationToken = default)
    {
        reason = reason.Trim();
        if (reason.Length > 120)
        {
            return Result<RefundDto>.Failure("Refund reason must not exceed 120 characters.");
        }

        var now = _clock.UtcNow;

        var payment = await _db.Payments
            .Include(x => x.Order)
            .Include(x => x.PaymentProviderAccount)
            .FirstOrDefaultAsync(x => x.Id == paymentId, cancellationToken);
        if (payment is null || payment.PaymentProviderAccount is null)
        {
            return Result<RefundDto>.Failure("Payment attempt not found.");
        }

        if (!PaymentProviderConfigurationRules.SupportsRefund(payment.Provider))
        {
            return Result<RefundDto>.Failure($"Payment provider {payment.Provider} does not support refunds.");
        }

        var refundIdempotencyKey = BuildRefundIdempotencyKey(payment.Id, amount, reason);
        await using var processingGate = await PaymentProcessingGate.AcquireOrderAsync(payment.OrderId, cancellationToken);

        var existing = await _db.Refunds
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.PaymentAttemptId == payment.Id && x.IdempotencyKey == refundIdempotencyKey, cancellationToken);
        var canRecoverReservation = existing is not null
            && (existing.Status is RefundStatus.New or RefundStatus.Unknown)
            && existing.ProviderRefundId.StartsWith("pending:", StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Reason, existing.Reason.Trim(), StringComparison.Ordinal)
            && PaymentProviderConfigurationRules.SupportsIdempotentRefundCreateRetry(existing.Provider);
        if (existing is not null && !canRecoverReservation)
        {
            return Result<RefundDto>.Success(MapRefund(existing));
        }

        var currentPayment = await _db.Payments
            .AsNoTracking()
            .Include(x => x.Order)
            .Include(x => x.PaymentProviderAccount)
            .FirstOrDefaultAsync(x => x.Id == paymentId, cancellationToken);
        if (currentPayment is null || currentPayment.PaymentProviderAccount is null)
        {
            return Result<RefundDto>.Failure("Payment attempt not found.");
        }

        var configurationIssues = PaymentProviderConfigurationRules.GetRefundConfigurationIssues(
            currentPayment,
            currentPayment.PaymentProviderAccount,
            _runtimeEnvironment?.EnvironmentName);
        if (configurationIssues.Count > 0)
        {
            return Result<RefundDto>.Failure($"Payment cannot be refunded: {string.Join(" ", configurationIssues.Select(x => x.Message))}");
        }

        var hasUnresolvedRefund = await _db.Refunds.AsNoTracking()
            .AnyAsync(
                x => x.PaymentAttemptId == payment.Id
                    && (existing == null || x.Id != existing.Id)
                    && UnresolvedRefundStatuses.Contains(x.Status),
                cancellationToken);
        if (hasUnresolvedRefund)
        {
            return Result<RefundDto>.Failure("Payment has an unfinished refund that requires provider reconciliation before another refund.");
        }

        if (currentPayment.Status != PaymentStatus.Succeeded && currentPayment.Status != PaymentStatus.PartiallyRefunded)
        {
            return Result<RefundDto>.Failure("Only succeeded or partially refunded payments can be refunded.");
        }

        if (amount <= 0 || amount > currentPayment.Amount - currentPayment.RefundedAmount)
        {
            return Result<RefundDto>.Failure("Refund amount is invalid.");
        }

        Refund refund;
        if (existing is not null)
        {
            refund = await _db.Refunds.FirstAsync(x => x.Id == existing.Id, cancellationToken);
        }
        else
        {
            refund = new Refund
            {
                PaymentAttemptId = currentPayment.Id,
                Provider = currentPayment.Provider,
                ProviderRefundId = $"pending:{Guid.NewGuid():N}",
                IdempotencyKey = refundIdempotencyKey,
                Status = RefundStatus.New,
                Amount = amount,
                Currency = currentPayment.Currency,
                Reason = reason,
                RawRequest = JsonSerializer.Serialize(new { paymentId = currentPayment.Id, amount, currency = currentPayment.Currency, reason, idempotencyKey = refundIdempotencyKey }),
                RawResponse = "{}",
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.Refunds.Add(refund);

            try
            {
                await _db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                _db.Refunds.Remove(refund);
                try
                {
                    existing = await _db.Refunds
                        .AsNoTracking()
                        .FirstOrDefaultAsync(x => x.PaymentAttemptId == payment.Id && x.IdempotencyKey == refundIdempotencyKey, cancellationToken);
                    if (existing is not null)
                    {
                        return Result<RefundDto>.Success(MapRefund(existing));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // The provider has not been called yet, so a database read failure is still fail-closed.
                }

                return Result<RefundDto>.Failure("Refund reservation could not be saved; the payment provider was not called.");
            }
        }

        PaymentRefundResult refundResult;
        try
        {
            var provider = _paymentProviderFactory.Get(currentPayment.Provider);
            refundResult = SanitizeProviderResult(
                await provider.RefundAsync(currentPayment, currentPayment.PaymentProviderAccount, amount, reason, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkRefundUnresolvedAsync(refund, payment, currentPayment);
            throw;
        }
        catch (Exception ex)
        {
            var persisted = await MarkRefundUnresolvedAsync(refund, payment, currentPayment);
            var suffix = persisted ? string.Empty : " Local reconciliation also failed.";
            return Result<RefundDto>.Failure($"Refund provider outcome is unknown and requires manual reconciliation. {SafeError(ex.Message)}{suffix}", isRetryable: canRecoverReservation || PaymentProviderConfigurationRules.SupportsIdempotentRefundCreateRetry(currentPayment.Provider));
        }

        var refundValidation = ValidatePaymentRefundResult(currentPayment, refundResult, amount);
        if (!refundValidation.IsSuccess)
        {
            refund.ProviderRefundId = string.IsNullOrWhiteSpace(refundResult.RefundId) ? refund.ProviderRefundId : refundResult.RefundId;
            refund.RawResponse = refundResult.RawResponse;
            var persisted = await MarkRefundUnresolvedAsync(refund, payment, currentPayment);
            var suffix = persisted ? string.Empty : " Local reconciliation also failed.";
            return Result<RefundDto>.Failure($"Refund provider proof is invalid and requires manual reconciliation. {refundValidation.Error}{suffix}");
        }

        refund.ProviderRefundId = string.IsNullOrWhiteSpace(refundResult.RefundId) ? refund.ProviderRefundId : refundResult.RefundId;
        refund.Status = refundResult.Status;
        refund.RawResponse = refundResult.RawResponse;
        refund.RefundedAt = refundResult.Status == RefundStatus.Succeeded ? _clock.UtcNow : null;

        RestoreTrackedPayment(payment, currentPayment);
        if (refund.Status == RefundStatus.Succeeded)
        {
            payment.RefundedAmount = currentPayment.RefundedAmount + amount;
            payment.RefundedAt = _clock.UtcNow;
            var nextPaymentStatus = payment.RefundedAmount >= payment.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded;
            StatusStateMachine.SetPaymentStatus(payment, nextPaymentStatus, _clock.UtcNow);
            if (payment.Order is not null && payment.Status == PaymentStatus.Refunded)
            {
                StatusStateMachine.SetOrderStatus(payment.Order, OrderStatus.Refunded, _clock.UtcNow);
            }
        }

        payment.UpdatedAt = _clock.UtcNow;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return Result<RefundDto>.Success(MapRefund(refund));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkRefundUnresolvedAsync(refund, payment, currentPayment);
            throw;
        }
        catch (Exception ex)
        {
            var persisted = await MarkRefundUnresolvedAsync(refund, payment, currentPayment);
            var suffix = persisted ? string.Empty : " The durable reservation remains in New status because local reconciliation also failed.";
            return Result<RefundDto>.Failure($"Refund was accepted by the provider but local finalization failed; manual reconciliation is required. {SafeError(ex.Message)}{suffix}");
        }
    }

    public async Task<Result<RefundDto>> RecheckRefundAsync(Guid refundId, CancellationToken cancellationToken = default)
    {
        var snapshot = await _db.Refunds.AsNoTracking()
            .Include(x => x.PaymentAttempt)
            .FirstOrDefaultAsync(x => x.Id == refundId, cancellationToken);
        if (snapshot?.PaymentAttempt is null)
        {
            return Result<RefundDto>.Failure("Refund not found.");
        }

        await using var processingGate = await PaymentProcessingGate.AcquireOrderAsync(snapshot.PaymentAttempt.OrderId, cancellationToken);
        var refund = await _db.Refunds
            .Include(x => x.PaymentAttempt)
                .ThenInclude(x => x!.Order)
            .Include(x => x.PaymentAttempt)
                .ThenInclude(x => x!.PaymentProviderAccount)
            .FirstOrDefaultAsync(x => x.Id == refundId, cancellationToken);
        if (refund?.PaymentAttempt is null || refund.PaymentAttempt.PaymentProviderAccount is null)
        {
            return Result<RefundDto>.Failure("Refund not found.");
        }

        if (!UnresolvedRefundStatuses.Contains(refund.Status))
        {
            return Result<RefundDto>.Success(MapRefund(refund));
        }

        if (!PaymentProviderConfigurationRules.SupportsRefundStatusRecheck(refund.Provider))
        {
            return Result<RefundDto>.Failure($"Payment provider {refund.Provider} does not support refund status recheck.");
        }

        if (string.IsNullOrWhiteSpace(refund.ProviderRefundId)
            || refund.ProviderRefundId.StartsWith("pending:", StringComparison.OrdinalIgnoreCase))
        {
            return Result<RefundDto>.Failure("Refund does not have a provider identifier that can be rechecked.");
        }

        var payment = refund.PaymentAttempt;
        var configurationIssues = PaymentProviderConfigurationRules.GetRefundConfigurationIssues(
            payment,
            payment.PaymentProviderAccount,
            _runtimeEnvironment?.EnvironmentName);
        if (configurationIssues.Count > 0)
        {
            return Result<RefundDto>.Failure(string.Join(" ", configurationIssues.Select(x => x.Message)));
        }

        try
        {
            if (_paymentProviderFactory.Get(refund.Provider) is not IPaymentRefundStatusProvider provider)
            {
                return Result<RefundDto>.Failure($"Payment provider {refund.Provider} does not support refund status recheck.");
            }

            var statusResult = SanitizeProviderResult(await provider.GetRefundStatusAsync(
                payment,
                payment.PaymentProviderAccount,
                refund,
                cancellationToken));
            refund.RawResponse = statusResult.RawResponse;

            if (!string.Equals(statusResult.RefundId, refund.ProviderRefundId, StringComparison.Ordinal))
            {
                refund.Status = RefundStatus.Unknown;
                refund.RefundedAt = null;
                await _db.SaveChangesAsync(cancellationToken);
                return Result<RefundDto>.Failure("Payment provider returned a mismatched refund identifier.");
            }

            var validation = ValidatePaymentRefundResult(payment, statusResult, refund.Amount);
            if (!validation.IsSuccess)
            {
                refund.Status = RefundStatus.Unknown;
                refund.RefundedAt = null;
                await _db.SaveChangesAsync(cancellationToken);
                return Result<RefundDto>.Failure(validation.Error ?? "Payment provider refund proof is invalid.");
            }

            refund.Status = statusResult.Status;
            refund.RefundedAt = statusResult.Status == RefundStatus.Succeeded ? _clock.UtcNow : null;
            if (statusResult.Status == RefundStatus.Succeeded)
            {
                var remaining = payment.Amount - payment.RefundedAmount;
                if (refund.Amount <= 0 || refund.Amount > remaining)
                {
                    refund.Status = RefundStatus.Unknown;
                    refund.RefundedAt = null;
                    await _db.SaveChangesAsync(cancellationToken);
                    return Result<RefundDto>.Failure("Refund amount cannot be applied to the current payment balance.");
                }

                payment.RefundedAmount += refund.Amount;
                payment.RefundedAt = _clock.UtcNow;
                StatusStateMachine.SetPaymentStatus(
                    payment,
                    payment.RefundedAmount >= payment.Amount ? PaymentStatus.Refunded : PaymentStatus.PartiallyRefunded,
                    _clock.UtcNow);
                if (payment.Order is not null && payment.Status == PaymentStatus.Refunded)
                {
                    StatusStateMachine.SetOrderStatus(payment.Order, OrderStatus.Refunded, _clock.UtcNow);
                }
            }

            payment.UpdatedAt = _clock.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<RefundDto>.Success(MapRefund(refund));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<RefundDto>.Failure($"Refund status recheck failed: {SafeError(ex.Message)}", isRetryable: true);
        }
    }

    private async Task<bool> MarkRefundUnresolvedAsync(Refund refund, PaymentAttempt payment, PaymentAttempt currentPayment)
    {
        refund.Status = RefundStatus.Unknown;
        refund.RefundedAt = null;
        RestoreTrackedPayment(payment, currentPayment);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RestoreTrackedPayment(PaymentAttempt payment, PaymentAttempt currentPayment)
    {
        payment.Status = currentPayment.Status;
        payment.RefundedAmount = currentPayment.RefundedAmount;
        payment.RefundedAt = currentPayment.RefundedAt;
        payment.UpdatedAt = currentPayment.UpdatedAt;
        if (payment.Order is not null && currentPayment.Order is not null)
        {
            payment.Order.Status = currentPayment.Order.Status;
            payment.Order.UpdatedAt = currentPayment.Order.UpdatedAt;
        }
    }

    private async Task<Result<string>> ApplyPaymentStatusAsync(PaymentAttempt payment, PaymentStatus status, string rawPayload, string externalEventId, CancellationToken cancellationToken)
    {
        await using var processingGate = await PaymentProcessingGate.AcquireOrderAsync(payment.OrderId, cancellationToken);
        var now = _clock.UtcNow;
        var currentPayment = await _db.Payments
            .AsNoTracking()
            .Include(x => x.Order)
            .Include(x => x.PaymentProviderAccount)
            .FirstOrDefaultAsync(x => x.Id == payment.Id, cancellationToken);
        if (currentPayment is not null)
        {
            if (status == PaymentStatus.Succeeded && currentPayment.IsActivationProcessed)
            {
                return Result<string>.Success("Payment already activated.");
            }

            payment.Status = currentPayment.Status;
            payment.IsActivationProcessed = currentPayment.IsActivationProcessed;
            payment.ActivationProcessedAt = currentPayment.ActivationProcessedAt;
            payment.PaidAt = currentPayment.PaidAt;
            payment.FailedAt = currentPayment.FailedAt;
            payment.RefundedAt = currentPayment.RefundedAt;
            payment.RefundedAmount = currentPayment.RefundedAmount;
            payment.StatusReason = currentPayment.StatusReason;

            if (payment.Order is not null && currentPayment.Order is not null)
            {
                payment.Order.Status = currentPayment.Order.Status;
                payment.Order.PaidAt = currentPayment.Order.PaidAt;
            }
        }

        if (status == PaymentStatus.Succeeded
            && currentPayment?.Status == PaymentStatus.Succeeded
            && currentPayment.Order?.Status == OrderStatus.Completed)
        {
            payment.IsActivationProcessed = true;
            payment.ActivationProcessedAt ??= now;
            payment.PaidAt ??= currentPayment.PaidAt ?? currentPayment.Order.PaidAt ?? now;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<string>.Success("Payment activation marker reconciled.");
        }

        var previousStatus = payment.Status;
        var paymentTransition = StatusStateMachine.TrySetPaymentStatus(payment, status, now);
        if (!paymentTransition.IsSuccess)
        {
            payment.StatusReason = paymentTransition.Error ?? string.Empty;
            payment.WebhookPayload = rawPayload;
            payment.ExternalEventId = externalEventId;
            payment.UpdatedAt = now;
            await _db.SaveChangesAsync(cancellationToken);
            return Result<string>.Failure(paymentTransition.Error ?? "Payment status transition is not allowed.");
        }

        payment.ExternalEventId = externalEventId;
        payment.WebhookPayload = rawPayload;

        if (status == PaymentStatus.Succeeded)
        {
            payment.PaidAt ??= now;
            if (payment.Order is not null)
            {
                payment.Order.PaidAt ??= now;
                if (payment.IsActivationProcessed || payment.Order.Status == OrderStatus.Completed)
                {
                    await _db.SaveChangesAsync(cancellationToken);
                    return Result<string>.Success("Payment already activated.");
                }

                if (TerminalOrderStatuses.Contains(payment.Order.Status))
                {
                    return Result<string>.Failure($"Order is in terminal status {payment.Order.Status}.");
                }

                var orderPaymentReceived = StatusStateMachine.TrySetOrderStatus(payment.Order, OrderStatus.PaymentReceived, now);
                if (!orderPaymentReceived.IsSuccess)
                {
                    return Result<string>.Failure(orderPaymentReceived.Error ?? "Order status transition is not allowed.");
                }

                var activation = await _subscriptionService.ActivateOrRenewFromOrderAsync(payment.Order, payment, cancellationToken);
                if (!activation.IsSuccess)
                {
                    StatusStateMachine.SetOrderStatus(payment.Order, OrderStatus.PartiallyProcessed, now);
                    payment.StatusReason = activation.Error ?? string.Empty;
                    await _db.SaveChangesAsync(cancellationToken);
                    return Result<string>.Failure(activation.Error ?? "Subscription activation failed.", isRetryable: true);
                }

                payment.IsActivationProcessed = true;
                payment.ActivationProcessedAt = now;

                var telegramAccounts = await _db.TelegramAccounts.AsNoTracking()
                    .Where(x => x.UserId == payment.Order.UserId && !x.IsBlocked)
                    .ToListAsync(cancellationToken);
                var payloadJson = await BuildPaymentSucceededTelegramPayloadAsync(payment.Order, activation.Value!, cancellationToken);
                foreach (var telegramAccount in telegramAccounts)
                {
                    var exists = await _db.TelegramBotNotifications.AsNoTracking()
                        .AnyAsync(x => x.TelegramUserId == telegramAccount.TelegramUserId && x.Type == "payment_succeeded" && x.PayloadJson == payloadJson && x.Status != "failed" && x.Status != "cancelled", cancellationToken);
                    if (!exists)
                    {
                        _db.TelegramBotNotifications.Add(new TelegramBotNotification
                        {
                            TelegramUserId = telegramAccount.TelegramUserId,
                            Type = "payment_succeeded",
                            PayloadJson = payloadJson,
                            Status = "pending",
                            NextAttemptAt = now
                        });
                    }
                }
            }
        }
        else if (status is PaymentStatus.Failed or PaymentStatus.Cancelled)
        {
            payment.FailedAt ??= now;
            if (payment.Order is not null && !HasReceivedPayment(payment.Order)
                && StatusStateMachine.CanTransition(payment.Order.Status, OrderStatus.Failed)
                && !await _db.Payments.AnyAsync(x => x.OrderId == payment.OrderId && x.Id != payment.Id
                    && (OpenCheckoutAttemptStatuses.Contains(x.Status) || x.Status == PaymentStatus.Unknown), cancellationToken))
            {
                StatusStateMachine.SetOrderStatus(payment.Order, OrderStatus.Failed, now);
                await QueuePaymentFailedTelegramNotificationsAsync(payment.Order, payment, status, now, cancellationToken);
            }
        }
        else if (status == PaymentStatus.Refunded)
        {
            payment.RefundedAt ??= now;
            if (payment.Order is not null)
            {
                StatusStateMachine.SetOrderStatus(payment.Order, OrderStatus.Refunded, now);
            }
        }
        else if (status == PaymentStatus.WaitingConfirmation && payment.Order is not null)
        {
            StatusStateMachine.SetOrderStatus(payment.Order, OrderStatus.PendingPayment, now);
        }

        if (previousStatus != status)
        {
            _db.AuditLogs.Add(new AuditLog
            {
                ActorType = "system",
                ActorId = "payment-orchestrator",
                Action = "payment.status.changed",
                EntityType = nameof(PaymentAttempt),
                EntityId = payment.Id.ToString(),
                BeforeJson = JsonSerializer.Serialize(new { status = previousStatus.ToString(), payment.OrderId, payment.Provider, payment.ProviderPaymentId }, JsonOptions),
                AfterJson = JsonSerializer.Serialize(new { status = payment.Status.ToString(), orderStatus = payment.Order?.Status.ToString(), payment.IsActivationProcessed, payment.PaidAt, externalEventId }, JsonOptions),
                CreatedAt = now
            });
            _db.OutboxMessages.Add(new OutboxMessage
            {
                Type = "PaymentStatusChanged",
                CorrelationId = $"{payment.Id:N}:{payment.Status}",
                PayloadJson = $$"""
                {
                  "paymentId": "{{payment.Id}}",
                  "orderId": "{{payment.OrderId}}",
                  "provider": "{{payment.Provider}}",
                  "status": "{{payment.Status}}"
                }
                """
            });
        }

        await _db.SaveChangesAsync(cancellationToken);
        return Result<string>.Success("Payment status applied.");
    }

    private Result<string> ValidateParsedWebhook(PaymentAttempt payment, PaymentWebhookParseResult parsed)
    {
        if (parsed.Status == PaymentStatus.Unknown)
        {
            return Result<string>.Failure("Webhook payment status is unknown.");
        }

        if (payment.ProviderPaymentId != parsed.PaymentId)
        {
            return Result<string>.Failure("Webhook payment id does not match payment attempt.");
        }

        if (!string.IsNullOrWhiteSpace(parsed.ProviderAccountExternalId) && payment.PaymentProviderAccount?.ShopId != parsed.ProviderAccountExternalId)
        {
            return Result<string>.Failure("Webhook provider account does not match payment attempt.");
        }

        if (!string.IsNullOrWhiteSpace(parsed.InternalOrderId)
            && !string.Equals(parsed.InternalOrderId, payment.OrderId.ToString("N"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.InternalOrderId, payment.OrderId.ToString(), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.InternalOrderId, payment.Id.ToString("N"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.InternalOrderId, payment.Id.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure("Webhook order id does not match payment attempt.");
        }

        if (parsed.Amount.HasValue && decimal.Round(parsed.Amount.Value, 2) != decimal.Round(payment.Amount, 2))
        {
            return Result<string>.Failure("Webhook amount does not match payment attempt.");
        }

        if (!string.IsNullOrWhiteSpace(parsed.Currency) && !string.Equals(NormalizeCurrency(parsed.Currency), NormalizeCurrency(payment.Currency), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure("Webhook currency does not match payment attempt.");
        }

        if (parsed.Status == PaymentStatus.Succeeded)
        {
            if (parsed.Paid.HasValue && !parsed.Paid.Value)
            {
                return Result<string>.Failure("Webhook succeeded status is not marked as paid.");
            }

            if (payment.IsActivationProcessed)
            {
                return Result<string>.Success("Payment is already activation-processed.");
            }

            if (payment.Order is null)
            {
                return Result<string>.Failure("Payment order is missing.");
            }

            if (payment.Order.Status == OrderStatus.Completed
                && payment.Status == PaymentStatus.Succeeded
                && payment.PaidAt.HasValue)
            {
                return Result<string>.Success("Completed payment requires activation marker reconciliation.");
            }

            if (payment.Order.Status is OrderStatus.Completed or OrderStatus.Cancelled or OrderStatus.Expired or OrderStatus.Refunded)
            {
                return Result<string>.Failure($"Order is in terminal status {payment.Order.Status}.");
            }
        }

        return Result<string>.Success("Webhook matches payment attempt.");
    }

    private Result<string> ValidatePaymentStatusResult(PaymentAttempt payment, PaymentStatusResult statusResult)
    {
        if (!string.Equals(statusResult.PaymentId, payment.ProviderPaymentId, StringComparison.Ordinal))
        {
            return Result<string>.Failure("Payment provider returned a mismatched payment identifier.");
        }

        if (!string.IsNullOrWhiteSpace(statusResult.ProviderAccountExternalId)
            && !string.Equals(statusResult.ProviderAccountExternalId, payment.PaymentProviderAccount?.ShopId, StringComparison.Ordinal))
        {
            return Result<string>.Failure("Payment provider returned a mismatched provider account.");
        }

        if (!string.IsNullOrWhiteSpace(statusResult.InternalOrderId)
            && !string.Equals(statusResult.InternalOrderId, payment.OrderId.ToString("N"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(statusResult.InternalOrderId, payment.OrderId.ToString(), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(statusResult.InternalOrderId, payment.Id.ToString("N"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(statusResult.InternalOrderId, payment.Id.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure("Payment provider returned a mismatched order identifier.");
        }

        if (statusResult.Amount.HasValue && decimal.Round(statusResult.Amount.Value, 2) != decimal.Round(payment.Amount, 2))
        {
            return Result<string>.Failure("Payment provider returned a mismatched payment amount.");
        }

        if (!string.IsNullOrWhiteSpace(statusResult.Currency)
            && !string.Equals(NormalizeCurrency(statusResult.Currency), NormalizeCurrency(payment.Currency), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure("Payment provider returned a mismatched payment currency.");
        }

        if (statusResult.Status == PaymentStatus.Succeeded && statusResult.Paid.HasValue && !statusResult.Paid.Value)
        {
            return Result<string>.Failure("Payment provider returned succeeded status without paid confirmation.");
        }

        return Result<string>.Success("Payment provider status matches payment attempt.");
    }

    private Result<string> ValidatePaymentRefundResult(PaymentAttempt payment, PaymentRefundResult refundResult, decimal requestedAmount)
    {
        if (refundResult.Status == RefundStatus.Unknown)
        {
            return Result<string>.Failure(
                SafeErrorOrDefault(refundResult.StatusReason, "Payment provider refund status is unknown."));
        }

        if (string.IsNullOrWhiteSpace(refundResult.RefundId))
        {
            return Result<string>.Failure("Payment provider refund identifier is missing.");
        }

        var expectedProviderPaymentId = string.IsNullOrWhiteSpace(refundResult.ExpectedProviderPaymentId)
            ? payment.ProviderPaymentId
            : refundResult.ExpectedProviderPaymentId;
        if (!string.IsNullOrWhiteSpace(refundResult.ProviderPaymentId)
            && !string.Equals(refundResult.ProviderPaymentId, expectedProviderPaymentId, StringComparison.Ordinal))
        {
            return Result<string>.Failure("Payment provider returned a mismatched refund payment identifier.");
        }

        if (!string.IsNullOrWhiteSpace(refundResult.InternalPaymentAttemptId)
            && !string.Equals(refundResult.InternalPaymentAttemptId, payment.Id.ToString("N"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(refundResult.InternalPaymentAttemptId, payment.Id.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure("Payment provider returned a mismatched refund payment attempt identifier.");
        }

        if (refundResult.Amount.HasValue && decimal.Round(refundResult.Amount.Value, 2) != decimal.Round(requestedAmount, 2))
        {
            return Result<string>.Failure("Payment provider returned a mismatched refund amount.");
        }

        if (!string.IsNullOrWhiteSpace(refundResult.Currency)
            && !string.Equals(NormalizeCurrency(refundResult.Currency), NormalizeCurrency(payment.Currency), StringComparison.OrdinalIgnoreCase))
        {
            return Result<string>.Failure("Payment provider returned a mismatched refund currency.");
        }

        return Result<string>.Success("Payment provider refund matches the request.");
    }

    private async Task SaveRejectedWebhookAsync(PaymentProvider provider, string providerPaymentId, string externalEventId, string eventType, string rawBody, IReadOnlyDictionary<string, string> headers, string error, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        var webhookEvent = new PaymentWebhookEvent
        {
            Provider = provider,
            ProviderPaymentId = providerPaymentId,
            ExternalEventId = string.IsNullOrWhiteSpace(externalEventId) ? $"parse-error:{Sha256(rawBody)}" : externalEventId,
            EventType = eventType,
            PayloadSha256 = Sha256(rawBody),
            RawPayload = rawBody,
            HeadersJson = SerializeSafeHeaders(headers),
            Status = PaymentWebhookEventStatus.Rejected,
            ErrorText = SafeError(error),
            ReceivedAt = now,
            ProcessedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.PaymentWebhookEvents.Add(webhookEvent);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.PaymentWebhookEvents.Remove(webhookEvent);
            var duplicate = await _db.PaymentWebhookEvents.AsNoTracking()
                .AnyAsync(x => x.Provider == provider
                    && x.ExternalEventId == webhookEvent.ExternalEventId
                    && x.ProviderPaymentId == providerPaymentId, cancellationToken);
            if (!duplicate)
            {
                throw;
            }
        }
    }

    private static string SafeError(string? error)
        => SensitiveDataRedactor.Redact(error, maxLength: 500);

    private static string SafeRawPayload(string? payload)
        => SensitiveDataRedactor.Redact(payload);

    private static PaymentInitResult SanitizeProviderResult(PaymentInitResult result)
        => result with { RawResponse = SafeRawPayload(result.RawResponse) };

    private static PaymentStatusResult SanitizeProviderResult(PaymentStatusResult result)
        => result with
        {
            RawResponse = SafeRawPayload(result.RawResponse),
            StatusReason = SafeError(result.StatusReason)
        };

    private static PaymentRefundResult SanitizeProviderResult(PaymentRefundResult result)
        => result with
        {
            RawResponse = SafeRawPayload(result.RawResponse),
            StatusReason = SafeError(result.StatusReason)
        };

    private static string SafeErrorOrDefault(string? error, string fallback)
    {
        var safeError = SafeError(error);
        return string.IsNullOrWhiteSpace(safeError) ? fallback : safeError;
    }

    private async Task<string> BuildPaymentSucceededTelegramPayloadAsync(Order order, ActivationResult activation, CancellationToken cancellationToken)
    {
        var subscription = await _db.Subscriptions.AsNoTracking()
            .Include(x => x.Tariff)
            .FirstOrDefaultAsync(x => x.Id == activation.SubscriptionId, cancellationToken);

        AccessCredential? access = null;
        if (activation.AccessId.HasValue)
        {
            access = await _db.AccessCredentials.AsNoTracking().FirstOrDefaultAsync(x => x.Id == activation.AccessId.Value, cancellationToken);
        }

        access ??= await ProviderAwareTemporalQueries.GetLatestAccessCredentialAsync(
            _db,
            activation.SubscriptionId,
            activeOnly: false,
            cancellationToken);

        var tariffName = subscription?.Tariff?.Name ?? order.TariffId.ToString("N")[..8];
        var expiresAt = subscription is null ? "—" : subscription.EndAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
        var accessUri = access is null || string.IsNullOrWhiteSpace(access.AccessUri)
            ? "Доступ готовится. Мы отправим ключ отдельным сообщением."
            : access.AccessUri;
        var qrPayload = access is null || string.IsNullOrWhiteSpace(access.QrCodePath)
            ? "QR payload пока не создан."
            : access.QrCodePath;
        var scenarioText = string.IsNullOrWhiteSpace(activation.TelegramText)
            ? activation.CabinetText
            : activation.TelegramText;
        var scenarioBlock = string.IsNullOrWhiteSpace(scenarioText)
            ? string.Empty
            : $"\n\n{scenarioText.Trim()}";
        var text = $"Оплата получена ✅\nЗаказ: {order.Id}\nТариф: {tariffName}\nПодписка действует до: {expiresAt}{scenarioBlock}\n\nVPN URI:\n{accessUri}\n\nQR payload:\n{qrPayload}\n\nИнструкция: импортируйте VPN URI в VLESS/Xray-compatible клиент. Если возникнут проблемы — нажмите «Поддержка».";
        return JsonSerializer.Serialize(new
        {
            text,
            replyMarkupJson = BuildPostPaymentReplyMarkupJson(),
            orderId = order.Id,
            activation.SubscriptionId,
            activation.AccessId,
            activation.ScenarioKey,
            scenarioText = scenarioText ?? string.Empty
        }, JsonOptions);
    }

    private async Task QueuePaymentFailedTelegramNotificationsAsync(Order order, PaymentAttempt payment, PaymentStatus status, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var telegramAccounts = await _db.TelegramAccounts.AsNoTracking()
            .Where(x => x.UserId == order.UserId && !x.IsBlocked)
            .ToListAsync(cancellationToken);

        if (telegramAccounts.Count == 0)
        {
            return;
        }

        var payloadJson = BuildPaymentFailedTelegramPayload(order, payment, status);
        foreach (var telegramAccount in telegramAccounts)
        {
            var exists = await _db.TelegramBotNotifications.AsNoTracking()
                .AnyAsync(x => x.TelegramUserId == telegramAccount.TelegramUserId && x.Type == "payment_failed" && x.PayloadJson == payloadJson && x.Status != "failed" && x.Status != "cancelled", cancellationToken);
            if (exists)
            {
                continue;
            }

            _db.TelegramBotNotifications.Add(new TelegramBotNotification
            {
                TelegramUserId = telegramAccount.TelegramUserId,
                Type = "payment_failed",
                PayloadJson = payloadJson,
                Status = "pending",
                NextAttemptAt = now
            });
        }
    }

    private static string BuildPaymentFailedTelegramPayload(Order order, PaymentAttempt payment, PaymentStatus status)
    {
        var statusText = status == PaymentStatus.Cancelled ? "отменен" : "не прошел";
        var text = $"Платеж {statusText}.\nЗаказ: {order.Id}\nПровайдер: {payment.Provider}\nСумма: {payment.Amount.ToString("0.00", CultureInfo.InvariantCulture)} {payment.Currency}\n\nВы можете выбрать другой способ оплаты или написать в поддержку.";
        return JsonSerializer.Serialize(new
        {
            text,
            replyMarkupJson = BuildPaymentFailedReplyMarkupJson(),
            orderId = order.Id,
            paymentId = payment.Id,
            provider = payment.Provider.ToString(),
            status = status.ToString()
        }, JsonOptions);
    }

    private static string BuildPaymentFailedReplyMarkupJson()
        => JsonSerializer.Serialize(new
        {
            inline_keyboard = new object[]
            {
                new object[] { new { text = "Купить VPN", callback_data = "tariffs" }, new { text = "Мои заказы", callback_data = "orders" } },
                new object[] { new { text = "Поддержка", callback_data = "support" } }
            }
        }, JsonOptions);

    private static string BuildPostPaymentReplyMarkupJson()
        => JsonSerializer.Serialize(new
        {
            inline_keyboard = new object[]
            {
                new object[] { new { text = "Мои ключи", callback_data = "keys" }, new { text = "Мои подписки", callback_data = "subscriptions" } },
                new object[] { new { text = "Продлить", callback_data = "renew" }, new { text = "Поддержка", callback_data = "support" } }
            }
        }, JsonOptions);

    private static RefundDto MapRefund(Refund refund)
        => new(refund.Id, refund.PaymentAttemptId, refund.Provider, refund.ProviderRefundId, refund.Status.ToString(), refund.Amount, refund.Currency, refund.Reason, refund.CreatedAt, refund.RefundedAt);

    private static string BuildPaymentIdempotencyKey(Guid orderId, PaymentProvider provider, Guid accountId, int retryCount)
    {
        var key = $"payment:{orderId:N}:{provider}:{accountId:N}";
        return Sha256(retryCount == 0 ? key : $"{key}:retry:{retryCount}");
    }

    private static string BuildRefundIdempotencyKey(Guid paymentId, decimal amount, string reason)
        => Sha256($"refund:{paymentId:N}:{amount.ToString("0.00", CultureInfo.InvariantCulture)}:{reason.Trim()}");

    private static string BuildWebhookEventId(PaymentWebhookParseResult parsed, string payloadSha256)
        => string.IsNullOrWhiteSpace(parsed.ExternalEventId)
            ? $"payload:{payloadSha256}"
            : parsed.ExternalEventId.Trim();

    private static string NormalizeCurrency(string currency)
        => currency == "643" ? "RUB" : currency.Trim().ToUpperInvariant();

    private static string Sha256(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? string.Empty));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string SerializeSafeHeaders(IReadOnlyDictionary<string, string> headers)
    {
        var safe = headers
            .Where(x => !x.Key.Contains("Authorization", StringComparison.OrdinalIgnoreCase) && !x.Key.Contains("Cookie", StringComparison.OrdinalIgnoreCase) && !x.Key.Contains("Token", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(x => x.Key, x => x.Value);
        return JsonSerializer.Serialize(safe);
    }
}
