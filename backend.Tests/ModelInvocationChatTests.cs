using System.Text.Json;
using AgentStudio.CliHosting;
using AgentStudio.Orchestrator;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ModelInvocationChatTests
{
    [Fact]
    public async Task Workspace_and_card_session_turns_capture_actual_resume_and_fallback_launches()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("model-usage-chat-");
        try
        {
            var binary = Path.Combine(directory.FullName, "fixture-claude");
            await File.WriteAllTextAsync(binary, """
                #!/bin/sh
                cat >/dev/null
                for arg in "$@"; do
                    if [ "$arg" = "-r" ]; then
                        printf '%s\n' '{"type":"result","is_error":true,"result":"No conversation found with session ID"}'
                        exit 1
                    fi
                done
                printf '%s\n' '{"type":"result","result":"private provider reply","is_error":false,"usage":{"input_tokens":10,"output_tokens":2,"cache_read_input_tokens":0,"cache_creation_input_tokens":0}}'
                """);
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = directory.FullName,
                ["Security:Profile"] = "local",
                ["InstallationTeamMembers:ModelCallLedgerUrl"] = "http://task-server",
                ["ClaudeCli:Path"] = binary,
            }).Build();
            var projects = new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance);
            var workspaces = new WorkspaceRegistry(configuration, NullLogger<WorkspaceRegistry>.Instance);
            using var publisher = new ModelInvocationPublisher(configuration, null!, projects, workspaces,
                NullLogger<ModelInvocationPublisher>.Instance, directory.FullName);
            var modelRegistry = new CliModelRegistry();
            var oneShot = new ClaudeOneShot(configuration, NullLogger<ClaudeOneShot>.Instance,
                new CliUsageParserRegistry([new ClaudeUsageParser()]), modelRegistry, modelCalls: publisher);
            var runner = new OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance,
                oneShotRegistry: new CliOneShotRegistry([oneShot]));
            var sessions = new OrchestratorSessionRegistry(configuration,
                new GlobalOrchestratorSessionStore(configuration, NullLogger<GlobalOrchestratorSessionStore>.Instance),
                NullLogger<OrchestratorSessionRegistry>.Instance);
            var turns = new OrchestratorTurnService(sessions, runner, configuration,
                NullLogger<OrchestratorTurnService>.Instance);
            sessions.Update("task:project-a/AGT-1", record => record with { SessionId = "expired-session" });
            const string privatePrompt = "private workspace and card chat request";

            var workspace = turns.Enqueue("global", new(privatePrompt), actor: "actor-a");
            var card = turns.Enqueue("task:project-a/AGT-1", new(privatePrompt), actor: "actor-b");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (turns.SnapshotStatuses().Count > 0) await Task.Delay(20, deadline.Token);

            var deliveries = new List<ModelInvocationDelivery>();
            await new ModelInvocationOutbox(directory.FullName, "studio", _ => { })
                .FlushAsync<ModelInvocationDelivery>((delivery, _) =>
                {
                    deliveries.Add(delivery);
                    return Task.FromResult(new OneShotLedgerAck("committed"));
                }, default);

            var workspaceUsage = Assert.Single(deliveries, row => row.Context.Correlation == workspace.TurnId);
            Assert.Equal("workspace-chat", workspaceUsage.Context.Kind);
            Assert.Equal(12, workspaceUsage.Usage.Receipt!.PromptTokens + workspaceUsage.Usage.Receipt.Output);
            var cardUsage = deliveries.Where(row => row.Context.Correlation == card.TurnId).ToArray();
            Assert.Equal(2, cardUsage.Length);
            Assert.All(cardUsage, row => Assert.Equal(("card-chat", "project-a", "AGT-1"),
                (row.Context.Kind, row.Context.Project, row.Context.Task)));
            Assert.NotEqual(cardUsage[0].Id, cardUsage[1].Id);
            Assert.Equal("failed", Assert.Single(cardUsage, row => row.Usage.Receipt is null).Usage.Outcome);
            Assert.Equal("completed", Assert.Single(cardUsage, row => row.Usage.Receipt is not null).Usage.Outcome);
            Assert.All(deliveries, row =>
            {
                Assert.StartsWith("launch-hmac-v1:", row.PromptHash);
                Assert.Empty(row.Usage.Responses);
            });
            var json = JsonSerializer.Serialize(deliveries);
            Assert.DoesNotContain(privatePrompt, json);
            Assert.DoesNotContain("private provider reply", json);
            Assert.DoesNotContain("expired-session", json);
        }
        finally { directory.Delete(recursive: true); }
    }
}
