using AgentStudio.Host;
using AgentStudio.Secrets;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Registry;

/// <summary>
/// AGT-5513: Git access to a repository a project is just registering. The host's
/// standing App tokens cover registered projects only, so the clone gets a read token
/// of its own for exactly this repository. It reaches Git through a protected
/// credential file that lives as long as the clone, never through a URL or argument.
/// A repository the App does not reach is cloned with the host's own Git access.
/// </summary>
public sealed class ProjectRepositoryAccess
{
    private readonly IProjectRepositoryAppCoverage _coverage;
    private readonly GitHubAppBroker _broker;
    private readonly ILogger<ProjectRepositoryAccess> _logger;
    private readonly IReadOnlyDictionary<string, string?>? _environment;
    private readonly string _credentialRoot;

    public ProjectRepositoryAccess(IProjectRepositoryAppCoverage coverage, GitHubAppBroker broker,
        IConfiguration configuration, ILogger<ProjectRepositoryAccess> logger)
        : this(coverage, broker, configuration, logger, null, Path.GetTempPath()) { }

    internal ProjectRepositoryAccess(IProjectRepositoryAppCoverage coverage, GitHubAppBroker broker,
        IConfiguration configuration, ILogger<ProjectRepositoryAccess> logger,
        IReadOnlyDictionary<string, string?>? environment, string credentialRoot)
    {
        _coverage = coverage;
        _broker = broker;
        _logger = logger;
        _environment = environment;
        _credentialRoot = credentialRoot;
        IssuesTokens = !TaskServerPlaneProxy.IsConfigured(configuration);
    }

    /// <summary>
    /// False beside a separate Task Server: it holds the App's key and hands tokens
    /// to runners only, so this host clones with its own Git access.
    /// </summary>
    internal bool IssuesTokens { get; }

    /// <summary>A project now registers this repository; the host's standing credentials follow at once.</summary>
    internal void RepositoryRegistered(string? repositoryUrl) => _broker.NotifyRepositoriesChanged(repositoryUrl);

    /// <exception cref="RepositoryCloneException">Git failed; no checkout folder remains.</exception>
    internal async Task<string> CloneAsync(string repositoryUrl, string checkout,
        IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        environment = environment is { Count: > 0 } ? environment : _environment;
        if (!IssuesTokens || GitHubRepositoryName.TryParse(repositoryUrl) is not { } repository)
            return await NetworkedRepositoryCheckout.CloneToPathAsync(repositoryUrl, checkout, environment, ct);

        var (outcome, token, refusal) = await RequestTokenAsync(repository, ct);
        try
        {
            return token is null
                ? await NetworkedRepositoryCheckout.CloneToPathAsync(repositoryUrl, checkout, environment, ct)
                : await CloneWithTokenAsync(repository, token, repositoryUrl, checkout, environment, ct);
        }
        catch (RepositoryCloneException failure)
        {
            throw await ExplainAsync(failure, repository, outcome, refusal, ct);
        }
    }

    private async Task<(AppTokenOutcome Outcome, GitHubInstallationToken? Token, string? Refusal)> RequestTokenAsync(
        GitHubRepositoryName repository, CancellationToken ct)
    {
        try
        {
            // Whose account it is decides which installation counts; only the matching kind asks GitHub.
            var coverage = await _coverage.CheckAsync(repository, personalOwner: false, ct);
            if (coverage.InstallationId is null) coverage = await _coverage.CheckAsync(repository, personalOwner: true, ct);
            var token = coverage.Covered
                ? await _broker.IssueDedicatedAsync(repository.CloneUrl, RepositoryAccess.Read, ct) : null;
            return (token is null ? AppTokenOutcome.NotCovered : AppTokenOutcome.Issued, token, null);
        }
        catch (Exception exception) when (Unanswered(exception, ct))
        {
            _logger.LogWarning("repository-clone-token unavailable repository={Repository} failureType={FailureType}",
                repository.Canonical, exception.GetType().Name);
            return (AppTokenOutcome.Unreachable, null, null);
        }
        catch (Exception exception) when (Refused(exception))
        {
            _logger.LogWarning("repository-clone-token refused repository={Repository} reason={Reason}",
                repository.Canonical, exception.Message);
            return (AppTokenOutcome.Refused, null, exception.Message);
        }
    }

    private async Task<string> CloneWithTokenAsync(GitHubRepositoryName repository, GitHubInstallationToken token,
        string repositoryUrl, string checkout, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct)
    {
        var folder = Path.Combine(_credentialRoot, "studio-clone-" + Guid.NewGuid().ToString("N"));
        var store = Path.Combine(folder, "git-credentials");
        var config = store + ".config";
        try
        {
            RepositoryCredential[] credentials =
                [new(repository.CloneUrl, GitHubAppBroker.CredentialUsername, token.Value, token.ExpiresAtUtc, RepositoryAccess.Read)];
            RepositoryGitCredentialFiles.WriteProtected(store, RepositoryGitCredentialFiles.RenderGitStore(credentials));
            RepositoryGitCredentialFiles.WriteProtected(config, RepositoryGitCredentialFiles.RenderGitConfig(store, credentials));
            return await NetworkedRepositoryCheckout.CloneToPathAsync(repositoryUrl, checkout, environment, ct, config);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogError("repository-clone-credential could not be removed folder={Folder} failureType={FailureType}",
                    folder, exception.GetType().Name);
            }
            await _broker.RevokeDedicatedAsync(token);
        }
    }

    private async Task<RepositoryCloneException> ExplainAsync(RepositoryCloneException failure,
        GitHubRepositoryName repository, AppTokenOutcome outcome, string? refusal, CancellationToken ct)
    {
        GitHubAppRepositoryReach? reach = null;
        if (failure.Failure is GitCloneFailure.NotFound or GitCloneFailure.Denied
            && outcome is AppTokenOutcome.NotCovered or AppTokenOutcome.Issued)
        {
            try { reach = await _broker.DescribeReachAsync(repository, ct); }
            catch (Exception exception) when (Unanswered(exception, ct)) { outcome = AppTokenOutcome.Unreachable; }
            catch (Exception exception) when (Refused(exception))
            {
                (outcome, refusal) = (AppTokenOutcome.Refused, exception.Message);
            }
        }
        return GitCloneFailures.Cause(failure.Failure, outcome, reach) is { } cause
            ? new RepositoryCloneException(failure.Failure, cause,
                GitCloneFailures.Message(cause, repository, reach?.InstallationSettingsUrl, refusal))
            : failure;
    }

    private static bool Unanswered(Exception exception, CancellationToken ct)
        => exception is HttpRequestException || exception is TaskCanceledException && !ct.IsCancellationRequested;

    private static bool Refused(Exception exception)
        => exception is GitHubAppException or SecretAccessDeniedException or SecretKeyUnavailableException
            or SecretBackendException or SecretIntegrityException;
}
