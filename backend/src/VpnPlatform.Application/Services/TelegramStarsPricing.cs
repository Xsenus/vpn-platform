using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using VpnPlatform.Application.Abstractions;

namespace VpnPlatform.Application.Services;

public sealed class TelegramStarsPricing(IApplicationDbContext db, IConfiguration configuration)
{
    private const string Group = "telegram_stars";
    private const string Prefix = "telegram_stars.price.";

    public async Task<Dictionary<string, int>> LoadAsync(CancellationToken cancellationToken)
    {
        var configured = configuration.GetSection("TelegramBot:StarsPrices").GetChildren()
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var prices = await db.SiteContentBlocks.AsNoTracking()
            .Where(block => block.Group == Group && block.Key.StartsWith(Prefix))
            .Select(block => new { block.Key, block.Value, block.IsActive }).ToListAsync(cancellationToken);
        foreach (var block in prices)
        {
            configured[block.Key[Prefix.Length..]] = block.IsActive ? block.Value : null;
        }

        return configured.Select(entry => (entry.Key,
                Stars: int.TryParse(entry.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0))
            .Where(entry => entry.Stars > 0)
            .ToDictionary(entry => entry.Key, entry => entry.Stars, StringComparer.Ordinal);
    }
}
