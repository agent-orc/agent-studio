using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public enum ReservationRole { Coding, Review, Post, Gate }

public sealed record HostReservationOccupancy(
    int Coding, int Review, int Post, int Gates, int LegacyGrantGates, long HalfCores, bool HasActiveMergeGate, bool HasActiveAuthorCheck = false);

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
        string? gateSubjectKind = null, bool reserveForAuthorCheck = false)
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
            reserveForAuthorCheck |= occupied.HasActiveAuthorCheck && role is ReservationRole.Coding or ReservationRole.Post;
            var reserveForMerge = role == ReservationRole.Gate && gateSubjectKind == GateSubjectKinds.PostMerge
                && !occupied.HasActiveMergeGate;
            var shared = SharedSlots(physicalEnrolment, role, occupied, reserveForMerge || reserveForAuthorCheck);
            return shared.Admitted
                ? DecidePhysical(capacity!, appliedVersion, role, occupied, reserveForMerge, requestedHalfCores, reserveForAuthorCheck)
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
        int? requestedHalfCores, bool reserveForAuthorCheck)
    {
        var profile = capacity.PhysicalReservation!;
        if (appliedVersion != capacity.AllocationVersion)
            return Refuse("allocation-version-mismatch",
                $"Physical host '{capacity.HostId}' requires allocation version {capacity.AllocationVersion}.");

        var charge = role switch
        {
            ReservationRole.Coding => profile.CodingHalfCores,
            ReservationRole.Review => profile.ReviewHalfCores,
            ReservationRole.Post => requestedHalfCores ?? profile.PostHalfCores,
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

        return new(HostEnvelopeAdmission.Open, new(capacity.HostId, capacity.AllocationVersion, charge));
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
