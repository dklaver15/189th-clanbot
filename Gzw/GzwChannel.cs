using ClanGuardBot.Models;
using Discord;
using Discord.WebSocket;

namespace ClanGuardBot.Services;

/// <summary>Keeps the /gzw-* commands in <see cref="BotConfig.GzwChannelId"/> and its threads.</summary>
internal static class GzwChannel
{
    /// <summary>False, after telling the caller where to go, when they're in another channel.</summary>
    public static async Task<bool> CheckAsync(SocketSlashCommand command, BotConfig config)
    {
        var parentId = (command.Channel as SocketThreadChannel)?.ParentChannel?.Id;
        if (Allows(config.GzwChannelId, command.ChannelId, parentId)) return true;

        await command.RespondAsync(
            $"The Gray Zone Warfare commands only work in {MentionUtils.MentionChannel(config.GzwChannelId)}.",
            ephemeral: true);
        return false;
    }

    internal static bool Allows(ulong gzwChannelId, ulong? channelId, ulong? parentId) =>
        gzwChannelId == 0 || channelId == gzwChannelId || parentId == gzwChannelId;
}
