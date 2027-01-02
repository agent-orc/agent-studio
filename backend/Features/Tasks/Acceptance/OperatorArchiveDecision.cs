namespace AgentStudio.Tasks;

/// <summary>
/// What <see cref="OperatorArchivePolicy.Decide"/> decided: a refusal, or an
/// archive that runs. <see cref="Admission"/> is set when it runs as an
/// archive override at level <c>free</c>.
/// </summary>
internal sealed record OperatorArchiveDecision(IResult? Refusal, FreeArchiveAdmission? Admission = null, TaskIntegrationStatus? Status = null);
