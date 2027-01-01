using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>
/// A drawn member picture in the data repository (AGT-5549), named by the SHA-256 of its file.
/// The accepted SVG is a closed list of elements, attributes and value characters, so a picture
/// can neither run a script nor load anything.
/// </summary>
internal static partial class TeamPortrait
{
    internal const int MaxBytes = 32 * 1024;
    private const string Svg = "http://www.w3.org/2000/svg";
    private const string Extension = ".svg";

    private static readonly HashSet<string> Elements = new(StringComparer.Ordinal) { "svg", "g", "rect", "path" };
    private static readonly HashSet<string> Attributes = new(StringComparer.Ordinal)
    {
        "viewBox", "width", "height", "x", "y", "rx", "ry", "d", "transform", "opacity",
        "fill", "fill-opacity", "fill-rule", "stroke", "stroke-width", "stroke-opacity",
        "stroke-linecap", "stroke-linejoin", "stroke-miterlimit", "stroke-dasharray", "stroke-dashoffset",
        "shape-rendering",
    };

    internal static bool IsName(string name) => NamePattern().IsMatch(name);

    internal static string PathFor(string workspaceId, string name) =>
        $"workspaces/{StudioDataRepository.Segment(workspaceId)}/portraits/{name}{Extension}";

    /// <summary>
    /// The workspace of a path inside a portrait folder; null for every other path. The folder itself is
    /// no portrait: the data repository also lists folders and refuses one that a validator claims as a file.
    /// </summary>
    internal static string? WorkspaceOf(string path) => path.Split('/') is ["workspaces", var workspace, "portraits", _, ..] ? workspace : null;

    internal static string UrlFor(string workspaceId, string name) =>
        $"/api/workspaces/{Uri.EscapeDataString(workspaceId)}/portraits/{name}";

    internal static string NameOf(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>Why the text is not an accepted picture; null when it is.</summary>
    internal static string? Error(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxBytes) return $"A portrait has at most {MaxBytes / 1024} KB.";
        try
        {
            using var reader = XmlReader.Create(new StringReader(content),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.Read())
            {
                if (reader.NodeType is XmlNodeType.EndElement or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace) continue;
                if (reader.NodeType != XmlNodeType.Element)
                    return "A portrait holds only the elements svg, g, rect and path, without text or comments.";
                if (ElementError(reader) is { } error) return error;
            }
            return null;
        }
        catch (XmlException) { return "A portrait must be a well-formed SVG file."; }
    }

    private static string? ElementError(XmlReader reader)
    {
        var (name, root) = (reader.Name, reader.Depth == 0);
        if (reader.NamespaceURI != Svg || !Elements.Contains(name) || root != (name == "svg"))
            return $"A portrait is one svg element with g, rect and path elements inside; '{name}' is not accepted here.";
        if (root && !IsViewBox(reader.GetAttribute("viewBox"))) return "A portrait needs a viewBox with a width and a height.";
        while (reader.MoveToNextAttribute())
        {
            if (reader.Name == "xmlns") continue;
            if (!Attributes.Contains(reader.Name)) return $"A portrait does not accept the attribute '{reader.Name}'.";
            if (!ValuePattern().IsMatch(reader.Value)) return $"A portrait does not accept the value of '{reader.Name}'.";
        }
        reader.MoveToElement();
        return null;
    }

    private static bool IsViewBox(string? value)
    {
        var parts = value?.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries) ?? [];
        var numbers = parts.Select(part => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) ? number : double.NaN).ToArray();
        return numbers.Length == 4 && !numbers.Any(double.IsNaN) && numbers[2] > 0 && numbers[3] > 0;
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex NamePattern();

    // Plain numbers, names and colours. A bracket follows only a colour or a transform function,
    // so url(...) and every escape or address are outside the pattern.
    [GeneratedRegex(@"\A(?:[A-Za-z0-9#%.,+\-\s]|(?<=(?:^|[\s,)])(?:rgba?|hsla?|matrix|translate|scale|rotate|skewX|skewY))\(|\))*\z")]
    private static partial Regex ValuePattern();
}

/// <summary>Refuses every file of the portrait folder that is not an accepted picture under its own hash.</summary>
internal sealed class TeamPortraitValidator : IStudioDataValidator
{
    public bool Matches(string path) => TeamPortrait.WorkspaceOf(path) is not null;

    public string? Error(string path, string content) =>
        path != TeamPortrait.PathFor(TeamPortrait.WorkspaceOf(path)!, TeamPortrait.NameOf(content))
            ? "A portrait file is named by the SHA-256 of its content, with the ending .svg."
            : TeamPortrait.Error(content);
}
