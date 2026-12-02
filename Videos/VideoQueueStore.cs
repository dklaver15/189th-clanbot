using ClanGuardBot.Data;
using ClanGuardBot.Models;
using Microsoft.EntityFrameworkCore;

namespace ClanGuardBot.Services;

public enum QueueMove { Up, Down, Top }

/// <summary>
/// The upload queue: <see cref="VideoSubmissionStatus.Queued"/> rows ordered by
/// <see cref="VideoSubmission.QueuePosition"/> (1 = next). Every write is guarded on
/// the state it moves from, so a stale action (the clip was pulled, uploaded or is
/// mid-upload) changes nothing. A row with <see cref="VideoSubmission.SlotUploadStartedUtc"/>
/// set is locked: its upload is running and it can't be moved or removed. Callers
/// serialize through the handler's queue lock, which keeps renumbering consistent.
/// </summary>
internal static class VideoQueueStore
{
    private const int MaxErrorLength = 500;

    /// <summary>Uploading to Queued at the end of the queue. Returns the position, or null when the row wasn't Uploading.</summary>
    public static async Task<int?> TryQueueAsync(BotDbContext db, int rowId, string filePath, DateTime now)
    {
        var guildId = await db.VideoSubmissions.AsNoTracking()
            .Where(v => v.Id == rowId).Select(v => (ulong?)v.GuildId).FirstOrDefaultAsync();
        if (guildId is null) return null;

        var position = (await db.VideoSubmissions.AsNoTracking()
            .Where(v => v.GuildId == guildId && v.Status == VideoSubmissionStatus.Queued)
            .MaxAsync(v => v.QueuePosition) ?? 0) + 1;

        var rows = await db.VideoSubmissions
            .Where(v => v.Id == rowId && v.Status == VideoSubmissionStatus.Uploading)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.Status,         VideoSubmissionStatus.Queued)
                .SetProperty(v => v.QueuePosition,  (int?)position)
                .SetProperty(v => v.QueuedFilePath, filePath)
                .SetProperty(v => v.QueuedUtc,      (DateTime?)now));
        return rows == 1 ? position : null;
    }

    /// <summary>The queued clips, next first.</summary>
    public static Task<List<VideoSubmission>> ListAsync(BotDbContext db, ulong guildId) =>
        db.VideoSubmissions.AsNoTracking()
            .Where(v => v.GuildId == guildId && v.Status == VideoSubmissionStatus.Queued)
            .OrderBy(v => v.QueuePosition)
            .ToListAsync();

    /// <summary>The clip at position 1, or null.</summary>
    public static Task<VideoSubmission?> HeadAsync(BotDbContext db, ulong guildId) =>
        db.VideoSubmissions.AsNoTracking()
            .Where(v => v.GuildId == guildId && v.Status == VideoSubmissionStatus.Queued)
            .OrderBy(v => v.QueuePosition)
            .FirstOrDefaultAsync();

    /// <summary>
    /// The clip the next slot takes: the first one not uploading now, or a locked one
    /// already on YouTube, which only needs completing (see <see cref="AlreadyOnYouTube"/>).
    /// A clip stuck uploading is passed over, so it can't hold up the clips behind it.
    /// </summary>
    public static Task<VideoSubmission?> NextToUploadAsync(BotDbContext db, ulong guildId) =>
        db.VideoSubmissions.AsNoTracking()
            .Where(v => v.GuildId == guildId && v.Status == VideoSubmissionStatus.Queued
                     && (v.SlotUploadStartedUtc == null || v.YouTubeVideoId != null))
            .OrderBy(v => v.QueuePosition)
            .FirstOrDefaultAsync();

    /// <summary>Clips locked for an upload that started before <paramref name="startedBeforeUtc"/> and never reached YouTube.</summary>
    public static Task<List<VideoSubmission>> StuckUploadsAsync(BotDbContext db, ulong guildId, DateTime startedBeforeUtc) =>
        db.VideoSubmissions.AsNoTracking()
            .Where(v => v.GuildId == guildId && v.Status == VideoSubmissionStatus.Queued
                     && v.SlotUploadStartedUtc < startedBeforeUtc && v.YouTubeVideoId == null)
            .OrderBy(v => v.QueuePosition)
            .ToListAsync();

    /// <summary>
    /// Moves a queued, unlocked clip. It never goes above a locked clip: Top lands
    /// just below them. False when nothing moved (not queued, locked, or already as
    /// far as it can go).
    /// </summary>
    public static async Task<bool> MoveAsync(BotDbContext db, int rowId, QueueMove move)
    {
        var row = await db.VideoSubmissions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == rowId);
        if (row is not { Status: VideoSubmissionStatus.Queued, SlotUploadStartedUtc: null }) return false;

        var queue = await ListAsync(db, row.GuildId);
        var index = queue.FindIndex(v => v.Id == rowId);
        if (index < 0) return false;

        var floor = queue.FindLastIndex(v => v.SlotUploadStartedUtc != null) + 1;
        var target = move switch
        {
            QueueMove.Up   => index - 1,
            QueueMove.Down => index + 1,
            _              => floor,
        };
        if (target < floor || target >= queue.Count || target == index) return false;

        queue.RemoveAt(index);
        queue.Insert(target, row);
        await InTransactionAsync(db, () => WritePositionsAsync(db, queue));
        return true;
    }

    /// <summary>
    /// Takes a queued, unlocked clip out of the queue as Pending (the member may
    /// upload it again) or OriginalDeleted. Clears the queue fields, and the uploader
    /// fields when Pending, and renumbers the rest. Returns the file to delete, or
    /// null when nothing changed.
    /// </summary>
    public static async Task<string?> RemoveAsync(
        BotDbContext db, int rowId, VideoSubmissionStatus newStatus, string? error = null)
    {
        if (error is { Length: > MaxErrorLength }) error = error[..MaxErrorLength];

        var row = await db.VideoSubmissions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == rowId);
        if (row is null) return null;

        if (newStatus is not (VideoSubmissionStatus.Pending or VideoSubmissionStatus.OriginalDeleted))
            throw new ArgumentOutOfRangeException(nameof(newStatus), newStatus, "A clip leaves the queue as Pending or OriginalDeleted.");

        var guarded = db.VideoSubmissions.Where(v =>
            v.Id == rowId && v.Status == VideoSubmissionStatus.Queued && v.SlotUploadStartedUtc == null);
        return await InTransactionAsync(db, async () =>
        {
            var rows = newStatus == VideoSubmissionStatus.Pending
                ? await guarded.ExecuteUpdateAsync(s => s
                    .SetProperty(v => v.Status,              newStatus)
                    .SetProperty(v => v.LastError,           error)
                    .SetProperty(v => v.QueuePosition,       (int?)null)
                    .SetProperty(v => v.QueuedFilePath,      (string?)null)
                    .SetProperty(v => v.QueuedUtc,           (DateTime?)null)
                    .SetProperty(v => v.QueueUploadAttempts, 0)
                    .SetProperty(v => v.UploadStartedUtc,    (DateTime?)null)
                    .SetProperty(v => v.UploadedByUserId,    (ulong?)null)
                    .SetProperty(v => v.UploadedByName,      (string?)null))
                : await guarded.ExecuteUpdateAsync(s => s
                    .SetProperty(v => v.Status,              newStatus)
                    .SetProperty(v => v.LastError,           error)
                    .SetProperty(v => v.QueuePosition,       (int?)null)
                    .SetProperty(v => v.QueuedFilePath,      (string?)null)
                    .SetProperty(v => v.QueuedUtc,           (DateTime?)null)
                    .SetProperty(v => v.QueueUploadAttempts, 0));
            if (rows != 1) return null;

            await RenumberAsync(db, row.GuildId);
            return row.QueuedFilePath;
        });
    }

    /// <summary>Locks a queued, unlocked clip for its upload. Returns it, or null when it wasn't available.</summary>
    public static async Task<VideoSubmission?> TryLockAsync(BotDbContext db, int rowId, DateTime now)
    {
        var rows = await db.VideoSubmissions
            .Where(v => v.Id == rowId && v.Status == VideoSubmissionStatus.Queued && v.SlotUploadStartedUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.SlotUploadStartedUtc, (DateTime?)now));
        return rows == 1
            ? await db.VideoSubmissions.AsNoTracking().FirstAsync(v => v.Id == rowId)
            : null;
    }

    /// <summary>A locked clip went up: Uploaded, out of the queue, rest renumbered. Returns the file to delete.</summary>
    public static async Task<string?> CompleteAsync(BotDbContext db, int rowId, string youtubeId, DateTime now)
    {
        var row = await db.VideoSubmissions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == rowId);
        if (row is null) return null;

        return await InTransactionAsync(db, async () =>
        {
            var rows = await db.VideoSubmissions
                .Where(v => v.Id == rowId && v.Status == VideoSubmissionStatus.Queued && v.SlotUploadStartedUtc != null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(v => v.Status,               VideoSubmissionStatus.Uploaded)
                    .SetProperty(v => v.YouTubeVideoId,       youtubeId)
                    .SetProperty(v => v.UploadedUtc,          (DateTime?)now)
                    .SetProperty(v => v.LastError,            (string?)null)
                    .SetProperty(v => v.QueuePosition,        (int?)null)
                    .SetProperty(v => v.QueuedFilePath,       (string?)null)
                    .SetProperty(v => v.QueuedUtc,            (DateTime?)null)
                    .SetProperty(v => v.SlotUploadStartedUtc, (DateTime?)null));
            if (rows != 1) return null;

            await RenumberAsync(db, row.GuildId);
            return row.QueuedFilePath;
        });
    }

    /// <summary>The slot upload failed: unlocks the clip (it stays queued), counts the attempt and records the error.</summary>
    public static Task<int> UnlockAfterFailureAsync(BotDbContext db, int rowId, string error)
    {
        if (error.Length > MaxErrorLength) error = error[..MaxErrorLength];
        return db.VideoSubmissions
            .Where(v => v.Id == rowId && v.Status == VideoSubmissionStatus.Queued && v.SlotUploadStartedUtc != null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.SlotUploadStartedUtc, (DateTime?)null)
                .SetProperty(v => v.QueueUploadAttempts,  v => v.QueueUploadAttempts + 1)
                .SetProperty(v => v.LastError,            error));
    }

    /// <summary>
    /// Restart recovery: unlocks every clip that isn't on YouTube already. They stay
    /// queued. A clip already on YouTube (see <see cref="RecordYouTubeIdAsync"/>) stays
    /// locked, so it can't be moved or pulled before it is completed. Returns how many were unlocked.
    /// </summary>
    public static Task<int> UnlockAllAsync(BotDbContext db) =>
        db.VideoSubmissions
            .Where(v => v.SlotUploadStartedUtc != null && v.YouTubeVideoId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.SlotUploadStartedUtc, (DateTime?)null));

    /// <summary>
    /// A locked clip went up but <see cref="CompleteAsync"/> failed: keeps its YouTube id
    /// on the row, which stays queued and locked, so a later publish completes it
    /// instead of uploading it again. True when recorded.
    /// </summary>
    public static async Task<bool> RecordYouTubeIdAsync(BotDbContext db, int rowId, string youtubeId) =>
        await db.VideoSubmissions
            .Where(v => v.Id == rowId && v.Status == VideoSubmissionStatus.Queued
                     && v.SlotUploadStartedUtc != null && v.YouTubeVideoId == null)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.YouTubeVideoId, youtubeId)) == 1;

    /// <summary>A queued clip that is on YouTube already: it is completed, never uploaded again.</summary>
    public static bool AlreadyOnYouTube(VideoSubmission v) =>
        v is { Status: VideoSubmissionStatus.Queued, YouTubeVideoId: not null };

    /// <summary>Queued clips on YouTube already, in every guild (see <see cref="AlreadyOnYouTube"/>).</summary>
    public static Task<List<VideoSubmission>> ListAlreadyOnYouTubeAsync(BotDbContext db) =>
        db.VideoSubmissions.AsNoTracking()
            .Where(v => v.Status == VideoSubmissionStatus.Queued && v.YouTubeVideoId != null)
            .ToListAsync();

    /// <summary>
    /// Which upcoming slot (0 = the next) the clip at <paramref name="position"/> takes:
    /// one per unlocked clip ahead of it. A locked clip is uploading now and takes none.
    /// <paramref name="position"/> may be one past the end, for a clip about to join.
    /// </summary>
    public static int SlotIndex(IReadOnlyList<VideoSubmission> queue, int position) =>
        queue.Count(v => v.QueuePosition < position && v.SlotUploadStartedUtc == null);

    /// <summary>
    /// Runs a state write and its renumbering as one unit, so a failure between them
    /// can't leave duplicate or missing positions. Joins the caller's transaction when there is one.
    /// </summary>
    internal static async Task<T> InTransactionAsync<T>(BotDbContext db, Func<Task<T>> work)
    {
        if (db.Database.CurrentTransaction is not null) return await work();
        await using var tx = await db.Database.BeginTransactionAsync();
        var result = await work();
        await tx.CommitAsync();
        return result;
    }

    internal static Task InTransactionAsync(BotDbContext db, Func<Task> work) =>
        InTransactionAsync(db, async () => { await work(); return true; });

    /// <summary>Rewrites the queue's positions as 1..n in the current order.</summary>
    internal static async Task RenumberAsync(BotDbContext db, ulong guildId) =>
        await WritePositionsAsync(db, await ListAsync(db, guildId));

    private static async Task WritePositionsAsync(BotDbContext db, List<VideoSubmission> ordered)
    {
        for (var i = 0; i < ordered.Count; i++)
        {
            var id = ordered[i].Id;
            var position = i + 1;
            if (ordered[i].QueuePosition == position) continue;
            await db.VideoSubmissions
                .Where(v => v.Id == id && v.Status == VideoSubmissionStatus.Queued)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.QueuePosition, (int?)position));
        }
    }
}
