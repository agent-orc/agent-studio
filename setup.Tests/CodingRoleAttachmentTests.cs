using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using AgentStudio.Setup;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AgentOrchestratorSetup.Tests;

public sealed class CodingRoleAttachmentTests
{
    [Fact]
    public async Task Join_refuses_the_wrong_machine_and_resumes_after_exchange_and_service_failures()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var root = Directory.CreateTempSubdirectory().FullName;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var authority = builder.Build();
        var proofs = new List<CodingRoleAttachmentProof?>();
        var now = DateTime.UnixEpoch;
        const string runner = "machine-b-coding";
        const string operation = "enl_0123456789abcdef";
        const string installation = "fixture-installation";
        var credential = new string('r', 64);
        authority.MapGet("/healthz", () => Results.Ok());
        authority.MapPost("/api/v1/enrolments/exchange", (ExchangeEnrolmentRequest request) =>
        {
            proofs.Add(request.Attachment);
            return proofs.Count == 1
                ? Results.StatusCode(503)
                : Results.Json(new ExchangedEnrolment(installation, new IssuedPrincipalCredential(
                    new PrincipalDto("runner:" + runner, TaskServerPrincipalKinds.Runner, [], runner, now, null,
                        null, CodingRoleAttachment.Role, "machine-b"), credential, now)));
        });
        authority.MapGet("/api/v1/runners", () => new[]
        {
            new { runnerId = runner, capabilities = new[] { new { key = "git:push", status = "read-only" } } },
        });
        try
        {
            await authority.StartAsync(ct);
            // Hermetic machine ID: review sandboxes may lack or hide /etc/machine-id.
            var machineId = Path.Combine(root, "machine-id");
            File.WriteAllText(machineId, "0123456789abcdef0123456789abcdef\n");
            var fingerprint = CodingRoleAttachment.MachineFingerprint(File.ReadAllText(machineId));
            var payload = new JoinPayload(2, authority.Urls.Single(), "enr_" + new string('a', 64), "1.2.3",
                now, installation, runner, now.AddMinutes(15), HostId: "machine-b", EnrolmentId: operation,
                Attachment: new CodingRoleAttachmentTarget("review-b", fingerprint));
            var archive = CreateRelease(root);
            var config = Directory.CreateDirectory(Path.Combine(root, "config")).FullName;
            var units = Directory.CreateDirectory(Path.Combine(root, "units")).FullName;
            var opt = Directory.CreateDirectory(Path.Combine(root, "opt")).FullName;
            Directory.CreateSymbolicLink(Path.Combine(opt, "current"), archive);
            var review = Path.Combine(config, "review.token");
            var gate = Path.Combine(units, "agent-host-gate.service");
            var reviewUnit = Path.Combine(units, "agent-host-review.service");
            File.WriteAllText(review, "review-credential-fixture");
            File.WriteAllText(gate, "gate");
            File.WriteAllText(reviewUnit, "review");

            var commands = Directory.CreateDirectory(Path.Combine(root, "commands")).FullName;
            WriteScript(commands, "getent", """
                if [ "$1" = passwd ]; then
                  [ -f "$ATTACH_FIXTURE/account" ] || exit 2
                  cat "$ATTACH_FIXTURE/account"
                else
                  [ -f "$ATTACH_FIXTURE/account" ] || exit 2
                  printf 'agent-host-coding:x:777:\n'
                fi
                """);
            WriteScript(commands, "useradd", """
                printf 'agent-host-coding:x:777:777::%s/state/coding-home:/usr/sbin/nologin\n' "$ATTACH_FIXTURE" > "$ATTACH_FIXTURE/account"
                printf 'useradd\n' >> "$ATTACH_FIXTURE/calls"
                """);
            WriteScript(commands, "install", """
                if [ "$4" = -o ]; then
                  /usr/bin/install -d -m "$3" "$8"
                else
                  /usr/bin/install "$@"
                fi
                """);
            var manager = WriteScript(commands, "systemctl", """
                printf '%s\n' "$*" >> "$ATTACH_FIXTURE/calls"
                if [ "$1" = show ]; then
                  printf 'not-found\n'
                elif [ "$1" = enable ] && [ ! -f "$ATTACH_FIXTURE/first-enable" ]; then
                  touch "$ATTACH_FIXTURE/first-enable"
                  exit 1
                fi
                """);

            async Task<(int ExitCode, string Output)> Join(JoinPayload token, string name, string? server = null)
            {
                var joinFile = Path.Combine(root, name);
                if (!File.Exists(joinFile)) SetupSecrets.WriteOwnerOnly(joinFile, JoinTokenCodec.Encode(token));
                var assembly = typeof(SetupApplication).Assembly.Location;
                var start = new ProcessStartInfo("dotnet")
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                };
                foreach (var argument in new[] { assembly, "--join", "--unattended",
                             "--join-token-file", joinFile, "--release-dir", root, "--runner-name", "machine-b",
                             "--server-url", server ?? authority.Urls.Single() })
                    start.ArgumentList.Add(argument);
                start.Environment["PATH"] = commands + ":" + Environment.GetEnvironmentVariable("PATH");
                start.Environment["ATTACH_FIXTURE"] = root;
                start.Environment["AGENT_SETUP_MACHINE_ID_FILE"] = machineId;
                start.Environment["AGENT_SETUP_SKIP_ROOT_CHECK"] = "1";
                start.Environment.Remove("AGENT_SETUP_SKIP_SYSTEMD");
                start.Environment["AGENT_SETUP_SYSTEMCTL"] = manager;
                start.Environment["AGENT_SETUP_HOST_OPT"] = opt;
                start.Environment["AGENT_SETUP_HOST_CONFIG"] = config;
                start.Environment["AGENT_SETUP_HOST_STATE"] = Path.Combine(root, "state");
                start.Environment["AGENT_SETUP_SYSTEMD_ROOT"] = units;
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync(ct);
                var stderr = process.StandardError.ReadToEndAsync(ct);
                try { await process.WaitForExitAsync(ct); }
                finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                return (process.ExitCode, await stdout + await stderr);
            }

            var wrong = await Join(payload with { Attachment = payload.Attachment! with { MachineFingerprint = new string('0', 64) } }, "wrong.join");
            Assert.Equal(1, wrong.ExitCode);
            Assert.Contains("different Linux machine", wrong.Output);
            Assert.Empty(proofs);
            Assert.False(File.Exists(Path.Combine(config, CodingRoleAttachment.ReceiptName)));
            var wrongOrigin = await Join(payload, "wrong-origin.join", "https://other.example.test");
            Assert.Equal(1, wrongOrigin.ExitCode);
            Assert.Contains("The join token names authority", wrongOrigin.Output);
            Assert.Empty(proofs);
            var interrupted = await Join(payload, "original.join");
            Assert.Equal(1, interrupted.ExitCode);
            Assert.Contains(operation, interrupted.Output);
            Assert.False(File.Exists(Path.Combine(root, "account")));
            var serviceFailure = await Join(payload, "original.join");
            Assert.Equal(1, serviceFailure.ExitCode);
            Assert.Contains("exited with code 1", serviceFailure.Output);
            var resumed = await Join(payload, "original.join");
            Assert.True(resumed.ExitCode == 0, resumed.Output);
            var repeat = await Join(payload, "original.join");
            Assert.True(repeat.ExitCode == 0, repeat.Output);
            Assert.Contains("already installed", repeat.Output);
            Assert.Equal(3, proofs.Count);
            Assert.Equal(operation, proofs[0]!.EnrolmentId);
            Assert.All(proofs, proof => Assert.Equal(proofs[0], proof));
            var calls = File.ReadAllLines(Path.Combine(root, "calls"));
            Assert.Single(calls, call => call == "useradd");
            Assert.Equal(2, calls.Count(call => call == "enable --now agent-host.service"));
            Assert.DoesNotContain(calls, call => call.Contains("review") || call.Contains("gate"));
            Assert.Equal("review-credential-fixture", File.ReadAllText(review));
            Assert.Equal("review", File.ReadAllText(reviewUnit));
            Assert.Equal("gate", File.ReadAllText(gate));
            Assert.Equal(archive, new DirectoryInfo(Path.Combine(opt, "current")).LinkTarget);
            var environment = File.ReadAllText(Path.Combine(config, "runner.env"));
            Assert.Contains("RUNNER_HOSTNAME=machine-b", environment);
            Assert.Contains("RUNNER_PARENT_MACHINE=machine-b", environment);
            Assert.Contains("RUNNER_STATE_DIR=" + Path.Combine(root, "state", "coding-state"), environment);
            var unit = File.ReadAllText(Path.Combine(units, CodingRoleAttachment.UnitName));
            Assert.Contains("User=agent-host-coding", unit);
            Assert.Contains("HOME=" + Path.Combine(root, "state", "coding-home"), unit);
            Assert.Contains("Delegate=cpu pids memory", unit);
            Assert.DoesNotContain(proofs[0]!.ResumeKey, File.ReadAllText(Path.Combine(config, CodingRoleAttachment.ReceiptName)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRelease(string root)
    {
        var name = "agent-host-1.2.3";
        var build = Directory.CreateDirectory(Path.Combine(root, "build", name)).FullName;
        Directory.CreateDirectory(Path.Combine(build, "linux-x64"));
        Directory.CreateDirectory(Path.Combine(build, "systemd"));
        foreach (var path in new[] { "linux-x64/agent-host", "systemd/agent-host.service",
                     "agent-host-resource-governance.sh", "agent-studio-setup", "RELEASE", "VERSION" })
            File.WriteAllText(Path.Combine(build, path), "1.2.3\n");
        var archive = Path.Combine(root, name + ".tar.gz");
        using (var file = File.Create(archive))
        using (var gzip = new GZipStream(file, CompressionMode.Compress))
            TarFile.CreateFromDirectory(build, gzip, includeBaseDirectory: true);
        File.WriteAllText(Path.Combine(root, "SHA256SUMS"),
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive))) + "  " + Path.GetFileName(archive));
        return build;
    }

    [SupportedOSPlatform("linux")]
    private static string WriteScript(string root, string name, string body)
    {
        var path = Path.Combine(root, name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
