using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public enum ReservationRole { Coding, Review, Post, Gate, AuthorCheck }

public sealed record HostReservationOccupancy(
    int Coding, int Review, int Post, int Gates, int LegacyGrantGates, long HalfCores, bool HasActiveMergeGate,
    long MemoryBytes = 0, long TasksMax = 0, int UnboundedAttempts = 0, bool HasActiveAuthorCheck = false);

public sealed record PhysicalHostReservationDecision(
    HostEnvelopeAdmission Admission, PhysicalHostGrant? Grant = null);

/// <summary>Admission against the current physical allocation. Existing grants are immutable.</summary>
public static class PhysicalHostReservationPolicy
{
    public const int LegacyCodingHalfCores = 2;
    public const int LegacyReviewHalfCores = 4;
    public const int LegacyPostHalfCores = 2;
    public const int LegacyUnweightedGateHalfCores = 12;

    public static PhysicalHostReservationDecision Decide(
        RuntimeCapacitySettingsDto? capacity,
        long? appliedVersion,
        ReservationRole role,
        HostReservationOccupancy occupied,
        HostEnrolmentDto? enrolment,
        HostEnrolmentDto? physicalEnrolment,
        HostReservationOccupancy localOccupancy,
        string principalId,
        string? principalHostId,
        string hostId,
        int? requestedHalfCores = null,
        string? gateSubjectKind = null,
        bool physicalLaunchReady = false)
    {
        var physical = capacity?.PhysicalReservation is not null;
        if (role is ReservationRole.Coding or ReservationRole.Review)
        {
            if (enrolment is null && principalHostId is not null)
                return Refuse(HostAdmissionReasons.PrincipalNotEnrolled,
                    $"Principal '{principalId}' is enrolled on host '{principalHostId}', not '{hostId}'.");
            var identity = HostEnrolmentPolicy.Decide(enrolment,
                role == ReservationRole.Coding ? HostRoles.Coding : HostRoles.Review, principalId,
                localOccupancy.Coding + (physical ? 0 : localOccupancy.Post), localOccupancy.Review);
            if (!identity.Admitted) return new(identity);
        }

        if (physical)
        {
            var reserveForAuthorCheck = role == ReservationRole.AuthorCheck
                || (occupied.HasActiveAuthorCheck && role is ReservationRole.Coding or ReservationRole.Post);
            var reserveForMerge = role == ReservationRole.Gate && gateSubjectKind == GateSubjectKinds.PostMerge
                && !occupied.HasActiveMergeGate;
            var shared = SharedSlots(physicalEnrolment, role, occupied, reserveForMerge || reserveForAuthorCheck);
            return shared.Admitted
                ? DecidePhysical(capacity!, appliedVersion, role, occupied, reserveForMerge, requestedHalfCores, physicalLaunchReady, reserveForAuthorCheck)
                : new(shared);
        }

        var legacySlots = occupied.Coding + occupied.Post;
        if (role == ReservationRole.Coding && capacity is not null)
        {
            legacySlots += occupied.LegacyGrantGates;
            if (legacySlots >= capacity.MaxParallelism)
                return Refuse("host-capacity-full",
                    $"Host runtime capacity is full ({legacySlots}/{capacity.MaxParallelism}).");
        }
        if (role == ReservationRole.Post && (capacity is null || legacySlots >= capacity.MaxParallelism))
            return Refuse("host-grant-mismatch", "Post-work host grants are unavailable.");
        return new(HostEnvelopeAdmission.Open);
    }

    public static bool MatchesPostContainment(PostWorkAuthority recorded, PostWorkContainmentRequest request,
        string? attemptHost, string? registeredHost, string? registeredInstance)
        => request.Authority == recorded && attemptHost is not null && attemptHost == registeredHost
           && request.CurrentInstanceId == registeredInstance;

    public static bool MayConfirmUnknownReviewCleanup(string status, PhysicalHostGrant? grant, bool workspaceRemoved)
        => status == "process-unknown" && grant?.Limits is not null && workspaceRemoved;

    public static bool HoldsUnsettledReview(string status, bool physical)
        => physical && status != "queued";

    public static bool MayRecordTerminalGateCleanup(string state, bool physical)
        => physical && GateStates.IsTerminal(state);

    private static PhysicalHostReservationDecision DecidePhysical(
        RuntimeCapacitySettingsDto capacity,
        long? appliedVersion,
        ReservationRole role,
        HostReservationOccupancy occupied,
        bool reserveForMerge,
        int? requestedHalfCores,
        bool physicalLaunchReady,
        bool reserveForAuthorCheck)
    {
        var profile = capacity.PhysicalReservation!;
        if (profile.Resources is not null && !physicalLaunchReady && appliedVersion is null)
            return Refuse("physical-launch-not-applied", "The role has not verified physical launch enforcement.");
        if (appliedVersion != capacity.AllocationVersion)
            return Refuse("allocation-version-mismatch",
                $"Physical host '{capacity.HostId}' requires allocation version {capacity.AllocationVersion}.");

        var charge = role switch
        {
            ReservationRole.Coding => profile.CodingHalfCores,
            ReservationRole.Review => profile.ReviewHalfCores,
            ReservationRole.Post or ReservationRole.AuthorCheck => requestedHalfCores ?? profile.PostHalfCores,
            ReservationRole.Gate => profile.GateHalfCores,
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        if (role == ReservationRole.Coding && occupied.Coding >= capacity.MaxParallelism)
            return Refuse("host-capacity-full",
                $"Coding slots are full ({occupied.Coding}/{capacity.MaxParallelism}).");

        var protectedReserve = reserveForAuthorCheck ? Math.Max(profile.GateHalfCores, profile.ReviewHalfCores)
            : reserveForMerge ? profile.GateHalfCores : 0;
        if (occupied.HalfCores + profile.BridgeGateHalfCores + charge + protectedReserve > profile.CpuHalfCores)
            return Refuse("host-grant-full", $"Physical host '{capacity.HostId}' has insufficient CPU half-cores.");

        PhysicalLaunchLimits? limits = null;
        if (profile.Resources is { } resources)
        {
            if (!physicalLaunchReady)
                return Refuse("physical-launch-not-applied", "The role has not verified physical launch enforcement.");
            if (occupied.UnboundedAttempts != 0)
                return Refuse("physical-launch-drain-required", "Earlier work without launch limits must settle first.");
            limits = new(charge * resources.MemoryBytesPerHalfCore, charge * resources.TasksPerHalfCore);
            var memoryReserve = protectedReserve * resources.MemoryBytesPerHalfCore + resources.BridgeGateMemoryBytes;
            var tasksReserve = protectedReserve * (long)resources.TasksPerHalfCore + resources.BridgeGateTasksMax;
            if (occupied.MemoryBytes + limits.MemoryBytes + memoryReserve > resources.MemoryBytes
                || occupied.TasksMax + limits.TasksMax + tasksReserve > resources.TasksMax)
                return Refuse("host-grant-full", $"Physical host '{capacity.HostId}' has insufficient memory or tasks.");
        }

        return new(HostEnvelopeAdmission.Open, new(capacity.HostId, capacity.AllocationVersion, charge, limits));
    }

    private static HostEnvelopeAdmission SharedSlots(HostEnrolmentDto? physicalEnrolment,
        ReservationRole role, HostReservationOccupancy occupied, bool reserveSlot)
    {
        if (physicalEnrolment is null) return HostEnvelopeAdmission.Open;
        if (physicalEnrolment.Status == HostEnrolmentStatuses.Removed)
            return HostEnvelopeAdmission.Refused(HostAdmissionReasons.HostRemoved, "Physical host was removed.");
        var slots = occupied.Coding + occupied.Review + occupied.Post + occupied.Gates + (reserveSlot ? 1 : 0);
        if (slots >= physicalEnrolment.Envelope.TotalSlots)
            return HostEnvelopeAdmission.Refused(HostAdmissionReasons.SlotBudgetFull,
                reserveSlot
                    ? $"Physical host '{physicalEnrolment.HostId}' must keep a shared slot for protected work."
                    : $"Physical host '{physicalEnrolment.HostId}' shared slot budget is full.");
        var roleCap = role switch
        {
            ReservationRole.Coding => physicalEnrolment.Envelope.CodingSlots,
            ReservationRole.Review => physicalEnrolment.Envelope.ReviewSlots,
            _ => 0,
        };
        if (roleCap > 0 && (role == ReservationRole.Coding ? occupied.Coding : occupied.Review) >= roleCap)
            return HostEnvelopeAdmission.Refused(HostAdmissionReasons.RoleSlotBudgetFull,
                $"Physical host '{physicalEnrolment.HostId}' role slot budget is full.");
        return HostEnvelopeAdmission.Open;
    }

    private static PhysicalHostReservationDecision Refuse(string reason, string message)
        => new(HostEnvelopeAdmission.Refused(reason, message));
}
