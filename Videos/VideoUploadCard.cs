using ClanGuardBot.Models;
using Discord;

namespace ClanGuardBot.Handlers;

/// <summary>
/// The bot message that carries a clip's Upload button(s): its text and its
/// buttons. Both are built from the <see cref="VideoSubmission"/> rows alone, so
/// any redraw can rebuild the message from the database.
/// </summary>
internal static class VideoUploadCard
{
    /// <summary>Upload button custom id prefix; the attachment index follows.</summary>
    public const string CustomIdPrefix = "vidup:";

    public const string OriginalDeletedLine = "🗑️ Original post deleted, so this clip can't be uploaded.";

    public const string TooBigLine = "📦 Too big to forward here, so open the post to watch it.";

    /// <summary>
    /// The reply under a forwarded clip, or the card on its own when the post
    /// was too big to forward (<paramref name="tooBig"/>). Every row of one post
    /// shares the fields used here, so any of them will do.
    /// </summary>
    public static string BuildText(VideoSubmission video, bool originalDeleted, bool tooBig = false)
    {
        var jumpUrl = $"https://discord.com/channels/{video.GuildId}/{video.OriginalChannelId}/{video.OriginalMessageId}";
        // A clip posted straight into the upload channel: the card replies to it, so
        // there is no channel to name and no link to follow.
        var text = video.OriginalChannelId == video.ChannelId
            ? $"🎬 Clip by <@{video.PosterUserId}>"
            : $"🎬 Clip by <@{video.PosterUserId}> in <#{video.OriginalChannelId}> · [Jump to post]({jumpUrl})";
        if (originalDeleted) text += "\n" + OriginalDeletedLine;
        if (tooBig) text += "\n" + TooBigLine;
        return text;
    }

    /// <summary>Where an uploaded clip lives: the Shorts page for a Short, else the plain video link.</summary>
    public static string YouTubeUrl(VideoSubmission v) => v.Kind == VideoSubmissionKind.Short
        ? $"https://youtube.com/shorts/{v.YouTubeVideoId}"
        : $"https://youtu.be/{v.YouTubeVideoId}";

    /// <summary>The message that tells the credited member their clip is up.</summary>
    public static string BuildLiveText(VideoSubmission v) =>
        $"<@{v.PosterUserId}> your clip is live on YouTube: {YouTubeUrl(v)}";

    /// <summary>
    /// One button per video, in attachment order. Numbered only when the post
    /// carries more than one video. Up to 5 buttons per row (Discord's cap);
    /// a message carries at most 10 attachments, so two rows at most. Once a clip
    /// is up, its button is the link to the video or the Short.
    /// </summary>
    public static MessageComponent BuildComponents(IReadOnlyList<VideoSubmission> videos)
    {
        var builder  = new ComponentBuilder();
        var numbered = videos.Count > 1;
        var ordered  = videos.OrderBy(v => v.AttachmentIndex).ToList();

        for (var n = 0; n < ordered.Count; n++)
        {
            var v       = ordered[n];
            var suffix  = numbered ? $" #{n + 1}" : "";
            var row     = n / 5;
            var id      = CustomIdPrefix + v.AttachmentIndex;
            var isShort = v.Kind == VideoSubmissionKind.Short;

            switch (v.Status)
            {
                case VideoSubmissionStatus.Uploaded when isShort:
                    builder.WithButton("Watch Short" + suffix, style: ButtonStyle.Link, emote: new Emoji("▶️"),
                        url: YouTubeUrl(v), row: row);
                    break;
                case VideoSubmissionStatus.Uploaded:
                    builder.WithButton("Watch on YouTube" + suffix, style: ButtonStyle.Link,
                        url: YouTubeUrl(v), row: row);
                    break;
                case VideoSubmissionStatus.Uploading:
                    builder.WithButton((isShort ? "Making Short…" : "Uploading…") + suffix, id,
                        ButtonStyle.Secondary, disabled: true, row: row);
                    break;
                case VideoSubmissionStatus.Queued:
                    builder.WithButton("Queued" + suffix, id, ButtonStyle.Secondary, disabled: true, row: row);
                    break;
                case VideoSubmissionStatus.OriginalDeleted:
                    builder.WithButton("Original deleted" + suffix, id, ButtonStyle.Secondary,
                        disabled: true, row: row);
                    break;
                default:
                    builder.WithButton("Upload" + suffix, id, ButtonStyle.Primary,
                        emote: new Emoji("📤"), row: row);
                    break;
            }
        }

        return builder.Build();
    }
}
