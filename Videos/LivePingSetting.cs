using ClanGuardBot.Data;
using ClanGuardBot.Models;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Services;

/// <summary>
/// The "your clip is live" ping switch (<see cref="BotState.YouTubeLivePingEnabled"/>):
/// off until the Media Team turns it on with <c>/youtube live-ping</c>.
/// </summary>
internal static class LivePingSetting
{
    public static async Task<bool> IsOnAsync(BotDbContext db) =>
        await db.BotStates.AsNoTracking().Select(s => s.YouTubeLivePingEnabled).FirstOrDefaultAsync();

    public static async Task SetAsync(BotDbContext db, bool on)
    {
        var state = await db.BotStates.FirstOrDefaultAsync();
        if (state is null)
        {
            state = new BotState();
            db.BotStates.Add(state);
        }
        state.YouTubeLivePingEnabled = on;
        await db.SaveChangesAsync();
    }
}
