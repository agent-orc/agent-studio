using System.Text.Json.Nodes;

namespace AgentStudio.MorningRound.Voice;

/// <summary>
/// The setup of a conversation in the form of <c>BidiGenerateContentSetup</c>
/// (https://ai.google.dev/gemini-api/docs/live-api). Pure: the same instructions give the same setup.
/// </summary>
internal static class VoiceSetup
{
    internal const string Model = "models/gemini-live-1";
    /// <summary>The kinds of a note, as the page lists them.</summary>
    internal static readonly string[] NoteKinds = ["follow-up", "question", "remark"];

    // No thinking level: only the default mode supports the scheduling of a tool result (WHEN_IDLE).
    internal static JsonObject Build(string instructions, bool proposes = false) => new()
    {
        ["model"] = Model,
        ["generationConfig"] = new JsonObject { ["responseModalities"] = new JsonArray("AUDIO") },
        ["systemInstruction"] = new JsonObject
        {
            ["parts"] = new JsonArray(new JsonObject { ["text"] = instructions }),
        },
        ["tools"] = new JsonArray(new JsonObject
        {
            ["functionDeclarations"] = new JsonArray([
                Function("look_up", "Asks your strong model a question that the text of the round does not answer. The result comes later.",
                    ("question", Text("One complete question that can be understood without this conversation."))),
                Function("note", "Writes one line into the Owner's list on the page. It starts nothing.",
                    ("kind", new JsonObject
                    {
                        ["type"] = "STRING", ["enum"] = new JsonArray([.. NoteKinds.Select(kind => JsonValue.Create(kind))]),
                    }),
                    ("text", Text("The line, in one short sentence."))),
                .. proposes ? [Proposal()] : Array.Empty<JsonNode>(),
            ]),
        }),
        ["inputAudioTranscription"] = new JsonObject(),
        ["outputAudioTranscription"] = new JsonObject(),
    };

    private static JsonObject Proposal() => Function("propose_answer",
        "Shows an answer to a question on the page as a proposal. It answers nothing; only the Owner does, with a tap.",
        ("question", new JsonObject { ["type"] = "INTEGER", ["description"] = "The number of the question in the text." }),
        ("answer", Text("The proposed answer, in the words of the choice or in one short sentence.")));

    private static JsonObject Text(string description) => new() { ["type"] = "STRING", ["description"] = description };

    private static JsonObject Function(string name, string description, params (string Name, JsonObject Schema)[] parameters) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["behavior"] = "NON_BLOCKING",
        ["parameters"] = new JsonObject
        {
            ["type"] = "OBJECT",
            ["properties"] = new JsonObject(parameters.Select(item => KeyValuePair.Create(item.Name, (JsonNode?)item.Schema))),
            ["required"] = new JsonArray([.. parameters.Select(item => JsonValue.Create(item.Name))]),
        },
    };
}
