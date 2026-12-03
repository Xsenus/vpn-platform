using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using VpnPlatform.Application.Abstractions;
using VpnPlatform.Application.DTOs;
using VpnPlatform.Application.Services;
using VpnPlatform.Domain.Entities;
using VpnPlatform.Domain.Enums;
using VpnPlatform.Infrastructure.Payments;
using VpnPlatform.Infrastructure.Persistence;
using Xunit;

namespace VpnPlatform.UnitTests;

public class TelegramBotPurchaseFlowTests
{
    [Fact]
    public async Task Telegram_Registration_Should_Create_User_Once()
    {
        await using var db = CreateDbContext();
        await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(200, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        var first = await service.ProcessUpdateAsync(CallbackUpdate(201, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        var second = await service.ProcessUpdateAsync(CallbackUpdate(202, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(first.IsSuccess, first.Error);
        Assert.True(second.IsSuccess, second.Error);
        Assert.Equal(1, await db.Users.CountAsync());
        var user = await db.Users.SingleAsync();
        Assert.Equal(AuthSource.Telegram, user.AuthSource);
        Assert.False(user.EmailConfirmed);
        Assert.StartsWith("tg_", user.Email);
    }

    [Fact]
    public async Task Tariff_List_And_Buy_Should_Create_User_Bound_Order_And_Avoid_Duplicates()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(210, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        var list = await service.ProcessUpdateAsync(CallbackUpdate(211, "tariffs"), new Dictionary<string, string>(), null, CancellationToken.None);
        var beforeRegister = await service.ProcessUpdateAsync(CallbackUpdate(212, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var registerAndContinue = await service.ProcessUpdateAsync(CallbackUpdate(213, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        var duplicateBuy = await service.ProcessUpdateAsync(CallbackUpdate(214, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(list.Value!.ResponseText.Contains("Monthly", StringComparison.OrdinalIgnoreCase));
        Assert.True(beforeRegister.Value!.ResponseText.Contains("зарегистрироваться", StringComparison.OrdinalIgnoreCase));
        Assert.True(registerAndContinue.Value!.ResponseText.Contains("Заказ создан", StringComparison.OrdinalIgnoreCase));
        Assert.True(duplicateBuy.Value!.ResponseText.Contains("Подтвердите", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, await db.Users.CountAsync());
        Assert.Equal(1, await db.Orders.CountAsync());
        Assert.Equal(ChannelType.Telegram, (await db.Orders.SingleAsync()).Channel);
        Assert.Equal(1, await db.OutboxMessages.CountAsync(x => x.Type == "OrderTimelineEvent"));
    }

    [Theory]
    [InlineData(PaymentProvider.YooKassa)]
    [InlineData(PaymentProvider.RoboKassa)]
    [InlineData(PaymentProvider.YooMoney)]
    public async Task Payment_Provider_Callback_Should_Create_PaymentAttempt_And_Link(PaymentProvider provider)
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(220, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(221, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(222, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(223, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var payment = await service.ProcessUpdateAsync(CallbackUpdate(224 + (int)provider, $"pay:{order.Id}:{provider}"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(payment.IsSuccess, payment.Error);
        Assert.True(payment.Value!.ResponseText.Contains("Платеж создан", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("payment.test", payment.Value!.ReplyMarkupJson!);
        Assert.Equal(1, await db.Payments.CountAsync(x => x.Provider == provider));
        Assert.Equal(1, await db.TelegramBotNotifications.CountAsync(x => x.Type == "payment_pending"));
    }

    [Fact]
    public async Task Telegram_Stars_SuccessfulPayment_Should_Be_Idempotent()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(230, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(231, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(232, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(233, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(234, $"pay:TelegramStars:{order.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);

        var first = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(235, payment.Id, "tg-charge-1"), new Dictionary<string, string>(), null, CancellationToken.None);
        var second = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(236, payment.Id, "tg-charge-1"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(first.IsSuccess, first.Error);
        Assert.True(second.IsSuccess, second.Error);
        Assert.Equal(1, await db.TelegramBotPayments.CountAsync());
        Assert.Equal(1, await db.Subscriptions.CountAsync());
        Assert.Equal(1, await db.AccessCredentials.CountAsync());
        Assert.Equal(1, await db.TelegramBotNotifications.CountAsync(x => x.Type == "subscription_activated"));
        var notification = await db.TelegramBotNotifications.SingleAsync(x => x.Type == "subscription_activated");
        Assert.Contains("vless://test@vpn.test:443", notification.PayloadJson);
        Assert.Contains("Мои ключи", notification.PayloadJson);
        Assert.Contains("Продлить", notification.PayloadJson);
        Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task Telegram_Stars_Second_Charge_Should_Require_Reconciliation_Without_Duplicate_Activation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(447, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(448, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(449, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(450, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(451, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync();
        await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(452, payment.Id, "tg-charge-original"), new Dictionary<string, string>(), null, CancellationToken.None);

        var second = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(453, payment.Id, "tg-charge-second"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("повторное списание", second.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("сверки", second.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await db.TelegramBotPayments.CountAsync());
        Assert.Single(await db.Subscriptions.ToListAsync());
        Assert.Single(await db.AccessCredentials.ToListAsync());
        var updatedPayment = await db.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.Succeeded, updatedPayment.Status);
        Assert.Contains("additional Telegram Stars charge", updatedPayment.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Telegram_Stars_Stale_Context_Second_Charge_Should_Not_Overwrite_First_Charge_Or_Activate_Twice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var firstDb = CreateSqliteDbContext(connection);
        await firstDb.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(firstDb);
        await EnableTelegramStarsAsync(firstDb);
        var firstService = CreateBot(firstDb);

        await firstService.ProcessUpdateAsync(Update(454, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await firstService.ProcessUpdateAsync(CallbackUpdate(455, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await firstService.ProcessUpdateAsync(CallbackUpdate(456, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await firstService.ProcessUpdateAsync(CallbackUpdate(457, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await firstDb.Orders.SingleAsync();
        await firstService.ProcessUpdateAsync(CallbackUpdate(458, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await firstDb.Payments.SingleAsync();

        await using var staleDb = CreateSqliteDbContext(connection);
        var stalePayment = await staleDb.Payments.Include(x => x.Order).SingleAsync(x => x.Id == payment.Id);
        Assert.Equal(PaymentStatus.Pending, stalePayment.Status);
        var staleService = CreateBot(staleDb);

        await firstService.ProcessUpdateAsync(SuccessfulPaymentUpdate(459, payment.Id, "tg-charge-first-atomic"), new Dictionary<string, string>(), null, CancellationToken.None);
        var second = await staleService.ProcessUpdateAsync(SuccessfulPaymentUpdate(460, payment.Id, "tg-charge-second-stale"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("повторное списание", second.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        await using var inspectDb = CreateSqliteDbContext(connection);
        var updatedPayment = await inspectDb.Payments.SingleAsync();
        Assert.Equal("tg-charge-first-atomic", updatedPayment.ExternalEventId);
        Assert.Equal(PaymentStatus.Succeeded, updatedPayment.Status);
        Assert.Contains("tg-charge-second-stale", updatedPayment.StatusReason, StringComparison.Ordinal);
        Assert.Equal(2, await inspectDb.TelegramBotPayments.CountAsync());
        Assert.Single(await inspectDb.Subscriptions.ToListAsync());
        Assert.Single(await inspectDb.AccessCredentials.ToListAsync());
        Assert.Equal(1, await inspectDb.TelegramBotNotifications.CountAsync(x => x.Type == "subscription_activated"));
    }

    [Fact]
    public async Task Telegram_Stars_Purchase_Should_Create_Subscription_And_Vpn_Access_On_Sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(390, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(391, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(392, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(393, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(394, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);
        var preCheckout = await service.ProcessUpdateAsync(PreCheckoutUpdate(395, payment.Id, 490, "XTR"), new Dictionary<string, string>(), null, CancellationToken.None);
        var successful = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(396, payment.Id, "sqlite-tg-charge-1"), new Dictionary<string, string>(), null, CancellationToken.None);

        var activationPayment = await db.Payments.SingleAsync();
        Assert.True(await db.Subscriptions.AnyAsync(), $"{successful.Value?.ResponseText} {activationPayment.StatusReason}");
        var subscription = await db.Subscriptions.SingleAsync();
        var auditError = (await db.AuditLogs.ToListAsync()).OrderByDescending(x => x.CreatedAt).Select(x => x.AfterJson).FirstOrDefault();
        Assert.True(await db.AccessCredentials.AnyAsync(), $"{successful.Value?.ResponseText} {activationPayment.StatusReason} {subscription.BlockReason} {auditError}");
        var access = await db.AccessCredentials.SingleAsync();
        var updatedPayment = activationPayment;
        var updatedOrder = await db.Orders.SingleAsync();

        Assert.True(preCheckout.IsSuccess, preCheckout.Error);
        Assert.True(preCheckout.Value!.PreCheckoutOk);
        Assert.True(successful.IsSuccess, successful.Error);
        Assert.Contains("vless://test@vpn.test:443", successful.Value!.ResponseText, StringComparison.Ordinal);
        Assert.Equal(OrderStatus.Completed, updatedOrder.Status);
        Assert.Equal(PaymentStatus.Succeeded, updatedPayment.Status);
        Assert.True(updatedPayment.IsActivationProcessed);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.Equal(ChannelType.Telegram, subscription.SourceChannel);
        Assert.Equal(updatedPayment.Id, subscription.LastPaymentId);
        Assert.Equal(subscription.Id, access.SubscriptionId);
        Assert.Equal("vless://test@vpn.test:443", access.AccessUri);
        Assert.Equal(1, await db.TelegramBotPayments.CountAsync(x => x.TelegramPaymentChargeId == "sqlite-tg-charge-1"));
        Assert.Equal(1, await db.TelegramBotNotifications.CountAsync(x => x.Type == "subscription_activated" && x.TelegramUserId == 777777));
        Assert.Contains(await db.TelegramBotUpdates.ToListAsync(), x => x.UpdateId == 396 && x.IsProcessed);
    }

    [Fact]
    public async Task Mini_App_Stars_Uses_Configured_Xtr_Amount_And_Reuses_Invoice_On_Sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var invoiceProvider = new RecordingInvoiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TelegramBot:Enabled"] = "true",
            ["TelegramBot:WebAppUrl"] = "https://cabinet.example.test/telegram",
            ["TelegramBot:UseTestEnvironment"] = "true",
            ["TelegramBot:StarsPrices:monthly"] = "190"
        }).Build();
        var settings = new TelegramBotRuntimeSettingsService(db, configuration, new TestSecretProtector());
        var service = CreateBot(db, invoiceProvider: invoiceProvider, runtimeSettings: settings, starsPricing: new TelegramStarsPricing(db, configuration));
        var headers = new Dictionary<string, string>();
        await service.ProcessUpdateAsync(Update(400, "/start"), headers, null);
        await service.ProcessUpdateAsync(CallbackUpdate(401, "register_tg"), headers, null);

        var orders = new OrderService(db, new FixedClock());
        var user = await db.Users.SingleAsync();
        var legacyCommand = new CreateOrderCommand(user.Id, tariff.Id, OrderType.NewSubscription, ChannelType.Telegram, PaymentProvider.YooKassa, null, true);
        var legacy = await orders.CreateOrderAsync(legacyCommand);
        var catalog = await service.ProcessUpdateAsync(Update(406, "/tariffs"), headers, null);
        Assert.Contains("190 Stars", catalog.Value!.ResponseText);
        var botCheckout = await service.ProcessUpdateAsync(CallbackUpdate(407, $"confirm_order:{tariff.Id}"), headers, null);
        Assert.Contains("Telegram Stars", botCheckout.Value!.ReplyMarkupJson);
        Assert.DoesNotContain("YooKassa", botCheckout.Value!.ReplyMarkupJson);
        var starsCommand = legacyCommand with { PaymentProvider = PaymentProvider.TelegramStars, TelegramStarsPrice = 190 };
        var order = await orders.CreateOrderAsync(starsCommand);
        Assert.True(order.IsSuccess, order.Error);
        Assert.NotEqual(legacy.Value!.Id, order.Value!.Id);
        Assert.Equal("XTR", order.Value.Currency);
        Assert.Equal(190m, order.Value.Amount);
        var duplicate = await orders.CreateOrderAsync(starsCommand with { TelegramStarsPrice = 200 });
        Assert.Equal(order.Value.Id, duplicate.Value!.Id);
        Assert.Equal(190m, duplicate.Value.Amount);
        Assert.False((await orders.SelectPaymentProviderAsync(order.Value.Id, user.Id, PaymentProvider.YooKassa)).IsSuccess);

        var invoice = await service.PrepareMiniAppInvoiceAsync(user.Id, order.Value.Id, default);
        var repeated = await service.PrepareMiniAppInvoiceAsync(user.Id, order.Value.Id, default);
        Assert.True(invoice.IsSuccess, invoice.Error);
        Assert.Equal(invoice.Value, repeated.Value);
        Assert.Equal(1, invoiceProvider.CreateCalls);
        Assert.False((await service.PrepareMiniAppInvoiceAsync(Guid.NewGuid(), order.Value.Id, default)).IsSuccess);
        var attempt = await db.Payments.SingleAsync();
        Assert.Equal(190m, attempt.Amount);
        Assert.Equal(PaymentProviderMode.Sandbox, attempt.ProviderMode);
        var wrongAmount = await service.ProcessUpdateAsync(PreCheckoutUpdate(402, attempt.Id, 490, "XTR"), headers, null);
        var correctAmount = await service.ProcessUpdateAsync(PreCheckoutUpdate(403, attempt.Id, 190, "XTR"), headers, null);
        Assert.False(wrongAmount.Value!.PreCheckoutOk);
        Assert.True(correctAmount.Value!.PreCheckoutOk);
        var paid = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(404, attempt.Id, "mini-app-charge", amount: 190), headers, null);
        await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(405, attempt.Id, "mini-app-charge", amount: 190), headers, null);
        Assert.True(paid.IsSuccess, paid.Error);
        Assert.Equal(OrderStatus.Completed, (await db.Orders.SingleAsync(row => row.Id == order.Value.Id)).Status);
        var subscription = await db.Subscriptions.AsNoTracking().SingleAsync();
        var access = await db.AccessCredentials.AsNoTracking().SingleAsync();
        var renewal = await orders.CreateOrderAsync(starsCommand with
        {
            Type = OrderType.Renewal,
            IsFirstPurchase = false,
            RenewalSubscriptionId = subscription.Id
        });
        Assert.True(renewal.IsSuccess, renewal.Error);
        var renewalInvoice = await service.PrepareMiniAppInvoiceAsync(user.Id, renewal.Value!.Id, default);
        Assert.True(renewalInvoice.IsSuccess, renewalInvoice.Error);
        Assert.Equal(190m, renewalInvoice.Value!.Amount);
        var renewalAttempt = await db.Payments.SingleAsync(row => row.OrderId == renewal.Value.Id);
        var renewalCheckout = await service.ProcessUpdateAsync(PreCheckoutUpdate(409, renewalAttempt.Id, 190, "XTR"), headers, null);
        Assert.True(renewalCheckout.Value!.PreCheckoutOk);
        var renewed = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(410, renewalAttempt.Id, "mini-app-renewal-charge", amount: 190), headers, null);
        await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(411, renewalAttempt.Id, "mini-app-renewal-charge", amount: 190), headers, null);
        Assert.True(renewed.IsSuccess, renewed.Error);
        var extendedSubscription = await db.Subscriptions.AsNoTracking().SingleAsync();
        Assert.Equal(subscription.Id, extendedSubscription.Id);
        Assert.Equal(subscription.EndAt.AddDays(tariff.DurationDays), extendedSubscription.EndAt);
        Assert.Equal(1, extendedSubscription.RenewalCount);
        Assert.Equal(access.Id, (await db.AccessCredentials.AsNoTracking().SingleAsync()).Id);
        var support = await service.ProcessUpdateAsync(Update(408, "/paysupport"), headers, null);
        Assert.Contains("сообщение для поддержки", support.Value!.ResponseText);
    }

    [Fact]
    public async Task Same_Telegram_Update_In_Parallel_Should_Call_Invoice_Provider_Once()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"vpn-platform-telegram-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={dbPath};Cache=Shared;Default Timeout=10";
        const long updateId = 397;
        Guid orderId;

        try
        {
            await using (var seedDb = CreateSqliteDbContext(connectionString))
            {
                await seedDb.Database.EnsureCreatedAsync();
                var tariff = await SeedCatalogAndProvidersAsync(seedDb);
                await EnableTelegramStarsAsync(seedDb);
                var user = new User { Id = Guid.NewGuid(), Email = "telegram-concurrency@example.test", DisplayName = "Telegram concurrency", PasswordHash = "hash", ReferralCode = $"tg-{Guid.NewGuid():N}", Status = UserStatus.Active };
                seedDb.Users.Add(user);
                seedDb.TelegramAccounts.Add(new TelegramAccount { TelegramUserId = 777777, UserId = user.Id, Username = "ivan", FirstName = "Ivan", LinkedAt = new FixedClock().UtcNow });
                var order = new Order { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Type = OrderType.NewSubscription, Channel = ChannelType.Telegram, PaymentProvider = PaymentProvider.TelegramStars, Status = OrderStatus.PendingPayment, Amount = 490m, Currency = "XTR", ExpiresAt = new FixedClock().UtcNow.AddMinutes(15) };
                seedDb.Orders.Add(order);
                await seedDb.SaveChangesAsync();
                orderId = order.Id;
            }

            var invoiceProvider = new BlockingInvoiceProvider();
            await using var firstDb = CreateSqliteDbContext(connectionString);
            await using var secondDb = CreateSqliteDbContext(connectionString);
            var firstBot = new TelegramBotService(firstDb, new FixedClock(), invoiceProvider: invoiceProvider);
            var secondBot = new TelegramBotService(secondDb, new FixedClock(), invoiceProvider: invoiceProvider);
            var rawUpdate = CallbackUpdate(updateId, $"pay:{orderId}:TelegramStars");

            var firstTask = firstBot.ProcessUpdateAsync(rawUpdate, new Dictionary<string, string>(), null, CancellationToken.None);
            await invoiceProvider.FirstCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await using (var inspectDb = CreateSqliteDbContext(connectionString))
            {
                var reservation = await inspectDb.TelegramBotUpdates.AsNoTracking().SingleAsync(x => x.UpdateId == updateId);
                Assert.False(reservation.IsProcessed);
            }

            var secondTask = secondBot.ProcessUpdateAsync(rawUpdate, new Dictionary<string, string>(), null, CancellationToken.None);
            await Task.WhenAny(invoiceProvider.SecondCallStarted.Task, Task.Delay(500));
            var callsBeforeRelease = invoiceProvider.CreateCalls;
            invoiceProvider.Release();

            var error = await Record.ExceptionAsync(async () => await Task.WhenAll(firstTask, secondTask));

            Assert.Null(error);
            Assert.Equal(1, callsBeforeRelease);
            Assert.Equal(1, invoiceProvider.CreateCalls);
            Assert.Equal(1, await firstDb.TelegramBotUpdates.AsNoTracking().CountAsync(x => x.UpdateId == updateId && x.IsProcessed));
            Assert.Equal(1, await firstDb.Payments.AsNoTracking().CountAsync(x => x.OrderId == orderId && x.Provider == PaymentProvider.TelegramStars));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task Fresh_Unprocessed_Telegram_Update_Should_Return_Retryable_Without_Routing()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var (order, provider) = await SeedTelegramInvoiceUpdateAsync(db, updateId: 398, errorText: string.Empty, age: TimeSpan.Zero);
        var bot = new TelegramBotService(db, new FixedClock(), invoiceProvider: provider);

        var result = await bot.ProcessUpdateAsync(CallbackUpdate(398, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.IsRetryable);
        Assert.Equal(0, provider.CreateCalls);
        Assert.Empty(await db.Payments.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Failed_Telegram_Update_Should_Be_Claimed_And_Retried_Immediately()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var (order, provider) = await SeedTelegramInvoiceUpdateAsync(db, updateId: 399, errorText: "temporary failure", age: TimeSpan.Zero);
        var bot = new TelegramBotService(db, new FixedClock(), invoiceProvider: provider);

        var result = await bot.ProcessUpdateAsync(CallbackUpdate(399, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(1, provider.CreateCalls);
        var update = await db.TelegramBotUpdates.AsNoTracking().SingleAsync(x => x.UpdateId == 399);
        Assert.True(update.IsProcessed);
        Assert.Empty(update.ErrorText);
    }

    [Fact]
    public async Task Stale_Telegram_Update_Lease_Should_Be_Claimed_And_Processed()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var (order, provider) = await SeedTelegramInvoiceUpdateAsync(db, updateId: 400, errorText: string.Empty, age: TimeSpan.FromMinutes(11));
        var bot = new TelegramBotService(db, new FixedClock(), invoiceProvider: provider);

        var result = await bot.ProcessUpdateAsync(CallbackUpdate(400, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(1, provider.CreateCalls);
        Assert.True((await db.TelegramBotUpdates.AsNoTracking().SingleAsync(x => x.UpdateId == 400)).IsProcessed);
    }

    [Fact]
    public async Task Telegram_Update_Cancellation_Should_Persist_Retry_Marker_And_Propagate()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var (order, _) = await SeedTelegramInvoiceUpdateAsync(db, updateId: 401, errorText: "previous failure", age: TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        var bot = new TelegramBotService(db, new FixedClock(), invoiceProvider: new CancellingInvoiceProvider(cancellation));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bot.ProcessUpdateAsync(
            CallbackUpdate(401, $"pay:{order.Id}:TelegramStars"),
            new Dictionary<string, string>(),
            null,
            cancellation.Token));

        var update = await db.TelegramBotUpdates.AsNoTracking().SingleAsync(x => x.UpdateId == 401);
        Assert.False(update.IsProcessed);
        Assert.Contains("cancel", update.ErrorText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Telegram_Stars_PreCheckout_Should_Reject_Wrong_Currency()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(236, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(237, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(238, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(239, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(240, $"pay:TelegramStars:{order.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);

        var result = await service.ProcessUpdateAsync(PreCheckoutUpdate(241, payment.Id, 490, "USD"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.False(result.Value!.PreCheckoutOk);
        Assert.Contains("currency", result.Value.PreCheckoutError!.ToLowerInvariant());
    }

    [Fact]
    public async Task Telegram_Stars_SuccessfulPayment_With_Wrong_Amount_Should_Not_Activate()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(241, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(242, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(243, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(244, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(245, $"pay:TelegramStars:{order.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);

        var first = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(246, payment.Id, "tg-charge-wrong-amount", amount: 1), new Dictionary<string, string>(), null, CancellationToken.None);
        var duplicate = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(247, payment.Id, "tg-charge-wrong-amount", amount: 1), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(first.IsSuccess, first.Error);
        Assert.True(duplicate.IsSuccess, duplicate.Error);
        Assert.Equal(1, await db.TelegramBotPayments.CountAsync());
        Assert.Equal(0, await db.Subscriptions.CountAsync());
        Assert.Equal(0, await db.AccessCredentials.CountAsync());
        Assert.NotEqual(PaymentStatus.Succeeded, (await db.Payments.SingleAsync()).Status);
        Assert.Contains("amount", (await db.Payments.SingleAsync()).StatusReason.ToLowerInvariant());
        Assert.DoesNotContain("PaymentAttempt", first.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("обратитесь в поддержку", first.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Telegram_Stars_SuccessfulPayment_With_Unsupported_Payload_Should_Be_Saved_For_Reconciliation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(436, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(437, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(438, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(439, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var result = await service.ProcessUpdateAsync(
            SuccessfulPaymentUpdate(440, Guid.NewGuid(), "tg-charge-unsupported-payload", payload: "unsupported:payload"),
            new Dictionary<string, string>(),
            null,
            CancellationToken.None);

        Assert.Contains("ручной проверки", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        var paymentEvent = await db.TelegramBotPayments.SingleAsync();
        Assert.Null(paymentEvent.PaymentAttemptId);
        Assert.Equal("tg-charge-unsupported-payload", paymentEvent.TelegramPaymentChargeId);
        Assert.Equal("unsupported:payload", paymentEvent.InvoicePayload);
    }

    [Fact]
    public async Task Telegram_Stars_SuccessfulPayment_For_Cancelled_Order_Should_Require_Reconciliation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(441, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(442, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(443, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(444, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(445, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync();
        order.Status = OrderStatus.Cancelled;
        await db.SaveChangesAsync();

        var result = await service.ProcessUpdateAsync(
            SuccessfulPaymentUpdate(446, payment.Id, "tg-charge-cancelled-order"),
            new Dictionary<string, string>(),
            null,
            CancellationToken.None);

        Assert.Contains("Оплата Telegram Stars получена", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ручной проверки", result.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("transition", result.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync()).Status);
        Assert.Equal(OrderStatus.Cancelled, (await db.Orders.SingleAsync()).Status);
        Assert.Empty(await db.Subscriptions.ToListAsync());
        Assert.Single(await db.TelegramBotPayments.ToListAsync());
        Assert.Contains("manual reconciliation", (await db.Payments.SingleAsync()).StatusReason, StringComparison.OrdinalIgnoreCase);
    }


    [Fact]
    public async Task Orders_Subscriptions_And_Support_Should_Work_For_Linked_User()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(240, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(241, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(242, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(243, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var orders = await service.ProcessUpdateAsync(Update(244, "/orders"), new Dictionary<string, string>(), null, CancellationToken.None);
        var subscriptions = await service.ProcessUpdateAsync(Update(245, "/subscriptions"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(Update(246, "/support"), new Dictionary<string, string>(), null, CancellationToken.None);
        var support = await service.ProcessUpdateAsync(Update(247, "Нужна помощь с оплатой"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(orders.Value!.ResponseText.Contains("Заказ", StringComparison.OrdinalIgnoreCase));
        Assert.True(subscriptions.Value!.ResponseText.Contains("подписок", StringComparison.OrdinalIgnoreCase));
        Assert.True(support.Value!.ResponseText.Contains("поддержку", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, await db.SupportConversations.CountAsync());
        Assert.True(await db.SupportMessages.AnyAsync(x => x.Text.Contains("Нужна помощь")));
    }

    [Fact]
    public async Task Account_Views_Renewal_And_Existing_Support_Should_Work_On_Sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);
        var now = new FixedClock().UtcNow;

        await service.ProcessUpdateAsync(Update(600, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(601, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(602, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(603, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var user = await db.Users.SingleAsync();
        var node = await db.VpnNodes.SingleAsync();
        var subscription = new Subscription
        {
            UserId = user.Id,
            TariffId = tariff.Id,
            Status = SubscriptionStatus.Active,
            StartAt = now,
            EndAt = now.AddDays(30)
        };
        db.Subscriptions.Add(subscription);
        db.AccessCredentials.AddRange(
            new AccessCredential
            {
                SubscriptionId = subscription.Id,
                ServerId = node.Id,
                ProviderAccessId = "sqlite-old",
                AccessUri = "vless://sqlite-old",
                Status = AccessCredentialStatus.Active,
                IssuedAt = now.AddMinutes(-5)
            },
            new AccessCredential
            {
                SubscriptionId = subscription.Id,
                ServerId = node.Id,
                ProviderAccessId = "sqlite-latest",
                AccessUri = "vless://sqlite-latest",
                Status = AccessCredentialStatus.Active,
                IssuedAt = now
            });
        await db.SaveChangesAsync();

        var orders = await service.ProcessUpdateAsync(Update(604, "/orders"), new Dictionary<string, string>(), null, CancellationToken.None);
        var subscriptions = await service.ProcessUpdateAsync(Update(605, "/subscriptions"), new Dictionary<string, string>(), null, CancellationToken.None);
        var keys = await service.ProcessUpdateAsync(CallbackUpdate(606, "keys"), new Dictionary<string, string>(), null, CancellationToken.None);
        var renewal = await service.ProcessUpdateAsync(CallbackUpdate(607, "renew"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(Update(608, "/support"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(Update(609, "Первое обращение"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(Update(610, "/support"), new Dictionary<string, string>(), null, CancellationToken.None);
        var support = await service.ProcessUpdateAsync(Update(611, "Дополнение к обращению"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Заказ", orders.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(subscription.Id.ToString(), subscriptions.Value!.ResponseText, StringComparison.Ordinal);
        Assert.Contains("vless://sqlite-latest", keys.Value!.ResponseText, StringComparison.Ordinal);
        Assert.DoesNotContain("vless://sqlite-old", keys.Value.ResponseText, StringComparison.Ordinal);
        Assert.Contains(subscription.Id.ToString(), renewal.Value!.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.Contains("поддержку", support.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await db.SupportConversations.ToListAsync());
        Assert.Equal(2, await db.SupportMessages.CountAsync(x => x.Text == "Первое обращение" || x.Text == "Дополнение к обращению"));
    }

    [Fact]
    public async Task Payment_Provider_Callback_Should_Create_Payment_Link_On_Sqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(620, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(621, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(622, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(623, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var result = await service.ProcessUpdateAsync(
            CallbackUpdate(624, $"pay:{order.Id}:{PaymentProvider.YooKassa}"),
            new Dictionary<string, string>(),
            null,
            CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Contains("Платеж создан", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("payment.test", result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.Single(await db.Payments.ToListAsync());
    }

    [Fact]
    public async Task Expired_Pending_Order_Should_Create_New_Order()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(250, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(251, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(252, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(253, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var first = await db.Orders.SingleAsync();
        first.ExpiresAt = new FixedClock().UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        await service.ProcessUpdateAsync(CallbackUpdate(254, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var second = await service.ProcessUpdateAsync(CallbackUpdate(255, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(second.Value!.ResponseText.Contains("Заказ создан", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, await db.Orders.CountAsync());
    }

    [Fact]
    public async Task Access_Command_Should_Show_Config_When_Ready_And_Pending_When_NotReady()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(260, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(261, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        var user = await db.Users.SingleAsync();
        var subscriptionReady = new Subscription { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Status = SubscriptionStatus.Active, StartAt = new FixedClock().UtcNow, EndAt = new FixedClock().UtcNow.AddDays(30) };
        var subscriptionPending = new Subscription { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Status = SubscriptionStatus.Active, StartAt = new FixedClock().UtcNow, EndAt = new FixedClock().UtcNow.AddDays(30) };
        db.Subscriptions.AddRange(subscriptionReady, subscriptionPending);
        db.AccessCredentials.Add(new AccessCredential
        {
            SubscriptionId = subscriptionReady.Id,
            ProviderAccessId = "client-ready",
            ServerId = db.VpnNodes.Single().Id,
            AccessUri = "vless://ready@vpn.test:443",
            QrCodePath = "vless://ready@vpn.test:443",
            ConfigPath = string.Empty,
            Status = AccessCredentialStatus.Active
        });
        await db.SaveChangesAsync();

        var access = await service.ProcessUpdateAsync(Update(262, "/access"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("vless://ready@vpn.test:443", access.Value!.ResponseText);
        Assert.Contains("доступ готовится", access.Value.ResponseText.ToLowerInvariant());
        Assert.DoesNotContain("node.example.com", access.Value.ResponseText.ToLowerInvariant());
    }

    [Theory]
    [InlineData(UserStatus.Active, true)]
    [InlineData(UserStatus.Suspended, false)]
    public async Task Linked_Inactive_User_Should_Not_Read_Vpn_Access(UserStatus status, bool isBlocked)
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(263, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(264, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        var user = await db.Users.SingleAsync();
        var subscription = new Subscription { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Status = SubscriptionStatus.Active, StartAt = new FixedClock().UtcNow, EndAt = new FixedClock().UtcNow.AddDays(30) };
        db.Subscriptions.Add(subscription);
        db.AccessCredentials.Add(new AccessCredential
        {
            SubscriptionId = subscription.Id,
            ProviderAccessId = "inactive-user-access",
            ServerId = db.VpnNodes.Single().Id,
            AccessUri = "vless://must-not-leak@vpn.test:443",
            QrCodePath = "vless://must-not-leak@vpn.test:443",
            ConfigPath = string.Empty,
            Status = AccessCredentialStatus.Active
        });
        user.Status = status;
        user.IsBlocked = isBlocked;
        await db.SaveChangesAsync();

        var access = await service.ProcessUpdateAsync(Update(265, "/access"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(access.IsSuccess, access.Error);
        Assert.Contains("ограничен", access.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("must-not-leak", access.Value.ResponseText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Support_Attachment_Metadata_Should_Be_Saved()
    {
        await using var db = CreateDbContext();
        await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(270, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(271, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(Update(272, "/support"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(DocumentUpdate(273), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        var message = await db.SupportMessages.OrderByDescending(x => x.CreatedAt).FirstAsync(x => x.AttachmentsJson != "[]");
        Assert.Contains("file-123", message.AttachmentsJson);
    }

    [Fact]
    public async Task Telegram_Stars_PreCheckout_Should_Accept_Valid_Payload()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(280, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(281, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(282, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(283, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(284, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);

        var result = await service.ProcessUpdateAsync(PreCheckoutUpdate(285, payment.Id, 490, "XTR"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.True(result.Value!.PreCheckoutOk);
    }

    [Theory]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Expired)]
    public async Task Telegram_Stars_PreCheckout_Should_Reject_NonPayable_Order(OrderStatus status)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var invoiceProvider = new RecordingInvoiceProvider();
        var service = CreateBot(db, invoiceProvider: invoiceProvider);

        await service.ProcessUpdateAsync(Update(402, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(403, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(404, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(405, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(406, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);
        order.Status = status;
        if (status == OrderStatus.Expired)
        {
            order.ExpiresAt = new FixedClock().UtcNow.AddMinutes(-1);
        }
        await db.SaveChangesAsync();

        var result = await service.ProcessUpdateAsync(PreCheckoutUpdate(407 + (int)status, payment.Id, 490, "XTR"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.False(result.Value!.PreCheckoutOk);
        Assert.Contains("no longer payable", result.Value.PreCheckoutError!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PaymentStatus.WaitingConfirmation, (await db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task Telegram_Stars_Duplicate_Callback_Should_Not_Send_Another_Invoice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var invoiceProvider = new RecordingInvoiceProvider(
            "{\"ok\":true,\"result\":{\"secretToken\":\"telegram-invoice-raw-private-token\"}}");
        var service = CreateBot(db, invoiceProvider: invoiceProvider);

        await service.ProcessUpdateAsync(Update(417, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(418, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(419, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(420, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var first = await service.ProcessUpdateAsync(CallbackUpdate(421, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var duplicate = await service.ProcessUpdateAsync(CallbackUpdate(422, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("invoice отправлен", first.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("уже отправлен", duplicate.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, invoiceProvider.CreateCalls);
        var payment = Assert.Single(await db.Payments.ToListAsync());
        Assert.DoesNotContain("telegram-invoice-raw-private-token", payment.RawResponse, StringComparison.Ordinal);
        Assert.Contains("REDACTED", payment.RawResponse, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Telegram_Stars_Ambiguous_Invoice_Failure_Should_Not_Retry_Automatically()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var invoiceProvider = new AmbiguousFailureInvoiceProvider();
        var service = CreateBot(db, invoiceProvider: invoiceProvider);

        await service.ProcessUpdateAsync(Update(430, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(431, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(432, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(433, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var first = await service.ProcessUpdateAsync(CallbackUpdate(434, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var retry = await service.ProcessUpdateAsync(CallbackUpdate(435, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Не повторяйте", first.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("transport outcome unknown", first.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("уже отправлен", retry.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, invoiceProvider.CreateCalls);
        var payment = await db.Payments.SingleAsync();
        Assert.Equal(PaymentStatus.WaitingConfirmation, payment.Status);
        Assert.Contains("outcome could not be confirmed", payment.StatusReason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("telegram-invoice-private-token", payment.StatusReason, StringComparison.Ordinal);
        Assert.Contains("REDACTED", payment.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Telegram_Stars_Callback_After_Success_Should_Not_Create_Another_Invoice()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var invoiceProvider = new RecordingInvoiceProvider();
        var service = CreateBot(db, invoiceProvider: invoiceProvider);

        await service.ProcessUpdateAsync(Update(423, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(424, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(425, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(426, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(427, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync();
        await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(428, payment.Id, "tg-charge-before-duplicate-callback"), new Dictionary<string, string>(), null, CancellationToken.None);

        var duplicate = await service.ProcessUpdateAsync(CallbackUpdate(429, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("уже оплачен", duplicate.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, invoiceProvider.CreateCalls);
        Assert.Single(await db.Payments.ToListAsync());
        Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task Telegram_Stars_PreCheckout_Should_Reject_Inactive_User()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(286, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(287, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(288, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(289, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(290, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);
        var user = await db.Users.SingleAsync();
        user.IsBlocked = true;
        await db.SaveChangesAsync();

        var result = await service.ProcessUpdateAsync(PreCheckoutUpdate(291, payment.Id, 490, "XTR"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.False(result.Value!.PreCheckoutOk);
        Assert.Contains("disabled", result.Value.PreCheckoutError!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Telegram_Stars_SuccessfulPayment_Should_Still_Settle_After_User_Deactivation()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(292, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(293, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(294, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(295, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(296, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);
        var payment = await db.Payments.SingleAsync(x => x.Provider == PaymentProvider.TelegramStars);
        var user = await db.Users.SingleAsync();
        user.Status = UserStatus.Suspended;
        await db.SaveChangesAsync();

        var result = await service.ProcessUpdateAsync(SuccessfulPaymentUpdate(297, payment.Id, "tg-charge-after-deactivation"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync()).Status);
        Assert.Single(await db.Subscriptions.ToListAsync());
        Assert.Single(await db.AccessCredentials.ToListAsync());
    }


    [Fact]
    public async Task Payment_Provider_Keyboard_Should_Show_Only_Enabled_Configured_Bot_Providers()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(290, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(291, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(292, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(293, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var markup = result.Value!.ReplyMarkupJson!;
        Assert.Contains(nameof(PaymentProvider.YooKassa), markup, StringComparison.Ordinal);
        Assert.Contains(nameof(PaymentProvider.RoboKassa), markup, StringComparison.Ordinal);
        Assert.Contains(nameof(PaymentProvider.YooMoney), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.TelegramStars), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.TBankAcquiring), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.Prodamus), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.Stripe), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.PayPal), markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Payment_Provider_Keyboard_Should_Not_Show_Disabled_Provider()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var disabled = await db.PaymentProviderAccounts.SingleAsync(x => x.Provider == PaymentProvider.RoboKassa);
        disabled.IsEnabled = false;
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(300, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(301, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(302, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(303, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var markup = result.Value!.ReplyMarkupJson!;
        Assert.Contains(nameof(PaymentProvider.YooKassa), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.RoboKassa), markup, StringComparison.Ordinal);
        Assert.Contains(nameof(PaymentProvider.YooMoney), markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Payment_Provider_Keyboard_Should_Not_Show_Disabled_Mode_Provider()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var disabled = await db.PaymentProviderAccounts.SingleAsync(x => x.Provider == PaymentProvider.YooMoney);
        disabled.Mode = PaymentProviderMode.Disabled;
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(310, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(311, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(312, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(313, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var markup = result.Value!.ReplyMarkupJson!;
        Assert.Contains(nameof(PaymentProvider.YooKassa), markup, StringComparison.Ordinal);
        Assert.Contains(nameof(PaymentProvider.RoboKassa), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.YooMoney), markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Payment_Provider_Keyboard_Should_Not_Show_Provider_Without_Required_Settings()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var unconfigured = await db.PaymentProviderAccounts.SingleAsync(x => x.Provider == PaymentProvider.YooMoney);
        unconfigured.ShopId = string.Empty;
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(314, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(315, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(316, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(317, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var markup = result.Value!.ReplyMarkupJson!;
        Assert.Contains(nameof(PaymentProvider.YooKassa), markup, StringComparison.Ordinal);
        Assert.Contains(nameof(PaymentProvider.RoboKassa), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.YooMoney), markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Payment_Callback_For_Disabled_Provider_Should_Fail_Closed_And_Not_Create_Attempt()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var disabled = await db.PaymentProviderAccounts.SingleAsync(x => x.Provider == PaymentProvider.YooKassa);
        disabled.IsEnabled = false;
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(320, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(321, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(322, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(323, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var result = await service.ProcessUpdateAsync(CallbackUpdate(324, $"pay:{order.Id}:YooKassa"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("отключен", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.Payments.CountAsync());
        Assert.DoesNotContain(nameof(PaymentProvider.YooKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Payment_Provider_Keyboard_Should_Show_Empty_State_When_No_Configured_Providers_Are_Available()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        db.PaymentProviderAccounts.RemoveRange(db.PaymentProviderAccounts);
        db.PaymentProviderAccounts.Add(new PaymentProviderAccount
        {
            Id = Guid.NewGuid(),
            Provider = PaymentProvider.TBankAcquiring,
            Mode = PaymentProviderMode.Sandbox,
            Name = "TBank sandbox",
            PublicName = "TBank sandbox",
            IsEnabled = true,
            ShopId = string.Empty,
            ApiBaseUrl = "https://payment.test",
            ReturnUrl = "https://cabinet.test/payments"
        });
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(330, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(331, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(332, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(333, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        var markup = result.Value!.ReplyMarkupJson!;
        Assert.Contains("Платежные методы временно недоступны", markup, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(nameof(PaymentProvider.YooKassa), markup, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.TBankAcquiring), markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Main_Menu_Should_Expose_Mvp_Items()
    {
        await using var db = CreateDbContext();
        await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        var menu = service.MainMenuText();

        Assert.Contains("Купить VPN", menu);
        Assert.Contains("Мои подписки", menu);
        Assert.Contains("Мои ключи", menu);
        Assert.Contains("Продлить доступ", menu);
        Assert.Contains("Инструкция", menu);
        Assert.Contains("Поддержка", menu);
        Assert.Contains("Профиль", menu);
        Assert.Contains("VPN на мой VPS", menu);
    }

    [Fact]
    public async Task Tariff_List_Should_Hide_Disabled_Tariffs()
    {
        await using var db = CreateDbContext();
        await SeedCatalogAndProvidersAsync(db);
        db.Tariffs.Add(new Tariff { Id = Guid.NewGuid(), Name = "Disabled tariff", Slug = "disabled", Description = "hidden", DurationDays = 10, Price = 1m, Currency = "RUB", MaxDevices = 1, IsActive = false });
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        var result = await service.ProcessUpdateAsync(CallbackUpdate(340, "tariffs"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Contains("Monthly", result.Value!.ResponseText);
        Assert.DoesNotContain("Disabled tariff", result.Value.ResponseText);
        Assert.DoesNotContain("Disabled tariff", result.Value.ReplyMarkupJson ?? string.Empty);
    }

    [Fact]
    public async Task Payment_Callback_For_Unknown_Provider_Should_Fail_Closed_And_Not_Create_Attempt()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(350, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(351, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(352, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(353, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var result = await service.ProcessUpdateAsync(CallbackUpdate(354, $"pay:{order.Id}:UnknownProvider"), new Dictionary<string, string>(), null, CancellationToken.None);
        var numericResult = await service.ProcessUpdateAsync(CallbackUpdate(355, $"pay:{order.Id}:999"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Некорректный", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Некорректный", numericResult.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await db.Payments.CountAsync());
    }

    [Fact]
    public async Task Duplicate_Payment_Callback_Should_ReUse_Pending_Attempt()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(360, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(361, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(362, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(363, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var first = await service.ProcessUpdateAsync(CallbackUpdate(364, $"pay:{order.Id}:YooKassa"), new Dictionary<string, string>(), null, CancellationToken.None);
        var second = await service.ProcessUpdateAsync(CallbackUpdate(365, $"pay:{order.Id}:YooKassa"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.True(first.IsSuccess, first.Error);
        Assert.True(second.IsSuccess, second.Error);
        Assert.Equal(1, await db.Payments.CountAsync(x => x.Provider == PaymentProvider.YooKassa));
    }

    [Fact]
    public async Task Payment_Provider_Keyboard_Should_Keep_Only_Locked_Provider_After_First_Attempt()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(366, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(367, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(368, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(369, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        await service.ProcessUpdateAsync(CallbackUpdate(370, $"pay:{order.Id}:RoboKassa"), new Dictionary<string, string>(), null, CancellationToken.None);

        var result = await service.ProcessUpdateAsync(CallbackUpdate(371, $"pay:{order.Id}:YooKassa"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("закреплён", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(PaymentProvider.RoboKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.YooKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.YooMoney), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.Equal(PaymentProvider.RoboKassa, (await db.Orders.SingleAsync()).PaymentProvider);
    }

    [Fact]
    public async Task Failed_Payment_Init_Should_Offer_Retry_Only_With_Locked_Provider()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateSqliteDbContext(connection);
        await db.Database.EnsureCreatedAsync();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db, new IPaymentProvider[]
        {
            new ThrowingPaymentProvider(PaymentProvider.YooKassa),
            new FakePaymentProvider(PaymentProvider.RoboKassa),
            new FakePaymentProvider(PaymentProvider.YooMoney)
        });

        await service.ProcessUpdateAsync(Update(372, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(373, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(374, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(375, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var result = await service.ProcessUpdateAsync(CallbackUpdate(376, $"pay:{order.Id}:YooKassa"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Не удалось создать платёж", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider unavailable", result.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(PaymentProvider.YooKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.RoboKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.YooMoney), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.Equal(1, await db.Payments.CountAsync(x => x.Provider == PaymentProvider.YooKassa));
    }

    [Fact]
    public async Task Telegram_Stars_Invoice_Failure_Should_Not_Expose_Internal_Payload_Or_Configuration()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(377, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(378, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(379, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(380, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();

        var result = await service.ProcessUpdateAsync(CallbackUpdate(381, $"pay:{order.Id}:TelegramStars"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Не удалось отправить счёт", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payload", result.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BotToken", result.Value.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(PaymentProvider.TelegramStars), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.YooKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.RoboKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Expired_Order_Payment_Failure_Should_Not_Offer_Provider_Buttons()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(382, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(383, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(384, $"buy:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(385, $"confirm_order:{tariff.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);
        var order = await db.Orders.SingleAsync();
        order.ExpiresAt = new FixedClock().UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var result = await service.ProcessUpdateAsync(CallbackUpdate(386, $"pay:{order.Id}:YooKassa"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Не удалось создать платёж", result.Value!.ResponseText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Платежные методы временно недоступны", result.Value.ReplyMarkupJson!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(nameof(PaymentProvider.YooKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(PaymentProvider.RoboKassa), result.Value.ReplyMarkupJson!, StringComparison.Ordinal);
        Assert.Equal(OrderStatus.Expired, (await db.Orders.SingleAsync()).Status);
        Assert.Empty(await db.Payments.ToListAsync());
    }

    [Fact]
    public async Task Renewal_Flow_Should_Create_Renewal_Order_And_Respect_Provider_Filtering()
    {
        await using var db = CreateDbContext();
        var tariff = await SeedCatalogAndProvidersAsync(db);
        var disabled = await db.PaymentProviderAccounts.SingleAsync(x => x.Provider == PaymentProvider.RoboKassa);
        disabled.IsEnabled = false;
        await db.SaveChangesAsync();
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(370, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(371, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        var user = await db.Users.SingleAsync();
        var subscription = new Subscription { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Status = SubscriptionStatus.Active, StartAt = new FixedClock().UtcNow, EndAt = new FixedClock().UtcNow.AddDays(30) };
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();

        var list = await service.ProcessUpdateAsync(CallbackUpdate(372, "renew"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(373, $"renew:{subscription.Id}"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Выберите подписку", list.Value!.ResponseText);
        Assert.Contains("Заказ на продление", result.Value!.ResponseText);
        Assert.Contains(nameof(PaymentProvider.YooKassa), result.Value.ReplyMarkupJson!);
        Assert.DoesNotContain(nameof(PaymentProvider.RoboKassa), result.Value.ReplyMarkupJson!);
        var order = await db.Orders.SingleAsync();
        Assert.Equal(OrderType.Renewal, order.Type);
        Assert.Equal(subscription.Id, OrderService.GetRenewalSubscriptionId(order));
    }

    [Fact]
    public async Task My_Keys_Should_Show_Empty_State_When_No_Access()
    {
        await using var db = CreateDbContext();
        await SeedCatalogAndProvidersAsync(db);
        var service = CreateBot(db);

        await service.ProcessUpdateAsync(Update(380, "/start"), new Dictionary<string, string>(), null, CancellationToken.None);
        await service.ProcessUpdateAsync(CallbackUpdate(381, "register_tg"), new Dictionary<string, string>(), null, CancellationToken.None);
        var result = await service.ProcessUpdateAsync(CallbackUpdate(382, "keys"), new Dictionary<string, string>(), null, CancellationToken.None);

        Assert.Contains("Активных подписок пока нет", result.Value!.ResponseText);
    }

    private static TelegramBotService CreateBot(
        ApplicationDbContext db,
        IReadOnlyCollection<IPaymentProvider>? paymentProviders = null,
        ITelegramInvoiceProvider? invoiceProvider = null,
        TelegramBotRuntimeSettingsService? runtimeSettings = null,
        TelegramStarsPricing? starsPricing = null)
    {
        var clock = new FixedClock();
        var orderService = new OrderService(db, clock);
        var providerAccounts = new PaymentProviderAccountService(db, new TestSecretProtector(), clock);
        var providers = paymentProviders ?? new IPaymentProvider[]
        {
            new FakePaymentProvider(PaymentProvider.YooKassa),
            new FakePaymentProvider(PaymentProvider.RoboKassa),
            new FakePaymentProvider(PaymentProvider.YooMoney)
        };
        var paymentFactory = new PaymentProviderFactory(providers);
        var subscriptionService = new SubscriptionService(db, clock, new NodeAllocationService(db), new TestVpnProviderFactory());
        var orchestrator = new PaymentOrchestrator(db, paymentFactory, Array.Empty<IPaymentWebhookVerifier>(), providerAccounts, subscriptionService, clock);
        return new TelegramBotService(db, clock, orderService, orchestrator, subscriptionService, invoiceProvider,
            runtimeSettings: runtimeSettings, starsPricing: starsPricing);
    }

    private static ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    private static ApplicationDbContext CreateSqliteDbContext(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        return new ApplicationDbContext(options);
    }

    private static ApplicationDbContext CreateSqliteDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connectionString)
            .Options;
        return new ApplicationDbContext(options);
    }

    private static async Task<(Order Order, RecordingInvoiceProvider Provider)> SeedTelegramInvoiceUpdateAsync(
        ApplicationDbContext db,
        long updateId,
        string errorText,
        TimeSpan age)
    {
        var tariff = await SeedCatalogAndProvidersAsync(db);
        await EnableTelegramStarsAsync(db);
        var now = new FixedClock().UtcNow;
        var user = new User { Id = Guid.NewGuid(), Email = $"telegram-lease-{updateId}@example.test", DisplayName = "Telegram lease", PasswordHash = "hash", ReferralCode = $"tg-{Guid.NewGuid():N}", Status = UserStatus.Active };
        db.Users.Add(user);
        db.TelegramAccounts.Add(new TelegramAccount { TelegramUserId = 777777, UserId = user.Id, Username = "ivan", FirstName = "Ivan", LinkedAt = now });
        var order = new Order { Id = Guid.NewGuid(), UserId = user.Id, TariffId = tariff.Id, Type = OrderType.NewSubscription, Channel = ChannelType.Telegram, PaymentProvider = PaymentProvider.TelegramStars, Status = OrderStatus.PendingPayment, Amount = 490m, Currency = "XTR", ExpiresAt = now.AddMinutes(15) };
        db.Orders.Add(order);
        db.TelegramBotUpdates.Add(new TelegramBotUpdate
        {
            UpdateId = updateId,
            TelegramUserId = 777777,
            UpdateType = "callback_query",
            RawPayload = "{}",
            PayloadSha256 = "existing",
            IsProcessed = false,
            ErrorText = errorText,
            CreatedAt = now.Subtract(age),
            UpdatedAt = now.Subtract(age)
        });
        await db.SaveChangesAsync();
        return (order, new RecordingInvoiceProvider());
    }

    private static async Task<Tariff> SeedCatalogAndProvidersAsync(ApplicationDbContext db)
    {
        var tariff = new Tariff { Id = Guid.NewGuid(), Name = "Monthly", Slug = "monthly", Description = "VPN monthly", DurationDays = 30, Price = 490m, Currency = "RUB", MaxDevices = 3, IsActive = true };
        var node = new VpnNode { Id = Guid.NewGuid(), Name = "node", Host = "127.0.0.1", IpAddress = "127.0.0.1", Provider = "x3ui", Region = "test", Country = "RU", Datacenter = "local", Status = NodeStatus.Ready, HealthStatus = HealthStatus.Healthy, Capacity = 100, IsAvailableForNewUsers = true };
        db.Tariffs.Add(tariff);
        db.VpnNodes.Add(node);
        foreach (var provider in new[] { PaymentProvider.YooKassa, PaymentProvider.RoboKassa, PaymentProvider.YooMoney })
        {
            db.PaymentProviderAccounts.Add(new PaymentProviderAccount
            {
                Id = Guid.NewGuid(),
                Provider = provider,
                Mode = PaymentProviderMode.Sandbox,
                Name = provider.ToString(),
                PublicName = provider.ToString(),
                IsEnabled = true,
                IsDefault = true,
                ShopId = $"shop-{provider}",
                ApiBaseUrl = "https://payment.test",
                ReturnUrl = "https://cabinet.test/payments",
                SecretKeyProtected = string.Empty,
                WebhookSecretProtected = string.Empty
            });
        }
        await db.SaveChangesAsync();
        return tariff;
    }

    private static async Task EnableTelegramStarsAsync(ApplicationDbContext db)
    {
        db.PaymentProviderAccounts.Add(new PaymentProviderAccount
        {
            Id = Guid.NewGuid(),
            Provider = PaymentProvider.TelegramStars,
            Mode = PaymentProviderMode.Production,
            Name = "Telegram Stars",
            PublicName = "Telegram Stars",
            IsEnabled = true,
            IsDefault = false,
            ShopId = "telegram-stars",
            ApiBaseUrl = "https://api.telegram.org",
            ReturnUrl = "https://cabinet.test/payments",
            SecretKeyProtected = string.Empty,
            WebhookSecretProtected = string.Empty,
            ExtraSettingsJson = """{"status":"invoice-flow"}"""
        });
        await db.SaveChangesAsync();
    }

    private static string Update(long updateId, string text)
        => $$"""
        {
          "update_id": {{updateId}},
          "message": {
            "message_id": {{updateId + 1000}},
            "from": { "id": 777777, "is_bot": false, "first_name": "Ivan", "username": "ivan", "language_code": "ru" },
            "chat": { "id": 777777, "type": "private" },
            "date": 1777466400,
            "text": "{{text}}"
          }
        }
        """;

    private static string CallbackUpdate(long updateId, string data)
        => $$"""
        {
          "update_id": {{updateId}},
          "callback_query": {
            "id": "cb-{{updateId}}",
            "from": { "id": 777777, "is_bot": false, "first_name": "Ivan", "username": "ivan", "language_code": "ru" },
            "message": { "message_id": {{updateId + 1000}}, "chat": { "id": 777777, "type": "private" } },
            "data": "{{data}}"
          }
        }
        """;

    private static string SuccessfulPaymentUpdate(
        long updateId,
        Guid paymentId,
        string telegramChargeId,
        long amount = 490,
        string currency = "XTR",
        string? payload = null)
        => $$"""
        {
          "update_id": {{updateId}},
          "message": {
            "message_id": {{updateId + 1000}},
            "from": { "id": 777777, "is_bot": false, "first_name": "Ivan", "username": "ivan", "language_code": "ru" },
            "chat": { "id": 777777, "type": "private" },
            "date": 1777466400,
            "successful_payment": {
              "currency": "{{currency}}",
              "total_amount": {{amount}},
              "invoice_payload": "{{payload ?? $"tgstars:{paymentId:N}"}}",
              "telegram_payment_charge_id": "{{telegramChargeId}}",
              "provider_payment_charge_id": "provider-charge-1"
            }
          }
        }
        """;

    private static string PreCheckoutUpdate(long updateId, Guid paymentId, long amount, string currency)
        => $$"""
        {
          "update_id": {{updateId}},
          "pre_checkout_query": {
            "id": "pre-{{updateId}}",
            "from": { "id": 777777, "is_bot": false, "first_name": "Ivan", "username": "ivan", "language_code": "ru" },
            "currency": "{{currency}}",
            "total_amount": {{amount}},
            "invoice_payload": "tgstars:{{paymentId:N}}"
          }
        }
        """;

    private static string DocumentUpdate(long updateId)
        => $$"""
        {
          "update_id": {{updateId}},
          "message": {
            "message_id": {{updateId + 1000}},
            "from": { "id": 777777, "is_bot": false, "first_name": "Ivan", "username": "ivan", "language_code": "ru" },
            "chat": { "id": 777777, "type": "private" },
            "date": 1777466400,
            "caption": "логи подключения",
            "document": {
              "file_id": "file-123",
              "file_unique_id": "unique-123",
              "file_name": "client-log.txt",
              "mime_type": "text/plain",
              "file_size": 42
            }
          }
        }
        """;

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 4, 30, 10, 0, 0, TimeSpan.Zero);
    }

    private sealed class TestSecretProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string protectedValue) => protectedValue;
        public string Mask(string? value, int visibleTail = 4) => string.IsNullOrEmpty(value) ? string.Empty : new string('*', Math.Max(0, value.Length - visibleTail)) + value[^Math.Min(visibleTail, value.Length)..];
    }

    private sealed class RecordingInvoiceProvider(string? rawResponse = null) : ITelegramInvoiceProvider
    {
        public int CreateCalls { get; private set; }

        public Task<TelegramInvoiceResult> CreateInvoiceAsync(TelegramInvoiceRequest request, CancellationToken cancellationToken)
        {
            CreateCalls++;
            return Task.FromResult(new TelegramInvoiceResult(request.Payload, rawResponse ?? "{\"ok\":true}",
                request.ReturnLink ? "https://t.me/$mini-app-invoice" : null));
        }

        public Task AnswerPreCheckoutQueryAsync(string preCheckoutQueryId, bool ok, string? errorMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendMessageAsync(long chatId, string text, string? replyMarkupJson, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class AmbiguousFailureInvoiceProvider : ITelegramInvoiceProvider
    {
        public int CreateCalls { get; private set; }

        public Task<TelegramInvoiceResult> CreateInvoiceAsync(TelegramInvoiceRequest request, CancellationToken cancellationToken)
        {
            CreateCalls++;
            throw new HttpRequestException("transport outcome unknown token=telegram-invoice-private-token");
        }

        public Task AnswerPreCheckoutQueryAsync(string preCheckoutQueryId, bool ok, string? errorMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendMessageAsync(long chatId, string text, string? replyMarkupJson, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class BlockingInvoiceProvider : ITelegramInvoiceProvider
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _createCalls;
        public TaskCompletionSource FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CreateCalls => Volatile.Read(ref _createCalls);

        public async Task<TelegramInvoiceResult> CreateInvoiceAsync(TelegramInvoiceRequest request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _createCalls);
            FirstCallStarted.TrySetResult();
            if (call > 1)
            {
                SecondCallStarted.TrySetResult();
            }

            await _release.Task.WaitAsync(cancellationToken);
            return new TelegramInvoiceResult(request.Payload, "{}");
        }

        public void Release() => _release.TrySetResult();

        public Task AnswerPreCheckoutQueryAsync(string preCheckoutQueryId, bool ok, string? errorMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendMessageAsync(long chatId, string text, string? replyMarkupJson, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CancellingInvoiceProvider(CancellationTokenSource cancellation) : ITelegramInvoiceProvider
    {
        public Task<TelegramInvoiceResult> CreateInvoiceAsync(TelegramInvoiceRequest request, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        }

        public Task AnswerPreCheckoutQueryAsync(string preCheckoutQueryId, bool ok, string? errorMessage, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendMessageAsync(long chatId, string text, string? replyMarkupJson, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakePaymentProvider : IPaymentProvider
    {
        public FakePaymentProvider(PaymentProvider provider) => Provider = provider;
        public PaymentProvider Provider { get; }

        public Task<PaymentInitResult> CreatePaymentAsync(PaymentCreateRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new PaymentInitResult($"{Provider.ToString().ToLowerInvariant()}_{Guid.NewGuid():N}", $"https://payment.test/{Provider}/{request.Order.Id:N}", "{}"));

        public Task<PaymentWebhookParseResult> ParseWebhookAsync(string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
            => Task.FromResult(new PaymentWebhookParseResult(string.Empty, string.Empty, string.Empty, PaymentStatus.Unknown, rawBody, false));

        public Task<PaymentStatusResult> GetStatusAsync(PaymentAttempt payment, PaymentProviderAccount account, CancellationToken cancellationToken)
            => Task.FromResult(new PaymentStatusResult(payment.ProviderPaymentId, payment.Status, "{}"));

        public Task<PaymentRefundResult> RefundAsync(PaymentAttempt payment, PaymentProviderAccount account, decimal amount, string reason, CancellationToken cancellationToken)
            => Task.FromResult(new PaymentRefundResult($"refund_{payment.Id:N}", RefundStatus.Pending, "{}"));
    }

    private sealed class ThrowingPaymentProvider(PaymentProvider provider) : IPaymentProvider
    {
        public PaymentProvider Provider { get; } = provider;

        public Task<PaymentInitResult> CreatePaymentAsync(PaymentCreateRequest request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("provider unavailable");

        public Task<PaymentWebhookParseResult> ParseWebhookAsync(string rawBody, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<PaymentStatusResult> GetStatusAsync(PaymentAttempt payment, PaymentProviderAccount account, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<PaymentRefundResult> RefundAsync(PaymentAttempt payment, PaymentProviderAccount account, decimal amount, string reason, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class TestVpnProviderFactory : IVpnProviderFactory
    {
        private readonly IVpnProvider _provider = new TestVpnProvider();
        public IVpnProvider Get(string providerName) => _provider;
    }

    private sealed class TestVpnProvider : IVpnProvider
    {
        public string Name => "x3ui";
        public Task<VpnProvisionResult> CreateAccessAsync(VpnProvisionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new VpnProvisionResult($"client-{request.SubscriptionId:N}", "vless://test@vpn.test:443", "vless://test@vpn.test:443", string.Empty));
        public Task<VpnProvisionResult> UpdateAccessAsync(VpnProvisionRequest request, CancellationToken cancellationToken) => CreateAccessAsync(request, cancellationToken);
        public Task DisableAccessAsync(string providerAccessId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAccessAsync(string providerAccessId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<VpnUsageSnapshot> GetUsageAsync(string providerAccessId, CancellationToken cancellationToken) => Task.FromResult(new VpnUsageSnapshot(providerAccessId, 0, 0, DateTimeOffset.UtcNow));
        public Task<HealthStatus> GetNodeHealthAsync(VpnNode node, CancellationToken cancellationToken) => Task.FromResult(HealthStatus.Healthy);
    }
}
