using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Measures the main pages of the running Studio after a deploy of Studio itself and serves the
/// result (AGT-5639). It only reads: the deploy is finished before the measurement starts, and a
/// failed measurement becomes the reason in the table.
/// </summary>
internal sealed class PageSpeedService(IConfiguration configuration, PageSpeedHistory history, IPageSpeedBrowser browser,
    Func<IReadOnlyList<DeployRecord>> deploys, Func<IReadOnlyList<TaskInfo>?> board, Func<string?> sourceProject,
    AccessSecurityStore security, TimeProvider clock, ILogger<PageSpeedService> logger)
{
    internal PageSpeedPolicy Policy { get; } = PageSpeedPolicy.Load();
    private PageSpeedMeasurement? _unsaved;
    private volatile string? _notice;

    private string? StudioUrl => configuration["PageSpeed:StudioUrl"] is { } text
        && Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? url.GetLeftPart(UriPartial.Authority) : null;

    internal bool SetUp => StudioUrl is not null && Path.IsPathFullyQualified(configuration["DesignWalk:DevelopCheckout"] ?? "");

    /// <summary>The table, or null while the data repository warms after a start.</summary>
    internal PageSpeedResponse? View()
    {
        if (history.Read() is not { } measurements) return null;
        var latest = measurements.FirstOrDefault();
        return new(SetUp, latest?.Deploy, latest?.MeasuredAtUtc, _notice, Policy.Rows(measurements, "No deploy was measured yet."));
    }

    internal PageSpeedDeploy? Due() => history.Read() is { } measurements ? PageSpeedPolicy.Due(deploys(), measurements) : null;

    /// <summary>One pass of the worker. A result that could not be stored is kept and stored by a later pass.</summary>
    internal async Task RunAsync(Func<CancellationToken, Task<IDisposable?>> admitWrite, CancellationToken ct)
    {
        if (_unsaved is null)
        {
            if (!SetUp || Due() is not { } deploy || board() is not { } cards) return;
            _notice = $"The pages of {deploy.Name} are being measured.";
            try { _unsaved = await MeasureAsync(deploy, cards, ct); }
            finally { if (_unsaved is null) _notice = null; }
        }
        _notice = $"The result of {_unsaved.Deploy.Name} is not stored yet. Studio tries again every minute.";
        using var admission = await admitWrite(ct);
        if (admission is null) return;
        history.Save(_unsaved);
        _unsaved = null;
        _notice = null;
    }

    internal async Task<PageSpeedMeasurement> MeasureAsync(PageSpeedDeploy deploy, IReadOnlyList<TaskInfo> cards, CancellationToken ct)
    {
        var routes = Policy.Pages.ToDictionary(page => page.Id, page => Route(page, cards));
        IReadOnlyDictionary<string, PageSpeedCapture> captures = new Dictionary<string, PageSpeedCapture>();
        string? failure = null;
        (string Token, StudioSession Session)? signIn = null;
        try
        {
            signIn = SignIn();
            var visits = Policy.Pages.Where(page => routes[page.Id].Route is not null)
                .Select(page => new PageSpeedVisit(page.Id, routes[page.Id].Route!, page.Width)).ToArray();
            captures = (await browser.RunAsync(new(StudioUrl!, visits,
                signIn is { } session ? new(AccessSecurityStore.SessionCookieName, session.Token) : null), ct))
                .ToDictionary(capture => capture.Id);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "page-speed-failed deploy={Deploy}", deploy.Id);
            failure = error is IOException or TimeoutException or SecurityOperationException or InvalidDataException
                ? error.Message : "The measurement failed. The server log names the error.";
        }
        finally
        {
            if (signIn is { } session) SignOut(session.Session);
        }
        return new(deploy, clock.GetUtcNow(), Policy.Pages.Select(page =>
        {
            var (route, missing) = routes[page.Id];
            var capture = captures.GetValueOrDefault(page.Id);
            var values = PageSpeedPolicy.Better(capture?.Runs ?? []);
            return new PageSpeedPageResult(page.Id, route, values,
                values is not null ? null : missing ?? failure ?? capture?.Error ?? "The browser returned no values for this page.");
        }).ToArray());
    }

    private (string? Route, string? Missing) Route(PageSpeedPage page, IReadOnlyList<TaskInfo> cards)
    {
        if (page.Route.Contains("{project}", StringComparison.Ordinal))
            return sourceProject() is { } project ? (page.Route.Replace("{project}", Uri.EscapeDataString(project)), null)
                : (null, "The project of Studio itself is not known.");
        if (page.Route.Contains("{runningCard}", StringComparison.Ordinal))
            return Card("{runningCard}", cards.Where(card => card.State == TaskStates.Progress).MaxBy(LogBytes), "No card was running.");
        if (page.Route.Contains("{finishedCard}", StringComparison.Ordinal))
            return Card("{finishedCard}", cards.Where(card => card.State == TaskStates.Completed).MaxBy(card => card.EnteredLaneAt),
                "No finished card was on the board.");
        return (page.Route, null);

        (string?, string?) Card(string token, TaskInfo? card, string missing) => card is null ? (null, missing)
            : (page.Route.Replace(token, Uri.EscapeDataString(OperatorDecisionFacts.CardKey(card))), null);
    }

    private static long LogBytes(TaskInfo card)
    {
        var log = new FileInfo(TaskPaths.CliOutputLog(card.FolderPath));
        return log.Exists ? log.Length : 0;
    }

    private sealed record Credentials(string Username, string Password, string TotpSecret);

    /// <summary>
    /// The networked profile needs a session. The dedicated account signs in inside this process,
    /// so the browser gets a cookie and sends no login request. The local profile has no login.
    /// </summary>
    private (string Token, StudioSession Session)? SignIn()
    {
        if (!SecurityProfiles.IsNetworked(configuration)) return null;
        var path = configuration["PageSpeed:SignInFile"];
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new IOException("The sign-in file of the measurement is missing (PageSpeed:SignInFile).");
        Credentials? account;
        try { account = JsonSerializer.Deserialize<Credentials>(File.ReadAllText(path), JsonSerializerOptions.Web); }
        catch (JsonException error) { throw new InvalidDataException("The sign-in file of the measurement is not valid JSON.", error); }
        if (account is not { Username.Length: > 0, Password.Length: > 0, TotpSecret.Length: > 0 })
            throw new InvalidDataException("The sign-in file of the measurement needs username, password and totpSecret.");
        string token;
        try
        {
            token = security.Login(account.Username, account.Password, "page-speed",
                SecondFactorCodes.CurrentTotp(account.TotpSecret, clock.GetUtcNow().UtcDateTime), requireSecondFactor: true,
                device: "Page speed measurement").SessionToken;
        }
        catch (Exception error) when (error is SecurityOperationException or FormatException)
        {
            throw new IOException("The account of the measurement could not sign in: " + error.Message, error);
        }
        var session = security.AuthenticateSession(token, touch: false)?.Session
            ?? throw new IOException("The account of the measurement got no session.");
        if (!session.SecondFactorEnrollmentOnly) return (token, session);
        SignOut(session);
        throw new IOException("The account of the measurement has no second factor yet.");
    }

    private void SignOut(StudioSession session)
    {
        try { security.Logout(session); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The session still ends by itself; the measured values stay valid.
            logger.LogWarning(error, "page-speed-sign-out-failed");
        }
    }
}
