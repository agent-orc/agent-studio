using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-5721: the failed tests of one test command, read from its console output and its TRX report.
/// The runner keeps only the end of a long output, so an early failure can be named by the report alone.
/// </summary>
/// <param name="All">Every failed test name, without theory arguments and without a limit.</param>
/// <param name="Messages">The first error of each test in <see cref="Recorded"/>.</param>
/// <param name="WholeRepeatReason">Why the names cannot replace a repeat of the whole command; null when they can.</param>
internal sealed record PostMergeFailedTests(IReadOnlyList<string> All, IReadOnlyDictionary<string, string> Messages,
    string? WholeRepeatReason)
{
    public const int MaximumTests = 64;
    private const int MaximumNameLength = 256;
    private const int MaximumMessageLength = 2000;

    /// <summary>The names a receipt can hold.</summary>
    public IReadOnlyList<string> Recorded => All.Take(MaximumTests).ToArray();

    public static PostMergeFailedTests Read(string command, string output, FullCheckReport? report)
    {
        // Vitest reports do not carry the "file > suite > case" name of the console.
        var dotnet = report is not null && !FullCheckReport.IsFrontend(command);
        var cases = dotnet ? report!.Read() : null;
        var failed = cases?.Where(item => item.Outcome == "failed").ToArray() ?? [];
        var names = PostMergeAttributor.AllFailedTests(output).ToList();
        var fromOutput = names.ToHashSet(StringComparer.Ordinal);
        var known = names.ToHashSet(StringComparer.Ordinal);
        var messages = new Dictionary<string, string>(StringComparer.Ordinal);
        var unusable = false;
        foreach (var item in failed)
        {
            // The console shows the display name. It stands for the same failure, not for a second one.
            var printed = PostMergeAttributor.AllFailedTests("Failed " + item.Name).FirstOrDefault();
            var name = MethodName(item);
            unusable |= name is null;
            if (name is not null && printed is not null && printed != name && known.Remove(printed))
            {
                names.Remove(printed);
                fromOutput.Remove(printed);
            }
            // A failure without a method name keeps its printed name, so that it still blocks.
            name ??= printed ?? item.Name[..Math.Min(item.Name.Length, MaximumNameLength)];
            if (known.Add(name)) names.Add(name);
            if (!string.IsNullOrWhiteSpace(item.Message)) messages.TryAdd(name, item.Message);
        }

        var reason = names.Count switch
        {
            0 => "neither the output nor the test report names a failed test (" + (!dotnet
                ? "the command has no .NET test report" : cases is null
                ? "the test report is missing or unreadable" : "the test report has no failed test") + ")",
            > MaximumTests => $"{names.Count} failed tests exceed the limit of {MaximumTests}",
            _ => unusable ? "the test report has a failed test without a class and method name" : null,
        };
        return new(names, names.Take(MaximumTests).ToDictionary(test => test, test =>
        {
            // Without its console block a test can still have a late summary line, followed by unrelated text.
            var error = fromOutput.Contains(test) ? TestFailureMessages.FirstError(output, test) : TestFailureMessages.NotRecorded;
            if (error == TestFailureMessages.NotRecorded) error = messages.GetValueOrDefault(test, error);
            return error[..Math.Min(error.Length, MaximumMessageLength)];
        }, StringComparer.Ordinal), reason);
    }

    /// <summary>Class and method name of a result, or null when a custom display name hides the method.</summary>
    private static string? MethodName(FullCheckCase item)
    {
        if (item.ClassName.Length == 0 || !item.Name.StartsWith(item.ClassName + ".", StringComparison.Ordinal)) return null;
        var method = Regex.Match(item.Name[(item.ClassName.Length + 1)..], @"^[A-Za-z_][A-Za-z0-9_]*(?=$|[(<])");
        var name = item.ClassName + "." + method.Value;
        return method.Success && name.Length <= MaximumNameLength ? name : null;
    }
}
