using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5140: every deploy run stores and returns the team member responsible for it.</summary>
public sealed partial class DeployServiceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public void Deploy_runs_store_and_return_the_responsible_team_member()
    {
        var members = new ResponsibleMembers();
        var (deploy, environments, _) = Build(responsibleMembers: members);
        CreateRelease(deploy, Artifact('a'), Head());

        // The automatic Staging run after integration names the project's Release manager.
        var automatic = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(("rm-placed", "Rhea"), (automatic.ResponsibleMemberId, automatic.ResponsibleMemberName));
        Report(deploy, environments, "stage-host", healthy: true);

        // A run the Release manager starts returns its own member id and name.
        var releaseManager = new DeployActor("team-member:rm-acting/session:s1", false)
        {
            TeamMemberWorkspaceId = "ws-1", TeamMemberId = "rm-acting",
        };
        var started = deploy.Redeploy("demo", "stage", approve: false, releaseManager);
        Assert.Equal(DeployOutcomeKind.Ok, started.Kind);
        Assert.Equal(("rm-acting", "Rosa"), (started.Value!.ResponsibleMemberId, started.Value.ResponsibleMemberName));
        var stored = Assert.Single(deploy.Deployments("demo", "stage")!, run => run.Id == started.Value.Id);
        Assert.Equal(("rm-acting", "Rosa"), (stored.ResponsibleMemberId, stored.ResponsibleMemberName));
        Report(deploy, environments, "stage-host", healthy: true);

        // A failed lookup leaves the run without a responsible member and does not refuse the deploy.
        members.Fail = true;
        var unnamed = deploy.Redeploy("demo", "stage", approve: false, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, unnamed.Kind);
        Assert.Null(unnamed.Value!.ResponsibleMemberId);
        Assert.Null(unnamed.Value.ResponsibleMemberName);
    }

    private sealed class ResponsibleMembers : IDeployResponsibleMembers
    {
        public bool Fail { get; set; }

        public DeployResponsibleMember? Resolve(string project, DeployActor actor)
        {
            if (Fail) throw new IOException("team member store unavailable");
            Assert.Equal("demo", project);
            return actor.TeamMemberId == "rm-acting" ? new("rm-acting", "Rosa") : new("rm-placed", "Rhea");
        }
    }
}
