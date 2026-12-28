using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Registry;

/// <summary>What Git's own answer says about a failed clone.</summary>
internal enum GitCloneFailure { Other, Unreachable, NotFound, Denied }

/// <summary>What asking the connected App for a token led to.</summary>
internal enum AppTokenOutcome { NotCovered, Issued, Unreachable, Refused }

/// <summary>Why Studio could not clone a GitHub repository, as the <c>cause</c> of the error response.</summary>
public static class RepositoryCloneCauses
{
    public const string AppNotConnected = "app-not-connected";
    public const string AppNoAccess = "app-no-access";
    public const string RepositoryNotFound = "repository-not-found";
    public const string GitHubUnreachable = "github-unreachable";
    public const string AppTokenRefused = "app-token-refused";
}

/// <summary>A failed clone. The message is written for the Owner and never holds Git's output.</summary>
internal sealed class RepositoryCloneException : InvalidOperationException
{
    internal RepositoryCloneException(GitCloneFailure failure)
        : base("The Studio server could not clone the repository URL. Check its Git access and try again.") => Failure = failure;

    internal RepositoryCloneException(GitCloneFailure failure, string cause, string message)
        : base(message) => (Failure, Cause) = (failure, cause);

    internal GitCloneFailure Failure { get; }

    /// <summary>One of <see cref="RepositoryCloneCauses"/>, or null when Studio cannot name it.</summary>
    internal string? Cause { get; }
}

/// <summary>The pure decision from Git's answer and the App's reach to the cause and next action the Owner reads.</summary>
internal static class GitCloneFailures
{
    private static readonly string[] UnreachableMarks =
    [
        "could not resolve", "failed to connect", "couldn't connect", "connection refused", "connection reset",
        "connection timed out", "operation timed out", "network is unreachable", "empty reply from server",
        "proxy after connect", "connect tunnel failed", "ssl connection", "ssl_connect", "gnutls", "returned error: 5", "returned error: 429",
    ];

    private static readonly string[] DeniedMarks =
    [
        "authentication failed", "could not read username", "could not read password", "terminal prompts disabled",
        "returned error: 401", "returned error: 403", "permission denied (publickey",
    ];

    internal static GitCloneFailure Classify(GitProcessResult result)
    {
        if (result.FailureKind == GitProcessFailureKind.TimedOut) return GitCloneFailure.Unreachable;
        if (result.FailureKind != GitProcessFailureKind.None) return GitCloneFailure.Other;
        bool Says(string mark) => result.StandardError.Contains(mark, StringComparison.OrdinalIgnoreCase);
        if (UnreachableMarks.Any(Says)) return GitCloneFailure.Unreachable;
        if (DeniedMarks.Any(Says)) return GitCloneFailure.Denied;
        return Says("repository not found") || Says("' not found") || Says("returned error: 404")
            ? GitCloneFailure.NotFound : GitCloneFailure.Other;
    }

    /// <summary>The cause to report, or null when neither Git nor the App explains the failure.</summary>
    internal static string? Cause(GitCloneFailure git, AppTokenOutcome app, GitHubAppRepositoryReach? reach)
    {
        if (git == GitCloneFailure.Other) return null;
        if (git == GitCloneFailure.Unreachable || app == AppTokenOutcome.Unreachable) return RepositoryCloneCauses.GitHubUnreachable;
        if (app == AppTokenOutcome.Refused) return RepositoryCloneCauses.AppTokenRefused;
        // GitHub answered the App's own token, so its "not found" is the whole truth.
        if (app == AppTokenOutcome.Issued && git == GitCloneFailure.NotFound) return RepositoryCloneCauses.RepositoryNotFound;
        return reach switch
        {
            null => null,
            { Connected: false } => RepositoryCloneCauses.AppNotConnected,
            { RepositoryMissing: true } => RepositoryCloneCauses.RepositoryNotFound,
            _ => RepositoryCloneCauses.AppNoAccess,
        };
    }

    internal static string Message(string cause, GitHubRepositoryName repository, string? settingsUrl, string? refusal)
    {
        var name = $"{repository.Owner}/{repository.Name}";
        return cause switch
        {
            RepositoryCloneCauses.AppNotConnected =>
                $"No GitHub App is connected, and the server's own Git access does not reach {name}. "
                + "Check the address, then connect the App under Settings > GitHub or give the server Git access, and try again.",
            RepositoryCloneCauses.AppNoAccess =>
                $"The connected GitHub App has no access to {name}. Check the address, then add the repository to the "
                + $"App's installation at {settingsUrl} and try again.",
            RepositoryCloneCauses.RepositoryNotFound =>
                $"The repository {name} does not exist on GitHub. Correct the address and try again.",
            RepositoryCloneCauses.GitHubUnreachable =>
                "GitHub did not answer. Check the server's network connection and https://www.githubstatus.com, then try again.",
            RepositoryCloneCauses.AppTokenRefused =>
                $"The connected GitHub App got no access token for {name}: {refusal} "
                + "Check the App's connection under Settings > GitHub and try again.",
            _ => throw new ArgumentOutOfRangeException(nameof(cause), cause, "Unknown clone failure cause."),
        };
    }
}
