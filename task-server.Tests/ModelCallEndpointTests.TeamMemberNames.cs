using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TaskServer.Tests;

public sealed partial class ModelCallTeamMemberNamesEndpointTests : ModelCallEndpointTestBase
{
    // AGT-4986: the ledger writes the team member names, renames rows written with the earlier
    // spelling when it opens, and keeps replay hashes valid for both.
    [Fact]
    public async Task Ledger_writes_team_member_names_and_renames_earlier_rows_once()
    {
        using var data = new TempDirectory();
        var credential = Guid.NewGuid().ToString("N");
        var engineCredential = Guid.NewGuid().ToString("N");
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(now);
        var at = now.ToUnixTimeMilliseconds();
        const string backfill = "/api/v1/management/model-calls/project-a/backfill";
        var fact = new ModelCallBackfillFact("team-member", new string('c', 64), at - 86_400_000L, "gpt-5",
            null, "unlinked", "receipt", 7, 0, 0, 2);
        var context = new ModelInvocationContext("team-member", null, "project-a", null, "member-run",
            TeamMember: "prs_one", Mode: "live");
        var alias = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("member-run")));
        var delivery = new ModelInvocationDelivery(Guid.NewGuid().ToString("N"), "studio", "host-a", "codex",
            "gpt-6-sol", null, null, context, new(at, "completed", true, null,
                [new OneShotResponseUsage(alias, "gpt-6-sol", 12, 0, null, 2, null, "standard",
                    SingleRequest: true, PromptTokens: 12, RequestStartedAtMs: at - 1000)]));
        string importer;
        string publisher;

        await using (var factory = new Factory(data.Path, credential, engineCredential, clock))
        {
            using var owner = Client(factory, credential);
            await PostAsync(owner, "/api/v1/workspaces", new CreateWorkspaceRequest("Ledger", "ledger-workspace"));
            await PostAsync(owner, "/api/v1/projects", new CreateProjectRequest("ledger-workspace", "Ledger", "AGT", "project-a"));
            importer = await ProvisionImporterAsync(owner);
            publisher = (await factory.Services.GetRequiredService<TaskServerStore>().CreatePrincipalAsync(
                new("ledger", TaskServerPrincipalKinds.Studio, [TaskServerScopes.ModelCallsPublish, TaskServerScopes.TasksRead]),
                "fixture", default)).Credential!;
            using var studio = Client(factory, publisher);
            Assert.Equal("committed", await Publish(studio));
            using var import = Client(factory, importer);
            Assert.Equal(new(1, 0, 0), await Stage(import));
        }

        var written = Rows();
        Assert.Equal("team-member", written.Backfill);
        Assert.Contains("\"Step\":\"team-member\"", written.Source);
        Assert.Contains("\"TeamMember\":\"prs_one\"", written.Source);
        Assert.DoesNotContain("ersona", written.Source);

        // Rows as an earlier Task Server wrote them.
        Execute("""
            UPDATE model_call_backfill SET source = 'persona';
            UPDATE one_shot_execution SET source_json = json_remove(json_set(json_set(json_set(source_json,
                '$.Step', 'persona'), '$.Invocation.Kind', 'persona'),
                '$.Invocation.Persona', json_extract(source_json, '$.Invocation.TeamMember')), '$.Invocation.TeamMember');
            """);
        Assert.Contains("\"Persona\":\"prs_one\"", Rows().Source);

        await using (var restarted = new Factory(data.Path, credential, engineCredential, clock))
        {
            using var studio = Client(restarted, publisher);
            Assert.Equal("replayed", await Publish(studio));
            using var import = Client(restarted, importer);
            Assert.Equal(new(0, 1, 0), await Stage(import));
            Assert.Equal(new(0, 1, 0), await Stage(import, fact with { Source = TeamMemberDataNames.LegacyKind }));
        }

        var migrated = Rows();
        Assert.Equal("team-member", migrated.Backfill);
        Assert.Contains("\"Step\":\"team-member\"", migrated.Source);
        Assert.Contains("\"Kind\":\"team-member\"", migrated.Source);
        Assert.Contains("\"TeamMember\":\"prs_one\"", migrated.Source);
        Assert.DoesNotContain("ersona", migrated.Source);

        await using (var again = new Factory(data.Path, credential, engineCredential, clock))
        {
            using var import = Client(again, importer);
            Assert.Equal(new(0, 1, 0), await Stage(import));
        }
        Assert.Equal(migrated, Rows());

        async Task<string> Publish(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/model-calls/invocations", delivery);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<OneShotLedgerAck>())!.Disposition;
        }

        async Task<ModelCallBackfillAck> Stage(HttpClient client, ModelCallBackfillFact? supplied = null)
        {
            using var response = await client.PostAsJsonAsync(backfill, new ModelCallBackfillBatch([supplied ?? fact]));
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ModelCallBackfillAck>())!;
        }

        (string Backfill, string Source, string Hash) Rows()
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT (SELECT group_concat(source || '/' || payload_hash) FROM model_call_backfill),
                       (SELECT source_json FROM one_shot_execution), (SELECT delivery_hash FROM one_shot_execution);
                """;
            using var row = command.ExecuteReader();
            Assert.True(row.Read());
            var backfillRow = row.GetString(0);
            return (backfillRow[..backfillRow.IndexOf('/')], row.GetString(1), row.GetString(2) + backfillRow);
        }

        void Execute(string sql)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        SqliteConnection Open()
        {
            SqliteConnection.ClearAllPools();
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(data.Path, "model-calls.sqlite"), Pooling = false,
            }.ToString());
            connection.Open();
            return connection;
        }
    }
}
