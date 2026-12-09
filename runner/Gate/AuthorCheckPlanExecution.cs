using System.Globalization;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal static class AuthorCheckPlanExecution
{
    internal static IEnumerable<string> Arguments(AuthorCheckPlan plan)
    {
        yield return Script;
        yield return "author-check";
        yield return "/tmp/work";
        yield return "/snapshot";
        yield return plan.TestClass?.FullyQualifiedName ?? "";
        foreach (var step in plan.Steps)
        {
            yield return step.Id;
            yield return step.TestProject ?? "";
            yield return step.TestProject is null ? step.Command : step.TestFilter ?? "";
        }
    }

    internal static async Task<long?> ReadStepsAsync(StreamReader stream, AuthorCheckPlan plan,
        List<AuthorCheckStepResult> steps, CancellationToken ct)
    {
        long? cpuMicroseconds = null;
        while (await stream.ReadLineAsync(ct) is { } line)
        {
            var fields = line.Split(' ');
            if (cpuMicroseconds is not null)
                throw new InvalidDataException("The named check returned step evidence after CPU accounting.");
            if (fields is ["cpu", var usage] && long.TryParse(usage, NumberStyles.None,
                CultureInfo.InvariantCulture, out var measured))
                cpuMicroseconds = measured;
            else if (fields is ["start", var started] && steps.Count < plan.Steps.Count
                && plan.Steps[steps.Count].Id == started && (steps.Count == 0 || steps[^1].ExitCode == 0))
                steps.Add(new(started, null));
            else if (fields is ["exit", var finished, var code, "yes" or "no" or "-"] && steps.Count > 0
                && steps[^1].Id == finished && steps[^1].ExitCode is null
                && int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var exitCode) && exitCode <= 255)
            {
                var result = new AuthorCheckStepResult(finished, exitCode, fields[3] == "-" ? null : fields[3] == "yes");
                if (!AuthorCheckPlanEvidence.MatchesStep(plan.Steps[steps.Count - 1], result))
                    throw new InvalidDataException("The named check returned invalid step evidence.");
                steps[^1] = result;
            }
            else
                throw new InvalidDataException("The named check returned invalid step evidence.");
        }
        return cpuMicroseconds;
    }

    // Only the supervisor writes step records to stdout. Approved commands and
    // the test adapter send their output to stderr for the card log.
    private const string Script = """
        set -eu
        report_cpu() {
            # The private cgroup namespace exposes this workload's CPU counter.
            if [ -r /sys/fs/cgroup/cpu.stat ] && [ "$(cat /proc/self/cgroup)" = '0::/' ]; then
                while read -r field value; do
                    if [ "$field" = usage_usec ]; then
                        printf 'cpu %s\n' "$value"
                        break
                    fi
                done < /sys/fs/cgroup/cpu.stat
            fi
        }
        trap report_cpu EXIT
        work=$1 snapshot=$2 test_class=$3
        shift 3
        mkdir "$work" >&2
        cp -R "$snapshot"/. "$work" >&2
        cd "$work"
        if [ -d /opt/author-check/npm-cache ] && [ -n "${NPM_CONFIG_CACHE:-}" ]; then
            mkdir -p "$NPM_CONFIG_CACHE" >&2
            cp -R /opt/author-check/npm-cache/. "$NPM_CONFIG_CACHE" >&2
            chmod -R u+w "$NPM_CONFIG_CACHE" >&2
        fi

        run_test_class() {
            project=$1 baseline_filter=$2
            scratch=$(mktemp -d) || return 1
            assembly=$(dotnet msbuild "$project" -nologo -getProperty:TargetPath) || return 1
            case "$assembly" in
                /*.dll) ;;
                *) echo "Error: Expected a single VSTest assembly for $project."; return 1 ;;
            esac
            dotnet vstest "$assembly" /ListFullyQualifiedTests "/ListTestsTargetPath:$scratch/tests" || return 1

            # VSTest equality ignores case. Refuse ambiguous class names and
            # form one equality predicate per case-sensitive discovered method.
            predicates=$(LC_ALL=C awk -v target="$test_class" '
                {
                    sub(/\r$/, "")
                    class = $0
                    sub(/\.[^.]+$/, "", class)
                    if (tolower(class) != tolower(target)) next
                    if (class != target) { alternate = 1; next }
                    if ($0 !~ /^[A-Za-z0-9_.+]+$/) { invalid = 1; next }
                    filter = filter (filter ? "|" : "") "FullyQualifiedName=" $0
                }
                END {
                    if (invalid || (filter && alternate)) exit 1
                    print filter
                }' "$scratch/tests") || {
                echo "Error: VSTest could not safely select the exact class $test_class."
                return 1
            }
            if [ -z "$predicates" ]; then return 3; fi
            if [ "${#predicates}" -gt 64000 ]; then
                echo "Error: The exact test class exceeds the supported VSTest filter size."
                return 1
            fi
            if [ -n "$baseline_filter" ]; then predicates="($baseline_filter)&($predicates)"; fi
            dotnet vstest "$assembly" "/TestCaseFilter:$predicates" "/ResultsDirectory:$scratch" \
                "/Logger:trx;LogFileName=results.trx" || return 1
            if [ ! -f "$scratch/results.trx" ] || ! grep -Eq '<Counters total="[1-9][0-9]*"' "$scratch/results.trx"; then
                return 3
            fi
        }

        matched=no
        while [ "$#" -gt 0 ]; do
            step=$1 project=$2 command=$3
            shift 3
            printf 'start %s\n' "$step"
            code=0 tests=-
            if [ -n "$project" ]; then
                run_test_class "$project" "$command" >&2 || code=$?
                case "$code" in
                    0) tests=yes; matched=yes ;;
                    3) tests=no; code=0
                       if [ "$#" -eq 0 ] && [ "$matched" = no ]; then
                           printf 'No tests matched the exact class %s.\n' "$test_class" >&2
                           code=1
                       fi ;;
                esac
            else
                /bin/sh -ec "$command" >&2 || code=$?
            fi
            printf 'exit %s %s %s\n' "$step" "$code" "$tests"
            if [ "$code" -ne 0 ]; then exit "$code"; fi
        done
        """;
}
