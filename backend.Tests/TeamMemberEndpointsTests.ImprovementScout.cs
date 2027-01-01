using System.Text.Json;
using AgentStudio.Improvements;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the sessions use the controlled _clock, and the day of the list is only shown.

/// <summary>AGT-5424: the Improvement scout starts from measured losses, and its draft cards name one of them.</summary>
public sealed partial class TeamMemberEndpointsOccurrenceTests
{
    // Twelve losses in the order of their hours.
    private static readonly string[] TwelveLosses =
    [
        "coding.build", "wait.integration-lane", "review.tests", "coding.tests", "wait.coding-slot", "rework.findings",
        "coding.model", "wait.review-slot", "rework.conflict", "review.build", "coding.lint", "wait.system-hold",
    ];
    private static readonly JsonSerializerOptions ScoutJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Scout_grounds_open_with_the_eight_largest_losses_and_name_the_others()
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        var before = Grounds(factory, member, "none").Grounds;
        Assert.DoesNotContain(before.Sources, source => source.Kind.StartsWith("improvement-", StringComparison.Ordinal));
        Assert.Contains(before.Sources, source => source.Ref == "dossier:AGT-1");

        StoreLosses(factory, project);
        for (var index = 0; index < 12; index++) SeedImprovementCard(factory, $"ALP-{index + 10}", "coding.other", closed: false);
        var grounds = Grounds(factory, member, "twelve").Grounds;

        Assert.Equal(TwelveLosses.Take(8).Select(key => $"improvement-loss:{project.Id}:{key}"),
            grounds.Sources.Take(8).Select(source => source.Ref));
        Assert.Equal("Builds in coding runs: 12 h, 29.4 min per card, down 25% from the week before; cards ALP-1, ALP-2",
            grounds.Sources[0].Summary);
        var measured = grounds.Sources.Where(source => source.Kind.StartsWith("improvement-", StringComparison.Ordinal)).ToArray();
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(measured, ScoutJson).Length, 1, 3_500);
        Assert.All(TwelveLosses.Skip(8), key => Assert.Contains($"improvement-loss:{project.Id}:{key}", grounds.OmittedSources));
        Assert.Equal(12, measured.Length - 8 + grounds.OmittedSources.Count(reference => reference.StartsWith("improvement-card:", StringComparison.Ordinal)));
        Assert.Equal(grounds.OmittedSources.Count, grounds.OmittedSourceCount);
        Assert.Contains(grounds.Sources, source => source.Ref == "dossier:AGT-1");

        var review = Grounds(factory, member with { Scope = member.Scope with { Areas = ["improvement.review-quality"] } }, "review").Grounds;
        Assert.Equal(["review.tests", "rework.findings", "wait.review-slot", "review.build"],
            review.Sources.Where(source => source.Kind.StartsWith("improvement-", StringComparison.Ordinal)).Select(source => source.Ref.Split(':')[^1]));
        Assert.DoesNotContain(review.OmittedSources, reference => reference.StartsWith("improvement-", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("coding.unknown", 5.0, "improvement-loss-unknown")]
    [InlineData("wait.system-hold", 5.0, "improvement-loss-unknown")]
    [InlineData("coding.tests", 5.0, "improvement-already-open")]
    [InlineData("coding.build", 5.0, "improvement-already-open")]
    [InlineData("coding.model", null, "improvement-target-missing")]
    [InlineData("coding.model", 90.0, "improvement-target-missing")]
    [InlineData(null, null, "improvement-target-missing")]
    public async Task A_refused_scout_draft_is_reported_and_the_rest_of_the_answer_is_stored(string? lossKey, double? target, string reason)
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        StoreLosses(factory, project);
        SeedImprovementCard(factory, "ALP-7", "coding.tests", closed: false);

        var improvement = lossKey is null ? null : new { lossKey, targetMinutesPerCard = target };
        var report = await AnswerAsync(factory, member, "refused",
            ScoutDraft("Faster builds", new { lossKey = "coding.build", targetMinutesPerCard = 20 }),
            ScoutDraft("Refused card", improvement),
            ScoutDraft("Plain proposal", null, draftCard: false));

        var proposals = factory.Services.GetRequiredService<TeamMemberItemStore>().List(project.WorkspaceId)
            .Where(item => item.Kind == TeamMemberItemKinds.Proposal).ToArray();
        Assert.Equal(["Faster builds", "Plain proposal"], proposals.Select(item => item.Title));
        Assert.Equal(new SetImprovementRequest("coding.build", 20), Assert.Single(proposals, item => item.DraftCard).Improvement);
        Assert.Contains($"Draft card not stored ({reason}): Refused card.", report.OpenItems[0].Body);
    }

    [Fact]
    public async Task Scout_report_opens_with_the_largest_loss_and_shows_a_closed_check_once()
    {
        using var factory = BuildFactory();
        var (project, member) = await ScoutAsync(factory);
        StoreLosses(factory, project);
        SeedImprovementCard(factory, "ALP-8", "review.build", closed: true);
        SeedImprovementCard(factory, "ALP-9", "coding.other", closed: true, liveDaysAgo: 140, lesson: Lesson("standard", 100));

        var first = await AnswerAsync(factory, member, "first", ScoutDraft("Faster builds", new { lossKey = "coding.build", targetMinutesPerCard = 20 }));
        Assert.Equal("Where the time goes", first.OpenItems[0].Title);
        Assert.Equal("Largest loss: Builds in coding runs: 12 h, 29.4 min per card, down 25% from the week before; cards ALP-1, ALP-2\n" +
            "Closed since the last report: ALP-8 ALP-8 title; review.build: worse, 31 min per card, target 5 not reached. The value rose. No lesson yet.",
            first.OpenItems[0].Body);
        Assert.DoesNotContain(first.SourcesRead, reference => reference.Contains("ALP-9", StringComparison.Ordinal));

        var second = await AnswerAsync(factory, member, "second");
        Assert.Contains("improvement-card:ALP-8:closed", second.SourcesRead);
        Assert.StartsWith("Largest loss: ", second.OpenItems[0].Body);
        Assert.DoesNotContain("Closed since", second.OpenItems[0].Body);
    }

    [Fact]
    public void Every_loss_of_the_table_has_an_area_of_the_scout()
    {
        var areas = new TeamMemberCatalogue().Find(ImprovementScoutRole.Id)!.Descriptor.Scope.Areas;
        Assert.All(ImprovementLossBuilder.Keys, key => Assert.Contains(ImprovementScoutRole.Area(key), areas));
    }

    private async Task<(ProjectRecord Project, TeamMemberActivationV1 Member)> ScoutAsync(WebApplicationFactory<Program> factory)
    {
        using var owner = await OwnerClientAsync(factory);
        var repository = Path.Combine(_workspace + "-state", "repository");
        var dossier = Path.Combine(repository, "docs", "delivery");
        Directory.CreateDirectory(dossier);
        // The registry only checks that the folder is a checkout; no test here starts git.
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var project = factory.Services.GetRequiredService<ProjectRegistry>().SetRepositoryPath(RegisterAlpha(factory).Id, repository);
        File.WriteAllText(Path.Combine(dossier, "workbench.json"), """{"key":"AGT-1","title":"Delivery and review capacity"}""");
        return (project, await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new(ImprovementScoutRole.Id, new(TeamMemberPlaces.Project, project.Id))));
    }

    private (TeamMemberGroundsV1 Grounds, TeamMemberOccurrenceReceipt Receipt) Grounds(
        WebApplicationFactory<Program> factory, TeamMemberActivationV1 member, string trigger)
    {
        _clock.Advance(TimeSpan.FromHours(1));
        var now = _clock.GetUtcNow().UtcDateTime;
        var workspace = factory.Services.GetRequiredService<ProjectRegistry>().FindById(member.Place!.Id)!.WorkspaceId;
        var receipt = Assert.Single(factory.Services.GetRequiredService<TeamMemberSchedulingService>().Sweep(workspace, now, null, [member],
            new Dictionary<string, IReadOnlyList<TeamMemberTrigger>>
            {
                [member.InstanceId!] = [new(now, TeamMemberSchedulingService.ManualRunTrigger, "manual:" + trigger)],
            }, _ => new("ok", true, ["runner"], true)), row => row.TriggerRefs.Contains("manual:" + trigger));
        return (factory.Services.GetRequiredService<TeamMemberOccurrenceService>().BuildGrounds(receipt, member, now), receipt);
    }

    private async Task<TeamMemberReportRecordV1> AnswerAsync(WebApplicationFactory<Program> factory, TeamMemberActivationV1 member,
        string trigger, params object[] items)
    {
        var (grounds, receipt) = Grounds(factory, member, trigger);
        var occurrences = factory.Services.GetRequiredService<TeamMemberOccurrenceService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var claim = factory.Services.GetRequiredService<TeamMemberSchedulingService>().Claim(receipt.WorkspaceId, receipt.Key, "runner", now,
            TeamMemberOccurrenceService.GroundsDigest(grounds), "model")!;
        occurrences.SaveGrounds(claim.ClaimToken!, grounds);
        Assert.Equal((true, null), await occurrences.CompleteAsync(new("runner", receipt.WorkspaceId, receipt.Key, claim.ClaimToken!, true,
            JsonSerializer.Serialize(new { items }, ScoutJson), 100, 20, "model"), now.AddSeconds(1), default));
        return Assert.Single(factory.Services.GetRequiredService<TeamMemberReportStore>().List(receipt.WorkspaceId),
            report => report.OccurrenceKey == receipt.Key);
    }

    private static object ScoutDraft(string title, object? improvement, bool draftCard = true, string? modelCard = null,
        string? cited = null) => new
    {
        kind = "proposal", title, body = "The builds repeat the restore.", project = "alpha", evidence = new[] { "dossier:AGT-1", cited }.OfType<string>().Select(reference => new { @ref = reference }).ToArray(),
        impact = 3, urgency = 2, confidence = 0.5, fingerprintKey = title, draftCard, dossierKey = "AGT-1", dossierSection = "plan",
        draftTitle = draftCard ? title : null, draftPrompt = draftCard ? "Restore once." : null, improvement, modelCard, goalKeys = Array.Empty<string>(),
    };

    private static void StoreLosses(WebApplicationFactory<Program> factory, ProjectRecord project)
        => factory.Services.GetRequiredService<ImprovementLossStore>().Write(project.Id, ImprovementLossList.Empty with
        {
            Day = new DateOnly(2026, 11, 9),
            Losses = TwelveLosses.Select((key, index) => new ImprovementLoss(key, ImprovementLossBuilder.Label(key), "run", 12 - index,
                29.4 - index, 39.2, -25, ["ALP-1", "ALP-2"])).ToList(),
        });

    private void SeedImprovementCard(WebApplicationFactory<Program> factory, string key, string lossKey, bool closed, int liveDaysAgo = 10,
        TaskImprovementLesson? lesson = null)
    {
        var folder = Path.Combine(_workspace, "projects", "alpha", TaskStates.Completed, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key + " title", state = TaskStates.Completed, order = 1, agent = "codex",
            improvement = new TaskImprovement
            {
                LossKey = lossKey, TargetMinutesPerCard = 5,
                Effect = closed ? new TaskImprovementEffect
                {
                    LiveSince = _clock.GetUtcNow().UtcDateTime.AddDays(-liveDaysAgo), AfterMinutesPerCard = 31, Outcome = "worse", Reason = "The value rose.",
                } : null,
                Lesson = lesson,
            },
        }, ScoutJson));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Fixture card.");
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
    }
}
