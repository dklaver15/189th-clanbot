namespace ClanGuardBot.Models;

public enum GzwTaskStatus { Needed = 0, Done = 1 }

/// <summary>A Gray Zone Warfare task a member has marked as needed or done.</summary>
public class GzwMemberTask
{
    public int Id { get; set; }
    public ulong GuildId { get; set; }
    public ulong UserId { get; set; }

    /// <summary>The task's id in the GZW Data API.</summary>
    public string TaskId { get; set; } = string.Empty;

    /// <summary>Name when it was marked, in case the wiki later renames or drops the task.</summary>
    public string TaskName { get; set; } = string.Empty;

    public GzwTaskStatus Status { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>A squad post for one task. Whoever has been in it longest is the leader.</summary>
public class GzwSquad
{
    public int Id { get; set; }
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }

    /// <summary>The post's message, or 0 until it has been sent.</summary>
    public ulong MessageId { get; set; }

    public string TaskId { get; set; } = string.Empty;
    public string TaskName { get; set; } = string.Empty;
    public ulong StartedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? ClosedAtUtc { get; set; }
}

public class GzwSquadMember
{
    public int Id { get; set; }

    /// <summary>FK to <see cref="GzwSquad"/>.Id.</summary>
    public int GzwSquadId { get; set; }

    public ulong UserId { get; set; }
}

/// <summary>A hideout upgrade a member plans to build. Removed once it's built.</summary>
public class GzwHideoutPlan
{
    public int Id { get; set; }
    public ulong GuildId { get; set; }
    public ulong UserId { get; set; }

    /// <summary>The upgrade's id in the GZW Data API.</summary>
    public string UpgradeId { get; set; } = string.Empty;

    /// <summary>Title when it was planned, in case the wiki later renames or drops it.</summary>
    public string UpgradeTitle { get; set; } = string.Empty;
}

/// <summary>A member who doesn't want squad post pings. No row means pings are on.</summary>
public class GzwPingOptOut
{
    public int Id { get; set; }
    public ulong GuildId { get; set; }
    public ulong UserId { get; set; }
}
