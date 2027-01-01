using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed record HostAdmissionDecision(bool Admitted, string Reason);

/// <param name="Memory">
/// AGT-4234: the memory half of the decision, null when the decision ended
/// before memory was read (stale telemetry, disk, slots or envelope).
/// </param>
internal sealed record HostResourceAdmissionDecision(int AvailableSlots, string Reason, double? LoadPerCore,
    HostMemoryAdmissionDecision? Memory = null, string? HoldCode = null)
{
    internal bool Admitted => AvailableSlots > 0;
}

/// <summary>
/// Host-local permit admission. Task Server publishes globally ordered work,
/// while this policy uses facts that only the execution host can prove before
/// it accepts durable authority.
/// </summary>
public static class HostAdmissionPolicy
{
    public static HostAdmissionDecision Decide(
        WorkPermitDto permit,
        RunnerOptions options,
        GitPushProbeResult gitCapability,
        RunSpecDto? runSpec)
    {
        if (!gitCapability.CanPush)
            return new(false, $"git-push-unavailable: {gitCapability.Detail}");
        if (string.IsNullOrWhiteSpace(options.GitRemote))
            return new(false, "repository-clone-unavailable: RUNNER_GIT_REMOTE is not configured.");
        // V1 permits do not yet carry card selection. Keep it explicit here so
        // a future caller must supply the resolved spec when that contract lands.
        CliSelection.Selection selected;
        try { selected = CliSelection.Resolve(options, runSpec); }
        catch (CliExecutionUnavailableException ex) { return new(false, ex.Message); }
        if (!ExecutableExists(selected.FileName))
            return new(false, $"toolchain-unavailable: '{selected.FileName}' was not found on this host.");
        if (string.IsNullOrWhiteSpace(permit.Task.Body))
            return new(false, "task-input-unavailable: the permit has no executable task body.");
        return new(true, "host capability, repository, and toolchain checks passed.");
    }

    internal static readonly TimeSpan MaximumSampleAge = TimeSpan.FromSeconds(30);

    internal static bool IsFresh(TimeSpan age) => age >= TimeSpan.Zero && age <= MaximumSampleAge;

    internal static HostResourceAdmissionDecision DecideResources(
        HostTelemetrySample? sample,
        int occupiedSlots,
        int slotCeiling,
        double maxLoadPerCore,
        WorkerResourceEnvelope? envelope,
        double? roleQuotaCores,
        HostDiskPressureDecision? diskPressure,
        bool isReview,
        DateTime now,
        int declaredReviewSlots = 0,
        IReadOnlyList<WorkerMemoryPressure>? workers = null)
    {
        if (sample is null)
            return new(0, "current load telemetry is unavailable (sample age unknown)", null, HoldCode: "load-telemetry-unavailable");

        var age = now - sample.Timestamp;
        var evidence = $"sample age {age.TotalSeconds:0.000}s";
        HostResourceAdmissionDecision Denied(string reason, string? code = null, double? loadPerCore = null)
            => new(0, $"{reason}, {evidence}", loadPerCore, HoldCode: code);

        if (!IsFresh(age))
            return Denied($"stale load telemetry (expected age 0 to {MaximumSampleAge.TotalSeconds:0}s)", "load-telemetry-stale");
        if (sample.Load1 is not { } load || !double.IsFinite(load) || load < 0 || sample.CpuCores <= 0)
            return Denied("current load telemetry is unavailable", "load-telemetry-unavailable");
        if (diskPressure?.Level == HostDiskPressureLevel.Critical)
            return Denied($"disk admission paused ({diskPressure.Reason})", "host-disk-pressure");

        // The envelope reflects declared shares and the CPU supply used for
        // worker enforcement. The fresh sample can further narrow that supply.
        var hostCores = Math.Min(envelope?.HostCores ?? sample.CpuCores, sample.CpuCores);
        var envelopeCeiling = WorkerResourceEnvelope.SlotCeilingForCores(hostCores);
        if (!isReview && envelope is not null)
        {
            var reviewShare = Math.Max(0, declaredReviewSlots);
            var unreservedSlots = envelopeCeiling - reviewShare;
            if (unreservedSlots <= 0)
                return Denied($"envelope budget exhausted ({hostCores} cores, {reviewShare} declared review slots)",
                    "envelope-budget-exhausted");
            envelopeCeiling = unreservedSlots;
        }
        var clamp = $"envelope budget clamped the configured ceiling {slotCeiling} to {envelopeCeiling} slots";
        var roleQuotaCeiling = roleQuotaCores is { } quota
            ? isReview
                ? ReviewPlaneCapacity.SupportedWorkers(quota)
                : (int)Math.Floor(Math.Max(0, quota) / WorkerResourceEnvelope.MinimumCoresPerSlot)
            : slotCeiling;
        var effectiveCeiling = Math.Min(slotCeiling, Math.Min(envelopeCeiling, roleQuotaCeiling));
        if (envelopeCeiling < slotCeiling)
            evidence += $", {clamp}";

        if (occupiedSlots >= effectiveCeiling)
        {
            var detail = $"slot ceiling reached ({occupiedSlots}/{effectiveCeiling})";
            if (effectiveCeiling == slotCeiling)
                return Denied(detail, slotCeiling <= 0 ? "slot-ceiling-zero" : null);
            if (roleQuotaCeiling <= envelopeCeiling)
                return Denied($"{detail}, role quota {roleQuotaCores:0.##} cores supports {roleQuotaCeiling} " +
                    $"{(isReview ? "review" : "coding")} workers", roleQuotaCeiling <= 0 ? "role-quota-exhausted" : null);
            return Denied(detail);
        }

        if (envelope is not null)
        {
            var coresPerSlot = hostCores / (double)envelope.TotalSlots;
            if (isReview && coresPerSlot < WorkerResourceEnvelope.MinimumCoresPerSlot)
                return Denied($"envelope budget exhausted ({coresPerSlot:0.00} cores per slot " +
                    $"across {envelope.TotalSlots} declared slots), lower RUNNER_HOST_CODING_SLOTS / RUNNER_HOST_REVIEW_SLOTS");
            evidence += $", envelope {coresPerSlot:0.00} cores/slot";
        }

        // Load1 measures the whole host. The role quota limits slot supply.
        var normalized = load / sample.CpuCores;
        // AGT-4234: memory next to load. Missing memory facts never close
        // claims; they are named in the reason instead.
        var memory = HostMemoryAdmission.Decide(sample, workers);
        if (memory.Closed)
            return Denied(memory.Detail, memory.Reason, normalized) with { Memory = memory };
        if (normalized >= maxLoadPerCore)
            return Denied($"load/core {normalized:0.00} is at or above {maxLoadPerCore:0.00}, " +
                $"cpu={Percent(sample.CpuPercent)} steal={Percent(sample.CpuStealPercent)}", "host-load-gate", normalized) with { Memory = memory };

        return new(effectiveCeiling - occupiedSlots,
            $"load/core {normalized:0.00} is below {maxLoadPerCore:0.00}, {memory.Detail}, {evidence}", normalized, memory);
    }

    /// <summary>AGT-5237: the claim hold while a due post-merge window reserves coding capacity.</summary>
    internal const string PostMergeReservationHoldCode = "post-merge-reservation";

    /// <summary>
    /// A coding host that would admit holds its slots for a due post-merge window
    /// and reports the reservation as a claim hold with its own code. The reason
    /// names what the window waits for, with value and limit (AGT-5344).
    /// </summary>
    /// <param name="reservation">The window's waiting condition, null when nothing is reserved.</param>
    internal static HostResourceAdmissionDecision ReservePostMergeCapacity(
        HostResourceAdmissionDecision decision, string? reservation)
        => reservation is not null && decision.Admitted
            ? decision with
            {
                AvailableSlots = 0,
                Reason = $"Due post-merge window has reserved coding capacity, waiting for: {reservation}.",
                HoldCode = PostMergeReservationHoldCode,
            }
            : decision;

    private static string Percent(double? value) => value is null ? "unknown" : $"{value:0.0}%";

    private static bool ExecutableExists(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return false;
        if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar))
            return File.Exists(executable);
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, executable))
            .Any(File.Exists);
    }
}
