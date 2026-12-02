using System.Globalization;
using ClanGuardBot.Data;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Handlers;

/// <summary>
/// The queue channel (<see cref="BotConfig.VideoQueueChannelId"/>): the Media and
/// Queue panels (<see cref="VideoQueuePanel"/>), the private controls a pick opens,
/// and the schedule editor (Edit schedule, or <c>/youtube schedule</c>).
///
/// Both panels are edited in place, or posted again (id kept on <see cref="BotState"/>)
/// when missing or deleted, on Ready and after every queue or schedule change.
///
/// Every control is Media Team only and re-checks the clip: one that left the queue
/// or is uploading now changes nothing. Queue writes take the queue lock around the
/// store call only; Publish now runs <see cref="PublishQueuedAsync"/>, which takes it itself.
/// </summary>
public sealed partial class VideoRepostHandler
{
    internal const string YouTubeCommandName = "youtube";
    private const string ScheduleSubcommand = "schedule";
    private const string LivePingSubcommand = "live-ping";
    private const string LivePingOption = "on";

    private const string StaleControlMessage = "That clip isn't in the queue any more (or it's uploading right now).";

    private const string InvalidControlMessage = "That control isn't valid any more.";

    // Serializes panel edits: two refreshes can't both post a missing panel, and the
    // content is built inside, so the last edit always shows the latest state.
    private readonly SemaphoreSlim _panelLock = new(1, 1);

    /// <summary><c>/youtube schedule</c>: shows the schedule and the next slots, with an Edit button.</summary>
    public static SlashCommandProperties BuildYouTubeCommand() =>
        new SlashCommandBuilder()
            .WithName(YouTubeCommandName)
            .WithDescription("YouTube uploads (Media Team)")
            .AddOption(new SlashCommandOptionBuilder()
                .WithName(ScheduleSubcommand)
                .WithDescription("Show or change the daily times queued clips go up on YouTube")
                .WithType(ApplicationCommandOptionType.SubCommand))
            .AddOption(new SlashCommandOptionBuilder()
                .WithName(LivePingSubcommand)
                .WithDescription("Turn the \"your clip is live\" message to members on or off")
                .WithType(ApplicationCommandOptionType.SubCommand)
                .AddOption(LivePingOption, ApplicationCommandOptionType.Boolean,
                    "True to tell members when their clip is live, false to stop", isRequired: true))
            .Build();

    // ─── Panels ──────────────────────────────────────────────────────

    /// <summary>Refreshes the Queue panel, posting it when missing. Off when there is no queue channel.</summary>
    internal async Task RefreshQueuePanelAsync()
    {
        if (_config.VideoQueueChannelId == 0 || _client?.GetHomeGuild(_config) is not { } guild) return;

        await UpsertPanelAsync("queue",
            s => s.VideoQueuePanelMessageId, (s, id) => s.VideoQueuePanelMessageId = id,
            async () =>
            {
                var (queue, slots) = await QueueSnapshotAsync(guild.Id);
                return VideoQueuePanel.BuildQueue(queue, slots, ScheduleZone);
            },
            skipWhenSameContent: false);
    }

    /// <summary>Refreshes the Media panel, posting it when missing. Off when there is no queue channel.</summary>
    internal async Task RefreshMediaPanelAsync()
    {
        if (_config.VideoQueueChannelId == 0 || _client?.GetHomeGuild(_config) is not { } guild) return;

        await UpsertPanelAsync("media",
            s => s.MediaPanelMessageId, (s, id) => s.MediaPanelMessageId = id,
            async () =>
            {
                var times = await ScheduleTimesAsync();
                bool inviteFound, livePing;
                VideoSubmission? next;
                using (var scope = _services.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
                    inviteFound = await YouTubeInvite.FindUrlAsync(db, guild.Id, _config.YouTubeInviteLabel) is not null;
                    next = await VideoQueueStore.NextToUploadAsync(db, guild.Id);
                    livePing = await LivePingSetting.IsOnAsync(db);
                }
                return VideoQueuePanel.BuildMediaPanel(times, inviteFound, MediaPanelProblem(next),
                    _config.YouTubeInviteLabel, _config.YouTubeFallbackInviteUrl, livePing,
                    UploadSchedule.ZoneName(ScheduleZone));
            },
            // Its button never changes, so an unchanged text needs no edit.
            skipWhenSameContent: true);
    }

    /// <summary>
    /// What's wrong, for the Media panel's status line: the next clip to upload failed
    /// its last try, low disk. Null when nothing.
    /// </summary>
    private string? MediaPanelProblem(VideoSubmission? next)
    {
        var problems = new List<string>();
        if (next is { QueueUploadAttempts: > 0, SlotUploadStartedUtc: null })
        {
            var title = string.IsNullOrWhiteSpace(next.Title) ? "the next clip" : $"\"{next.Title.Trim()}\"";
            var error = string.IsNullOrWhiteSpace(next.LastError) ? "" : $" ({next.LastError.Trim().TrimEnd('.')})";
            problems.Add($"⚠️ The last upload of {title} failed{error}. It stays first in line.");
        }
        if (!HasRoomToQueue(QueueDirectory()))
            problems.Add($"⚠️ Less than {_config.VideoQueueMinFreeDiskGb} GB free on the server, so clips can't be queued (Publish now still works).");
        return problems.Count == 0 ? null : string.Join("\n", problems);
    }

    /// <summary>Posts <paramref name="text"/> in the queue channel, mentioning nobody. Never throws.</summary>
    internal async Task PostQueueNoticeAsync(string text)
    {
        try
        {
            if (_client?.GetChannel(_config.VideoQueueChannelId) is not IMessageChannel channel)
            {
                _logger.LogWarning("Video queue channel {ChannelId} not found, so this notice wasn't posted: {Notice}",
                    _config.VideoQueueChannelId, text);
                return;
            }
            await channel.SendMessageAsync(text, allowedMentions: AllowedMentions.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't post a notice in the video queue channel: {Notice}", text);
        }
    }

    /// <summary>Both panels, logging rather than throwing.</summary>
    private async Task TryRefreshPanelsAsync()
    {
        try
        {
            await RefreshQueuePanelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh the video queue panel");
        }
        try
        {
            await RefreshMediaPanelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh the Media Team panel");
        }
    }

    /// <summary>
    /// Edits the panel whose id <paramref name="getId"/> reads, or posts it and stores
    /// the new id when there is none or Discord confirms it's gone. A failed check
    /// throws rather than post a second panel.
    /// </summary>
    private async Task UpsertPanelAsync(
        string name, Func<BotState, ulong?> getId, Action<BotState, ulong> setId,
        Func<Task<(string Content, MessageComponent Components)>> build, bool skipWhenSameContent)
    {
        if (_client?.GetChannel(_config.VideoQueueChannelId) is not ITextChannel channel)
        {
            _logger.LogWarning("Video queue channel {ChannelId} not found or not a text channel; the {Panel} panel wasn't updated",
                _config.VideoQueueChannelId, name);
            return;
        }

        await _panelLock.WaitAsync();
        try
        {
            var (content, components) = await build();

            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
            var state = await db.BotStates.FirstOrDefaultAsync();
            if (state is not null && getId(state) is { } id
                && await FetchMessageAsync(channel.Id, id) is IUserMessage existing)
            {
                if (skipWhenSameContent && existing.Content == content) return;
                await existing.ModifyAsync(p =>
                {
                    p.Content = content;
                    p.Components = components;
                    p.AllowedMentions = AllowedMentions.None;
                });
                return;
            }

            var posted = await channel.SendMessageAsync(content, components: components, allowedMentions: AllowedMentions.None);
            if (state is null)
            {
                state = new BotState();
                db.BotStates.Add(state);
            }
            setId(state, posted.Id);
            await db.SaveChangesAsync();
            _logger.LogInformation("Posted the video {Panel} panel as message {MessageId}", name, posted.Id);
        }
        finally
        {
            _panelLock.Release();
        }
    }

    /// <summary>The guild's queue, and enough upcoming slots for every unlocked clip (at least two, for the header).</summary>
    private async Task<(List<VideoSubmission> Queue, IReadOnlyList<DateTime> Slots)> QueueSnapshotAsync(ulong guildId)
    {
        List<VideoSubmission> queue;
        using (var scope = _services.CreateScope())
        {
            queue = await VideoQueueStore.ListAsync(scope.ServiceProvider.GetRequiredService<BotDbContext>(), guildId);
        }
        var unlocked = queue.Count(v => v.SlotUploadStartedUtc == null);
        return (queue, await NextSlotsAsync(Math.Max(unlocked, 2)));
    }

    // ─── Interactions ────────────────────────────────────────────────

    private Task OnSelectMenuExecuted(SocketMessageComponent component)
    {
        var customId = component.Data.CustomId ?? string.Empty;
        if (customId != VideoQueuePanel.PickId) return Task.CompletedTask;

        _ = Task.Run(() => RunInteractionAsync(component, customId, () => HandlePickAsync(component)));
        return Task.CompletedTask;
    }

    private Task OnSlashCommandExecuted(SocketSlashCommand command)
    {
        if (command.Data.Name != YouTubeCommandName) return Task.CompletedTask;

        _ = Task.Run(() => RunInteractionAsync(command, "/" + YouTubeCommandName, () => HandleYouTubeCommandAsync(command)));
        return Task.CompletedTask;
    }

    /// <summary>Media Team only (<see cref="CanUpload"/>): true, after telling the user, when they aren't.</summary>
    private async Task<bool> RefuseNonMediaTeamAsync(SocketInteraction interaction)
    {
        if (interaction.User is SocketGuildUser user && CanUpload(user)) return false;
        await interaction.RespondAsync(NotAllowedMessage(), ephemeral: true, allowedMentions: AllowedMentions.None);
        return true;
    }

    private async Task HandleYouTubeCommandAsync(SocketSlashCommand command)
    {
        var sub = command.Data.Options.FirstOrDefault();
        if (sub?.Name is not (ScheduleSubcommand or LivePingSubcommand))
        {
            _logger.LogWarning("Unknown /youtube subcommand {Subcommand}", sub?.Name);
            await command.RespondAsync("That command isn't available any more.", ephemeral: true);
            return;
        }
        if (await RefuseNonMediaTeamAsync(command)) return;

        if (sub.Name == LivePingSubcommand)
        {
            await SetLivePingAsync(command, sub.Options.FirstOrDefault(o => o.Name == LivePingOption)?.Value is true);
            return;
        }

        var (content, components) = VideoQueuePanel.BuildScheduleReply(
            await ScheduleTimesAsync(), await NextSlotsAsync(3), ScheduleZone);
        await command.RespondAsync(content, components: components, ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    /// <summary><c>/youtube live-ping</c>: saves the switch, confirms privately and updates the Media panel.</summary>
    private async Task SetLivePingAsync(SocketSlashCommand command, bool on)
    {
        await command.DeferAsync(ephemeral: true);
        using (var scope = _services.CreateScope())
            await LivePingSetting.SetAsync(scope.ServiceProvider.GetRequiredService<BotDbContext>(), on);
        _logger.LogInformation("{User} turned the YouTube live ping {State}", command.User.Username, on ? "on" : "off");

        await command.FollowupAsync(on
                ? "Live ping is **on**: members are told when their clip is live on YouTube."
                : "Live ping is **off**: members aren't told when their clip goes live.",
            ephemeral: true, allowedMentions: AllowedMentions.None);
        await TryRefreshPanelsAsync();
    }

    /// <summary>A pick from the Queue panel: the clip's line and, unless it's uploading now, its controls.</summary>
    private async Task HandlePickAsync(SocketMessageComponent component)
    {
        if (await RefuseNonMediaTeamAsync(component)) return;
        if (!int.TryParse(component.Data.Values?.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var rowId))
        {
            _logger.LogWarning("Malformed queue pick: {Values}", string.Join(",", component.Data.Values ?? []));
            await component.RespondAsync(InvalidControlMessage, ephemeral: true);
            return;
        }

        await component.DeferAsync(ephemeral: true);
        await ShowPickedAsync(component, rowId);
        // Redrawing the panel clears the pick, so the same clip can be picked again.
        try
        {
            await RefreshQueuePanelAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh the video queue panel");
        }
    }

    private async Task ShowPickedAsync(SocketMessageComponent component, int rowId)
    {
        var row = await LoadByIdAsync(rowId);
        if (row is not { Status: VideoSubmissionStatus.Queued })
        {
            await TryFollowupAsync(component, StaleControlMessage);
            return;
        }

        var (queue, slots) = await QueueSnapshotAsync(row.GuildId);
        var entry = VideoQueuePanel.AssignSlots(queue, slots).FirstOrDefault(e => e.Row.Id == rowId);
        if (entry.Row is null)
        {
            await TryFollowupAsync(component, StaleControlMessage);
            return;
        }

        var line = VideoQueuePanel.EntryLine(entry.Row, entry.Row.QueuePosition ?? 0, entry.Slot, ScheduleZone, entry.Locked);
        if (entry.Locked)
            await component.FollowupAsync($"{line}\nIt's uploading right now, so it can't be changed.",
                ephemeral: true, allowedMentions: AllowedMentions.None);
        else
            await component.FollowupAsync(line, components: VideoQueuePanel.Controls(rowId),
                ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    /// <summary>Edit schedule, and the queue controls (<c>vidq:{action}:{rowId}</c>).</summary>
    private async Task HandleQueueButtonAsync(SocketMessageComponent component, string customId)
    {
        if (await RefuseNonMediaTeamAsync(component)) return;

        if (customId == VideoQueuePanel.ScheduleButtonId)
        {
            await component.RespondWithModalAsync(await BuildScheduleFormAsync());
            return;
        }
        if (!VideoQueuePanel.TryParseControl(customId, out var action, out var rowId))
        {
            _logger.LogWarning("Malformed queue control customId: {CustomId}", customId);
            await component.RespondAsync(InvalidControlMessage, ephemeral: true);
            return;
        }

        switch (action)
        {
            case "up":     await MoveQueuedAsync(component, rowId, QueueMove.Up);   break;
            case "down":   await MoveQueuedAsync(component, rowId, QueueMove.Down); break;
            case "top":    await MoveQueuedAsync(component, rowId, QueueMove.Top);  break;
            case "now":    await PublishFromQueueAsync(component, rowId);           break;
            case "pull":   await OfferPullAsync(component, rowId);                  break;
            case "pullok": await PullAsync(component, rowId);                       break;
        }
    }

    /// <summary>Queued and not uploading now: the only state the controls act on.</summary>
    private static bool IsControllable(VideoSubmission? row) =>
        row is { Status: VideoSubmissionStatus.Queued, SlotUploadStartedUtc: null };

    private async Task MoveQueuedAsync(SocketMessageComponent component, int rowId, QueueMove move)
    {
        await component.DeferAsync(ephemeral: true);
        var moved = await InQueueLockAsync(db => VideoQueueStore.MoveAsync(db, rowId, move));
        var row = await LoadByIdAsync(rowId);
        if (!moved)
        {
            // Still controllable means it's already as far as it can go that way.
            await TryFollowupAsync(component, IsControllable(row) ? "It can't move any further that way." : StaleControlMessage);
            return;
        }

        _logger.LogInformation("Queued video {RowId} moved {Move} by {User}", rowId, move, component.User.Username);
        await TryFollowupAsync(component, row?.QueuePosition is { } position ? $"Moved to #{position}." : "Moved.");
        await TryRefreshPanelsAsync();
    }

    /// <summary>Publish now from the queue: uploads the kept file at once, outside the schedule.</summary>
    private async Task PublishFromQueueAsync(SocketMessageComponent component, int rowId)
    {
        var row = await LoadByIdAsync(rowId);
        if (!IsControllable(row))
        {
            await component.RespondAsync(StaleControlMessage, ephemeral: true);
            return;
        }
        if (!_youtube.IsConfigured)
        {
            await component.RespondAsync(YouTubeNotConfiguredMessage, ephemeral: true);
            return;
        }

        // An upload takes minutes: acknowledge first.
        await component.DeferAsync(ephemeral: true);
        await TryFollowupAsync(component, $"Uploading \"{VideoQueuePanel.TitleOf(row!)}\" to YouTube now…");
        _logger.LogInformation("Queued video {RowId} published now by {User}", rowId, component.User.Username);

        // Takes the queue lock itself, so it must not be held here.
        var published = await PublishQueuedAsync(rowId, CancellationToken.None);

        var after = await LoadByIdAsync(rowId);
        var result = published
            ? after is { Status: VideoSubmissionStatus.Uploaded, YouTubeVideoId: not null }
                ? $"It's live: {VideoUploadCard.YouTubeUrl(after)}"
                : "It's on YouTube."
            : after switch
            {
                { Status: VideoSubmissionStatus.OriginalDeleted } =>
                    "The original post was deleted, so it left the queue instead.",
                { Status: VideoSubmissionStatus.Pending, LastError: QueuedFileMissingReason } =>
                    QueuedFileMissingNotice(VideoQueuePanel.TitleOf(row!)),
                { Status: VideoSubmissionStatus.Queued, SlotUploadStartedUtc: null } a when a.QueueUploadAttempts > row!.QueueUploadAttempts =>
                    $"The upload failed{(string.IsNullOrWhiteSpace(a.LastError) ? "" : $" ({a.LastError.Trim().TrimEnd('.')})")}. It stays in the queue.",
                { Status: VideoSubmissionStatus.Queued, SlotUploadStartedUtc: null } =>
                    "It couldn't be published right now. It stays in the queue.",
                _ => StaleControlMessage,
            };
        await TryFollowupAsync(component, result);
    }

    private async Task OfferPullAsync(SocketMessageComponent component, int rowId)
    {
        var row = await LoadByIdAsync(rowId);
        if (!IsControllable(row))
        {
            await component.RespondAsync(StaleControlMessage, ephemeral: true);
            return;
        }
        await component.RespondAsync(
            $"Pull \"{VideoQueuePanel.TitleOf(row!)}\" out of the queue? Its kept file is deleted and its Upload button comes back.",
            components: VideoQueuePanel.ConfirmPull(rowId), ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    /// <summary>Pull, confirmed: back to Pending, its file deleted, its Upload button live again.</summary>
    private async Task PullAsync(SocketMessageComponent component, int rowId)
    {
        await component.DeferAsync(ephemeral: true);
        var row = await LoadByIdAsync(rowId);
        var file = IsControllable(row)
            ? await InQueueLockAsync(db => VideoQueueStore.RemoveAsync(db, rowId, VideoSubmissionStatus.Pending))
            : null;
        if (row is null || file is null)
        {
            await TryFollowupAsync(component, StaleControlMessage);
            return;
        }

        _logger.LogInformation("Queued video {RowId} pulled by {User}", rowId, component.User.Username);
        DeleteQueuedFiles(row);
        try
        {
            if (await FetchMessageAsync(row.ChannelId, row.MessageId) is IUserMessage card)
                await RefreshButtonsAsync(card);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update the card of pulled video {RowId}", rowId);
        }
        await TryFollowupAsync(component, "Pulled. Its Upload button is live again.");
        await TryRefreshPanelsAsync();
    }

    // ─── Schedule editor ─────────────────────────────────────────────

    private async Task<Modal> BuildScheduleFormAsync() =>
        new ModalBuilder()
            .WithTitle("Upload schedule")
            .WithCustomId(VideoQueuePanel.ScheduleFormId)
            .AddTextInput(label: VideoQueuePanel.ScheduleInputLabel(UploadSchedule.ZoneName(ScheduleZone)),
                customId: VideoQueuePanel.ScheduleInputId,
                style: TextInputStyle.Short, placeholder: "11:00, 19:00", minLength: 1, maxLength: 100, required: true,
                value: UploadSchedule.Format(await ScheduleTimesAsync()))
            .Build();

    /// <summary>The schedule form: saved and both panels refreshed, or refused with the old schedule kept.</summary>
    private async Task HandleScheduleFormAsync(SocketModal modal)
    {
        if (await RefuseNonMediaTeamAsync(modal)) return;

        var text = modal.Data.Components.FirstOrDefault(c => c.CustomId == VideoQueuePanel.ScheduleInputId)?.Value ?? "";
        if (!UploadSchedule.TryParse(text, out var times, out var error))
        {
            await modal.RespondAsync($"{error} The schedule wasn't changed.", ephemeral: true);
            return;
        }

        await modal.DeferAsync(ephemeral: true);
        await SaveScheduleAsync(times);
        _logger.LogInformation("Upload schedule set to {Schedule} by {User}", UploadSchedule.Format(times), modal.User.Username);

        var zone = ScheduleZone;
        var next = UploadSchedule.SlotsAfter(DateTime.UtcNow, times, zone).Take(3).Select(s => UploadSchedule.FormatSlot(s, zone));
        var schedule = string.Join(", ", times.Select(t => t.ToString("h:mm tt", CultureInfo.InvariantCulture)));
        await TryFollowupAsync(modal, $"Schedule saved: {schedule} {UploadSchedule.ZoneName(zone)}. Next slots: {string.Join(", ", next)}.");
        await TryRefreshPanelsAsync();
    }

    /// <summary>
    /// Stores the schedule. The handled-slot marker moves up to the new schedule's
    /// latest passed slot in the same save, so the edit never counts as a missed
    /// slot, even after a restart (see <see cref="VideoQueueService.RebaseAfterEdit"/>).
    /// </summary>
    private async Task SaveScheduleAsync(IReadOnlyList<TimeOnly> times)
    {
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        var state = await db.BotStates.FirstOrDefaultAsync();
        if (state is null)
        {
            state = new BotState();
            db.BotStates.Add(state);
        }

        state.YouTubeScheduleTimes = UploadSchedule.Format(times);
        if (state.LastQueueSlotUtc is { } last)
            state.LastQueueSlotUtc = VideoQueueService.RebaseAfterEdit(
                DateTime.SpecifyKind(last, DateTimeKind.Utc), DateTime.UtcNow, times, ScheduleZone);
        await db.SaveChangesAsync();
        ScheduleEdited.Signal();
    }
}
