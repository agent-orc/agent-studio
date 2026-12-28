using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;

namespace AgentStudio.Tests;

/// <summary>Second-factor confirmations for tests: each one is bound to one action, as in Studio.</summary>
internal static class StepUpTestSupport
{
    private const string RequestDigest = "sha256:test-request";

    /// <summary>
    /// Confirms <paramref name="action"/> for a direct store call and returns
    /// the principal as the running request presents it.
    /// </summary>
    internal static HumanPrincipal ConfirmStepUp(this AccessSecurityStore store, HumanPrincipal owner, string action, string? code,
        string digest = RequestDigest)
    {
        var running = owner with { RequestDigest = digest };
        store.VerifyStepUp(running, code, new StepUpPurpose(action, digest));
        return running;
    }

    /// <summary>Confirms the HTTP request a test sends next: this method and path with this JSON body.</summary>
    internal static async Task ConfirmRequestAsync(this AccessSecurityStore store, HumanPrincipal owner, string? code,
        HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, body.GetType()) };
        store.VerifyStepUp(owner, code, await StepUpPurposeRequest.ResolveAsync(await PurposeOf(request), default));
    }

    /// <summary>The purpose of one HTTP request, exactly as the client sends it.</summary>
    internal static async Task<StepUpPurposeRequest> PurposeOf(HttpRequestMessage request)
    {
        var uri = new Uri(new Uri("https://studio.test"), request.RequestUri!);
        return new StepUpPurposeRequest(ActionOf(request.Method, uri.AbsolutePath), request.Method.Method, uri.AbsolutePath, uri.Query,
            request.Content is null ? null : await request.Content.ReadAsStringAsync());
    }

    /// <summary>A browser client whose user answers the step-up dialog; see <see cref="StepUpDialogHandler"/>.</summary>
    /// <param name="arrangeAccess">
    /// Creates users, tokens, roles and operator sessions as if each were confirmed, for a test that is about something else.
    /// </param>
    internal static HttpClient CreateStepUpClient(this WebApplicationFactory<Program> factory, string baseAddress = "https://studio.test",
        bool arrangeAccess = false)
        => factory.CreateDefaultClient(new Uri(baseAddress), arrangeAccess
            ? [new StepUpDialogHandler(), new ArrangedAccessHandler(factory.Services.GetRequiredService<AccessSecurityStore>()), new RedirectHandler(), new CookieContainerHandler()]
            : [new StepUpDialogHandler(), new RedirectHandler(), new CookieContainerHandler()]);

    private static readonly HashSet<string> AccessActions = new(StringComparer.Ordinal)
    {
        StepUpActions.ApiTokenCreate, StepUpActions.ServiceAccountCreate, StepUpActions.ServiceAccountTokenCreate, StepUpActions.RoleBindingAdd,
        StepUpActions.GroupMembersAdd, StepUpActions.OperatorAgentCreate, StepUpActions.OperatorSessionStart, StepUpActions.OperatorSessionRenew,
        StepUpActions.UserCreate, StepUpActions.UserInvite, StepUpActions.UserAccessWiden, StepUpActions.UserPasswordReset,
        StepUpActions.RunnerEnrollmentCreate, StepUpActions.RunnerCredentialIssue, StepUpActions.RunnerProjectsAdd, StepUpActions.RunnerRenewalEnable,
    };

    /// <summary>Confirms each change of access right before it is sent; every other request keeps its own confirmation.</summary>
    private sealed class ArrangedAccessHandler(AccessSecurityStore store) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Delete)
            {
                var purpose = await PurposeOf(request);
                if (AccessActions.Contains(purpose.Action!)) store.Admit(await StepUpPurposeRequest.ResolveAsync(purpose, cancellationToken));
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private static string ActionOf(HttpMethod method, string path)
    {
        const string iam = "/api/auth/iam/";
        bool Under(string prefix) => path.StartsWith(prefix, StringComparison.Ordinal);
        bool Ends(string suffix) => path.EndsWith(suffix, StringComparison.Ordinal);
        return path switch
        {
            "/api/auth/api-tokens" => StepUpActions.ApiTokenCreate,
            "/api/auth/users" => StepUpActions.UserCreate,
            "/api/auth/invitations" => StepUpActions.UserInvite,
            "/api/auth/runner-enrollments" => StepUpActions.RunnerEnrollmentCreate,
            _ when Under("/api/auth/users/") => Ends("/reset-password") ? StepUpActions.UserPasswordReset
                : method == HttpMethod.Put ? StepUpActions.UserAccessWiden : StepUpActions.SessionRevoke,
            _ when Under("/api/auth/runners/") => Ends("/credentials") ? StepUpActions.RunnerCredentialIssue
                : Ends("/projects") ? StepUpActions.RunnerProjectsAdd : StepUpActions.RunnerRenewalEnable,
            iam + "bindings" => StepUpActions.RoleBindingAdd,
            iam + "service-accounts" => StepUpActions.ServiceAccountCreate,
            iam + "operator-agents" => StepUpActions.OperatorAgentCreate,
            _ when Under(iam + "groups/") => StepUpActions.GroupMembersAdd,
            _ when Under(iam + "service-accounts/") => StepUpActions.ServiceAccountTokenCreate,
            _ when Under(iam + "operator-agents/") && Ends("/sessions") => StepUpActions.OperatorSessionStart,
            _ when Under(iam + "operator-agents/") && Ends("/renew") => StepUpActions.OperatorSessionRenew,
            _ when Under("/api/auth/runner-enrollment-requests/") => StepUpActions.HostEnrollmentApprove,
            _ when Under(iam + "standing-grants") => Ends("/renew") ? StepUpActions.StandingGrantRenew : StepUpActions.StandingGrantIssue,
            _ when Under(iam + "operator-sign-ins/") => StepUpActions.OperatorSignInConfirm,
            _ when Under(iam + "operator-batches/") => StepUpActions.OperatorBatchDecide,
            _ when Under(iam + "operator-approvals/") => StepUpActions.OperatorApprovalDecide,
            _ when Under(iam + "session-limits") => StepUpActions.SessionLimitsChange,
            _ when Under(iam + "operator-agents/") => Ends("/rearm") ? StepUpActions.OperatorClassRearm : StepUpActions.AgentLifetimeLimitChange,
            _ when Under(iam + "operator-confirmation-levels") => StepUpActions.ConfirmationLevelChange,
            _ when Ends("/team-members/renew-grants") => StepUpActions.TeamGrantsRenew,
            _ when Ends("/team-members/grant-duration") => StepUpActions.TeamGrantDurationChange,
            _ when Ends("/green-deploy-release") => StepUpActions.GreenDeployReleaseSet,
            "/api/bench/runs" => StepUpActions.BenchRunStart,
            _ => StepUpActions.TeamMemberChange,
        };
    }

    /// <summary>
    /// Plays the step-up dialog. A test posts a bare code, which is held back
    /// like a code typed ahead. The first request Studio refuses with
    /// <c>step-up-required</c> is confirmed with it, bound to exactly that
    /// request, and sent again once.
    /// </summary>
    private sealed class StepUpDialogHandler : DelegatingHandler
    {
        private string? _code;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/step-up" && await BareCode(request, cancellationToken) is { } code)
            {
                _code = code;
                return new HttpResponseMessage(HttpStatusCode.NoContent) { RequestMessage = request };
            }
            // The handlers below replace the content they send, so the repeat keeps its own copy.
            var repeat = _code is null ? null : await Copy(request, cancellationToken);
            var response = await base.SendAsync(request, cancellationToken);
            if (repeat is null || response.StatusCode != HttpStatusCode.Forbidden) return response;
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            var refusal = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!refusal.Contains("\"step-up-required\"", StringComparison.Ordinal)) return response;

            using var confirm = new HttpRequestMessage(HttpMethod.Post, new Uri(request.RequestUri, "/api/auth/step-up"))
            {
                Content = JsonContent.Create(new StepUpRequest(_code, Purpose: await PurposeOf(repeat))),
            };
            CopyHeaders(repeat, confirm);
            _code = null;
            var confirmed = await base.SendAsync(confirm, cancellationToken);
            if (!confirmed.IsSuccessStatusCode) return confirmed;
            confirmed.Dispose();
            response.Dispose();
            return await base.SendAsync(repeat, cancellationToken);
        }

        private static async Task<string?> BareCode(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await request.Content!.LoadIntoBufferAsync(cancellationToken);
            using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            return body.RootElement.TryGetProperty("purpose", out var purpose) && purpose.ValueKind != JsonValueKind.Null
                ? null : body.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
        }

        private static async Task<HttpRequestMessage> Copy(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            CopyHeaders(request, copy);
            if (request.Content is null) return copy;
            await request.Content.LoadIntoBufferAsync(cancellationToken);
            copy.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(cancellationToken));
            foreach (var header in request.Content.Headers) copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return copy;
        }

        private static void CopyHeaders(HttpRequestMessage from, HttpRequestMessage to)
        {
            foreach (var header in from.Headers)
                to.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }
}
