using System.Text.Json;
using AgentStudio.Deploy;

namespace AgentStudio.Benchmarks;

internal sealed class BenchBrowser(GateReleaseCheckRunner runner)
{
    internal async Task<BenchCheck> CheckScriptAsync(string hostname, BenchProbe probe, string source, CancellationToken ct)
    {
        var module = "data:text/javascript;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(source));
        var script = $$"""
            const { chromium } = require('/tmp/probe/node_modules/playwright');
            const fs = require('fs');
            (async () => {
              const browser = await chromium.launch({ args: ['--no-sandbox'] });
              let result = { passed: false, evidence: "Kit browser check failed." };
              try {
                const baseUrl = {{JsonSerializer.Serialize("https://" + hostname)}};
                const page = await browser.newPage();
                await page.route('**/*', route => new URL(route.request().url()).origin === baseUrl ? route.continue() : route.abort());
                const check = (await import({{JsonSerializer.Serialize(module)}})).default;
                const answer = await check({ page, baseUrl });
                if (answer === true) result = { passed: true, evidence: "Kit browser check passed." };
                else if (answer && typeof answer.passed === 'boolean' && typeof answer.evidence === 'string')
                  result = { passed: answer.passed, evidence: answer.evidence.slice(0, 1000) };
              } catch { result = { passed: false, evidence: "Kit browser check threw or could not load." }; }
              finally { await browser.close(); }
              fs.writeFileSync('/work/result.json', JSON.stringify(result));
            })().catch(() => process.exit(1));
            """;
        using var report = JsonDocument.Parse(await runner.BenchmarkBrowserAsync(script, 4096, ct));
        var passed = report.RootElement.GetProperty("passed").GetBoolean();
        return new(probe.Id, passed, report.RootElement.GetProperty("evidence").GetString() ?? "Kit browser check returned no evidence.");
    }

    internal async Task<byte[]> CaptureAsync(string hostname, int width, CancellationToken ct)
    {
        var script = $$"""
            const { chromium } = require('/tmp/probe/node_modules/playwright');
            const fs = require('fs');
            (async () => {
              const browser = await chromium.launch({ args: ['--no-sandbox'] });
              const page = await browser.newPage({ viewport: { width: {{width}}, height: {{(width == 390 ? 844 : 900)}} });
              const origin = {{JsonSerializer.Serialize("https://" + hostname)}};
              await page.route('**/*', route => route.request().isNavigationRequest() &&
                new URL(route.request().url()).origin !== origin ? route.abort() : route.continue());
              await page.goto(origin, { waitUntil: 'domcontentloaded', timeout: 30000 });
              await page.screenshot({ path: '/work/screenshot.png', timeout: 30000 });
              await browser.close();
              fs.writeFileSync('/work/result.json', fs.readFileSync('/work/screenshot.png').toString('base64'));
            })().catch(() => process.exit(1));
            """;
        var png = Convert.FromBase64String(await runner.BenchmarkBrowserAsync(script, 8 * 1024 * 1024, ct));
        if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != width)
            throw new InvalidDataException("Invalid benchmark screenshot.");
        return png;
    }
}
