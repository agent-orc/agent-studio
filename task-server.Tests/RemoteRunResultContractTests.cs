using System.Text.Json;
using Xunit;

namespace TaskServer.Tests;

[Trait("Category", "Guard")]
public sealed class RemoteRunResultContractTests
{
    [Fact]
    public void Schema_is_versioned_strict_and_requires_all_infrastructure_phases()
    {
        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath()));
        var root = schema.RootElement;

        Assert.Equal("https://json-schema.org/draft/2020-12/schema",
            root.GetProperty("$schema").GetString());
        Assert.False(root.GetProperty("additionalProperties").GetBoolean());
        Assert.Contains("contentSha256",
            root.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal("remote-run-result/v1",
            root.GetProperty("properties").GetProperty("schemaVersion")
                .GetProperty("const").GetString());
        Assert.Equal(2,
            root.GetProperty("$defs").GetProperty("tokenValue")
                .GetProperty("oneOf").GetArrayLength());
    }

    private static string SchemaPath() =>
        Path.Combine(ProtocolTests.RepositoryRoot(), "docs", "app", "schemas", "remote-run-result.schema.json");
}
