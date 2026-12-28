using System.Globalization;
using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>
/// Body of <c>PUT /api/operator/push/devices/current</c>. The first registration needs the three values of
/// the browser's push subscription and the time zone; later a missing field keeps its value.
/// </summary>
internal sealed record PushDeviceRequest(string? Endpoint, string? P256dh, string? Auth, string? Name, string? Mode,
    PushQuietTimeRequest? QuietTime, string? TimeZone);

/// <summary><c>from</c> and <c>to</c> are local times such as <c>22:00</c>.</summary>
internal sealed record PushQuietTimeRequest(string? From, string? To, bool? Enabled);

internal sealed record PushQuietTimeResponse(string From, string To, bool Enabled);

/// <summary>A phone as its owner reads it: never the endpoint or the keys.</summary>
internal sealed record PushDeviceResponse(string Id, string Name, string Mode, PushQuietTimeResponse QuietTime,
    string TimeZone, bool Current, DateTimeOffset? LastSuccess, string? LastError)
{
    internal static PushDeviceResponse Of(PushDevice device, string sessionId) => new(device.Id, device.Name, device.Mode,
        new(Time(device.QuietTime.From), Time(device.QuietTime.To), device.QuietTime.Enabled), device.TimeZone,
        device.SessionId == sessionId, device.LastSuccessAt, device.LastError);

    private static string Time(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>A refused push request with the status and code of its answer.</summary>
internal sealed class PushRefusedException(int status, string code, string message) : Exception(message)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
    internal TimeSpan? RetryAfter { get; init; }
}

/// <summary>What a person does with the own phones. Another person's phone does not exist here.</summary>
internal sealed class OperatorPushDevices(PushDeviceStore devices, OperatorPushService push, WebPushSender sender,
    TimeProvider clock)
{
    internal const int MaxPerPerson = 10;
    private const int MaxNameLength = 80;
    private const int TestsPerMinute = 3;
    private readonly Dictionary<string, Queue<DateTimeOffset>> _tests = new(StringComparer.Ordinal);

    internal IReadOnlyList<PushDevice> List(HumanPrincipal person)
        => push.Registered().Select(entry => entry.Device).Where(device => device.UserId == person.User.Id)
            .OrderBy(device => device.CreatedAt).ToArray();

    /// <summary>Registers the phone of this session or changes it.</summary>
    internal PushDevice Save(HumanPrincipal person, PushDeviceRequest request)
    {
        // Ended registrations must not count against the limit.
        push.Registered();
        PushDevice? saved = null;
        devices.Change(all =>
        {
            var current = all.FirstOrDefault(device => device.UserId == person.User.Id && device.SessionId == person.Session.Id);
            saved = Apply(current, person, request);
            // One browser has one endpoint. After a new sign-in on the phone the old entry would send twice.
            var others = all.Where(device => device.Id != saved.Id && device.Endpoint != saved.Endpoint).ToArray();
            if (current is null && others.Count(device => device.UserId == person.User.Id) >= MaxPerPerson)
                throw new PushRefusedException(StatusCodes.Status409Conflict, "push-device-limit",
                    $"A person can register {MaxPerPerson} phones. Remove one first.");
            return [.. others, saved];
        });
        return saved!;
    }

    internal void Delete(HumanPrincipal person, string id) => devices.Remove(Own(person, id));

    internal async Task<PushSendResult> TestAsync(HumanPrincipal person, string id, CancellationToken ct)
    {
        var device = Own(person, id);
        CountTest(device.Id);
        var result = await sender.SendAsync(device, PushMessageComposer.Test, ct);
        if (result.Outcome == PushOutcome.Gone) devices.Remove(device);
        else
            devices.Update(device, current => result.Outcome == PushOutcome.Delivered
                ? current with { LastSuccessAt = clock.GetUtcNow(), LastError = null }
                : current with { LastError = result.Error });
        return result;
    }

    private PushDevice Own(HumanPrincipal person, string id)
        => List(person).FirstOrDefault(device => device.Id == id)
            ?? throw new PushRefusedException(StatusCodes.Status404NotFound, "push-device-not-found", "This phone is not registered.");

    private void CountTest(string id)
    {
        var now = clock.GetUtcNow();
        lock (_tests)
        {
            foreach (var (key, times) in _tests.ToArray())
            {
                while (times.TryPeek(out var first) && now - first >= TimeSpan.FromMinutes(1)) times.Dequeue();
                if (times.Count == 0) _tests.Remove(key);
            }
            if (!_tests.TryGetValue(id, out var recent)) _tests[id] = recent = new();
            if (recent.Count >= TestsPerMinute)
                throw new PushRefusedException(StatusCodes.Status429TooManyRequests, "push-test-limit",
                    $"Send at most {TestsPerMinute} test messages per minute.")
                    { RetryAfter = recent.Peek() + TimeSpan.FromMinutes(1) - now };
            recent.Enqueue(now);
        }
    }

    private PushDevice Apply(PushDevice? current, HumanPrincipal person, PushDeviceRequest request)
    {
        var endpoint = current?.Endpoint;
        var (p256dh, auth) = (current?.P256dh, current?.Auth);
        if (current is null || request.Endpoint is not null || request.P256dh is not null || request.Auth is not null)
        {
            if (!PushEndpointPolicy.Allows(request.Endpoint))
                throw Invalid("push-endpoint-not-allowed", "The address does not belong to a supported push service.");
            if (!WebPushEncryption.AcceptsKeys(request.P256dh, request.Auth))
                throw Invalid("push-keys-invalid", "Send the p256dh and auth keys of the push subscription.");
            (endpoint, p256dh, auth) = (request.Endpoint, request.P256dh, request.Auth);
        }

        var mode = request.Mode ?? current?.Mode ?? PushModes.Question;
        if (mode is not (PushModes.Question or PushModes.Number))
            throw Invalid("push-mode-invalid", "The mode is question or number.");
        var timeZone = request.TimeZone ?? current?.TimeZone;
        if (timeZone is null || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone) || !zone.HasIanaId)
            throw Invalid("push-time-zone-invalid", "Send the IANA time zone of the phone, for example Europe/Berlin.");
        var name = request.Name?.Trim() is { Length: > 0 } named ? named : current?.Name ?? "Phone";
        if (name.Length > MaxNameLength)
            throw Invalid("push-name-invalid", $"The name has at most {MaxNameLength} characters.");

        var changed = new PushDevice
        {
            Id = current?.Id ?? Guid.NewGuid().ToString("N"),
            UserId = person.User.Id,
            SessionId = person.Session.Id,
            Endpoint = endpoint!, P256dh = p256dh!, Auth = auth!,
            Name = name, Mode = mode, TimeZone = timeZone,
            QuietTime = QuietTime(request.QuietTime, current?.QuietTime ?? PushQuietTime.Default),
            CreatedAt = current?.CreatedAt ?? clock.GetUtcNow(),
            LastSuccessAt = current?.LastSuccessAt,
            LastError = current?.LastError,
            Delivery = current?.Delivery ?? new(),
        };
        // Failures belong to the old address, so the new one starts at once.
        return current is null || current.Endpoint == changed.Endpoint ? changed
            : changed with { LastError = null, Delivery = changed.Delivery with { FailedAttempts = 0, RetryAt = null } };
    }

    private static PushQuietTime QuietTime(PushQuietTimeRequest? request, PushQuietTime current)
    {
        if (request is null) return current;
        var quiet = new PushQuietTime(Time(request.From, current.From), Time(request.To, current.To),
            request.Enabled ?? current.Enabled);
        return quiet.From != quiet.To ? quiet
            : throw Invalid("push-quiet-time-invalid", "The quiet time needs two different times.");
    }

    private static TimeOnly Time(string? text, TimeOnly current)
        => text is null ? current
            : TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time
                : throw Invalid("push-quiet-time-invalid", "Write the quiet time as HH:mm.");

    private static PushRefusedException Invalid(string code, string message)
        => new(StatusCodes.Status400BadRequest, code, message);
}
