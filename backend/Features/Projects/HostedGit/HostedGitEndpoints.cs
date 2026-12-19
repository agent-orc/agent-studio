using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using AgentStudio.Git;
using AgentStudio.Clients;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using AgentStudio.Tasks;

namespace AgentStudio.Projects.HostedGit;

public sealed record CreateHostedRepositoryResponse(string RepositoryUrl, string DefaultBranch, string IntegrationBranch, RepositoryCredential SetupCredential);

internal static class HostedGitEndpoints
{
    internal static void MapHostedGitEndpoints(this WebApplication app)
    {
        if (SecurityProfiles.IsPublicDemo(app.Configuration)) return;
        app.MapPost("/api/projects/{projectId}/hosted-repository", CreateAsync)
            .RequirePermission(IamPermissions.ProjectHostedGitCreate);
        app.MapGet("/git/{workspace}/{project}.git/info/refs", ServeAsync)
            .WithMetadata(new GitProtocolEndpoint()).RequirePermission(IamPermissions.Anonymous);
        app.MapPost("/git/{workspace}/{project}.git/{service}", ServeAsync)
            .WithMetadata(new GitProtocolEndpoint(),
                new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(
                    app.Configuration.GetValue<long>("HostedGit:MaxRequestBytes", 1024L * 1024 * 1024)))
            .RequirePermission(IamPermissions.Anonymous);
    }

    private static async Task<IResult> CreateAsync(string projectId, HttpContext context, ProjectRegistry projects,
        ProjectSettingsService settings, HostedGitRepository repositories,
        HostedRepositoryCredentials credentials, ClientIdentityStore clients, CancellationToken ct)
    {
        var project = projects.FindById(projectId);
        if (project is null || project.Archived) return Results.NotFound();
        if (!credentials.Configured) return Results.Problem("Configure HostedGit:BaseUrl and HostedGit:KeyFile.", statusCode: 503);
        var url = repositories.Url(project);
        var existing = RemoteProjectRepositoryResolver.ResolveRepositoryUrl(project);
        if (existing is not null && existing != url || existing is null && (project.RepositoryPath is not null || project.RootPath is not null))
            return Results.Conflict(new { error = "Hosted repositories can only be created for new projects." });
        var integration = settings.Get(project.DisplayName).IntegrationBranch;
        if (string.IsNullOrWhiteSpace(integration)) integration = "develop";
        try
        {
            // Validate signing material before creating durable state.
            var setup = credentials.Issue(url, HostedRepositoryCredentials.Setup);
            await repositories.EnsureCreatedAsync(project, integration, ct);
            var checkout = ProjectServerCheckoutService.ManagedPath(project);
            if (!Directory.Exists(checkout))
            {
                var temporary = checkout + ".creating-" + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
                try
                {
                    await HostedGitRepository.GitAsync(repositories.RootPath,
                        ["clone", "--no-local", "--branch", integration, "--", repositories.PathFor(project), temporary], ct);
                    await HostedGitRepository.GitAsync(temporary, ["remote", "set-url", "origin", url], ct);
                    try { Directory.Move(temporary, checkout); }
                    catch (IOException exception) when (Directory.Exists(checkout))
                    {
                        SilentCatch.Note(exception, "A concurrent retry published the hosted repository checkout");
                    }
                }
                finally
                {
                    if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
                }
            }
            if (await HostedGitRepository.GitAsync(checkout, ["remote", "get-url", "origin"], ct) != url)
                return Results.Conflict(new { error = "The existing server checkout has a different origin." });
            var actor = AccessSecurityMiddleware.ActorId(context, "local-operator");
            var actorName = (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Username ?? actor;
            projects.AttachHostedRepository(project, url, checkout, actor, actorName,
                () => settings.ConfigureHostedRepository(project.DisplayName, integration));
            clients.InvalidateRunnerProjectPreflights(project.Id);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new CreateHostedRepositoryResponse(url, "main", integration, setup));
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (IOException exception)
        {
            return Results.Problem(exception.Message, statusCode: 503);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }

    private static async Task ServeAsync(string workspace, string project, HttpContext context,
        HostedGitRepository repositories, HostedRepositoryCredentials credentials, ProjectRegistry projects,
        ProjectSettingsService settings, AccessSecurityStore security, ILogger<HostedGitRepository> logger,
        CancellationToken ct)
    {
        var record = projects.FindById(project);
        if (record is null || record.Archived || !credentials.Configured
            || RemoteProjectRepositoryResolver.ResolveRepositoryUrl(record) != repositories.Url(record)
            || Uri.UnescapeDataString(new Uri(repositories.Url(record)).AbsolutePath.Split('/')[2]) != workspace
            || !repositories.Exists(record))
        {
            context.Response.StatusCode = 404;
            return;
        }

        // Smart HTTP only. Never expose the on-disk files using dumb HTTP.
        var request = context.Request;
        var discovery = HttpMethods.IsGet(request.Method);
        var service = discovery ? request.Query["service"].ToString() : context.GetRouteValue("service")?.ToString();
        if (service is not ("git-upload-pack" or "git-receive-pack")
            || (discovery && request.Query.Count != 1)
            || (!discovery && (request.Query.Count != 0 || request.ContentType != "application/x-" + service + "-request")))
        {
            context.Response.StatusCode = 400;
            return;
        }

        var role = Authenticate(context, credentials, repositories.Url(record), record, security, projects);
        if (role is null)
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"Studio Git\"";
            return;
        }
        var write = service == "git-receive-pack";
        if (write && role == HostedRepositoryCredentials.Review)
        {
            context.Response.StatusCode = 403;
            return;
        }

        var path = repositories.PathFor(record);
        var hook = Path.Combine(path, "hooks", "pre-receive");
        var integration = settings.Get(record.DisplayName).IntegrationBranch;
        if (write && (!File.Exists(hook) || string.IsNullOrWhiteSpace(integration)
            || !OperatingSystem.IsWindows() && !File.GetUnixFileMode(hook).HasFlag(UnixFileMode.UserExecute)))
        {
            context.Response.StatusCode = 503;
            return;
        }

        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repositories.RootPath,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        // This is the trusted receive hook, fixed by Studio at creation.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.hooksPath=" + Path.GetDirectoryName(hook));
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("safe.bareRepository=all");
        start.ArgumentList.Add("http-backend");
        var environment = start.Environment;
        environment["GIT_PROJECT_ROOT"] = Path.GetDirectoryName(path)!;
        environment["GIT_HTTP_EXPORT_ALL"] = "1";
        environment["PATH_INFO"] = "/" + Path.GetFileName(path) + "/" + (discovery ? "info/refs" : service);
        environment["REQUEST_METHOD"] = request.Method;
        environment["QUERY_STRING"] = discovery ? "service=" + service : "";
        environment["REMOTE_USER"] = "studio";
        environment["REMOTE_ADDR"] = context.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
        environment["STUDIO_GIT_ROLE"] = role;
        environment["STUDIO_GIT_INTEGRATION_BRANCH"] = integration ?? "";
        environment["CONTENT_TYPE"] = request.ContentType ?? "";
        if (request.ContentLength is { } length)
            environment["CONTENT_LENGTH"] = length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        environment["HTTP_CONTENT_ENCODING"] = request.Headers.ContentEncoding.ToString();
        environment["GIT_PROTOCOL"] = request.Headers["Git-Protocol"].ToString();

        try
        {
            await GitProcessBoundary.RunStreamingAsync(start, request.Body,
                (output, token) => WriteResponseAsync(context, output, token), ct);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            logger.LogWarning("Hosted Git request failed for {ProjectId}: {Error}", project, exception.GetType().Name);
            if (context.Response.HasStarted) context.Abort();
            else context.Response.StatusCode = 503;
        }
    }

    private static string? Authenticate(HttpContext context, HostedRepositoryCredentials credentials,
        string url, ProjectRecord project, AccessSecurityStore security, ProjectRegistry projects)
    {
        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
            || header.Parameter is not { } parameter) return null;
        string token;
        if (header.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parameter));
                var colon = decoded.IndexOf(':');
                if (colon < 0) return null;
                token = decoded[(colon + 1)..];
            }
            catch (FormatException) { return null; }
        }
        else if (header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) token = parameter;
        else return null;

        if (credentials.Validate(token, url) is { } grant) return grant.Role;
        var target = PermissionTarget.ForProject(project.Id);
        bool SameProject(string a, string b) => ProjectAccessAuthorization.SameProject(a, b, projects);
        if (security.AuthenticateServiceAccount(token, recordOperatorUse: false) is { Origin: ServiceAccountOrigins.ApiToken } account
            && security.AuthorizeServiceAccount(account.AccountId, IamPermissions.ProjectHostedGitCreate, target, SameProject).Allowed)
            return HostedRepositoryCredentials.Setup;
        if (security.AuthenticateSession(token) is { } human && !human.User.MustChangePassword
            && !human.Session.SecondFactorEnrollmentOnly
            && security.AuthorizeUser(human.User.Id, IamPermissions.ProjectHostedGitCreate, target, SameProject).Allowed)
            return HostedRepositoryCredentials.Setup;
        return null;
    }

    private static async Task WriteResponseAsync(HttpContext context, Stream output, CancellationToken ct)
    {
        // A CGI header is bounded independently of the pack body.
        var buffer = new byte[1];
        var header = new StringBuilder();
        while (header.Length < 16384 && await output.ReadAsync(buffer, ct) == 1)
        {
            if (buffer[0] == '\r') continue;
            header.Append((char)buffer[0]);
            if (header.Length >= 2 && header[^1] == '\n' && header[^2] == '\n') break;
        }
        if (header.Length < 2 || header[^1] != '\n' || header[^2] != '\n')
            throw new IOException("Invalid Git CGI headers.");
        context.Response.StatusCode = 200;
        foreach (var line in header.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0) throw new IOException("Invalid Git CGI header.");
            var name = line[..separator];
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("Status", StringComparison.OrdinalIgnoreCase))
                context.Response.StatusCode = int.Parse(value.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
            else context.Response.Headers[name] = value;
        }
        context.Response.Headers.CacheControl = "no-store";
        await output.CopyToAsync(context.Response.Body, ct);
    }
}
