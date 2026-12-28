using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Operator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5591: what the stored days of a machine survive.</summary>
public sealed class ServerHistoryStoreTests : IDisposable
{
    // clock-independent: the rules are pure and get this fixed time as their now.
    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "server-history-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_root, "server-history", "kori.json");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void A_restart_keeps_the_day_the_hold_and_the_reading_that_was_counted()
    {
        var saved = Add(null, 10, Now);
        Store().Save("kori", saved);

        var loaded = Store().Load("kori")!;
        Assert.Equal((saved.ReadingAtUtc, saved.HeldSinceUtc), (loaded.ReadingAtUtc, loaded.HeldSinceUtc));
        Assert.Equal(DateTimeKind.Utc, loaded.HeldSinceUtc!.Value.Kind);
        // The same reading after the restart does not count twice.
        Assert.Equal(1, Assert.Single(Add(loaded, 10, Now).Days).Value.ProcessorReadings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_write_shows_no_value_as_stored_and_the_next_pass_repeats_it(bool replacedBeforeFailure)
    {
        var writer = new FailingWriter();
        var store = Store(writer);
        store.Save("kori", Add(null, 10, Now));
        writer.Fails = true;
        writer.WritesFirst = replacedBeforeFailure;
        Assert.Throws<IOException>(() => store.Save("kori", Add(store.Load("kori"), 30, Now.AddMinutes(5))));

        // The disk decides which version holds.
        Assert.Equal(replacedBeforeFailure ? 20 : 10, Assert.Single(store.Load("kori")!.Days).Value.Processor);
        writer.Fails = false;
        store.Save("kori", Add(store.Load("kori"), 30, Now.AddMinutes(5)));
        var day = Assert.Single(Store().Load("kori")!.Days).Value;
        Assert.Equal((20, 2), (day.Processor, day.ProcessorReadings));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"days":{"2026-12-27":null}}""")]
    [InlineData("""{"days":{"2026-12-2x":{"disk":40}}}""")]
    public void A_damaged_file_is_kept_beside_and_the_history_starts_again(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        var store = Store();
        Assert.Null(store.Load("kori"));
        Assert.Equal(content, File.ReadAllText(FilePath + ".unreadable"));
        store.Save("kori", Add(null, 10, Now));
        Assert.Single(Store().Load("kori")!.Days);
    }

    private static ServerHistoryDocument Add(ServerHistoryDocument? history, double processor, DateTime at)
        => ServersBriefRules.Add(history, new(at, processor, 30, 40), held: true, at);

    private ServerHistoryStore Store(IAtomicJsonFileWriter? writer = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection([new("TaskRepository", _root)]).Build(),
        writer ?? new AtomicJsonFileWriter(), NullLogger<ServerHistoryStore>.Instance);

    private sealed class FailingWriter : IAtomicJsonFileWriter
    {
        internal bool Fails { get; set; }
        internal bool WritesFirst { get; set; }

        public void Write(string path, string content)
        {
            if (!Fails || WritesFirst) File.WriteAllText(path, content);
            if (Fails) throw new IOException("disk full");
        }
    }
}
