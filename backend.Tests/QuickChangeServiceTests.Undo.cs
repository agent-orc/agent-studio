using System.Net;
using System.Net.Http.Json;
using AgentStudio.Deploy;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class QuickChangeServiceTests
{
    private async Task UndoAsync(string key, HttpStatusCode expected = HttpStatusCode.Accepted, params string[] above)
    {
        using var client = Client();
        using var result = await client.PostAsJsonAsync($"/api/projects/{Project}/deploy/quick-changes/{key}/undo", new { above });
        Assert.True(result.StatusCode == expected, $"{result.StatusCode}: {await result.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task Undo_rejects_a_changed_stack_before_saving_or_offering_a_rollback()
    {
        StaticBeta();
        await LiveAsync("QC-1");
        await LiveAsync("QC-2", "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n");
        await UndoAsync("QC-1", HttpStatusCode.Conflict);
        await UndoAsync("QC-1", HttpStatusCode.Conflict, "QC-3");
        using var client = Client();
        using var legacy = await client.PostAsync($"/api/projects/{Project}/deploy/quick-changes/QC-1/undo", null);
        Assert.Equal(HttpStatusCode.Conflict, legacy.StatusCode);
        Live.Advance();
        Assert.Null(Quick("QC-1").Reason);
        Assert.Null(Quick("QC-2").Reason);
        Assert.DoesNotContain(QuickJobs, job => job.IsRollback);
    }

    [Fact]
    public async Task Undo_in_Beta_replaces_the_whole_stack_once_and_keeps_both_cards()
    {
        var before = StaticBeta();
        await LiveAsync("QC-1");
        await LiveAsync("QC-2", "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n");
        using var client = Client();
        using var response = await client.GetAsync($"/api/projects/{Project}/deploy/quick-wishes");
        response.EnsureSuccessStatusCode();
        using var snapshot = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var changes = snapshot.RootElement.GetProperty("changes");
        var first = changes.EnumerateArray().Single(item => item.GetProperty("record").GetProperty("cardKey").GetString() == "QC-1");
        Assert.True(first.GetProperty("current").GetBoolean());
        Assert.Equal("QC-2", Assert.Single(first.GetProperty("above").EnumerateArray()).GetString());
        await UndoAsync("QC-1", HttpStatusCode.Accepted, "QC-2");
        await UndoAsync("QC-1", HttpStatusCode.Accepted, "QC-2");
        Assert.StartsWith("Undone by ", Quick("QC-1").Reason);
        Live.Advance();
        Assert.Equal(before.Id, Assert.Single(QuickJobs, job => job.IsRollback).ReleaseId);
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);
        OnHost();
        Live.Advance();
        Assert.Equal(before.Id, InBeta.Id);
        Assert.Equal(QuickChangeStates.TakenBack, Quick("QC-1").State);
        Assert.Equal(QuickChangeStates.TakenBack, Quick("QC-2").State);
        Assert.True(Directory.Exists(Folder("QC-1")) && Directory.Exists(Folder("QC-2")));
        await UndoAsync("QC-1", HttpStatusCode.OK);
        Live.Advance();
        Assert.Single(QuickJobs, job => job.IsRollback);
    }

    [Fact]
    public async Task Undo_of_Studio_waits_for_the_host_and_restores_the_link()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        var previous = _link;
        await GreenAsync("QC-2", Second, QuickMarkTargets.Master);
        Work();
        await UndoAsync("QC-1", HttpStatusCode.Conflict);
        Assert.Null(Quick("QC-1").Reason);
        await UndoAsync("QC-2");
        Assert.Equal(QuickChangeStates.Live, Quick("QC-2").State);
        Work();
        Assert.Equal(previous, _link);
        Assert.Equal(QuickChangeStates.TakenBack, Quick("QC-2").State);
        Assert.StartsWith("Undone by ", Quick("QC-2").Reason);
        await UndoAsync("QC-2", HttpStatusCode.OK);
        Assert.Null(Master.Claim());
    }
}
