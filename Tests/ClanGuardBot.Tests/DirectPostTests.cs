using ClanGuardBot.Handlers;

namespace ClanGuardBot.Tests;

public class DirectPostTests
{
    [Fact] public void A_mentioned_member_is_credited() =>
        Assert.Equal(5ul, VideoRepostHandler.CreditedUserId("<@5> sick flank", authorId: 1, isBot: _ => false));

    [Fact] public void A_bot_mention_is_skipped() =>
        Assert.Equal(6ul, VideoRepostHandler.CreditedUserId("<@!9> <@6>", 1, id => id == 9));

    [Fact] public void Role_mentions_do_not_count() =>
        Assert.Equal(1ul, VideoRepostHandler.CreditedUserId("<@&7> clip", 1, _ => false));

    [Fact] public void No_mention_credits_the_poster() =>
        Assert.Equal(1ul, VideoRepostHandler.CreditedUserId("gg", 1, _ => false));

    [Fact] public void The_credited_mention_leaves_the_text() =>
        Assert.Equal("sick flank with @Bob in #general",
            VideoRepostHandler.DirectPostText("<@5>  sick flank with <@6> in <#9>", 5,
                new Dictionary<string, string> { ["<@6>"] = "@Bob", ["<#9>"] = "#general" }));

    [Fact] public void The_nickname_form_of_the_credited_mention_leaves_the_text() =>
        Assert.Equal("nice one",
            VideoRepostHandler.DirectPostText("<@!5> nice one", 5, new Dictionary<string, string>()));

    [Fact] public void Unnamed_tokens_are_removed() =>
        Assert.Equal("see in",
            VideoRepostHandler.DirectPostText("see <@8> in <#9>", 5, new Dictionary<string, string>()));
}
