using ClanGuardBot.Data;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ClanGuardBot.Handlers;

/// <summary>What the Gray Zone Warfare handlers that save member data have in common.</summary>
public abstract class GzwInteractionHandler
{
    protected const string StillLoading =
        "The Gray Zone Warfare data isn't available right now. Try again in a minute.";

    // Leaves time to answer inside Discord's 3 seconds.
    private static readonly TimeSpan DataWait = TimeSpan.FromSeconds(2);

    protected GzwDataService Data { get; }
    protected IServiceScopeFactory Scopes { get; }
    protected BotConfig Config { get; }
    protected ILogger Logger { get; }

    /// <summary>Held for every write, so two quick clicks can't race each other.</summary>
    protected SemaphoreSlim Gate { get; } = new(1, 1);

    protected GzwInteractionHandler(
        GzwDataService data, IServiceScopeFactory scopes, IOptions<BotConfig> config, ILogger logger)
    {
        Data = data;
        Scopes = scopes;
        Config = config.Value;
        Logger = logger;
    }

    /// <summary>Handles an interaction off the gateway thread, if it's one of this handler's.</summary>
    protected Task Run<T>(T interaction, bool ours, Func<T, SocketGuildUser, Task> handle) where T : SocketInteraction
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
            Logger.LogError(ex, "GZW interaction failed");
            try { await TellAsync(interaction, "Something went wrong with that. Try again in a bit."); }
            catch { /* interaction expired */ }
        }
    }

    /// <summary>A reply only the caller sees.</summary>
    protected static Task TellAsync(SocketInteraction interaction, string text) =>
        interaction.HasResponded
            ? interaction.FollowupAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None)
            : interaction.RespondAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None);

    protected Task WriteAsync(Func<BotDbContext, Task> write) =>
        WriteAsync(async db => { await write(db); return true; });

    protected async Task<T> WriteAsync<T>(Func<BotDbContext, Task<T>> write)
    {
        await Gate.WaitAsync();
        try
        {
            using var scope = Scopes.CreateScope();
            return await write(scope.ServiceProvider.GetRequiredService<BotDbContext>());
        }
        finally
        {
            Gate.Release();
        }
    }

    protected static async Task<IReadOnlyList<T>?> LoadAsync<T>(Task<IReadOnlyList<T>?> load)
    {
        try { return await load.WaitAsync(DataWait); }
        catch (TimeoutException) { return null; }
    }
}
