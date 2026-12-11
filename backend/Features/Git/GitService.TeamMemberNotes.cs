namespace AgentStudio.Git;

public partial class GitService
{
    // One ref per project holds the pending operations without creating a commit
    // or exposing the pending set in a checked-out file.
    internal (string? ObjectId, string? Contents) ReadTeamMemberNoteQueue(string root, string reference)
    {
        var (oid, error, code) = RunGitArgs(root, "rev-parse", "--verify", "--quiet", reference);
        if (code == 1) return (null, null);
        if (code != 0) throw new IOException($"Could not resolve the team member notes queue: {error.Trim()}");
        var (data, readError, readCode) = RunGitArgs(root, "cat-file", "blob", oid.Trim());
        if (readCode != 0) throw new IOException($"Could not read the team member notes queue: {readError.Trim()}");
        return (oid.Trim(), data);
    }

    internal string WriteTeamMemberNoteQueue(string root, string reference, string? previous, string contents)
    {
        var (oid, error, code) = RunGitArgs(root, ["hash-object", "-w", "--stdin"], contents);
        if (code != 0) throw new IOException($"Could not write the team member notes queue: {error.Trim()}");
        var next = oid.Trim();
        var (_, updateError, updateCode) = RunGitArgs(root, "update-ref", reference, next, previous ?? new string('0', next.Length));
        if (updateCode != 0) throw new IOException($"Could not update the team member notes queue: {updateError.Trim()}");
        return next;
    }

    internal bool IsTeamMemberNotePathIgnored(string root, string path)
    {
        var (_, error, code) = RunGitArgs(root, "check-ignore", "--quiet", "--", path);
        if (code > 1) throw new IOException($"Could not check the team member notes path: {error.Trim()}");
        return code == 0;
    }

    internal bool HasTeamMemberNoteBatch(string root, string subject)
    {
        var (value, error, code) = RunGitArgs(root, "log", "--first-parent", "--format=%s", "-n", "1",
            "--fixed-strings", "--grep=" + subject, "HEAD");
        if (code != 0) throw new IOException($"Could not check the team member notes batch: {error.Trim()}");
        return value.Trim() == subject;
    }
}
