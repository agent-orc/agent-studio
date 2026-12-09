using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed partial class AttemptAuthorityServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "attempt-authority-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public AttemptAuthorityServiceTests(ITestOutputHelper output) => _output = output;

    private AttemptAuthorityService NewService(
        Func<DateTime>? now = null,
        IAtomicJsonFileWriter? writer = null,
        int? terminalRetentionCount = null,
        ILogger<AttemptAuthorityService>? logger = null,
        string? repository = null)
    {
        repository ??= _root;
        Directory.CreateDirectory(repository);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = repository,
            ["AttemptAuthority:TerminalRetentionCount"] = terminalRetentionCount?.ToString(),
        }).Build();
        return new AttemptAuthorityService(
            config,
            logger ?? NullLogger<AttemptAuthorityService>.Instance,
            now,
            writer);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
