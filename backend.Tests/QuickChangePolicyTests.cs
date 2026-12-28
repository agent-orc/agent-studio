using AgentStudio.Deploy;
using AgentStudio.Git;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5565: which changed files may go live as a quick change.</summary>
public sealed class QuickChangePolicyTests
{
    [Fact]
    public void Five_interface_files_are_allowed_and_six_are_refused()
    {
        string[] five = ["frontend/src/app/board/card.html", "src/app/card.scss", "src/assets/logo.svg",
            "public/notes.md", "frontend/src/app/board/card.ts"];
        Assert.True(Evaluate(five).Allowed);

        var six = Evaluate([.. five, "public/hero.webp"]);
        Assert.False(six.Allowed);
        Assert.Contains("6 files", Assert.Single(six.Reasons));
    }

    [Theory]
    [InlineData("frontend/src/a.html")]
    [InlineData("frontend/src/a.scss")]
    [InlineData("frontend/src/a.css")]
    [InlineData("frontend/src/a.ts")]
    [InlineData("src/app/a.svg")]
    [InlineData("src/assets/a.png")]
    [InlineData("public/a.webp")]
    [InlineData("public/a.md")]
    public void Each_interface_ending_is_allowed(string path) => Assert.True(Evaluate([path]).Allowed);

    [Fact]
    public void An_unknown_and_an_empty_list_are_refused()
    {
        Assert.False(QuickChangePolicy.Evaluate(null).Allowed);
        Assert.Contains("no file", Assert.Single(QuickChangePolicy.Evaluate([]).Reasons));
    }

    [Fact]
    public void A_deleted_a_renamed_and_an_unknown_kind_of_change_are_refused()
    {
        Assert.Contains("deleted", Reason(new("D", "src/app/a.ts")));
        Assert.Contains("renamed", Reason(new("R", "src/app/b.ts", "src/app/a.ts")));
        Assert.Contains("does not know", Reason(new("T", "src/app/a.ts")));
    }

    [Theory]
    [InlineData("package.json", "package or lock file")]
    [InlineData("frontend/package-lock.json", "package or lock file")]
    [InlineData("frontend/src/yarn.lock", "package or lock file")]
    [InlineData("backend/Features/Board/Board.cs", "outside the interface folders")]
    [InlineData("backend/src/app/a.ts", "outside the interface folders")]
    [InlineData("docs/readme.md", "outside the interface folders")]
    [InlineData("src/app/data.json", "not a kind of file")]
    [InlineData("src/app/run.js", "not a kind of file")]
    [InlineData(".github/a.md", "starts with a dot")]
    [InlineData("src/app/.hidden/a.ts", "starts with a dot")]
    [InlineData("src/app/../server/a.ts", "starts with a dot")]
    public void Other_files_are_refused_with_their_reason(string path, string reason)
        => Assert.Contains(reason, Reason(new("M", path)));

    [Theory]
    [InlineData("auth", "src/app/OAuth/a.ts")]
    [InlineData("login", "src/app/login-form.html")]
    [InlineData("sign-in", "src/app/Sign-In/a.ts")]
    [InlineData("signin", "src/app/signin/a.ts")]
    [InlineData("security", "src/app/security/a.ts")]
    [InlineData("permission", "src/app/permissions.ts")]
    [InlineData("iam", "src/app/iam/a.ts")]
    [InlineData("role", "src/app/user-roles.ts")]
    [InlineData("delete", "src/app/delete-dialog.html")]
    [InlineData("deletion", "src/app/deletion/a.ts")]
    [InlineData("retention", "src/app/retention.ts")]
    [InlineData("migration", "src/app/Migrations/a.ts")]
    public void Each_excluded_word_is_refused(string word, string path)
    {
        Assert.Contains(word, QuickChangePolicy.ExcludedWords);
        Assert.Contains($"\"{word}\"", Reason(new("M", path)));
    }

    private static QuickChangeVerdict Evaluate(IEnumerable<string> paths)
        => QuickChangePolicy.Evaluate(paths.Select(path => new GitPathChange("M", path)).ToArray());

    private static string Reason(GitPathChange change) => Assert.Single(QuickChangePolicy.Evaluate([change]).Reasons);
}
