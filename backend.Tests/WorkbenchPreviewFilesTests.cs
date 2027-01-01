using AgentStudio.Docs;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5027: the preview list and the path check of the Dossier file route.</summary>
public sealed class WorkbenchPreviewFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "workbench-previews-" + Guid.NewGuid().ToString("N"));
    private readonly string _folder;

    public WorkbenchPreviewFilesTests()
    {
        _folder = Path.Combine(_root, "docs", "concepts", "export-retention");
        Write("workbench.json", "{\"schemaVersion\":1,\"id\":\"export-retention\"}");
        Write("index.html", "<h1>Export retention</h1>");
        Write("mockups/list.html", "<h1>List</h1>");
        Write("mockups/detail.htm", "<h1>Detail</h1>");
        Write("mockups/styles.css", "h1 { color: red; }");
        Write("notes.md", "# Notes");
        Write(".cache/hidden.html", "<h1>Hidden</h1>");
        File.WriteAllText(Path.Combine(_root, "docs", "concepts", "outside.html"), "<h1>Outside</h1>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void List_NamesEveryHtmlFileBelowTheFolder_EntryPageFirst()
    {
        var list = WorkbenchPreviewFiles.List(_root, Item())!;

        Assert.Equal("export-retention", list.WorkbenchId);
        Assert.Equal("docs/concepts/export-retention", list.Folder);
        Assert.Equal(["index.html", "mockups/detail.htm", "mockups/list.html"], list.Items.Select(item => item.Path));
        Assert.Equal("docs/concepts/export-retention/mockups/list.html", list.Items[2].RepoPath);
        Assert.Equal("<h1>List</h1>".Length, list.Items[2].Bytes);
    }

    [Fact]
    public void FolderOf_WalksUpFromANestedEntryToTheDescriptorFolder()
    {
        var item = Item("docs/concepts/export-retention/mockups/list.html");

        Assert.Equal(Path.GetFullPath(_folder), WorkbenchPreviewFiles.FolderOf(_root, item));
        Assert.Null(WorkbenchPreviewFiles.FolderOf(_root, Item("docs/concepts/export-retention/missing.html")));
        Assert.Null(WorkbenchPreviewFiles.FolderOf(_root, Item() with { Valid = false }));
    }

    [Theory]
    [InlineData("index.html")]
    [InlineData("mockups/list.html")]
    [InlineData("mockups\\detail.htm")]
    [InlineData("mockups/styles.css")]
    public void Resolve_ServesFilesBelowTheFolder(string relPath)
    {
        var full = WorkbenchPreviewFiles.Resolve(_folder, relPath);

        Assert.NotNull(full);
        Assert.StartsWith(Path.GetFullPath(_folder) + Path.DirectorySeparatorChar, full);
    }

    [Theory]
    [InlineData("../outside.html")]
    [InlineData("mockups/../../outside.html")]
    [InlineData("mockups/..")]
    [InlineData("/etc/passwd.html")]
    [InlineData("mockups//list.html")]
    [InlineData("")]
    [InlineData("notes.md")]
    [InlineData("workbench.json.bak")]
    [InlineData("missing.html")]
    [InlineData(".git/config.html")]
    public void Resolve_RefusesAnythingOutsideTheFolderOrNotServed(string relPath)
    {
        Directory.CreateDirectory(Path.Combine(_folder, ".git"));
        File.WriteAllText(Path.Combine(_folder, ".git", "config.html"), "<h1>Git</h1>");

        Assert.Null(WorkbenchPreviewFiles.Resolve(_folder, relPath));
    }

    [Fact]
    public void Resolve_RefusesALinkThatLeavesTheFolder()
    {
        var link = Path.Combine(_folder, "linked.html");
        try { File.CreateSymbolicLink(link, Path.Combine(_root, "docs", "concepts", "outside.html")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return; }

        Assert.Null(WorkbenchPreviewFiles.Resolve(_folder, "linked.html"));
        Assert.DoesNotContain(WorkbenchPreviewFiles.List(_root, Item())!.Items, item => item.Path == "linked.html");
    }

    [Fact]
    public void ApplyHeaders_SandboxesTheFileWithoutTheStudioOrigin()
    {
        var headers = new DefaultHttpContext().Response.Headers;

        WorkbenchPreviewFiles.ApplyHeaders(headers);

        var policy = headers.ContentSecurityPolicy.ToString();
        Assert.StartsWith("sandbox allow-scripts;", policy);
        Assert.DoesNotContain("allow-same-origin", policy);
        Assert.Equal("nosniff", headers.XContentTypeOptions.ToString());
        Assert.Equal("text/html; charset=utf-8", WorkbenchPreviewFiles.ContentTypeOf("index.html"));
    }

    private WorkbenchListItem Item(string entryPath = "docs/concepts/export-retention/index.html") =>
        new("export-retention", "Export retention", "Question", "active", null, default, entryPath,
            true, null, []);

    private void Write(string relPath, string content)
    {
        var path = Path.Combine(_folder, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
