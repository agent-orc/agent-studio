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

}
