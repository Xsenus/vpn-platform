using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VpnPlatform.Application.Common;

public sealed record TelegramMiniAppIdentity(long Id, string Username, string FirstName, string LastName, string LanguageCode);

public static class TelegramMiniAppLaunch
{
    public static string? NormalizeUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var url)
           && url.Scheme == Uri.UriSchemeHttps && (url.AbsolutePath is "/telegram" or "/telegram/")
           && string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Fragment) && string.IsNullOrEmpty(url.Query)
            ? url.AbsoluteUri
            : null;

    public static string? NormalizeInvoiceUrl(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var url)
           && url.Scheme == Uri.UriSchemeHttps && url.Host == "t.me" && url.IsDefaultPort
           && url.AbsolutePath.StartsWith("/$", StringComparison.Ordinal) && url.AbsolutePath.Length > 2
           && string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Fragment) && string.IsNullOrEmpty(url.Query)
            ? url.AbsoluteUri
            : null;

    public static TelegramMiniAppIdentity? Verify(string? initData, string botToken, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(initData) || initData.Length > 8192 || string.IsNullOrWhiteSpace(botToken))
        {
            return null;
        }

        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in initData.Split('&'))
        {
            var separator = field.IndexOf('=');
            if (separator <= 0)
            {
                return null;
            }

            var name = WebUtility.UrlDecode(field[..separator]);
            var value = WebUtility.UrlDecode(field[(separator + 1)..]);
            if (name.Length == 0 || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_')
                || value.Contains('\n') || value.Contains('\r') || !fields.TryAdd(name, value))
            {
                return null;
            }
        }

        if (!fields.Remove("hash", out var hash) || hash.Length != 64 || !hash.All(Uri.IsHexDigit)
            || !fields.TryGetValue("auth_date", out var date)
            || !long.TryParse(date, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds < now.ToUnixTimeSeconds() - 300 || seconds > now.ToUnixTimeSeconds() + 30
            || !fields.TryGetValue("user", out var rawUser))
        {
            return null;
        }

        var secret = HMACSHA256.HashData("WebAppData"u8, Encoding.UTF8.GetBytes(botToken));
        var check = string.Join('\n', fields.Select(field => $"{field.Key}={field.Value}"));
        var expected = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(check));
        if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(hash)))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(rawUser);
            var user = document.RootElement;
            if (user.ValueKind != JsonValueKind.Object || !user.TryGetProperty("id", out var idValue)
                || idValue.ValueKind != JsonValueKind.Number || !idValue.TryGetInt64(out var id) || id <= 0
                || (user.TryGetProperty("is_bot", out var bot) && bot.ValueKind == JsonValueKind.True))
            {
                return null;
            }

            return new TelegramMiniAppIdentity(id, ReadString(user, "username"), ReadString(user, "first_name"),
                ReadString(user, "last_name"), ReadString(user, "language_code"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadString(JsonElement user, string key)
        => user.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? string.Concat(value.GetString()!.EnumerateRunes().Where(rune => !Rune.IsControl(rune)).Take(64))
            : string.Empty;
}
