using AgentStudio.TestSupport;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The release preflight writes a card on a copy of the live data and reads it
/// back with the live version (AGT-5536). <c>studio-copy.py</c> adds its own
/// service account to the access state of that copy. This test runs the real
/// script against the real store. It starts python3, so it is machine-bound and
/// the routine gates skip it. Run it after a change of <c>studio-copy.py</c>, of
/// the stored account format or of the developer role. Otherwise the next
/// preparation of a deploy is the first to report a mismatch.
/// </summary>
public sealed class StudioCopyAccountTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-copy-account-" + Guid.NewGuid().ToString("N"));

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Account_of_the_preflight_can_write_and_read_cards_and_keeps_the_owner()
    {
        Skip.If(OperatingSystem.IsWindows(), "The preflight runs on Linux hosts.");
        var owner = NewStore().Bootstrap(new BootstrapRequest("owner", "correct horse battery staple!", "Owner")).User;

        var secret = await AddAccount();

        var store = NewStore();
        var principal = store.AuthenticateServiceAccount(secret);
        Assert.NotNull(principal);
        var (subject, bindings) = store.PrincipalBindings(IamPrincipalKind.ServiceAccount, principal.AccountId);
        Assert.Equal((IamRoles.Developer, IamScopeKind.Workspace), (Assert.Single(bindings).Role, bindings[0].Scope.Kind));
        Assert.True(PermissionEvaluator.Evaluate(IamPermissions.WorkspaceRead, subject, bindings, PermissionTarget.WorkspaceWide).Allowed);
        foreach (var permission in new[] { IamPermissions.ProjectRead, IamPermissions.ProjectCardsWrite })
            Assert.True(PermissionEvaluator.Evaluate(permission, subject, bindings, PermissionTarget.ForProject("mine")).Allowed);

        var snapshot = store.ReadIamSnapshot();
        Assert.Equal(owner.Id, Assert.Single(snapshot.Users).Id);
        Assert.Contains(snapshot.Bindings, binding => binding.PrincipalId == owner.Id && binding.Role == IamRoles.Owner);
        var token = Assert.Single(Assert.Single(snapshot.ServiceAccounts).Tokens);
        Assert.Equal(TimeSpan.FromHours(1), token.ExpiresAt!.Value - token.CreatedAt);
    }

    private AccessSecurityStore NewStore() => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root, ["Security:Profile"] = "networked",
        }).Build(), NullLogger<AccessSecurityStore>.Instance);

    private async Task<string> AddAccount()
    {
        var start = new ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[]
                 {
                     "-I", "-B", "-c",
                     "import pathlib, runpy, sys; print(runpy.run_path(sys.argv[1])['add_account'](pathlib.Path(sys.argv[2])))",
                     Path.Combine(RepositoryRoot.Find(), "deploy", "compose", "monolith-networked", "studio-copy.py"), _root,
                 })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        Assert.True(process.ExitCode == 0, await error);
        return (await output).Trim();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
