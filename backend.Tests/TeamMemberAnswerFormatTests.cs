using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>The detail of a refused answer names the wrong field and the expected type (AGT-5408).</summary>
public sealed class TeamMemberAnswerFormatTests
{
    private const string Item = """{"kind":"finding","title":"T","body":"B","project":null,"evidence":[],"impact":1,"urgency":1,"confidence":0.5,"fingerprintKey":"k"}""";
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [Theory]
    [InlineData("""{"items":[],"figures":[{"name":"a","value":"12 %","unit":"u","source":"s"}]}""", "$.figures[0].value: number expected")]
    [InlineData("""{"items":[],"figures":[{"name":"a","value":1,"source":"s"}]}""", "$.figures[0].unit: text expected, field is missing")]
    [InlineData("""{"items":[],"status":5}""", "$.status: text expected")]
    [InlineData("""{"items":[],"nextWakeAt":"soon"}""", "$.nextWakeAt: ISO 8601 time expected")]
    [InlineData("""{"items":null}""", "$.items: list expected")]
    [InlineData("""{"items":{}}""", "$.items: list expected")]
    [InlineData("{}", "$.items: list expected, field is missing")]
    [InlineData("""{"items":[],"mood":"good"}""", "$.mood: unknown field")]
    [InlineData("""{"items":[],"my.mood\n":1}""", "$['my.mood ']: unknown field")]
    [InlineData("null", "$: object expected")]
    [InlineData("[]", "$: object expected")]
    [InlineData("", "$: valid JSON expected at line 1, position 1")]
    [InlineData("```json\n{}\n```", "$: valid JSON expected at line 1, position 1")]
    [InlineData("""{"items":[]} Done.""", "$: valid JSON expected at line 1, position 14")]
    public void Wrong_format_names_the_field_and_the_expected_type(string answer, string detail)
        => Assert.Equal((null, detail), TeamMemberAnswerFormat.Read<TeamMemberOccurrenceResponseV1>(answer, Strict));

    [Fact]
    public void Nested_item_field_is_named_with_its_index()
    {
        var wrong = Item.Replace("\"impact\":1", "\"impact\":1.5", StringComparison.Ordinal);
        Assert.Equal("$.items[1].impact: whole number expected",
            TeamMemberAnswerFormat.Read<TeamMemberOccurrenceResponseV1>($$"""{"items":[{{Item}},{{wrong}}]}""", Strict).Detail);
    }

    [Fact]
    public void Correct_answer_is_read_and_a_long_detail_is_cut()
    {
        var (answer, detail) = TeamMemberAnswerFormat.Read<TeamMemberOccurrenceResponseV1>($$"""{"items":[{{Item}}]}""", Strict);
        Assert.Null(detail);
        Assert.Equal("T", Assert.Single(answer!.Items).Title);
        var unknown = $$"""{"items":[],"{{new string('x', 400)}}":1}""";
        Assert.Equal(300, TeamMemberAnswerFormat.Read<TeamMemberOccurrenceResponseV1>(unknown, Strict).Detail!.Length);
    }
}
