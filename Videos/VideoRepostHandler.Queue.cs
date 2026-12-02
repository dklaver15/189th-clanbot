using System.Collections.Concurrent;
using System.Globalization;
using ClanGuardBot.Data;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Discord.Rest;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Handlers;

/// <summary>
/// Publish now or Add to queue, and uploading a queued clip. With
/// <see cref="BotConfig.VideoQueueChannelId"/> set, a claimed clip waits for its
/// uploader to pick: Publish now (the upload as it always ran) or Add to queue
/// (rendered now, kept in the queue folder, uploaded at its slot by
/// <see cref="PublishQueuedAsync"/>). No pick within 10 minutes releases the claim.
///
/// ── Locks ──
/// <c>_queueLock</c> serializes queue writes (joining, locking, completing,
/// removing), so positions stay unique and contiguous. It is held only around
/// those store calls, never across a download, render or upload: a slot upload is
/// guarded by the row's own lock (SlotUploadStartedUtc), which moves and removals
/// respect. SemaphoreSlim isn't reentrant, so nothing that holds it calls a
/// method that takes it.
/// </summary>
public sealed partial class VideoRepostHandler
{
    internal const string PublishChoicePrefix = "vidupq:";

    private static readonly TimeSpan PublishChoiceTimeout = TimeSpan.FromMinutes(10);

    private const string ClaimStuckNote =
        "I couldn't free the Upload button, so it comes back when the bot restarts.";

    private const string ExpiredChoiceMessage =
        "That choice isn't open any more. If the clip's Upload button is live, you can start again.";

    private const string LowDiskMessage =
        "The server is low on disk space, so clips can't be queued right now.";

    private const string ClipRemovedFromPostReason = "This clip was removed from the original post.";

    private const string QueuedFileMissingReason = "Its prepared file was missing.";

    /// <summary>Why a queued clip left the queue when its prepared file was missing, for the queue channel and Publish now.</summary>
    internal static string QueuedFileMissingNotice(string title) =>
        $"\"{title}\" left the queue because its prepared file was missing. Its Upload button is live again.";

    private readonly SemaphoreSlim _queueLock = new(1, 1);

    // Claimed clips waiting for Publish now or Add to queue, by row id.
    private readonly ConcurrentDictionary<int, PendingPublish> _pendingPublishes = new();

    // Completed once restart recovery has lifted the slot-upload locks a restart
    // left behind, so a slot upload never takes a lock that recovery then lifts.
    private readonly TaskCompletionSource _queueRecovered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A queue file written after this can't be left over from an earlier run.
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    private TimeZoneInfo? _scheduleZone;

    /// <summary>Signalled when the schedule is saved, so the slot loop re-reads it at once.</summary>
    internal WakeSignal ScheduleEdited { get; } = new();

    /// <summary>A claimed clip waiting for its uploader to pick Publish now or Add to queue.</summary>
    private sealed class PendingPublish(
        SocketModal modal, ulong userId, ulong messageId, int index, UploadSettings settings, IUserMessage? reply)
    {
        public SocketModal Modal { get; } = modal;
        public ulong UserId { get; } = userId;
        public ulong MessageId { get; } = messageId;
        public int Index { get; } = index;
        public UploadSettings Settings { get; } = settings;
        public IUserMessage? Reply { get; } = reply;

        /// <summary>The private message carrying the two buttons; null until it's sent.</summary>
        public RestFollowupMessage? ChoiceMessage { get; set; }

        /// <summary>The same choice as a new entry, so the old entry's timeout no longer matches it.</summary>
        public PendingPublish Renewed() => new(Modal, UserId, MessageId, Index, Settings, Reply);
    }

    // ─── Custom ids ──────────────────────────────────────────────────

    /// <summary><c>vidupq:{rowId}:now</c> or <c>vidupq:{rowId}:queue</c>.</summary>
    internal static string BuildPublishChoiceId(int rowId, bool queue) =>
        $"{PublishChoicePrefix}{rowId}:{(queue ? "queue" : "now")}";

    internal static bool TryParsePublishChoice(string customId, out int rowId, out bool queue)
    {
        rowId = 0; queue = false;
        if (!customId.StartsWith(PublishChoicePrefix, StringComparison.Ordinal)) return false;
        var parts = customId[PublishChoicePrefix.Length..].Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return false;

        switch (parts[1])
        {
            case "now":   rowId = id;               return true;
            case "queue": rowId = id; queue = true; return true;
            default:      return false;
        }
    }

    // ─── The choice ──────────────────────────────────────────────────

    /// <summary>
    /// The private choice for row <paramref name="rowId"/>: Publish now and Add to queue,
    /// with <paramref name="queueSlot"/> the slot it would take at the end of the queue.
    /// Null when the server is too low on disk to queue, so only Publish now is offered.
    /// </summary>
    internal static (string Text, MessageComponent Components) PublishChoice(int rowId, string? queueSlot)
    {
        var buttons = new ComponentBuilder()
            .WithButton("Publish now", BuildPublishChoiceId(rowId, queue: false), ButtonStyle.Primary);
        if (queueSlot is null)
            return ($"{LowDiskMessage} Publish it on YouTube now?", buttons.Build());

        buttons.WithButton($"Add to queue (next slot {queueSlot})", BuildPublishChoiceId(rowId, queue: true), ButtonStyle.Secondary);
        return ("Publish it on YouTube now, or add it to the upload queue?", buttons.Build());
    }

    /// <summary>
    /// After the claim: offers Publish now and Add to queue privately, and releases
    /// the claim if no pick comes within <see cref="PublishChoiceTimeout"/>.
    /// </summary>
    private async Task OfferPublishChoiceAsync(
        SocketModal modal, ulong userId, ulong messageId, int index, UploadSettings settings, IUserMessage? reply)
    {
        var pending = new PendingPublish(modal, userId, messageId, index, settings, reply);
        var rowId = 0;
        var offered = false;
        try
        {
            var row = await LoadAsync(messageId, index)
                ?? throw new InvalidOperationException("Submission row vanished after claim.");
            rowId = row.Id;

            // The slot this clip would take at the end of the queue, when there's room to queue it.
            string? queueSlot = null;
            if (HasRoomToQueue(QueueDirectory()))
                queueSlot = UploadSchedule.FormatSlot(await SlotForAsync(row.GuildId, position: null), ScheduleZone);
            var (text, buttons) = PublishChoice(rowId, queueSlot);

            _pendingPublishes[rowId] = pending;
            offered = true;
            pending.ChoiceMessage = await modal.FollowupAsync(text, components: buttons, ephemeral: true);
        }
        catch (Exception ex)
        {
            // Nobody can pick, so the claim mustn't wait for the timeout. If a click
            // already took the entry, that click owns the clip now.
            if (offered && !_pendingPublishes.TryRemove(new KeyValuePair<int, PendingPublish>(rowId, pending))) return;
            await ReleaseFailedClaimAsync(modal, ex, null, messageId, index, reply, working: null);
            return;
        }

        _ = Task.Run(() => ExpirePublishChoiceAsync(rowId, pending));
    }

    /// <summary>No pick in time: the claim is released and the Upload button is live again.</summary>
    private async Task ExpirePublishChoiceAsync(int rowId, PendingPublish pending)
    {
        try
        {
            await Task.Delay(PublishChoiceTimeout);
            if (!_pendingPublishes.TryRemove(new KeyValuePair<int, PendingPublish>(rowId, pending))) return;

            var (released, originalDeleted) = await ReleaseUnusedClaimAsync(
                pending.MessageId, pending.Index, "No choice made in time.", pending.Reply);
            await TryClearChoiceAsync(pending);
            await TryFollowupAsync(pending.Modal,
                !released ? $"No choice made in 10 minutes. {ClaimStuckNote}"
                : originalDeleted ? $"No choice made in 10 minutes. {OriginalDeletedMessage}"
                : "No choice made in 10 minutes, so the Upload button is live again.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release video {RowId} after its publish choice timed out", rowId);
        }
    }

    private async Task HandlePublishChoiceAsync(SocketMessageComponent component, string customId)
    {
        if (!TryParsePublishChoice(customId, out var rowId, out var queue))
        {
            _logger.LogWarning("Malformed publish choice customId: {CustomId}", customId);
            return;
        }
        if (!_pendingPublishes.TryGetValue(rowId, out var pending))
        {
            await component.RespondAsync(ExpiredChoiceMessage, ephemeral: true);
            return;
        }
        if (component.User.Id != pending.UserId)
        {
            await component.RespondAsync("Only the member who filled in the form can choose for this clip.", ephemeral: true);
            return;
        }
        if (await RefuseUploadAsync(component, pending.Settings.Kind)) return;

        await component.DeferAsync(ephemeral: true);
        // Taken out only after the acknowledgement: if that fails, the timeout still
        // releases the claim. Losing the race here means the timeout got it first.
        if (!_pendingPublishes.TryRemove(new KeyValuePair<int, PendingPublish>(rowId, pending)))
        {
            await TryFollowupAsync(component, ExpiredChoiceMessage);
            return;
        }
        await TryClearChoiceAsync(pending);

        if (queue)
            await RunAddToQueueAsync(component, rowId, pending);
        else
            await RunPublishNowAsync(component, pending.MessageId, pending.Index, pending.Settings, pending.Reply);
    }

    /// <summary>
    /// Add to queue was picked, but the disk filled up since the choice was offered:
    /// the claim stays and Publish now is offered again on its own, with a full
    /// timeout of its own. If that can't be sent, the claim is released.
    /// </summary>
    private async Task ReofferPublishNowAsync(SocketInteraction interaction, int rowId, PendingPublish pending)
    {
        // A new entry: the first offer's timeout matches only the old one, so it can't end this one early.
        pending = pending.Renewed();
        var (text, buttons) = PublishChoice(rowId, queueSlot: null);
        _pendingPublishes[rowId] = pending;
        try
        {
            pending.ChoiceMessage = await interaction.FollowupAsync(text, components: buttons, ephemeral: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not offer Publish now again for video {RowId}", rowId);
            if (!_pendingPublishes.TryRemove(new KeyValuePair<int, PendingPublish>(rowId, pending))) return;

            var (released, originalDeleted) = await ReleaseUnusedClaimAsync(
                pending.MessageId, pending.Index, "Not enough free disk space to queue the clip.", pending.Reply);
            await TryFollowupAsync(interaction,
                !released ? $"{LowDiskMessage}\n{ClaimStuckNote}"
                : originalDeleted ? OriginalDeletedMessage
                : $"{LowDiskMessage} The Upload button is live again.");
            return;
        }

        _ = Task.Run(() => ExpirePublishChoiceAsync(rowId, pending));
    }

    /// <summary>Takes the buttons off the choice message, so a stale one can't be pressed. Never throws.</summary>
    private async Task TryClearChoiceAsync(PendingPublish pending)
    {
        if (pending.ChoiceMessage is not { } choice) return;
        try
        {
            await choice.ModifyAsync(p => p.Components = new ComponentBuilder().Build());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not remove the publish choice buttons (interaction likely expired)");
        }
    }

    // ─── Add to queue ────────────────────────────────────────────────

    /// <summary>
    /// Add to queue, for a claimed clip: prepare it exactly as Publish now would,
    /// keep the file in the queue folder and put the clip at the end of the queue.
    /// Nothing goes to YouTube here. A failure releases the claim, as Publish now's does;
    /// too little disk space offers Publish now again instead.
    /// </summary>
    private async Task RunAddToQueueAsync(SocketInteraction interaction, int rowId, PendingPublish pending)
    {
        var (messageId, index, reply) = (pending.MessageId, pending.Index, pending.Reply);
        var queueDir = QueueDirectory();
        if (!HasRoomToQueue(queueDir))
        {
            await ReofferPublishNowAsync(interaction, rowId, pending);
            return;
        }

        var working = await TryFollowupAsync(interaction,
            "Getting it ready for the queue… the button will change to Queued when it's done.");

        var tempDir = Path.Combine(Path.GetTempPath(), "clanguard-video", $"up-{messageId}-{index}");
        VideoSubmission? submission = null;
        string? queuedFile = null;
        int position;
        try
        {
            Directory.CreateDirectory(tempDir);
            submission = await LoadAsync(messageId, index)
                ?? throw new InvalidOperationException("Submission row vanished after claim.");

            var file = await PrepareFileAsync(submission, pending.Settings, tempDir);

            Directory.CreateDirectory(queueDir);
            queuedFile = Path.Combine(queueDir, submission.Id + Path.GetExtension(file));
            File.Move(file, queuedFile, overwrite: true);

            var path = queuedFile;
            position = await InQueueLockAsync(db => VideoQueueStore.TryQueueAsync(db, rowId, path, DateTime.UtcNow))
                ?? throw new InvalidOperationException("The clip was no longer being uploaded, so it wasn't queued.");
        }
        catch (Exception ex)
        {
            TryDeleteFile(queuedFile);
            await ReleaseFailedClaimAsync(interaction, ex, submission, messageId, index, reply, working);
            return;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }

        _logger.LogInformation("Queued message {MessageId} attachment {Index} at position {Position}", messageId, index, position);
        if (reply is not null) await RefreshButtonsAsync(reply);
        await TryRemoveWorkingMessageAsync(working);

        string followup;
        try
        {
            var slot = await SlotForAsync(submission.GuildId, position);
            followup = $"Queued #{position}, goes up {UploadSchedule.FormatSlot(slot, ScheduleZone)}.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not work out the slot for queued message {MessageId} attachment {Index}", messageId, index);
            followup = $"Queued #{position}.";
        }
        await TryFollowupAsync(interaction, followup);
        await TryRefreshPanelsAsync();
    }

    /// <summary>
    /// Whether the queue folder's drive has <see cref="BotConfig.VideoQueueMinFreeDiskGb"/>
    /// free. A check that fails is logged and doesn't block queuing.
    /// </summary>
    private bool HasRoomToQueue(string queueDir)
    {
        try
        {
            Directory.CreateDirectory(queueDir);
            var free = new DriveInfo(queueDir).AvailableFreeSpace;
            return free >= (long)_config.VideoQueueMinFreeDiskGb * 1024 * 1024 * 1024;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check the free disk space for the video queue at {Dir}", queueDir);
            return true;
        }
    }

    // ─── Publishing a queued clip ────────────────────────────────────

    /// <summary>
    /// Uploads a queued clip now (its slot, or Publish now from the queue). The
    /// member's post is checked first: gone, or the clip edited out of it, and the
    /// clip leaves the queue. Then the clip is locked, its kept file uploaded, and on
    /// success marked uploaded, its file deleted, its card turned into the link and
    /// the member pinged. On
    /// failure it's unlocked and stays in the queue. A clip that reached YouTube
    /// before but wasn't marked uploaded is only completed, never uploaded again.
    /// True when the clip is now up. Never throws. Callers must not hold the queue lock.
    /// </summary>
    internal async Task<bool> PublishQueuedAsync(int rowId, CancellationToken ct)
    {
        VideoSubmission? locked;
        try
        {
            await _queueRecovered.Task.WaitAsync(ct);

            var row = await LoadByIdAsync(rowId);
            if (row is not null && VideoQueueStore.AlreadyOnYouTube(row))
            {
                _logger.LogWarning("Queued video {RowId} is on YouTube already as {YouTubeId}; marking it uploaded",
                    rowId, row.YouTubeVideoId);
                return await FinishPublishedAsync(row, row.YouTubeVideoId!);
            }
            if (row is not { Status: VideoSubmissionStatus.Queued, SlotUploadStartedUtc: null })
            {
                _logger.LogInformation("Video {RowId} isn't waiting in the queue any more, so it wasn't published", rowId);
                return false;
            }

            // Before the lock: the deletion handling leaves a locked clip alone.
            if (row.OriginalChannelId is { } originalChannelId)
            {
                var (gone, original) = await CheckOriginalAsync(originalChannelId, row.OriginalMessageId);
                if (gone)
                {
                    _logger.LogInformation("The original post of queued video {RowId} is gone, so it left the queue", rowId);
                    await MarkOriginalDeletedAsync(row.OriginalMessageId);
                    return false;
                }
                if (original is not null && ClipRemovedFromPost(
                        original.Attachments.Select(a => a.Filename).ToList(), row.AttachmentIndex, row.FileName))
                {
                    _logger.LogInformation("Queued video {RowId} was removed from its original post, so it left the queue", rowId);
                    await DropFromQueueAsync(row, VideoSubmissionStatus.OriginalDeleted, ClipRemovedFromPostReason);
                    return false;
                }
            }

            // It can never upload without its file, so it mustn't stay first in line.
            if (ResolveQueuedFile(row) is null)
            {
                _logger.LogWarning("The prepared file of queued video {RowId} is missing, so it left the queue", rowId);
                if (await DropFromQueueAsync(row, VideoSubmissionStatus.Pending, QueuedFileMissingReason))
                    await PostQueueNoticeAsync("⚠️ " + QueuedFileMissingNotice(VideoQueuePanel.TitleOf(row)));
                return false;
            }

            locked = await InQueueLockAsync(db => VideoQueueStore.TryLockAsync(db, rowId, DateTime.UtcNow), ct);
            if (locked is null)
            {
                _logger.LogInformation("Video {RowId} was moved out of the queue or locked meanwhile, so it wasn't published", rowId);
                return false;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return false; // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Publishing queued video {RowId} failed before its upload started", rowId);
            return false;
        }

        await TryRefreshPanelsAsync();
        return await UploadLockedAsync(locked, ct);
    }

    /// <summary>
    /// Takes a queued clip that can't go up out of the queue as <paramref name="status"/>
    /// (see <see cref="VideoQueueStore.RemoveAsync"/>): its file is deleted, its card
    /// redrawn (or withdrawn, as for a deleted post, when nothing from it is left) and
    /// the panels refreshed. A clip that started uploading or left the queue meanwhile
    /// is left alone; then it returns false.
    /// </summary>
    private async Task<bool> DropFromQueueAsync(VideoSubmission row, VideoSubmissionStatus status, string reason)
    {
        var file = await InQueueLockAsync(db => VideoQueueStore.RemoveAsync(db, row.Id, status, reason));
        if (file is null) return false;

        DeleteQueuedFiles(row);
        try
        {
            if (await FetchMessageAsync(row.ChannelId, row.MessageId) is IUserMessage card)
                await WithdrawOrRedrawAsync(card);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update the card of queued video {RowId} after it left the queue", row.Id);
        }
        await TryRefreshPanelsAsync();
        return true;
    }

    /// <summary>The upload half of <see cref="PublishQueuedAsync"/>, for a clip this call locked. Never throws.</summary>
    private async Task<bool> UploadLockedAsync(VideoSubmission row, CancellationToken ct)
    {
        string youtubeId;
        try
        {
            var path = ResolveQueuedFile(row)
                ?? throw new FileNotFoundException("The queued clip's file is missing.", row.QueuedFilePath);
            youtubeId = await _youtube.UploadAsync(path, await BuildMetadataAsync(row), ct);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // Stopped by shutdown, not failed: no attempt counted, and the lock stays
            // for restart recovery to lift (RecoverQueueAsync).
            _logger.LogInformation(ex, "Upload of queued video {RowId} was stopped by shutdown; it stays queued", row.Id);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Upload of queued video {RowId} failed", row.Id);
            try
            {
                await InQueueLockAsync(db => VideoQueueStore.UnlockAfterFailureAsync(db, row.Id, ex.Message));
            }
            catch (Exception unlockEx)
            {
                _logger.LogError(unlockEx,
                    "Could not unlock queued video {RowId} after its failed upload; it stays locked until the bot restarts", row.Id);
            }
            await TryRefreshPanelsAsync();
            return false;
        }

        _logger.LogInformation("Queued video {RowId} is on YouTube as {YouTubeId}", row.Id, youtubeId);
        await FinishPublishedAsync(row, youtubeId);
        // On YouTube, whether or not the row could be marked yet.
        return true;
    }

    /// <summary>
    /// A locked queued clip is on YouTube as <paramref name="youtubeId"/>: marks it
    /// uploaded (retrying), deletes its file, turns its card into the link, pings
    /// the member and refreshes the panel. If it can't be marked, the YouTube id is
    /// kept on the row (still locked), so a later publish or a restart finishes it
    /// without a second upload. True when it was marked uploaded. Never throws.
    /// </summary>
    private async Task<bool> FinishPublishedAsync(VideoSubmission row, string youtubeId)
    {
        var (completedOk, file) = await TryWithRetriesAsync(
            () => InQueueLockAsync(db => VideoQueueStore.CompleteAsync(db, row.Id, youtubeId, DateTime.UtcNow)),
            3, "Marking queued video {RowId} uploaded", row.Id);
        if (completedOk && file is null)
            _logger.LogWarning(
                "Queued video {RowId} (YouTube {YouTubeId}) wasn't locked in the queue any more, so it wasn't marked uploaded",
                row.Id, youtubeId);

        if (!completedOk && row.YouTubeVideoId is null)
        {
            var (recordedOk, recorded) = await TryWithRetriesAsync(
                () => InQueueLockAsync(db => VideoQueueStore.RecordYouTubeIdAsync(db, row.Id, youtubeId)),
                3, "Saving the YouTube id of queued video {RowId}", row.Id);
            if (recordedOk && recorded)
                _logger.LogError(
                    "Queued video {RowId} is on YouTube as {YouTubeId} but couldn't be marked uploaded; its id is saved " +
                    "and it stays locked, so the next publish or a restart finishes it", row.Id, youtubeId);
            else
                _logger.LogError(
                    "Queued video {RowId} is on YouTube as {YouTubeId} but couldn't be marked uploaded or have its id saved; " +
                    "its file is deleted so it can't go up twice", row.Id, youtubeId);
        }

        // Whatever happened above, the clip is on YouTube: its file is never uploaded again.
        DeleteQueuedFiles(row);

        try
        {
            if (await FetchMessageAsync(row.ChannelId, row.MessageId) is IUserMessage card)
                await RefreshButtonsAsync(card);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update the card of queued video {RowId} after its upload", row.Id);
        }
        await PingPosterAsync(row.Id);
        await TryRefreshPanelsAsync();
        return completedOk && file is not null;
    }

    /// <summary>
    /// The queued clip's file: where the row says, or, when the queue folder has
    /// moved since, <c>{rowId}{ext}</c> in the current folder. Null when neither exists.
    /// </summary>
    private string? ResolveQueuedFile(VideoSubmission row) => ResolveQueuedFile(row.Id, row.QueuedFilePath);

    private string? ResolveQueuedFile(int rowId, string? storedPath)
    {
        if (storedPath is not null && File.Exists(storedPath)) return storedPath;
        var moved = Path.Combine(QueueDirectory(), rowId + Path.GetExtension(storedPath ?? ""));
        return File.Exists(moved) ? moved : null;
    }

    /// <summary>Deletes a queued clip's file wherever it is (see <see cref="ResolveQueuedFile(VideoSubmission)"/>).</summary>
    private void DeleteQueuedFiles(VideoSubmission row) => DeleteQueuedFiles(row.Id, row.QueuedFilePath);

    private void DeleteQueuedFiles(int rowId, string? storedPath)
    {
        TryDeleteFile(storedPath);
        TryDeleteFile(ResolveQueuedFile(rowId, storedPath));
    }

    // ─── Schedule ────────────────────────────────────────────────────

    /// <summary>
    /// The daily slot times: the Media Team's (<see cref="BotState.YouTubeScheduleTimes"/>),
    /// else <see cref="BotConfig.YouTubeScheduleDefaultTimes"/>, else 11:00 and 19:00.
    /// A value that can't be read is logged and skipped.
    /// </summary>
    internal async Task<IReadOnlyList<TimeOnly>> ScheduleTimesAsync()
    {
        string? stored;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
            stored = await db.BotStates.AsNoTracking().Select(s => s.YouTubeScheduleTimes).FirstOrDefaultAsync();
        }
        if (stored is not null)
        {
            if (UploadSchedule.TryParse(stored, out var times, out var error)) return times;
            _logger.LogWarning("The saved upload schedule \"{Schedule}\" can't be read ({Error}); using the default times", stored, error);
        }

        var defaults = string.Join(", ", _config.YouTubeScheduleDefaultTimes ?? []);
        if (UploadSchedule.TryParse(defaults, out var configured, out var configError)) return configured;
        _logger.LogWarning("YouTubeScheduleDefaultTimes \"{Schedule}\" can't be read ({Error}); using 11:00 and 19:00",
            defaults, configError);
        return [new TimeOnly(11, 0), new TimeOnly(19, 0)];
    }

    /// <summary>The zone slot times are read in: <see cref="BotConfig.YouTubeScheduleTimeZone"/>, else America/New_York.</summary>
    internal TimeZoneInfo ScheduleZone => _scheduleZone ??= FindScheduleZone();

    private TimeZoneInfo FindScheduleZone()
    {
        var id = _config.YouTubeScheduleTimeZone;
        if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone is not null)
            return zone;
        _logger.LogWarning("YouTubeScheduleTimeZone \"{Zone}\" wasn't found; using America/New_York", id);
        return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    }

    /// <summary>
    /// The slot a clip goes up at: the one at <paramref name="position"/> in the
    /// guild's queue, or (null) a clip joining at the end. Clips uploading now take no slot.
    /// </summary>
    private async Task<DateTime> SlotForAsync(ulong guildId, int? position)
    {
        List<VideoSubmission> queue;
        using (var scope = _services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
            queue = await VideoQueueStore.ListAsync(db, guildId);
        }
        var slotIndex = VideoQueueStore.SlotIndex(queue, position ?? queue.Count + 1);
        return (await NextSlotsAsync(slotIndex + 1))[slotIndex];
    }

    /// <summary>The next <paramref name="count"/> slots from now, in UTC; queue entry n goes up at the n-th.</summary>
    internal async Task<IReadOnlyList<DateTime>> NextSlotsAsync(int count)
    {
        var times = await ScheduleTimesAsync();
        return UploadSchedule.SlotsAfter(DateTime.UtcNow, times, ScheduleZone).Take(Math.Max(count, 0)).ToList();
    }

    // ─── Restart recovery ────────────────────────────────────────────

    /// <summary>
    /// After a restart: lifts the locks of slot uploads the restart cut off (those
    /// clips stay queued and are tried again), then finishes clips that reached
    /// YouTube but weren't marked uploaded. Never throws.
    /// </summary>
    private async Task RecoverQueueAsync()
    {
        try
        {
            var unlocked = await InQueueLockAsync(VideoQueueStore.UnlockAllAsync);
            if (unlocked > 0)
                _logger.LogWarning("Unlocked {Count} queued video(s) whose upload was cut off by a restart; they stay queued", unlocked);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not unlock queued videos after a restart");
        }
        finally
        {
            _queueRecovered.TrySetResult();
        }

        try
        {
            List<VideoSubmission> onYouTube;
            using (var scope = _services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
                onYouTube = await VideoQueueStore.ListAlreadyOnYouTubeAsync(db);
            }
            foreach (var row in onYouTube)
            {
                _logger.LogWarning("Queued video {RowId} reached YouTube as {YouTubeId} before the restart; marking it uploaded",
                    row.Id, row.YouTubeVideoId);
                await FinishPublishedAsync(row, row.YouTubeVideoId!);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not finish queued videos already on YouTube after a restart");
        }
    }

    /// <summary>
    /// Deletes files in the queue folder named after a row id that isn't queued
    /// (<c>{rowId}{ext}</c>). Matching by id, not path, keeps the files queued rows
    /// still own after the folder moved; other files are left alone. Never throws.
    /// </summary>
    private async Task DeleteOrphanQueueFilesAsync()
    {
        try
        {
            var dir = QueueDirectory();
            if (!Directory.Exists(dir)) return;

            HashSet<int> queued;
            using (var scope = _services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
                queued = (await db.VideoSubmissions.AsNoTracking()
                    .Where(v => v.Status == VideoSubmissionStatus.Queued)
                    .Select(v => v.Id)
                    .ToListAsync()).ToHashSet();
            }

            var deleted = 0;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    continue;
                // A file written since this run started may be a clip joining the queue right now.
                if (queued.Contains(id) || File.GetLastWriteTimeUtc(file) >= _startedUtc) continue;
                if (TryDeleteFile(file)) deleted++;
            }
            if (deleted > 0) _logger.LogInformation("Deleted {Count} video queue file(s) no queued clip uses", deleted);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clean up the video queue folder");
        }
    }

    // ─── Helpers ─────────────────────────────────────────────────────

    /// <summary>Where queued clips are kept: <see cref="BotConfig.VideoQueueDirectory"/>, else data/video-queue.</summary>
    private string QueueDirectory() => Path.GetFullPath(string.IsNullOrWhiteSpace(_config.VideoQueueDirectory)
        ? Path.Combine(AppContext.BaseDirectory, "data", "video-queue")
        : _config.VideoQueueDirectory);

    /// <summary>Runs a queue store call inside the queue lock, with its own database scope.</summary>
    private async Task<T> InQueueLockAsync<T>(Func<BotDbContext, Task<T>> work, CancellationToken ct = default)
    {
        await _queueLock.WaitAsync(ct);
        try
        {
            using var scope = _services.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<BotDbContext>());
        }
        finally
        {
            _queueLock.Release();
        }
    }

    /// <summary>
    /// Runs a database step up to <paramref name="attempts"/> times, a second or two
    /// apart (SQLite can be briefly busy). <paramref name="what"/> is a log template
    /// with one placeholder, for <paramref name="subject"/>. Never throws.
    /// </summary>
    private async Task<(bool Ok, T Value)> TryWithRetriesAsync<T>(
        Func<Task<T>> work, int attempts, string what, object subject)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return (true, await work());
            }
            catch (Exception ex) when (attempt < attempts)
            {
                _logger.LogWarning(ex, what + " failed (attempt {Attempt}); retrying", subject, attempt);
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, what + " failed after {Attempts} attempts", subject, attempt);
                return (false, default!);
            }
        }
    }

    /// <summary>
    /// Releases a claimed clip nobody went on to upload (no pick in time, or the choice
    /// couldn't be offered again): back to Pending, or OriginalDeleted when the member's
    /// post is confirmed gone, as <see cref="ReleaseFailedClaimAsync"/> decides. The card
    /// is redrawn, or withdrawn for a deleted post. Released is false (logged) when the
    /// release couldn't be saved.
    /// </summary>
    private async Task<(bool Released, bool OriginalDeleted)> ReleaseUnusedClaimAsync(
        ulong messageId, int index, string reason, IUserMessage? reply)
    {
        var originalDeleted = false;
        try
        {
            if (await LoadAsync(messageId, index) is { OriginalChannelId: { } originalChannelId } row)
                originalDeleted = await OriginalConfirmedGoneAsync(originalChannelId, row.OriginalMessageId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check the original post of upload message {MessageId} attachment {Index}", messageId, index);
        }

        var released = await TryReleaseClaimAsync(messageId, index, reason, originalDeleted);
        if (reply is not null)
        {
            if (released && originalDeleted) await WithdrawOrRedrawAsync(reply);
            else await RefreshButtonsAsync(reply);
        }
        return (released, originalDeleted);
    }

    /// <summary>Releases a claimed clip (to Pending, or OriginalDeleted), retrying once. False (logged) when it couldn't.</summary>
    private async Task<bool> TryReleaseClaimAsync(ulong messageId, int index, string reason, bool originalDeleted)
    {
        var (ok, _) = await TryWithRetriesAsync(async () =>
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
            return await VideoSubmissionStore.ReleaseFailedUploadAsync(db, messageId, index, reason, originalDeleted);
        }, 2, "Releasing the claim on upload message {MessageId}", messageId);
        return ok;
    }

    private async Task<VideoSubmission?> LoadByIdAsync(int rowId)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        return await db.VideoSubmissions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == rowId);
    }

    /// <summary>Deletes a file if it exists; false (logged) when it couldn't.</summary>
    private bool TryDeleteFile(string? path)
    {
        if (path is null) return true;
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not delete video queue file {Path}", path);
            return false;
        }
    }
}
