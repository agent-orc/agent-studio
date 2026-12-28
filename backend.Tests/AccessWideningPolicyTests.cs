using AgentStudio.Security;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5465: what counts as more access than before. Only that asks for a second factor.</summary>
public sealed class AccessWideningPolicyTests
{
    private static readonly IamSubject Person = new(IamPrincipalKind.User, "usr_1", new HashSet<string> { "grp_1" });
    private static readonly IamScope Alpha = IamScope.ForProject("alpha");

    public static TheoryData<string, IamScope, string, IamScope, bool> Changes() => new()
    {
        { IamRoles.Viewer, Alpha, IamRoles.Admin, Alpha, true },
        { IamRoles.Admin, Alpha, IamRoles.Viewer, Alpha, false },
        { IamRoles.Viewer, Alpha, IamRoles.Viewer, IamScope.ForProject("beta"), true },
        { IamRoles.Viewer, Alpha, IamRoles.Viewer, IamScope.Workspace, true },
        { IamRoles.Viewer, IamScope.Workspace, IamRoles.Viewer, Alpha, false },
        { IamRoles.Owner, IamScope.Workspace, IamRoles.Contributor, Alpha, false },
        { IamRoles.Owner, IamScope.Workspace, IamRoles.Approver, IamScope.ForEnvironment("alpha", "production"), false },
        { IamRoles.Contributor, Alpha, IamRoles.Approver, IamScope.ForEnvironment("alpha", "production"), true },
        { IamRoles.Approver, IamScope.ForEnvironment("alpha", "stage"), IamRoles.Approver, IamScope.ForEnvironment("alpha", "production"), true },
        { IamRoles.Viewer, Alpha, IamRoles.Viewer, Alpha, false },
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void A_role_change_widens_only_when_it_grants_something_new(string fromRole, IamScope from, string toRole, IamScope to, bool widens)
        => Assert.Equal(widens, AccessWideningPolicy.Bindings(Person, [Binding(fromRole, from)], [Binding(toRole, to)]));

    [Fact]
    public void Access_through_a_group_is_not_new()
        => Assert.False(AccessWideningPolicy.Bindings(Person, [Binding(IamRoles.Admin, IamScope.Workspace, IamPrincipalKind.Group, "grp_1")],
            [Binding(IamRoles.Viewer, Alpha)]));

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void Only_enabling_an_account_returns_its_access(bool wasDisabled, bool disabled, bool widens)
        => Assert.Equal(widens, AccessWideningPolicy.User(Person, wasDisabled, disabled, [], null));

    [Theory]
    [InlineData(true, new[] { "a", "b" }, true)]
    [InlineData(false, new[] { "a", "b" }, false)]
    [InlineData(true, new string[0], false)]
    public void New_members_widen_access_only_in_a_group_with_a_role(bool carriesRole, string[] members, bool widens)
    {
        var group = new StudioGroup { Id = "grp_1", Name = "Ops", Members = ["a"], CreatedAt = default };
        Assert.Equal(widens, AccessWideningPolicy.GroupMembers(group, group with { Members = [.. members] },
            carriesRole ? [Binding(IamRoles.Viewer, Alpha, IamPrincipalKind.Group, "grp_1")] : [Binding(IamRoles.Viewer, Alpha)]));
    }

    [Theory]
    [InlineData(new[] { "alpha" }, new[] { "ALPHA", "beta" }, true)]
    [InlineData(new[] { "alpha", "beta" }, new[] { "Alpha" }, false)]
    [InlineData(new[] { "*" }, new[] { "alpha" }, false)]
    [InlineData(new[] { "alpha" }, new[] { "*" }, true)]
    [InlineData(null, new[] { "alpha" }, false)]
    public void A_runner_with_more_projects_reaches_more(string[]? before, string[] after, bool widens)
        => Assert.Equal(widens, AccessWideningPolicy.RunnerProjects(before, after));

    private static RoleBinding Binding(string role, IamScope scope, IamPrincipalKind kind = IamPrincipalKind.User, string principal = "usr_1")
        => new() { Id = Guid.NewGuid().ToString("N"), PrincipalKind = kind, PrincipalId = principal, Role = role, Scope = scope, Source = "test", CreatedAt = default };
}
