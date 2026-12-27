namespace AgentStudio.TeamMembers;

/// <summary>Decides which local calendar days carry a report. The scheduler and the descriptor validator share it.</summary>
internal static class TeamMemberReportRhythm
{
    /// <summary>
    /// With named days and a period of whole weeks, each named day is first due at or after the activation
    /// and then once per period. Every other cadence counts whole periods from the activation day.
    /// </summary>
    /// <param name="dueOnActivationDay">Whether the due time on the activation day is at or after the activation.</param>
    internal static bool IsReportDay(TeamMemberCadenceV1 cadence, DateTime activationDay, bool dueOnActivationDay, DateTime day)
    {
        var period = PeriodDays(cadence);
        var namedDaysSetRhythm = cadence.Days is not null && period % 7 == 0;
        var start = namedDaysSetRhythm && !dueOnActivationDay ? activationDay.Date.AddDays(1) : activationDay.Date;
        var elapsed = (day.Date - start).Days;
        return elapsed >= 0 && elapsed % period < (namedDaysSetRhythm ? 7 : 1)
            && cadence.Days?.Contains(day.DayOfWeek.ToString().ToLowerInvariant()) != false;
    }

    /// <summary>Seven periods visit every weekday the cadence can reach.</summary>
    internal static int HorizonDays(TeamMemberCadenceV1 cadence) => 7 * PeriodDays(cadence);

    /// <summary>The named days that an activation on some weekday would never run on.</summary>
    internal static IReadOnlyList<string> UnreachableDays(TeamMemberCadenceV1 cadence)
    {
        var activationDays = Enumerable.Range(1, 7).Select(day => new DateTime(2026, 1, day)).ToArray();
        return (cadence.Days ?? []).Where(name =>
        {
            var single = cadence with { Days = [name] };
            return activationDays.Any(activation => !Enumerable.Range(0, HorizonDays(cadence) + 1)
                .Any(offset => IsReportDay(single, activation, false, activation.AddDays(offset))));
        }).ToArray();
    }

    private static int PeriodDays(TeamMemberCadenceV1 cadence)
        => (int)TeamMemberDescriptorValidator.ReportPeriod(cadence).TotalDays;
}
