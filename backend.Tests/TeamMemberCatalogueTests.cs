using System.Security.Cryptography;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The built-in team member catalogue (team member team PT-1, decisions PT-D1 and
/// PT-D12). Every <c>backend/Policies/team-members/*.team-member.json</c> validates
/// against <c>docs/app/schemas/team-member.schema.json</c> and the in-code rules,
/// the embedded catalogue matches the files, and
/// <c>revisions.lock.json</c> pins the digest of every published revision, so
/// a file whose content changed without a new <c>revision</c> fails here.
/// </summary>
public sealed class TeamMemberCatalogueTests
{
    private static readonly string[] StarterIds =
    [
        "area-warden", "budget-steward", "card-steward", "chief-of-staff", "chronicler", "cost-controller", "deployment-hosting", "design-lead", "developer", "documentation-editor", "fleet-operator", "historian", "improvement-scout", "operations-warden", "organisation", "packer", "people-partner", "performance-engineer",
        "platform", "presenter", "product-manager", "production-lead", "quality-lead", "queue-keeper", "quota-steward", "release-manager", "reliability-engineer", "review-lead", "security-officer", "steering", "surveyor",
    ];

    [Fact]
    public void The_eight_weekly_budgets_fit_in_the_default_pool()
    {
        var catalogue = new TeamMemberCatalogue();
        string[] roles = [.. AgentStudio.MorningRound.RoundTeam.Roles, "design-lead", "product-manager"];
        var total = roles.Sum(role => catalogue.Find(role)!.Descriptor.Budget.TokensPerWeek);
        Assert.Equal(3_450_000, total);
        Assert.Equal(6_000_000L, TeamMemberSchedulingService.DefaultPool(null));
        Assert.True(total <= TeamMemberSchedulingService.DefaultPool(null));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_starter_descriptor_validates_against_the_schema()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath()));
        var files = DescriptorFiles();

        Assert.Equal(StarterIds, files.Select(file => Path.GetFileName(file)[..^".team-member.json".Length]));
        foreach (var file in files)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var errors = JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement);
            Assert.True(errors.Count == 0, $"{Path.GetFileName(file)}:\n  " + string.Join("\n  ", errors));
            var descriptor = TeamMemberDescriptorJson.Parse(File.ReadAllText(file));
            Assert.Equal(Path.GetFileName(file), descriptor.Id + ".team-member.json");
            Assert.Empty(TeamMemberDescriptorValidator.Validate(descriptor, fromPolicy: true));
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void The_embedded_catalogue_is_the_set_of_descriptor_files()
    {
        var catalogue = new TeamMemberCatalogue();
        var files = DescriptorFiles().Select(file => TeamMemberDescriptorJson.Parse(File.ReadAllText(file))).ToList();

        Assert.Equal(StarterIds, catalogue.Entries.Select(entry => entry.Descriptor.Id));
        Assert.Equal(files.Select(TeamMemberDescriptorDigest.Compute), catalogue.Entries.Select(entry => entry.Digest));
        Assert.All(catalogue.Entries, entry => Assert.Matches("^sha256:[0-9a-f]{64}$", entry.Digest));
    }

    [Fact]
    public void Only_the_operations_warden_can_declare_the_scoped_tool_use_read()
    {
        var catalogue = new TeamMemberCatalogue();
        Assert.Equal("operations-warden", Assert.Single(catalogue.Entries, x =>
            x.Descriptor.Operations.Contains(OperatorOperationIds.ToolUseRead)).Descriptor.Id);
        var warden = catalogue.Find("operations-warden")!.Descriptor;
        Assert.Empty(TeamMemberDescriptorValidator.Validate(warden, fromPolicy: true));
        Assert.Contains(OperatorOperationIds.ToolUseRead, TeamMemberAutonomy.Grantable(warden, TeamMemberAutonomy.Observe));
        var other = catalogue.Find("deployment-hosting")!.Descriptor;
        var refused = other with { Operations = [.. other.Operations, OperatorOperationIds.ToolUseRead] };
        Assert.NotEmpty(TeamMemberDescriptorValidator.Validate(refused, fromPolicy: true));
        Assert.DoesNotContain(OperatorOperationIds.ToolUseRead, TeamMemberAutonomy.Grantable(refused, TeamMemberAutonomy.Decide));
    }

    [Fact]
    public void Starter_defaults_follow_the_dossier_catalogue()
    {
        var entries = new TeamMemberCatalogue().Entries.Select(entry => entry.Descriptor).ToList();

        Assert.Equal(4_820_000, entries.Sum(descriptor => descriptor.Budget.TokensPerWeek));
        Assert.Equal(["cost-controller", "deployment-hosting", "operations-warden"],
            entries.Where(descriptor => descriptor.StartsActive == true).Select(descriptor => descriptor.Id));
        Assert.Equal((23, 1, 2), (entries.Count(d => d.Kind == TeamMemberKinds.TeamMember), entries.Count(d => d.Kind == TeamMemberKinds.Presenter),
            entries.Count(d => d.Kind == TeamMemberKinds.Manager)));
        Assert.All(entries.Where(d => (d.Kind is TeamMemberKinds.TeamMember or TeamMemberKinds.Presenter) &&
            d.Id is not ("operations-warden" or CardStewardRole.Id)), d => Assert.NotNull(TeamMemberReportTemplates.Find(d.Report.Template)));
        Assert.All(entries.Where(d => d.Kind == TeamMemberKinds.Manager), d => Assert.Equal(TeamMemberAutonomy.Decide, d.Attributes.Autonomy));

        var warden = entries.Single(descriptor => descriptor.Id == "operations-warden");
        Assert.Contains("tool-use.outlier", warden.Triggers);
        Assert.Contains("tool-use.outlier", warden.Alarms!);
        Assert.Equal(("2027.1.2", "operations", (string?)null, "high"),
            (warden.Revision, warden.Aspect, warden.Model.CapabilityClass, warden.Model.Thinking));
        Assert.Equal(new TeamMemberBudgetV1(200_000, 13, 6, 3, 15, 1), warden.Budget);
        Assert.Equal(("P1D", "06:30", "P7D"), (warden.Cadence.Report, warden.Cadence.DueAtLocal, warden.Cadence.Window));
        Assert.Equal(["backups=35", "credentials=20", "exposure=15", "patch-level=10", "tool-use=20"],
            warden.Attributes.Focus!.Select(pair => $"{pair.Key}={pair.Value}"));
        Assert.Equal("P7D", warden.Cadence.Investigation);
        Assert.Contains("runs.tool-use", warden.Scope.Areas);
        Assert.Contains("skill.required-missing:80", warden.Floors);
        Assert.Contains("tool-use.timeout-rerun>10%:70", warden.Floors);
        Assert.Contains("tool-use.finding-not-improved:60", warden.Floors);
        Assert.Equal(new RoleSkillDeclaration("task-procedure", "studio/tool-use-inspection", "^1.0.0", Required: true),
            Assert.Single(warden.Skills!));
        Assert.Subset(warden.Floors.ToHashSet(), new HashSet<string>
        {
            "backup.none-scheduled:95", "backup.last-good-age>48h:90", "credential.expired:95", "restore-test.age>35d:70",
            "escrow.unconfirmed:85",
        });
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Deployment_hosting_only_uses_catalogued_triggers_and_proposal_authority()
    {
        var descriptor = new TeamMemberCatalogue().Find("deployment-hosting")!.Descriptor;
        Assert.Equal("Deployment and hosting", descriptor.Title);
        Assert.Equal(["installation", "workspace", "project"], descriptor.Places);
        Assert.Equal(["PROJ-002"], descriptor.Scope.Projects);
        Assert.Equal("destination", descriptor.ProjectPlacementScope);
        Assert.True(descriptor.StartsActive);
        Assert.Equal("P1D", descriptor.Cadence.Report);
        Assert.Contains(OperatorDecisionTypes.DeployCompleted, descriptor.Triggers);
        Assert.All(descriptor.Triggers, trigger => Assert.Contains(trigger, OperatorDecisionTypes.All));
        Assert.Equal([OperatorOperationIds.Observe, .. OperatorOperationIds.TeamMemberPublish], descriptor.Operations);
        Assert.Equal(descriptor.Operations, TeamMemberAutonomy.Grantable(descriptor, descriptor.Attributes.Autonomy));

        using var policy = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(),
            "deployment-hosting.grants.v1.json")));
        var root = policy.RootElement;
        Assert.Equal(["grants", "role", "schemaVersion"], root.EnumerateObject().Select(field => field.Name).Order());
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(descriptor.Id, root.GetProperty("role").GetString());
        var grants = root.GetProperty("grants").EnumerateArray().ToArray();
        Assert.Equal(descriptor.Operations, grants.Select(grant => grant.GetProperty("operation").GetString()));
        Assert.All(grants, grant =>
        {
            Assert.Equal(["operation", "target", "tier"], grant.EnumerateObject().Select(field => field.Name).Order());
            var operation = Assert.IsType<OperatorOperation>(OperatorOperationCatalog.Find(grant.GetProperty("operation").GetString()));
            Assert.Equal(OperatorScopeKinds.Workspace, operation.ScopeKind);
            Assert.Equal(operation.Tier.ToString(), grant.GetProperty("tier").GetString());
        });
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Platform_manifest_is_workspace_only_and_grants_only_evidence_and_proposals()
    {
        var descriptor = new TeamMemberCatalogue().Find(PlatformRole.Id)!.Descriptor;
        Assert.Equal([TeamMemberPlaces.Workspace], descriptor.Places);
        Assert.Equal(1, descriptor.MaxPerPlace);
        Assert.False(descriptor.StartsActive);
        Assert.Equal("P7D", descriptor.Cadence.Report);
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(),
            "docs", "app", "schemas", "team-member-grants.schema.json")));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(),
            "platform.grants.v1.json")));
        var root = manifest.RootElement;
        Assert.Empty(JsonSchemaSubsetValidator.Validate(schema.RootElement, root));
        Assert.Equal(descriptor.Id, root.GetProperty("role").GetString());
        var grants = root.GetProperty("grants").EnumerateArray().ToArray();
        Assert.Equal([OperatorOperationIds.Observe, .. OperatorOperationIds.TeamMemberPublish],
            TeamMemberAutonomy.Grantable(descriptor, descriptor.Attributes.Autonomy));
        Assert.Equal(descriptor.Operations, grants.Select(grant => grant.GetProperty("operation").GetString()));
        Assert.All(grants, grant =>
        {
            var operation = Assert.IsType<OperatorOperation>(OperatorOperationCatalog.Find(grant.GetProperty("operation").GetString()));
            Assert.Equal(OperatorScopeKinds.Workspace, operation.ScopeKind);
            Assert.Equal(operation.Tier.ToString(), grant.GetProperty("tier").GetString());
        });
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Release_manager_alone_holds_the_deploy_start_right()
    {
        var catalogue = new TeamMemberCatalogue();
        var manager = catalogue.Find(ReleaseManagerRole.Id)!.Descriptor;
        Assert.Equal(("Release manager", 1, "destination"), (manager.Title, manager.MaxPerPlace, manager.ProjectPlacementScope));
        Assert.Contains(ReleaseManagerRole.KnowledgeArea, manager.Scope.Areas);
        Assert.Contains("Document every deploy, also failed and rolled back ones, within 30 minutes after it ends", manager.Charter);
        Assert.NotNull(TeamMemberReportTemplates.Find(manager.Report.Template));
        Assert.Equal([OperatorOperationIds.Observe, .. OperatorOperationIds.TeamMemberPublish, OperatorOperationIds.StageDeploy, OperatorOperationIds.DeployRecord],
            manager.Operations);
        Assert.Equal(manager.Operations, TeamMemberAutonomy.Grantable(manager, TeamMemberAutonomy.Propose));
        Assert.DoesNotContain(OperatorOperationIds.StageDeploy, TeamMemberAutonomy.Grantable(manager, TeamMemberAutonomy.Observe));
        Assert.Equal(manager.Operations, GrantOperations("release-manager.grants.v1.json", manager));

        var hosting = catalogue.Find("deployment-hosting")!.Descriptor;
        Assert.Empty(GrantOperations("deployment-hosting.grants.v1.json", hosting)
            .Intersect(ReleaseManagerRole.DeployStartOperations));
        Assert.Empty(hosting.Operations.Intersect(ReleaseManagerRole.DeployStartOperations));
        Assert.Contains("no right to start a deploy run", hosting.Charter, StringComparison.Ordinal);
        foreach (var operation in ReleaseManagerRole.DeployStartOperations)
            Assert.Contains("only the Release manager starts deploy runs.",
                TeamMemberDescriptorValidator.Validate(hosting with { Operations = [.. hosting.Operations, operation] }));

        static IReadOnlyList<string?> GrantOperations(string file, TeamMemberDescriptorV1 descriptor)
        {
            using var policy = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(), file)));
            var root = policy.RootElement;
            Assert.Equal(["grants", "role", "schemaVersion"], root.EnumerateObject().Select(field => field.Name).Order());
            Assert.Equal(descriptor.Id, root.GetProperty("role").GetString());
            var grants = root.GetProperty("grants").EnumerateArray().ToArray();
            Assert.All(grants, grant =>
            {
                Assert.Equal(["operation", "target", "tier"], grant.EnumerateObject().Select(field => field.Name).Order());
                var operation = Assert.IsType<OperatorOperation>(OperatorOperationCatalog.Find(grant.GetProperty("operation").GetString()));
                Assert.Equal(operation.Tier.ToString(), grant.GetProperty("tier").GetString());
            });
            return grants.Select(grant => grant.GetProperty("operation").GetString()).ToArray();
        }
    }

    [Fact]
    public void Department_roles_use_the_shared_template_at_a_project_place()
    {
        var catalogue = new TeamMemberCatalogue();
        foreach (var id in new[] { "cost-controller", "quality-lead", "reliability-engineer", "security-officer",
                     "design-lead", "documentation-editor", "product-manager", "production-lead", "review-lead", "performance-engineer" })
        {
            var role = catalogue.Find(id)!.Descriptor;
            Assert.True(role.AllowsPlace(TeamMemberPlaces.Project));
            Assert.Equal(DepartmentReport.Template, role.Report.Template);
        }
        var quality = catalogue.Find("quality-lead")!.Descriptor;
        Assert.DoesNotContain(quality.Scope.Areas, area => area.StartsWith("review.", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Descriptor_categories_follow_token_economy()
    {
        var descriptor = WardenFromFile();
        foreach (var category in Enum.GetNames<TokenEconomy.CapabilityTier>())
            Assert.Empty(TeamMemberDescriptorValidator.Validate(
                descriptor with { Model = descriptor.Model with { CapabilityClass = category } }, fromPolicy: true));
        Assert.Contains(TeamMemberDescriptorValidator.Validate(
            descriptor with { Model = descriptor.Model with { CapabilityClass = "balanced" } }),
            error => error.StartsWith("model", StringComparison.Ordinal));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("PT0M", "batch.red", "cadence.minGap")]
    [InlineData("PT30M", "batch red", "alarms")]
    public void Schema_and_validator_enforce_the_wake_fields(string gap, string alarm, string invalidField)
    {
        var warden = WardenFromFile();
        var changed = warden with { Skills = null, Cadence = warden.Cadence with { MinGap = gap }, Alarms = [alarm] };
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath()));
        var document = JsonSerializer.SerializeToElement(changed, TeamMemberDescriptorJson.Options);
        Assert.Contains(JsonSchemaSubsetValidator.Validate(schema.RootElement, document),
            error => error.Contains("$." + invalidField, StringComparison.Ordinal));
        Assert.Contains(TeamMemberDescriptorValidator.Validate(changed),
            error => error.StartsWith(invalidField, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void The_schema_and_the_validator_refuse_the_same_broken_descriptor()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath()));
        var warden = WardenFromFile();
        var broken = warden with { Charter = new string('x', 601), Kind = "robot" };

        var schemaErrors = JsonSchemaSubsetValidator.Validate(schema.RootElement,
            JsonSerializer.SerializeToElement(broken, TeamMemberDescriptorJson.Options));
        Assert.Contains(schemaErrors, error => error.StartsWith("$.charter:", StringComparison.Ordinal));
        Assert.Contains(schemaErrors, error => error.StartsWith("$.kind:", StringComparison.Ordinal));
        var errors = TeamMemberDescriptorValidator.Validate(broken);
        Assert.Contains(errors, error => error.StartsWith("charter", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.StartsWith("kind", StringComparison.Ordinal));
        Assert.Throws<JsonException>(() => TeamMemberDescriptorJson.Parse(
            File.ReadAllText(Path.Combine(TeamMembersFolder(), "operations-warden.team-member.json")).Replace("\"kind\"", "\"kinds\"")));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Built_in_developer_role_declares_its_skills_and_is_revision_locked()
    {
        var role = AgentRoleDescriptorJson.ReadBuiltIn<DeveloperRoleDescriptorV1>("developer");
        Assert.Equal("developer", role.Id);
        Assert.Equal("developer", role.Kind);
        Assert.Equal("Implement one card in its worktree and deliver a verified result.", role.Charter);
        Assert.Equal(new[]
        {
            new RoleSkillDeclaration("area-best-practice", "studio/angular", "^1.0.0"),
            new RoleSkillDeclaration("area-best-practice", "studio/dotnet", "^1.0.0"),
            new RoleSkillDeclaration("area-best-practice", "studio/design", "^1.0.0"),
        }, role.Skills);
        var memberRole = new TeamMemberCatalogue().Find(role.Id)!.Descriptor;
        Assert.Equal(role.Skills!.ToArray(), memberRole.Skills!.ToArray());
        Assert.Equal(role.Charter, memberRole.Charter);
        Assert.Equal(0, memberRole.Budget.SessionsPerWeek);

        var bytes = File.ReadAllBytes(Path.Combine(TeamMembersFolder(), "developer.role.v1.json"));
        using var locked = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(), "revisions.lock.json")));
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)),
            locked.RootElement.GetProperty("policyRevisions").GetProperty("developer.role").GetProperty(role.Revision).GetString());
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Design_lead_declares_the_design_skill_and_old_descriptors_may_omit_skills()
    {
        var catalogue = new TeamMemberCatalogue();
        Assert.Equal(new RoleSkillDeclaration("area-best-practice", "studio/design", "^1.0.0"),
            Assert.Single(catalogue.Find("design-lead")!.Descriptor.Skills!));
        var legacy = WardenFromFile() with { Skills = null };
        Assert.False(JsonSerializer.SerializeToElement(legacy, TeamMemberDescriptorJson.Options)
            .TryGetProperty("skills", out _));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("procedure", "studio/design", "^1.0.0", "kind")]
    [InlineData("task-procedure", "design", "^1.0.0", "id")]
    [InlineData("task-procedure", "studio/design", "one", "version")]
    [InlineData("task-procedure", "studio/design", "^01.0.0", "version")]
    [InlineData("task-procedure", "studio/design", "1.x.2", "version")]
    [InlineData("task-procedure", "studio/design", "^1.0.0 ||", "version")]
    public void Role_readers_reject_an_invalid_skill(string kind, string id, string version, string field)
    {
        var skills = new[] { new RoleSkillDeclaration(kind, id, version) };
        AssertRejectedByDescriptorReaders(skills, $"skills[0].{field}");
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Role_readers_reject_duplicate_skill_ids_even_with_a_different_kind_or_range()
    {
        RoleSkillDeclaration[] skills =
        [
            new("area-best-practice", "studio/design", "^1.0.0"),
            new("role-knowledge", "studio/design", "~2.0.0"),
        ];
        AssertRejectedByDescriptorReaders(skills, "skills[1].id duplicates skill id");
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("1.2.x")]
    [InlineData(">= 1.0.0-rc.1 <2.0.0 || ^3")]
    [InlineData("1.2 - 2.3")]
    [InlineData("*")]
    public void Accepts_supported_semantic_version_ranges(string range)
    {
        var descriptor = WardenFromFile() with { Skills = [new("role-knowledge", "studio/example", range)] };
        Assert.Empty(TeamMemberDescriptorValidator.Validate(descriptor));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Only_shipped_policies_can_require_a_skill()
    {
        var skill = new RoleSkillDeclaration("role-knowledge", "studio/example", "^1.0.0", Required: true);
        var descriptor = WardenFromFile() with { Skills = [skill] };
        var json = JsonSerializer.SerializeToElement(descriptor, TeamMemberDescriptorJson.Options);
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath()));
        Assert.Empty(JsonSchemaSubsetValidator.Validate(schema.RootElement, json));
        var parsed = TeamMemberDescriptorJson.Parse(json.GetRawText());
        var policy = new TeamMemberCatalogue([parsed], fromPolicy: true);
        Assert.True(Assert.Single(policy.Find(parsed.Id)!.Descriptor.Skills!).Required);
        Assert.Contains("skills[0].required", Assert.Throws<InvalidOperationException>(() => new TeamMemberCatalogue([parsed])).Message);

        var role = new AgentRoleDescriptorV1(1, "developer") { Skills = [skill] };
        var roleJson = JsonSerializer.SerializeToElement(role, TeamMemberDescriptorJson.Options);
        Assert.True(Assert.Single(AgentRoleDescriptorJson.Read<AgentRoleDescriptorV1>(roleJson, fromPolicy: true).Skills!).Required);
        AssertRejectedByDescriptorReaders([skill], "skills[0].required");
    }

    [Fact]
    public void Optional_skills_preserve_the_old_wire_form_and_digest()
    {
        var role = new TeamMemberCatalogue().Find("design-lead")!;
        var json = JsonSerializer.Serialize(role.Descriptor, TeamMemberDescriptorJson.Options);
        Assert.DoesNotContain("\"required\"", json);
        var explicitFalse = json.Replace("\"skills\":[{", "\"skills\":[{\"required\":false,", StringComparison.Ordinal);
        Assert.NotEqual(json, explicitFalse);
        var parsed = TeamMemberDescriptorJson.Parse(explicitFalse);
        Assert.False(Assert.Single(parsed.Skills!).Required);
        Assert.Empty(TeamMemberDescriptorValidator.Validate(parsed));
        Assert.Equal(role.Digest, TeamMemberDescriptorDigest.Compute(parsed));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_required_skill_of_a_shipped_descriptor_fits_the_session_skill_budget()
    {
        // AGT-5768: a required skill reaches every team member session within a 3,000 estimated-token
        // budget. A shipped required declaration whose installed package exceeds it would starve a
        // session of its other content, so it must never ship.
        var installed = AgentStudio.Runner.RunSkillSelector.InstalledPackages();
        var required = new TeamMemberCatalogue().Entries
            .SelectMany(entry => (entry.Descriptor.Skills ?? [])
                .Where(skill => skill.Required).Select(skill => (entry.Descriptor.Id, skill.Id)))
            .ToArray();
        foreach (var (roleId, skillId) in required)
        {
            var package = Assert.Single(installed, p => p.Sidecar?.Id == skillId);
            Assert.True(package.Bundle is { Length: > 0 }, $"{roleId}'s required skill {skillId} has no delivered text.");
            var tokens = AgentStudio.Runner.IntakeRunner.EstimateTokens(package.Bundle!.Length);
            Assert.True(tokens <= AgentStudio.OrchestrationDecisions.TeamMemberSkillPolicy.Budget,
                $"{roleId}'s required skill {skillId} is {tokens} estimated tokens, over the " +
                $"{AgentStudio.OrchestrationDecisions.TeamMemberSkillPolicy.Budget}-token session skill budget.");
        }
    }

    private static void AssertRejectedByDescriptorReaders(RoleSkillDeclaration[] skills, string field)
    {
        var teamMember = WardenFromFile() with { Skills = skills };
        var teamMemberJson = JsonSerializer.Serialize(teamMember, TeamMemberDescriptorJson.Options);
        var parsed = TeamMemberDescriptorJson.Parse(teamMemberJson);
        Assert.Contains(TeamMemberDescriptorValidator.Validate(parsed), error => error.StartsWith(field, StringComparison.Ordinal));

        var role = new AgentRoleDescriptorV1(1, "developer") { Skills = skills };
        var roleJson = JsonSerializer.SerializeToElement(role, TeamMemberDescriptorJson.Options);
        Assert.Contains(field, Assert.Throws<JsonException>(() => AgentRoleDescriptorJson.Read<AgentRoleDescriptorV1>(roleJson)).Message);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void Every_descriptor_revision_is_recorded_with_its_digest()
    {
        var descriptors = DescriptorFiles().Select(file => TeamMemberDescriptorJson.Parse(File.ReadAllText(file)));
        var violations = RevisionViolations(LockedRevisions(), descriptors);
        Assert.True(violations.Count == 0, string.Join("\n", violations));
    }

    [Theory]
    [Trait("Category", "Guard")]
    [InlineData("role")]
    [InlineData("grants")]
    public void Steering_policy_revisions_are_locked(string kind)
    {
        using var locked = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(), "revisions.lock.json")));
        using var shipped = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(), $"steering.{kind}.v1.json")));
        var revision = shipped.RootElement.GetProperty("revision").GetString()!;
        var digest = kind == "role" ? SteeringPolicy.Role.Digest : SteeringPolicy.Grants.Digest;
        Assert.Equal(locked.RootElement.GetProperty("policyRevisions").GetProperty($"steering.{kind}")
            .GetProperty(revision).GetString(), digest);
        if (kind == "grants")
        {
            Assert.Equal("GP-D8 B", shipped.RootElement.GetProperty("decision").GetString());
            Assert.Empty(shipped.RootElement.GetProperty("t2Grants").EnumerateArray());
        }
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void A_content_change_without_a_new_revision_fails_the_revision_check()
    {
        var locked = LockedRevisions();
        var warden = WardenFromFile();

        var unversioned = warden with { Charter = warden.Charter + " Also watch the weather." };
        Assert.Contains(RevisionViolations(locked, [unversioned]),
            violation => violation.Contains("changed without a new revision", StringComparison.Ordinal));

        var current = warden.Revision.Split('.');
        var revision = $"{current[0]}.{current[1]}.{int.Parse(current[2]) + 1}";
        var versioned = unversioned with { Revision = revision };
        var pending = Assert.Single(RevisionViolations(locked, [versioned]));
        Assert.Contains("is not recorded", pending, StringComparison.Ordinal);
        var recorded = locked.ToDictionary(pair => pair.Key, pair => pair.Value);
        recorded[warden.Id] = new Dictionary<string, string>(locked[warden.Id])
        {
            [revision] = TeamMemberDescriptorDigest.Compute(versioned),
        };
        Assert.Empty(RevisionViolations(recorded, [versioned]));

        Assert.Contains("must be newer", Assert.Single(RevisionViolations(locked, [versioned with { Revision = "2026.10.7" }])),
            StringComparison.Ordinal);
        // Formatting and key order are not content: the digest reads the values only.
        Assert.Equal(TeamMemberDescriptorDigest.Compute(warden),
            TeamMemberDescriptorDigest.Compute(TeamMemberDescriptorJson.Parse(JsonSerializer.Serialize(warden, TeamMemberDescriptorJson.Options))));
    }

    /// <summary>
    /// A file's revision must be locked with exactly its digest. A new revision
    /// must be newer than every locked one and is added to the lock in the same
    /// change; the lock only grows.
    /// </summary>
    internal static IReadOnlyList<string> RevisionViolations(
        IReadOnlyDictionary<string, Dictionary<string, string>> locked, IEnumerable<TeamMemberDescriptorV1> descriptors)
    {
        var violations = new List<string>();
        foreach (var descriptor in descriptors)
        {
            var digest = TeamMemberDescriptorDigest.Compute(descriptor);
            var entry = $"\"{descriptor.Id}\": {{ \"{descriptor.Revision}\": \"{digest}\" }}";
            if (!locked.TryGetValue(descriptor.Id, out var revisions))
            {
                violations.Add($"{descriptor.Id}: revision {descriptor.Revision} is not recorded in revisions.lock.json; add {entry}.");
                continue;
            }
            if (revisions.TryGetValue(descriptor.Revision, out var lockedDigest))
            {
                if (lockedDigest != digest)
                    violations.Add($"{descriptor.Id}: content changed without a new revision; {descriptor.Revision} is locked as "
                        + $"{lockedDigest}, the file now hashes to {digest}. Raise 'revision' and lock the new one.");
                continue;
            }
            var newest = revisions.Keys.MaxBy(RevisionKey)!;
            violations.Add(RevisionKey(descriptor.Revision).CompareTo(RevisionKey(newest)) > 0
                ? $"{descriptor.Id}: revision {descriptor.Revision} is not recorded in revisions.lock.json; add \"{descriptor.Revision}\": \"{digest}\"."
                : $"{descriptor.Id}: revision {descriptor.Revision} must be newer than the locked {newest}.");
        }
        return violations;
    }

    private static (int, int, int) RevisionKey(string revision)
    {
        var parts = revision.Split('.').Select(int.Parse).ToArray();
        return (parts[0], parts[1], parts[2]);
    }

    private static IReadOnlyDictionary<string, Dictionary<string, string>> LockedRevisions()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(), "revisions.lock.json")));
        return document.RootElement.GetProperty("revisions").EnumerateObject().ToDictionary(
            teamMember => teamMember.Name,
            teamMember => teamMember.Value.EnumerateObject().ToDictionary(revision => revision.Name, revision => revision.Value.GetString()!));
    }

    private static TeamMemberDescriptorV1 WardenFromFile()
        => TeamMemberDescriptorJson.Parse(File.ReadAllText(Path.Combine(TeamMembersFolder(), "operations-warden.team-member.json")));

    private static IReadOnlyList<string> DescriptorFiles()
        => Directory.GetFiles(TeamMembersFolder(), "*.team-member.json").Order(StringComparer.Ordinal).ToList();

    private static string TeamMembersFolder() => Path.Combine(RepoRoot(), "backend", "Policies", "team-members");

    private static string SchemaPath() => Path.Combine(RepoRoot(), "docs", "app", "schemas", "team-member.schema.json");

    private static string RepoRoot() => AgentStudio.TestSupport.RepositoryRoot.Find();
}
