using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed class TaskServerOperatorCaseTests
{
    private const string PathA = "/api/v1/studio/projects/alpha/operator-cases";
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 3, 10, 0, TimeSpan.Zero);

    [Fact]
    public async Task Family_issuance_requires_management_and_the_current_case_snapshot()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var studioCredential = Guid.NewGuid().ToString("N");
        var engineCredential = Guid.NewGuid().ToString("N");
        await using var factory = new Factory(root.Path, clock, studioCredential, engineCredential, Guid.NewGuid().ToString("N"));
        using var studio = Client(factory, studioCredential);
        using var engine = Client(factory, engineCredential);
        await SeedProjects(studio);
        var first = await Post(studio, PathA, Case("family-issue", "Observed evidence."));
        var snapshot = (await studio.GetFromJsonAsync<OperatorCaseExport>(PathA + "/export"))!;
        var issue = new OperatorCaseFamilyIssuance(Guid.NewGuid(), OperatorCaseFamilyIssuance.SnapshotRevision(snapshot), new string('a', 64));
        var path = PathA + "/family-issuance";

        using var unauthorized = await engine.PostAsJsonAsync(path, issue);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        await Post(studio, $"{PathA}/{first.CaseId}/reviews", Update(1, "annotation", new { targetRevision = 1, text = "Additional evidence." }));
        await Refused(studio, path, issue, HttpStatusCode.Conflict, "family-review-ineligible-or-changed");
        Assert.Empty(Directory.GetFiles(root.Path, "*.issue", SearchOption.AllDirectories));

        var revised = (await studio.GetFromJsonAsync<OperatorCaseExport>(PathA + "/export"))!;
        var current = issue with { CaseStoreRevision = OperatorCaseFamilyIssuance.SnapshotRevision(revised) };
        using var confirmed = await studio.PostAsJsonAsync(path, current);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal(current, await confirmed.Content.ReadFromJsonAsync<OperatorCaseFamilyIssuance>());
        Assert.Single(Directory.GetFiles(root.Path, "*.issue", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Manual_comparison_survives_restart_and_retention_preserves_holds_and_audit()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var studioCredential = Guid.NewGuid().ToString("N");
        var engineCredential = Guid.NewGuid().ToString("N");
        var ownerCode = Guid.NewGuid().ToString("N");
        var secret = "sk-" + new string('b', 40);
        var create = Case("loop-1", secret);
        OperatorCaseReceipt first, action, held;
        string export;
        var actual = new
        {
            disposition = "acted", actorKind = "human", actor = "operator-a", operation = "stop-test-loop",
            arguments = new { host = "first-host", loop = 1 }, adviceRevision = 2,
            occurredAtUtc = Start.AddMinutes(2), attestation = "Stopped from the test terminal.",
        };

        await using (var factory = new Factory(root.Path, clock, studioCredential, engineCredential, ownerCode))
        {
            using var studio = Client(factory, studioCredential);
            await SeedProjects(studio);
            first = await Post(studio, PathA, create);
            var path = $"{PathA}/{first.CaseId}";
            var advise = Update(1, "advice", new
            {
                decision = "act", operation = "stop-test-loop", receivingOwner = "operator-a",
                arguments = new { loop = 1, host = "first-host" },
            });
            var advice = await Post(studio, path + "/revisions", advise);
            Assert.Equal(advice, await Post(studio, path + "/revisions", advise));

            clock.Advance(TimeSpan.FromMinutes(2));
            await Refused(studio, path + "/revisions", Update(2, "action", actual with { occurredAtUtc = Start }),
                HttpStatusCode.Conflict, "action-must-follow-durable-advice");
            action = await Post(studio, path + "/revisions", Update(2, "action", actual));

            clock.Advance(TimeSpan.FromMinutes(18));
            var review = new { summary = "Lower load confirmed by the host metric.", observedAtUtc = clock.GetUtcNow() };
            await Refused(studio, path + "/reviews", Update(3, "outcome", new
            {
                review.summary, review.observedAtUtc, evidenceRefs = new[] { "source:host-before-stop" },
            }), HttpStatusCode.BadRequest, "independent-outcome-evidence-required");
            await Post(studio, path + "/reviews", Update(3, "outcome", new
            {
                review.summary, review.observedAtUtc, evidenceRefs = new[] { "metric:host-load-after-stop" },
                evidence = new { cpuPercent = 32, laterFinding = "Red baseline lint independently diagnosed at 03:30." },
            }));
            var annotations = await Task.WhenAll(
                studio.PostAsJsonAsync(path + "/reviews", Update(4, "annotation", new { targetRevision = 4, text = "First review." })),
                studio.PostAsJsonAsync(path + "/reviews", new { idempotencyKey = "competing-review", expectedRevision = 4, kind = "annotation",
                    detail = new { targetRevision = 4, text = "Second review." } }));
            Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, annotations.Select(x => x.StatusCode).Order());
            Assert.Contains("case-revision-conflict", await annotations.Single(x => x.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync());
            foreach (var response in annotations) response.Dispose();
            var detail = (await studio.GetFromJsonAsync<OperatorCaseView>(path))!;
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, detail.Revisions.Select(entry => entry.Receipt.Revision));
            var comparison = Assert.Single(detail.Comparisons);
            Assert.Equal(("exact", "bootstrap-studio", true), (comparison.Classification, comparison.Reviewer, comparison.EligibleForPromotion));
            Assert.Equal("metric:host-load-after-stop", Assert.Single(comparison.OutcomeEvidenceReferences));
            Assert.Equal(detail.Revisions[0].FactDigest, detail.Revisions[1].FactDigest);

            held = await Post(studio, PathA, Case("loop-held", secret));
            await Post(studio, $"{PathA}/{held.CaseId}/hold", Update(1, "hold", new { active = true, reason = "Preserve investigation evidence." }));
            export = await studio.GetStringAsync(PathA + "/export?family=load&provenance=prospective");
            Assert.Contains("[redacted]", export);
            Assert.DoesNotContain(secret, export);
            Assert.DoesNotContain("short-secret-value", export);
            Assert.Contains("futureField", export);
            var stored = Directory.GetFiles(root.Path, "*.json", SearchOption.AllDirectories)
                .Select(File.ReadAllText).ToArray();
            Assert.DoesNotContain(stored, text => text.Contains(secret) || text.Contains("short-secret-value"));
            Assert.Contains(first.AuditReference, await studio.GetStringAsync("/api/v1/studio/operator-log?project=alpha"));

            using var engine = Client(factory, engineCredential);
            Assert.Equal(HttpStatusCode.Forbidden, (await engine.GetAsync(path)).StatusCode);
            Assert.DoesNotContain(first.AuditReference, await engine.GetStringAsync("/api/v1/studio/operator-log?project=alpha"));
            await AssertScopedSession(factory, studio, studioCredential, ownerCode, path);
        }

        await using var restarted = new Factory(root.Path, clock, studioCredential, engineCredential, ownerCode);
        using var owner = Client(restarted, studioCredential);
        Assert.Equal(export, await owner.GetStringAsync(PathA + "/export?family=load&provenance=prospective"));
        Assert.Equal(first, await Post(owner, PathA, create));
        Assert.Equal(action, await Post(owner, $"{PathA}/{first.CaseId}/revisions", Update(2, "action", actual)));
        var entries = await restarted.Services.GetRequiredService<TaskServerStore>()
            .ReadOperatorLogAsync("alpha", 0, allowedProjects: null, includeCases: true, default);
        Assert.Single(entries.Where(entry => entry.AuditIds.Contains(first.AuditReference)));

        clock.Advance(TimeSpan.FromDays(91));
        var authority = restarted.Services.GetRequiredService<TaskServerStore>().OperatorCases;
        authority.Sweep(default);
        var expired = (await owner.GetFromJsonAsync<OperatorCaseView>($"{PathA}/{first.CaseId}"))!;
        Assert.True(expired.Case.DetailExpired);
        Assert.Empty(expired.Comparisons);
        Assert.All(expired.Revisions, revision => Assert.Null(revision.Payload));
        Assert.Equal(first, expired.Revisions[0].Receipt);
        Assert.Equal("metric:host-load-after-stop", Assert.Single(expired.Revisions[3].EvidenceReferences));
        Assert.Equal(first, await Post(owner, PathA, create));
        var preserved = (await owner.GetFromJsonAsync<OperatorCaseView>($"{PathA}/{held.CaseId}"))!;
        Assert.True(preserved.Case.LegalHold);
        Assert.NotNull(preserved.Revisions[0].Payload);
        await Post(owner, $"{PathA}/{held.CaseId}/hold", Update(2, "hold", new { active = false, reason = "Investigation closed." }));
        authority.Sweep(default);
        Assert.DoesNotContain(Directory.GetFiles(root.Path, "*.json", SearchOption.AllDirectories).Select(File.ReadAllText),
            text => text.Contains("futureField", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Journal_filters_every_row_by_session_project_before_limiting_the_page()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var credential = Guid.NewGuid().ToString("N");
        var engineCredential = Guid.NewGuid().ToString("N");
        var ownerCode = Guid.NewGuid().ToString("N");
        await using var factory = new Factory(root.Path, clock, credential, engineCredential, ownerCode);
        using var studio = Client(factory, credential);
        using var engine = Client(factory, engineCredential);
        await SeedProjects(studio);

        const string journal = "/api/v1/studio/operator-log";
        var history = Path.Combine(root.Path, "operator", "operator-log.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(history)!);
        File.WriteAllLines(history, Enumerable.Range(1, 1000).Select(cursor => JsonSerializer.Serialize(
            new TaskServerOperatorLogEntry(cursor, "operator", Start.UtcDateTime, "alpha", "did",
                "Historical alpha entry.", ["AAA-1"], ["alpha-audit"]))));

        var alphaCase = await Post(studio, PathA, Case("alpha-case", "Alpha observation."));
        await Append("*", "Global note.");
        await Append("bEtA pRoJeCt", "Beta note.");
        var betaCase = await Post(studio, "/api/v1/studio/projects/beta/operator-cases", Case("beta-case", "Beta observation."));
        await Append("beta", "Beta handoff.");
        var projection = $"Operator case {betaCase.AuditReference}.";

        using var owner = Client(factory, credential);
        using var viewer = Client(factory, credential);
        await SignInScopedUser(studio, owner, viewer, ownerCode, Start, StudioUserRoles.Viewer);
        string[] visible = ["Beta note.", projection, "Beta handoff."];
        Assert.Equal(visible, await Read(viewer, ""));
        Assert.Equal(visible, await Read(viewer, "?project=beta"));
        Assert.Equal(visible, await Read(viewer, "?project=Beta%20Project"));
        Assert.Empty(await Read(viewer, "?project=alpha"));
        Assert.Empty(await Read(viewer, "?project=Alpha%20Project"));
        Assert.Empty(await Read(viewer, "?project=*"));
        Assert.Equal([projection, "Beta handoff."], await Read(viewer, "?after=1003"));

        string[] ownerBeta = ["Global note.", .. visible];
        Assert.Equal(ownerBeta, await Read(owner, "?project=Beta%20Project"));
        Assert.Equal(["Global note."], await Read(owner, "?project=*"));
        string[] historyTail = [$"Operator case {alphaCase.AuditReference}.", .. ownerBeta];
        Assert.Equal(historyTail, await Read(owner, "?after=1000"));
        Assert.Equal(historyTail, await Read(studio, "?after=1000"));
        Assert.Equal(["Global note.", "Beta note.", "Beta handoff."], await Read(engine, "?after=1000"));

        engine.DefaultRequestHeaders.Add("X-Studio-Session-Token", viewer.DefaultRequestHeaders.GetValues("X-Studio-Session-Token"));
        Assert.Equal(["Beta note.", "Beta handoff."], await Read(engine, ""));

        async Task Append(string project, string note)
        {
            using var response = await studio.PostAsJsonAsync(journal,
                new TaskServerOperatorLogWrite(project, "did", note, [], []));
            response.EnsureSuccessStatusCode();
        }

        static async Task<string[]> Read(HttpClient client, string query)
        {
            var page = await client.GetFromJsonAsync<JsonElement>(journal + query);
            return page.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("text").GetString()!).ToArray();
        }
    }

    [Fact]
    public async Task Ambiguous_advice_requires_a_link_and_retrospective_cases_cannot_promote()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var credential = Guid.NewGuid().ToString("N");
        await using var factory = new Factory(root.Path, clock, credential, null, null);
        using var studio = Client(factory, credential);
        await SeedProjects(studio);
        var created = await Post(studio, PathA, new
        {
            idempotencyKey = "case-1", schemaVersion = 1, family = "load", occurrence = "loop-history",
            subjectGeneration = "run-1", provenance = "retrospective", sourceLabel = "27 Nov 03:12 local, time zone unknown.",
        });
        var path = $"{PathA}/{created.CaseId}";
        var advice = new { decision = "no-action", receivingOwner = "operator-a" };
        await Post(studio, path + "/revisions", Update(1, "advice", advice));
        await Post(studio, path + "/revisions", Update(2, "advice", advice));
        var actual = new
        {
            disposition = "no-action", actorKind = "human", actor = "operator-a", attestation = "No intervention taken.",
            occurredAtUtc = Start.AddDays(-2),
        };
        await Refused(studio, path + "/revisions", Update(3, "action", actual), HttpStatusCode.Conflict,
            "explicit-advice-link-required");
        var linked = await Post(studio, path + "/revisions", Update(3, "action", new
        {
            actual.disposition, actual.actorKind, actual.actor, actual.attestation, actual.occurredAtUtc, adviceRevision = 2,
        }));
        var review = new { summary = "No load change in the monitoring window.", observedAtUtc = Start, evidenceRefs = new[] { "metric:window" } };
        var outcome = await Post(studio, path + "/reviews", Update(4, "outcome", review));
        var correction = await Post(studio, path + "/reviews", Update(5, "outcome", review with
        {
            summary = "No load change in the corrected monitoring window.",
        }, outcome.Revision));
        Assert.Empty((await studio.GetFromJsonAsync<OperatorCaseExport>(PathA + "/export?provenance=prospective"))!.Cases);
        Assert.Empty((await studio.GetFromJsonAsync<OperatorCaseExport>(PathA + "/export?family=other"))!.Cases);
        var exported = Assert.Single((await studio.GetFromJsonAsync<OperatorCaseExport>(PathA + "/export?provenance=retrospective"))!.Cases);
        Assert.Contains(exported.Comparisons, row => row.Classification == "exact" && row.AdviceRevision == 2
            && row.ActionRevision == linked.Revision && row.OutcomeRevision == correction.Revision);
        Assert.Contains(exported.Comparisons, row => row.Classification == "pending" && row.AdviceRevision == 3);
        Assert.All(exported.Comparisons, row => Assert.False(row.EligibleForPromotion));
        Assert.Null(exported.Revisions[0].FactDigest);
    }

    [Fact]
    public async Task Missing_revisions_cannot_move_the_original_action_time_after_restart()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var credential = Guid.NewGuid().ToString("N");
        var occurredAtUtc = Start.AddMinutes(2);
        var actual = new
        {
            disposition = "no-action", actorKind = "human", actor = "operator-a", occurredAtUtc,
            attestation = "Left the loop running.",
        };
        var missing = new { disposition = "missing", occurredAtUtc };
        string revisions;
        OperatorCaseReceipt original, lastMissing;
        await using (var first = new Factory(root.Path, clock, credential, null, null))
        {
            using var studio = Client(first, credential);
            await SeedProjects(studio);
            var opened = await Post(studio, PathA, Case("loop", "Observed load."));
            revisions = $"{PathA}/{opened.CaseId}/revisions";
            await Post(studio, revisions, Update(1, "advice", new { decision = "no-action", receivingOwner = "operator-a" }));
            clock.Advance(TimeSpan.FromMinutes(3));
            original = await Post(studio, revisions, Update(2, "action", actual));
            var firstMissing = await Post(studio, revisions, Update(3, "action", missing, original.Revision));
            lastMissing = await Post(studio, revisions, Update(4, "action", missing, firstMissing.Revision));
        }

        await using var restarted = new Factory(root.Path, clock, credential, null, null);
        using var owner = Client(restarted, credential);
        await Refused(owner, revisions, Update(5, "action", actual with { occurredAtUtc = Start.AddMinutes(1) }, lastMissing.Revision),
            HttpStatusCode.Conflict, "action-time-is-immutable");
        Assert.Equal(original, await Post(owner, revisions, Update(2, "action", actual)));
        var corrected = await Post(owner, revisions, Update(5, "action", actual, lastMissing.Revision));
        Assert.Equal(6, corrected.Revision);
    }

    [Fact]
    public void A_failed_journal_projection_retries_the_same_durable_case()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var request = System.Text.Json.JsonSerializer.SerializeToElement(Case("loop", "Observed load."));
        var beforeRestart = new OperatorCaseStore(root.Path, clock, (_, _) => throw new IOException("Fixture journal failure."));
        Assert.Throws<IOException>(() => beforeRestart.Create("workspace", "alpha", "operator", request));
        var saved = Assert.Single(beforeRestart.Export("alpha", null, null).Cases).Revisions[0].Receipt;

        var projected = new List<OperatorCaseReceipt>();
        var afterRestart = new OperatorCaseStore(root.Path, clock, (_, receipt) => projected.Add(receipt));
        Assert.Equal(saved, afterRestart.Create("workspace", "alpha", "operator", request));
        Assert.Equal(saved, afterRestart.Create("workspace", "alpha", "operator", request));
        Assert.Equal(saved, Assert.Single(projected));
    }

    [Fact]
    public void Expired_cases_are_compacted_while_journal_projection_remains_unavailable()
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var journal = Path.Combine(root.Path, "operator-log.jsonl");
        var cases = Path.Combine(root.Path, "cases");
        Directory.CreateDirectory(journal);
        var authority = new OperatorCaseStore(cases, clock, Project);
        var requests = new[] { "loop-1", "loop-2" }.Select(occurrence => JsonSerializer.SerializeToElement(
            Case(occurrence, "Expired evidence excerpt."))).ToArray();
        foreach (var request in requests)
            Assert.Throws<IOException>(() => authority.Create("workspace", "alpha", "operator", request));
        var receipts = authority.Export("alpha", null, null).Cases.Select(view => view.Revisions[0].Receipt).ToArray();
        Assert.Equal(2, receipts.Length);

        clock.Advance(TimeSpan.FromDays(91));
        var failure = Record.Exception(() => authority.Sweep(default));
        var files = Directory.GetFiles(cases, "*.json", SearchOption.AllDirectories);
        Assert.Equal(receipts.Length, files.Length);
        foreach (var path in files)
        {
            using var stored = JsonDocument.Parse(File.ReadAllText(path));
            Assert.True(stored.RootElement.GetProperty("summary").GetProperty("detailExpired").GetBoolean());
            Assert.False(stored.RootElement.GetProperty("journalProjected").GetBoolean());
            Assert.DoesNotContain("Expired evidence excerpt.", stored.RootElement.GetRawText());
        }
        Assert.Equal(2, Assert.IsType<AggregateException>(failure).InnerExceptions.Count);

        Directory.Delete(journal);
        var restarted = new OperatorCaseStore(cases, clock, Project);
        restarted.Sweep(default);
        restarted.Sweep(default);
        var auditReferences = File.ReadLines(journal).Select(line => JsonSerializer.Deserialize<TaskServerOperatorLogEntry>(line)!)
            .Select(entry => Assert.Single(entry.AuditIds)).Order();
        Assert.Equal(receipts.Select(receipt => receipt.AuditReference).Order(), auditReferences);
        Assert.All(requests, request => Assert.Contains(restarted.Create("workspace", "alpha", "operator", request), receipts));

        void Project(OperatorCaseSummary summary, OperatorCaseReceipt receipt)
            => OperatorCaseJournal.Project(journal, receipt.AuditReference, cursor => new TaskServerOperatorLogEntry(
                cursor, OperatorCaseJournal.ProjectionActor, receipt.RecordedAtUtc.UtcDateTime, summary.Project,
                "observed", $"Operator case {receipt.AuditReference}.", [], [receipt.AuditReference]));
    }

    [Theory]
    [InlineData(true, "no-action", null, "exact")]
    [InlineData(true, "acted", "compatible", "compatible")]
    [InlineData(true, "acted", null, "different")]
    [InlineData(false, "acted", null, "missed")]
    [InlineData(true, "missing", null, "incomparable")]
    public void Comparison_uses_the_paired_revisions_and_review_evidence(bool withAdvice, string disposition,
        string? assessment, string classification)
    {
        using var root = new TempDirectory();
        var clock = new ManualTimeProvider(Start);
        var authority = new OperatorCaseStore(root.Path, clock, (_, _) => { });
        var opened = authority.Create("workspace", "alpha", "recorder", System.Text.Json.JsonSerializer.SerializeToElement(
            Case("loop", "Recorded load.")));
        var expected = opened.Revision;
        if (withAdvice)
            expected = Append("revisions", "advice", new { decision = "no-action", receivingOwner = "operator-a" }).Revision;
        clock.Advance(TimeSpan.FromMinutes(2));
        object actual = disposition switch
        {
            "missing" => new { disposition },
            "no-action" => new { disposition, actorKind = "human", actor = "operator-a", occurredAtUtc = clock.GetUtcNow(),
                attestation = "Left the loop running." },
            _ => new { disposition, actorKind = "system", actor = "supervisor", occurredAtUtc = clock.GetUtcNow(),
                operation = "stop-test-loop", arguments = new { loop = 1 }, receiptRefs = new[] { "audit:stop" } },
        };
        expected = Append("revisions", "action", actual).Revision;
        Assert.Equal("pending", Assert.Single(authority.Read("alpha", opened.CaseId).Comparisons).Classification);
        Append("reviews", "outcome", new
        {
            assessment, summary = "Compared the host metrics.", observedAtUtc = clock.GetUtcNow(), evidenceRefs = new[] { "metric:load" },
        });
        var compared = Assert.Single(authority.Read("alpha", opened.CaseId).Comparisons);
        Assert.Equal(classification, compared.Classification);
        Assert.Equal("reviewer", compared.Reviewer);
        Assert.Equal(classification is "exact" or "compatible" or "different", compared.EligibleForPromotion);

        OperatorCaseReceipt Append(string route, string kind, object body)
            => authority.Append("alpha", opened.CaseId, route == "reviews" ? "reviewer" : "recorder",
                System.Text.Json.JsonSerializer.SerializeToElement(Update(expected, kind, body)), route);
    }

    private static async Task AssertScopedSession(Factory factory, HttpClient studio, string credential, string ownerCode, string path)
    {
        using var owner = Client(factory, credential);
        using var scoped = Client(factory, credential);
        await SignInScopedUser(studio, owner, scoped, ownerCode, Start.AddMinutes(20), StudioUserRoles.Contributor);
        Assert.Equal(HttpStatusCode.OK, (await scoped.GetAsync("/api/v1/studio/projects/beta/operator-cases")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.GetAsync(PathA + "/export")).StatusCode);
    }

    private static async Task SignInScopedUser(HttpClient studio, HttpClient owner, HttpClient scoped,
        string ownerCode, DateTimeOffset now, string role)
    {
        using var boot = await studio.PostAsJsonAsync("/api/v1/studio/auth/bootstrap",
            new StudioBootstrapRequest("owner", "Owner fixture password", BootstrapCode: ownerCode));
        boot.EnsureSuccessStatusCode();
        owner.DefaultRequestHeaders.Add("X-Studio-Session-Token",
            (await boot.Content.ReadFromJsonAsync<StudioOwnerBootstrapSessionDto>())!.SessionToken);
        await StudioFactorTestHelper.EnrollTotpAsync(owner, now.UtcDateTime);
        using var invite = await owner.PostAsJsonAsync("/api/v1/studio/auth/invitations",
            new StudioInviteUserRequest("scoped.viewer", role, ["beta"]));
        invite.EnsureSuccessStatusCode();
        var link = (await invite.Content.ReadFromJsonAsync<StudioInviteResult>())!.SignInLink;
        var token = Uri.UnescapeDataString(link[(link.LastIndexOf('=') + 1)..]);
        using var joined = await studio.PostAsJsonAsync("/api/v1/studio/auth/invite/accept",
            new StudioAcceptInvitationRequest(token, "Scoped fixture password"));
        joined.EnsureSuccessStatusCode();
        scoped.DefaultRequestHeaders.Add("X-Studio-Session-Token",
            (await joined.Content.ReadFromJsonAsync<StudioAuthSessionDto>())!.SessionToken);
    }

    private static async Task SeedProjects(HttpClient studio)
    {
        (await studio.PostAsJsonAsync("/api/v1/workspaces", new CreateWorkspaceRequest("Cases", "cases"))).EnsureSuccessStatusCode();
        (await studio.PostAsJsonAsync("/api/v1/projects", new CreateProjectRequest("cases", "Alpha Project", "AAA", "alpha"))).EnsureSuccessStatusCode();
        (await studio.PostAsJsonAsync("/api/v1/projects", new CreateProjectRequest("cases", "Beta Project", "BBB", "beta"))).EnsureSuccessStatusCode();
    }

    private static object Case(string occurrence, string secret) => new
    {
        idempotencyKey = occurrence, schemaVersion = 1, family = "load", occurrence, subjectGeneration = "run-1",
        provenance = "prospective", futureField = "Preserved extension.",
        snapshot = new { cutoffUtc = Start, facts = new { evidence = secret, password = "short-secret-value" },
            evidenceRefs = new[] { "source:host-before-stop" } },
    };

    private static object Update(int expectedRevision, string kind, object detail, int? supersedesRevision = null)
        => new { idempotencyKey = kind + "-" + expectedRevision, expectedRevision, kind, detail, supersedesRevision };

    private static async Task<OperatorCaseReceipt> Post(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<OperatorCaseReceipt>())!;
    }

    private static async Task Refused(HttpClient client, string path, object body, HttpStatusCode status, string code)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        Assert.Equal(status, response.StatusCode);
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
    }

    private static HttpClient Client(Factory factory, string credential)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return client;
    }

    private sealed class Factory(string data, TimeProvider clock, string studio, string? engine, string? ownerCode)
        : InitializedTaskServerFactory(data)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services => services.AddSingleton(clock));
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskServer:DataDirectory"] = DataDirectory,
                ["TaskServer:ListenUrl"] = string.Empty,
                ["TaskServer:RetentionSchedulerEnabled"] = "false",
                ["AUTH"] = "bearer",
                ["STUDIO_AUTH_TOKEN"] = studio,
                ["ENGINE_AUTH_TOKEN"] = engine,
                ["OWNER_BOOTSTRAP_CODE"] = ownerCode,
            }));
        }
    }
}
