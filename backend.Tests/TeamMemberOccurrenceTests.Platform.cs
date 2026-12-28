using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberOccurrenceTests
{
    [Theory]
    [InlineData("clusters/hosting/infrastructure/k3s/upgrade.yaml", null)]
    [InlineData("clusters/hosting/apps/family/release.env", "platform-owner-approval-required")]
    [InlineData("clusters/prod/studio/release.env", "platform-owner-approval-required")]
    [InlineData("clusters/hosting/infrastructure/../apps/family/release.env", "platform-environment-path-refused")]
    [InlineData("clusters/hosting/infrastructure\\apps\\family\\release.env", "platform-environment-path-refused")]
    [InlineData("clusters/hosting/flux-system/gotk-sync.yaml", "platform-environment-path-refused")]
    public void Platform_grant_checks_every_environment_proposal_path(string path, string? error)
    {
        var activation = Platform();
        var proposal = EnvironmentProposal("clusters/hosting/infrastructure/capacity.yaml", path);
        Assert.Equal(error, ValidatePlatform(activation, proposal));
        Assert.Equal("team-member-operation-not-granted", ValidatePlatform(activation with { Operations = [] },
            EnvironmentProposal("clusters/hosting/infrastructure/capacity.yaml")));
    }

    [Fact]
    public void Platform_application_proposal_requires_the_owners_exact_approval_after_restart()
    {
        var activation = Platform();
        var proposal = EnvironmentProposal("clusters/hosting/apps/family/release.env",
            "clusters/hosting/infrastructure/capacity.yaml");
        var request = proposal with
        {
            Kind = TeamMemberItemKinds.DecisionRequest,
            Options = [PlatformRole.ApproveChange, PlatformRole.DeclineChange],
            RecommendedOption = PlatformRole.ApproveChange,
            DeadlineUtc = Now.AddDays(1),
        };
        Assert.Null(ValidatePlatform(activation, request));
        var items = new TeamMemberItemStore(_root);
        var open = items.Upsert("main", activation.TeamMemberId, PlatformRole.Id, "first", request, 0, Now);
        Assert.Equal("platform-owner-approval-required", ValidatePlatform(activation, proposal, open));
        Assert.NotNull(items.RecordDecision("main", open.Id, TeamMemberProposalLifecycle.Accepted, "Reviewed", Now, actor: "owner"));
        var approved = Assert.Single(new TeamMemberItemStore(_root).List("main"));
        TeamMemberItemV1 Chosen(string option) => approved with
            { DecisionOutcome = approved.DecisionOutcome! with { ChosenOption = option } };
        Assert.Null(ValidatePlatform(activation, proposal, Chosen(PlatformRole.ApproveChange)));
        Assert.Equal("platform-owner-approval-required", ValidatePlatform(activation, proposal, Chosen(PlatformRole.DeclineChange)));
        Assert.Null(ValidatePlatform(activation, proposal with { EnvironmentPaths = proposal.EnvironmentPaths!.Reverse().ToArray() }, approved));
        Assert.Equal("platform-owner-approval-required", ValidatePlatform(activation,
            proposal with { Body = "Change the image digest again." }, approved));
        Assert.Equal("platform-owner-approval-required", ValidatePlatform(activation,
            proposal with { EnvironmentPaths = ["clusters/hosting/apps/family/backup.yaml"] }, approved));
        Assert.Equal("platform-owner-approval-required", ValidatePlatform(activation with { TeamMemberId = "other-platform" },
            proposal, approved));
    }

    [Fact]
    public void Environment_proposals_require_platform_workspace_placement_and_scope()
    {
        var proposal = EnvironmentProposal("clusters/hosting/infrastructure/k3s/upgrade.yaml");
        var activation = Platform();
        Assert.Equal("platform-environment-target-invalid", ValidatePlatform(Warden() with { Scope = activation.Scope }, proposal));
        Assert.Equal("platform-environment-target-invalid", ValidatePlatform(activation with
            { Place = new(TeamMemberPlaces.Project, "PROJ-001") }, proposal));
        Assert.Equal("platform-environment-path-refused", ValidatePlatform(activation with
            { Scope = activation.Scope with { ExcludedPaths = ["clusters/hosting/infrastructure/k3s"] } }, proposal));
    }

    [Fact]
    public void Platform_repair_cards_need_infrastructure_evidence_and_a_dossier()
    {
        var activation = Platform();
        var proposal = EnvironmentProposal("clusters/hosting/infrastructure/k3s/upgrade.yaml") with
        {
            EnvironmentPaths = null, DossierKey = "AGT-1", DossierSection = "plan",
            DraftCard = true, DraftTitle = "Repair the hosting cluster", DraftPrompt = "Review the k3s upgrade plan.",
            Evidence = [new("change-evidence", true), new("dossier:AGT-1")],
        };
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!, "main",
            activation.DescriptorRevision, activation.DescriptorDigest,
            [new("change-evidence", "card", null, 0, "Review the k3s upgrade plan.", true) { Area = PlatformRole.Area },
             new("dossier:AGT-1", "dossier", null, 0, "Hosting cluster repair plan", false) { Area = PlatformRole.Area }], []);
        Assert.Null(TeamMemberOutputValidator.Validate(new([proposal]), grounds, activation, [], [], [], Now));
        Assert.Equal("platform-repair-evidence-required", TeamMemberOutputValidator.Validate(
            new([proposal with { Evidence = [new("dossier:AGT-1")] }]), grounds, activation, [], [], [], Now));
        Assert.Equal("proposal-schema-invalid", TeamMemberOutputValidator.Validate(
            new([proposal with { DossierKey = null }]), grounds, activation, [], [], [], Now));
    }

    private static string? ValidatePlatform(TeamMemberActivationV1 activation, TeamMemberItemDraftV1 item,
        params TeamMemberItemV1[] prior)
    {
        var grounds = new TeamMemberGroundsV1(1, "key", activation.TeamMemberId, activation.RoleId!, "main",
            activation.DescriptorRevision, activation.DescriptorDigest,
            [new("change-evidence", "card", null, 0, "A new immutable image digest is available.", true)], []);
        return TeamMemberOutputValidator.Validate(new([item]), grounds, activation, prior, [], [], Now);
    }

    private static TeamMemberItemDraftV1 EnvironmentProposal(params string[] paths) =>
        new(TeamMemberItemKinds.Proposal, "Advance the pinned version",
            "Update the pinned version to the reviewed revision. With no approval, nothing changes.",
            null, [new("change-evidence", true)], 4, 3, 0.8, "version-change", Area: PlatformRole.Area)
        { EnvironmentPaths = paths };

    private static TeamMemberActivationV1 Platform()
    {
        var descriptor = new TeamMemberCatalogue().Find(PlatformRole.Id)!.Descriptor;
        return Warden() with
        {
            TeamMemberId = descriptor.Id, RoleId = descriptor.Id, Descriptor = descriptor,
            DescriptorRevision = descriptor.Revision, DescriptorDigest = TeamMemberDescriptorDigest.Compute(descriptor),
            Scope = descriptor.Scope, Attributes = descriptor.Attributes, Operations = descriptor.Operations,
            Allowance = descriptor.Budget, Place = new(TeamMemberPlaces.Workspace, "main"),
        };
    }
}
