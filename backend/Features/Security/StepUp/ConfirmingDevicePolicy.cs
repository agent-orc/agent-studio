namespace AgentStudio.Security;

internal enum DeviceAdmission { Allow, Queue, Confirm, Refuse }

internal static class ConfirmingDevicePolicy
{
    internal static bool VerifiedSecurityKey(IEnumerable<StudioPasskey> registrations, string? verifiedKeyId)
        => verifiedKeyId is not null && registrations.Any(key => key.Id == verifiedKeyId && key.DeviceBound);

    internal static bool CanReadRequest(bool sameOwner, bool sameSession, bool crossSessionAccess)
        => sameOwner && (sameSession || crossSessionAccess);

    /// <summary>A decision on a queued request always needs a live, matching request and current trust.</summary>
    internal static DeviceAdmission Decide(string action, bool protectedOperation, bool protectionEnabled,
        bool trusted, bool recoveryCode, bool confirming, bool matchesRequest)
    {
        if (confirming) return trusted && matchesRequest ? DeviceAdmission.Confirm : DeviceAdmission.Refuse;
        if (!protectionEnabled || trusted || (!protectedOperation && !ProtectsAction(action))) return DeviceAdmission.Allow;
        if (action == StepUpActions.DeviceMark && recoveryCode) return DeviceAdmission.Allow;
        return DeviceAdmission.Queue;
    }

    internal static bool ProtectsAction(string action) => action is
        StepUpActions.ApiTokenCreate or StepUpActions.ServiceAccountTokenCreate or
        StepUpActions.RoleBindingAdd or StepUpActions.RoleBindingRemove or StepUpActions.GroupMembersAdd or
        StepUpActions.ServiceAccountCreate or StepUpActions.OperatorAgentCreate or
        StepUpActions.UserCreate or StepUpActions.UserInvite or StepUpActions.UserAccessWiden or
        StepUpActions.UserPasswordReset or StepUpActions.AuthenticatorAdd or StepUpActions.PasskeyAdd or
        StepUpActions.FactorRemove or StepUpActions.DeviceMark or StepUpActions.DeviceRemove;

    internal static bool ProtectsOperation(string operation) => operation is
        OperatorOperationIds.AccessChange or OperatorOperationIds.GrantChange or OperatorOperationIds.CatalogueChange or
        OperatorOperationIds.SecretsChange or OperatorOperationIds.KeysRotate or OperatorOperationIds.HostEnrollment or
        OperatorOperationIds.DataDelete;
}
