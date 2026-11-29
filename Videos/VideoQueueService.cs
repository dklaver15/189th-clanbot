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
/// At each upload slot the head of the queue is published. After downtime exactly one catch-up
/// runs for the latest missed slot, never one per missed slot. A head that fails is retried 10
/// and 20 minutes later, then reported in the queue channel and left first in line for the next
/// slot. A clip already on YouTube is only completed, and the next clip then takes the slot, so a
/// slot still makes one real upload. The loop never dies.
/// </summary>
public sealed class VideoQueueService : BackgroundService
{
    /// <summary>How long the loop sleeps at most, so schedule edits are picked up.</summary>
    internal static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(5);

    /// <summary>Waits before the second and third try for a head that is still queued.</summary>
    internal static readonly TimeSpan[] RetryDelays = [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10)];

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

                await Task.Delay(MaxSleep, stoppingToken);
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
        await Task.Delay(SleepUntil(now, next), ct);
        return true;
    }

    private async Task RunSlotAsync(ulong guildId, DateTime slot, CancellationToken ct)
    {
        _logger.LogInformation("Video queue slot {Slot:u} is due", slot);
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
            if (_client.GetChannel(_config.VideoQueueChannelId) is not IMessageChannel channel) return;
            var title = string.IsNullOrWhiteSpace(row.Title) ? "a queued clip" : row.Title;
            var reason = string.IsNullOrWhiteSpace(row.LastError) ? "the upload didn't go through" : row.LastError;
            await channel.SendMessageAsync(
                $"⚠️ Couldn't upload \"{title}\" at its slot: {reason}. It stays first in the queue and tries again at the next slot.",
                allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't post the failed-upload notice for queued video {RowId}", row.Id);
        }
    }

    private async Task<VideoSubmission?> ReadHeadAsync(ulong guildId)
    {
        using var scope = _services.CreateScope();
        return await VideoQueueStore.HeadAsync(scope.ServiceProvider.GetRequiredService<BotDbContext>(), guildId);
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
