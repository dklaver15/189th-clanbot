using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Handlers;

/// <summary>
/// <c>/wardogs-gold</c>: shows the current WARDOGS gold bar price, how it has
/// moved and the last week of prices. Open to everyone; the reply is public, like
/// the other game lookups. Data from <see cref="WardogsGoldService"/>.
/// </summary>
public sealed class WardogsGoldCommandHandler
{
    public const string CommandName = "wardogs-gold";

    private readonly WardogsGoldService _gold;
    private readonly ILogger<WardogsGoldCommandHandler> _logger;

    public WardogsGoldCommandHandler(WardogsGoldService gold, ILogger<WardogsGoldCommandHandler> logger)
    {
        _gold = gold;
        _logger = logger;
    }

    public void Register(DiscordSocketClient client)
    {
        client.SlashCommandExecuted += OnSlashCommandAsync;
    }

    public static SlashCommandProperties BuildCommand() =>
        new SlashCommandBuilder()
            .WithName(CommandName)
            .WithDescription("Show today's WARDOGS gold bar price and how it has moved")
            .Build();

    private async Task OnSlashCommandAsync(SocketSlashCommand command)
    {
        if (command.Data.Name != CommandName) return;

        try
        {
            if (!_gold.IsConfigured)
            {
                await command.RespondAsync(
                    "The gold price isn't set up yet: the bot needs a WARDOGS Server List API key.",
                    ephemeral: true);
                return;
            }

            await command.DeferAsync();

            var snapshot = await _gold.GetForCommandAsync();
            if (snapshot is null)
            {
                await command.FollowupAsync(
                    "Couldn't get the gold price right now. Try again in a few minutes.", ephemeral: true);
                return;
            }

            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var chart = WardogsGoldChartRenderer.TryRender(snapshot, _logger);
            if (chart is null)
            {
                await command.FollowupAsync(embed: WardogsGoldEmbeds.BuildPrice(snapshot, today));
            }
            else
            {
                using var png = new MemoryStream(chart);
                await command.FollowupWithFileAsync(png, WardogsGoldChartRenderer.FileName,
                    embed: WardogsGoldEmbeds.BuildPrice(snapshot, today, withChart: true));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling /{Command}", CommandName);
            try { await command.FollowupAsync("Something went wrong getting the gold price. Try again in a bit.", ephemeral: true); }
            catch { /* already responded */ }
        }
    }
}
