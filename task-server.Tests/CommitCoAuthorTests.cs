using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace TaskServer.Tests;

/// <summary>AGT-4784: one Co-authored-by trailer for the project's human co-author.</summary>
public sealed class CommitCoAuthorTests
{
    private static readonly CommitCoAuthor Robin = new("Robin Owner", "4242+robin@users.noreply.github.com");

    [Fact]
    public void A_subject_only_message_gets_the_trailer_after_a_blank_line()
        => Assert.Equal("AGT-1: Fix it\n\nCo-authored-by: Robin Owner <4242+robin@users.noreply.github.com>",
            Robin.AppendTo("AGT-1: Fix it"));

    [Fact]
    public void An_existing_trailer_block_is_extended_and_a_trailing_newline_kept()
    {
        var message = "Integrate net change from 1234abcd\n\nAgent-Studio-Net-Change-Of: 1234abcd\n";

        Assert.Equal("Integrate net change from 1234abcd\n\nAgent-Studio-Net-Change-Of: 1234abcd\n"
            + "Co-authored-by: Robin Owner <4242+robin@users.noreply.github.com>\n", Robin.AppendTo(message));
    }

    [Fact]
    public void A_body_paragraph_is_not_mistaken_for_a_trailer_block()
        => Assert.Equal("Subject\n\nRunner committed changes.\n\nCo-authored-by: Robin Owner <4242+robin@users.noreply.github.com>",
            Robin.AppendTo("Subject\n\nRunner committed changes."));

    [Fact]
    public void The_trailer_is_never_added_twice_even_with_other_co_authors_or_casing()
    {
        var once = Robin.AppendTo("Subject\n\nCo-authored-by: Claude <noreply@anthropic.com>");

        Assert.Equal(once, Robin.AppendTo(once));
        Assert.Single(once.Split('\n'), line => line.Contains(Robin.Email, StringComparison.Ordinal));
        var differentCase = "Subject\n\nco-authored-by: Robin <4242+ROBIN@users.noreply.github.com>";
        Assert.Equal(differentCase, Robin.AppendTo(differentCase));
    }

    [Fact]
    public void No_trailer_when_the_author_is_the_co_author_or_no_setting_exists()
    {
        Assert.Equal("Subject", Robin.AppendTo("Subject", " 4242+Robin@users.noreply.github.com "));
        Assert.Equal("Subject", CommitCoAuthor.Apply(null, "Subject", "runner@agent-studio.invalid"));
    }

    [Theory]
    [InlineData(null, null, true, false)]
    [InlineData(" ", "", true, false)]
    [InlineData("Robin", null, false, false)]
    [InlineData(null, "a@b.c", false, false)]
    [InlineData("Robin <x>", "a@b.c", false, false)]
    [InlineData("Robin", "Robin <a@b.c>", false, false)]
    [InlineData("Robin", "a@b", false, false)]
    [InlineData(" Robin ", " a@b.c ", true, true)]
    public void Input_is_validated_and_empty_clears(string? name, string? email, bool valid, bool hasValue)
    {
        Assert.Equal(valid, CommitCoAuthor.TryCreate(name, email, out var coAuthor, out var error));
        Assert.Equal(hasValue, coAuthor is not null);
        Assert.Equal(valid, error is null);
        if (hasValue) Assert.Equal(new CommitCoAuthor("Robin", "a@b.c"), coAuthor);
    }

    [Fact]
    public void A_stored_value_that_no_longer_validates_is_dropped()
    {
        Assert.Null(CommitCoAuthor.Normalize(new CommitCoAuthor("Robin", "broken")));
        Assert.Equal(Robin, CommitCoAuthor.Normalize(Robin with { Name = " Robin Owner " }));
    }
}
