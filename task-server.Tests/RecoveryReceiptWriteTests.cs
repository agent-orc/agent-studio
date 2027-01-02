using System.Reflection;
using System.Text.Json;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Recovery;
using Microsoft.Extensions.Options;
using Xunit;

namespace TaskServer.Tests;

/// <summary>
/// The restore receipt gates fence, resume and re-enrol (<see cref="RecoveryWorkflow.ReadReceiptAsync"/>).
/// A rewrite interrupted between staging and commit must never leave a truncated or partially written
/// file behind, or every later read throws and recovery gets stuck until an operator repairs the file.
/// </summary>
public sealed class RecoveryReceiptWriteTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Interrupted_receipt_rewrite_leaves_the_previous_receipt_intact()
    {
        using var temp = new TempDirectory("recovery-receipt-write");
        Directory.CreateDirectory(temp.Path);
        var clock = new ManualTimeProvider(Now);
        var store = new TaskServerStore(Options.Create(new TaskServerOptions { DataDirectory = temp.Path }), clock);

        var original = new RecoveryRestoreReceipt(
            RecoveryRestoreReceipt.CurrentSchema, "manifest-1", "backup-1", "sha-1", "1.0.0", "1.0.0",
            Now.UtcDateTime, null, Now.UtcDateTime, Now.UtcDateTime, 1.0, null, [], [], "/copy");
        var receiptPath = Path.Combine(temp.Path, RecoveryRestoreReceipt.FileName);
        await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(original, RecoveryJson.Options) + Environment.NewLine);
        var before = await File.ReadAllTextAsync(receiptPath);

        var failing = new RecoveryWorkflow(
            store, new TaskServerOptions { DataDirectory = temp.Path }, new OriginRefProbe(new HttpClient()), clock)
        {
            AfterReceiptStaged = () => throw new IOException("simulated crash between staging and commit"),
        };
        var write = typeof(RecoveryWorkflow).GetMethod("WriteReceiptAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var next = original with { ManifestId = "manifest-2" };

        await Assert.ThrowsAsync<IOException>(() => (Task)write.Invoke(failing, [next, CancellationToken.None])!);

        Assert.Equal(before, await File.ReadAllTextAsync(receiptPath));
        Assert.Empty(Directory.EnumerateFiles(temp.Path, RecoveryRestoreReceipt.FileName + ".*.tmp"));
        var receipt = await failing.ReadReceiptAsync(default);
        Assert.Equal("manifest-1", receipt!.ManifestId);
    }
}
