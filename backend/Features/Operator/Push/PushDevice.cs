namespace AgentStudio.Operator;

internal static class PushModes
{
    /// <summary>The message names the question or card.</summary>
    internal const string Question = "question";
    /// <summary>The message has only numbers.</summary>
    internal const string Number = "number";
}

/// <summary>Local time of the phone's zone in which nothing is sent; it may pass midnight.</summary>
internal sealed record PushQuietTime(TimeOnly From, TimeOnly To, bool Enabled)
{
    internal static readonly PushQuietTime Default = new(new(22, 0), new(7, 0), true);

    internal bool Covers(DateTimeOffset now, string timeZone)
    {
        if (!Enabled) return false;
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(timeZone)).DateTime);
        return local.IsBetween(From, To);
    }
}

/// <summary>What <see cref="PushSchedule"/> has to remember for one phone, over a restart too.</summary>
internal sealed record PushDeliveryState
{
    /// <summary>Occurrence ids that need no message; null until the first pass after the registration.</summary>
    public IReadOnlyList<string>? Known { get; init; }
    /// <summary>Projects whose Dossier questions the first pass could not read. Their first read is stored too.</summary>
    public IReadOnlyList<string> UnreadProjects { get; init; } = [];
    /// <summary>Items of a message that failed for good. They start no message but go into the next one.</summary>
    public IReadOnlyList<string> Undelivered { get; init; } = [];
    public DateTimeOffset? LastMessageAt { get; init; }
    public int FailedAttempts { get; init; }
    public DateTimeOffset? RetryAt { get; init; }
}

/// <summary>
/// One phone a person registered, as <c>push-devices.json</c> stores it. The endpoint and the two keys
/// allow a message to this phone, so no route and no log line returns them.
/// </summary>
internal sealed record PushDevice
{
    public required string Id { get; init; }
    public required string UserId { get; init; }
    public required string SessionId { get; init; }
    public required string Endpoint { get; init; }
    public required string P256dh { get; init; }
    public required string Auth { get; init; }
    public required string Name { get; init; }
    public required string Mode { get; init; }
    public required PushQuietTime QuietTime { get; init; }
    /// <summary>IANA name.</summary>
    public required string TimeZone { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string? LastError { get; init; }
    public PushDeliveryState Delivery { get; init; } = new();
}
