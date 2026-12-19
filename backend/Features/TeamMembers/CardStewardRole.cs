namespace AgentStudio.TeamMembers;

internal static class CardStewardRole
{
    internal const string Id = "card-steward";
    internal const string Object = AgentStudio.Security.OperatorOperationIds.CardObject;
    internal const string Area = "cards.admission";

    internal static bool Is(TeamMemberActivationV1 activation) =>
        (activation.RoleId ?? activation.Descriptor.Id) == Id;
}
