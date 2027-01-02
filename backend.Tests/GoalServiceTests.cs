using System.Globalization;
using AgentStudio.Bus;
using AgentStudio.Clients;
using AgentStudio.DecisionRecords;
using AgentStudio.Milestones;
using AgentStudio.Integration;
using AgentStudio.StudioData;
using AgentStudio.Registry;
using AgentStudio.RunnerProtocol;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Goals;
using AgentStudio.TeamMembers;
using AgentStudio.Security;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Goal objects (AGT-4768): the seeded Guardrails, the Outcome life cycle up to
/// its continuation as a Guardrail, the revision check, the Owner's
/// governance fields, and the Dossier link seen from both sides.
/// </summary>
public sealed class GoalServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 9, 30, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "goals-" + Guid.NewGuid().ToString("N"));

    public GoalServiceTests()
    {
        Directory.CreateDirectory(_root);
        WriteWorkbench();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort */ }
        try { Directory.Delete(_root + "-outbox", true); } catch { /* best-effort */ }
    }

    [Fact]
    public void Legacy_guardrails_G1_to_G8_load_in_state_defined_with_proposed_thresholds()
    {
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "goals");
        var target = Path.Combine(_root, "docs", "goals");
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*.json"))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        var (goals, _, _) = Services();

        var list = goals.List("Project")!;

        Assert.Empty(list.Invalid);
        Assert.Equal(Enumerable.Range(1, 8).Select(n => $"AGT-G{n}"), list.Items.Select(goal => goal.Key));
        Assert.All(list.Items, goal =>
        {
            Assert.Empty(goal.Milestones);
            Assert.Equal(GoalContracts.Guardrail, goal.Type);
            Assert.Equal("defined", goal.State);
            Assert.Equal(GoalContracts.ThresholdProposed, goal.Threshold!.Status);
            Assert.Equal(GoalContracts.KeyNumber(goal.Key), goal.Rank);
            Assert.NotNull(new TeamMemberCatalogue().Find(goal.Owner));
            // The only role with a member in this fixture reads as its handle.
            Assert.All(goal.Contributors.Where(id => id != "@pat-project"), id => Assert.NotNull(new TeamMemberCatalogue().Find(id)));
            Assert.Equal("defined", goal.LastStateChange!.To);
        });
        Assert.Equal(["AGT-G1", "AGT-G2"], list.Items.Where(goal => goal.HardLimit).Select(goal => goal.Key));
        Assert.Equal("security-officer", list.Items[0].Owner);
        Assert.Equal(["operations-warden", "quality-lead"], list.Items[0].Contributors);
    }

    [Theory]
    [InlineData(StudioRoles.Owner, false, null, false, true)]
    [InlineData(StudioRoles.Operator, true, OperatorOperationIds.GoalChange, false, true)]
    [InlineData(StudioRoles.Operator, false, OperatorOperationIds.GoalChange, false, false)]
    [InlineData(StudioRoles.Operator, true, null, false, false)]
    [InlineData(StudioRoles.Contributor, true, OperatorOperationIds.GoalChange, false, false)]
    [InlineData(null, true, OperatorOperationIds.GoalChange, false, false)]
    [InlineData(null, true, OperatorOperationIds.GoalChange, true, true)]
    [InlineData(null, false, OperatorOperationIds.GoalChange, true, false)]
    [InlineData(null, true, null, true, false)]
    public void Milestone_write_authority(string? role, bool permission, string? operation, bool isOperatorPrincipal, bool allowed)
    {
        var (goals, _, _) = Services();
        var user = role == null ? null : new StudioUser
        {
            Id = "actor", Username = "actor", DisplayName = "Actor", Role = role, PasswordHash = "",
        };
        Assert.Equal(allowed, goals.CanWriteMilestones(user, "AGT-G1", permission, operation, isOperatorPrincipal));
    }

    private static JsonObject Milestone(string id = "M1", string due = "2026-12-08", string state = "planned")
    {
        return new JsonObject
        {
            ["id"] = id, ["title"] = "Readiness review", ["due"] = due, ["state"] = state,
            ["criteria"] = new JsonArray(new JsonObject { ["id"] = "C1", ["text"] = "Review complete", ["done"] = true,
                ["evidenceRef"] = "review:1", ["checkedBy"] = "Owner", ["checkedAt"] = "2026-12-07T10:00:00Z" }),
            ["moves"] = new JsonArray(),
        };
    }

    private static JsonObject DateMove() => new()
    {
        ["at"] = "2026-12-07T10:00:00Z", ["actor"] = "Owner",
        ["fromDue"] = "2026-12-07", ["toDue"] = "2026-12-09", ["reason"] = "More time needed",
    };

    private static JsonObject OutcomeFile(string key = "AGT-G1") => new()
    {
        ["schemaVersion"] = 1, ["key"] = key, ["type"] = "outcome", ["title"] = "Outcome",
        ["state"] = "active", ["owner"] = "product-manager", ["milestones"] = new JsonArray(Milestone()),
    };

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"ownerOnly":["create-card"],"forbidden":["write-journal"]}""")]
    public void Outcome_limits_validate_read_and_classify(string? limitsJson)
    {
        var (goals, _, shortCode) = Services();
        var key = $"{shortCode}-G1";
        var file = OutcomeFile(key);
        if (limitsJson is not null) file["limits"] = JsonNode.Parse(limitsJson);
        Assert.Null(GoalContracts.FileError(file.ToJsonString(), key));
        var directory = Directory.CreateDirectory(Path.Combine(_root, "docs", "goals"));
        File.WriteAllText(Path.Combine(directory.FullName, key + ".json"), file.ToJsonString());

        var goal = goals.Get("Project", key);
        Assert.NotNull(goal);
        if (limitsJson is null) Assert.Null(goal.Limits);
        else Assert.NotNull(goal.Limits);

        var restricted = limitsJson?.Contains("ownerOnly") == true;
        Assert.Equal(restricted ? GoalActionPermission.OwnerNeeded : GoalActionPermission.Allowed,
            GoalLimitPolicy.Classify("create-card", goal.Limits));
        Assert.Equal(restricted ? GoalActionPermission.Forbidden : GoalActionPermission.Allowed,
            GoalLimitPolicy.Classify("write-journal", goal.Limits));
        Assert.Equal(GoalActionPermission.OwnerNeeded, GoalLimitPolicy.Classify("production-deploy", goal.Limits));
        Assert.Equal(GoalActionPermission.Forbidden, GoalLimitPolicy.Classify("production-switch-over", goal.Limits));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"ownerOnly":null}""")]
    [InlineData("""{"forbidden":"purchase"}""")]
    [InlineData("""{"forbidden":[null]}""")]
    [InlineData("""{"ownerOnly":[1]}""")]
    [InlineData("""{"ownerOnly":[" "]}""")]
    [InlineData("""{"forbidden":[" purchase "]}""")]
    public void Invalid_outcome_limits_are_refused(string json)
    {
        var goal = OutcomeFile();
        goal["limits"] = JsonNode.Parse(json);
        Assert.Contains("limits", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
    }

    [Fact]
    public void Guardrails_refuse_outcome_limits()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "goals", "AGT-G1.json");
        var goal = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        goal["limits"] = new JsonObject();
        Assert.Contains("Only Outcomes", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
    }

    [Fact]
    public void Milestone_history_uses_the_UTC_year_even_on_a_host_with_a_different_calendar()
    {
        var midnight = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(midnight.AddSeconds(-1));
        clock.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Asia/Bangkok"));
        var (goals, _, _, _) = ServicesWithDocs(clock);
        var key = Done(goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Launch", Owner = "product-manager", TargetDate = "2026-12-31",
        })).Key;
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            var added = Done(goals.AddMilestone("Project", key, new("Launch", "2026-12-31", [], null), null));
            Assert.Equal("2026-12-31", added.TargetDate);
            Assert.Equal("planned", Assert.Single(added.Milestones).DisplayState);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("overdue", Assert.Single(goals.Get("Project", key)!.Milestones).DisplayState);
            Done(goals.MoveMilestone("Project", key, "M1", new("2027-01-01", "More time.", added.Revision), null));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }

        var saved = goals.Get("Project", key)!;
        Assert.Equal("2026-12-31", saved.TargetDate);
        Assert.Equal("2026-12-31T23:59:59Z", saved.History[^2].At);
        var milestone = Assert.Single(saved.Milestones);
        Assert.Equal("moved", milestone.DisplayState);
        Assert.Equal("2027-01-01T00:00:00Z", Assert.Single(milestone.Moves).At);
    }

    [Fact]
    public void Milestones_read_in_due_order_with_derived_display_states()
    {
        var (goals, _, shortCode) = Services();
        var key = $"{shortCode}-G1";
        var file = OutcomeFile(key);
        var moved = Milestone("M2", "2026-12-09");
        moved["moves"] = new JsonArray(DateMove());
        var overdue = Milestone("M3", "2026-12-05");
        overdue["moves"] = new JsonArray(DateMove());
        var reached = Milestone("M4", "2026-12-06", "reached");
        reached["reachedAt"] = "2026-12-07T10:00:00Z";
        reached["reachedBy"] = "Owner";
        reached["chronicleMilestoneId"] = "MS-1";
        file["milestones"] = new JsonArray(moved, reached, Milestone(), overdue, Milestone("M5", "2026-12-07", "missed"));
        Assert.Null(GoalContracts.FileError(file.ToJsonString(), key));
        var directory = Directory.CreateDirectory(Path.Combine(_root, "docs", "goals"));
        File.WriteAllText(Path.Combine(directory.FullName, key + ".json"), file.ToJsonString());

        var goal = goals.Get("Project", key);
        Assert.NotNull(goal);
        Assert.Equal(["M3", "M4", "M5", "M1", "M2"], goal.Milestones.Select(m => m.Id));
        Assert.Equal(["overdue", "reached", "missed", "planned", "moved"], goal.Milestones.Select(m => m.DisplayState));
        Assert.Equal("planned", goal.Milestones[0].State);
        Assert.Equal("MS-1", goal.Milestones[1].ChronicleMilestoneId);
        Assert.Equal("Owner", goal.Milestones[1].ReachedBy);
        Assert.Equal("2026-12-07T10:00:00Z", goal.Milestones[1].ReachedAt);
        Assert.Equal(new GoalMilestoneCriterion("C1", "Review complete", true, "review:1", "Owner",
            "2026-12-07T10:00:00Z"), Assert.Single(goal.Milestones[3].Criteria));
        Assert.Equal(new GoalMilestoneMove("2026-12-07T10:00:00Z", "Owner", "2026-12-07", "2026-12-09",
            "More time needed"), Assert.Single(goal.Milestones[4].Moves));
    }

    [Theory]
    [InlineData("milestones", "null", "milestones")]
    [InlineData("milestones", "{}", "milestones")]
    [InlineData("milestones/0", "null", "object")]
    [InlineData("milestones/0/id", "\"M0\"", "ids")]
    [InlineData("milestones/0/id", "\"C1\"", "ids")]
    [InlineData("milestones/0/title", "\" \"", "title")]
    [InlineData("milestones/0/title", "\"a\\nb\"", "title")]
    [InlineData("milestones/0/due", "\"2026-02-30\"", "due")]
    [InlineData("milestones/0/state", "\"moved\"", "state")]
    [InlineData("milestones/0/state", "\"overdue\"", "state")]
    [InlineData("milestones/0/state", "\"reached\"", "reachedAt")]
    [InlineData("milestones/0/criteria", "null", "criteria")]
    [InlineData("milestones/0/criteria/0", "42", "object")]
    [InlineData("milestones/0/criteria/0/id", "\"M1\"", "ids")]
    [InlineData("milestones/0/criteria/0/text", "\"\"", "text")]
    [InlineData("milestones/0/criteria/0/done", "\"true\"", "done")]
    [InlineData("milestones/0/criteria/0/done", "null", "done")]
    [InlineData("milestones/0/criteria/0/checkedAt", "\"yesterday\"", "checkedAt")]
    [InlineData("milestones/0/criteria/0/evidenceRef", "2", "evidenceRef")]
    [InlineData("milestones/0/criteria/0/checkedBy", "false", "checkedBy")]
    [InlineData("milestones/0/moves", "{}", "moves")]
    [InlineData("milestones/0/reachedAt", "\"yesterday\"", "reachedAt")]
    [InlineData("milestones/0/reachedBy", "false", "reachedBy")]
    [InlineData("milestones/0/chronicleMilestoneId", "1", "chronicleMilestoneId")]
    public void Invalid_milestone_fields_are_refused(string path, string json, string expected)
    {
        var goal = OutcomeFile();
        var parts = path.Split('/');
        JsonNode parent = goal;
        foreach (var part in parts[..^1])
            parent = int.TryParse(part, out var index) ? parent[index]! : parent[part]!;
        if (int.TryParse(parts[^1], out var last)) parent[last] = JsonNode.Parse(json);
        else parent[parts[^1]] = JsonNode.Parse(json);
        Assert.Contains(expected, GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
    }

    [Theory]
    [InlineData("at", "null")]
    [InlineData("actor", "null")]
    [InlineData("fromDue", "\"2026-2-1\"")]
    [InlineData("toDue", "\"2026-02-30\"")]
    [InlineData("reason", "\"\"")]
    public void Invalid_move_fields_are_refused(string field, string json)
    {
        var goal = OutcomeFile();
        var move = DateMove();
        move[field] = JsonNode.Parse(json);
        goal["milestones"]![0]!["moves"] = new JsonArray(move);
        Assert.Contains(field, GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
    }

    [Fact]
    public void Milestone_limits_unique_ids_and_reach_requirements_are_enforced()
    {
        var goal = OutcomeFile();
        var milestones = goal["milestones"]!.AsArray();
        var milestone = milestones[0]!.AsObject();
        var criteria = milestone["criteria"]!.AsArray();
        milestones.Add(Milestone());
        Assert.Contains("unique", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        milestones.RemoveAt(1);
        for (var n = 2; n <= 21; n++) milestones.Add(Milestone($"M{n}"));
        Assert.Contains("at most 20", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        while (milestones.Count > 1) milestones.RemoveAt(1);
        criteria.Add(criteria[0]!.DeepClone());
        Assert.Contains("unique", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        criteria.RemoveAt(1);
        for (var n = 2; n <= 21; n++)
            criteria.Add(new JsonObject { ["id"] = $"C{n}", ["text"] = "Check", ["done"] = false });
        Assert.Contains("at most 20", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        while (criteria.Count > 1) criteria.RemoveAt(1);
        milestone["title"] = new string('a', 201);
        Assert.Contains("title", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        milestone["title"] = new string('a', 200);
        criteria[0]!["text"] = new string('b', 301);
        Assert.Contains("text", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        criteria[0]!["text"] = new string('b', 300);
        milestone["state"] = "reached";
        milestone["reachedAt"] = "2026-12-08T10:00:00Z";
        criteria[0]!["done"] = false;
        Assert.Contains("all criteria done", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
        criteria[0]!["done"] = true;
        Assert.Null(GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
    }

    [Fact]
    public void Guardrails_refuse_milestones()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "goals", "AGT-G1.json");
        var goal = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        goal["milestones"] = new JsonArray(Milestone());
        Assert.Contains("Only Outcomes", GoalContracts.FileError(goal.ToJsonString(), "AGT-G1"));
    }

    [Fact]
    public void Outcome_team_lead_is_resolved_and_only_holds_pursue_for_its_goal()
    {
        var (goals, lead, other, _) = TeamLedProject();
        var request = TeamLedOutcome;
        var created = goals.Create("Project", request);
        Assert.True(created.Success, created.Error);
        var key = created.Goal!.Key;
        var read = goals.Get("Project", key)!;
        Assert.Equal(("human-1", "project", "quality-lead", lead.Handle),
            (read.HumanOwner, read.Team, read.TeamLeadRole, read.TeamLeadInstance));
        Assert.Equal(lead.Handle, read.Owner);
        Assert.Equal(lead.Handle, JsonNode.Parse(DataFile(key)!)!["owner"]!.GetValue<string>());
        Assert.True(goals.HoldsPursue(key, lead.Handle!));
        Assert.False(goals.HoldsPursue(other, lead.Handle!));
        Assert.False(goals.HoldsPursue(key, "@someone-else"));

        Assert.Equal("validation", goals.Create("Project", request with { TeamLeadRole = "product-manager" }).ErrorCode);
        var before = DataFile(key);
        Assert.Equal("validation", goals.Set("Project", key, new SetGoalFieldsRequest { Team = "workspace" }).ErrorCode);
        Assert.Equal(before, DataFile(key));

        var changed = goals.Set("Project", key, new SetGoalFieldsRequest { TeamLeadRole = "design-lead" });
        Assert.True(changed.Success, changed.Error);
        Assert.Null(changed.Goal!.TeamLeadInstance);
        Assert.Equal(lead.Handle, changed.Goal.Owner);
        Assert.False(goals.HoldsPursue(key, lead.Handle!));
    }

    [Fact]
    public void The_team_lead_is_responsible_and_the_owner_is_when_no_lead_resolves()
    {
        var (goals, lead, other, _) = TeamLedProject();
        var led = goals.Create("Project", TeamLedOutcome).Goal!;
        Assert.Equal(new GoalResponsible(lead.Handle, "Quinn", "quality-lead", true) { InstanceId = lead.InstanceId }, led.Responsible);

        var byOwner = new GoalResponsible("@pat-project", "Pat", "product-manager", true) { InstanceId = "product-instance" };
        Assert.Equal(byOwner, goals.Get("Project", other)!.Responsible);

        // The new lead role has only an inactive member, so the chosen owner answers.
        Assert.True(goals.Set("Project", led.Key, new() { TeamLeadRole = "design-lead" }).Success);
        var chosen = goals.Set("Project", led.Key, new() { Owner = "@pat-project" });
        Assert.True(chosen.Success, chosen.Error);
        Assert.Equal(byOwner, chosen.Goal!.Responsible);
        Assert.Equal(byOwner, goals.List("Project")!.Items.Single(goal => goal.Key == led.Key).Responsible);
    }

    [Fact]
    public void An_outcome_without_a_responsible_member_names_the_role_and_cannot_start()
    {
        var (goals, lead, _, registry) = TeamLedProject();
        var led = goals.Create("Project", TeamLedOutcome).Goal!;
        goals = Restarted(lead with { State = TeamMemberStates.Inactive }, ProductManager(registry));
        var byRole = goals.Create("Project", new() { Type = "outcome", Title = "Costs fall", Owner = "cost-controller" }).Goal!;
        Assert.Equal(new GoalResponsible(null, null, "quality-lead", false), goals.Get("Project", led.Key)!.Responsible);
        Assert.Equal(new GoalResponsible(null, null, "cost-controller", false), byRole.Responsible);

        var before = DataFile(byRole.Key);
        var refused = goals.Move("Project", byRole.Key, new() { To = "active", Reason = "Start." });
        Assert.Equal("responsible-missing", refused.ErrorCode);
        Assert.Contains("No one is responsible", refused.Error);
        Assert.Equal(before, DataFile(byRole.Key));
        Assert.Equal("responsible-missing", goals.Move("Project", led.Key, new() { To = "active", Reason = "Start." }).ErrorCode);

        var chosen = goals.Set("Project", byRole.Key, new() { Owner = "@pat-project", ExpectedRevision = byRole.Revision });
        Assert.True(chosen.Goal!.Responsible.Filled, chosen.Error);
        var started = goals.Move("Project", byRole.Key, new() { To = "active", Reason = "Start.", ExpectedRevision = chosen.Goal.Revision });
        Assert.True(started.Success, started.Error);
    }

    [Fact]
    public void An_active_outcome_that_loses_its_member_keeps_running_and_needs_one_only_to_start_again()
    {
        var (goals, _, _, registry) = TeamLedProject();
        var owner = new StudioUser
        {
            Id = "usr_owner", Username = "owner", DisplayName = "Owner", Role = StudioRoles.Owner,
            PasswordHash = "unused", CreatedAt = Now.UtcDateTime, PasswordChangedAt = Now.UtcDateTime,
        };
        var key = CreateOutcome(goals);
        Assert.True(goals.Move("Project", key, new() { To = "active", Reason = "Start." }).Success);

        goals = Restarted(ProductManager(registry) with { State = TeamMemberStates.Retired });
        var running = goals.Get("Project", key)!;
        Assert.Equal(("active", new GoalResponsible(null, null, "product-manager", false)), (running.State, running.Responsible));
        var edited = goals.Set("Project", key, new() { Title = "Still running" });
        Assert.Equal("active", edited.Goal!.State);

        Assert.True(goals.Move("Project", key, new() { To = "paused", Reason = "Wait." }, owner).Success);
        Assert.Equal("responsible-missing", goals.Move("Project", key, new() { To = "active", Reason = "Resume." }, owner).ErrorCode);
        Assert.Equal("paused", goals.Get("Project", key)!.State);
    }

    [Fact]
    public void A_goal_handed_over_to_the_Owner_has_the_Owner_as_responsible()
    {
        var (goals, _, other, registry) = TeamLedProject();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var moved = Assert.Single(goals.HandOver(project, ProductManager(registry), null, "Operator", "Retired.", StudioDataAuthor.Studio));
        Assert.Equal(other, moved.Key);
        Assert.Equal(new GoalResponsible("owner", "Owner", null, true), moved.Responsible);
        Assert.True(goals.Move("Project", other, new() { To = "active", Reason = "Start." }).Success);
    }

    [Fact]
    public void An_outcome_is_created_moved_to_achieved_and_continues_as_a_guardrail()
    {
        var (goals, _, shortCode) = Services();

        var created = goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Goals are visible in the Studio", Owner = "product-manager",
            Contributors = ["design-lead"], Measure = "Goals page shows every goal", TargetDate = "2027-01-31",
        });
        Assert.True(created.Success, created.Error);
        var key = created.Goal!.Key;
        Assert.Equal($"{shortCode}-G1", key);
        Assert.Equal("proposed", created.Goal.State);
        // AGT-4983: the goal is a data repository file; nothing is written into the project.
        Assert.NotNull(DataFile(key));
        Assert.False(Directory.Exists(Path.Combine(_root, "docs", "goals")));

        var active = goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Work started.", ExpectedRevision = created.Goal.Revision });
        Assert.True(active.Success, active.Error);
        Assert.Equal("on-track", active.Goal!.Health);
        var achieved = goals.Move("Project", key, new MoveGoalRequest { To = "achieved", Reason = "Page delivered.", Actor = "AGT-4768" });
        Assert.True(achieved.Success, achieved.Error);
        Assert.Null(achieved.Goal!.Health);

        var continued = goals.ContinueAsGuardrail("Project", key, new ContinueAsGuardrailRequest
        {
            CheckWhat = "Goals page lists every goal file", CheckFrequency = "weekly", Threshold = "No goal file missing",
            Consequence = "The design lead opens a fix card.", Rank = 9, Reason = "Keep what was achieved.",
            ExpectedRevision = achieved.Goal.Revision,
        });

        Assert.True(continued.Success, continued.Error);
        var guardrail = continued.Goal!;
        Assert.Equal($"{shortCode}-G2", guardrail.Key);
        Assert.Equal(GoalContracts.Guardrail, guardrail.Type);
        Assert.Equal("defined", guardrail.State);
        Assert.Equal(key, guardrail.ContinuesOutcome);
        Assert.Equal("@pat-project", guardrail.Owner);
        Assert.Equal(["design-lead"], guardrail.Contributors);
        Assert.Equal(GoalContracts.ThresholdProposed, guardrail.Threshold!.Status);
        var outcome = continued.Outcome!;
        Assert.Equal("achieved", outcome.State);
        Assert.Equal(guardrail.Key, outcome.HeldAs);
        Assert.Equal([(null, "proposed"), ("proposed", "active"), ("active", "achieved"), (null, guardrail.Key)],
            outcome.History.Select(entry => (entry.From, entry.To)));
        Assert.Equal("heldAs", outcome.History[^1].Field);
        Assert.Equal("achieved", outcome.LastStateChange!.To);
        Assert.Equal("AGT-4768", outcome.LastStateChange.Actor);
        Assert.Equal("2026-12-08T09:30:00Z", outcome.LastStateChange.At);

        var again = goals.ContinueAsGuardrail("Project", key, new ContinueAsGuardrailRequest
        {
            CheckWhat = "x", CheckFrequency = "weekly", Threshold = "y", Consequence = "z", Rank = 10, Reason = "Twice.",
        });
        Assert.Equal("invalid-transition", again.ErrorCode);
    }

    [Fact]
    public void A_move_needs_a_reason_and_an_allowed_transition()
    {
        var (goals, _, _) = Services();
        var key = CreateOutcome(goals);

        Assert.Equal("validation", goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = " " }).ErrorCode);
        var skip = goals.Move("Project", key, new MoveGoalRequest { To = "achieved", Reason = "Skipping." });
        Assert.Equal("invalid-transition", skip.ErrorCode);
        Assert.Contains("active or dropped", skip.Error);
        Assert.Equal("validation", goals.Move("Project", key, new MoveGoalRequest { To = "healthy", Reason = "Wrong type." }).ErrorCode);
        Assert.True(goals.Move("Project", key, new MoveGoalRequest { To = "dropped", Reason = "Not needed." }).Success);
        Assert.Equal("invalid-transition", goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Back." }).ErrorCode);
    }

    [Fact]
    public async Task Simultaneous_edits_of_one_revision_keep_exactly_one_change()
    {
        var (goals, _, _) = Services();
        var key = CreateOutcome(goals);
        var revision = goals.Get("Project", key)!.Revision;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<GoalWriteResult> Edit(string title)
        {
            await start.Task;
            return goals.Set("Project", key, new SetGoalFieldsRequest { Title = title, ExpectedRevision = revision });
        }

        var first = Edit("First title");
        var second = Edit("Second title");
        start.SetResult();
        var results = await Task.WhenAll(first, second);

        var saved = Assert.Single(results, result => result.Success).Goal!;
        Assert.Equal("stale-revision", Assert.Single(results, result => !result.Success).ErrorCode);
        var loaded = goals.Get("Project", key)!;
        Assert.Equal((saved.Title, saved.Revision), (loaded.Title, loaded.Revision));
    }

    [Fact]
    public void Goal_status_follows_the_card_key_through_a_rename_and_stops_counting_a_departed_card()
    {
        var (goals, _, _) = Services();
        var key = ActiveOutcome(goals, 1);
        var (registry, _, scanner, _) = Core();
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var states = new GoalStateService(goals, scanner, registry, timeline, new StudioDecisionStore(Config(), registry),
            new FakeTimeProvider(Now));
        GoalStatusResponse Status() => states.Status("Project", key)!;
        var empty = Status();
        Assert.Equal(GoalStateRules.Stalled, empty.Rule);
        Assert.Equal(0, empty.Forecast!.OpenCards);

        var jobs = Path.Combine(_root, ".orchestrator", "jobs");
        void WriteCard(string lane, string title)
        {
            var folder = Directory.CreateDirectory(Path.Combine(jobs, lane, "review-card"));
            File.WriteAllText(Path.Combine(folder.FullName, "task.json"), new JsonObject
            {
                ["id"] = "review-card", ["key"] = "AGT-31", ["state"] = lane, ["title"] = title,
                ["goal"] = new JsonObject { ["key"] = key, ["milestone"] = "M1" },
            }.ToJsonString());
        }

        WriteCard(TaskStates.Escalated, "Old title");
        Assert.Equal(1, Status().Forecast!.OpenCards);
        WriteCard(TaskStates.Escalated, "New title");
        var problem = Assert.Single(Status().Problems);
        Assert.Equal((GoalProblemKinds.Escalated, "AGT-31", "New title"), (problem.Kind, problem.Ref, problem.Title));

        var otherJobs = Path.Combine(_root, "Other", ".orchestrator", "jobs");
        registry.EnsureProjectForStorage(otherJobs, "Other", DefaultWorkspace.Id);
        var destination = Directory.CreateDirectory(Path.Combine(otherJobs, TaskStates.Escalated));
        Directory.Move(Path.Combine(jobs, TaskStates.Escalated, "review-card"), Path.Combine(destination.FullName, "review-card"));
        Assert.Empty(Status().Problems);
        Assert.Equal(0, Status().Forecast!.OpenCards);
        WriteCard(TaskStates.Completed, "Delivered");
        Assert.Equal(0, Status().Forecast!.OpenCards);
        Directory.Delete(Path.Combine(jobs, TaskStates.Completed, "review-card"), recursive: true);
        WriteCard(TaskStates.Archive, "Archived");
        var finished = Status();
        Assert.Empty(finished.Problems);
        Assert.Equal(0, finished.Forecast!.OpenCards);
    }

    [Fact]
    public void A_write_against_an_older_revision_is_refused_and_leaves_the_file_unchanged()
    {
        var (goals, _, _) = Services();
        var created = goals.Create("Project", new CreateGoalRequest { Type = "outcome", Title = "Original", Owner = "product-manager" });
        var key = created.Goal!.Key;
        Assert.True(goals.Set("Project", key, new SetGoalFieldsRequest { Title = "First edit" }).Success);
        var before = DataFile(key);

        var stale = goals.Set("Project", key, new SetGoalFieldsRequest { Title = "Lost edit", ExpectedRevision = created.Goal.Revision });

        Assert.Equal("stale-revision", stale.ErrorCode);
        Assert.Equal(before, DataFile(key));
    }

    [Fact]
    public void Fields_are_validated_against_the_goal_type_and_the_teamMember_catalogue()
    {
        var (goals, _, _) = Services();

        Assert.Contains("unavailable for this project", goals.Create("Project", new CreateGoalRequest
            { Type = "outcome", Title = "T", Owner = "nobody-known" }).Error);
        Assert.Contains("exactly one owner", goals.Create("Project", new CreateGoalRequest
            { Type = "outcome", Title = "T", Owner = "quality-lead", Contributors = ["quality-lead"] }).Error);
        Assert.Contains("rank is required", goals.Create("Project", new CreateGoalRequest
            { Type = "guardrail", Title = "T", Owner = "quality-lead", CheckWhat = "c", CheckFrequency = "daily", Threshold = "t", Consequence = "k" }).Error);
        var key = CreateOutcome(goals);
        Assert.Contains("apply to Guardrails", goals.Set("Project", key, new SetGoalFieldsRequest { Threshold = "t" }).Error);
    }

    [Fact]
    public void Outcome_health_is_computed_so_a_write_is_refused_and_the_stored_value_stays_readable()
    {
        var (goals, _, _) = Services();
        var key = CreateOutcome(goals);
        Assert.True(goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Work started." }).Success);
        var before = DataFile(key);

        var refused = goals.Set("Project", key, new SetGoalFieldsRequest { Health = "at-risk" });

        Assert.Equal(("validation", "health is computed"), (refused.ErrorCode, refused.Error));
        Assert.Equal(before, DataFile(key));
        Assert.Equal("on-track", goals.Get("Project", key)!.Health);
    }

    [Fact]
    public void Ranks_are_unique_and_the_owner_sets_rank_hard_limit_and_confirms_the_threshold()
    {
        var (goals, _, _) = Services();
        var first = CreateGuardrail(goals, rank: 1);
        var second = CreateGuardrail(goals, rank: 2);

        Assert.Equal("rank-taken", goals.Create("Project", Guardrail(rank: 1)).ErrorCode);
        Assert.Equal("rank-taken", goals.SetGovernance("Project", second, new SetGoalGovernanceRequest { Rank = 1, Reason = "Swap." }).ErrorCode);

        var governed = goals.SetGovernance("Project", second, new SetGoalGovernanceRequest
            { Rank = 3, HardLimit = true, ConfirmThreshold = true, Reason = "Owner confirmed.", Actor = "Owner" });

        Assert.True(governed.Success, governed.Error);
        Assert.Equal(3, governed.Goal!.Rank);
        Assert.True(governed.Goal.HardLimit);
        Assert.Equal(GoalContracts.ThresholdConfirmed, governed.Goal.Threshold!.Status);
        Assert.Equal(["rank", "hardLimit", "threshold"], governed.Goal.History.Where(entry => entry.Field != null).Select(entry => entry.Field));
        Assert.Equal("defined", governed.Goal.LastStateChange!.To);

        var edited = goals.Set("Project", second, new SetGoalFieldsRequest { Threshold = "A stricter threshold" });
        Assert.Equal(GoalContracts.ThresholdProposed, edited.Goal!.Threshold!.Status);
        Assert.Equal("validation", goals.SetGovernance("Project", first, new SetGoalGovernanceRequest { Reason = "Nothing." }).ErrorCode);
    }

    [Fact]
    public void Guardrail_states_follow_defined_healthy_at_risk_breached_and_back()
    {
        var (goals, _, _) = Services();
        var key = CreateGuardrail(goals, rank: 1);

        Assert.Equal("invalid-transition", goals.Move("Project", key, new MoveGoalRequest { To = "breached", Reason = "Too early." }).ErrorCode);
        foreach (var state in new[] { "healthy", "at-risk", "breached", "healthy" })
            Assert.True(goals.Move("Project", key, new MoveGoalRequest { To = state, Reason = $"Now {state}." }).Success);
    }

    [Fact]
    public void A_new_key_follows_the_highest_goal_file_even_when_the_registry_counter_is_behind()
    {
        var (goals, _, shortCode) = Services();
        var directory = Path.Combine(_root, "docs", "goals");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, $"{shortCode}-G7.json"), "{}");

        Assert.Equal($"{shortCode}-G8", goals.Create("Project", Guardrail(rank: 5)).Goal!.Key);
        Assert.Single(goals.List("Project")!.Invalid);
    }

    [Fact]
    public void A_legacy_goal_file_with_a_wrong_field_type_is_listed_as_invalid_and_refuses_writes()
    {
        var (goals, _, shortCode) = Services();
        var key = $"{shortCode}-G1";
        var directory = Directory.CreateDirectory(Path.Combine(_root, "docs", "goals"));
        File.WriteAllText(Path.Combine(directory.FullName, key + ".json"),
            $$"""{"schemaVersion":1,"key":"{{key}}","type":"outcome","title":"T","state":"proposed","owner":"product-manager","hardLimit":"yes"}""");

        var list = goals.List("Project")!;

        Assert.Empty(list.Items);
        Assert.Contains("hardLimit", Assert.Single(list.Invalid).Error);
        Assert.Equal("not-found", goals.SetGovernance("Project", key, new SetGoalGovernanceRequest { HardLimit = true, Reason = "Fix." }).ErrorCode);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_hand_edit_with_a_wrong_field_type_is_rejected_by_the_data_repository_and_the_last_valid_goal_stays()
    {
        var (goals, _, _) = Services();
        var key = CreateGuardrail(goals, rank: 1);
        var valid = goals.Get("Project", key)!;
        var goal = JsonNode.Parse(DataFile(key)!)!.AsObject();
        goal["hardLimit"] = "yes";
        var checkout = Path.Combine(_root, "hand-edit");
        Git(_root, $"clone -q -- \"{_data!.Root}\" \"{checkout}\"");
        File.WriteAllText(Path.Combine(checkout, DataPath(key)), goal.ToJsonString());
        Git(checkout, "-c user.name=Owner -c user.email=owner@example.test commit -qam hand-edit");
        Git(checkout, "push -q origin main");

        var list = goals.List("Project")!;

        Assert.Equal(valid.Revision, Assert.Single(list.Items).Revision);
        Assert.Empty(list.Invalid);
        var item = Assert.Single(_feed.Query(_root, null, new()), message => message.Topic == "studio_data_repository_invalid");
        Assert.Contains("hardLimit", item.Body);
    }

    [Fact]
    public void A_dossier_links_goals_and_the_link_shows_on_both_sides()
    {
        var (goals, links, _, docs) = ServicesWithDocs();
        var key = CreateGuardrail(goals, rank: 1);

        Assert.Contains("does not exist", links.Set("Project", "linked", new SetWorkbenchGoalsRequest { Goals = ["AGT-G99"] }).Error);
        var result = links.Set("Project", "linked", new SetWorkbenchGoalsRequest { Goals = [key] });

        Assert.True(result.Success, result.Error);
        // The endpoint drops the published Wiki snapshot after the descriptor write.
        docs.InvalidateWikiContent("Project");
        using (var json = JsonDocument.Parse(File.ReadAllText(Descriptor())))
            Assert.Equal([key], json.RootElement.GetProperty("goals").EnumerateArray().Select(item => item.GetString()));
        var (_, catalogue) = Catalogue();
        Assert.Equal([key], Assert.Single(catalogue.List("Project")!.Items).Goals);
        var document = Assert.Single(goals.Get("Project", key)!.Documents);
        Assert.Equal(("linked", "Linked"), (document.Id, document.Title));

        Assert.True(links.Set("Project", "linked", new SetWorkbenchGoalsRequest { Goals = [] }).Success);
        docs.InvalidateWikiContent("Project");
        Assert.Empty(goals.Get("Project", key)!.Documents);
        Assert.False(JsonNode.Parse(File.ReadAllText(Descriptor()))!.AsObject().ContainsKey("goals"));
    }

    [Fact]
    public void A_goal_link_write_is_refused_when_another_descriptor_writer_landed_since_its_snapshot()
    {
        var (goals, _, _) = Services();
        var key = CreateGuardrail(goals, rank: 1);
        var (_, catalogue, _, git) = Core();
        var links = new WorkbenchGoalService(catalogue, goals, git, writer: null, mutations: null,
            afterSnapshot: () =>
            {
                var descriptor = JsonNode.Parse(File.ReadAllText(Descriptor()))!.AsObject();
                descriptor["tags"] = new JsonArray("security");
                File.WriteAllText(Descriptor(), descriptor.ToJsonString());
            });

        var result = links.Set("Project", "linked", new SetWorkbenchGoalsRequest { Goals = [key] });

        Assert.False(result.Success);
        Assert.Equal("stale-revision", result.ErrorCode);
        using var persisted = JsonDocument.Parse(File.ReadAllText(Descriptor()));
        Assert.Equal("security", Assert.Single(persisted.RootElement.GetProperty("tags").EnumerateArray()).GetString());
        Assert.False(persisted.RootElement.TryGetProperty("goals", out _));
    }

    [Fact]
    public void The_descriptor_fingerprint_detects_another_writer()
    {
        var (_, catalogue) = Catalogue();
        var snapshot = catalogue.ResolveCanonicalForMutation("Project", "linked")!;
        Assert.True(WorkbenchGoalService.DescriptorUnchanged(snapshot));

        var descriptor = JsonNode.Parse(File.ReadAllText(Descriptor()))!.AsObject();
        descriptor["tags"] = new JsonArray("security");
        File.WriteAllText(Descriptor(), descriptor.ToJsonString());

        Assert.False(WorkbenchGoalService.DescriptorUnchanged(snapshot));
    }

    [Fact]
    public void A_malformed_goals_field_never_invalidates_the_dossier()
    {
        var descriptor = JsonNode.Parse(File.ReadAllText(Descriptor()))!.AsObject();
        descriptor["goals"] = JsonNode.Parse("""["AGT-G1", 4, "not a key"]""");
        File.WriteAllText(Descriptor(), descriptor.ToJsonString());
        var (_, catalogue) = Catalogue();

        var item = Assert.Single(catalogue.List("Project")!.Items);

        Assert.True(item.Valid, item.Error);
        Assert.Equal(["AGT-G1"], item.Goals);
    }

    [Fact]
    public async Task Chief_of_staff_orders_the_Ready_lane_using_the_cards_dossiers()
    {
        WriteWorkbench("outcome");
        var (goals, links, shortCode, docs) = ServicesWithDocs();
        var (registry, _, scanner, _) = Core();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var mutations = Mutations(registry, scanner);
        var teamMemberGoals = Runtime(goals, registry, scanner, mutations);
        var breached = CreateGuardrail(goals, 1);
        Assert.True(goals.SetGovernance("Project", breached, new()
            { ConfirmThreshold = true, Reason = "Threshold confirmed." }).Success);
        var rail = goals.Get("Project", breached)!;
        Assert.NotNull(goals.RecordBreach("Project", breached, 1, rail.Threshold!, rail.Owner, "Three rounds observed."));
        Assert.True(links.Set("Project", "linked", new() { Goals = [breached] }).Success);

        var entered = goals.Create("Project", new CreateGoalRequest
        {
            Type = GoalContracts.Outcome, Owner = "product-manager", Title = "Dated", TargetDate = "2027-01-31",
        });
        Assert.True(goals.Move("Project", entered.Goal!.Key, new() { To = "active", Reason = "Work started." }).Success);
        docs.InvalidateWikiContent("Project");
        var outcomeLink = links.Set("Project", "outcome", new() { Goals = [entered.Goal.Key] });
        Assert.True(outcomeLink.Success, outcomeLink.Error);
        docs.InvalidateWikiContent("Project");

        string Card(string id, string? dossier = null) => mutations.CreateJob(new CreateTaskRequest
        {
            Id = id, Title = id, Project = shortCode, TargetState = TaskStates.Ready,
            Dossier = dossier is null ? null : new() { Path = dossier },
        })!;
        var ordinary = Card("ordinary-first");
        var dated = Card("dated-outcome", "docs/outcome/index.html");
        var restoration = Card("restore-limit", "docs/linked/index.html");
        var secondOrdinary = Card("ordinary-second");
        Assert.Equal([ordinary, dated, restoration, secondOrdinary], Ready());

        await teamMemberGoals.OrderReadyAsync(Activation("chief-of-staff"), project.WorkspaceId, CancellationToken.None);
        Assert.Equal([restoration, dated, ordinary, secondOrdinary], Ready());

        string[] Ready() => scanner.ScanAllJobs().Where(card => card.State == TaskStates.Ready)
            .OrderBy(card => card.Order).Select(card => card.Id).ToArray();
    }

    [Fact]
    public void A_confirmed_breach_opens_one_linked_card_across_replay_and_a_new_breach_opens_another()
    {
        var (goals, _, _) = Services();
        var (registry, _, scanner, _) = Core();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var mutations = Mutations(registry, scanner);
        var key = CreateGuardrail(goals, 1);
        Assert.True(goals.SetGovernance("Project", key, new()
            { ConfirmThreshold = true, Reason = "Confirmed." }).Success);
        var reporting = Activation("quality-lead");
        var runtime = Runtime(goals, registry, scanner, mutations);
        var grounds = Grounds();
        var response = new TeamMemberOccurrenceResponseV1([])
        {
            GuardrailBreaches = [new(key, "Four rounds observed.", "case:review")],
            GoalReports = [new(key, "defined", "worsening")],
        };
        Assert.Null(TeamMemberGoals.ValidateSignals(response, grounds, reporting));
        Assert.Contains(key, runtime.ApplyBreaches(response, grounds, reporting, "first"));
        var card = Assert.Single(scanner.ScanAllJobs());
        Assert.Equal(TaskStates.Backlog, card.State);
        Assert.Contains($"[{key}](docs/goals/{key}.json)", scanner.GetJobDetail(card.Id)!.PromptMarkdown);
        var goal = goals.Get("Project", key)!;
        Assert.Equal("breached", goal.State);
        Assert.Equal("Four rounds observed.", goal.LastStateChange!.Reason);

        // A restart and a later observation of the same breach both recover the existing card.
        runtime = Runtime(goals, registry, scanner, mutations);
        runtime.ApplyBreaches(response, grounds, reporting, "first");
        runtime.ApplyBreaches(response, Grounds(), reporting, "second");
        Assert.Equal(card.Id, Assert.Single(scanner.ScanAllJobs()).Id);

        Assert.True(goals.Move("Project", key, new() { To = "healthy", Reason = "Restored." }).Success);
        runtime.ApplyBreaches(response, grounds, reporting, "first");
        Assert.Equal("healthy", goals.Get("Project", key)!.State);
        Assert.Single(scanner.ScanAllJobs());
        runtime.ApplyBreaches(response, Grounds(), reporting, "third");
        Assert.Equal("breached", goals.Get("Project", key)!.State);
        Assert.Equal(2, scanner.ScanAllJobs().Count);

        TeamMemberGroundsV1 Grounds() => new(1, "key", reporting.TeamMemberId, reporting.RoleId!, project.WorkspaceId,
            reporting.DescriptorRevision, reporting.DescriptorDigest,
            [new("case:review", "watcher-case", "Project", 0, "Four review rounds.", true)], [])
        {
            Goals = runtime.Grounds([project], reporting, reporting.RoleId!, 6_000, TeamMemberDescriptorJson.Options),
        };
    }

    [Fact]
    public void Owner_reports_expire_after_the_check_interval_including_a_goal_that_has_never_been_reported()
    {
        var clock = new FakeTimeProvider(Now);
        var reports = new TeamMemberReportStore(Path.Combine(_root, "reports"));
        var (goals, _, _, _) = ServicesWithDocs(clock, reports);
        var (registry, _, _, _) = Core();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var key = CreateGuardrail(goals, 1);
        var unreported = CreateGuardrail(goals, 2);
        var activation = Activation("quality-lead");
        var receipt = new TeamMemberOccurrenceReceipt("goal-occurrence", project.WorkspaceId, activation.TeamMemberId,
            activation.RoleId!, activation.DescriptorRevision, Now.UtcDateTime, Now.UtcDateTime,
            TeamMemberOccurrenceStates.Completed, null, [], "runner", 50);
        var grounds = new TeamMemberGroundsV1(1, receipt.Key, activation.TeamMemberId, activation.RoleId!,
            project.WorkspaceId, activation.DescriptorRevision, activation.DescriptorDigest, [], []);
        reports.SaveCompleted(project.WorkspaceId, receipt, activation, grounds, [], [], Now.AddDays(1).UtcDateTime,
            [new(project.Id, key, "defined", "steady")], new TeamMemberOccurrenceResponseV1([])
            {
                Status = "good", StatusReason = "The guardrail is steady.",
                Figures = [new("Open bugs", 0, "cards", "fixture"), new("New bugs", 0, "cards", "fixture"),
                    new("Gate regressions", 0, "regressions", "fixture")],
            });

        clock.Advance(TimeSpan.FromDays(7));
        Assert.False(goals.Get("Project", unreported)!.Stale);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(goals.Get("Project", unreported)!.Stale);
        Assert.False(goals.Get("Project", key)!.Stale);
        Assert.Equal("steady", goals.Get("Project", key)!.LastReport!.Trend);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(goals.Get("Project", key)!.Stale);
    }

    private TeamMemberGoals Runtime(GoalService goals, ProjectRegistry registry, TaskScannerService scanner,
        TaskMutationService mutations) => new(goals, scanner,
            new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance), mutations, registry,
            new RunLeaseService(NullLogger<RunLeaseService>.Instance), Journal(goals, registry));

    private GoalJournal Journal(GoalService goals, ProjectRegistry registry) => new(goals,
        new StudioDecisionStore(Config(), registry), new MilestoneStore(Config()), new GoalJournalStore(Config()));

    private TaskMutationService Mutations(ProjectRegistry registry, TaskScannerService scanner) =>
        new(scanner, new ClientIdentityStore(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build(), NullLogger<ClientIdentityStore>.Instance),
            registry, new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);

    internal static TeamMemberActivationV1 Activation(string role)
    {
        var entry = new TeamMemberCatalogue().Find(role)!;
        var descriptor = entry.Descriptor;
        return new TeamMemberActivationV1(role, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, entry.Digest, descriptor, new(null, null, null), descriptor.Attributes,
            descriptor.Budget, descriptor.Scope, descriptor.Operations, Now.AddDays(-2).UtcDateTime, "owner",
            Now.AddDays(-1).UtcDateTime, null, null, []) { RoleId = role };
    }

    [Fact]
    public void Operational_goal_writes_keep_the_catalogued_operator_operation()
    {
        foreach (var (method, route) in new[]
                 {
                     ("POST", "/api/projects/{}/goals/{}/move"),
                     ("POST", "/api/projects/{}/goals/{}/milestones"),
                     ("PUT", "/api/projects/{}/goals/{}/milestones/{}"),
                     ("POST", "/api/projects/{}/goals/{}/milestones/{}/criteria/{}"),
                     ("POST", "/api/projects/{}/goals/{}/milestones/{}/move"),
                     ("POST", "/api/projects/{}/goals/{}/milestones/{}/reach"),
                     ("POST", "/api/projects/{}/goals/{}/milestones/{}/miss"),
                     ("PUT", "/api/projects/{}/workbenches/{}/goals"),
                 })
            Assert.Equal(OperatorOperationIds.GoalChange, OperatorOperationCatalog.ResolveWrite(method, route)?.OperationId);
        Assert.Null(OperatorOperationCatalog.ResolveWrite("PUT", "/api/projects/{}/goals/{}/governance"));
        Assert.Contains(IamPermissions.ProjectCardsWrite, IamRoles.All.Single(role => role.Id == IamRoles.OperatorAgent).Permissions);
        Assert.Equal(OperatorConfirmationLevels.Free, OperatorConfirmationLevels.Default(OperatorOperationIds.GoalChange));
    }

    // AGT-5279: a reached goal milestone proposes one chronicle milestone and links it in a second commit.
    [Fact]
    public void Reaching_a_milestone_proposes_one_chronicle_milestone_and_links_it()
    {
        var chronicle = new FakeChronicle();
        var (goals, _, _, _) = ServicesWithDocs(chronicle: chronicle);
        var owner = new StudioUser
        {
            Id = "usr_owner", Username = "owner", DisplayName = "Owner", Role = StudioRoles.Owner, PasswordHash = "",
        };
        var (key, revision) = ReachableMilestone(goals);

        var reached = goals.ReachMilestone("Project", key, "M1", new(revision), owner);

        Assert.True(reached.Success, reached.Error);
        var request = Assert.Single(chronicle.Requests);
        Assert.Equal(("Project", "Review", $"{key}/M1", "usr_owner"),
            (request.Project, request.Request.Name, request.Request.SourceRef, request.Request.ProposedBy));
        Assert.Equal($"Goal {key} \"Outcome\": milestone M1 \"Review\" reached.\n- Proof (evidence: review:1)\n- Tests",
            request.Request.Story);
        var milestone = Assert.Single(reached.Goal!.Milestones);
        Assert.Equal(("reached", "MS-1"), (milestone.State, milestone.ChronicleMilestoneId));
        Assert.Equal("MS-1", JsonNode.Parse(DataFile(key)!)!["milestones"]![0]!["chronicleMilestoneId"]!.GetValue<string>());
        // The link adds no history entry; the reach is the milestone's last entry.
        Assert.Equal("M1: Reached.", reached.Goal.History[^1].Reason);

        // A repeated reach of a linked milestone stays refused and proposes nothing.
        var again = goals.ReachMilestone("Project", key, "M1", new(null), owner);
        Assert.Equal("invalid-transition", again.ErrorCode);
        Assert.Single(chronicle.Requests);
    }

    [Fact]
    public void A_failed_chronicle_proposal_keeps_the_milestone_reached_and_a_repeated_reach_proposes_again()
    {
        var chronicle = new FakeChronicle { Next = new GoalChronicleResult(null, "project-repository-unavailable", "No repository.") };
        var (goals, _, _, _) = ServicesWithDocs(chronicle: chronicle);
        var (key, revision) = ReachableMilestone(goals);

        var reached = goals.ReachMilestone("Project", key, "M1", new(revision), null);

        Assert.True(reached.Success, reached.Error);
        var milestone = Assert.Single(reached.Goal!.Milestones);
        Assert.Equal(("reached", null), (milestone.State, milestone.ChronicleMilestoneId));
        var failure = reached.Goal.History[^1];
        Assert.Equal(("reached", "reached", "Operator"), (failure.From, failure.To, failure.Actor));
        Assert.Equal("M1: Chronicle milestone not proposed (project-repository-unavailable): No repository.", failure.Reason);
        Assert.Equal("M1: Reached.", reached.Goal.History[^2].Reason);

        // A thrown failure is recorded the same way.
        chronicle.Throw = true;
        var thrown = goals.ReachMilestone("Project", key, "M1", new(null), null);
        Assert.True(thrown.Success, thrown.Error);
        Assert.Equal("M1: Chronicle milestone not proposed (proposal-failed): store down", thrown.Goal!.History[^1].Reason);
        Assert.Equal("reached", thrown.Goal.Milestones[0].State);

        // A stale revision refuses the retry; the current one proposes again with the same source.
        chronicle.Throw = false;
        chronicle.Next = new GoalChronicleResult("MS-4");
        Assert.Equal("stale-revision", goals.ReachMilestone("Project", key, "M1", new(revision), null).ErrorCode);
        var retried = goals.ReachMilestone("Project", key, "M1", new(thrown.Goal.Revision), null);
        Assert.True(retried.Success, retried.Error);
        Assert.Equal("MS-4", retried.Goal!.Milestones[0].ChronicleMilestoneId);
        Assert.Equal(3, chronicle.Requests.Count);
        Assert.All(chronicle.Requests, call => Assert.Equal($"{key}/M1", call.Request.SourceRef));
        // The proposal names who reached the milestone, not who retried.
        Assert.All(chronicle.Requests, call => Assert.Equal("Operator", call.Request.ProposedBy));
    }

    private static readonly StudioUser Owner = new()
    {
        Id = "usr_owner", Username = "owner", DisplayName = "Owner", Role = StudioRoles.Owner, PasswordHash = "",
    };

    private static GoalView Done(GoalWriteResult result) =>
        result.Success ? result.Goal! : throw new InvalidOperationException($"{result.ErrorCode}: {result.Error}");

    /// <summary>An active Outcome with milestones M1 to M<paramref name="milestones"/> without criteria.</summary>
    private static string ActiveOutcome(GoalService goals, int milestones, string? key = null)
    {
        key ??= CreateOutcome(goals);
        for (var index = 1; index <= milestones; index++)
            Done(goals.AddMilestone("Project", key, new($"Step {index}", $"2027-01-0{index}", [], null), null));
        Done(goals.Move("Project", key, new() { To = "active", Reason = "Start." }));
        return key;
    }

    // AGT-5558: reaching the last milestone achieves the Outcome in the same commit.
    [Fact]
    public void Reaching_the_last_milestone_achieves_the_active_outcome_in_the_same_commit()
    {
        var (goals, _, _) = Services();
        var key = ActiveOutcome(goals, milestones: 2);

        var first = Done(goals.ReachMilestone("Project", key, "M1", new(null), Owner));
        Assert.Equal(("active", null), (first.State, first.ArchivedAt));

        var before = _data!.Published!.CommitSha;
        var done = Done(goals.ReachMilestone("Project", key, "M2", new(first.Revision), Owner));

        Assert.Equal(("achieved", "2026-12-08T09:30:00Z", null), (done.State, done.ArchivedAt, done.Health));
        Assert.Equal(["M2: Reached.", "All milestones reached"], done.History[^2..].Select(entry => entry.Reason));
        Assert.Equal(("Studio", "active", "achieved", null),
            (done.LastStateChange!.Actor, done.LastStateChange.From, done.LastStateChange.To, done.LastStateChange.Field));
        // The goal file knows only one version between the first milestone and the achieved goal.
        Assert.NotEqual(before, _data.Published!.CommitSha);
        Assert.Equal(_data.Published.CommitSha, done.Revision);
        Assert.Equal(first.History.Length + 2, done.History.Length);
    }

    [Fact]
    public void The_chronicle_link_of_the_last_milestone_lands_on_the_achieved_outcome()
    {
        var chronicle = new FakeChronicle();
        var (goals, _, _, _) = ServicesWithDocs(chronicle: chronicle);
        var key = ActiveOutcome(goals, milestones: 1);

        var done = Done(goals.ReachMilestone("Project", key, "M1", new(null), Owner));

        Assert.Equal(("achieved", "MS-1"), (done.State, done.Milestones[0].ChronicleMilestoneId));
        Assert.Single(chronicle.Requests);
    }

    [Fact]
    public void A_missed_milestone_a_paused_outcome_and_an_outcome_without_milestones_are_not_achieved_automatically()
    {
        var (goals, _, _) = Services();
        var missed = ActiveOutcome(goals, milestones: 2);
        Done(goals.MissMilestone("Project", missed, "M1", new("No time.", null), Owner));
        Assert.Equal("active", Done(goals.ReachMilestone("Project", missed, "M2", new(null), Owner)).State);

        var paused = ActiveOutcome(goals, milestones: 1);
        Done(goals.Move("Project", paused, new() { To = "paused", Reason = "Later." }, Owner));
        Assert.Equal("paused", Done(goals.ReachMilestone("Project", paused, "M1", new(null), Owner)).State);

        var none = ActiveOutcome(goals, milestones: 0);
        Assert.Equal("active", goals.Get("Project", none)!.State);
        Assert.Equal("achieved", Done(goals.Move("Project", none, new() { To = "achieved", Reason = "Done." })).State);
    }

    [Fact]
    public void Archived_at_is_the_time_of_the_move_into_the_current_archive_state()
    {
        var clock = new FakeTimeProvider(Now);
        var (goals, _, _, _) = ServicesWithDocs(clock);
        var key = ActiveOutcome(goals, milestones: 0);
        Assert.Null(goals.Get("Project", key)!.ArchivedAt);
        string? Moved(string to, StudioUser? user = null)
        {
            clock.Advance(TimeSpan.FromDays(1));
            Done(goals.Move("Project", key, new() { To = to, Reason = "Move." }, user));
            return goals.Get("Project", key)!.ArchivedAt;
        }

        Assert.Equal("2026-12-09T09:30:00Z", Moved("achieved"));
        Assert.Equal("2026-12-10T09:30:00Z", Moved("closed"));
        Assert.Null(Moved("active", Owner));
        Assert.Equal("2026-12-12T09:30:00Z", Moved("dropped"));
    }

    [Theory]
    [InlineData("achieved")]
    [InlineData("closed")]
    public void The_owner_brings_an_archived_outcome_back_with_a_reason(string from)
    {
        var (goals, _, _) = Services();
        var key = ActiveOutcome(goals, milestones: 1);
        Done(goals.ReachMilestone("Project", key, "M1", new(null), Owner));
        if (from == "closed") Done(goals.Move("Project", key, new() { To = "closed", Reason = "Filed." }));

        Assert.Equal("owner-required", goals.Move("Project", key, new() { To = "active", Reason = "More to do." }).ErrorCode);
        Assert.Equal("owner-required", goals.Move("Project", key, new() { To = "active", Reason = "More to do." },
            Owner with { Role = StudioRoles.Operator }).ErrorCode);
        Assert.Equal("validation", goals.Move("Project", key, new() { To = "active" }, Owner).ErrorCode);
        var back = Done(goals.Move("Project", key, new() { To = "active", Reason = "More to do." }, Owner));

        Assert.Equal(("active", null, "More to do."), (back.State, back.ArchivedAt, back.LastStateChange!.Reason));
        // The next milestone achieves it again.
        Done(goals.AddMilestone("Project", key, new("Step 2", "2027-02-01", [], null), null));
        Assert.Equal("achieved", Done(goals.ReachMilestone("Project", key, "M2", new(null), Owner)).State);
    }

    [Fact]
    public void An_automatically_achieved_outcome_continues_as_a_guardrail()
    {
        var (goals, _, _) = Services();
        var key = ActiveOutcome(goals, milestones: 1);
        var achieved = Done(goals.ReachMilestone("Project", key, "M1", new(null), Owner));

        var continued = goals.ContinueAsGuardrail("Project", key, new ContinueAsGuardrailRequest
        {
            CheckWhat = "Restore test", CheckFrequency = "weekly", Threshold = "One hour", Consequence = "Fix it first.",
            Rank = 4, Reason = "Keep it.", ExpectedRevision = achieved.Revision,
        });

        Assert.Equal((key, "defined"), (Done(continued).ContinuesOutcome, continued.Goal!.State));
        Assert.Equal(("achieved", continued.Goal.Key, achieved.ArchivedAt),
            (continued.Outcome!.State, continued.Outcome.HeldAs, continued.Outcome.ArchivedAt));
    }

    [Fact]
    public void An_archived_outcome_starts_no_goal_session()
    {
        var (goals, lead, _, registry) = TeamLedProject();
        var key = ActiveOutcome(goals, milestones: 1, goals.Create("Project", TeamLedOutcome).Goal!.Key);
        var project = registry.FindByIdOrDisplayName("Project")!;
        var (_, _, scanner, _) = Core();
        var journalStore = new GoalJournalStore(Config());
        var decisions = new StudioDecisionStore(Config(), registry);
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var clock = new FakeTimeProvider(Now.AddDays(1));
        var state = new GoalStateService(goals, scanner, registry, timeline, decisions, clock, journal: journalStore);
        var runtime = new TeamMemberGoals(goals, scanner, new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance),
            Mutations(registry, scanner), registry, new RunLeaseService(NullLogger<RunLeaseService>.Instance),
            Journal(goals, registry), state, decisions);
        var now = clock.GetUtcNow().UtcDateTime;
        TeamMemberTrigger[] Triggers() => runtime.GoalTriggers(lead, [project], now, TimeZoneInfo.Utc).ToArray();
        var before = Triggers();
        Assert.NotEmpty(before);

        Done(goals.ReachMilestone("Project", key, "M1", new(null), Owner));
        Assert.Empty(Triggers());
        // A session admitted before the move finds no open goal.
        var receipt = new TeamMemberOccurrenceReceipt("session", project.WorkspaceId, lead.TeamMemberId,
            lead.RoleId!, lead.DescriptorRevision, now, now, TeamMemberOccurrenceStates.Admitted, null,
            [before[0].Ref], null) { WakeCause = before[0].Type };
        Assert.Null(runtime.OccurrenceGround(receipt, lead));
        Assert.Equal(TeamMemberClaimSkip.GoalNotOpen, runtime.OccurrenceSkip(receipt, lead));

        Done(goals.Move("Project", key, new() { To = "closed", Reason = "Filed." }));
        Assert.Empty(Triggers());
        Done(goals.Move("Project", key, new() { To = "active", Reason = "More to do." }, Owner));
        Assert.NotEmpty(Triggers());
        Done(goals.Move("Project", key, new() { To = "dropped", Reason = "Not needed." }));
        Assert.Empty(Triggers());
    }

    /// <summary>An Outcome with milestone M1 "Review" whose criteria are done; returns the key and the current revision.</summary>
    private static (string Key, string Revision) ReachableMilestone(GoalService goals)
    {
        var key = CreateOutcome(goals);
        var added = goals.AddMilestone("Project", key, new("Review", "2027-01-01", ["Proof", "Tests"], null), null);
        Assert.True(added.Success, added.Error);
        Assert.True(goals.CheckMilestoneCriterion("Project", key, "M1", "C1", new(true, "review:1", null), null).Success);
        var checkedAll = goals.CheckMilestoneCriterion("Project", key, "M1", "C2", new(true, null, null), null);
        Assert.True(checkedAll.Success, checkedAll.Error);
        return (key, checkedAll.Goal!.Revision);
    }

    private sealed class FakeChronicle : IGoalChronicle
    {
        public List<(string Project, GoalChronicleRequest Request)> Requests { get; } = [];
        public GoalChronicleResult Next { get; set; } = new("MS-1");
        public bool Throw { get; set; }

        public GoalChronicleResult Propose(string projectName, GoalChronicleRequest request)
        {
            Requests.Add((projectName, request));
            return Throw ? throw new IOException("store\ndown") : Next;
        }
    }

    private static string CreateOutcome(GoalService goals) =>
        goals.Create("Project", new CreateGoalRequest { Type = "outcome", Title = "Outcome", Owner = "product-manager" }).Goal!.Key;

    private static string CreateGuardrail(GoalService goals, int rank)
    {
        var result = goals.Create("Project", Guardrail(rank));
        Assert.True(result.Success, result.Error);
        return result.Goal!.Key;
    }

    private static CreateGoalRequest Guardrail(int rank) => new()
    {
        Type = "guardrail", Title = $"Guardrail {rank}", Owner = "quality-lead", Contributors = ["reliability-engineer"],
        CheckWhat = "Review rounds per card", CheckFrequency = "weekly", Threshold = "At most 2 rounds",
        Consequence = "Fix the cause first.", Rank = rank,
    };

    private string Descriptor(string id = "linked") => Path.Combine(_root, "docs", id, "workbench.json");

    private void WriteWorkbench(string id = "linked")
    {
        var descriptor = Descriptor(id);
        var dir = Path.GetDirectoryName(descriptor)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), "<h1>Linked</h1>");
        File.WriteAllText(descriptor, $$"""
          {"schemaVersion":1,"id":"{{id}}","title":"Linked","summary":"Question","entrypoint":"index.html","status":"active","phase":"testing","updatedAt":"2026-09-13T10:00:00Z"}
          """);
    }

    private (ProjectRegistry Registry, WorkbenchCatalogueService Catalogue, TaskScannerService Scanner, GitService Git) Core()
    {
        var config = Config();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        registry.EnsureProjectForStorage(Path.Combine(_root, ".orchestrator", "jobs"), "Project", DefaultWorkspace.Id);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        return (registry, new WorkbenchCatalogueService(scanner, registry, git, configuration: config), scanner, git);
    }

    private static readonly CreateGoalRequest TeamLedOutcome = new()
    {
        Type = "outcome", Title = "Quality improves", Owner = "product-manager",
        HumanOwner = "human-1", Team = "project", TeamLeadRole = "quality-lead",
    };

    /// <summary>The member that answers for the Outcomes these tests create with the role <c>product-manager</c>.</summary>
    private static TeamMemberActivationV1 ProductManager(ProjectRegistry registry) => Activation("product-manager") with
    {
        InstanceId = "product-instance", Name = "Pat", DisplayName = "Pat", Handle = "@pat-project",
        Place = new TeamMemberPlace(TeamMemberPlaces.Project, registry.FindByIdOrDisplayName("Project")!.Id),
    };

    internal static void WriteMembers(string folder, string workspaceId, params TeamMemberActivationV1[] members)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, workspaceId + ".json"),
            JsonSerializer.Serialize(new TeamMemberWorkspaceStateV1(1, workspaceId, members, []),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    /// <summary>The same goals after a restart that finds these members.</summary>
    private GoalService Restarted(params TeamMemberActivationV1[] members)
    {
        var clock = new FakeTimeProvider(Now);
        var (registry, catalogue, scanner, git) = Core();
        var docs = new ProjectDocsService(scanner, registry, NullLogger<ProjectDocsService>.Instance, git, catalogue);
        return new(scanner, registry, docs, new TeamMemberCatalogue(), ProjectData(registry, scanner, git), clock,
            activations: Members(registry, clock, members));
    }

    private TeamMemberActivationStore Members(ProjectRegistry registry, TimeProvider clock, params TeamMemberActivationV1[] members)
    {
        var workspaceId = registry.FindByIdOrDisplayName("Project")!.WorkspaceId;
        WriteMembers(Path.Combine(_root, "members"), workspaceId, members);
        return new(Path.Combine(_root, "members"), new TeamMemberCatalogue(),
            new AccessSecurityStore(Config(), NullLogger<AccessSecurityStore>.Instance, clock),
            id => id == workspaceId ? id : null, clock, registry.FindById);
    }

    /// <summary>A project team whose quality lead @quinn-project leads <see cref="TeamLedOutcome"/>; <c>other</c> is an Outcome without a team.</summary>
    private (GoalService Goals, TeamMemberActivationV1 Lead, string Other, ProjectRegistry Registry) TeamLedProject()
    {
        var clock = new FakeTimeProvider(Now);
        var (registry, catalogue, scanner, git) = Core();
        var project = registry.FindByIdOrDisplayName("Project")!;
        var lead = Activation("quality-lead") with
        {
            InstanceId = "quality-instance", Name = "Quinn", DisplayName = "Quinn", Handle = "@quinn-project",
            Place = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id),
        };
        var unavailable = Activation("design-lead") with
        {
            InstanceId = "design-instance", Name = "Dana", DisplayName = "Dana", Handle = "@dana-project",
            Place = lead.Place, State = TeamMemberStates.Inactive,
        };
        var activations = Members(registry, clock, lead, unavailable, ProductManager(registry));
        var docs = new ProjectDocsService(scanner, registry, NullLogger<ProjectDocsService>.Instance, git, catalogue);
        // Lives as long as the GoalService that validates team definitions through it.
        var services = new ServiceCollection().AddSingleton(activations).BuildServiceProvider();
        var data = ProjectData(registry, scanner, git, new TeamDefinitionValidator(services));
        var goals = new GoalService(scanner, registry, docs, new TeamMemberCatalogue(), data, clock, activations: activations);
        var other = CreateOutcome(goals);
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        data.Data.Write(data.Snapshot().CommitSha, new Dictionary<string, string?>
        {
            [scope.Path] = JsonSerializer.Serialize(new TeamDefinition(1, [lead.InstanceId!, unavailable.InstanceId!], [new(TeamRelation.ReportsTo, unavailable.InstanceId!, lead.InstanceId!)], []), TeamDefinition.Json),
        }, StudioDataAuthor.Studio, "Define project team");
        return (goals, lead, other, registry);
    }

    [Fact]
    public void Only_the_goal_team_lead_journals_a_team_lead_report_and_a_replay_adds_none()
    {
        var (goals, lead, other, registry) = TeamLedProject();
        var created = goals.Create("Project", TeamLedOutcome);
        Assert.True(created.Success, created.Error);
        var key = created.Goal!.Key;
        var store = new GoalJournalStore(Config());
        var journal = Journal(goals, registry);
        var project = registry.FindByIdOrDisplayName("Project")!;
        var at = Now.UtcDateTime.AddHours(1);

        // The publication path names the project by id; the route reads it by name.
        var report = journal.AppendTeamLeadReport(project.Id, key, lead.Handle!, at, "Goal report: state on-track, trend up.", ["M1"]);
        Assert.NotNull(report);
        Assert.Equal((at, lead.Handle, "team-member", GoalJournalKinds.TeamLeadReport, "Goal report: state on-track, trend up."),
            (report.At, report.Author, report.AuthorKind, report.Kind, report.Text));
        Assert.Equal(["M1"], report.Refs);
        Assert.Equal(report.Id, journal.AppendTeamLeadReport(project.Id, key, lead.Handle!, at, "Goal report: state on-track, trend up.", ["M1"])?.Id);
        Assert.Null(journal.AppendTeamLeadReport(project.Id, key, "@someone-else", at, "Not the lead.", []));
        Assert.Null(journal.AppendTeamLeadReport(project.Id, other, lead.Handle!, at, "Not this goal's lead.", []));
        Assert.Null(journal.AppendTeamLeadReport(project.Id, key, lead.Handle!, at.AddHours(1), new string('x', 4_001), []));

        var page = journal.Read("Project", key, null, GoalJournal.DefaultLimit, _ => true)!;
        Assert.Equal(report.Id, Assert.Single(page.Entries, entry => entry.Kind == GoalJournalKinds.TeamLeadReport).Id);
        Assert.Empty(store.List(project.Id, other));
    }

    [Theory]
    [InlineData("shadow", "2026-12-21T08:00:00Z", true)]
    [InlineData("active", "2026-12-21T08:00:00+00:00", true)]
    [InlineData("live", "2026-12-21T08:00:00Z", false)]
    [InlineData("shadow", "2026-12-21T08:00:00+01:00", false)]
    public void Goal_mode_and_shadow_since_are_validated(string mode, string since, bool valid)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "goals", "AGT-G1.json");
        var goal = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        goal["mode"] = mode;
        goal["shadowSince"] = since;
        Assert.Equal(valid, GoalContracts.FileError(goal.ToJsonString(), "AGT-G1") is null);
    }

    [Fact]
    public void Goal_occurrence_reports_are_shadow_journal_entries_and_feed_last_run()
    {
        var (goals, lead, other, registry) = TeamLedProject();
        var key = goals.Create("Project", TeamLedOutcome).Goal!.Key;
        Assert.True(goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Start." }).Success);
        Assert.True(goals.Move("Project", other, new MoveGoalRequest { To = "active", Reason = "Start." }).Success);
        var project = registry.FindByIdOrDisplayName("Project")!;
        var (_, _, scanner, _) = Core();
        var journalStore = new GoalJournalStore(Config());
        var decisions = new StudioDecisionStore(Config(), registry);
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var clock = new FakeTimeProvider(Now.AddDays(1));
        var state = new GoalStateService(goals, scanner, registry, timeline, decisions, clock, journal: journalStore);
        var runtime = new TeamMemberGoals(goals, scanner, new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance),
            Mutations(registry, scanner), registry, new RunLeaseService(NullLogger<RunLeaseService>.Instance),
            Journal(goals, registry), state, decisions);
        var before = DataFile(key);
        Assert.Equal("shadow", goals.Get(project.Id, key)!.Mode);
        Assert.Null(state.Status(project.Id, key)!.LastTeamLeadRunAtUtc);
        var now = clock.GetUtcNow().UtcDateTime;
        var triggers = runtime.GoalTriggers(lead, [project], now, TimeZoneInfo.Utc).ToArray();
        Assert.Contains(triggers, trigger => trigger.Type == GoalOccurrence.Daily && trigger.At.Hour == 8);
        Assert.Contains(triggers, trigger => trigger.Type == GoalOccurrence.Event);
        Assert.All(triggers, trigger => Assert.Equal(GoalOccurrence.Reference(project.Id, key), trigger.Ref));
        var response = JsonSerializer.Deserialize<TeamMemberOccurrenceResponseV1>(
            """{"assessment":"Need evidence.","intendedActions":[{"kind":"move-milestone","target":"M1","reason":"Review date"}]}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        foreach (var trigger in triggers)
        {
            var receipt = new TeamMemberOccurrenceReceipt(trigger.Type, project.WorkspaceId, lead.TeamMemberId,
                lead.RoleId!, lead.DescriptorRevision, trigger.At, now, TeamMemberOccurrenceStates.Completed, null,
                [trigger.Ref], null) { WakeCause = trigger.Type };
            var ground = runtime.OccurrenceGround(receipt, lead);
            Assert.NotNull(ground);
            var id = runtime.PublishOccurrence(lead, ground, response, now);
            Assert.Equal(id, runtime.PublishOccurrence(lead, ground, response, now));
            now = now.AddMinutes(1);
        }
        var entries = journalStore.List(project.Id, key);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal("Need evidence.\nmove-milestone M1: Review date", entry.Text));
        // The second report is one minute ahead of the status clock. The first is current.
        var status = state.Status(project.Id, key)!;
        Assert.Equal(entries[0].At, status.LastTeamLeadRunAtUtc);
        Assert.DoesNotContain(status.Reasons, reason => reason.Rule == GoalStateRules.Stalled);
        Assert.Equal(before, DataFile(key));
        Assert.Empty(journalStore.List(project.Id, other));
        Assert.Empty(decisions.ListGoal(project.Id, key));

        // AGT-5556: saved answers of a document are a decided record that names
        // its goals, so the team lead gets a goal event also without a card.
        clock.Advance(TimeSpan.FromHours(1));
        var answeredAt = clock.GetUtcNow().UtcDateTime;
        decisions.Create(StudioDecisionWriter.Source("dossier-gate", project.Id, "docs/a.html", "operation-one"), "Project",
            "Dossier gate for A", [], new StudioDecisionPlaces { GoalKeys = [key] },
            StudioDecisionWriter.Step("dossier-gate", answeredAt, "record-only", null, "Ada Owner", "owner"));
        var decided = runtime.GoalTriggers(lead, [project], answeredAt, TimeZoneInfo.Utc)
            .Single(trigger => trigger.Type == GoalOccurrence.Event);
        Assert.Equal((answeredAt, GoalOccurrence.Reference(project.Id, key)), (decided.At, decided.Ref));
    }

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = _root,
        ["WatchPaths:0:Name"] = "Project",
        ["WatchPaths:0:RootPath"] = _root,
        ["WatchPaths:0:Path"] = Path.Combine(_root, ".orchestrator", "jobs"),
        ["WorkspaceArtifacts:PushOutboxPath"] = _root + "-outbox",
    }).Build();

    private readonly AgentMessageBusStore _feed = new();
    private StudioDataRepository? _data;

    /// <summary>AGT-4983: the installation data repository that holds the goal files.</summary>
    private StudioProjectData ProjectData(ProjectRegistry registry, TaskScannerService scanner, GitService git, params IStudioDataValidator[] additionalValidators)
    {
        var config = Config();
        _data = new StudioDataRepository(config,
            [new GoalDataValidator(), new RuleDataValidator(), new GoalsAndRulesMigrationValidator(), .. additionalValidators],
            new WorkspaceArtifactPushQueue(config),
            new AgentMessageBusBridge(_feed, config, NullLogger<AgentMessageBusBridge>.Instance), registry, scanner,
            NullLogger<StudioDataRepository>.Instance);
        return new StudioProjectData(_data, registry, scanner, git, new ManagedRepositoryMutationService(git),
            NullLogger<StudioProjectData>.Instance);
    }

    private string DataPath(string key)
    {
        var project = new ProjectRegistry(Config(), NullLogger<ProjectRegistry>.Instance).FindByIdOrDisplayName("Project")!;
        return StudioProjectDataPaths.Goal(project.WorkspaceId, project.Id, key);
    }

    private string? DataFile(string key) => _data!.Read(DataPath(key)).Content;

    private static void Git(string root, string arguments)
    {
        var (_, error, code) = WorktreeRepositorySeed.RunGit(root, arguments);
        Assert.True(code == 0, error);
    }

    private (ProjectRegistry, WorkbenchCatalogueService) Catalogue()
    {
        var (registry, catalogue, _, _) = Core();
        return (registry, catalogue);
    }

    /// <summary>AGT-4976: a goal edit is a watched change; the creation of a goal is not.</summary>
    [Fact]
    public void A_goal_edit_writes_one_change_record_with_both_revisions_the_actor_and_the_changed_fields()
    {
        AgentStudio.DecisionRecords.StudioDecisionStore? store = null;
        ProjectRegistry? projects = null;
        var (goals, _, _, _) = ServicesWithDocs(versions: registry =>
        {
            projects = registry;
            return store = new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["TaskRepository"] = Path.Combine(_root, "studio") }).Build(), registry);
        });
        var created = goals.Create("Project", new CreateGoalRequest
        {
            Type = "outcome", Title = "Goals are visible", Owner = "product-manager", Measure = "Goals page lists them",
        });
        Assert.True(created.Success, created.Error);
        var id = projects!.FindByIdOrDisplayName("Project")!.Id + ":" + created.Goal!.Key;
        Assert.Empty(store!.Changes(DateTime.MinValue, DateTime.MaxValue));

        var edited = goals.Set("Project", created.Goal!.Key, new SetGoalFieldsRequest { Title = "Goals are visible everywhere" });
        Assert.True(edited.Success, edited.Error);

        var entry = Assert.Single(store.ChangeHistory(AgentStudio.DecisionRecords.StudioVersionKinds.Goal, id));
        Assert.Equal((created.Goal.Revision, edited.Goal!.Revision), (entry.Change!.BeforeVersion, entry.Change.AfterVersion));
        Assert.Equal((AgentStudio.DecisionRecords.StudioChangeActorKinds.Operator, GoalContracts.DefaultActor),
            (entry.ActorKind, entry.Actor));
        Assert.Contains("title", entry.Change.Diff.Fields);
        Assert.DoesNotContain("history", entry.Change.Diff.Fields);
        Assert.Equal(id.Split(':')[0], store.Read(entry.DecisionId)!.Project);
    }

    [Fact]
    public void The_pause_reader_submits_a_paused_outcome_as_a_fact_until_the_owner_resumes_it()
    {
        // AGT-5281: the pickup host reads the goal state through GoalService.
        var clock = new FakeTimeProvider(Now);
        var (goals, _, _, _) = ServicesWithDocs(clock);
        var owner = new StudioUser
        {
            Id = "usr_owner", Username = "owner", DisplayName = "Owner", Role = StudioRoles.Owner,
            PasswordHash = "unused", CreatedAt = Now.UtcDateTime, PasswordChangedAt = Now.UtcDateTime,
        };
        var key = CreateOutcome(goals);
        Assert.True(goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Work started." }).Success);
        var paused = goals.Move("Project", key,
            new MoveGoalRequest { To = "paused", Reason = "Focus elsewhere.", PausedUntil = "2027-01-15" }, owner);
        Assert.True(paused.Success, paused.Error);
        var reader = new GoalPauseReader(goals, clock);
        var card = new TaskInfo
        {
            Id = "card", Key = "AGT-1", State = TaskStates.Ready, ProjectName = "Project", Goal = new TaskGoalLink(key),
        };

        var fact = Assert.Single(reader.Paused("Project"));
        Assert.Equal(new AgentStudio.OrchestrationDecisions.GoalPaused(key, Now, new DateOnly(2027, 1, 15)), fact);
        var held = reader.Decide(card);
        Assert.False(held.Admit);
        Assert.Equal("goal-paused", held.Reason);
        Assert.True(reader.Decide(card with { State = TaskStates.Progress }).Admit);
        Assert.True(reader.Decide(card with { Goal = null }).Admit);

        Assert.True(goals.Move("Project", key, new MoveGoalRequest { To = "active", Reason = "Back on it." }, owner).Success);
        Assert.False(reader.Decide(card).Admit); // the pass still holds its read
        clock.Advance(GoalPauseReader.PassLifetime);
        Assert.Empty(reader.Paused("Project"));
        Assert.True(reader.Decide(card).Admit);
    }

    private (GoalService Goals, WorkbenchGoalService Links, string ShortCode) Services()
    {
        var (goals, links, shortCode, _) = ServicesWithDocs();
        return (goals, links, shortCode);
    }

    private (GoalService Goals, WorkbenchGoalService Links, string ShortCode, ProjectDocsService Docs) ServicesWithDocs(
        TimeProvider? clock = null, TeamMemberReportStore? reports = null,
        Func<ProjectRegistry, AgentStudio.DecisionRecords.StudioDecisionStore>? versions = null, IGoalChronicle? chronicle = null)
    {
        var (registry, catalogue, scanner, git) = Core();
        var docs = new ProjectDocsService(scanner, registry, NullLogger<ProjectDocsService>.Instance, git, catalogue);
        clock ??= new FakeTimeProvider(Now);
        var goals = new GoalService(scanner, registry, docs, new TeamMemberCatalogue(), ProjectData(registry, scanner, git),
            clock, reports: reports, activations: Members(registry, clock, ProductManager(registry)), versions: versions?.Invoke(registry), chronicle: chronicle);
        var shortCode = registry.FindByIdOrDisplayName("Project")!.ShortCode;
        return (goals, new WorkbenchGoalService(catalogue, goals, git), shortCode, docs);
    }
}
