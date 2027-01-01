using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <summary>
/// Compares each person's waiting list with what their phones know and sends one message about the
/// rest (AGT-5446). <see cref="PushSchedule"/> has the rules. It only reads the list: it answers no
/// question and moves no card.
/// </summary>
internal sealed class OperatorPushService(PushDeviceStore devices, WebPushSender sender, DecisionBriefList list,
    AccessSecurityStore security, ProjectRegistry projects, IConfiguration configuration, TimeProvider clock,
    ILogger<OperatorPushService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    private const string AttentionPath = "/api/operator/attention";

    /// <summary>The rights this person has on the attention list now, or null without them.</summary>
    internal AccessViewer? Viewer(HumanPrincipal person)
        => AccessViewer.ForPerson(security, projects, person, IamPermissions.ProjectRead, AttentionPath);

    /// <summary>
    /// The phones whose session and permission still hold. The others are deleted here, whatever ended
    /// them: sign-out, expiry, revocation, a disabled person or a removed role.
    /// </summary>
    internal IReadOnlyList<(PushDevice Device, AccessViewer Viewer)> Registered()
    {
        var active = new List<(PushDevice, AccessViewer)>();
        foreach (var device in devices.List())
        {
            if (security.FindActiveSession(device.UserId, device.SessionId) is { } person && Viewer(person) is { } viewer)
            {
                active.Add((device, viewer));
                continue;
            }
            devices.Remove(device);
            logger.LogInformation("Removed push registration of phone {PhoneId}: its session or permission ended", device.Id);
        }
        return active;
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var person in Registered().GroupBy(entry => entry.Device.UserId))
        {
            try
            {
                var due = person.Where(entry => PushSchedule.IsDue(entry.Device, now)).ToArray();
                if (due.Length == 0) continue;
                if (await list.ReadFor(due[0].Viewer, ct) is not { } waiting) return;
                await Task.WhenAll(due.Select(entry => DeliverAsync(entry.Device, waiting, now, ct)));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Push pass failed for one person; the next pass repeats it");
            }
        }
    }

    private async Task DeliverAsync(PushDevice device, WaitingDecisions waiting, DateTimeOffset now, CancellationToken ct)
    {
        var (state, items) = PushSchedule.Next(device.Delivery, waiting);
        if (items.Count == 0)
        {
            if (!ReferenceEquals(state, device.Delivery)) Store(device, current => current with { Delivery = state });
            return;
        }

        if (!Store(device, current => current with { Delivery = PushSchedule.Started(state, now) })) return;
        var result = await sender.SendAsync(device, PushMessageComposer.Compose(items, device.Mode), ct);
        switch (result.Outcome)
        {
            case PushOutcome.Delivered:
                Store(device, current => current with
                {
                    LastSuccessAt = now, LastError = null,
                    Delivery = PushSchedule.Delivered(state, items, waiting.Items, now),
                });
                break;
            case PushOutcome.Gone:
                devices.Remove(device);
                break;
            default:
                Store(device, current => current with
                {
                    LastError = result.Error,
                    Delivery = PushSchedule.Failed(state, items, now, result.Outcome == PushOutcome.Retry, result.RetryAfter),
                });
                break;
        }
    }

    private bool Store(PushDevice device, Func<PushDevice, PushDevice> change) => devices.Update(device, change);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatorPushOptions.IsEnabled(configuration)) return;
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Push pass failed; the next pass repeats it");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException exception) when (stoppingToken.IsCancellationRequested)
        {
            SilentCatch.Note(exception, "OperatorPushService: stopped on shutdown");
        }
    }
}
