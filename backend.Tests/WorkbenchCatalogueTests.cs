using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class WorkbenchCatalogueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workbench-tests-" + Guid.NewGuid().ToString("N"));
    // A fixed clock keeps review-due checks independent of the day the suite runs.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "workbench-outside-" + Guid.NewGuid().ToString("N"));

    public WorkbenchCatalogueTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        var linkedWorkbench = Path.Combine(_root, "docs", "workbenches", "linked");
        try
        {
            if (Directory.Exists(linkedWorkbench)
                && (File.GetAttributes(linkedWorkbench) & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(linkedWorkbench);
        }
        catch { }
        try { Directory.Delete(_root, true); } catch { }
        try { Directory.Delete(_outside, true); } catch { }
    }

    [Fact]
    public void IntegrationCandidate_AssignsDocumentKeyBeforeGateWithoutChangingDelivery()
    {
        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        File.WriteAllText(Path.Combine(_root, "base.txt"), "base\n");
        var legacyPath = Path.Combine(_root, "docs", "workbenches", "legacy-dossier", "workbench.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
        File.WriteAllText(legacyPath,
            "{\"schemaVersion\":1,\"id\":\"legacy-dossier\",\"title\":\"Legacy\"}\n");
        RunGit("add", ".");
        RunGit("commit", "-m", "base");
        var baseSha = RunGit("rev-parse", "HEAD").Trim();
        var descriptorPath = Path.Combine(_root, "docs", "workbenches", "new-dossier", "workbench.json");
        Directory.CreateDirectory(Path.GetDirectoryName(descriptorPath)!);
        File.WriteAllText(descriptorPath,
            "{\"schemaVersion\":1,\"id\":\"new-dossier\",\"title\":\"New\"}\n");
        RunGit("add", ".");
        RunGit("commit", "-m", "delivery");
        var deliverySha = RunGit("rev-parse", "HEAD").Trim();
        var (_, registry) = ServiceWithRegistry();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var git = IntegrationGit();

        var keyed = git.IncludeDocumentKeysInCandidate(_root, baseSha, deliverySha, project, registry);

        Assert.True(keyed.Success, keyed.Error);
        Assert.NotEqual(deliverySha, keyed.Sha);
        Assert.Equal(deliverySha, RunGit("rev-parse", $"{keyed.Sha}^1").Trim());
        Assert.DoesNotContain("\"key\"", RunGit("show", $"{deliverySha}:docs/workbenches/new-dossier/workbench.json"));
        Assert.Contains($"\"key\": \"{project.ShortCode}-W1\"",
            RunGit("show", $"{keyed.Sha}:docs/workbenches/new-dossier/workbench.json"));
        Assert.DoesNotContain("\"key\"",
            RunGit("show", $"{keyed.Sha}:docs/workbenches/legacy-dossier/workbench.json"));
    }

    [Fact]
    public void IntegrationMerge_AmendsKeyIntoTheGatedCommit()
    {
        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        File.WriteAllText(Path.Combine(_root, "base.txt"), "base\n");
        RunGit("add", ".");
        RunGit("commit", "-m", "base");
        var baseSha = RunGit("rev-parse", "HEAD").Trim();
        var descriptorPath = Path.Combine(_root, "docs", "workbenches", "new-dossier", "workbench.json");
        Directory.CreateDirectory(Path.GetDirectoryName(descriptorPath)!);
        File.WriteAllText(descriptorPath,
            "{\"schemaVersion\":1,\"id\":\"new-dossier\",\"title\":\"New\"}\n");
        RunGit("add", ".");
        RunGit("commit", "-m", "delivery");
        var mergedSha = RunGit("rev-parse", "HEAD").Trim();
        var (_, registry) = ServiceWithRegistry();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var git = IntegrationGit();

        var keyed = git.IncludeDocumentKeysInIntegrationMerge(_root, "develop", baseSha, mergedSha,
            project, registry);

        Assert.True(keyed.Success, keyed.Error);
        Assert.NotEqual(mergedSha, keyed.Sha);
        Assert.Equal(keyed.Sha, RunGit("rev-parse", "HEAD").Trim());
        Assert.Equal(baseSha, RunGit("rev-parse", "HEAD^1").Trim());
        Assert.Contains($"\"key\": \"{project.ShortCode}-W1\"",
            File.ReadAllText(descriptorPath));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void RepositoryDescriptors_DeserializeImplementationTasks()
    {
        var root = RepositoryRoot.Find();
        var paths = Directory.GetFiles(Path.Combine(root, "docs"), "workbench.json", SearchOption.AllDirectories);
        Assert.NotEmpty(paths);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            var error = Record.Exception(() =>
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (!document.RootElement.TryGetProperty("implementationTasks", out var tasks))
                    return;

                // The catalogue supports legacy task-key strings alongside typed card entries.
                // Deserialize the cards strictly so the loader's malformed-scope recovery cannot hide bad data.
                foreach (var task in tasks.EnumerateArray())
                {
                    if (task.ValueKind == JsonValueKind.String)
                        continue;
                    _ = task.Deserialize<ConceptImplementationTask>(options);
                }
            });
            Assert.True(error is null, $"{Path.GetRelativePath(root, path)}: {error}");
        }
    }

    [Fact]
    public void List_KeepsLegacyImplementationTaskKeysAsDossierSlices()
    {
        WriteWorkbench("legacy-slices", "Legacy slices", "active", "2026-07-10T10:00:00Z");
        var descriptorPath = Path.Combine(_root, "docs", "workbenches", "legacy-slices", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(descriptorPath))!.AsObject();
        descriptor["implementationTasks"] = new JsonArray(JsonValue.Create("AGT-1"), JsonValue.Create("AGT-2"));
        File.WriteAllText(descriptorPath, descriptor.ToJsonString());

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid);
        Assert.Equal(["AGT-1", "AGT-2"], item.ImplementationTaskKeys);
    }

    [Fact]
    public void List_KeepsADescriptorWithAStringAcceptanceScopeValid()
    {
        WriteWorkbench("string-scope", "String scope", "active", "2026-07-10T10:00:00Z");
        WriteImplementationTasks("string-scope", """
            [
              {"title":"Sentence scope","promptMarkdown":"Do it.","acceptanceScope":"One sentence."},
              {"title":"Object scope","promptMarkdown":"Do it.","acceptanceScope":
                {"deliveryMode":"bounded-slice","slice":"Object","criteria":["Works"]}}
            ]
            """);

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal(2, item.ImplementationTasks.Count);
        var malformed = item.ImplementationTasks[0];
        Assert.Equal("Sentence scope", malformed.Title);
        Assert.Null(malformed.AcceptanceScope);
        Assert.Equal("implementationTasks[0].acceptanceScope has an unsupported string shape; "
            + ConceptImplementationTaskReader.AcceptanceScopeFixHint + ".", malformed.AcceptanceScopeFinding);
        Assert.Single(item.ImplementationTasks, task => task.AcceptanceScopeFinding != null);
    }

    [Fact]
    public void List_KeepsAValidObjectAcceptanceScopeUnchanged()
    {
        WriteWorkbench("object-scope", "Object scope", "active", "2026-07-10T10:00:00Z");
        WriteImplementationTasks("object-scope", """
            [{"title":"Object scope","promptMarkdown":"Do it.","acceptanceScope":
              {"deliveryMode":"bounded-slice","slice":"Object","criteria":["Works"]}}]
            """);

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        var task = Assert.Single(item.ImplementationTasks);
        Assert.Null(task.AcceptanceScopeFinding);
        Assert.Equal(TaskAcceptanceDeliveryModes.BoundedSlice, task.AcceptanceScope!.DeliveryMode);
        Assert.Equal("Object", task.AcceptanceScope.Slice);
        Assert.Equal(["Works"], task.AcceptanceScope.Criteria);
    }

    [Fact]
    public void List_LoadsTheMergeGateEconomicsDescriptorFromDevelop()
    {
        // Copy of docs/merge-gate-economics/workbench.json on develop (AGT-5226): six string scopes.
        var dir = Path.Combine(_root, "docs", "merge-gate-economics");
        Directory.CreateDirectory(dir);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "workbench-descriptors",
            "merge-gate-economics.workbench.json"), Path.Combine(dir, "workbench.json"));
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>Merge gate economics</h1>");

        var item = Assert.Single(Service().List("Project", includeHistory: true)!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal("merge-gate-economics", item.Id);
        Assert.Equal(6, item.ImplementationTasks.Count);
        Assert.All(item.ImplementationTasks.Select((task, index) => (task, index)), pair =>
        {
            Assert.Null(pair.task.AcceptanceScope);
            Assert.Equal($"implementationTasks[{pair.index}].acceptanceScope has an unsupported string shape; "
                + ConceptImplementationTaskReader.AcceptanceScopeFixHint + ".", pair.task.AcceptanceScopeFinding);
        });
    }

    [Fact]
    public void HygieneDescriptorProbe_DoesNotReportAStringAcceptanceScopeAsInvalid()
    {
        WriteWorkbench("string-scope", "String scope", "active", "2026-07-10T10:00:00Z");
        WriteImplementationTasks("string-scope",
            """[{"title":"Sentence scope","promptMarkdown":"Do it.","acceptanceScope":"One sentence."}]""");
        var broken = Path.Combine(_root, "docs", "workbenches", "broken");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "workbench.json"), "{not-json");
        var probe = new AgentStudio.Watcher.HygieneDescriptorProbe(Service(),
            new ConfigurationBuilder().Build());

        var observations = probe.Collect(_root, new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        // The broken descriptor (stamped with the real file time) proves the probe ran;
        // the string scope is not reported.
        var observation = Assert.Single(observations);
        Assert.Equal("docs/workbenches/broken/workbench.json", observation.FingerprintKey);
    }

    private void WriteImplementationTasks(string id, string implementationTasksJson)
    {
        var path = Path.Combine(_root, "docs", "workbenches", id, "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["implementationTasks"] = JsonNode.Parse(implementationTasksJson);
        File.WriteAllText(path, descriptor.ToJsonString());
    }

    [Fact]
    public void List_ValidatesSortsAndKeepsInvalidEntriesVisible()
    {
        WriteWorkbench("older", "Older", "active", "2026-07-10T10:00:00Z");
        WriteWorkbench("newer", "Newer", "decision-pending", "2026-07-12T10:00:00Z");
        var invalid = Path.Combine(_root, "docs", "workbenches", "broken");
        Directory.CreateDirectory(invalid);
        File.WriteAllText(Path.Combine(invalid, "workbench.json"), "{not-json");

        var catalogue = Service().List("Project")!;

        Assert.Equal(3, catalogue.Count);
        Assert.Equal(new[] { "newer", "older" }, catalogue.Items.Where(x => x.Valid).Select(x => x.Id));
        Assert.Equal(1, catalogue.Items.Single(x => x.Id == "newer").OpenDecisionCount);
        Assert.Contains(catalogue.Items, x => x.Id == "broken" && !x.Valid && x.Error != null);
    }

    [Fact]
    public void List_CreatedDateUsesFirstDescriptorCommitAndExplicitDateWins()
    {
        WriteWorkbench("dated", "Dated", "active", "2026-07-10T10:00:00Z");
        Assert.Null(Assert.Single(Service().List("Project")!.Items).CreatedAtUtc);

        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "add descriptor");
        var first = DateTime.Parse(RunGit("log", "-1", "--format=%aI").Trim(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal);
        var path = Path.Combine(_root, "docs", "workbenches", "dated", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["summary"] = "Edited after creation";
        File.WriteAllText(path, descriptor.ToJsonString());
        RunGit("add", ".");
        RunGit("commit", "-m", "edit descriptor");
        Assert.Equal(first, Assert.Single(Service().List("Project")!.Items).CreatedAtUtc);

        descriptor["createdAt"] = "2025-01-02T03:04:05Z";
        File.WriteAllText(path, descriptor.ToJsonString());
        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Assert.Single(Service().List("Project")!.Items).CreatedAtUtc);
    }

    [Fact]
    public void FirstFileAdditionIndexKeepsOldestAdditionForEachDescriptor()
    {
        var additions = GitService.ParseFirstFileAdditions(
            "\u001e2026-09-01T00:00:00Z\n\ndocs/a/workbench.json\n"
            + "\u001e2026-08-01T00:00:00Z\n\ndocs/a/workbench.json\ndocs/b/workbench.json\n");
        Assert.Equal(new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc), additions["docs/a/workbench.json"]);
        Assert.Equal(additions["docs/a/workbench.json"], additions["docs/b/workbench.json"]);
    }

    [Fact]
    public void ListFromSource_UsesPinnedCommitForWikiSnapshotCreationDate()
    {
        WriteWorkbench("dated", "Dated", "active", "2026-07-10T10:00:00Z");
        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "add descriptor");
        var firstSha = RunGit("rev-parse", "HEAD").Trim();
        var firstDate = DateTime.Parse(RunGit("log", "-1", "--format=%aI").Trim(),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal);

        var snapshotDir = Path.Combine(_outside, "docs", "workbenches", "dated");
        Directory.CreateDirectory(snapshotDir);
        File.Copy(Path.Combine(_root, "docs", "workbenches", "dated", "workbench.json"),
            Path.Combine(snapshotDir, "workbench.json"));
        File.Copy(Path.Combine(_root, "docs", "workbenches", "dated", "index.html"),
            Path.Combine(snapshotDir, "index.html"));
        var source = new WikiSourceContext(_outside,
            new WikiSourceInfo("branch", "wiki", firstSha, firstSha[..8], false, null));
        Assert.Equal(firstDate,
            Assert.Single(Service().ListFromSource("Project", source).Items).CreatedAtUtc);
    }

    [Fact]
    public void List_AcceptsInformationalSnapshotDossiers()
    {
        WriteWorkbench("lagebild", "Lagebild", "active", "2026-08-03T04:00:00Z");
        var descriptorPath = Path.Combine(
            _root, "docs", "workbenches", "lagebild", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(descriptorPath))!.AsObject();
        descriptor["phase"] = "informational";
        File.WriteAllText(descriptorPath, descriptor.ToJsonString());

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal("informational", item.Phase);
        Assert.Equal("in-progress", item.LifecycleState);
    }

    [Theory]
    [InlineData("implementation")]
    [InlineData("verified")]
    [InlineData("concept")]
    public void List_ReadsUnsupportedPhaseAsAbsentWithOneFinding(string storedPhase)
    {
        WriteWorkbench("watcher-phase", "Watcher phase", "active", "2026-08-03T04:00:00Z");
        WriteWorkbench("no-phase", "No phase", "active", "2026-08-03T03:00:00Z");
        SetDescriptorPhase("watcher-phase", storedPhase);
        SetDescriptorPhase("no-phase", null);

        var items = Service().List("Project")!.Items;
        var item = Assert.Single(items, candidate => candidate.Id == "watcher-phase");
        var absent = Assert.Single(items, candidate => candidate.Id == "no-phase");

        Assert.True(item.Valid, item.Error);
        Assert.Null(item.Error);
        Assert.Null(item.Phase);
        var finding = Assert.Single(item.Findings);
        Assert.Equal(
            $"Unsupported phase '{storedPhase}' reads as absent; allowed phases are informational, shaping, testing, decision-ready.",
            finding);
        Assert.Equal(absent.LifecycleState, item.LifecycleState);
        Assert.Equal(absent.OpenDecisionCount, item.OpenDecisionCount);
        Assert.Empty(absent.Findings);
    }

    [Fact]
    public void List_KeepsAllowedPhaseWithoutFinding()
    {
        WriteWorkbench("allowed-phase", "Allowed phase", "active", "2026-08-03T04:00:00Z");

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal("testing", item.Phase);
        Assert.Empty(item.Findings);
    }

    [Fact]
    public void HygieneProbe_DoesNotReportUnsupportedPhasesAsInvalidDescriptors()
    {
        foreach (var phase in new[] { "implementation", "verified", "concept" })
        {
            WriteWorkbench($"phase-{phase}", phase, "active", "2026-08-03T04:00:00Z");
            SetDescriptorPhase($"phase-{phase}", phase);
        }
        WriteWorkbench("broken", "Broken", "unknown-status", "2026-08-03T04:00:00Z");
        var service = Service();
        // Key discovery rewrites descriptors first. An invalid row carries the
        // descriptor file time, so pin it before the grace period afterwards.
        Assert.NotNull(service.List("Project"));
        foreach (var descriptor in Directory.GetFiles(
                     Path.Combine(_root, "docs", "workbenches"), "workbench.json", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(descriptor, new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc));
        var probe = new AgentStudio.Watcher.HygieneDescriptorProbe(
            service, new ConfigurationBuilder().Build());

        var observations = probe.Collect(_root, _clock.GetUtcNow().UtcDateTime);

        var observation = Assert.Single(observations);
        Assert.Equal("docs/workbenches/broken/workbench.json", observation.FingerprintKey);
    }

    [Fact]
    public void List_ValidatesAndProjectsOptionalRelevanceReview()
    {
        WriteWorkbench("reviewed", "Reviewed", "active", "2026-09-12T10:00:00Z");
        var path = Path.Combine(_root, "docs", "workbenches", "reviewed", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["review"] = JsonNode.Parse("""
          {"verdict":"partially-superseded","supersededBy":["AGT-W51"],"reviewedAt":"2026-09-12T14:00:00Z","reviewedBy":"AGT-2784","note":"The storage contract remains current."}
          """);
        File.WriteAllText(path, descriptor.ToJsonString());

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal("partially-superseded", item.Review!.Verdict);
        Assert.Equal("AGT-W51", Assert.Single(item.Review.SupersededBy));
        Assert.Equal("AGT-2784", item.Review.ReviewedBy);
        Assert.False(item.ReviewDue);
    }

    [Fact]
    public void List_KeepsRecordOnlyOperatorChoicesCurrentAndPromotable()
    {
        WriteWorkbench("choices", "Choices", "decision-pending", "2026-09-25T12:56:00Z");
        var path = Path.Combine(_root, "docs", "workbenches", "choices", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["decision"] = JsonNode.Parse("""
          {
            "outcome":"record-only", "action":"recorded", "state":"succeeded",
            "operationId":"operator-20260925-choices",
            "sourceFingerprint":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "preparedAt":"2026-09-25T12:56:00Z", "preparedBy":"Operator",
            "confirmedAt":"2026-09-25T12:56:00Z", "confirmedBy":"Operator",
            "decidedAt":"2026-09-25T12:56:00Z",
            "responses":[{"decisionId":"choice","kind":"single","selectedOptionIds":["a"],"comment":"Chosen by operator."}]
          }
          """);
        File.WriteAllText(path, descriptor.ToJsonString());

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal("decision-pending", item.Status);
        Assert.Null(item.Decision);
        Assert.Equal("a", Assert.Single(item.RecordedResponses).SelectedOptionIds.Single());

        descriptor["status"] = "decided";
        File.WriteAllText(path, descriptor.ToJsonString());
        item = Assert.Single(Service().List("Project")!.Items);
        Assert.Equal("decided", item.Status);
        Assert.Equal(0, item.OpenDecisionCount);
        Assert.Equal("a", Assert.Single(item.RecordedResponses).SelectedOptionIds.Single());
    }

    [Fact]
    public void List_SchemaTwoAcceptedConceptKeepsRecordedChoicesAndClosesDecisionCount()
    {
        WriteSchemaTwoWorkbench("accepted-concept");
        var path = Path.Combine(_root, "docs", "workbenches", "accepted-concept", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["lifecycleState"] = "decided";
        descriptor["editedAt"] = "2026-09-25T12:57:00Z";
        descriptor["editedBy"] = "AGT-3649";
        descriptor["lifecycleHistory"]!.AsArray().Add(JsonNode.Parse("""
          {"state":"decided","editedBy":"AGT-3649","editedAt":"2026-09-25T12:57:00Z"}
          """));
        descriptor["decision"] = JsonNode.Parse("""
          {
            "outcome":"record-only", "action":"recorded", "state":"succeeded",
            "operationId":"operator-20260925-accepted",
            "sourceFingerprint":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "preparedAt":"2026-09-25T12:56:00Z", "preparedBy":"Operator",
            "confirmedAt":"2026-09-25T12:56:00Z", "confirmedBy":"Operator",
            "decidedAt":"2026-09-25T12:56:00Z",
            "responses":[{"decisionId":"choice","kind":"single","selectedOptionIds":["b"],"comment":"Selected by operator."}]
          }
          """);
        File.WriteAllText(path, descriptor.ToJsonString());

        var item = Assert.Single(Service().List("Project")!.Items);
        Assert.True(item.Valid, item.Error);
        Assert.Equal("decided", item.Status);
        Assert.Equal(0, item.OpenDecisionCount);
        Assert.Equal("b", Assert.Single(item.RecordedResponses).SelectedOptionIds.Single());
    }

    [Fact]
    public void List_RejectsMalformedRelevanceReview()
    {
        WriteWorkbench("reviewed", "Reviewed", "active", "2026-09-12T10:00:00Z");
        var path = Path.Combine(_root, "docs", "workbenches", "reviewed", "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["review"] = JsonNode.Parse("""
          {"verdict":"obsolete","supersededBy":[],"reviewedAt":"yesterday","reviewedBy":"unknown","note":""}
          """);
        File.WriteAllText(path, descriptor.ToJsonString());

        var item = Assert.Single(Service().List("Project", includeHistory: true)!.Items);

        Assert.False(item.Valid);
        Assert.Contains("review verdict", item.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Overview_UsesOneProjectionForWorkspaceAndProjectScopes()
    {
        WriteWorkbench("current", "Current", "active", "2026-07-12T10:00:00Z");
        WriteWorkbench("tracking", "Tracking", "decided", "2026-07-11T12:00:00Z");
        WriteWorkbench("discarded", "Discarded", "archived", "2026-07-11T10:00:00Z");
        WriteWorkbench("documented", "Documented", "documented", "2026-07-11T09:00:00Z");
        var service = Service();

        var overview = service.ListOverview(["Project"], "Project");

        Assert.Equal("Project", overview.ProjectName);
        Assert.Equal(4, overview.Count);
        Assert.Equal(2, overview.CurrentCount);
        Assert.Equal(2, overview.HistoryCount);
        Assert.All(overview.Items, item => Assert.Equal("Project", item.ProjectName));
    }

    [Fact]
    public void List_CountsValidInlineDecisionPointsAndIgnoresMalformedDuplicates()
    {
        WriteWorkbench("decision-count", "Decision count", "decision-pending", "2026-07-12T10:00:00Z");
        var entrypoint = Path.Combine(_root, "docs", "workbenches", "decision-count", "index.html");
        File.WriteAllText(entrypoint, """
          <section data-decision-id="route" data-decision-kind="single">
            <span data-option-id="direct">Direct</span>
          </section>
          <section data-decision-id="checks" data-decision-kind="multi">
            <span data-option-id="build">Build</span>
            <span data-option-id="e2e">E2E</span>
          </section>
          <section data-decision-id="route" data-decision-kind="confirm">
            <span data-option-id="duplicate">Duplicate</span>
          </section>
          <section data-decision-id="invalid id" data-decision-kind="single">
            <span data-option-id="ignored">Ignored</span>
          </section>
          <section data-decision-id="settled" data-decision-kind="single" data-decision-status="decided" data-selected-option-id="a">
            <span data-option-id="a">Settled</span>
          </section>
          """);

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.Equal(2, item.OpenDecisionCount);
    }

    [Fact]
    public void List_CountsDecisionReadyPointsBeforeTheLegacyStatusChanges()
    {
        WriteWorkbench("ready-phase", "Ready phase", "active", "2026-07-12T10:00:00Z");
        var directory = Path.Combine(_root, "docs", "workbenches", "ready-phase");
        var descriptorPath = Path.Combine(directory, "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(descriptorPath))!.AsObject();
        descriptor["phase"] = "decision-ready";
        File.WriteAllText(descriptorPath, descriptor.ToJsonString());
        File.WriteAllText(Path.Combine(directory, "index.html"), """
          <section data-decision-id="a" data-decision-kind="single"><span data-option-id="x">X</span></section>
          <section data-decision-id="b" data-decision-kind="confirm"><span data-option-id="y">Y</span></section>
          """);

        Assert.Equal(2, Assert.Single(Service().List("Project")!.Items).OpenDecisionCount);
    }

    [Fact]
    public void List_HidesSettledItemsUnlessHistoryRequested()
    {
        WriteWorkbench("current", "Current", "active", "2026-07-12T10:00:00Z");
        WriteWorkbench("tracking", "Tracking", "decided", "2026-07-11T11:00:00Z");
        WriteWorkbench("documented", "Documented", "documented", "2026-07-11T10:30:00Z");
        WriteWorkbench("done", "Done", "archived", "2026-07-11T10:00:00Z");
        Assert.Equal(new[] { "current", "tracking" }, Service().List("Project")!.Items.Select(item => item.Id));
        Assert.Equal(4, Service().List("Project", includeHistory: true)!.Items.Count);
    }

    [Fact]
    public void List_ProjectsUiPatternAndTolerantlyDefaultsMissingOrUnknownValues()
    {
        WriteWorkbench("visual", "Visual", "active", "2026-07-12T10:00:00Z", "ui");
        WriteWorkbench("reasoning", "Reasoning", "active", "2026-07-11T10:00:00Z", "concept");
        WriteWorkbench("legacy", "Legacy", "active", "2026-07-10T10:00:00Z");
        WriteWorkbench("future", "Future", "active", "2026-07-09T10:00:00Z", "spatial");

        var items = Service().List("Project")!.Items;

        Assert.All(items, item => Assert.True(item.Valid, item.Error));
        Assert.Equal("ui", items.Single(item => item.Id == "visual").Pattern);
        Assert.Equal("concept", items.Single(item => item.Id == "reasoning").Pattern);
        Assert.Equal("concept", items.Single(item => item.Id == "legacy").Pattern);
        Assert.Equal("concept", items.Single(item => item.Id == "future").Pattern);
    }

    [Fact]
    public void List_SchemaTwoUsesSharedLifecycleAsItsOnlyStoredState()
    {
        var dir = Path.Combine(_root, "docs", "workbenches", "shared-lifecycle");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>Shared lifecycle</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), """
          {
            "schemaVersion": 2,
            "id": "shared-lifecycle",
            "title": "Shared lifecycle",
            "summary": "Question",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "review-requested",
            "phase": "decision-ready",
            "editedBy": "Robert",
            "editedAt": "2026-07-21T05:46:33Z",
            "lifecycleHistory": [
              { "state": "review-requested", "editedBy": "Robert", "editedAt": "2026-07-21T05:46:33Z" }
            ]
          }
          """);

        var item = Assert.Single(Service().List("Project")!.Items);

        Assert.Equal("review-requested", item.LifecycleState);
        Assert.Equal("Robert", item.EditedBy);
        Assert.Single(item.LifecycleHistory!);
        Assert.Equal("active", item.Status); // compatibility projection, not stored metadata
    }

    [Fact]
    public void List_ProjectsDurableDecisionReceipt()
    {
        var dir = Path.Combine(_root, "docs", "workbenches", "settled-decision");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>Settled decision</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), """
          {
            "schemaVersion": 2,
            "id": "settled-decision",
            "title": "Settled decision",
            "summary": "Durable receipt",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "decided",
            "phase": "decision-ready",
            "editedBy": "Robert",
            "editedAt": "2026-07-26T10:02:00Z",
            "lifecycleHistory": [
              { "state": "decided", "editedBy": "Robert", "editedAt": "2026-07-26T10:02:00Z" }
            ],
            "decision": {
              "outcome": "feature-spawn",
              "state": "succeeded",
              "operationId": "workbench-ui-settled",
              "sourceRevision": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "sourceFingerprint": null,
              "preparedAt": "2026-07-26T10:00:00Z",
              "preparedBy": "Robert",
              "confirmedAt": "2026-07-26T10:01:00Z",
              "confirmedBy": "Robert",
              "decidedAt": "2026-07-26T10:02:00Z",
              "spawnedTaskKeys": ["AGT-2400"],
              "taskDraft": {
                "title": "Implement the decision",
                "goal": "Ship the confirmed Dossier direction.",
                "acceptanceCriteria": ["The direction is implemented and verified."],
                "evidenceLinks": [],
                "relatedTaskKeys": [],
                "initialLane": "1-preparation",
                "mode": "coding",
                "taskType": "feature"
              }
            }
          }
          """);

        var item = Assert.Single(Service().List("Project", includeHistory: true)!.Items);

        Assert.Equal("decided", item.Status);
        Assert.Equal("succeeded", item.DecisionStage);
        Assert.Equal("feature-spawn", item.Decision!.Outcome);
        Assert.Equal(new[] { "AGT-2400" }, item.Decision.SpawnedTaskKeys);
    }

    [Fact]
    public void List_SchemaTwoRejectsDuplicateLegacyStateAndMismatchedHistory()
    {
        var dir = Path.Combine(_root, "docs", "workbenches", "duplicate-state");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>Duplicate state</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), """
          {
            "schemaVersion": 2,
            "id": "duplicate-state",
            "title": "Duplicate state",
            "summary": "Invalid duplicate truth",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "decided",
            "status": "active",
            "editedBy": "Robert",
            "editedAt": "2026-07-21T05:46:33Z",
            "lifecycleHistory": [
              { "state": "decided", "editedBy": "Robert", "editedAt": "2026-07-21T05:46:33Z" }
            ]
          }
          """);
        var mismatchDir = Path.Combine(_root, "docs", "workbenches", "mismatched-history");
        Directory.CreateDirectory(mismatchDir);
        File.WriteAllText(Path.Combine(mismatchDir, "index.html"), "<h1>Mismatched history</h1>");
        File.WriteAllText(Path.Combine(mismatchDir, "workbench.json"), """
          {
            "schemaVersion": 2,
            "id": "mismatched-history",
            "title": "Mismatched history",
            "summary": "Invalid current projection",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "decided",
            "editedBy": "Robert",
            "editedAt": "2026-07-21T05:46:33Z",
            "lifecycleHistory": [
              { "state": "review-requested", "editedBy": "Robert", "editedAt": "2026-07-21T05:46:33Z" }
            ]
          }
          """);

        var items = Service().List("Project", includeHistory: true)!.Items;

        Assert.Equal(2, items.Count);
        Assert.Contains(items, item => item.Id == "duplicate-state" && !item.Valid
            && item.Error!.Contains("legacy status", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, item => item.Id == "mismatched-history" && !item.Valid
            && item.Error!.Contains("latest lifecycleHistory", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void List_ProjectsALegacyDecisionReceiptWithoutCouplingItToALifecycleState()
    {
        // Schema v1 has no lifecycleState, but it stores the receipt under the
        // same key. Without this projection the decision service cannot see the
        // operationId it wrote and answers a retry with 409 instead of the
        // settled result (AGT-2375).
        var dir = Path.Combine(_root, "docs", "workbenches", "legacy-settled");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>Legacy settled</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), $$"""
          {
            "schemaVersion": 1,
            "id": "legacy-settled",
            "title": "Legacy settled",
            "summary": "Question",
            "entrypoint": "index.html",
            "status": "archived",
            "updatedAt": "2026-07-26T10:02:00Z",
            "decision": {
              "outcome": "archive",
              "state": "succeeded",
              "operationId": "workbench-ui-legacy",
              "sourceFingerprint": "{{new string('a', 64)}}",
              "preparedAt": "2026-07-26T10:00:00Z",
              "preparedBy": "Robert",
              "confirmedAt": "2026-07-26T10:01:00Z",
              "confirmedBy": "Robert",
              "decidedAt": "2026-07-26T10:02:00Z",
              "reason": "The experiment disproved the direction.",
              "spawnedTaskKeys": []
            }
          }
          """);

        var item = Assert.Single(Service().List("Project", includeHistory: true)!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal("archived", item.Status); // still the flat v1 field, not a lifecycle projection
        Assert.Equal("archived", item.DecisionStage);
        Assert.Equal("workbench-ui-legacy", item.Decision!.OperationId);
    }

    [Fact]
    public void OwnsCanonicalPath_CoversBothDescriptorSchemas()
    {
        // The Wiki-classification archive bug is a property of workbench.json,
        // not of its version: the repository's Workbenches are overwhelmingly
        // schema v1, so a v2-only guard protected almost none of them.
        WriteWorkbench("legacy", "Legacy", "active", "2026-07-12T10:00:00Z");
        WriteSchemaTwoWorkbench("modern");
        Directory.CreateDirectory(Path.Combine(_root, "docs", "concepts"));
        File.WriteAllText(Path.Combine(_root, "docs", "concepts", "plain.md"), "# Plain\n");

        var service = Service();

        Assert.True(service.OwnsCanonicalPath("Project", "docs/workbenches/legacy/index.html"));
        Assert.True(service.OwnsCanonicalPath("Project", "workbenches/legacy/notes.md"));
        Assert.True(service.OwnsCanonicalPath("Project", "docs/workbenches/modern/index.html"));
        Assert.False(service.OwnsCanonicalPath("Project", "docs/concepts/plain.md"));
    }

    [Fact]
    public void LifecycleMergeKeepsSettledWorkbenchesVisibleForPulse()
    {
        WriteWorkbench("decision", "Decision", "decided", "2026-07-12T10:00:00Z");
        WriteWorkbench("documented", "Documented", "documented", "2026-07-11T11:00:00Z");
        WriteWorkbench("complete", "Complete", "archived", "2026-07-11T10:00:00Z");
        var catalogue = Service().List("Project", includeHistory: true)!;

        var merged = ProjectDocsService.MergeWorkbenchLifecycle(
            new WikiPulseLifecycle(true, null, 0, []), catalogue);

        Assert.Equal(3, merged.Count);
        Assert.Contains(merged.Items, item => item.WorkbenchId == "decision" && item.State == "decided");
        Assert.Contains(merged.Items, item => item.WorkbenchId == "documented" && item.State == "documented");
        Assert.Contains(merged.Items, item => item.WorkbenchId == "complete" && item.State == "done");
    }

    [Fact]
    public void Read_RejectsEscapingEntrypointAndDiscoversNamedLegacyPilot()
    {
        var dir = Path.Combine(_root, "docs", "workbenches", "escape");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "workbench.json"), """
          {"schemaVersion":1,"id":"escape","title":"Escape","summary":"Bad", "entrypoint":"../../../secret.html","status":"active","updatedAt":"2026-07-12T10:00:00Z"}
          """);
        Directory.CreateDirectory(Path.Combine(_root, "docs", "quality", "design"));
        File.WriteAllText(Path.Combine(_root, "docs", "quality", "design", "app-survey-2026-07-11.html"), "<h1>Survey</h1>");

        var service = Service();
        var catalogue = service.List("Project")!;
        Assert.Contains(catalogue.Items, x => x.Id == "escape" && !x.Valid);
        Assert.Contains(catalogue.Items, x => x.Id == "app-survey" && x.Valid);
        Assert.Null(service.Read("Project", "escape"));
        Assert.Equal("<h1>Survey</h1>", service.Read("Project", "app-survey")!.Html);
    }

    [SkippableFact]
    public void List_RejectsWorkbenchDirectorySymlinkThatEscapesRepository()
    {
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "index.html"), "<h1>Outside</h1>");
        File.WriteAllText(Path.Combine(_outside, "workbench.json"), """
          {"schemaVersion":1,"id":"linked","title":"Linked","summary":"Bad", "entrypoint":"index.html","status":"active","updatedAt":"2026-07-12T10:00:00Z"}
          """);
        var catalogueRoot = Path.Combine(_root, "docs", "workbenches");
        Directory.CreateDirectory(catalogueRoot);
        var link = Path.Combine(catalogueRoot, "linked");
        Skip.IfNot(TryCreateDirectoryLink(link, _outside),
            "Symbolic links and directory junctions are unavailable on this host.");

        var service = Service();
        var item = Assert.Single(service.List("Project")!.Items, candidate => candidate.Id == "linked");

        Assert.False(item.Valid);
        Assert.Contains("symbolic link", item.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(service.Read("Project", "linked"));
    }

    [Fact]
    public void List_RejectsHtmlOverTwentyMiBWithoutReadingIt()
    {
        var dir = Path.Combine(_root, "docs", "workbenches", "oversized");
        Directory.CreateDirectory(dir);
        using (var html = new FileStream(Path.Combine(dir, "index.html"), FileMode.Create, FileAccess.Write))
            html.SetLength(21L * 1024 * 1024);
        File.WriteAllText(Path.Combine(dir, "workbench.json"), """
          {"schemaVersion":1,"id":"oversized","title":"Oversized","summary":"Too large", "entrypoint":"index.html","status":"active","updatedAt":"2026-07-12T10:00:00Z"}
          """);

        var service = Service();
        var item = Assert.Single(service.List("Project")!.Items, candidate => candidate.Id == "oversized");

        Assert.False(item.Valid);
        Assert.Contains("20 MiB", item.Error);
        Assert.Null(service.Read("Project", "oversized"));
    }

    [Fact]
    public void Read_DoesNotLabelDirtyWorkingTreeBytesAsHeadRevision()
    {
        WriteWorkbench("provenance", "Provenance", "active", "2026-07-12T10:00:00Z");
        var service = Service();
        service.List("Project"); // persist the discovery key before establishing the clean revision
        RunGit("init");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "seed workbench");
        var head = RunGit("rev-parse", "HEAD").Trim();
        // Rebuild the Git boundary after the external test commit so this test
        // does not observe the short-lived pre-commit status cache.
        service = Service();

        var clean = service.Read("Project", "provenance")!;
        Assert.Equal(head, clean.Revision);
        Assert.False(clean.WorkingTreeModified);
        Assert.NotNull(clean.Fingerprint);

        File.AppendAllText(Path.Combine(_root, "docs", "workbenches", "provenance", "index.html"),
            "<p>Uncommitted bytes</p>");
        var dirty = service.Read("Project", "provenance")!;

        Assert.Null(dirty.Revision);
        Assert.True(dirty.WorkingTreeModified);
        Assert.NotEqual(clean.Fingerprint, dirty.Fingerprint);
        Assert.Contains("Uncommitted bytes", dirty.Html);
    }

    [Fact]
    public void ConfiguredWikiBranch_DrivesCatalogueAndDocumentRead_InsteadOfCheckout()
    {
        RunGit("init");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        WriteWorkbench("checkout-only", "Checkout only", "active", "2026-07-12T10:00:00Z");
        SetWorkbenchKey("checkout-only", "PRO-W1");
        RunGit("add", ".");
        RunGit("commit", "-m", "seed checkout workbench");
        var checkoutBranch = RunGit("branch", "--show-current").Trim();

        RunGit("checkout", "-b", "wiki-source");
        Directory.Delete(Path.Combine(_root, "docs", "workbenches", "checkout-only"), recursive: true);
        WriteWorkbench("branch-only", "Branch only", "active", "2026-07-13T10:00:00Z");
        SetWorkbenchKey("branch-only", "PRO-W2");
        RunGit("add", ".");
        RunGit("commit", "-m", "seed branch workbench");
        var branchRevision = RunGit("rev-parse", "HEAD").Trim();
        RunGit("checkout", checkoutBranch);

        var (service, registry) = ServiceWithRegistry();
        var project = registry.FindByIdOrDisplayName("Project")!;
        registry.SetWikiSourceBranch(project.Id, "wiki-source");

        var catalogue = service.List("Project", includeHistory: true)!;
        var item = Assert.Single(catalogue.Items);
        var document = service.Read("Project", item.Id)!;

        Assert.Equal("branch-only", item.Id);
        Assert.DoesNotContain(catalogue.Items, candidate => candidate.Id == "checkout-only");
        Assert.Contains("Branch only", document.Html);
        Assert.Equal("wiki-source", document.Branch);
        Assert.Equal(branchRevision, document.Revision);
        Assert.False(document.WorkingTreeModified);
    }

    [Fact]
    public void List_AssignsStableProjectKeys_AboveExistingFloor_AndKeepsThemAcrossRename()
    {
        WriteWorkbench("alpha", "Alpha", "active", "2026-07-12T10:00:00Z");
        WriteWorkbench("beta", "Beta", "active", "2026-07-13T10:00:00Z");
        var betaPath = Path.Combine(_root, "docs", "workbenches", "beta", "workbench.json");
        var betaDescriptor = JsonNode.Parse(File.ReadAllText(betaPath))!.AsObject();
        betaDescriptor["key"] = "PRO-W7";
        betaDescriptor["relatedTaskKeys"] = new JsonArray("PRO-41");
        File.WriteAllText(betaPath, betaDescriptor.ToJsonString());

        var service = Service();
        var first = service.List("Project", includeHistory: true)!;
        var alpha = Assert.Single(first.Items, item => item.Id == "alpha");
        var beta = Assert.Single(first.Items, item => item.Id == "beta");
        Assert.Equal("PRO-W8", alpha.Key);
        Assert.Equal("PRO-W7", beta.Key);
        Assert.Equal(new[] { "PRO-41" }, beta.RelatedTaskKeys);

        var alphaPath = Path.Combine(_root, "docs", "workbenches", "alpha", "workbench.json");
        using (var assigned = JsonDocument.Parse(File.ReadAllText(alphaPath)))
            Assert.Equal("PRO-W8", assigned.RootElement.GetProperty("key").GetString());

        var renamedDir = Path.Combine(_root, "docs", "workbenches", "renamed-alpha");
        Directory.Move(Path.GetDirectoryName(alphaPath)!, renamedDir);
        var renamedPath = Path.Combine(renamedDir, "workbench.json");
        var renamedDescriptor = JsonNode.Parse(File.ReadAllText(renamedPath))!.AsObject();
        renamedDescriptor["id"] = "renamed-alpha";
        File.WriteAllText(renamedPath, renamedDescriptor.ToJsonString());

        var afterRename = service.List("Project", includeHistory: true)!;
        Assert.Equal("PRO-W8", Assert.Single(afterRename.Items,
            item => item.Id == "renamed-alpha").Key);

        WriteWorkbench("gamma", "Gamma", "active", "2026-07-14T10:00:00Z");
        var afterNewDiscovery = service.List("Project", includeHistory: true)!;
        Assert.Equal("PRO-W9", Assert.Single(afterNewDiscovery.Items,
            item => item.Id == "gamma").Key);
    }

    [Fact]
    public void List_AssignsMissingKeys_CommitsThemAndLeavesTheRepositoryClean()
    {
        WriteWorkbench("discovered", "Discovered", "active", "2026-08-10T08:00:00Z");
        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "test: seed workbench without a key");
        var before = RunGit("rev-parse", "HEAD").Trim();
        var pushQueue = new WorkspaceArtifactPushQueue();

        var item = Assert.Single(Service(pushQueue).List("Project", includeHistory: true)!.Items);

        var after = RunGit("rev-parse", "HEAD").Trim();
        Assert.Equal("PRO-W1", item.Key);
        Assert.NotEqual(before, after);
        Assert.Equal("chore(workbench): assign document keys", RunGit("log", "-1", "--format=%s").Trim());
        Assert.Contains(ManagedRepositoryMutationService.DocumentKeyCommitTrailer,
            RunGit("log", "-1", "--format=%B"));
        Assert.Equal(string.Empty, RunGit("status", "--porcelain"));
        Assert.True(pushQueue.Reader.TryRead(out var push));
        Assert.Equal(after, push!.Sha);
        Assert.Equal("develop", push.TargetBranch);
        Assert.Equal("Project", push.Project);
    }

    [Fact]
    public void List_LeavesAKeylessDescriptorInAnUntrackedFolderUntouched()
    {
        WriteWorkbench("seed", "Seed", "active", "2026-08-10T08:00:00Z");
        SetWorkbenchKey("seed", "PRO-W1");
        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "test: seed keyed workbench");
        var before = RunGit("rev-parse", "HEAD").Trim();
        WriteWorkbench("omgai-dev", "Draft", "active", "2026-08-11T08:00:00Z");
        var draftPath = Path.Combine(_root, "docs", "workbenches", "omgai-dev", "workbench.json");
        var draft = File.ReadAllBytes(draftPath);

        Service().List("Project", includeHistory: true);

        Assert.Equal(draft, File.ReadAllBytes(draftPath));
        Assert.Equal(before, RunGit("rev-parse", "HEAD").Trim());
        Assert.Equal("?? docs/workbenches/omgai-dev/", RunGit("status", "--porcelain").Trim());
    }

    [Fact]
    public void List_AssignsMissingKeysInTheDescriptorsOwnLineEndings()
    {
        WriteWorkbench("crlf", "Crlf", "active", "2026-08-10T08:00:00Z");
        var path = Path.Combine(_root, "docs", "workbenches", "crlf", "workbench.json");
        var indented = JsonNode.Parse(File.ReadAllText(path))!
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\r\n" });
        File.WriteAllText(path, indented + "\r\n");
        RunGit("init", "-b", "develop");
        RunGit("config", "core.autocrlf", "false");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "test: seed CRLF workbench without a key");

        var item = Assert.Single(Service().List("Project", includeHistory: true)!.Items);

        Assert.Equal("PRO-W1", item.Key);
        var written = File.ReadAllText(path);
        Assert.EndsWith("}\r\n", written);
        Assert.DoesNotMatch("(?<!\r)\n", written);
        Assert.Contains("\"key\": \"PRO-W1\"", written);
        Assert.Equal(string.Empty, RunGit("status", "--porcelain"));
        var diff = RunGit("show", "--numstat", "--pretty=format:", "HEAD").Trim();
        Assert.StartsWith("2\t1\t", diff);
    }

    [Fact]
    public void List_WhenTheManagedCommitFails_RestoresTheDescriptorAndLeavesTheRepositoryClean()
    {
        WriteWorkbench("discovered", "Discovered", "active", "2026-08-10T08:00:00Z");
        RunGit("init", "-b", "develop");
        RunGit("config", "user.email", "tests@example.invalid");
        RunGit("config", "user.name", "Workbench Tests");
        RunGit("add", ".");
        RunGit("commit", "-m", "test: seed workbench without a key");
        var before = RunGit("rev-parse", "HEAD").Trim();
        // Host Git deliberately ignores repository hooks. Require a signing
        // program that does not exist to exercise the managed commit failure.
        RunGit("config", "commit.gpgsign", "true");
        RunGit("config", "gpg.program", "studio-test-missing-gpg-program");

        var item = Assert.Single(Service().List("Project", includeHistory: true)!.Items);

        Assert.False(item.Valid);
        Assert.Contains("key is required", item.Error);
        Assert.Equal(before, RunGit("rev-parse", "HEAD").Trim());
        Assert.Equal(string.Empty, RunGit("status", "--porcelain"));
        using var descriptor = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(_root, "docs", "workbenches", "discovered", "workbench.json")));
        Assert.False(descriptor.RootElement.TryGetProperty("key", out _));
    }

    private void WriteWorkbench(
        string id,
        string title,
        string status,
        string updatedAt,
        string? pattern = null)
    {
        var dir = Path.Combine(_root, "docs", "workbenches", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), $"<h1>{title}</h1>");
        var patternProperty = pattern == null ? "" : $",\"pattern\":\"{pattern}\"";
        File.WriteAllText(Path.Combine(dir, "workbench.json"), $$"""
          {"schemaVersion":1,"id":"{{id}}","title":"{{title}}","summary":"Question", "entrypoint":"index.html","status":"{{status}}","phase":"testing","updatedAt":"{{updatedAt}}"{{patternProperty}}}
          """);
    }

    private void SetDescriptorPhase(string id, string? phase)
    {
        var path = Path.Combine(_root, "docs", "workbenches", id, "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        if (phase == null) descriptor.Remove("phase");
        else descriptor["phase"] = phase;
        File.WriteAllText(path, descriptor.ToJsonString());
    }

    private void WriteSchemaTwoWorkbench(string id)
    {
        var dir = Path.Combine(_root, "docs", "workbenches", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), $"<h1>{id}</h1>");
        File.WriteAllText(Path.Combine(dir, "workbench.json"), $$"""
          {
            "schemaVersion": 2,
            "id": "{{id}}",
            "title": "Modern",
            "summary": "Question",
            "entrypoint": "index.html",
            "pageKind": "workbench",
            "lifecycleState": "review-requested",
            "phase": "decision-ready",
            "editedBy": "Robert",
            "editedAt": "2026-07-26T10:00:00Z",
            "lifecycleHistory": [
              { "state": "review-requested", "editedBy": "Robert", "editedAt": "2026-07-26T10:00:00Z" }
            ]
          }
          """);
    }

    private WorkbenchCatalogueService Service(WorkspaceArtifactPushQueue? pushQueue = null)
        => ServiceWithRegistry(pushQueue).Service;

    private static GitService IntegrationGit()
    {
        var config = new ConfigurationBuilder().Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, config);
    }

    private (WorkbenchCatalogueService Service, ProjectRegistry Registry) ServiceWithRegistry(
        WorkspaceArtifactPushQueue? pushQueue = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:RootPath"] = _root,
            ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        registry.EnsureProjectForStorage(
            Path.Combine(_root, ".orchestrator", "jobs"),
            "Project",
            DefaultWorkspace.Id);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var mutations = new ManagedRepositoryMutationService(
            git,
            pushQueue: pushQueue,
            logger: NullLogger<ManagedRepositoryMutationService>.Instance);
        return (
            new WorkbenchCatalogueService(scanner, registry, git, repositoryMutations: mutations, clock: _clock),
            registry);
    }

    private void SetWorkbenchKey(string id, string key)
    {
        var path = Path.Combine(_root, "docs", "workbenches", id, "workbench.json");
        var descriptor = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        descriptor["key"] = key;
        File.WriteAllText(path, descriptor.ToJsonString());
    }

    private string RunGit(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output;
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (!OperatingSystem.IsWindows()) return false;
        }

        var start = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "/c", "mklink", "/J", link, target })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }
}
