using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ArtifactPackagePlannerTests
{
    private const long MiB = 1024 * 1024;
    private static readonly ArtifactTransferLimitsResponse Limits = new(25 * MiB, 8 * MiB, 100 * MiB, MaxFilesPerRequest: 50);

    [Fact]
    public void Four_hundred_files_of_65_kilobytes_fit_into_eight_packages()
        => Assert.Equal(8, Plan(Enumerable.Repeat(65L * 1024, 400), Limits).Count);

    [Fact]
    public void The_content_limit_closes_a_package_before_the_file_count()
        => Assert.Equal([3, 3, 1], Plan(Enumerable.Repeat(2 * MiB, 7), Limits).Select(package => package.Length));

    [Fact]
    public void A_file_over_the_package_limit_travels_alone()
    {
        var plan = Plan([10, 5 * MiB, 20], Limits, largestPackagedFile: 4 * MiB);
        Assert.Contains(plan, package => package is [5 * MiB]);
        Assert.Contains(plan, package => package is [10, 20]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public void A_server_without_package_support_gets_one_file_per_request(int? advertised)
        => Assert.All(Plan([1, 2, 3], Limits with { MaxFilesPerRequest = advertised }), package => Assert.Single(package));

    [Fact]
    public void A_small_request_budget_lowers_the_package_size()
        => Assert.Equal([1, 1], Plan([MiB, MiB], Limits with { MaxRequestBodyBytes = 3 * MiB }).Select(package => package.Length));

    [Fact]
    public void A_server_that_advertises_more_files_does_not_raise_the_runner_limit()
        => Assert.Equal([50, 10], Plan(Enumerable.Repeat(1L, 60), Limits with { MaxFilesPerRequest = 500 }).Select(package => package.Length));

    [Fact]
    public void A_torn_journal_line_is_ignored_and_the_next_record_is_kept()
    {
        var root = Path.Combine(Path.GetTempPath(), "acknowledged-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = new ArtifactTransferCandidate("/a", "results/a", 1, "aa");
            var second = new ArtifactTransferCandidate("/b", "results/b", 1, "bb");
            ArtifactAcknowledgementJournal.Open(root, "AGT-1", "attempt").Record([first]);
            var path = Assert.Single(Directory.GetFiles(root, "acknowledged.jsonl", SearchOption.AllDirectories));
            File.AppendAllText(path, "{\"path\":\"results/t");
            ArtifactAcknowledgementJournal.Open(root, "AGT-1", "attempt").Record([second]);

            var reopened = ArtifactAcknowledgementJournal.Open(root, "AGT-1", "attempt");
            Assert.True(reopened.Contains(first));
            Assert.True(reopened.Contains(second));
            Assert.False(reopened.Contains(first with { Sha256 = "changed" }));
            Assert.False(ArtifactAcknowledgementJournal.Open(root, "AGT-1", "other-attempt").Contains(first));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static List<long[]> Plan(
        IEnumerable<long> sizes, ArtifactTransferLimitsResponse limits, long largestPackagedFile = 6 * MiB)
        => ArtifactPackagePlanner.Plan(
                sizes.Select((size, index) => new ArtifactTransferCandidate($"/{index}", $"results/{index}", size)).ToList(),
                limits, largestPackagedFile)
            .Select(package => package.Select(file => file.SizeBytes).ToArray()).ToList();
}
