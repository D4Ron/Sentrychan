namespace Sentrychan.Core.Models;

public enum PartyPlanState { Open, Over, Cancelled }

/// <summary>A watch party arranged ahead of time: what will be watched, when, and in which room.</summary>
public class PartyPlan
{
    public int Id { get; set; }

    /// <summary>The same on everyone's computer, so an invitation sent again after a change updates the plan.</summary>
    public string PlanId { get; set; } = string.Empty;

    /// <summary>The room it takes place in: decided now, so nobody has to send a code around on the evening.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>This computer opens the room.</summary>
    public bool IsMine { get; set; }
    public string HostName { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public int MalId { get; set; }
    public int FirstEpisode { get; set; } = 1;
    public int LastEpisode { get; set; } = 1;

    /// <summary>UTC.</summary>
    public DateTime StartsAt { get; set; }

    /// <summary>The release the host has, so everyone's copy can be the same one. Its name only, never a link.</summary>
    public string? Release { get; set; }

    /// <summary>Get the episodes that are missing here before it starts.</summary>
    public bool Fetch { get; set; } = true;

    /// <summary>A show of the other mode: never announced, and only seen there.</summary>
    public bool IsPrivate { get; set; }

    public PartyPlanState State { get; set; } = PartyPlanState.Open;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>What has been said about it already: a sum of <see cref="PlanNotice"/>.</summary>
    public PlanNotice Told { get; set; }
}

[Flags]
public enum PlanNotice { None = 0, Ready = 1, Missing = 2, Soon = 4, Starting = 8 }
