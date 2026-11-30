using ClanGuardBot.Data;
using ClanGuardBot.Models;
using ClanGuardBot.Services;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClanGuardBot.Handlers;

public sealed partial class VideoRepostHandler
{
    /// <summary>
    /// Tells the credited member their clip is on YouTube, as a reply on their
    /// original post. A post straight in the upload channel can credit someone who
    /// can't see that channel, so they get a DM instead. Depends only on the row
    /// and the database, and the claim makes it once-only, so it is safe to call
    /// again. Off (nothing sent, nothing claimed) unless the Media Team turned it on
    /// with <c>/youtube live-ping</c> (<see cref="LivePingSetting"/>). Never throws.
    /// </summary>
    internal async Task PingPosterAsync(int rowId)
    {
        try
        {
            VideoSubmission? v;
            using (var scope = _services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BotDbContext>();
                if (!await LivePingSetting.IsOnAsync(db)) return;
                if (!await VideoSubmissionStore.TryMarkPingedAsync(db, rowId, DateTime.UtcNow)) return;
                v = await db.VideoSubmissions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == rowId);
            }
            if (v?.OriginalChannelId is not { } channelId)
            {
                _logger.LogInformation("Video {RowId} has no original post to reply to, so nobody was pinged", rowId);
                return;
            }

            if (await FetchMessageAsync(channelId, v.OriginalMessageId) is not IUserMessage original)
            {
                _logger.LogInformation("Original post for video {RowId} is gone, so nobody was pinged", rowId);
                return;
            }

            if (channelId == _config.VideoUploadChannelId
                && _client?.GetGuild(v.GuildId) is { } guild
                && guild.GetChannel(channelId) is { } channel
                && await FindMemberAsync(guild, v.PosterUserId) is { } member
                && !member.GetPermissions(channel).ViewChannel)
            {
                if (!await DmGuard.TrySendAsync(member, text: VideoUploadCard.BuildLiveText(v)))
                    _logger.LogInformation("Couldn't DM {UserId} that video {RowId} is live", v.PosterUserId, rowId);
                return;
            }

            await original.ReplyAsync(VideoUploadCard.BuildLiveText(v),
                allowedMentions: new AllowedMentions { UserIds = [v.PosterUserId], MentionRepliedUser = false });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't tell the poster that video {RowId} is live", rowId);
        }
    }

    /// <summary>The guild member from cache, else from Discord; null when they aren't in the guild.</summary>
    private static async Task<IGuildUser?> FindMemberAsync(SocketGuild guild, ulong userId) =>
        guild.GetUser(userId) ?? await ((IGuild)guild).GetUserAsync(userId, CacheMode.AllowDownload);
}
