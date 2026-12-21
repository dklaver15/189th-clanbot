using ClanGuardBot.Data;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Handlers;

/// <summary>
/// Gray Zone Warfare task tracker, open to everyone in the GZW channel:
///
///   /gzw-tasks    — your tasks (or another member's) by region; only you see the reply.
///   /gzw-squad-up — a public squad post for a task, or the tasks most members need.
///
/// Tasks are marked with the buttons on /gzw-task. A squad post pings the members
/// who need that task, once. A join pings the leader, and filling the squad pings
/// all of it. Members can turn every one of these pings off in /gzw-tasks.
/// </summary>
public sealed class GzwTrackerHandler
{
    public const string ListCommandName = "gzw-tasks";
    public const string SquadCommandName = "gzw-squad-up";

    private const string MemberOption = "member";
    private const string TaskOption = "task";
    private const int MaxPings = 50;
    private const string StillLoading = "The Gray Zone Warfare data isn't available right now. Try again in a minute.";

    // Leaves time to answer inside Discord's 3 seconds.
    private static readonly TimeSpan DataWait = TimeSpan.FromSeconds(2);

    private readonly GzwDataService _data;
    private readonly IServiceScopeFactory _scopes;
    private readonly BotConfig _config;
    private readonly ILogger<GzwTrackerHandler> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Joins already announced, by squad and member, so leaving and rejoining
    // doesn't ping again. Member 0 stands for the squad filling up.
    private readonly HashSet<(int SquadId, ulong UserId)> _announced = new();

    public GzwTrackerHandler(
        GzwDataService data, IServiceScopeFactory scopes, IOptions<BotConfig> config, ILogger<GzwTrackerHandler> logger)
    {
        _data = data;
        _scopes = scopes;
        _config = config.Value;
        _logger = logger;
    }

    public void Register(DiscordSocketClient client)
    {
        client.SlashCommandExecuted += command =>
            Run(command, command.Data.Name is ListCommandName or SquadCommandName, OnCommandAsync);
        client.ButtonExecuted += button =>
            Run(button, button.Data.CustomId.StartsWith(GzwTrackerEmbeds.IdPrefix, StringComparison.Ordinal), OnButtonAsync);
        client.SelectMenuExecuted += menu =>
            Run(menu, menu.Data.CustomId == GzwTrackerEmbeds.FinishId, OnFinishAsync);
        client.AutocompleteExecuted += OnAutocompleteAsync;
    }

    public static SlashCommandProperties BuildListCommand() =>
        new SlashCommandBuilder()
            .WithName(ListCommandName)
            .WithDescription("See the Gray Zone Warfare tasks you need, grouped by region")
            .AddOption(MemberOption, ApplicationCommandOptionType.User, "Whose tasks to show. Defaults to you.", isRequired: false)
            .Build();

    public static SlashCommandProperties BuildSquadCommand() =>
        new SlashCommandBuilder()
            .WithName(SquadCommandName)
            .WithDescription("Find clan members for a Gray Zone Warfare task")
            .AddOption(new SlashCommandOptionBuilder()
                .WithName(TaskOption)
                .WithDescription("Task name. Leave blank to see which tasks the most members need.")
                .WithType(ApplicationCommandOptionType.String)
                .WithRequired(false)
                .WithMaxLength(100)
                .WithAutocomplete(true))
            .Build();

    private Task Run<T>(T interaction, bool ours, Func<T, SocketGuildUser, Task> handle) where T : SocketInteraction
    {
        if (ours) _ = Task.Run(() => HandleAsync(interaction, handle));
        return Task.CompletedTask;
    }

    private async Task HandleAsync<T>(T interaction, Func<T, SocketGuildUser, Task> handle) where T : SocketInteraction
    {
        try
        {
            if (interaction.User is SocketGuildUser user) await handle(interaction, user);
            else await TellAsync(interaction, "This only works in the server.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GZW tracker interaction failed");
            try { await TellAsync(interaction, "Something went wrong with that. Try again in a bit."); }
            catch { /* interaction expired */ }
        }
    }

    private static Task TellAsync(SocketInteraction interaction, string text) =>
        interaction.HasResponded
            ? interaction.FollowupAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None)
            : interaction.RespondAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None);

    // ─── Commands ────────────────────────────────────────────────────────────

    private async Task OnCommandAsync(SocketSlashCommand command, SocketGuildUser user)
    {
        if (!await GzwChannel.CheckAsync(command, _config)) return;

        if (await LoadAsync(_data.GetTasksAsync()) is not { } tasks)
        {
            await TellAsync(command, StillLoading);
            return;
        }

        if (command.Data.Name == ListCommandName)
        {
            var member = command.Data.Options.FirstOrDefault()?.Value as IUser ?? user;
            var (embed, components) = await BuildListAsync(user, member, tasks);
            await command.RespondAsync(embed: embed, components: components, ephemeral: true);
            return;
        }

        var query = (command.Data.Options.FirstOrDefault()?.Value as string)?.Trim() ?? "";
        if (query.Length == 0)
        {
            var mostNeeded = GzwTrackerEmbeds.BuildMostNeeded(await NeededByMembersAsync(user.Guild), tasks);
            if (mostNeeded is not null) await command.RespondAsync(embed: mostNeeded, allowedMentions: AllowedMentions.None);
            else await TellAsync(command, "Nobody has marked a task yet. Look one up with `/gzw-task` and press **I need this**.");
            return;
        }

        var (task, problem) = GzwSearch.Resolve(tasks, query);
        if (task is null) await TellAsync(command, problem!);
        else await StartSquadAsync(command, user, task);
    }

    private async Task<(Embed Embed, MessageComponent? Components)> BuildListAsync(
        SocketGuildUser viewer, IUser member, IReadOnlyList<GzwTask> tasks)
    {
        var guild = viewer.Guild;
        var regions = await LoadAsync(_data.GetRegionsAsync()) ?? [];
        var needed = await NeededByMembersAsync(guild);

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        var marked = await GzwTrackerStore.ForMemberAsync(db, guild.Id, member.Id);

        var isSelf = member.Id == viewer.Id;
        var name = (member as IGuildUser)?.DisplayName ?? member.GlobalName ?? member.Username;
        var embed = GzwTrackerEmbeds.BuildList(
            isSelf ? "📋 Your GZW tasks" : $"📋 {name}'s GZW tasks",
            marked, tasks, regions,
            taskId => needed.Count(n => n.TaskId == taskId && n.UserId != member.Id));

        if (!isSelf) return (embed, null);
        var pingsOn = !(await GzwTrackerStore.PingsOffAsync(db, guild.Id)).Contains(member.Id);
        return (embed, GzwTrackerEmbeds.ListComponents(marked, pingsOn));
    }

    // ─── Buttons ─────────────────────────────────────────────────────────────

    private async Task OnButtonAsync(SocketMessageComponent button, SocketGuildUser user)
    {
        if (button.Data.CustomId.Split(':', 3) is not [_, var action, var value]) return;

        switch (action)
        {
            case "join" or "leave" or "close" when int.TryParse(value, out var squadId):
                await UpdateSquadAsync(button, user, action, squadId);
                return;
            case "pings":
                await WriteAsync(db => GzwTrackerStore.SetPingsAsync(db, user.Guild.Id, user.Id, on: value == "on"));
                await RefreshListAsync(button, user);
                return;
        }

        if (await LoadAsync(_data.GetTasksAsync()) is not { } tasks)
        {
            await TellAsync(button, StillLoading);
            return;
        }
        if (tasks.FirstOrDefault(t => t.Id == value) is not { } task)
        {
            await TellAsync(button, "The wiki doesn't list that task any more. Look it up again with `/gzw-task`.");
            return;
        }

        switch (action)
        {
            case "squad":
                await StartSquadAsync(button, user, task);
                break;
            case "need":
                await MarkAsync(button, user, task, GzwTaskStatus.Needed);
                break;
            case "done":
                await MarkAsync(button, user, task, GzwTaskStatus.Done);
                break;
        }
    }

    private async Task MarkAsync(SocketMessageComponent button, SocketGuildUser user, GzwTask task, GzwTaskStatus status)
    {
        var now = await WriteAsync(db => GzwTrackerStore.ToggleAsync(db, user.Guild.Id, user.Id, task, status, DateTime.UtcNow));
        var name = $"**{GzwEmbeds.Escape(task.Name)}**";

        if (now is null)
        {
            await TellAsync(button, $"Took {name} off your list.");
            return;
        }
        if (now == GzwTaskStatus.Done)
        {
            await TellAsync(button, $"Marked {name} as done. Press **Done** again to undo.");
            return;
        }

        var others = (await NeededByMembersAsync(user.Guild)).Count(n => n.TaskId == task.Id && n.UserId != user.Id);
        var company = others switch
        {
            0 => "Nobody else needs it yet.",
            1 => "1 other member needs it too. Press **Find squad** to ping them.",
            _ => $"{others} other members need it too. Press **Find squad** to ping them.",
        };
        await TellAsync(button, $"Added {name} to your list. {company}\nSee your list with `/gzw-tasks`, or press **I need this** again to undo.");
    }

    private async Task OnFinishAsync(SocketMessageComponent menu, SocketGuildUser user)
    {
        await WriteAsync(async db =>
        {
            await GzwTrackerStore.FinishAsync(db, user.Guild.Id, user.Id, menu.Data.Values, DateTime.UtcNow);
            return true;
        });
        await RefreshListAsync(menu, user);
    }

    private async Task RefreshListAsync(SocketMessageComponent component, SocketGuildUser user)
    {
        var (embed, components) = await BuildListAsync(user, user, await LoadAsync(_data.GetTasksAsync()) ?? []);
        await component.UpdateAsync(m => { m.Embed = embed; m.Components = components; });
    }

    // ─── Squads ──────────────────────────────────────────────────────────────

    private async Task StartSquadAsync(SocketInteraction interaction, SocketGuildUser user, GzwTask task)
    {
        var guild = user.Guild;
        var regions = await LoadAsync(_data.GetRegionsAsync()) ?? [];
        var needed = await NeededByMembersAsync(guild);

        await _gate.WaitAsync();
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
            var now = DateTime.UtcNow;

            if (await GzwTrackerStore.FindOpenSquadAsync(db, guild.Id, task.Id, now) is { } existing)
            {
                await TellAsync(interaction,
                    "There's already a squad for that task with room in it: " +
                    $"https://discord.com/channels/{guild.Id}/{existing.ChannelId}/{existing.MessageId}");
                return;
            }

            var pingsOff = await GzwTrackerStore.PingsOffAsync(db, guild.Id);
            var pings = await GzwTrackerStore.MayPingAsync(db, guild.Id, task.Id, user.Id, now)
                ? needed.Where(n => n.TaskId == task.Id && n.UserId != user.Id && !pingsOff.Contains(n.UserId))
                    .Select(n => n.UserId).Take(MaxPings).ToList()
                : [];

            var squad = await GzwTrackerStore.StartSquadAsync(
                db, guild.Id, interaction.ChannelId ?? 0, task, user.Id, now);

            try
            {
                await interaction.RespondAsync(
                    pings.Count == 0 ? null
                        : string.Join(' ', pings.Select(MentionUtils.MentionUser)) +
                          "\n-# You marked this task as needed. Turn these pings off in `/gzw-tasks`.",
                    embed: GzwTrackerEmbeds.BuildSquad(squad, task, [user.Id], regions, open: true),
                    components: GzwTrackerEmbeds.SquadButtons(squad, memberCount: 1, open: true),
                    allowedMentions: new AllowedMentions { UserIds = pings });
            }
            catch
            {
                await GzwTrackerStore.CloseAsync(db, squad, now);
                throw;
            }

            squad.MessageId = (await interaction.GetOriginalResponseAsync()).Id;
            await db.SaveChangesAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpdateSquadAsync(SocketMessageComponent button, SocketGuildUser user, string action, int squadId)
    {
        var tasks = await LoadAsync(_data.GetTasksAsync()) ?? [];
        var regions = await LoadAsync(_data.GetRegionsAsync()) ?? [];

        await _gate.WaitAsync();
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
            var now = DateTime.UtcNow;

            var squad = await db.GzwSquads.FirstOrDefaultAsync(s => s.Id == squadId && s.GuildId == user.Guild.Id);
            if (squad is null)
            {
                await TellAsync(button, "That squad is gone.");
                return;
            }

            string? problem = null;
            var joined = false;
            if (GzwTrackerStore.IsOpen(squad, now))
            {
                switch (action)
                {
                    case "join":
                        var result = await GzwTrackerStore.JoinAsync(db, squad, user.Id, now);
                        joined = result == GzwJoinResult.Joined;
                        problem = result switch
                        {
                            GzwJoinResult.AlreadyIn => "You're already in this squad.",
                            GzwJoinResult.Full => "This squad is full.",
                            _ => null,
                        };
                        break;
                    case "leave" when !await GzwTrackerStore.LeaveAsync(db, squad, user.Id, now):
                        problem = "You're not in this squad.";
                        break;
                    case "close":
                        var leader = (await GzwTrackerStore.SquadMembersAsync(db, squad.Id)).FirstOrDefault();
                        if (leader == user.Id || user.GuildPermissions.ManageMessages)
                            await GzwTrackerStore.CloseAsync(db, squad, now);
                        else
                            problem = "Only the squad leader can close this.";
                        break;
                }
            }

            if (problem is not null)
            {
                await TellAsync(button, problem);
                return;
            }

            var members = await GzwTrackerStore.SquadMembersAsync(db, squad.Id);
            var open = GzwTrackerStore.IsOpen(squad, now);
            var task = tasks.FirstOrDefault(t => t.Id == squad.TaskId) ?? new GzwTask(squad.TaskId, squad.TaskName);
            await button.UpdateAsync(m =>
            {
                m.Embed = GzwTrackerEmbeds.BuildSquad(squad, task, members, regions, open);
                m.Components = GzwTrackerEmbeds.SquadButtons(squad, members.Count, open);
            });

            if (joined) await AnnounceJoinAsync(db, button, user, squad, members);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task AnnounceJoinAsync(
        BotDbContext db, SocketMessageComponent button, SocketGuildUser user, GzwSquad squad, IReadOnlyList<ulong> members)
    {
        var isNews = _announced.Add((squad.Id, user.Id));
        if (members.Count >= GzwTrackerStore.SquadSize) isNews |= _announced.Add((squad.Id, 0));
        if (!isNews) return;

        var pingsOff = await GzwTrackerStore.PingsOffAsync(db, user.Guild.Id);
        if (GzwTrackerEmbeds.BuildJoinNotice(squad, members, user.Id, pingsOff, button.Message.GetJumpUrl()) is not { } notice)
            return;

        try
        {
            await button.FollowupAsync(notice.Text, allowedMentions: new AllowedMentions { UserIds = notice.Pings });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't announce a join to GZW squad {SquadId}", squad.Id);
        }
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Needed tasks of everyone still in the server.</summary>
    private async Task<List<GzwMemberTask>> NeededByMembersAsync(SocketGuild guild)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        return (await GzwTrackerStore.NeededAsync(db, guild.Id))
            .Where(n => guild.GetUser(n.UserId) is not null).ToList();
    }

    private Task WriteAsync(Func<BotDbContext, Task> write) =>
        WriteAsync(async db => { await write(db); return true; });

    private async Task<T> WriteAsync<T>(Func<BotDbContext, Task<T>> write)
    {
        await _gate.WaitAsync();
        try
        {
            using var scope = _scopes.CreateScope();
            return await write(scope.ServiceProvider.GetRequiredService<BotDbContext>());
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<IReadOnlyList<T>?> LoadAsync<T>(Task<IReadOnlyList<T>?> load)
    {
        try { return await load.WaitAsync(DataWait); }
        catch (TimeoutException) { return null; }
    }

    private Task OnAutocompleteAsync(SocketAutocompleteInteraction interaction)
    {
        if (interaction.Data.CommandName == SquadCommandName)
            _ = Task.Run(() => GzwCommandHandler.AnswerAsync(interaction, _data.GetTasksAsync(), _logger));
        return Task.CompletedTask;
    }
}
