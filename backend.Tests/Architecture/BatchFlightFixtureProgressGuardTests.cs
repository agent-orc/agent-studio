using System.Text.RegularExpressions;
using Xunit;

namespace AgentStudio.Tests.Architecture;

public sealed class BatchFlightFixtureProgressGuardTests
{
    private static readonly Regex FixedWait = new(
        @"\b(?:Task\s*\.\s*Delay|Thread\s*\.\s*Sleep|SpinWait\s*\.\s*SpinUntil)\s*\("
        + @"|\bfor\s*\(|\bwhile\s*\([^\r\n]*(?:\+\+|--)",
        RegexOptions.CultureInvariant);

    [Fact]
    public void Flight_and_crash_fixtures_await_acknowledgements_instead_of_counting_ticks_or_sleeps()
    {
        var root = CSharpSourceScanner.RepoRoot();
        string[] fixtures = ["FaultInjection", "FlightClaims", "FlightLiveness", "FlightProgress", "FlightQueue"];
        var violations = fixtures.SelectMany(fixture =>
        {
            var name = $"BatchGatePilotServiceTests.{fixture}.cs";
            var source = CSharpSourceScanner.Read(Path.Combine(root, "backend.Tests", name));
            return FindFixedWaits(source).Select(line => $"{name}:{line}");
        });
        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("for (var tick = 0; tick < Ticks && !Done(); tick++) await pilot.TickAsync(ct);", true)]
    [InlineData("while (attempt++ < 200 && !Done()) await pilot.TickAsync(ct);", true)]
    [InlineData("await Task.Delay(50);", true)]
    [InlineData("Thread.Sleep(50);", true)]
    [InlineData("while (!Done()) { await pilot.TickAsync(ct); await exit.WaitAsync(deadline); }", false)]
    [InlineData("foreach (var point in CrashPoints(writes)) AssertRecovered(point);", false)]
    [InlineData("// Do not await Task.Delay(50).\nawait acknowledged.WaitAsync(deadline);", false)]
    public void Guard_distinguishes_tick_and_sleep_budgets_from_acknowledgements(string source, bool rejects)
        => Assert.Equal(rejects, FindFixedWaits(source).Any());

    private static IEnumerable<int> FindFixedWaits(string source)
    {
        var code = CSharpSourceScanner.MaskCommentsAndLiterals(source);
        return FixedWait.Matches(code).Select(match => CSharpSourceScanner.LineAt(code, match.Index));
    }
}
