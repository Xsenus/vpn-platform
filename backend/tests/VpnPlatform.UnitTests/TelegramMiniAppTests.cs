using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VpnPlatform.Api.Contracts;
using VpnPlatform.Api.Controllers.Auth;
using VpnPlatform.Application.Abstractions;
using VpnPlatform.Application.Common;
using VpnPlatform.Application.Services;
using VpnPlatform.Domain.Entities;
using VpnPlatform.Domain.Enums;
using VpnPlatform.Infrastructure.Auth;
using VpnPlatform.Infrastructure.Persistence;
using VpnPlatform.Infrastructure.Security;
using VpnPlatform.Infrastructure.Services;
using Xunit;

namespace VpnPlatform.UnitTests;

public sealed class TelegramMiniAppTests
{
    private const string BotToken = "123456:telegram-mini-app-test";
    private const string AppUrl = "https://cabinet.example.test/telegram";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Launch_requires_fresh_signed_identity_with_unique_fields()
    {
        var launch = Sign(12345, Now);
        var identity = Assert.IsType<TelegramMiniAppIdentity>(TelegramMiniAppLaunch.Verify(launch, BotToken, Now));
        Assert.Equal(12345, identity.Id);
        Assert.Equal("Иван + тест", identity.FirstName);
        Assert.Null(TelegramMiniAppLaunch.Verify(launch.Replace("12345", "12346", StringComparison.Ordinal), BotToken, Now));
        Assert.Null(TelegramMiniAppLaunch.Verify(launch, "other-bot", Now));
        Assert.Null(TelegramMiniAppLaunch.Verify(launch + "&auth_date=1", BotToken, Now));
        Assert.Null(TelegramMiniAppLaunch.Verify(Sign(12345, Now.AddMinutes(-6)), BotToken, Now));
        Assert.Null(TelegramMiniAppLaunch.Verify(Sign(12345, Now.AddMinutes(1)), BotToken, Now));
        Assert.Null(TelegramMiniAppLaunch.Verify(Sign(12345, Now, isBot: true), BotToken, Now));
    }

    [Fact]
    public async Task Login_reuses_the_same_bot_account_and_unlink_invalidates_session_on_sqlite()
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = new TelegramMiniAppLoginRequest(Sign(12345, Now));
        var rejectedWebRegistration = await fixture.Auth.Register(new RegisterRequest("tg_12345@telegram.local", "TestPassword123!", "Collision"), default);
        Assert.IsType<BadRequestObjectResult>(rejectedWebRegistration);

        var first = await fixture.Auth.LoginTelegramMiniApp(request, fixture.Settings, fixture.Bot, default);
        var second = await fixture.Auth.LoginTelegramMiniApp(request, fixture.Settings, fixture.Bot, default);
        var response = Assert.IsType<AuthResponse>(Assert.IsType<OkObjectResult>(first).Value);
        Assert.IsType<OkObjectResult>(second);
        Assert.Equal("Иван + тест", response.DisplayName);
        Assert.Equal("no-store", fixture.Auth.Response.Headers.CacheControl.ToString());
        var user = await fixture.Db.Users.SingleAsync();
        Assert.Equal(AuthSource.Telegram, user.AuthSource);
        Assert.Equal(user.Id, (await fixture.Db.TelegramAccounts.SingleAsync()).UserId);
        Assert.Equal(2, await fixture.Db.UserRefreshTokens.CountAsync());

        await fixture.Bot.UnlinkAsync(user.Id);
        Assert.IsType<UnauthorizedObjectResult>(await fixture.Auth.Refresh(new RefreshTokenRequest(response.RefreshToken), default));
        Assert.IsType<UnauthorizedObjectResult>(await fixture.Auth.LoginTelegramMiniApp(request, fixture.Settings, fixture.Bot, default));
    }

    [Fact]
    public async Task Telegram_profile_can_add_web_sign_in_without_creating_another_user()
    {
        await using var fixture = await Fixture.CreateAsync();
        var request = new TelegramMiniAppLoginRequest(Sign(12345, Now));
        var first = await fixture.Auth.LoginTelegramMiniApp(request, fixture.Settings, fixture.Bot, default);
        var initial = Assert.IsType<AuthResponse>(Assert.IsType<OkObjectResult>(first).Value);
        var userId = (await fixture.Db.Users.SingleAsync()).Id;
        fixture.Auth.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));

        var credentials = new LoginRequest("telegram-user@example.test", "TestPassword123!");
        Assert.IsType<OkObjectResult>(await fixture.Auth.SetTelegramWebCredentials(credentials, default));
        Assert.IsType<ConflictObjectResult>(await fixture.Auth.SetTelegramWebCredentials(credentials, default));
        Assert.IsType<UnauthorizedObjectResult>(await fixture.Auth.Refresh(new RefreshTokenRequest(initial.RefreshToken), default));
        Assert.IsType<OkObjectResult>(await fixture.Auth.Login(credentials, default));
        Assert.IsType<OkObjectResult>(await fixture.Auth.LoginTelegramMiniApp(request, fixture.Settings, fixture.Bot, default));
        Assert.Equal(userId, (await fixture.Db.Users.SingleAsync()).Id);
        Assert.Equal(userId, (await fixture.Db.TelegramAccounts.SingleAsync()).UserId);
    }

    [Fact]
    public async Task Mini_App_does_not_issue_sessions_to_privileged_or_blocked_accounts()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = new User { Email = "admin@example.test", DisplayName = "Admin", RolesCsv = UserRoles.Admin, Status = UserStatus.Active, ReferralCode = "ADMIN" };
        var blocked = new User { Email = "blocked@example.test", DisplayName = "Blocked", Status = UserStatus.Active, IsBlocked = true, ReferralCode = "BLOCKED" };
        fixture.Db.Users.AddRange(admin, blocked);
        fixture.Db.TelegramAccounts.AddRange(new TelegramAccount { TelegramUserId = 12345, UserId = admin.Id }, new TelegramAccount { TelegramUserId = 12346, UserId = blocked.Id });
        await fixture.Db.SaveChangesAsync();

        foreach (var id in new[] { 12345, 12346 })
        {
            Assert.IsType<UnauthorizedObjectResult>(await fixture.Auth.LoginTelegramMiniApp(new TelegramMiniAppLoginRequest(Sign(id, Now)), fixture.Settings, fixture.Bot, default));
        }
        Assert.Empty(await fixture.Db.UserRefreshTokens.ToListAsync());
    }

    [Fact]
    public async Task Bot_launch_button_is_added_only_in_private_chat()
    {
        await using var fixture = await Fixture.CreateAsync();
        var privateUpdate = """{"update_id":10,"message":{"message_id":1,"from":{"id":12345,"first_name":"Test"},"chat":{"id":12345,"type":"private"},"text":"/start"}}""";
        var groupUpdate = """{"update_id":11,"message":{"message_id":2,"from":{"id":12345,"first_name":"Test"},"chat":{"id":-10001,"type":"supergroup"},"text":"/start"}}""";
        var headers = new Dictionary<string, string>();
        var direct = await fixture.Bot.ProcessUpdateAsync(privateUpdate, headers, null);
        var group = await fixture.Bot.ProcessUpdateAsync(groupUpdate, headers, null);
        Assert.Contains(AppUrl, direct.Value!.ReplyMarkupJson);
        Assert.DoesNotContain(AppUrl, group.Value?.ReplyMarkupJson ?? string.Empty);
    }

    private static string Sign(long id, DateTimeOffset date, bool isBot = false)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = date.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["query_id"] = "abc/123=",
            ["user"] = JsonSerializer.Serialize(new { id, first_name = "Иван + тест", language_code = "ru", is_bot = isBot })
        };
        var key = HMACSHA256.HashData("WebAppData"u8, Encoding.UTF8.GetBytes(BotToken));
        var signed = string.Join('\n', fields.Select(field => $"{field.Key}={field.Value}"));
        fields["hash"] = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(signed)));
        return string.Join('&', fields.Reverse().Select(field => $"{field.Key}={WebUtility.UrlEncode(field.Value)}"));
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    private sealed class Fixture(SqliteConnection connection, ApplicationDbContext db, AuthController auth, TelegramBotRuntimeSettingsService settings, TelegramBotService bot) : IAsyncDisposable
    {
        public ApplicationDbContext Db { get; } = db;
        public AuthController Auth { get; } = auth;
        public TelegramBotRuntimeSettingsService Settings { get; } = settings;
        public TelegramBotService Bot { get; } = bot;

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Issuer"] = "vpn-platform-test",
                ["Jwt:Audience"] = "vpn-platform-test",
                ["Jwt:SigningKey"] = "unit-test-jwt-signing-key-0000000000000000000000",
                ["Security:SecretEncryptionKey"] = "unit-test-secret-encryption-key-000000000000000000",
                ["TelegramBot:Enabled"] = "true",
                ["TelegramBot:BotToken"] = BotToken,
                ["TelegramBot:WebAppUrl"] = AppUrl
            }).Build();
            var clock = new FixedClock();
            var protection = new SecretProtector(configuration);
            var controller = new AuthController(db, new PasswordService(), new JwtTokenService(configuration), clock, configuration, protection)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var settings = new TelegramBotRuntimeSettingsService(db, configuration, protection);
            return new Fixture(connection, db, controller, settings, new TelegramBotService(db, clock, runtimeSettings: settings));
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
