using ClanGuardBot.Data;
using ClanGuardBot.Models;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Services;

public enum GzwJoinResult { Joined, AlreadyIn, Full, Closed }

/// <summary>
/// Reads and writes for the Gray Zone Warfare task tracker and squad posts.
/// Callers serialize writes, which keeps the squad size check honest.
/// </summary>
internal static class GzwTrackerStore
{
    public const int SquadSize = 4;
    public static readonly TimeSpan SquadOpenFor = TimeSpan.FromHours(12);

    private static readonly TimeSpan PingCooldown = TimeSpan.FromHours(1);
    private const int MaxPingingPostsPerMember = 3;

    /// <summary>
    /// Marks a task, or unmarks it when it already has that status. Returns the
    /// status it ends up with, null when unmarked.
    /// </summary>
    public static async Task<GzwTaskStatus?> ToggleAsync(
        BotDbContext db, ulong guildId, ulong userId, GzwTask task, GzwTaskStatus status, DateTime now)
    {
        var row = await db.GzwMemberTasks
            .FirstOrDefaultAsync(t => t.GuildId == guildId && t.UserId == userId && t.TaskId == task.Id);

        if (row?.Status == status)
        {
            db.GzwMemberTasks.Remove(row);
            await db.SaveChangesAsync();
            return null;
        }

        if (row is null)
        {
            row = new GzwMemberTask { GuildId = guildId, UserId = userId, TaskId = task.Id };
            db.GzwMemberTasks.Add(row);
        }
        row.TaskName = task.Name;
        row.Status = status;
        row.UpdatedAtUtc = now;
        await db.SaveChangesAsync();
        return status;
    }

    public static Task FinishAsync(
        BotDbContext db, ulong guildId, ulong userId, IReadOnlyCollection<string> taskIds, DateTime now) =>
        db.GzwMemberTasks
            .Where(t => t.GuildId == guildId && t.UserId == userId
                     && t.Status == GzwTaskStatus.Needed && taskIds.Contains(t.TaskId))
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Status, GzwTaskStatus.Done)
                .SetProperty(t => t.UpdatedAtUtc, now));

    public static Task<List<GzwMemberTask>> ForMemberAsync(BotDbContext db, ulong guildId, ulong userId) =>
        db.GzwMemberTasks.AsNoTracking()
            .Where(t => t.GuildId == guildId && t.UserId == userId)
            .ToListAsync();

    /// <summary>Every member's needed tasks.</summary>
    public static Task<List<GzwMemberTask>> NeededAsync(BotDbContext db, ulong guildId) =>
        db.GzwMemberTasks.AsNoTracking()
            .Where(t => t.GuildId == guildId && t.Status == GzwTaskStatus.Needed)
            .OrderBy(t => t.UpdatedAtUtc)
            .ToListAsync();

    public static async Task<HashSet<ulong>> PingsOffAsync(BotDbContext db, ulong guildId) =>
        (await db.GzwPingOptOuts.AsNoTracking()
            .Where(o => o.GuildId == guildId).Select(o => o.UserId).ToListAsync()).ToHashSet();

    public static async Task SetPingsAsync(BotDbContext db, ulong guildId, ulong userId, bool on)
    {
        var row = await db.GzwPingOptOuts.FirstOrDefaultAsync(o => o.GuildId == guildId && o.UserId == userId);
        if (on && row is not null) db.GzwPingOptOuts.Remove(row);
        if (!on && row is null) db.GzwPingOptOuts.Add(new GzwPingOptOut { GuildId = guildId, UserId = userId });
        await db.SaveChangesAsync();
    }

    public static bool IsOpen(GzwSquad squad, DateTime now) =>
        squad.ClosedAtUtc is null && now - squad.CreatedAtUtc < SquadOpenFor;

    /// <summary>A posted squad for this task that still has room.</summary>
    public static async Task<GzwSquad?> FindOpenSquadAsync(BotDbContext db, ulong guildId, string taskId, DateTime now)
    {
        var since = now - SquadOpenFor;
        return await db.GzwSquads.AsNoTracking()
            .Where(s => s.GuildId == guildId && s.TaskId == taskId && s.MessageId != 0
                     && s.ClosedAtUtc == null && s.CreatedAtUtc > since
                     && db.GzwSquadMembers.Count(m => m.GzwSquadId == s.Id) < SquadSize)
            .OrderByDescending(s => s.CreatedAtUtc)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Whether a new post may ping. Reposting a task, or one member starting many
    /// squads, stays quiet for an hour.
    /// </summary>
    public static async Task<bool> MayPingAsync(
        BotDbContext db, ulong guildId, string taskId, ulong userId, DateTime now)
    {
        var since = now - PingCooldown;
        var recent = await db.GzwSquads.AsNoTracking()
            .Where(s => s.GuildId == guildId && s.CreatedAtUtc > since
                     && (s.TaskId == taskId || s.StartedByUserId == userId))
            .ToListAsync();
        return recent.All(s => s.TaskId != taskId)
            && recent.Count(s => s.StartedByUserId == userId) < MaxPingingPostsPerMember;
    }

    /// <summary>Creates a squad with its starter in it.</summary>
    public static async Task<GzwSquad> StartSquadAsync(
        BotDbContext db, ulong guildId, ulong channelId, GzwTask task, ulong userId, DateTime now)
    {
        var squad = new GzwSquad
        {
            GuildId = guildId,
            ChannelId = channelId,
            TaskId = task.Id,
            TaskName = task.Name,
            StartedByUserId = userId,
            CreatedAtUtc = now,
        };
        db.GzwSquads.Add(squad);
        await db.SaveChangesAsync();
        db.GzwSquadMembers.Add(new GzwSquadMember { GzwSquadId = squad.Id, UserId = userId });
        await db.SaveChangesAsync();
        return squad;
    }

    /// <summary>The squad's members, longest in first, so the leader is at the front.</summary>
    public static Task<List<ulong>> SquadMembersAsync(BotDbContext db, int squadId) =>
        db.GzwSquadMembers.AsNoTracking()
            .Where(m => m.GzwSquadId == squadId).OrderBy(m => m.Id).Select(m => m.UserId)
            .ToListAsync();

    public static async Task<GzwJoinResult> JoinAsync(BotDbContext db, GzwSquad squad, ulong userId, DateTime now)
    {
        if (!IsOpen(squad, now)) return GzwJoinResult.Closed;

        var members = await SquadMembersAsync(db, squad.Id);
        if (members.Contains(userId)) return GzwJoinResult.AlreadyIn;
        if (members.Count >= SquadSize) return GzwJoinResult.Full;

        db.GzwSquadMembers.Add(new GzwSquadMember { GzwSquadId = squad.Id, UserId = userId });
        await db.SaveChangesAsync();
        return GzwJoinResult.Joined;
    }

    /// <summary>Takes a member out, closing the squad when it was the last one. False when they weren't in it.</summary>
    public static async Task<bool> LeaveAsync(BotDbContext db, GzwSquad squad, ulong userId, DateTime now)
    {
        var left = await db.GzwSquadMembers
            .Where(m => m.GzwSquadId == squad.Id && m.UserId == userId).ExecuteDeleteAsync();
        if (left == 0) return false;

        if (!await db.GzwSquadMembers.AnyAsync(m => m.GzwSquadId == squad.Id))
            await CloseAsync(db, squad, now);
        return true;
    }

    public static async Task CloseAsync(BotDbContext db, GzwSquad squad, DateTime now)
    {
        squad.ClosedAtUtc = now;
        await db.SaveChangesAsync();
    }
}
