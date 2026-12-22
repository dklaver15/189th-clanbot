using ClanGuardBot.Data;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Handlers;

/// <summary>
/// Gray Zone Warfare hideout planner, open to everyone in the GZW channel:
///
///   /gzw-hideout   — a station's upgrades with buttons to plan them, or, left
///                    blank, your plan and its shopping list (only you see that).
///   /gzw-materials — who needs a material and what it's for, or, left blank,
///                    what everyone's plans need together.
/// </summary>
public sealed class GzwHideoutHandler : GzwInteractionHandler
{
    public const string HideoutCommandName = "gzw-hideout";
    public const string MaterialsCommandName = "gzw-materials";

    public GzwHideoutHandler(
        GzwDataService data, IServiceScopeFactory scopes, IOptions<BotConfig> config, ILogger<GzwHideoutHandler> logger)
        : base(data, scopes, config, logger)
    {
    }

    public void Register(DiscordSocketClient client)
    {
        client.SlashCommandExecuted += command =>
            Run(command, command.Data.Name is HideoutCommandName or MaterialsCommandName, OnCommandAsync);
        client.ButtonExecuted += button =>
            Run(button, button.Data.CustomId.StartsWith(GzwHideoutEmbeds.PlanPrefix, StringComparison.Ordinal), OnPlanAsync);
        client.SelectMenuExecuted += menu =>
            Run(menu, menu.Data.CustomId == GzwHideoutEmbeds.BuiltId, OnBuiltAsync);
        client.AutocompleteExecuted += OnAutocompleteAsync;
    }

    public static SlashCommandProperties BuildHideoutCommand() =>
        Command(HideoutCommandName, "Plan your Gray Zone Warfare hideout upgrades and what they need",
            "station", "Station to look up. Leave blank for your plan and shopping list.");

    public static SlashCommandProperties BuildMaterialsCommand() =>
        Command(MaterialsCommandName, "See who in the clan needs a Gray Zone Warfare hideout material",
            "material", "Material to look up. Leave blank for everything the clan needs.");

    private static SlashCommandProperties Command(string name, string description, string option, string optionDescription) =>
        new SlashCommandBuilder()
            .WithName(name)
            .WithDescription(description)
            .AddOption(new SlashCommandOptionBuilder()
                .WithName(option)
                .WithDescription(optionDescription)
                .WithType(ApplicationCommandOptionType.String)
                .WithRequired(false)
                .WithMaxLength(100)
                .WithAutocomplete(true))
            .Build();

    private async Task OnCommandAsync(SocketSlashCommand command, SocketGuildUser user)
    {
        if (!await GzwChannel.CheckAsync(command, Config)) return;

        if (await LoadAsync(Data.GetUpgradesAsync()) is not { } upgrades)
        {
            await TellAsync(command, StillLoading);
            return;
        }

        var query = (command.Data.Options.FirstOrDefault()?.Value as string)?.Trim() ?? "";
        if (command.Data.Name == HideoutCommandName) await ShowHideoutAsync(command, user, upgrades, query);
        else await ShowMaterialsAsync(command, user, upgrades, query);
    }

    private async Task ShowHideoutAsync(
        SocketSlashCommand command, SocketGuildUser user, IReadOnlyList<GzwUpgrade> upgrades, string query)
    {
        if (query.Length == 0)
        {
            var plan = (await PlansAsync(user.Guild)).Where(p => p.UserId == user.Id).ToList();
            await command.RespondAsync(embed: GzwHideoutEmbeds.BuildPlan(plan, upgrades),
                components: GzwHideoutEmbeds.PlanMenu(plan), ephemeral: true);
            return;
        }

        var (station, problem) = GzwSearch.Resolve(GzwHideout.Stations(upgrades), query);
        if (station is null) await TellAsync(command, problem!);
        else await command.RespondAsync(embed: GzwHideoutEmbeds.BuildStation(station),
            components: GzwHideoutEmbeds.StationButtons(station));
    }

    private async Task ShowMaterialsAsync(
        SocketSlashCommand command, SocketGuildUser user, IReadOnlyList<GzwUpgrade> upgrades, string query)
    {
        Embed? embed;
        if (query.Length == 0)
        {
            embed = GzwHideoutEmbeds.BuildClanMaterials(await PlansAsync(user.Guild), upgrades);
            if (embed is null)
            {
                await TellAsync(command,
                    "Nobody has planned an upgrade yet. Run `/gzw-hideout` with a station and press **Plan** on a level.");
                return;
            }
        }
        else
        {
            var (material, problem) = GzwSearch.Resolve(GzwHideout.Materials(upgrades), query);
            if (material is null)
            {
                await TellAsync(command, problem!);
                return;
            }
            embed = GzwHideoutEmbeds.BuildMaterial(material, await PlansAsync(user.Guild), upgrades);
        }
        await command.RespondAsync(embed: embed, allowedMentions: AllowedMentions.None);
    }

    private async Task OnPlanAsync(SocketMessageComponent button, SocketGuildUser user)
    {
        if (await LoadAsync(Data.GetUpgradesAsync()) is not { } upgrades)
        {
            await TellAsync(button, StillLoading);
            return;
        }

        var id = button.Data.CustomId[GzwHideoutEmbeds.PlanPrefix.Length..];
        if (upgrades.FirstOrDefault(u => u.Id == id) is not { } upgrade)
        {
            await TellAsync(button, "The wiki doesn't list that upgrade any more. Look it up again with `/gzw-hideout`.");
            return;
        }

        var planned = await WriteAsync(db => GzwHideoutStore.ToggleAsync(db, user.Guild.Id, user.Id, upgrade));
        var name = $"**{GzwEmbeds.Escape(upgrade.Title)}**";
        await TellAsync(button, planned
            ? $"Added {name} to your plan. Run `/gzw-hideout` on its own for your shopping list, or press the button again to undo."
            : $"Took {name} off your plan.");
    }

    private async Task OnBuiltAsync(SocketMessageComponent menu, SocketGuildUser user)
    {
        await WriteAsync(db => GzwHideoutStore.RemoveAsync(db, user.Guild.Id, user.Id, menu.Data.Values));

        var plan = (await PlansAsync(user.Guild)).Where(p => p.UserId == user.Id).ToList();
        var upgrades = await LoadAsync(Data.GetUpgradesAsync()) ?? [];
        await menu.UpdateAsync(m =>
        {
            m.Embed = GzwHideoutEmbeds.BuildPlan(plan, upgrades);
            m.Components = GzwHideoutEmbeds.PlanMenu(plan) ?? new ComponentBuilder().Build();
        });
    }

    /// <summary>The plans of everyone still in the server.</summary>
    private async Task<List<GzwHideoutPlan>> PlansAsync(SocketGuild guild)
    {
        using var scope = Scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
        return (await GzwHideoutStore.AllAsync(db, guild.Id)).Where(p => guild.GetUser(p.UserId) is not null).ToList();
    }

    private Task OnAutocompleteAsync(SocketAutocompleteInteraction interaction)
    {
        switch (interaction.Data.CommandName)
        {
            case HideoutCommandName:
                _ = Task.Run(() => GzwCommandHandler.AnswerAsync(interaction, ChoicesAsync(GzwHideout.Stations), Logger));
                break;
            case MaterialsCommandName:
                _ = Task.Run(() => GzwCommandHandler.AnswerAsync(interaction, ChoicesAsync(GzwHideout.Materials), Logger));
                break;
        }
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<T>?> ChoicesAsync<T>(Func<IEnumerable<GzwUpgrade>, IReadOnlyList<T>> group) =>
        await Data.GetUpgradesAsync() is { } upgrades ? group(upgrades) : null;
}
