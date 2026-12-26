using System.Text.Json;
using AgentStudio.Tasks;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5340: a process that stops during a project change must not hide the
/// card. Each test builds the on-disk state a stop after one step of
/// <see cref="TaskStateMachine.ChangeProject"/> leaves behind and runs the
/// start step; the card must then be visible in exactly one project.
/// </summary>
public sealed class ChangeProjectRecoveryTests : IDisposable
{
    private const string OperationId = "0123456789abcdef0123456789abcdef";
    private const string CardId = "agt-7-move";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "change-project-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly string _source;
    private readonly string _target;

    public ChangeProjectRecoveryTests()
    {
        _source = Path.Combine(_root, "source");
        _target = Path.Combine(_root, "target");
        Directory.CreateDirectory(_source);
        Directory.CreateDirectory(_target);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    // ---- pure policy ----

    [Theory]
    [InlineData(".moving-AGT-7-0123456789abcdef0123456789abcdef", true, "AGT-7")]
    [InlineData(".moving-my-card-slug-0123456789abcdef0123456789abcdef", true, "my-card-slug")]
    [InlineData(".moving-AGT-7-0123456789ABCDEF0123456789ABCDEF", false, "")]
    [InlineData(".moving-AGT-7-0123456789abcdef", false, "")]
    [InlineData(".moving--0123456789abcdef0123456789abcdef", false, "")]
    [InlineData(".incoming-CAC-1-0123456789abcdef0123456789abcdef", false, "")]
    [InlineData("AGT-7", false, "")]
    public void TryParseSourceStage_AcceptsOnlyTheNamesChangeProjectWrites(string entry, bool expected, string folder)
    {
        Assert.Equal(expected, ChangeProjectRecoveryPolicy.TryParseSourceStage(entry, out var parsed));
        Assert.Equal(folder, parsed);
    }

    [Fact]
    public void StageNames_RoundTrip()
    {
        Assert.True(ChangeProjectRecoveryPolicy.TryParseSourceStage(
            ChangeProjectRecoveryPolicy.SourceStageName("AGT-7", OperationId), out var folder));
        Assert.Equal("AGT-7", folder);
        Assert.True(ChangeProjectRecoveryPolicy.IsTargetStage(
            ChangeProjectRecoveryPolicy.TargetStageName("CAC-1", OperationId)));
        Assert.False(ChangeProjectRecoveryPolicy.IsTargetStage(
            ChangeProjectRecoveryPolicy.SourceStageName("AGT-7", OperationId)));
    }

    [Theory]
    [InlineData(false, false, false, nameof(ChangeProjectRecoveryAction.Restore))]
    [InlineData(true, false, false, nameof(ChangeProjectRecoveryAction.KeepConflict))]
    [InlineData(false, true, false, nameof(ChangeProjectRecoveryAction.KeepConflict))]
    [InlineData(false, false, true, nameof(ChangeProjectRecoveryAction.KeepPromoted))]
    [InlineData(true, true, true, nameof(ChangeProjectRecoveryAction.KeepPromoted))]
    public void Decide_RestoresOnlyWhenTheCardIsVisibleNowhere(
        bool folderExists, bool keyExists, bool promoted, string expected)
    {
        Assert.Equal(expected, ChangeProjectRecoveryPolicy.Decide(new StagedSourceFacts(folderExists, keyExists, promoted)).ToString());
    }

    // ---- start step after a stop at each step of ChangeProject ----

    [Fact]
    public void Start_AfterStopBehindSourceRename_RestoresCardInSourceProject()
    {
        var stage = WriteSourceStage();
        var (machine, scanner, logger) = Build();

        machine.EnsureStateFoldersAndMigrate();

        AssertVisibleOnlyIn(scanner, _source, "AGT-7");
        Assert.False(Directory.Exists(stage));
        Assert.Contains(logger.Messages, m => m.StartsWith("change-project-recovery-restored key=AGT-7", StringComparison.Ordinal));
        Assert.Equal(new[] { "000/AGT-7" }, TaskLayoutIndex.ReadByState(_source)[TaskStates.Backlog]);
    }

    [Fact]
    public void Start_AfterStopDuringCopy_RestoresCardAndKeepsPartialCopyHidden()
    {
        WriteSourceStage();
        var incoming = Path.Combine(_target, "tasks", "000", ChangeProjectRecoveryPolicy.TargetStageName("CAC-1", OperationId));
        Directory.CreateDirectory(Path.Combine(incoming, "logs"));
        var (machine, scanner, logger) = Build();

        machine.EnsureStateFoldersAndMigrate();

        AssertVisibleOnlyIn(scanner, _source, "AGT-7");
        Assert.True(Directory.Exists(incoming), "recovery removes nothing");
        Assert.Contains(logger.Messages, m => m.StartsWith("change-project-recovery-incoming-kept", StringComparison.Ordinal));
    }

    [Fact]
    public void Start_AfterStopBeforePromotion_RestoresCardAndIgnoresRekeyedCopy()
    {
        WriteSourceStage();
        var incoming = Path.Combine(_target, "tasks", "000", ChangeProjectRecoveryPolicy.TargetStageName("CAC-1", OperationId));
        WriteCard(incoming, key: "CAC-1", previousKey: "AGT-7");
        var (machine, scanner, _) = Build();

        machine.EnsureStateFoldersAndMigrate();

        AssertVisibleOnlyIn(scanner, _source, "AGT-7");
        Assert.True(Directory.Exists(incoming));
    }

    [Fact]
    public void Start_AfterStopBehindPromotion_KeepsCardInDestinationAndStageHidden()
    {
        var stage = WriteSourceStage();
        WriteCard(Path.Combine(_target, "tasks", "000", "CAC-1"), key: "CAC-1", previousKey: "AGT-7");
        var (machine, scanner, logger) = Build();

        var reports = machine.RecoverInterruptedProjectChanges([_source, _target]);
        machine.EnsureStateFoldersAndMigrate();

        Assert.Equal(ChangeProjectRecoveryAction.KeepPromoted, Assert.Single(reports).Action);
        AssertVisibleOnlyIn(scanner, _target, "CAC-1");
        Assert.True(Directory.Exists(stage), "recovery removes nothing");
        Assert.Contains(logger.Messages, m => m.StartsWith("change-project-recovery-promoted-stage-kept key=AGT-7", StringComparison.Ordinal));
    }

    [Fact]
    public void Start_AfterStopDuringSourceDeletion_KeepsCardInDestination()
    {
        // The recursive delete already removed task.json from the staged source.
        var stage = Path.Combine(_source, "tasks", "000", ChangeProjectRecoveryPolicy.SourceStageName("AGT-7", OperationId));
        Directory.CreateDirectory(Path.Combine(stage, "logs"));
        WriteCard(Path.Combine(_target, "tasks", "000", "CAC-1"), key: "CAC-1", previousKey: "AGT-7");
        var (machine, scanner, _) = Build();

        machine.EnsureStateFoldersAndMigrate();

        AssertVisibleOnlyIn(scanner, _target, "CAC-1");
        Assert.True(Directory.Exists(stage));
    }

    [Fact]
    public void Start_WithVisibleCardOfTheSameName_KeepsBothAndReportsConflict()
    {
        var stage = WriteSourceStage();
        var visible = Path.Combine(_source, "tasks", "000", "AGT-7");
        WriteCard(visible, key: "AGT-7", previousKey: null, title: "Visible copy");
        var (machine, scanner, logger) = Build();

        machine.EnsureStateFoldersAndMigrate();

        Assert.Equal("Visible copy", scanner.FindJob(CardId, _source)!.Title);
        Assert.True(Directory.Exists(stage));
        Assert.Contains(logger.Messages, m => m.StartsWith("change-project-recovery-conflict key=AGT-7", StringComparison.Ordinal));
    }

    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Recover_WhenRenameFails_ReportsAndKeepsStage()
    {
        PlatformGate.LinuxOnly("the failure is injected through Unix directory permissions");
        var stage = WriteSourceStage();
        var bucket = Path.GetDirectoryName(stage)!;
        var (machine, _, logger) = Build();
        var mode = File.GetUnixFileMode(bucket);
        IReadOnlyList<ChangeProjectRecoveryReport> reports;
        try
        {
            File.SetUnixFileMode(bucket, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            reports = machine.RecoverInterruptedProjectChanges([_source, _target]);
        }
        finally
        {
            File.SetUnixFileMode(bucket, mode);
        }

        Assert.Equal(ChangeProjectRecoveryAction.RestoreFailed, Assert.Single(reports).Action);
        Assert.True(Directory.Exists(stage));
        Assert.Contains(logger.Messages, m => m.StartsWith("change-project-recovery-restore-failed key=AGT-7", StringComparison.Ordinal));
    }

    [Fact]
    public void Start_IsRepeatable()
    {
        WriteSourceStage();
        var (machine, scanner, _) = Build();

        machine.EnsureStateFoldersAndMigrate();
        Assert.Empty(machine.RecoverInterruptedProjectChanges([_source, _target]));
        machine.EnsureStateFoldersAndMigrate();

        AssertVisibleOnlyIn(scanner, _source, "AGT-7");
    }

    // ---- helpers ----

    private string WriteSourceStage()
    {
        var stage = Path.Combine(_source, "tasks", "000", ChangeProjectRecoveryPolicy.SourceStageName("AGT-7", OperationId));
        WriteCard(stage, key: "AGT-7", previousKey: null);
        return stage;
    }

    private static void WriteCard(string dir, string key, string? previousKey, string title = "Move me")
    {
        Directory.CreateDirectory(dir);
        var doc = new Dictionary<string, object?>
        {
            ["id"] = CardId, ["key"] = key, ["title"] = title, ["state"] = TaskStates.Backlog,
            ["order"] = 1, ["agent"] = "codex",
        };
        if (previousKey is not null) doc["previousKey"] = previousKey;
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(doc));
    }

    private void AssertVisibleOnlyIn(TaskScannerService scanner, string project, string key)
    {
        scanner.InvalidateCache();
        var other = project == _source ? _target : _source;
        var card = scanner.FindJob(CardId, project);
        Assert.NotNull(card);
        Assert.Equal(key, card!.Key);
        Assert.Null(scanner.FindJob(CardId, other));
        var visible = TaskStorageLayout.EnumerateJobDirs(_source).Concat(TaskStorageLayout.EnumerateJobDirs(_target)).ToList();
        Assert.Single(visible);
        Assert.Equal(key, TaskLayoutIndex.ReadByKey(project).Keys.Single());
        Assert.Empty(TaskLayoutIndex.ReadByKey(other));
    }

    private (TaskStateMachine Machine, TaskScannerService Scanner, RecordingLogger Logger) Build()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Agent Studio",
            ["WatchPaths:0:Path"] = _source,
            ["WatchPaths:0:RootPath"] = _source,
            ["WatchPaths:1:Name"] = "Coding Agent Chat",
            ["WatchPaths:1:Path"] = _target,
            ["WatchPaths:1:RootPath"] = _target,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var logger = new RecordingLogger();
        return (new TaskStateMachine(scanner, logger), scanner, logger);
    }

    private sealed class RecordingLogger : ILogger<TaskStateMachine>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
