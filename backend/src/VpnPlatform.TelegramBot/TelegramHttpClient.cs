using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using VpnPlatform.Application.Services;
using VpnPlatform.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;

namespace VpnPlatform.TelegramBot;

public sealed class TelegramHttpClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly TelegramBotOptions _options;
    private readonly ILogger<TelegramHttpClient> _logger;

    public TelegramHttpClient(HttpClient httpClient, IOptions<TelegramBotOptions> options, ILogger<TelegramHttpClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyCollection<string>> GetUpdatesAsync(long offset, TelegramBotRuntimeSettings settings, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["offset"] = offset,
            ["timeout"] = 30,
            ["allowed_updates"] = _options.AllowedUpdates.Length == 0 ? new[] { "message", "callback_query", "pre_checkout_query" } : _options.AllowedUpdates
        };

        using var content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(settings.MethodUrl("getUpdates"), content, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Telegram getUpdates failed with status {StatusCode}", response.StatusCode);
            return Array.Empty<string>();
        }

        using var doc = JsonDocument.Parse(responseBody);
        if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean() || !doc.RootElement.TryGetProperty("result", out var result))
        {
            _logger.LogWarning("Telegram getUpdates returned unexpected response shape");
            return Array.Empty<string>();
        }

        return result.EnumerateArray().Select(x => x.GetRawText()).ToList();
    }
}
