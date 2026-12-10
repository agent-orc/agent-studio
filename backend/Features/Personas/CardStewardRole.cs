namespace AgentStudio.Personas;

internal static class CardStewardRole
{
    internal const string Id = "card-steward";
    internal const string Object = AgentStudio.Security.OperatorOperationIds.CardObject;
    internal const string Area = "cards.admission";

    internal static bool Is(PersonaActivationV1 activation) =>
        (activation.RoleId ?? activation.Descriptor.Id) == Id;
}
