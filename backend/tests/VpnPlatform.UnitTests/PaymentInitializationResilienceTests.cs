using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VpnPlatform.Application.Abstractions;
using VpnPlatform.Application.DTOs;
using VpnPlatform.Application.Services;
using VpnPlatform.Domain.Entities;
using VpnPlatform.Domain.Enums;
using VpnPlatform.Infrastructure.Persistence;
using Xunit;

namespace VpnPlatform.UnitTests;

public class PaymentInitializationResilienceTests
{
    [Fact]
    public async Task Reservation_Save_Failure_Should_Not_Call_Payment_Provider()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);
        fixture.Db.FailNextSaveCount = 1;

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("provider was not called", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Empty(await verificationDb.Payments.ToListAsync());
    }

    [Fact]
    public async Task Final_Save_Failure_Should_Recover_Remote_Outcome_And_Return_Success()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider(() => fixture.Db.FailNextSaveCount = 1);
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(1, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        var order = await verificationDb.Orders.SingleAsync(x => x.Id == fixture.OrderId);
        Assert.Equal(provider.PaymentId, payment.ProviderPaymentId);
        Assert.Equal(provider.RedirectUrl, payment.ConfirmationUrl);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(fixture.Now, payment.CreatedAt);
        Assert.Equal(fixture.Now, payment.UpdatedAt);
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
    }

    [Fact]
    public async Task Repeated_Final_Save_Failure_Should_Keep_One_Reservation_And_Allow_Idempotent_Retry()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var injectFailure = true;
        var provider = new TrackingPaymentProvider(() =>
        {
            if (injectFailure)
            {
                injectFailure = false;
                fixture.Db.FailNextSaveCount = 2;
            }
        });
        var orchestrator = fixture.CreateOrchestrator(provider);

        var first = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(first.IsSuccess);
        Assert.Contains("local outcome", first.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, provider.InitCalls);
        await using (var firstVerificationDb = fixture.CreateVerificationContext())
        {
            var reservation = await firstVerificationDb.Payments.SingleAsync();
            Assert.Equal(PaymentStatus.New, reservation.Status);
            Assert.StartsWith("local_", reservation.ProviderPaymentId, StringComparison.Ordinal);
            Assert.Empty(reservation.ConfirmationUrl);
        }

        await using var retryDb = fixture.CreateVerificationContext();
        var retryOrchestrator = fixture.CreateOrchestrator(provider, retryDb);
        var retry = await retryOrchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.True(retry.IsSuccess, retry.Error);
        Assert.Equal(provider.PaymentId, retry.Value!.PaymentId);
        Assert.Equal(2, provider.InitCalls);
        Assert.Equal(1, await retryDb.Payments.CountAsync());
        var payment = await retryDb.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(provider.PaymentId, payment.ProviderPaymentId);
    }

    [Theory]
    [InlineData(PaymentStatus.Failed)]
    [InlineData(PaymentStatus.Cancelled)]
    public async Task Retry_Should_Create_A_New_Checkout_After_A_Terminal_Attempt(PaymentStatus terminalStatus)
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var firstProvider = new TrackingPaymentProvider(redirectUrl: "https://provider.example.test/first");
        var first = await fixture.CreateOrchestrator(firstProvider).InitPaymentAsync(fixture.Command);
        Assert.True(first.IsSuccess, first.Error);
        var oldPayment = await fixture.Db.Payments.SingleAsync();
        oldPayment.Status = terminalStatus;
        var order = await fixture.Db.Orders.SingleAsync(x => x.Id == fixture.OrderId);
        order.Status = OrderStatus.Failed;
        await fixture.Db.SaveChangesAsync();

        var newProvider = new TrackingPaymentProvider(redirectUrl: "https://provider.example.test/retry");
        await using var retryDb = fixture.CreateVerificationContext();
        var orchestrator = fixture.CreateOrchestrator(newProvider, retryDb);
        var retry = await orchestrator.InitPaymentAsync(fixture.Command);
        var duplicate = await orchestrator.InitPaymentAsync(fixture.Command);

        Assert.True(retry.IsSuccess, retry.Error);
        Assert.True(duplicate.IsSuccess, duplicate.Error);
        Assert.Equal(newProvider.PaymentId, retry.Value!.PaymentId);
        Assert.Equal(newProvider.RedirectUrl, retry.Value.RedirectUrl);
        Assert.Equal(retry.Value, duplicate.Value);
        Assert.Equal(1, newProvider.InitCalls);

        await using var verificationDb = fixture.CreateVerificationContext();
        var newPayment = await verificationDb.Payments.SingleAsync(x => x.Id != oldPayment.Id);
        Assert.NotEqual(oldPayment.IdempotencyKey, newPayment.IdempotencyKey);
        Assert.Equal(terminalStatus, (await verificationDb.Payments.FindAsync(oldPayment.Id))!.Status);
        Assert.Equal(PaymentStatus.Pending, newPayment.Status);
        Assert.Equal(newProvider.PaymentId, newPayment.ProviderPaymentId);
        Assert.Equal(OrderStatus.PendingPayment, (await verificationDb.Orders.FindAsync(order.Id))!.Status);
    }

    [Theory]
    [InlineData(PaymentStatus.Pending, false)]
    [InlineData(PaymentStatus.Pending, true)]
    [InlineData(PaymentStatus.Cancelled, false)]
    [InlineData(PaymentStatus.Cancelled, true)]
    public async Task Switching_Default_Account_Should_Only_Allow_A_New_Checkout_After_An_Attempt_Ends(
        PaymentStatus oldStatus, bool legacyPayment)
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var firstProvider = new TrackingPaymentProvider();
        var init = await fixture.CreateOrchestrator(firstProvider).InitPaymentAsync(fixture.Command);
        Assert.True(init.IsSuccess, init.Error);
        var firstPayment = await fixture.Db.Payments.SingleAsync();
        firstPayment.Status = oldStatus;
        if (legacyPayment)
        {
            firstPayment.PaymentProviderAccountId = null;
        }
        if (oldStatus == PaymentStatus.Cancelled)
        {
            (await fixture.Db.Orders.SingleAsync()).Status = OrderStatus.Failed;
        }
        var oldAccount = await fixture.Db.PaymentProviderAccounts.SingleAsync();
        oldAccount.IsDefault = false;
        await fixture.Db.SaveChangesAsync();
        await fixture.AddCheckoutAccountAsync(PaymentProvider.YooKassa);
        var newAccount = await fixture.Db.PaymentProviderAccounts.SingleAsync(x => x.IsDefault);

        var nextProvider = new TrackingPaymentProvider();
        var retry = await fixture.CreateOrchestrator(nextProvider).InitPaymentAsync(fixture.Command);

        if (oldStatus == PaymentStatus.Pending)
        {
            Assert.False(retry.IsSuccess);
            Assert.Contains("reconciled", retry.Error);
            Assert.Equal(0, nextProvider.InitCalls);
            Assert.Single(await fixture.Db.Payments.ToListAsync());
            return;
        }

        Assert.True(retry.IsSuccess, retry.Error);
        Assert.Equal(nextProvider.PaymentId, retry.Value!.PaymentId);
        Assert.Equal(1, nextProvider.InitCalls);
        var nextPayment = await fixture.Db.Payments.SingleAsync(x => x.Id != firstPayment.Id);
        Assert.Equal(newAccount.Id, nextPayment.PaymentProviderAccountId);
        Assert.Equal(nextProvider.PaymentId, nextPayment.ProviderPaymentId);
    }

    [Fact]
    public async Task Retry_Should_Not_Start_Another_Checkout_While_An_Attempt_Is_Unresolved()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);
        var first = await orchestrator.InitPaymentAsync(fixture.Command);
        Assert.True(first.IsSuccess, first.Error);

        (await fixture.Db.Payments.SingleAsync()).Status = PaymentStatus.Unknown;
        await fixture.Db.SaveChangesAsync();

        var retry = await orchestrator.InitPaymentAsync(fixture.Command);

        Assert.False(retry.IsSuccess);
        Assert.Contains("reconciled", retry.Error);
        Assert.Equal(1, provider.InitCalls);
        Assert.Equal(PaymentStatus.Unknown, (await fixture.Db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task Retry_Should_Roll_Back_When_Another_Order_Already_Holds_The_Pending_Intent()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider();
        var first = await fixture.CreateOrchestrator(provider).InitPaymentAsync(fixture.Command);
        Assert.True(first.IsSuccess, first.Error);
        var oldOrder = await fixture.Db.Orders.SingleAsync();
        oldOrder.Status = OrderStatus.Failed;
        oldOrder.PendingIntentKey = "retry-intent";
        (await fixture.Db.Payments.SingleAsync()).Status = PaymentStatus.Cancelled;
        await fixture.Db.SaveChangesAsync();
        fixture.Db.Orders.Add(new Order
        {
            UserId = oldOrder.UserId,
            TariffId = oldOrder.TariffId,
            Amount = oldOrder.Amount,
            Currency = oldOrder.Currency,
            Status = OrderStatus.PendingPayment,
            ExpiresAt = oldOrder.ExpiresAt,
            PendingIntentKey = oldOrder.PendingIntentKey
        });
        await fixture.Db.SaveChangesAsync();

        await using var retryDb = fixture.CreateVerificationContext();
        var retry = await fixture.CreateOrchestrator(provider, retryDb).InitPaymentAsync(fixture.Command);
        Assert.False(retry.IsSuccess);
        Assert.Contains("provider was not called", retry.Error);
        Assert.Equal(1, provider.InitCalls);
        Assert.Equal(0, await retryDb.SaveChangesAsync());

        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Equal(OrderStatus.Failed, (await verificationDb.Orders.FindAsync(oldOrder.Id))!.Status);
        Assert.Single(await verificationDb.Payments.ToListAsync());
    }

    [Fact]
    public async Task Retry_Reservation_Save_Failure_Should_Restore_Failed_Order()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);
        var first = await orchestrator.InitPaymentAsync(fixture.Command);
        Assert.True(first.IsSuccess, first.Error);
        var order = await fixture.Db.Orders.SingleAsync();
        order.Status = OrderStatus.Failed;
        (await fixture.Db.Payments.SingleAsync()).Status = PaymentStatus.Cancelled;
        await fixture.Db.SaveChangesAsync();
        fixture.Db.FailNextSaveCount = 1;

        var retry = await orchestrator.InitPaymentAsync(fixture.Command);

        Assert.False(retry.IsSuccess);
        Assert.Contains("provider was not called", retry.Error);
        Assert.Equal(1, provider.InitCalls);
        Assert.Equal(OrderStatus.Failed, order.Status);
        Assert.Equal(0, await fixture.Db.SaveChangesAsync());
        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Equal(OrderStatus.Failed, (await verificationDb.Orders.FindAsync(order.Id))!.Status);
        Assert.Single(await verificationDb.Payments.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retry_Should_Recheck_Promo_Quota_Without_Repricing(bool globalLimit)
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var promo = new PromoCode
        {
            Code = "RETRY-PROMO",
            DiscountValue = 25m,
            MaxRedemptions = globalLimit ? 1 : null,
            MaxPerUser = globalLimit ? null : 1
        };
        var order = await fixture.Db.Orders.SingleAsync();
        order.PromoCodeId = promo.Id;
        order.Amount = 75m;
        fixture.Db.PromoCodes.Add(promo);
        await fixture.Db.SaveChangesAsync();
        var first = await fixture.CreateOrchestrator(new TrackingPaymentProvider()).InitPaymentAsync(fixture.Command);
        Assert.True(first.IsSuccess, first.Error);

        order.Status = OrderStatus.Failed;
        (await fixture.Db.Payments.SingleAsync()).Status = PaymentStatus.Cancelled;
        var competitor = new Order
        {
            UserId = order.UserId,
            TariffId = order.TariffId,
            PromoCodeId = promo.Id,
            Amount = order.Amount,
            Currency = order.Currency,
            Status = OrderStatus.PendingPayment,
            ExpiresAt = order.ExpiresAt
        };
        fixture.Db.Orders.Add(competitor);
        await fixture.Db.SaveChangesAsync();
        var retryProvider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(retryProvider);

        var quotaTaken = await orchestrator.InitPaymentAsync(fixture.Command);

        Assert.False(quotaTaken.IsSuccess);
        Assert.Contains("limit", quotaTaken.Error);
        Assert.Equal(0, retryProvider.InitCalls);
        Assert.Equal(OrderStatus.Failed, order.Status);
        Assert.Single(await fixture.Db.Payments.ToListAsync());

        competitor.Status = OrderStatus.Cancelled;
        promo.DiscountValue = 40m;
        await fixture.Db.SaveChangesAsync();
        var retry = await orchestrator.InitPaymentAsync(fixture.Command);

        Assert.True(retry.IsSuccess, retry.Error);
        Assert.Equal(1, retryProvider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        var succeededReservation = await verificationDb.Payments.SingleAsync(x => x.ProviderPaymentId == retryProvider.PaymentId);
        Assert.Equal(75m, succeededReservation.Amount);
        Assert.Equal(OrderStatus.PendingPayment, (await verificationDb.Orders.FindAsync(order.Id))!.Status);
    }

    [Theory]
    [InlineData(OrderStatus.FulfillmentInProgress)]
    [InlineData(OrderStatus.PartiallyProcessed)]
    public async Task Paid_Intermediate_Order_Should_Not_Create_Another_Checkout(OrderStatus status)
    {
        await using var fixture = await PaymentFixture.CreateAsync(status, paidAt: new DateTimeOffset(2026, 8, 4, 4, 0, 0, TimeSpan.Zero));
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("already paid", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Empty(await verificationDb.Payments.ToListAsync());
    }

    [Theory]
    [InlineData(OrderStatus.Expired, false, OrderStatus.Expired)]
    [InlineData(OrderStatus.PendingPayment, true, OrderStatus.Expired)]
    [InlineData(OrderStatus.Failed, true, OrderStatus.Failed)]
    public async Task Expired_Order_Should_Not_Create_A_Checkout_On_Sqlite(OrderStatus status, bool deadlineElapsed, OrderStatus expectedStatus)
    {
        await using var fixture = await PaymentFixture.CreateAsync(status, deadlineElapsed: deadlineElapsed);
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("expired", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Equal(expectedStatus, (await verificationDb.Orders.SingleAsync(x => x.Id == fixture.OrderId)).Status);
        Assert.Empty(await verificationDb.Payments.ToListAsync());
    }

    [Fact]
    public async Task Provider_Cancellation_Should_Keep_Reservation_And_Propagate_Cancellation()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        var provider = new CancellingPaymentProvider(cancellation);
        var orchestrator = fixture.CreateOrchestrator(provider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orchestrator.InitPaymentAsync(fixture.Command, cancellation.Token));

        Assert.Equal(1, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.New, payment.Status);
        Assert.StartsWith("local_", payment.ProviderPaymentId, StringComparison.Ordinal);
        Assert.Empty(payment.ConfirmationUrl);
    }

    [Fact]
    public async Task Provider_Exception_Should_Be_Redacted_In_Result_And_Reservation()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider(initError: "Authorization: Bearer init-private-token");
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("init-private-token", result.Error, StringComparison.Ordinal);
        Assert.Contains("REDACTED", result.Error, StringComparison.OrdinalIgnoreCase);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        Assert.DoesNotContain("init-private-token", payment.StatusReason, StringComparison.Ordinal);
        Assert.Contains("REDACTED", payment.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Provider_Raw_Response_Should_Be_Redacted_In_Result_And_Persistence()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        const string rawResponse = "{\"status\":\"pending\",\"client_secret\":\"init-raw-private-token\",\"nested\":{\"accessToken\":\"init-access-private-token\"}}";
        var provider = new TrackingPaymentProvider(rawResponse: rawResponse);
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.DoesNotContain("init-raw-private-token", result.Value!.RawResponse, StringComparison.Ordinal);
        Assert.DoesNotContain("init-access-private-token", result.Value.RawResponse, StringComparison.Ordinal);
        Assert.Contains("REDACTED", result.Value.RawResponse, StringComparison.OrdinalIgnoreCase);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        Assert.DoesNotContain("init-raw-private-token", payment.RawResponse, StringComparison.Ordinal);
        Assert.DoesNotContain("init-access-private-token", payment.RawResponse, StringComparison.Ordinal);
        Assert.Contains("REDACTED", payment.RawResponse, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,payment")]
    [InlineData("/payments/return")]
    [InlineData("https://user:secret@example.test/return")]
    public async Task Unsafe_Return_Url_Should_Be_Rejected_Before_Provider_Call(string returnUrl)
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(
            new PaymentInitCommand(fixture.OrderId, PaymentProvider.YooKassa, returnUrl),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("absolute http/https", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Empty(await verificationDb.Payments.ToListAsync());
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,payment")]
    [InlineData("/provider/checkout")]
    [InlineData("https://user:secret@provider.example.test/checkout")]
    public async Task Unsafe_Provider_Redirect_Should_Not_Be_Stored_Or_Exposed(string redirectUrl)
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider(redirectUrl: redirectUrl);
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("invalid confirmation URL", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.New, payment.Status);
        Assert.Equal(provider.PaymentId, payment.ProviderPaymentId);
        Assert.Empty(payment.ConfirmationUrl);
        Assert.Contains("invalid confirmation URL", payment.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unsafe_Stored_Confirmation_Url_Should_Not_Be_Reused()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var account = await fixture.Db.PaymentProviderAccounts.SingleAsync();
        fixture.Db.Payments.Add(new PaymentAttempt
        {
            OrderId = fixture.OrderId,
            PaymentProviderAccountId = account.Id,
            Provider = PaymentProvider.YooKassa,
            ProviderMode = account.Mode,
            ProviderPaymentId = "stored-provider-id",
            IdempotencyKey = $"stored-{Guid.NewGuid():N}",
            ConfirmationUrl = "javascript:alert(1)",
            ReturnUrl = "https://example.test/return",
            Amount = 100m,
            Currency = "RUB",
            Status = PaymentStatus.Pending,
            RawRequest = "{}",
            RawResponse = "{}"
        });
        await fixture.Db.SaveChangesAsync();
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("Stored payment confirmation URL is invalid", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        Assert.Equal("javascript:alert(1)", payment.ConfirmationUrl);
        Assert.Contains("safety check", payment.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Provider_Different_From_Order_Snapshot_Should_Be_Rejected_Before_Account_Or_Provider_Call()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        await fixture.AddCheckoutAccountAsync(PaymentProvider.Stripe);
        var provider = new TrackingPaymentProvider();
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(
            new PaymentInitCommand(fixture.OrderId, PaymentProvider.Stripe, "https://example.test/return"),
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("does not match", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        Assert.Empty(await verificationDb.Payments.ToListAsync());
        Assert.Equal(PaymentProvider.YooKassa, (await verificationDb.Orders.SingleAsync(x => x.Id == fixture.OrderId)).PaymentProvider);
    }

    [Fact]
    public async Task Empty_Provider_Payment_Id_Should_Keep_Reservation_And_Fail_Closed()
    {
        await using var fixture = await PaymentFixture.CreateAsync();
        var provider = new TrackingPaymentProvider(paymentId: "   ");
        var orchestrator = fixture.CreateOrchestrator(provider);

        var result = await orchestrator.InitPaymentAsync(fixture.Command, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains("payment ID", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, provider.InitCalls);
        await using var verificationDb = fixture.CreateVerificationContext();
        var payment = await verificationDb.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.New, payment.Status);
        Assert.StartsWith("local_", payment.ProviderPaymentId, StringComparison.Ordinal);
        Assert.Empty(payment.ConfirmationUrl);
        Assert.Contains("payment ID", payment.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PaymentFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DbContextOptions<ApplicationDbContext> _options;
        private readonly DateTimeOffset _now;

        private PaymentFixture(SqliteConnection connection, DbContextOptions<ApplicationDbContext> options, FailingSaveApplicationDbContext db, Guid orderId, DateTimeOffset now)
        {
            _connection = connection;
            _options = options;
            Db = db;
            OrderId = orderId;
            _now = now;
        }

        public FailingSaveApplicationDbContext Db { get; }
        public Guid OrderId { get; }
        public DateTimeOffset Now => _now;
        public PaymentInitCommand Command => new(OrderId, PaymentProvider.YooKassa, "https://example.test/return");

        public static async Task<PaymentFixture> CreateAsync(OrderStatus status = OrderStatus.PendingPayment, DateTimeOffset? paidAt = null, bool deadlineElapsed = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            var db = new FailingSaveApplicationDbContext(options);
            await db.Database.EnsureCreatedAsync();
            var now = new DateTimeOffset(2026, 8, 4, 11, 30, 0, TimeSpan.Zero);
            var orderId = await SeedOrderAsync(db, now, status, paidAt, deadlineElapsed);
            return new PaymentFixture(connection, options, db, orderId, now);
        }

        public PaymentOrchestrator CreateOrchestrator(IPaymentProvider provider, ApplicationDbContext? db = null)
        {
            db ??= Db;
            var clock = new FixedClock(_now);
            var accounts = new PaymentProviderAccountService(db, new TestSecretProtector(), clock);
            return new PaymentOrchestrator(db, new TestPaymentProviderFactory(provider), Array.Empty<IPaymentWebhookVerifier>(), accounts, null!, clock);
        }

        public ApplicationDbContext CreateVerificationContext() => new(_options);

        public async Task AddCheckoutAccountAsync(PaymentProvider provider)
        {
            Db.PaymentProviderAccounts.Add(new PaymentProviderAccount
            {
                Id = Guid.NewGuid(),
                Provider = provider,
                Mode = PaymentProviderMode.Sandbox,
                Name = $"init-{provider}-{Guid.NewGuid():N}",
                PublicName = provider.ToString(),
                IsEnabled = true,
                IsDefault = true,
                ShopId = "shop",
                SecretKeyProtected = "secret",
                ReturnUrl = "https://example.test/return"
            });
            await Db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private static async Task<Guid> SeedOrderAsync(ApplicationDbContext db, DateTimeOffset now, OrderStatus status, DateTimeOffset? paidAt, bool deadlineElapsed)
    {
        var user = new User { Id = Guid.NewGuid(), Email = $"init-{Guid.NewGuid():N}@example.test", DisplayName = "Init User", PasswordHash = "hash", ReferralCode = $"init-{Guid.NewGuid():N}" };
        var tariff = new Tariff { Id = Guid.NewGuid(), Name = "Init tariff", Slug = $"init-{Guid.NewGuid():N}", Description = "Init", DurationDays = 30, Price = 100m, Currency = "RUB", MaxDevices = 3, IsActive = true };
        var account = new PaymentProviderAccount { Id = Guid.NewGuid(), Provider = PaymentProvider.YooKassa, Mode = PaymentProviderMode.Sandbox, Name = $"init-{Guid.NewGuid():N}", PublicName = "YooKassa", IsEnabled = true, IsDefault = true, ShopId = "shop", SecretKeyProtected = "secret", ReturnUrl = "https://example.test/return" };
        var order = new Order { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Amount = 100m, Currency = "RUB", Status = status, PaidAt = paidAt, ExpiresAt = deadlineElapsed ? now.AddMinutes(-1) : now.AddMinutes(15), PaymentProvider = PaymentProvider.YooKassa };

        db.Users.Add(user);
        db.Tariffs.Add(tariff);
        db.PaymentProviderAccounts.Add(account);
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private sealed class FailingSaveApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        public int FailNextSaveCount { get; set; }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (FailNextSaveCount > 0)
            {
                FailNextSaveCount--;
                throw new DbUpdateException("Injected payment initialization save failure.");
            }

            return base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class TrackingPaymentProvider(Action? beforeReturn = null, string? redirectUrl = null, string? paymentId = null, string? initError = null, string? rawResponse = null) : IPaymentProvider
    {
        public PaymentProvider Provider => PaymentProvider.YooKassa;
        public int InitCalls { get; private set; }
        public string PaymentId { get; } = paymentId ?? $"provider-{Guid.NewGuid():N}";
        public string RedirectUrl { get; } = redirectUrl ?? "https://provider.example.test/checkout";

        public Task<PaymentInitResult> CreatePaymentAsync(PaymentCreateRequest request, CancellationToken cancellationToken)
        {
            InitCalls++;
            if (!string.IsNullOrWhiteSpace(initError))
            {
                throw new InvalidOperationException(initError);
            }
            beforeReturn?.Invoke();
            return Task.FromResult(new PaymentInitResult(PaymentId, RedirectUrl, rawResponse ?? "{\"status\":\"pending\"}"));
        }

        public Task<PaymentWebhookParseResult> ParseWebhookAsync(string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PaymentStatusResult> GetStatusAsync(PaymentAttempt payment, PaymentProviderAccount account, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PaymentRefundResult> RefundAsync(PaymentAttempt payment, PaymentProviderAccount account, decimal amount, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CancellingPaymentProvider(CancellationTokenSource cancellation) : IPaymentProvider
    {
        public PaymentProvider Provider => PaymentProvider.YooKassa;
        public int InitCalls { get; private set; }

        public Task<PaymentInitResult> CreatePaymentAsync(PaymentCreateRequest request, CancellationToken cancellationToken)
        {
            InitCalls++;
            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Cancellation was not propagated.");
        }

        public Task<PaymentWebhookParseResult> ParseWebhookAsync(string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PaymentStatusResult> GetStatusAsync(PaymentAttempt payment, PaymentProviderAccount account, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PaymentRefundResult> RefundAsync(PaymentAttempt payment, PaymentProviderAccount account, decimal amount, string reason, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : IClock
    {
        public DateTimeOffset UtcNow { get; } = utcNow;
    }

    private sealed class TestSecretProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedValue) => protectedValue;
        public string Mask(string? value, int visibleTail = 4) => "***";
    }

    private sealed class TestPaymentProviderFactory(IPaymentProvider provider) : IPaymentProviderFactory
    {
        public IPaymentProvider Get(PaymentProvider _) => provider;
    }
}
