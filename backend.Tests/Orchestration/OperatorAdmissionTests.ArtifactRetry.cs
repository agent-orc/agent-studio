using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Security;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class OperatorAdmissionTests
{
    [Fact]
    public async Task Artifact_retry_permission_requires_family_admission_and_replays_its_key()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        var (journal, permission) = f.UseArtifactRetryStore();
        f.WriteArtifactOffer(journal);
        var sample = f.NewRequest(f.Artifact, paired: true);
        var shadow = await f.PreviewAsync(f.Artifact, sample);
        Assert.Equal("family-disabled-or-changed", shadow.Decision.Reason);
        Assert.False(File.Exists(permission));
        await f.Reviews.RateAsync(f.Scope, f.Artifact, new(sample.CaseId, sample.CaseRevision, true, true, false),
            f.Owner, default);

        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        var applied = await f.ApplyAsync(permit);
        Assert.Equal("applied", applied.Status);
        Assert.Equal("artifact-retry:" + new string('c', 64), applied.Platform?.Receipt);
        using var saved = JsonDocument.Parse(File.ReadAllText(permission));
        Assert.Equal(applied.WriteKey, saved.RootElement.GetProperty("writeKey").GetString());
        Assert.Equal(f.Scope.Project, saved.RootElement.GetProperty("scope").GetProperty("project").GetString());
        Assert.Equal(permit.ExpiresAt, saved.RootElement.GetProperty("expiresAt").GetDateTimeOffset());

        f.WriteArtifactOffer(journal, "cancelled");
        // Simulate losing the OP-06 result after the receiver had committed.
        f.Journal.Update(state =>
        {
            state.Effects[0] = state.Effects[0] with { Receipt = null };
            return true;
        });
        f.RestartWithArtifactRetryStore();
        Assert.Equal(applied, await f.ApplyAsync(permit));
        Assert.Equal("compensation-unavailable", (await f.ApplyAsync(permit, undo: true)).Reason);
        Assert.True(File.Exists(permission));
    }

    [Fact]
    public async Task Artifact_retry_offer_changed_after_preview_refuses_permission()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        var (journal, permission) = f.UseArtifactRetryStore();
        f.WriteArtifactOffer(journal);
        await f.EnableAsync(f.Artifact);
        var permit = await f.PermitAsync(f.Artifact);
        f.WriteArtifactOffer(journal, "cancelled");

        var refused = await f.ApplyAsync(permit);
        Assert.Equal("refused", refused.Status);
        Assert.False(File.Exists(permission));
        Assert.NotEqual(OperatorAdmissionOutcome.WouldApply,
            (await f.PreviewAsync(f.Artifact, f.NewRequest(f.Artifact))).Decision.Outcome);
    }

    private sealed partial class Fixture
    {
        private static OperatorFamilyCatalog.ArtifactRetryArguments ExactArtifactArguments() =>
            new(Host, "engine", new string('a', 40), new string('b', 64), "1.2.3",
                "generation-1", new string('c', 64), new string('d', 64), new string('e', 64));

        internal (string Journal, string Permission) UseArtifactRetryStore()
        {
            var directory = Path.Combine(_root, "build-requests");
            Directory.CreateDirectory(directory);
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _config["OperatorArtifactRetry:Directory"] = directory;
            RestartWithArtifactRetryStore();
            var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ExactArtifactArguments().RequestId)));
            var journal = Path.Combine(directory, name + ".json");
            File.WriteAllText(journal + ".lock", "");
            return (journal, Path.ChangeExtension(journal, ".permit.json"));
        }

        internal void RestartWithArtifactRetryStore()
        {
            Restart();
            var effect = new ArtifactRetryEffect(_config, new AtomicJsonFileWriter(), Clock);
            Reviews = new(Journal, _cases, _authority, new([effect, CardWriter]), Clock);
            Admission = MakeAdmission(_cases, effect);
        }

        internal void WriteArtifactOffer(string journal, string status = "offered")
        {
            var arguments = ExactArtifactArguments();
            File.WriteAllText(journal, JsonSerializer.Serialize(new
            {
                status = "failed", evidenceStatus = "verified", arguments.RequestId, arguments.Commit,
                manifestSha256 = arguments.Manifest,
                artifactRetry = new { status, expiresAt = Clock.GetUtcNow().AddDays(12), scope = Scope, arguments },
            }, OperatorAdmissionJournal.Json));
        }
    }
}
