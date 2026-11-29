using ClanGuardBot.Data;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Services;

/// <summary>Finds the tracked Discord invite that YouTube descriptions point to.</summary>
public static class YouTubeInvite
{
    /// <summary>
    /// The newest active, non-vanity invite of the guild with this label (case
    /// ignored) as a discord.gg link; null when there is none.
    /// </summary>
    public static async Task<string?> FindUrlAsync(BotDbContext db, ulong guildId, string label)
    {
        var wanted = label.ToLower();
        var code = await db.InviteSources
            .Where(i => i.GuildId == guildId && i.IsActive && !i.IsVanity && i.Label.ToLower() == wanted)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => i.Code)
            .FirstOrDefaultAsync();
        return code is null ? null : $"https://discord.gg/{code}";
    }
}
