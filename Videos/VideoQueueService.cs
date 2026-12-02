using ClanGuardBot.Data;
using ClanGuardBot.Handlers;
using ClanGuardBot.Models;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Services;

/// <summary>
/// Decides WHEN queued clips go up; <see cref="VideoRepostHandler.PublishQueuedAsync"/> does the work.
/// At each upload slot the first clip not already uploading is published (see
/// <see cref="VideoQueueStore.NextToUploadAsync"/>), and a clip stuck uploading for over an hour
/// is reported in the queue channel. After downtime exactly one catch-up
/// runs for the latest missed slot, never one per missed slot. A head that fails is retried 10
/// and 20 minutes later, then reported in the queue channel and left first in line for the next
/// slot. A clip already on YouTube is only completed, and the next clip then takes the slot, so a
/// slot still makes one real upload. The loop never dies.
/// </summary>
public sealed class VideoQueueService : BackgroundService
{
    /// <summary>How long the loop sleeps at most. A schedule edit wakes it at once (<see cref="VideoRepostHandler.ScheduleEdited"/>).</summary>
    internal static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(5);

    /// <summary>Waits before the second and third try for a head that is still queued.</summary>
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)];

    /// <summary>How soon the loop looks again while Discord isn't ready yet.</summary>
    internal static readonly TimeSpan ReadyPoll = TimeSpan.FromSeconds(10);

    /// <summary>How long an upload may hold its lock before the slot reports it as stuck.</summary>
    internal static readonly TimeSpan StuckAfter = TimeSpan.FromHours(1);

    /// <summary>The most clips looked at in one slot (completions of clips already on YouTube, then one upload).</summary>
    internal const int MaxHeadsPerSlot = 10;

    private readonly IServiceProvider _services;
    private readonly DiscordSocketClient _client;
    private readonly VideoRepostHandler _handler;
    private readonly ILogger<VideoQueueService> _logger;
    private readonly BotConfig _config;

    public VideoQueueService(
        IServiceProvider services,
        DiscordSocketClient client,
        VideoRepostHandler handler,
        ILogger<VideoQueueService> logger,
        IOptions<BotConfig> config)
    {
        _services = services;
        _client = client;
        _handler = handler;
        _logger = logger;
        _config = config.Value;
    }

    /// <summary>How long to sleep: until the next slot, but never more than <see cref="MaxSleep"/>.</summary>
    internal static TimeSpan SleepUntil(DateTime nowUtc, DateTime nextSlotUtc)
    {
        var untilSlot = nextSlotUtc - nowUtc;
        if (untilSlot < TimeSpan.Zero) return TimeSpan.Zero;
        return untilSlot < MaxSleep ? untilSlot : MaxSleep;
    }

    /// <summary>The latest slot at or before <paramref name="nowUtc"/>, or null when the schedule has none.</summary>
    internal static DateTime? LatestSlot(DateTime nowUtc, IReadOnlyList<TimeOnly> times, TimeZoneInfo zone)
    {
        DateTime? latest = null;
        // Slots are at most a day apart, so two days back always includes the latest one.
        foreach (var slot in UploadSchedule.SlotsAfter(nowUtc.AddDays(-2), times, zone))
        {
            if (slot > nowUtc) break;
            latest = slot;
        }
        return latest;
    }

    /// <summary>
    /// The handled-slot marker after the schedule changed: the later of the old marker and the latest
    /// slot of the NEW schedule that has already passed. A schedule edit therefore never turns a slot
    /// that is only "passed" under the new times into a missed upload; a slot missed under the old
    /// schedule is only caught up if it was still pending when the edit was saved.
    /// </summary>
    internal static DateTime? RebaseAfterEdit(DateTime? last, DateTime nowUtc,
        IReadOnlyList<TimeOnly> newTimes, TimeZoneInfo zone)
    {
        var latest = LatestSlot(nowUtc, newTimes, zone);
        if (latest is null) return last;
        return last is { } l && l > latest.Value ? l : latest;
    }

    private const int MaxReasonLength = 300;

    /// <summary>The failed-upload notice text; always well under Discord's 2,000-character limit.</summary>
    internal static string FailureNotice(string? title, string? error)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "a queued clip" : title.Trim();
        var reason = string.IsNullOrWhiteSpace(error) ? "the upload didn't go through" : error.Trim();
        reason = reason.TrimEnd('.');
        if (reason.Length > MaxReasonLength) reason = reason[..MaxReasonLength].TrimEnd() + "…";
        return $"⚠️ Couldn't upload \"{name}\" at its slot: {reason}. It stays first in the queue and tries again at the next slot.";
    }

    /// <summary>The notice for a clip whose upload has held its lock since <paramref name="sinceUtc"/>.</summary>
    internal static string StuckNotice(string? title, DateTime sinceUtc, TimeZoneInfo zone)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "a queued clip" : title.Trim();
        return $"⚠️ \"{name}\" has been stuck uploading since {UploadSchedule.FormatSlot(sinceUtc, zone)}, " +
            "so the queue goes on without it. Restarting the bot frees it to try again.";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await TickAsync(stoppingToken)) continue;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Video queue service pass failed");
                }

                // Not ready yet: look again soon, so a slot right after startup isn't late.
                await Task.Delay(_config.VideoQueueChannelId == 0 ? MaxSleep : ReadyPoll, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// One pass: run a due slot, or sleep until the next one. Returns false when nothing can
    /// run yet (feature off, Discord not ready), so the caller waits and tries again.
    /// </summary>
    private async Task<bool> TickAsync(CancellationToken ct)
    {
        if (_config.VideoQueueChannelId == 0
            || _client.ConnectionState != ConnectionState.Connected
            || _client.GetHomeGuild(_config) is not { } guild)
            return false;

        var times = await _handler.ScheduleTimesAsync();
        var zone = _handler.ScheduleZone;
        var now = DateTime.UtcNow;

        // A schedule edit already moved the marker when it was saved (RebaseAfterEdit).
        var last = await ReadLastSlotAsync();
        if (last is null)
        {
            // Fresh install: count from the latest passed slot; nothing counts as missed.
            last = LatestSlot(now, times, zone);
            if (last is not null) await WriteLastSlotAsync(last.Value);
        }

        // At most one slot however many passed (the latest), which also covers the startup catch-up.
        // It is marked handled before it runs, so a crash mid-slot never repeats the upload.
        if (UploadSchedule.MissedSlot(last, now, times, zone) is { } due)
        {
            await WriteLastSlotAsync(due);
            await RunSlotAsync(guild.Id, due, ct);
            return true;
        }

        var next = UploadSchedule.SlotsAfter(now, times, zone).First();
        await _handler.ScheduleEdited.WaitAsync(SleepUntil(now, next), ct);
        return true;
    }

    private async Task RunSlotAsync(ulong guildId, DateTime slot, CancellationToken ct)
    {
        _logger.LogInformation("Video queue slot {Slot:u} is due", slot);
        await ReportStuckUploadsAsync(guildId);
        for (var looked = 0; looked < MaxHeadsPerSlot; looked++)
        {
            var head = await ReadHeadAsync(guildId);
            if (head is null) return; // nothing queued

            var wasOnYouTube = VideoQueueStore.AlreadyOnYouTube(head);
            if (await _handler.PublishQueuedAsync(head.Id, ct))
            {
                if (wasOnYouTube) continue; // only completed: the slot's real upload is still to come
                return;
            }

            var after = await LoadRowAsync(head.Id);
            if (after is not { Status: VideoSubmissionStatus.Queued }) continue; // left the queue: next clip

            if (await RetryHeadAsync(guildId, head.Id, ct)) return;
        }
    }

    /// <summary>
    /// The head failed once and is still queued: tries again after each of <see cref="RetryDelays"/>,
    /// then reports it. True when the slot is finished (uploaded or reported); false when the clip
    /// left the queue, or its place at the head, meanwhile, so the slot looks at the next head.
    /// </summary>
    private async Task<bool> RetryHeadAsync(ulong guildId, int rowId, CancellationToken ct)
    {
        foreach (var delay in RetryDelays)
        {
            await Task.Delay(delay, ct);

            var head = await ReadHeadAsync(guildId);
            if (head is null || head.Id != rowId) return false; // moved, pulled or deleted meanwhile

            var wasOnYouTube = VideoQueueStore.AlreadyOnYouTube(head);
            if (await _handler.PublishQueuedAsync(rowId, ct)) return !wasOnYouTube;

            if (await LoadRowAsync(rowId) is not { Status: VideoSubmissionStatus.Queued }) return false;
        }

        if (await LoadRowAsync(rowId) is not { Status: VideoSubmissionStatus.Queued } failed) return false;
        await ReportFailureAsync(failed);
        return true;
    }

    private async Task ReportFailureAsync(VideoSubmission row)
    {
        try
        {
            // Fresh state: it may have started uploading (a Publish now) since the last try.
            if (await LoadRowAsync(row.Id) is not { Status: VideoSubmissionStatus.Queued } current) return;
            if (current.SlotUploadStartedUtc != null && !VideoQueueStore.AlreadyOnYouTube(current)) return;

            var text = VideoQueueStore.AlreadyOnYouTube(current)
                ? $"⚠️ \"{(string.IsNullOrWhiteSpace(current.Title) ? "A queued clip" : current.Title.Trim())}\" is on YouTube but couldn't be marked done. It will be finished on the next slot or restart."
                : FailureNotice(current.Title, current.LastError);
            await _handler.PostQueueNoticeAsync(text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't post the failed-upload notice for queued video {RowId}", row.Id);
        }
    }

    /// <summary>Posts a notice for each clip stuck uploading (see <see cref="StuckAfter"/>), once per slot. Never throws.</summary>
    private async Task ReportStuckUploadsAsync(ulong guildId)
    {
        try
        {
            List<VideoSubmission> stuck;
            using (var scope = _services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
                stuck = await VideoQueueStore.StuckUploadsAsync(db, guildId, DateTime.UtcNow - StuckAfter);
            }
            foreach (var row in stuck)
            {
                _logger.LogWarning("Queued video {RowId} has been locked for its upload since {Since:u}", row.Id, row.SlotUploadStartedUtc);
                await _handler.PostQueueNoticeAsync(StuckNotice(row.Title, row.SlotUploadStartedUtc!.Value, _handler.ScheduleZone));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't check the video queue for stuck uploads");
        }
    }

    /// <summary>The clip the slot takes next (<see cref="VideoQueueStore.NextToUploadAsync"/>).</summary>
    private async Task<VideoSubmission?> ReadHeadAsync(ulong guildId)
    {
        using var scope = _services.CreateScope();
        return await VideoQueueStore.NextToUploadAsync(scope.ServiceProvider.GetRequiredService<BotDbContext>(), guildId);
    }

    private async Task<VideoSubmission?> LoadRowAsync(int rowId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        return await db.VideoSubmissions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == rowId);
    }

    private async Task<DateTime?> ReadLastSlotAsync()
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        return await db.BotStates.AsNoTracking().Select(s => s.LastQueueSlotUtc).FirstOrDefaultAsync();
    }

    private async Task WriteLastSlotAsync(DateTime slotUtc)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        var state = await db.BotStates.FirstOrDefaultAsync();
        if (state is null)
        {
            state = new BotState();
            db.BotStates.Add(state);
        }
        state.LastQueueSlotUtc = DateTime.SpecifyKind(slotUtc, DateTimeKind.Utc);
        await db.SaveChangesAsync();
    }
}
