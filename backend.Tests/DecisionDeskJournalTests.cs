extern alias TaskServerAssembly;

using AgentStudio.DecisionRecords;

using System.Net;
using System.Net.Http.Json;
using AgentStudio.Magazine;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using OperatorJournalArticle = TaskServerAssembly::AgentStudio.TaskServer.OperatorJournalArticle;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DecisionDeskActionTests
{
    public sealed class DecisionDeskJournalTests : IDisposable
    {
        private const string OtherCard = "ALPHA-2";
        private const string ArticlePath = "/api/magazine/installation/review-decisions";
        private const string AttachPath = "/api/operator/log/article";
        private readonly DecisionDeskActionTests _fixture = new();

        [Fact]
        public async Task Owner_and_delegated_decisions_survive_restart_and_share_an_exact_revision()
        {
            _fixture.WriteCard();
            _fixture.WriteCard(key: OtherCard);
            string ownerId, ownerToken, csrf, actor, grantId;
            DecisionDeskReceipt direct, delegated;
            using (var host = _fixture.Build(networked: true, runQueue: true))
            {
                host.Services.GetRequiredService<ProjectSettingsService>().SetExecutionSettings(Project, "manual", "remote-runner");
                var security = host.Services.GetRequiredService<AccessSecurityStore>();
                var first = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
                var owner = security.AuthenticateSession(first.SessionToken)!;
                var totp = security.BeginTotpEnrollment(owner);
                security.ConfirmTotpEnrollment(owner, SecondFactorCodes.CurrentTotp(totp, _fixture._clock.GetUtcNow().UtcDateTime));
                _fixture._clock.Advance(TimeSpan.FromSeconds(30));
                var login = security.Login("desk.owner", Password, "journal-test",
                    SecondFactorCodes.CurrentTotp(totp, _fixture._clock.GetUtcNow().UtcDateTime));
                owner = security.AuthenticateSession(login.SessionToken)!;
                _fixture._clock.Advance(TimeSpan.FromSeconds(30));
                owner = security.ConfirmStepUp(owner, StepUpActions.StandingGrantIssue, SecondFactorCodes.CurrentTotp(totp, _fixture._clock.GetUtcNow().UtcDateTime));
                (ownerId, ownerToken, csrf) = (owner.User.Id, login.SessionToken, login.CsrfToken);
                var agent = security.CreateOperatorAgent(new CreateOperatorAgentRequest("desk operator", null,
                    [new IamGrantRequest(IamRoles.OperatorAgent, IamScope.ForProject(Project))]), ownerId);
                grantId = security.CreateStandingGrant(new CreateStandingGrantRequest(agent.Id, [OperatorOperationIds.CardSteer],
                    new StandingGrantScope(OperatorScopeKinds.Project, Project), 5, null, null, "Send delivery back with a concrete next step"), owner).Id;
                var session = security.StartOperatorSession(agent.Id, new StartOperatorSessionRequest(null, null), ownerId);
                actor = TimelineActors.OperatorAgent(agent.Id, session.Session.Id);

                using var ownerClient = OwnerClient(host, ownerToken, csrf);
                direct = await Receipt(Command(ownerClient, "accept", await Detail(ownerClient)), HttpStatusCode.OK);
                using var operatorClient = Client(host, session.Secret);
                operatorClient.DefaultRequestHeaders.Remove("X-Client-Id");
                operatorClient.DefaultRequestHeaders.Add("X-Client-Id", TimelineActors.Human(ownerId));
                var detail = await Detail(operatorClient, OtherCard);
                var request = new OperatorDecisionFact(OperatorDecisionTypes.HumanReviewReady, detail.OccurrenceId,
                    Project, OtherCard, "Review the delivery.", _fixture._clock.GetUtcNow().UtcDateTime, []);
                var published = Assert.Single(host.Services.GetRequiredService<OperatorDecisionLog>().Append([request]));
                Assert.NotNull(published.DecisionId);
                delegated = await Receipt(Command(operatorClient, "send-back", detail, instruction: Prompt, card: OtherCard), HttpStatusCode.OK);
                Assert.Contains(published.DecisionId, delegated.SourceDecisionIds);
                Assert.Equal(delegated.Id, (await Receipt(Command(operatorClient, "send-back", detail, instruction: Prompt, card: OtherCard), HttpStatusCode.OK)).Id);
                Assert.Equal(2, (await Journal(ownerClient)).Length);
                Assert.All(await Journal(ownerClient), entry => Assert.Null(entry.Article));
            }

            using var restarted = _fixture.Build(networked: true);
            using var reader = OwnerClient(restarted, ownerToken, csrf);
            var history = await Journal(reader);
            var human = Assert.Single(history, entry => entry.Decision?.ReceiptId == direct.Id);
            Assert.Equal(TimelineActors.Human(ownerId), human.Actor);
            Assert.Equal("direct", human.Decision!.Attribution);
            Assert.Null(human.Decision.DelegatedBy);
            var row = Assert.Single(history, entry => entry.Decision?.ReceiptId == delegated.Id);
            Assert.Equal(actor, row.Actor);
            Assert.Equal("delegated", row.Decision!.Attribution);
            Assert.Equal(TimelineActors.Human(ownerId), row.Decision.DelegatedBy);
            // AGT-4747: a send-back (card.steer) is free by default, so no standing grant admits it.
            Assert.Null(row.Decision.GrantId);
            Assert.NotNull(grantId);
            Assert.Equal(OtherCard, Assert.Single(row.CardKeys));
            Assert.Equal(delegated.ResolvedAtUtc!.Value.UtcDateTime, row.TimeUtc);
            Assert.Equal(Reason, row.Decision.Reason);
            Assert.Equal("send-back", row.Decision.Choice);
            Assert.Equal(Prompt, row.Decision.Instruction);
            Assert.Equal(TaskStates.Ready, row.Decision.Lane);
            Assert.Equal("queued", row.Decision.FollowUp);
            Assert.Equal(delegated.Id, row.Decision.NextRoundId);
            Assert.Contains(OtherCard, row.Decision.Timeline);
            Assert.Single(row.AuditIds);
            Assert.NotNull(delegated.DecisionId);
            Assert.Equal(delegated.DecisionId, row.Decision.DecisionId);
            Assert.Equal(delegated.DecisionId, row.DecisionId);
            Assert.Equal(delegated.SourceDecisionIds, row.Decision.SourceDecisionIds);
            var records = restarted.Services.GetRequiredService<StudioDecisionStore>();
            Assert.Equal(StudioDecisionStatuses.Decided, records.Read(delegated.DecisionId)!.Status);
            Assert.All(delegated.SourceDecisionIds, id => Assert.NotNull(records.Read(id)));

            var receiptIds = new[] { direct.Id, delegated.Id };
            using (var absent = await Attach(reader, 1, receiptIds))
                Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
            Assert.All(await Journal(reader), entry => Assert.Null(entry.Article));
            var firstRevision = await Publish(reader, ArticlePath, "The original decision account.");
            using (var partial = await Attach(reader, firstRevision.Revision, [direct.Id, new string('0', 64)]))
                Assert.Equal(HttpStatusCode.NotFound, partial.StatusCode);
            Assert.All(await Journal(reader), entry => Assert.Null(entry.Article));
            var blockedWrite = Path.Combine(_fixture._root, ".operator", "operator-log.jsonl.tmp");
            Directory.CreateDirectory(blockedWrite);
            try
            {
                using var failed = await Attach(reader, firstRevision.Revision, receiptIds);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
                Assert.All(await Journal(reader), entry => Assert.Null(entry.Article));
            }
            finally { Directory.Delete(blockedWrite); }
            using (var attached = await Attach(reader, firstRevision.Revision, receiptIds))
                attached.EnsureSuccessStatusCode();
            using (var replayed = await Attach(reader, firstRevision.Revision, receiptIds))
                replayed.EnsureSuccessStatusCode();

            var second = await Publish(reader, ArticlePath, "A subsequent account.", firstRevision.Revision);
            using (var replace = await Attach(reader, second.Revision, receiptIds))
                Assert.Equal(HttpStatusCode.Conflict, replace.StatusCode);
            var cited = await Journal(reader);
            Assert.Equal(2, cited.Length);
            Assert.All(cited, entry => Assert.Equal(firstRevision, entry.Article));
            Assert.Equal("The original decision account.",
                (await reader.GetFromJsonAsync<MagazineArticle>($"{ArticlePath}?revision={cited[0].Article!.Revision}"))!.Body);
        }

        [Fact]
        public async Task Legacy_attribution_stays_unknown_and_citations_follow_magazine_access()
        {
            using var host = _fixture.Build(networked: true);
            var registry = host.Services.GetRequiredService<ProjectRegistry>();
            var security = host.Services.GetRequiredService<AccessSecurityStore>();
            var owner = security.Bootstrap(new BootstrapRequest("desk.owner", Password, null));
            using var writer = OwnerClient(host, owner.SessionToken, owner.CsrfToken);
            using var posted = await writer.PostAsJsonAsync("/api/operator/log",
                new OperatorLogRequest(Project, "decided", "Review disposition recorded in the evening log.", [Key], ["legacy-audit"]));
            posted.EnsureSuccessStatusCode();
            var legacy = Assert.Single(await Journal(writer));
            Assert.Null(legacy.Decision);
            Assert.Null(legacy.Article);
            var postedEntry = (await posted.Content.ReadFromJsonAsync<OperatorLogEntry>())!;
            Assert.NotNull(postedEntry.DecisionId);
            Assert.Equal(postedEntry.DecisionId, legacy.DecisionId);
            var manual = host.Services.GetRequiredService<StudioDecisionStore>().Read(postedEntry.DecisionId)!;
            Assert.Equal(legacy.Text, manual.Question);

            var beta = registry.FindByIdOrDisplayName("beta")!;
            var betaArticle = $"/api/magazine/project:{beta.Id}/outside-project";
            await Publish(writer, betaArticle, "Private beta report.");
            using var foreign = await writer.PostAsJsonAsync(AttachPath,
                new { project = Project, scope = "project:" + beta.Id, slug = "outside-project", revision = 1, cursors = new[] { legacy.Cursor } });
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            var reference = await Publish(writer, ArticlePath, "Historical account.");
            using (var attached = await Attach(writer, reference.Revision, cursors: [legacy.Cursor]))
                attached.EnsureSuccessStatusCode();
            var linked = Assert.Single(await Journal(writer));
            Assert.Equal(reference, linked.Article);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(legacy),
                System.Text.Json.JsonSerializer.Serialize(linked with { Article = null }));

            var token = security.CreateApiToken(new CreateApiTokenRequest("alpha reader", StudioRoles.Viewer,
                [Project], _fixture._clock.GetUtcNow().UtcDateTime.AddDays(1)), owner.User.Id);
            using var scoped = Client(host, token.Secret);
            var visible = Assert.Single(await Journal(scoped));
            Assert.Null(visible.Article);
            Assert.True(visible.ArticleRestricted);
            using var denied = await scoped.GetAsync($"{ArticlePath}?revision={reference.Revision}");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.DoesNotContain("Historical account.", await denied.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task Journal_io_failure_recovers_from_applied_receipt_without_moving_the_card_again()
        {
            _fixture.WriteCard();
            var journalPath = Path.Combine(_fixture._root, ".operator", "operator-log.jsonl");
            Directory.CreateDirectory(journalPath);
            DecisionDeskReceipt confirmed;
            DecisionSource detail;
            using (var initial = _fixture.Build())
            using (var client = Client(initial))
            {
                detail = await Detail(client);
                confirmed = await Receipt(Command(client, "accept", detail), HttpStatusCode.OK);
                Assert.Equal("applied", confirmed.Status);
                Assert.False(confirmed.JournalProjected);
                Assert.Equal(TaskStates.Completed, _fixture.Find(initial).State);
            }

            Directory.Delete(journalPath);
            using var restarted = _fixture.Build();
            using var reader = Client(restarted);
            var recovered = Assert.Single(await Journal(reader));
            Assert.Equal(confirmed.Id, recovered.Decision?.ReceiptId);

            var replay = await Receipt(Command(reader, "accept", detail), HttpStatusCode.OK);
            Assert.True(replay.JournalProjected);
            Assert.Equal(confirmed.Id, replay.Id);
            Assert.Single(await Journal(reader));
            Assert.Single(_fixture.Events(restarted), row => row.Kind == TimelineEventKinds.LaneChanged
                && row.Details?.GetValueOrDefault("operationId") == confirmed.Id);
        }

        internal static async Task<OperatorLogEntry[]> Journal(HttpClient client)
        {
            using var response = await client.GetAsync("/api/operator/log?kind=decided&project=" + Project);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JournalPage>())!.Entries;
        }

        private sealed record JournalPage(OperatorLogEntry[] Entries);

        private static HttpClient OwnerClient(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host,
            string session, string csrf)
        {
            var client = Client(host);
            client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session}");
            client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
            client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
            return client;
        }

        private static async Task<OperatorJournalArticle> Publish(HttpClient client, string path, string body, int? previous = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, path)
            {
                Content = JsonContent.Create(new { title = "Review decisions", summary = "An account of delivery decisions.", body, kind = "decision-brief" }),
            };
            if (previous is { } revision) request.Headers.TryAddWithoutValidation("If-Match", $"\"{revision}\"");
            using var response = await client.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<OperatorJournalArticle>())!;
        }

        private static Task<HttpResponseMessage> Attach(HttpClient client, int revision, string[]? ids = null, long[]? cursors = null)
            => client.PostAsJsonAsync(AttachPath, new { project = Project, scope = "installation", slug = "review-decisions",
                revision, receiptIds = ids, cursors });

        public void Dispose() => _fixture.Dispose();
    }
}
