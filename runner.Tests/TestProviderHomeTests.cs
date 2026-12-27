using AgentStudio.CliHosting;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// The stand-in sign-ins every test host installs (AGT-5448). Serial, because the
/// lease test needs all entries of the pool that the other tests share.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class TestProviderHomeTests
{
    private const int SignIns = 16;

    [Fact]
    public void Codex_homes_are_signed_in_stand_ins_below_the_temp_root()
    {
        var pool = ProviderProcessAdmission.ForHost();
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            + Path.DirectorySeparatorChar;

        var homes = pool.CodexHomes();

        Assert.Equal(SignIns, homes.Count);
        Assert.All(homes, entry => Assert.StartsWith(tempRoot, Path.GetFullPath(entry.Home), StringComparison.Ordinal));
        var inventory = pool.CodexInventory();
        Assert.Equal(SignIns, inventory.Count);
        Assert.All(inventory, entry => Assert.True(entry.SignedIn, $"Entry {entry.Id} is not signed in."));
    }

    [Fact]
    public async Task Sixteen_heavy_codex_leases_are_granted_with_different_homes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var leases = new List<ProviderProcessLease>();
        try
        {
            for (var index = 0; index < SignIns; index++)
            {
                leases.Add(await ProviderProcessAdmission.ForHost()
                    .AcquireAsync("codex", heavy: true, waiting: null, deadline.Token));
            }

            Assert.Equal(SignIns, leases.Select(lease => lease.SourceHome).Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            leases.ForEach(lease => lease.Dispose());
        }
    }
}
