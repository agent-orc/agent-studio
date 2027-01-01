using System.Globalization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.DecisionRecords;

/// <summary>AGT-5267: one review finding that names a skill version the review aspect received.</summary>
public sealed record SkillReviewFinding(string ProjectId, string TaskKey, string ReviewAttemptId, string Aspect,
    string SkillId, string? Version, string Digest, string? Section, string Subject, string Contract,
    string Violation, string Evidence, DateTimeOffset AtUtc);

public sealed partial class StudioDecisionStore
{
    /// <summary>
    /// Keeps the findings of one review aspect that name a skill. Only skills recorded in the
    /// aspect's review run version set are kept, with the version and digest that run received;
    /// a finding naming any other skill is dropped. A repeated report adds nothing.
    /// </summary>
    internal int RecordReviewSkillFindings(string project, string job, string taskKey, string reviewAttempt,
        string aspect, IReadOnlyList<ReviewFindingClaim>? findings, DateTimeOffset at)
    {
        if (_path is null || findings is not { Count: > 0 }) return 0;
        var delivered = RunVersions(StudioRunIds.Review(project, job, reviewAttempt + ":" + aspect))
            .Where(entry => entry.Kind == StudioVersionKinds.Skill)
            .GroupBy(entry => entry.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var kept = findings.Where(finding => finding?.SkillId is { } id && delivered.ContainsKey(id)).ToArray();
        if (kept.Length == 0) return 0;
        var projectId = ProjectKey(project) ?? project;
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var added = 0;
        foreach (var finding in kept)
        {
            var skill = delivered[finding.SkillId!];
            using var insert = Command(connection, transaction, """
                INSERT INTO skill_review_findings
                    (project_id, task_key, review_attempt, aspect, skill_id, version, digest, section,
                     subject, contract, violation, evidence, at_utc)
                VALUES ($project, $task, $attempt, $aspect, $skill, $version, $digest, $section,
                    $subject, $contract, $violation, $evidence, $at)
                ON CONFLICT DO NOTHING
                """, ("$project", projectId), ("$task", taskKey), ("$attempt", reviewAttempt), ("$aspect", aspect),
                ("$skill", skill.Id), ("$version", skill.Number), ("$digest", skill.Version),
                ("$section", finding.SkillSection), ("$subject", finding.Subject), ("$contract", finding.Contract),
                ("$violation", finding.Violation), ("$evidence", finding.Evidence),
                ("$at", at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)));
            added += insert.ExecuteNonQuery();
        }
        transaction.Commit();
        return added;
    }

    /// <summary>
    /// Every finding that names a skill, newest first. <c>ProjectId</c> is the registry id, or the
    /// recorded project name when the registry did not know it; callers filter by project access.
    /// </summary>
    internal IReadOnlyList<SkillReviewFinding> SkillReviewFindings(string skillId)
    {
        if (_path is null || !File.Exists(_path)) return [];
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT project_id, task_key, review_attempt, aspect, skill_id, version, digest, section,
                subject, contract, violation, evidence, at_utc
            FROM skill_review_findings
            WHERE skill_id = $skill
            ORDER BY at_utc DESC, review_attempt, aspect, subject
            """, ("$skill", skillId));
        using var reader = command.ExecuteReader();
        var rows = new List<SkillReviewFinding>();
        string? Optional(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), Optional(5), reader.GetString(6), Optional(7), reader.GetString(8),
                reader.GetString(9), reader.GetString(10), reader.GetString(11),
                DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture)));
        return rows;
    }
}
