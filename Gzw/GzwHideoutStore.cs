using ClanGuardBot.Data;
using ClanGuardBot.Models;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Services;

/// <summary>Reads and writes for members' planned hideout upgrades.</summary>
internal static class GzwHideoutStore
{
    /// <summary>Plans an upgrade, or drops it when it was already planned. True when it ends up planned.</summary>
    public static async Task<bool> ToggleAsync(BotDbContext db, ulong guildId, ulong userId, GzwUpgrade upgrade)
    {
        if (await RemoveAsync(db, guildId, userId, [upgrade.Id]) > 0) return false;

        db.GzwHideoutPlans.Add(new GzwHideoutPlan
        {
            GuildId = guildId,
            UserId = userId,
            UpgradeId = upgrade.Id,
            UpgradeTitle = upgrade.Title,
        });
        await db.SaveChangesAsync();
        return true;
    }

    public static Task<int> RemoveAsync(
        BotDbContext db, ulong guildId, ulong userId, IReadOnlyCollection<string> upgradeIds) =>
        db.GzwHideoutPlans
            .Where(p => p.GuildId == guildId && p.UserId == userId && upgradeIds.Contains(p.UpgradeId))
            .ExecuteDeleteAsync();

    /// <summary>Everyone's plans.</summary>
    public static Task<List<GzwHideoutPlan>> AllAsync(BotDbContext db, ulong guildId) =>
        db.GzwHideoutPlans.AsNoTracking().Where(p => p.GuildId == guildId).OrderBy(p => p.Id).ToListAsync();
}
