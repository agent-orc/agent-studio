using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Management;
using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5591: how machines are joined, what they say about themselves, and the one forecast.</summary>
public sealed class ServersBriefRulesTests
{
    // clock-independent: the rules are pure and get this fixed time as their now.
    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    // ---- Machines ----------------------------------------------------------

    [Fact]
    public void Two_runner_processes_on_one_machine_are_one_entry_with_both_jobs()
    {
        var machine = Assert.Single(Machines(Report("kori-coding", "kori", CapabilityProtocol.CodingExecutor),
            Report("kori-review", "kori", CapabilityProtocol.ReviewExecutor)));

        Assert.Equal(("kori", "kori"), (machine.Id, machine.Name));
        Assert.Equal("Coding work of the agents and checks of finished work", ServersBriefRules.Job(machine.Roles));
    }

    [Fact]
    public void A_container_and_a_process_with_the_same_kernel_belong_to_the_machine_around_them()
    {
        var studio = new StudioSelfObservation("studio-1", "Studio", null, new(HostPlacementKinds.Vm, KernelId: "k1"), null, "1.0", Now);
        var machines = Machines(studio, [],
            Report("a", "container-a", CapabilityProtocol.CodingExecutor, new(HostPlacementKinds.Container, ParentMachineId: "studio-1")),
            Report("b", "container-b", CapabilityProtocol.ReviewExecutor, new(HostPlacementKinds.Container, KernelId: "k1")),
            Report("c", "other", CapabilityProtocol.CodingExecutor, new(HostPlacementKinds.Vm, KernelId: "k2")));

        Assert.Equal(["studio-1", "other"], machines.Select(machine => machine.Id));
        Assert.Equal(3, machines[0].Sources.Count);
        Assert.True(machines[0].Studio);
    }

    [Fact]
    public void A_retired_runner_is_no_machine_and_an_older_runner_is_one()
    {
        var clients = new[]
        {
            new ClientIdentity { Id = "gone", Kind = ClientIdentityKind.Retired, RunnerDaemonState = "running" },
            new ClientIdentity { Id = "older", DisplayName = "Older", RunnerDaemonState = "running", LastSeenAt = Now },
        };
        var machine = Assert.Single(Machines(null, clients, Report("gone", "gone", CapabilityProtocol.CodingExecutor)));
        Assert.Equal(("older", "Older"), (machine.Id, machine.Name));
    }

    [Theory]
    [InlineData("deploy@build.example.org", "build")]
    [InlineData("Server 1.5", "Server 1.5")]
    [InlineData("root@10.0.0.7", null)]
    [InlineData("10.0.0.7", null)]
    [InlineData("ip-10-0-0-7", null)]
    [InlineData("fe80::1:2", null)]
    [InlineData("/srv/studio", null)]
    public void A_name_shows_no_user_no_address_and_no_path(string raw, string? shown)
        => Assert.Equal(shown, ServerMachines.PublicName(raw));

    [Theory]
    [InlineData("deploy@build.example.org")]
    [InlineData("10.0.0.7")]
    [InlineData("ip-10-0-0-7")]
    public void An_id_that_could_be_an_address_becomes_a_digest(string raw)
        => Assert.Matches("^server-[0-9a-f]{10}$", ServerMachines.PublicId(raw));

    [Fact]
    public void A_reading_takes_the_newest_values_and_the_fullest_disk_of_the_same_quarter_of_an_hour()
    {
        var reading = ServerReading.Newest([new(Now.AddMinutes(-1), null, 40, 50), new(Now.AddMinutes(-5), 20, 30, 80),
            new(Now.AddHours(-2), 90, 90, 99), new(Now.AddHours(1), 1, 1, 1)], Now);
        Assert.Equal(new ServerReading(Now.AddMinutes(-1), 20, 40, 80), reading);
        Assert.Null(ServerReading.Newest([new(Now, null, null, null)], Now));
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void A_clock_that_runs_a_little_ahead_still_measures(int seconds, bool counts)
        => Assert.Equal(counts ? new ServerReading(Now, 20, 30, 40) : null,
            ServerReading.Newest([new(Now.AddSeconds(seconds), 20, 30, 40)], Now));

    // ---- States ------------------------------------------------------------

    [Fact]
    public void A_machine_that_stopped_reporting_is_a_warning_and_keeps_its_last_reading()
    {
        var server = Describe(Facts() with { LastSeenAt = Now.AddHours(-3), Reading = new(Now.AddHours(-3), 22, 60, 40), FreePlaces = 4 });
        Assert.Equal(("warning", "It has not reported for three hours."), (server.State, server.Sentence));
        Assert.Equal((22, 40, Now.AddHours(-3), null), (server.Processor, server.Disk, server.ReadingAt, server.FreePlaces));
        Assert.Equal("It has never reported.", Describe(Facts() with { LastSeenAt = null }).Sentence);
    }

    [Fact]
    public void High_processor_load_alone_is_no_warning()
        => Assert.Equal("ok", Describe(Facts() with { Reading = new(Now, 100, 97, 40) }).State);

    [Theory]
    [InlineData(90, "ok")]
    [InlineData(90.4, "warning")]
    public void A_disk_above_90_percent_is_a_warning(double disk, string state)
        => Assert.Equal(state, Describe(Facts() with { Reading = new(Now, 10, 10, disk) }).State);

    [Fact]
    public void A_machine_without_a_reading_is_not_measured_and_no_warning()
    {
        var server = Describe(Facts() with { Reading = null, Running = null });
        Assert.Equal(("none", "Nobody measures this server yet."), (server.State, server.Sentence));
        Assert.Equal((null, null, null, null), (server.Processor, server.Memory, server.Disk, server.ReadingAt));
    }

    [Fact]
    public void A_needed_backup_that_is_missing_or_old_is_a_warning()
    {
        ServerBrief With(ServerBackupReading? backup) => Describe(Facts() with { Backup = backup });
        Assert.Equal(("warning", "There is no good backup yet."), (With(new(true, null)).State, With(new(true, null)).Sentence));
        var old = With(new(true, new DateTime(2026, 12, 22, 23, 30, 0, DateTimeKind.Utc)));
        // The day of the workspace, not the UTC day.
        Assert.Equal(("warning", "No backup since 23 December."), (old.State, old.Sentence));
        Assert.Equal("ok", With(new(true, Now.AddHours(-48))).State);
        Assert.Equal("warning", With(new(true, Now.AddHours(-49))).State);
        // No data on the machine, or an unreadable backup state: nothing is claimed.
        Assert.Null(With(null).Backup);
        var unread = With(new(false, null));
        Assert.Equal(("ok", true), (unread.State, unread.Backup!.Unread));
    }

    [Theory]
    [InlineData(59, "ok")]
    [InlineData(61, "warning")]
    public void A_hold_on_new_work_is_a_warning_after_one_hour(int minutes, string state)
    {
        var server = Describe(Facts() with { Hold = new("it is too busy", Now.AddMinutes(-minutes)), FreePlaces = 3 });
        Assert.Equal((state, "It takes no new work: it is too busy.", 0), (server.State, server.Sentence, server.FreePlaces));
        Assert.Equal(server.Sentence, server.Hold);
    }

    [Fact]
    public void A_hold_without_a_start_counts_from_the_first_pass_that_saw_it()
    {
        var history = ServersBriefRules.Add(null, null, held: true, Now.AddHours(-2));
        history = ServersBriefRules.Add(history, null, held: true, Now.AddHours(-1));
        Assert.Equal("warning", Describe(Facts() with { Hold = new("it is too busy", null), History = history }).State);
        Assert.Null(ServersBriefRules.Add(history, null, held: false, Now).HeldSinceUtc);
    }

    [Fact]
    public void A_machine_is_held_only_when_everything_that_takes_cards_is_held()
    {
        var paused = Report("one", "kori", CapabilityProtocol.CodingExecutor, admission: new("kori", "operator-drain", null, null, "/secret/path", Now.AddHours(-3)));
        var open = Report("two", "kori", CapabilityProtocol.CodingExecutor);
        var review = Report("three", "kori", CapabilityProtocol.ReviewExecutor);
        Assert.Null(ServerSources.HoldOf(Assert.Single(Machines(paused, open)), Now));
        Assert.Equal(new ServerHold("a person paused it", Now.AddHours(-3)), ServerSources.HoldOf(Assert.Single(Machines(paused, review)), Now));
        // The program that codes is gone while another one still reports.
        var silent = open with { LastSeenAt = Now.AddHours(-2) };
        Assert.Equal(Now.AddHours(-2), ServerSources.HoldOf(Assert.Single(Machines(silent, review)), Now)!.Since);
    }

    [Fact]
    public void A_runner_text_never_reaches_the_reason()
    {
        var telemetry = Telemetry(Now) with { ClaimHold = new("host-disk-pressure", "/srv/data on 10.0.0.7 is full", Now.AddHours(-2), Now) };
        var machine = Assert.Single(Machines(Report("one", "kori", CapabilityProtocol.CodingExecutor) with { Telemetry = telemetry }));
        Assert.Equal("the disk is nearly full", ServerSources.HoldOf(machine, Now)!.Reason);
    }

    [Theory]
    [InlineData(6, 4, "Six cards run here. There is room for four more.")]
    [InlineData(1, 0, "One card runs here. There is no room for more.")]
    [InlineData(0, 2, "No card runs here. There is room for two.")]
    [InlineData(3, null, "Three cards run here.")]
    [InlineData(null, 2, "Nothing needs a look here.")]
    public void A_fine_machine_says_what_runs_there(int? running, int? free, string sentence)
        => Assert.Equal(sentence, Describe(Facts() with { Running = running, FreePlaces = free }).Sentence);

    // ---- Forecast ----------------------------------------------------------

    [Fact]
    public void A_growing_disk_says_when_it_is_full()
    {
        var far = Describe(Facts() with { History = History(60, 60.7, 61.5, 62.2, 62.9, 63.6, 64.3) });
        Assert.Equal("At this pace the disk is 90 percent full in five weeks.", far.Forecast);
        Assert.Equal(("ok", far.Forecast), (far.State, far.Sentence));

        var near = Describe(Facts() with { History = History(74, 75, 76, 77, 78, 79, 80) });
        Assert.Equal(("warning", "At this pace the disk is 90 percent full in ten days."), (near.State, near.Sentence));
    }

    [Fact]
    public void Without_growth_on_most_days_there_is_no_forecast()
    {
        Assert.Null(Describe(Facts() with { History = History(60, 60, 60, 60, 60, 60, 60) }).Forecast);
        Assert.Null(Describe(Facts() with { History = History(66, 65, 64, 63, 62, 61, 60) }).Forecast);
        // One jump is no pace.
        Assert.Null(Describe(Facts() with { History = History(60, 60, 60, 70, 70, 70, 70) }).Forecast);
    }

    [Fact]
    public void Six_values_say_nothing()
        => Assert.Null(Describe(Facts() with { History = History(70, 72, 74, 76, 78, 80) }).Forecast);

    // ---- Days --------------------------------------------------------------

    [Fact]
    public void A_day_holds_one_value_and_a_repeated_reading_does_not_count_twice()
    {
        var first = ServersBriefRules.Add(null, new(Now.AddMinutes(-10), 10, 20, 30), false, Now.AddMinutes(-10));
        var repeated = ServersBriefRules.Add(first, new(Now.AddMinutes(-10), 10, 20, 30), false, Now);
        var second = ServersBriefRules.Add(repeated, new(Now, 30, 40, 31), false, Now);

        var day = Assert.Single(ServersBriefRules.Days(second, Now));
        Assert.Equal(new ServerDayValues("2026-12-27", 20, 30, 31), day);
    }

    [Fact]
    public void An_old_reading_fills_no_day_and_only_fourteen_days_stay()
    {
        Assert.Empty(ServersBriefRules.Add(null, new(Now.AddDays(-1), 10, 20, 30), false, Now).Days);
        ServerHistoryDocument? history = null;
        for (var back = 20; back >= 0; back--)
            history = ServersBriefRules.Add(history, new(Now.AddDays(-back), 10, 20, 30), false, Now.AddDays(-back));
        var days = ServersBriefRules.Days(history, Now);
        Assert.Equal((14, "2026-12-14", "2026-12-27"), (days.Count, days[0].Day, days[^1].Day));
    }

    // ---- Size --------------------------------------------------------------

    [Fact]
    public void Ten_full_machines_stay_below_30_kilobytes_and_keep_every_state()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var full = History([.. Enumerable.Range(0, 14).Select(day => 50.1 + day)]);
        ServersBriefResponse Answer(int cards) => new(Now, ServersBriefRules.Order(Enumerable.Range(0, 10).Select(index =>
            Describe(Facts() with
            {
                Id = "server-" + index, Name = "Server number " + index, History = full, Running = cards,
                Roles = ["studio", "coding", "review", "gate", "post"], Backup = new(true, Now), Hold = new("it is too busy", Now),
                Cards = Enumerable.Range(0, cards).Select(card => new ServerCard("AGT-" + card, new string('ü', 300), new string('p', 90))).ToArray(),
            }))));

        var usual = ServersBriefRules.Fit(Answer(2), json);
        Assert.Null(usual.Shortened);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(usual, json).Length, 1, 29_999);
        var many = ServersBriefRules.Fit(Answer(40), json);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(many, json).Length, 1, 29_999);
        Assert.Equal((10, "cards"), (many.Servers.Count, many.Shortened));
        Assert.All(many.Servers, server => Assert.Equal((40, 14), (server.Running, server.History.Count)));
    }

    [Fact]
    public void Machines_that_need_a_look_come_first()
    {
        var servers = ServersBriefRules.Order([Describe(Facts() with { Name = "A" }), Describe(Facts() with { Name = "Z", LastSeenAt = null }),
            Describe(Facts() with { Name = "B", Reading = null })]);
        Assert.Equal(["Z", "A", "B"], servers.Select(server => server.Name));
    }

    // ---- Help --------------------------------------------------------------

    private static ServerBrief Describe(ServerFacts facts)
        => ServersBriefRules.Describe(facts, Now, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));

    private static ServerFacts Facts() => new("kori", "Kori", ["coding"], Now, new(Now, 22, 60, 40), [], 6, 4, null, null, null);

    /// <summary>One disk value per day, the last one today.</summary>
    private static ServerHistoryDocument History(params double[] disks) => new(Now, null, disks.Select((disk, index) =>
        (Day: ServersBriefRules.Day(Now.AddDays(index + 1 - disks.Length)), Disk: disk))
        .ToDictionary(day => day.Day, day => new ServerDay(20, 1, 30, 1, day.Disk)));

    private static HostTelemetrySnapshotDto Telemetry(DateTime at) => new(at, 22, 1, 1, 1, 60, 100, 0, 0, 0, 0, 4, 1);

    private static RunnerCapabilitySnapshotDto Report(string id, string host, string capability, HostPlacementDto? placement = null,
        RemoteHostAdmissionDto? admission = null) => new(id, id, host, "instance", "v1", 1, "active", Now.AddDays(-1), Now,
        admission ?? new(host, "open", null, null, null, null), [new(capability, "executor", "ready", "healthy", null, Now, Now, true, null, null, null, null, 0, null, null, null, [], [])],
        Telemetry(Now) with { Placement = placement });

    private static IReadOnlyList<ServerMachine> Machines(params RunnerCapabilitySnapshotDto[] reports) => Machines(null, [], reports);

    private static IReadOnlyList<ServerMachine> Machines(StudioSelfObservation? studio, ClientIdentity[] clients,
        params RunnerCapabilitySnapshotDto[] reports)
        => ServerMachines.Join(ServerSources.From(new(reports, [], null, "not-required", [], new(studio)), clients, [], _ => null, [], Now),
            new Dictionary<string, string>());
}
