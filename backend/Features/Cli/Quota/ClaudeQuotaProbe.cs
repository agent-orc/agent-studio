using AgentStudio.CliHosting;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.Cli;

/// <summary>
/// Probes Anthropic's <c>claude</c> CLI for plan + quota info via the <c>/usage</c>
/// slash command, which renders a panel like:
/// <code>
/// Current session            ██████████████████ 104% used
///                            Resets 3:40am (Europe/Berlin)
/// Current week (all models)  ██████████████      28% used
///                            Resets Apr 28, 2pm (Europe/Berlin)
/// </code>
/// In the PTY snapshot inter-word spaces are usually collapsed
/// (e.g. <c>Currentsession...104%usedResets3:40am(Europe/Berlin)</c>),
/// so all parsing regexes are intentionally permissive about whitespace.
///
/// Notes:
///  - <c>/usage</c> works even when over-quota; we no longer fall back to the
///    welcome banner alone.
///  - Plan is read from the welcome banner (<c>Claude Pro</c> / <c>Claude Max</c>) and,
///    when missing, from the configured <c>Quota:ClaudePlan</c> setting.
///  - The "Current session" bucket can read above 100% (extra usage / overages);
///    we surface the raw value so the UI can colour-code it.
/// </summary>
public sealed class ClaudeQuotaProbe : QuotaProbeBase
{
    private static readonly Regex PlanRegex = new(
        @"Claude\s*(Pro\+?|Pro\s*Plus|Free|Team|Max(?:\s*\d+x)?|Enterprise)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Inline rate-limit warning Claude prints when over quota — used as a
    // last-ditch fallback for the session reset time when /usage failed.
    private static readonly Regex RateLimitResetRegex = new(
        @"out\s*of\s*(?<bucket>\w+)\s*usage[^·]*·\s*resets\s*(?<time>\d{1,2}:\d{2}\s*(?:am|pm)?)\s*(?:\((?<tz>[^\)]+)\))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // "Banner is present (we got a session) but the /usage panel never rendered."
    // When this matches and Windows ends up empty, log Warn so a future CLI-output
    // format change is visible in logs instead of silently returning windows: [].
    private static readonly Regex WelcomeBannerRegex = new(
        @"Claude\s*Code\s*v|Welcome\s*back|Tips\s*for\s*getting\s*started",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Signature of a first-run onboarding screen or a feature/what's-new upsell dialog that
    // sits in front of the ready REPL and swallows the /usage slash command. Distinct from a
    // /usage format drift — see LooksLikeOnboardingWizard / the self-diagnosis in ProbeAsync.
    private static readonly Regex OnboardingWizardRegex = new(
        @"Choose\s*the\s*text\s*style|text\s*style\s*that\s*looks\s*best|Let'?s\s*get\s*started|match\s*terminal|fullscreen\s*renderer|Try\s*the\s*new\s*full|Flicker-?free\s*output",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly IConfiguration _configuration;
    private readonly TimeProvider _time;

    // Reset labels already reported as unparsed; the probe is a singleton, so
    // each format drift is logged once per process instead of on every probe.
    private readonly HashSet<string> _unparsedResetLabels = new(StringComparer.Ordinal);

    public ClaudeQuotaProbe(
        ILogger<ClaudeQuotaProbe> logger,
        CliRouter router,
        CliEnvironment env,
        IConfiguration configuration,
        TimeProvider? time = null)
        : base(logger, router, env, configuration)
    {
        _configuration = configuration;
        _time = time ?? TimeProvider.System;
    }

    public override string CliType => CliTypes.Claude;

    public override async Task<QuotaSnapshot> ProbeAsync(CancellationToken ct)
    {
        var cliVersion = DetectCliVersion();
        PtySession? session = null;
        try
        {
            var reached = false;

            // Dismiss known startup dialogs before issuing /usage. Wait for a
            // permission-mode-independent ready footer, with a guarded timeout
            // fallback for Claude versions that use a different footer.
            var snap = await ProbeWithStepsAsync(
            [
                new ProbeStep("dismiss-theme",    WaitForPattern: ClaudeInteractiveStartup.Theme,  WaitTimeoutMs: 3500, SendKeys: "<Enter>",       SettleIdleMs: 1000, SettleTimeoutMs: 5000, SendKeysOnlyIfMatched: true, ClearBufferBeforeSend: true),
                new ProbeStep("dismiss-upsell-1", WaitForPattern: ClaudeInteractiveStartup.Upsell, WaitTimeoutMs: 3500, SendKeys: "<Esc>",         SettleIdleMs: 1000, SettleTimeoutMs: 5000, SendKeysOnlyIfMatched: true, ClearBufferBeforeSend: true, SkipWhen: ClaudeInteractiveStartup.CanSendCommand),
                new ProbeStep("dismiss-upsell-2", WaitForPattern: ClaudeInteractiveStartup.Upsell, WaitTimeoutMs: 2500, SendKeys: "<Esc>",         SettleIdleMs: 1000, SettleTimeoutMs: 5000, SendKeysOnlyIfMatched: true, ClearBufferBeforeSend: true, SkipWhen: ClaudeInteractiveStartup.CanSendCommand),
                new ProbeStep("send-usage",       WaitForPattern: ClaudeInteractiveStartup.Ready,  WaitTimeoutMs: 10000, SendKeys: "/usage<Enter>", SettleTimeoutMs: 0, CanSendKeys: ClaudeInteractiveStartup.CanSendCommand)
            ],
            initialIdleMs: 8000,
            ct,
            onSpawned: pty => session = pty,
            afterSteps: async (pty, completed, token) =>
            {
                reached = completed;
                if (!completed) return;
                await ClaudeInteractiveStartup.WaitForUsageAsync(
                    pty.RenderedScreen, pty.SendKeysAsync, () => pty.Ended, token);
                await pty.WaitForIdleAsync(idleMs: 1200, timeoutMs: 5000, token);
                var rendered = pty.RenderedScreen();
                if (ClaudeInteractiveStartup.PanelState(rendered) == ClaudeUsagePanelState.Absent
                    && !ClaudeInteractiveStartup.UsagePanel.IsMatch(rendered))
                    ClaudeFolderTrust.ThrowIfExited(pty.ExitCode);
            });
            var screen = session!.RenderedScreen();
            var panelFailure = reached ? ClaudeInteractiveStartup.PanelFailure(ClaudeInteractiveStartup.PanelState(screen))
                : "Claude startup dialog remained open.";

            string? plan = PlanRegex.Match(snap) is { Success: true } pm
                ? NormalizePlan(pm.Groups[1].Value)
                : null;
            if (plan == null)
            {
                var configured = _configuration["Quota:ClaudePlan"];
                if (!string.IsNullOrWhiteSpace(configured)) plan = NormalizePlan(configured);
            }

            var nowUtc = _time.GetUtcNow().UtcDateTime;
            // A loading or failed panel also shows session statistics, which are not a quota reading.
            var windows = panelFailure is null ? ParseUsageWindows(screen, nowUtc) : [];

            // Fallback: if /usage didn't render but the rate-limit warning did,
            // synthesize at least the session bucket so the user has *something*.
            if (windows.Count == 0 && RateLimitResetRegex.Match(snap) is { Success: true } rm)
            {
                var time = rm.Groups["time"].Value.Trim();
                var tz   = rm.Groups["tz"].Success ? rm.Groups["tz"].Value.Trim() : null;
                windows.Add(new QuotaWindow
                {
                    Label      = $"Out of {rm.Groups["bucket"].Value} usage",
                    UsedPct    = 100,
                    Unit       = "%",
                    ResetAt    = ParseResetTimeUtc(time, tz, nowUtc),
                    ResetLabel = tz != null ? $"{time} ({tz})" : time
                });
            }

            WarnUnparsedResets(windows, _logger, _unparsedResetLabels);

            // Self-diagnosis order matters: an onboarding/upsell wizard on screen is a DISTINCT
            // failure from a real /usage format drift, and it wins. Checking it first keeps the
            // parser-drift signal meaningful (it no longer fires on a wizard the banner happens
            // to sit behind) and puts the actionable cause — "finish onboarding" — in the log.
            var onboarding = !reached && LooksLikeOnboardingWizard(snap);
            if (windows.Count == 0 && onboarding)
            {
                _logger.LogWarning(
                    "Claude /usage probe returned 0 windows because the CLI is stuck on a first-run onboarding / " +
                    "feature-upsell wizard (theme picker or a \"Try the new …\" dialog), so /usage never reached the " +
                    "ready prompt. Fix: finish Claude Code onboarding (or seed hasCompletedOnboarding in ~/.claude.json), " +
                    "or extend the probe's dismiss steps for this CLI version. Last screen line: {LastLine}",
                    ClaudeInteractiveStartup.LastTextLine(screen) ?? "(not logged)");
            }
            else if (windows.Count == 0 && panelFailure is not null)
            {
                LogProbeFailure(panelFailure, screen);
            }
            else if (LooksLikeParserDrift(snap, windows))
            {
                _logger.LogWarning(
                    "Claude /usage probe returned 0 windows but the welcome banner is present in the snapshot. " +
                    "Likely causes: (1) /usage output format changed in a new Claude Code release and the parser regexes need updating, " +
                    "or (2) the slash command never executed (chat-input leak from a stale trust step). " +
                    "Last screen line: {LastLine}",
                    ClaudeInteractiveStartup.LastTextLine(screen) ?? "(not logged)");
            }

            return new QuotaSnapshot
            {
                CliType   = CliType,
                HostTimeZone = TimeZoneInfo.Local.Id,
                CliVersion = cliVersion,
                Plan      = plan,
                Source    = "/usage",
                RawSample = TruncateForDebug(snap),
                Windows   = windows,
                Error     = windows.Count == 0 && onboarding
                    ? "Claude CLI is showing its first-run onboarding/feature wizard, so /usage never ran. Finish Claude Code onboarding, or update the quota probe's dismiss steps."
                    : windows.Count == 0 && panelFailure is not null
                        ? panelFailure
                    : (plan == null && windows.Count == 0)
                        ? "Could not parse plan or quota info from Claude /usage panel."
                        : null
            };
        }
        catch (Exception ex)
        {
            var screen = session?.RenderedScreen() ?? "";
            var reason = (ex is OperationCanceledException
                ? ClaudeInteractiveStartup.PanelFailure(ClaudeInteractiveStartup.PanelState(screen))
                : null) ?? DescribeProbeFailure(ex);
            LogProbeFailure(reason, screen, ex);
            return new QuotaSnapshot
            {
                CliType = CliType,
                HostTimeZone = TimeZoneInfo.Local.Id,
                CliVersion = cliVersion,
                Source = "/usage",
                Error = reason
            };
        }
    }

    private void LogProbeFailure(string reason, string screen, Exception? exception = null)
        => _logger.LogWarning(exception, "Claude quota probe failed: {Reason}",
            ClaudeInteractiveStartup.DescribeFailure(reason, screen));

    /// <summary>
    /// Drift detector: true when the snapshot clearly contains a Claude session
    /// (banner / welcome-back / tips line) but the parser produced no windows.
    /// That combination is the signature of a CLI-output format change or a
    /// probe-step bug that prevented /usage from rendering. Public so tests can
    /// pin the heuristic against the cached real-world rawSample.
    /// </summary>
    public static bool LooksLikeParserDrift(string snap, IReadOnlyCollection<QuotaWindow> windows)
    {
        if (windows.Count > 0) return false;
        if (string.IsNullOrEmpty(snap)) return false;
        return WelcomeBannerRegex.IsMatch(snap);
    }

    /// <summary>
    /// True when the snapshot shows Claude's first-run onboarding (theme picker, "Let's get
    /// started") or a post-onboarding feature upsell ("Try the new fullscreen renderer?").
    /// These screens sit in front of the ready REPL and swallow the /usage slash command, so
    /// windows come back empty for a reason that is NOT a /usage format drift. Public so tests
    /// can pin the heuristic against captured v2.1.201 wizard snapshots.
    /// </summary>
    public static bool LooksLikeOnboardingWizard(string snap)
        => !string.IsNullOrEmpty(snap) && OnboardingWizardRegex.IsMatch(snap);

    /// <summary>
    /// Logs one warning per distinct reset label that did not parse into a
    /// <see cref="QuotaWindow.ResetAt"/>. A window without a reset time drops out
    /// of projected-breach admission silently, so the raw label goes into the log
    /// to make the next format drift visible. <paramref name="seenLabels"/> holds
    /// the labels already reported.
    /// </summary>
    public static void WarnUnparsedResets(
        IEnumerable<QuotaWindow> windows, ILogger logger, ISet<string> seenLabels)
    {
        foreach (var window in windows)
        {
            if (window.ResetAt is not null || string.IsNullOrWhiteSpace(window.ResetLabel)) continue;
            bool firstSighting;
            lock (seenLabels) firstSighting = seenLabels.Add(window.ResetLabel);
            if (!firstSighting) continue;
            logger.LogWarning(
                "Claude /usage reset label could not be parsed into a reset time, so the window {Window} " +
                "is not projected. Raw label: {ResetLabel}",
                window.Label, window.ResetLabel);
        }
    }

    private static string NormalizePlan(string raw)
    {
        var t = raw.Trim();
        if (t.Equals("Pro Plus", StringComparison.OrdinalIgnoreCase) || t.Equals("ProPlus", StringComparison.OrdinalIgnoreCase))
            return "Pro+";
        return t;
    }

    public static List<QuotaWindow> ParseUsageWindows(string snap, DateTime nowUtc)
        => AgentStudio.CliHosting.SubscriptionQuotaParser.ParseClaude(snap, nowUtc)
            .Select(window => new QuotaWindow
            {
                Label = window.Label, UsedPct = window.UsedPct, Unit = "%",
                ResetAt = window.ResetAt, ResetLabel = window.ResetLabel
            }).ToList();

    /// <summary>
    /// Parses "3:40am" / "15:30" with an optional IANA timezone in parens and
    /// returns the next occurrence of that wall-clock time after <paramref name="nowUtc"/>, in UTC.
    /// </summary>
    private static DateTime? ParseResetTimeUtc(string timeStr, string? ianaTz, DateTime nowUtc)
    {
        var formats = new[] { "h:mmtt", "hh:mmtt", "htt", "hhtt", "H:mm", "HH:mm" };
        var clean = timeStr.Replace(" ", "");
        if (!DateTime.TryParseExact(clean, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return null;

        TimeZoneInfo tz;
        try { tz = ianaTz != null ? TimeZoneInfo.FindSystemTimeZoneById(ianaTz) : TimeZoneInfo.Local; }
        catch { tz = TimeZoneInfo.Local; }

        var nowInTz   = TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), tz);
        var resetInTz = new DateTime(nowInTz.Year, nowInTz.Month, nowInTz.Day, local.Hour, local.Minute, 0, DateTimeKind.Unspecified);
        if (resetInTz <= nowInTz) resetInTz = resetInTz.AddDays(1);
        return TimeZoneInfo.ConvertTimeToUtc(resetInTz, tz);
    }

}
