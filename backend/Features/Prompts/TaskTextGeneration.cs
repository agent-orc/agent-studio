using System.Diagnostics;
using System.Text;

namespace AgentStudio.Prompts;

internal sealed class TaskTextGeneration(
    ILogger logger,
    IConfiguration configuration,
    RuntimePromptService prompts,
    AdHocUsageRecorder? usageRecorder,
    CliOneShotRegistry? oneShotRegistry,
    TaskTextGeneration.Options options)
{
    internal sealed record Options(
        string TemplateName,
        string Source,
        string OperationName,
        int TimeoutSeconds,
        string? PreferredModelKey = null,
        string? SelectionConsumer = null,
        bool LogFallback = false,
        bool LogOneShot = false);

    private const int MaxInputChars = 8_000;

    public async Task<string> GenerateAsync(
        string input,
        Func<string, CancellationToken, Task<(bool Ok, string? Raw, string? Error)>> invoke,
        CancellationToken ct)
    {
        var bounded = input.Length > MaxInputChars ? input[..MaxInputChars] : input;
        var fallbackModel = ResolveModel();
        var prompt = prompts.Render(options.TemplateName,
            new Dictionary<string, string?> { ["input"] = bounded },
            new PromptCallContext(Step: options.Source, Model: fallbackModel));

        var sw = AdHocClaudeInvoker.StartTiming();
        var (ok, raw, error) = await invoke(prompt, ct);
        sw.Stop();

        var (text, usage) = AdHocClaudeInvoker.ParseOrFallback(raw, fallbackModel);
        AdHocClaudeInvoker.Record(usageRecorder, options.Source, fallbackModel, usage, sw.ElapsedMilliseconds, ok, CliTypes.Claude);

        if (!ok || string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException(error ?? $"{options.OperationName} returned empty response");

        return text;
    }

    private string? ConfiguredModel()
        => (options.PreferredModelKey is { } key ? configuration[key] : null)
           ?? configuration["TitleGeneration:Model"]
           ?? configuration["ClaudeCli:SummaryModel"];

    private string ResolveModel() => ConfiguredModel() ?? ModelFamilyResolver.Resolve(ModelFamilies.ClaudeHaiku);

    public async Task<(bool Ok, string? Raw, string? Error)> InvokeAsync(string prompt, CancellationToken ct)
    {
        var configuredModel = ConfiguredModel();
        var model = configuredModel ?? ModelFamilyResolver.Resolve(ModelFamilies.ClaudeHaiku);
        var timeoutSeconds = options.TimeoutSeconds;
        var oneShot = oneShotRegistry?.Get("claude");
        if (oneShot != null)
        {
            var result = await oneShot.RunAsync(new CliOneShotRequest(
                CliType: "claude", Model: model, Prompt: prompt)
            {
                Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                Source = options.Source,
                RecordUsage = false, // GenerateAsync records the parsed result.
                SelectionConsumer = options.SelectionConsumer,
                IsExplicitPin = configuredModel is not null,
            }, ct).ConfigureAwait(false);
            if (!result.Ok) return (false, null, result.Error);
            var compatible = CliOneShotCompatibility.ToClaudeResultEnvelope(result, model);
            if (options.LogOneShot)
                logger.LogInformation("Title generated in {Elapsed}ms ({Bytes} bytes)",
                    (long)result.Duration.TotalMilliseconds, compatible.Length);
            return (true, compatible, null);
        }

        // Services constructed without the registry can still invoke Claude over stdin.
        var claudePath = configuration["ClaudeCli:Path"] ?? "claude";

        using var workspace = new HostOneShotIsolation.Workspace();
        var psi = new ProcessStartInfo
        {
            FileName = GenericCliExecutionService.ResolveExecutable(claudePath),
            WorkingDirectory = workspace.Path,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        var isolated = !SecurityProfiles.IsLocal(configuration);
        foreach (var arg in AdHocClaudeInvoker.BuildArgs(model, isolated)) psi.ArgumentList.Add(arg);

        var sw = Stopwatch.StartNew();
        try
        {
            using var p = HostCliSpawnGuard.Start(psi, !SecurityProfiles.IsLocal(configuration), CliTypes.Claude);
            if (p == null) return (false, null, "Process.Start returned null");

            await p.StandardInput.WriteAsync(AdHocClaudeInvoker.PreparePrompt(prompt, isolated).AsMemory(), ct);
            p.StandardInput.Close();

            var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = p.StandardError.ReadToEndAsync(ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await p.WaitForExitAsync(cts.Token);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            sw.Stop();
            if (p.ExitCode != 0)
            {
                if (options.LogFallback)
                    logger.LogWarning("Prompt enhancer exited {ExitCode} after {Elapsed}ms: {Stderr}",
                        p.ExitCode, sw.ElapsedMilliseconds, stderr.Trim());
                return (false, null, $"claude exited {p.ExitCode}: {stderr.Trim()}");
            }

            if (options.LogFallback)
                logger.LogInformation("Prompt enhanced in {Elapsed}ms ({Bytes} bytes)",
                    sw.ElapsedMilliseconds, stdout.Length);
            return (true, stdout, null);
        }
        catch (OperationCanceledException)
        {
            return (false, null, $"{options.OperationName} timed out after {timeoutSeconds}s");
        }
        catch (Exception ex)
        {
            if (options.LogFallback)
                logger.LogWarning(ex, "Prompt enhancer invocation failed");
            return (false, null, ex.Message);
        }
    }

    public static string StripCodeFence(string s)
    {
        if (s.StartsWith("```"))
        {
            var firstNl = s.IndexOf('\n');
            if (firstNl > 0) s = s[(firstNl + 1)..];
            if (s.EndsWith("```")) s = s[..^3];
            s = s.Trim();
        }
        return s;
    }

    public static string FirstNonEmptyLine(string s)
    {
        var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[0] : s;
    }
}
