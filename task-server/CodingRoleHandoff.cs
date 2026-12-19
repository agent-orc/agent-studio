using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer;

internal interface ICodingRoleHandoff
{
    Task<bool> StageAsync(string target, string runnerId, string fingerprint, string joinToken, CancellationToken ct);
}

/// <summary>Stages the native join file under root on the verified Linux host.</summary>
internal sealed partial class SshCodingRoleHandoff : ICodingRoleHandoff
{
    [GeneratedRegex(@"\A(?:[A-Za-z0-9][A-Za-z0-9._-]*@)?[A-Za-z0-9][A-Za-z0-9._-]*\z")]
    internal static partial Regex TargetPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    internal static partial Regex FingerprintPattern();

    // Only validated identifiers are interpolated. The remote process must
    // verify the machine before the join file is sent down this SSH session.
    internal static string StageCommand(string runnerId, string fingerprint) => $$"""
        sudo -n bash -c '
        set -eu
        machine=$(tr "[:upper:]" "[:lower:]" </etc/machine-id)
        [[ "$machine" =~ ^[0-9a-f]{32}$ && "$machine" != 00000000000000000000000000000000 ]]
        actual=$(printf "agent-studio/coding-role:%s" "$machine" | sha256sum)
        [[ "${actual%% *}" == "{{fingerprint}}" ]]
        dir=/etc/agent-host/coding-handoffs
        install -d -m 0700 -o root -g root "$dir"
        umask 077
        temporary=$(mktemp "$dir/.join.XXXXXXXX")
        trap "rm -f -- \"$temporary\"" EXIT
        printf "ready\n"
        IFS= read -r join
        [[ "$join" =~ ^aosj2\.[A-Za-z0-9_-]+\.[0-9a-f]{16}$ ]]
        printf "%s\n" "$join" >"$temporary"
        mv -fT -- "$temporary" "$dir/{{runnerId}}.join"
        '
        """;

    public async Task<bool> StageAsync(string target, string runnerId, string fingerprint, string joinToken, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        var info = new ProcessStartInfo("ssh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                     "-o", "ConnectTimeout=10", "-T", "--", target, StageCommand(runnerId, fingerprint) })
            info.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start()) return false;
        }
        catch (Win32Exception)
        {
            return false;
        }
        var discarded = process.StandardError.BaseStream.CopyToAsync(Stream.Null, budget.Token);
        try
        {
            if (await process.StandardOutput.ReadLineAsync(budget.Token) != "ready") return false;
            await process.StandardInput.WriteLineAsync(joinToken.AsMemory(), budget.Token);
            await process.StandardInput.FlushAsync(budget.Token);
            process.StandardInput.Close();
            await process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, budget.Token);
            await process.WaitForExitAsync(budget.Token);
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
            }
            await budget.CancelAsync();
            try { await discarded; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        }
    }
}
