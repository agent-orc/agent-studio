using AgentStudio.CliHosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class ProviderProcessAdmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "studio-provider-admission", Guid.NewGuid().ToString("N"));
    private ProviderProcessAdmission Pool => ProviderProcessAdmission.ForHost(_root);

    [Fact]
    public async Task LegacyCodexHomeMigratesAndSecondHeavyWaitsWhileChatUsesEntryOne()
    {
        var legacy = Directory.CreateDirectory(Path.Combine(_root, ".codex")).FullName;
        File.WriteAllText(Path.Combine(legacy, "auth.json"), "{}");
        File.WriteAllText(Path.Combine(legacy, "config.toml"), "");
        Pool.MigrateLegacyCodexHome();
        Assert.True(File.Exists(Path.Combine(legacy, "auth.json")));
        using var first = await Pool.AcquireAsync("codex", true, null, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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
        ProviderProcessAdmission.MarkCodexSignInInvalid(home);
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

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
