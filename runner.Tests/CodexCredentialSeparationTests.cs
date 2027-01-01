using AgentStudio.CliHosting;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5688: task homes of finished cards keep hard links to the credential of a sign-in entry,
/// and Codex 0.170.0 or later refuses to save such a file.
/// </summary>
public sealed class CodexCredentialSeparationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-codex-separation", Guid.NewGuid().ToString("N"));
    private readonly string _token = Guid.NewGuid().ToString("N");
    private readonly List<string> _log = [];

    private string Contexts => Path.Combine(_root, "contexts");
    private string Entry => Path.Combine(_root, ".codex");
    private string Auth => Path.Combine(Entry, "auth.json");
    private string Temporary => SharedCredentialFile.TemporaryPath(Auth);
    private ProviderProcessAdmission Pool => ProviderProcessAdmission.ForHost(_root, _log.Add);

    [Theory]
    [InlineData(4, 0, nameof(ProviderProcessAdmission.Separation.Wait))]
    [InlineData(4, 1, nameof(ProviderProcessAdmission.Separation.RemoveLeftover))]
    [InlineData(4, 5, nameof(ProviderProcessAdmission.Separation.RemoveLeftover))]
    [InlineData(2, 6, nameof(ProviderProcessAdmission.Separation.Replace))]
    [InlineData(1, 6, nameof(ProviderProcessAdmission.Separation.RemoveLeftover))]
    [InlineData(0, 6, nameof(ProviderProcessAdmission.Separation.RemoveLeftover))]
    public void Only_a_linked_file_with_all_places_held_is_replaced(uint links, int heldPlaces, string expected)
        => Assert.Equal(expected, ProviderProcessAdmission.DecideSeparation(links, heldPlaces).ToString());

    [Fact]
    public async Task Runner_start_gives_an_entry_with_links_from_unused_homes_its_own_private_file()
    {
        PlatformGate.LinuxOnly("the started runner reads its sign-in home from HOME");
        var homes = SeedEntryWithUnusedHomes();
        File.SetUnixFileMode(Auth, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var writtenAt = File.GetLastWriteTimeUtc(Auth);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        // The health check runs the startup of the coding and review runner and then exits.
        var start = await ProcessRunner.RunAsync("dotnet",
            [typeof(RunnerOptions).Assembly.Location, "--health-check", "--server", "http://127.0.0.1:1"],
            environment: new Dictionary<string, string?>
            {
                ["HOME"] = _root,
                ["CODEX_HOME"] = Entry,
                ["RUNNER_STATE_DIR"] = Path.Combine(_root, "state"),
            },
            ct: deadline.Token);

        Assert.Contains("Codex sign-in 1: auth.json now has a file of its own, hard links before 4, after 1.", start.StdErr);
        Assert.DoesNotContain(_token, start.StdOut + start.StdErr);
        Assert.Equal(1u, SharedCredentialFile.CountLinks(Auth));
        Assert.Equal(_token, File.ReadAllText(Auth));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Auth));
        // The write time is the credential generation; an equal credential is no new sign-in.
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(Auth), TimeSpan.FromMilliseconds(1));
        Assert.All(homes, home => Assert.Equal(_token, File.ReadAllText(Path.Combine(home, "auth.json"))));
    }

    [Fact]
    public async Task A_used_place_postpones_the_replacement_to_the_next_process_start()
    {
        SeedEntryWithUnusedHomes();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // A worker from before the update holds this lock and has a hard link in its task home.
        var olderWorker = File.Open(Path.Combine(Entry, ".studio-heavy.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var olderHome = Path.Combine(Contexts, "unused-0", "auth.json");
        Pool.SeparateCodexCredentials();
        using (await Pool.AcquireAsync("codex", true, null, deadline.Token))
            Assert.Equal(4u, SharedCredentialFile.CountLinks(Auth));
        Assert.Empty(_log);

        // Its refresh still reaches the entry, because the file is not replaced under it.
        var refreshed = Guid.NewGuid().ToString("N");
        File.WriteAllText(olderHome, refreshed);
        Assert.Equal(refreshed, File.ReadAllText(Auth));
        olderWorker.Dispose();

        using var next = await Pool.AcquireAsync("codex", true, null, deadline.Token);
        Assert.Equal(1u, SharedCredentialFile.CountLinks(Auth));
        Assert.Equal(refreshed, File.ReadAllText(Auth));
        Assert.Equal("Codex sign-in 1: auth.json now has a file of its own, hard links before 4, after 1.", Assert.Single(_log));
    }

    [Fact]
    public void A_place_above_the_present_limit_also_postpones_the_replacement()
    {
        SeedEntryWithUnusedHomes();
        using (File.Open(Path.Combine(Entry, ".studio-heavy-6.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            Pool.SeparateCodexCredentials();
        Assert.Equal(4u, SharedCredentialFile.CountLinks(Auth));
        using var probe = Pool.TryCodexProbe(1);
        Assert.NotNull(probe);
        Assert.Equal(1u, SharedCredentialFile.CountLinks(Auth));
    }

    [Fact]
    public void Renewing_an_entry_starts_from_a_file_of_its_own()
    {
        SeedEntryWithUnusedHomes();
        using var renewal = Pool.ReserveCodexSignIn(1);
        Assert.NotNull(renewal);
        Assert.Equal(1u, SharedCredentialFile.CountLinks(Auth));
    }

    [Fact]
    public void A_home_with_a_stale_plain_copy_is_linked_to_the_entry_again()
    {
        SeedEntry();
        string home;
        using (var first = TaskCleanContextStore.Acquire("codex", "task", _root, Contexts, sourceHome: Entry))
            home = first.HomePath;
        var binding = Path.Combine(home, "auth.json");
        File.Delete(binding);
        TaskCleanContextStore.CreateHardLink(Auth, binding);
        Pool.SeparateCodexCredentials();
        // The replacement leaves the home alone with the old file.
        Assert.Null(new FileInfo(binding).LinkTarget);
        Assert.Equal(1u, SharedCredentialFile.CountLinks(binding));
        var current = Guid.NewGuid().ToString("N");
        File.WriteAllText(Auth, current);
        Assert.Equal(_token, File.ReadAllText(binding));

        using var reused = TaskCleanContextStore.Acquire("codex", "task", _root, Contexts, sourceHome: Entry);

        Assert.True(reused.Reused);
        Assert.Equal(Auth, new FileInfo(binding).LinkTarget);
        Assert.Equal(current, File.ReadAllText(binding));
        Assert.Equal(current, File.ReadAllText(Auth));
        Assert.Equal(1u, SharedCredentialFile.CountLinks(Auth));
    }

    [Fact]
    public void An_interrupted_replacement_keeps_the_old_file_and_the_next_start_removes_its_rest()
    {
        SeedEntryWithUnusedHomes();
        var interrupted = new ProviderProcessAdmission(Entry, Path.Combine(_root, ".claude"), log: _log.Add)
        {
            BeforeCredentialPublishForTests = () =>
            {
                Assert.Equal(_token, File.ReadAllText(Temporary));
                if (!OperatingSystem.IsWindows())
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Temporary));
                throw new IOException("interrupted " + _token);
            },
        };
        interrupted.SeparateCodexCredentials();
        Assert.Equal(_token, File.ReadAllText(Auth));
        Assert.Equal(4u, SharedCredentialFile.CountLinks(Auth));
        Assert.False(File.Exists(Temporary));
        Assert.DoesNotContain(_token, Assert.Single(_log));

        // A killed process cannot clean up. Its rest goes even while a place is in use.
        File.WriteAllText(Temporary, _token[..8]);
        using (File.Open(Path.Combine(Entry, ".studio-heavy.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Pool.SeparateCodexCredentials();
        Assert.False(File.Exists(Temporary));
        Assert.Equal(4u, SharedCredentialFile.CountLinks(Auth));

        File.WriteAllText(Temporary, _token[..8]);
        Pool.SeparateCodexCredentials();
        Assert.False(File.Exists(Temporary));
        Assert.Equal(_token, File.ReadAllText(Auth));
        Assert.Equal(1u, SharedCredentialFile.CountLinks(Auth));

        File.WriteAllText(Temporary, _token);
        Pool.SeparateCodexCredentials();
        Assert.False(File.Exists(Temporary));
    }

    [Fact]
    public void A_token_that_changes_during_the_replacement_is_not_overwritten()
    {
        SeedEntryWithUnusedHomes();
        var refreshed = Guid.NewGuid().ToString("N");
        new ProviderProcessAdmission(Entry, Path.Combine(_root, ".claude"), log: _log.Add)
        {
            BeforeCredentialPublishForTests = () => File.WriteAllText(Auth, refreshed),
        }.SeparateCodexCredentials();
        Assert.Equal(refreshed, File.ReadAllText(Auth));
        Assert.Equal(4u, SharedCredentialFile.CountLinks(Auth));
        Assert.False(File.Exists(Temporary));
        Assert.Empty(_log);
    }

    [Fact]
    public void A_symbolic_link_at_the_entry_stays_and_its_target_gets_a_file_of_its_own()
    {
        PlatformGate.LinuxOnly("creating the operator's symbolic link needs no privilege there");
        SeedEntryWithUnusedHomes();
        var target = Path.Combine(_root, "operator-auth.json");
        File.Move(Auth, target);
        File.CreateSymbolicLink(Auth, target);
        Pool.SeparateCodexCredentials();
        Assert.Equal(target, new FileInfo(Auth).LinkTarget);
        Assert.Equal(1u, SharedCredentialFile.CountLinks(target));
        Assert.Equal(_token, File.ReadAllText(Auth));
    }

    private void SeedEntry()
    {
        Directory.CreateDirectory(Entry);
        File.WriteAllText(Auth, _token);
    }

    private string[] SeedEntryWithUnusedHomes()
    {
        SeedEntry();
        var homes = Enumerable.Range(0, 3)
            .Select(index => Directory.CreateDirectory(Path.Combine(Contexts, $"unused-{index}")).FullName).ToArray();
        foreach (var home in homes) TaskCleanContextStore.CreateHardLink(Auth, Path.Combine(home, "auth.json"));
        Assert.Equal(4u, SharedCredentialFile.CountLinks(Auth));
        return homes;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
