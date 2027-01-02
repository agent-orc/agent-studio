using AgentStudio.CliHosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using CodexCredential = AgentStudio.CliHosting.ProviderProcessAdmission.CodexCredential;

namespace AgentRunner.Tests;

public sealed class ProviderProcessAdmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-provider-admission", Guid.NewGuid().ToString("N"));
    private ProviderProcessAdmission Pool => ProviderProcessAdmission.ForHost(_root);

    [Theory]
    [InlineData(null, 3)]
    [InlineData("1", 1)]
    [InlineData("6", 6)]
    public void Codex_place_setting_accepts_the_default_and_both_limits(string? configured, int expected)
        => Assert.Equal(expected, ProviderProcessAdmission.ParseCodexLimit(configured));

    [Theory]
    [InlineData(null, true, nameof(CodexCredential.Recovery.Missing))]
    [InlineData("original", true, nameof(CodexCredential.Recovery.Invalidate))]
    [InlineData("original", false, nameof(CodexCredential.Recovery.Invalidate))]
    [InlineData("replacement", true, nameof(CodexCredential.Recovery.Retry))]
    [InlineData("replacement", false, nameof(CodexCredential.Recovery.Renewed))]
    public void Authentication_recovery_depends_on_the_generation_and_retry_budget(
        string? current, bool mayRetry, string expected)
        => Assert.Equal(expected, CodexCredential.DecideRecovery("original", current, mayRetry).ToString());

    [Fact]
    public void A_failed_marker_write_cannot_confirm_invalidation_or_leave_a_partial_marker()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        var auth = Path.Combine(home, "auth.json");
        File.WriteAllText(auth, Guid.NewGuid().ToString("N"));
        using var probe = Pool.TryCodexProbe(1);
        var credential = probe!.CaptureCodexCredential()!;
        var marker = Directory.CreateDirectory(Path.Combine(home, ".studio-sign-in-invalid"));
        var logs = new List<string>();
        Assert.ThrowsAny<IOException>(() => credential.HandleFailure(true, logs.Add));
        Assert.Empty(logs);
        Assert.Empty(Directory.GetFiles(home, ".studio-sign-in-invalid.*"));
        marker.Delete();
        Assert.False(credential.HandleFailure(true, logs.Add));
        Assert.Contains("marked invalid", Assert.Single(logs));
        Assert.False(Pool.CodexInventory().Single().SignedIn);
        File.Delete(auth);
        logs.Clear();
        Assert.False(credential.HandleFailure(true, logs.Add));
        Assert.Contains("credential missing", Assert.Single(logs));
    }

    [Fact]
    public void A_refresh_during_status_preserves_the_new_sign_in()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        var auth = Path.Combine(home, "auth.json");
        File.WriteAllText(auth, "{}");
        using var probe = Pool.TryCodexProbe(1);
        Assert.Equal(1, Pool.CodexInventory().Single().PlacesInUse);
        var credential = probe!.CaptureCodexCredential()!;
        File.WriteAllText(auth + ".next", Guid.NewGuid().ToString("N"));
        File.Move(auth + ".next", auth, overwrite: true);
        var logs = new List<string>();
        Assert.False(credential.HandleFailure(false, logs.Add));
        Assert.Contains("no further retry", Assert.Single(logs));
        Assert.True(Pool.CodexInventory().Single().SignedIn);
    }

    [Fact]
    public async Task LegacyCodexHomeMigratesAndFourthHeavyWaitsWhileChatUsesEntryOne()
    {
        var legacy = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(legacy, "auth.json"), "{}");
        File.WriteAllText(Path.Combine(legacy, "config.toml"), "");
        Pool.MigrateLegacyCodexHome();
        Assert.True(File.Exists(Path.Combine(legacy, "auth.json")));
        using var first = await Pool.AcquireAsync("codex", true, null, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Null(Pool.ReserveCodexSignIn(1));
        Assert.Equal(1, Pool.CodexInventory().Single().PlacesInUse);
        using var secondHeavy = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        var partial = Pool.CodexInventory().Single();
        Assert.Equal((2, 3, false), (partial.PlacesInUse, partial.PlaceLimit, partial.Full));
        using var third = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        Assert.True(Pool.CodexInventory().Single().Full);
        string? reason = null;
        var waiting = Pool.AcquireAsync("codex", true, value => reason = value, timeout.Token);
        Assert.Equal(ProviderProcessAdmission.CodexBusy, reason);
        Assert.False(waiting.IsCompleted);
        using var chat = await Pool.AcquireAsync("codex", false, null, timeout.Token);
        Assert.Equal(first.SourceHome, chat.SourceHome);
        first.Dispose();
        using var second = await waiting;
        Assert.Equal(chat.SourceHome, second.SourceHome);
    }

    [Fact]
    public async Task Legacy_worker_holds_exactly_one_place_and_renewal_needs_all_six()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        using var legacy = File.Open(Path.Combine(home, ".studio-heavy.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var second = await Pool.AcquireAsync("codex", true, null, deadline.Token);
        using var third = await Pool.AcquireAsync("codex", true, null, deadline.Token);
        Assert.Null(Pool.TryCodexProbe(1));
        legacy.Dispose();
        second.Dispose();
        Assert.Null(Pool.ReserveCodexSignIn(1));
        third.Dispose();
        // AGT-5789: creation and renewal reserve every one of the six places, independent of the
        // current limit (here 3), so even an unrelated fourth place still in use would refuse it.
        using var renewal = Pool.ReserveCodexSignIn(1);
        Assert.NotNull(renewal);
        Assert.Equal(6, Pool.CodexInventory().Single().PlacesInUse);
        Assert.Null(Pool.TryCodexProbe(1));
    }

    [Fact]
    public void A_renewal_is_refused_while_only_a_place_beyond_the_current_limit_is_in_use()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        // Place 5 (index 4) is beyond the default limit of 3 but still counts.
        using var placeFive = File.Open(Path.Combine(home, ".studio-heavy-5.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.Null(Pool.ReserveCodexSignIn(1));
        placeFive.Dispose();
        using var renewal = Pool.ReserveCodexSignIn(1);
        Assert.NotNull(renewal);
    }

    [Fact]
    public void Failed_entry_creation_does_not_publish_a_home_or_advance_its_number()
    {
        if (OperatingSystem.IsWindows()) return;
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        var config = Path.Combine(home, "config.toml");
        File.WriteAllText(config, "fixture");
        var pool = Path.Combine(_root, ".codex-sign-ins");
        Directory.CreateDirectory(pool);
        // A non-directory occupying the chosen path fails publication after the copy.
        var blocked = Path.Combine(pool, "2");
        File.WriteAllText(blocked, "occupied");
        Assert.ThrowsAny<IOException>(() => Pool.ReserveCodexSignIn(0));
        Assert.Single(Pool.CodexHomes());
        Assert.Empty(Directory.GetDirectories(pool, ".creating-*"));
        Assert.Equal("occupied", File.ReadAllText(blocked));
        File.Delete(blocked);
        using var created = Pool.ReserveCodexSignIn(0);
        Assert.Equal(blocked, created!.SourceHome);
        Assert.Equal("fixture", File.ReadAllText(Path.Combine(blocked, "config.toml")));
        Assert.Equal(6, Pool.CodexInventory().Single(item => item.Id == 2).PlacesInUse);
    }

    [Fact]
    public async Task TwoCodexReservationsUseDifferentSignedInHomesAndRebindStableTaskContext()
    {
        var legacy = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(legacy, "auth.json"), "{\"entry\":1}");
        using (var added = Pool.ReserveCodexSignIn(0)!)
            File.WriteAllText(Path.Combine(added.SourceHome!, "auth.json"), "{\"entry\":2}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        using var second = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        Assert.NotEqual(first.SourceHome, second.SourceHome);
        using var third = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        Assert.Equal(first.SourceHome, third.SourceHome);
        using var fourth = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        Assert.Equal(second.SourceHome, fourth.SourceHome);
        var root = Path.Combine(_root, "contexts");
        using (var context = TaskCleanContextStore.Acquire("codex", "task", _root, root, sourceHome: first.SourceHome))
            Assert.Equal("{\"entry\":1}", File.ReadAllText(Path.Combine(context.HomePath, "auth.json")));
        using var resumed = TaskCleanContextStore.Acquire("codex", "task", _root, root, sourceHome: second.SourceHome);
        Assert.True(resumed.Reused);
        Assert.Equal("{\"entry\":2}", File.ReadAllText(Path.Combine(resumed.HomePath, "auth.json")));
    }

    [Fact]
    public async Task InvalidEntryIsExcludedUntilItsCredentialChanges()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        var auth = Path.Combine(home, "auth.json");
        File.WriteAllText(auth, "{}");
        using (var probe = Pool.TryCodexProbe(1))
            Assert.False(probe!.CaptureCodexCredential()!.HandleFailure(false, _ => { }));
        Assert.False(Pool.CodexInventory().Single().SignedIn);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string? reason = null;
        var waiting = Pool.AcquireAsync("codex", true, value => reason = value, timeout.Token);
        Assert.Equal("codex-sign-in-required", reason);
        File.WriteAllText(auth, "{\"renewed\":true}");
        using var lease = await waiting;
        Assert.Equal(home, lease.SourceHome);
    }

    [Fact]
    public async Task ClaudeHeavyAndChatHaveIndependentCapsAndPromotionNeverWaits()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var heavy = new List<ProviderProcessLease>();
        var chats = new List<ProviderProcessLease>();
        try
        {
            for (var index = 0; index < ProviderProcessAdmission.ClaudeHeavyLimit; index++)
                heavy.Add(await Pool.AcquireAsync("claude", true, null, timeout.Token));
            string? reason = null;
            var seventh = Pool.AcquireAsync("claude", true, value => reason = value, timeout.Token);
            Assert.Equal(ProviderProcessAdmission.ClaudeBusy, reason);
            Assert.False(seventh.IsCompleted);
            for (var index = 0; index < ProviderProcessAdmission.ClaudeChatLimit; index++)
                chats.Add(await Pool.AcquireAsync("claude", false, null, timeout.Token));
            var twentyFirst = Pool.AcquireAsync("claude", false, null, timeout.Token);
            Assert.False(twentyFirst.IsCompleted);
            chats[0].Promote();
            heavy[0].Dispose();
            // Five heavy processes and one promoted chat still occupy the cap.
            using var shortDeadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => seventh.WaitAsync(shortDeadline.Token));
            heavy[1].Dispose();
            using var next = await seventh;
            chats[0].Dispose();
            using var nextChat = await twentyFirst;
        }
        finally
        {
            foreach (var lease in heavy.Concat(chats)) lease.Dispose();
        }
    }

    [Fact]
    public async Task ALimitedWaitEndsAfterTenMinutesAndAnUnlimitedWaitGoesOn()
    {
        Directory.CreateDirectory(_root);
        var clock = new FakeTimeProvider();
        var pool = new ProviderProcessAdmission(Path.Combine(_root, ".codex"), Path.Combine(_root, ".claude"), clock);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var limited = pool.AcquireAsync("codex", true, null, timeout.Token, maximumWait: TimeSpan.FromMinutes(10));
        var unlimited = pool.AcquireAsync("codex", true, null, timeout.Token);

        clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromMilliseconds(1));
        await Task.Delay(50, timeout.Token);
        Assert.False(limited.IsCompleted);

        while (!limited.IsCompleted)
        {
            timeout.Token.ThrowIfCancellationRequested();
            clock.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(10, timeout.Token);
        }
        var expired = await Assert.ThrowsAsync<ProviderProcessWaitExpiredException>(() => limited);
        Assert.Equal("codex-sign-in-required", expired.Reason);
        Assert.False(unlimited.IsCompleted);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unlimited);
    }

    [Fact]
    public void Lowering_the_limit_ends_no_run_and_blocks_new_ones_until_enough_places_free()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        var worker = Pool;
        var probe = Pool;
        Assert.True(ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(home, 6));
        var held = new List<FileStream>();
        try
        {
            for (var index = 0; index < 5; index++)
                held.Add(File.Open(Path.Combine(home, index == 0 ? ".studio-heavy.lock" : $".studio-heavy-{index + 1}.lock"),
                    FileMode.Create, FileAccess.ReadWrite, FileShare.None));
            Assert.Equal((5, 6, false), (worker.CodexInventory().Single().PlacesInUse,
                worker.CodexInventory().Single().PlaceLimit, worker.CodexInventory().Single().Full));

            Assert.True(ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(home, 3));
            Assert.Equal(3, worker.CodexInventory().Single().PlaceLimit);
            Assert.Equal(3, probe.CodexInventory().Single().PlaceLimit);
            // No run already holding one of the five places ends; the lowered limit only blocks
            // new ones, and the report is accepted and counted as full even though 5 > 3.
            Assert.Equal(5, worker.CodexInventory().Single().PlacesInUse);
            Assert.True(worker.CodexInventory().Single().Full);
            Assert.Null(worker.TryCodexProbe(1));
            Assert.Null(worker.ReserveCodexSignIn(1));

            held[0].Dispose();
            held.RemoveAt(0);
            // Four places are still in use: still not fewer than the limit of 3.
            Assert.Equal(4, worker.CodexInventory().Single().PlacesInUse);
            Assert.Null(worker.TryCodexProbe(1));

            held[0].Dispose();
            held.RemoveAt(0);
            // Three places in use is still not fewer than the limit of 3.
            Assert.Equal(3, worker.CodexInventory().Single().PlacesInUse);
            Assert.Null(worker.TryCodexProbe(1));

            held[0].Dispose();
            held.RemoveAt(0);
            // Two places in use is fewer than the limit of 3: a new run may start.
            using (var gate = File.Open(Path.Combine(home + "-sign-ins", ".admission.lock"),
                       FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Null(probe.TryCodexProbe(1));
            }
            using var started = probe.TryCodexProbe(1);
            Assert.NotNull(started);
            Assert.Null(worker.TryCodexProbe(1));
        }
        finally
        {
            foreach (var handle in held) handle.Dispose();
        }
    }

    [Fact]
    public void A_runner_adopts_the_written_value_and_falls_back_when_it_is_removed_or_invalid()
    {
        Directory.CreateDirectory(_root);
        var codexHome = Path.Combine(_root, ".codex");
        Environment.SetEnvironmentVariable(ProviderProcessAdmission.CodexLimitSetting, "5");
        try
        {
            // No adopted file yet: the host's own variable applies.
            Assert.Equal(5, Pool.CodexInventory().Single().PlaceLimit);

            ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(codexHome, 2);
            Assert.Equal(2, Pool.CodexInventory().Single().PlaceLimit);

            // A process that reconstructs admission (not a cached instance) sees the change too.
            Assert.Equal(2, ProviderProcessAdmission.ForHost(_root).CodexInventory().Single().PlaceLimit);

            File.WriteAllText(ProviderProcessAdmission.AdoptedRunsPerSignInPath(codexHome), "not-a-number");
            var logs = new List<string>();
            Assert.Equal(5, ProviderProcessAdmission.ForHost(_root, logs.Add).CodexInventory().Single().PlaceLimit);
            Assert.Single(logs);
            // Logged once: a second read of the same invalid file does not log again.
            Assert.Equal(5, ProviderProcessAdmission.ForHost(_root, logs.Add).CodexInventory().Single().PlaceLimit);
            Assert.Single(logs);

            // "No choice" removes the file; the host's own variable applies again.
            ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(codexHome, 4);
            Assert.Equal(4, Pool.CodexInventory().Single().PlaceLimit);
            ProviderProcessAdmission.WriteAdoptedRunsPerSignIn(codexHome, null);
            Assert.False(File.Exists(ProviderProcessAdmission.AdoptedRunsPerSignInPath(codexHome)));
            Assert.Equal(5, Pool.CodexInventory().Single().PlaceLimit);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProviderProcessAdmission.CodexLimitSetting, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_waiting_codex_review_gets_the_next_place_before_a_new_card(bool gateBusy)
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        var clock = new FakeTimeProvider();
        var pool = new ProviderProcessAdmission(home, Path.Combine(_root, ".claude"), clock, codexLimit: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var running = await pool.AcquireAsync("codex", true, null, timeout.Token);
        using var gate = gateBusy ? File.Open(Path.Combine(home + "-sign-ins", ".admission.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        string? reason = null;
        var review = pool.AcquireAsync("codex", true, value => reason = value, timeout.Token, reviewAspect: true);
        Assert.Equal(ProviderProcessAdmission.CodexBusy, reason);
        Assert.False(review.IsCompleted);
        running.Dispose();
        gate?.Dispose();

        // The card makes its first synchronous attempt before the review retries.
        var cardClock = new FakeTimeProvider();
        var cards = new ProviderProcessAdmission(home, Path.Combine(_root, ".claude"), cardClock, codexLimit: 1);
        var card = cards.AcquireAsync("codex", true, null, timeout.Token);
        Assert.False(card.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        using var aspect = await review;
        Assert.Equal(home, aspect.SourceHome);
        Assert.True(pool.CodexInventory().Single().Full);
        Assert.False(card.IsCompleted);
        aspect.Dispose();
        cardClock.Advance(TimeSpan.FromMilliseconds(250));
        using var next = await card;
        Assert.Equal(home, next.SourceHome);
    }

    [Fact]
    public async Task Cancellation_releases_review_priority()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = new CancellationTokenSource();
        using var held = Pool.ReserveCodexSignIn(1);
        var review = Pool.AcquireAsync("codex", true, null, stop.Token, reviewAspect: true);
        Assert.False(review.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => review);
        held!.Dispose();
        using var card = await Pool.AcquireAsync("codex", true, null, timeout.Token);
        Assert.Equal(home, card.SourceHome);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
