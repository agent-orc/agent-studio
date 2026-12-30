import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

spec = importlib.util.spec_from_file_location("hotspots", Path(__file__).with_name("registry-hotspots.py"))
hotspots = importlib.util.module_from_spec(spec)
spec.loader.exec_module(hotspots)
REPO = Path(__file__).resolve().parents[1]
MARK = "The reviewed card itself changes this file"
CONVERTED = ["docs/concepts/orchestrator-drive-to-conclusion.html",
             "docs/operations/security/overview.md", "docs/operations/setup/operator-agent.md"]
GIT_TIME = dict(os.environ, GIT_AUTHOR_DATE="2026-11-24T12:00:00Z", GIT_COMMITTER_DATE="2026-11-24T12:00:00Z")


class RegistryHotspotTests(unittest.TestCase):
    def test_guard_only_writes_reports_with_explicit_output(self):
        with tempfile.TemporaryDirectory() as folder:
            repo = Path(folder)
            results = repo / "job"
            results.mkdir()
            env = dict(GIT_TIME, JOB_RESULTS_DIR=str(results), AGENT_REVIEW_NAMESPACE="")
            for args in (["init", "-q", "-b", "card"], ["config", "user.name", "Fixture"],
                         ["config", "user.email", "fixture@example.invalid"],
                         ["commit", "--allow-empty", "-qm", "base"]):
                subprocess.run(["git", "-C", folder, *args], check=True, capture_output=True, env=env)

            def run(*args, expected=0):
                result = subprocess.run([sys.executable, hotspots.__file__, "--repo", folder, *args],
                                        cwd=repo, env=env, capture_output=True, text=True)
                self.assertEqual(expected, result.returncode, result.stdout + result.stderr)
                return result.stdout + result.stderr

            self.assertIn("Fetch the 'develop' branch", run("--guard", "review", expected=1))
            self.assertEqual([], list(results.iterdir()))
            self.assertIn("0 cards; 0 conflicts", run("--guard"))
            self.assertEqual([], list(results.iterdir()))

            output = repo / "report"
            names = {"registry-hotspots.json", "registry-hotspots.md"}
            run("--guard", "--output", str(output))
            self.assertEqual(names, {file.name for file in output.iterdir()})
            run()
            self.assertEqual(names, {file.name for file in results.iterdir()})

    def test_only_unique_valid_registrations_handle_hotspots(self):
        rules = [
            dict(path="routes.tsv", wholeFile="rows"),
            dict(path="services.txt", wholeFile="rows", sorted="ordinal"),
            dict(path="settings.md", wholeFile="rows", sorted="ignore-case"),
            dict(path="changes.md", wholeFile="additions"),
            dict(path="section.md", startMarker="start", endMarker="end"),
            dict(path="unknown.tsv", wholeFile="lines"),
            dict(path="bad-order.tsv", wholeFile="rows", sorted="descending"),
            dict(path="sorted.md", wholeFile="additions", sorted="ordinal"),
            dict(path="mixed.md", wholeFile="rows", startMarker="start", endMarker="end"),
            dict(path="duplicate.tsv", wholeFile="rows"),
            dict(path="duplicate.tsv", wholeFile="additions"),
        ]
        self.assertEqual({"routes.tsv": (), "services.txt": (), "settings.md": (), "changes.md": (),
                          "section.md": ("start", "end")}, dict(hotspots.registered_files(rules)))

    def test_three_conflict_leaders_have_bounded_append_registrations(self):
        registrations = [json.loads(p.read_text()) for p in
                         (REPO / ".agent-studio/append-only-registries").glob("*.json")]
        for path in CONVERTED:
            with self.subTest(path=path):
                rule = next((r for r in registrations if r["path"] == path), None)
                self.assertIsNotNone(rule, f"Register bounded append-only additions for {path}")
                text = (REPO / path).read_text()
                self.assertEqual(1, text.count(rule["startMarker"]))
                self.assertEqual(1, text.count(rule["endMarker"]))

    def test_weekly_guard_counts_distinct_cards_and_identifies_unhandled_registries(self):
        with tempfile.TemporaryDirectory() as folder:
            repo = Path(folder)
            path = "NewRegistration.cs"
            (repo / path).write_text("services.AddSingleton<X>();\n" * 10)
            rows = [dict(card=f"AGT-{i}", at="2026-11-24T12:00:00Z", paths=[path]) for i in range(9)]
            self.assertEqual([], hotspots.guard(rows[:8] * 2, repo, set(), 8))
            problems = hotspots.guard(rows, repo, set(), 8)
            self.assertEqual(1, len(problems))
            self.assertEqual(dict(path=path, week="2026-11-23", count=9), problems[0])
            self.assertEqual([], hotspots.guard(rows, repo, {path}, 8))
            rows[-1]["at"] = "2026-11-30T00:00:00Z"
            self.assertEqual([], hotspots.guard(rows, repo, set(), 8))

    def test_concurrent_eighth_cards_warn_after_merge_and_mark_a_touching_review(self):
        with tempfile.TemporaryDirectory() as folder:
            repo = Path(folder)
            path = "NewRegistration.cs"
            output = repo / "report"

            def git(*args):
                return subprocess.check_output(["git", "-C", folder, *args], env=GIT_TIME,
                                               stderr=subprocess.DEVNULL).decode().strip()

            def commit(message, filename, content):
                (repo / filename).write_text(content)
                git("add", "--", filename)
                git("commit", "-qm", message)

            def check(exit_code, review=True, checkout=repo):
                env = os.environ.copy()
                if review:
                    env["AGENT_REVIEW_NAMESPACE"] = "fixture-attempt"
                else:
                    env.pop("AGENT_REVIEW_NAMESPACE", None)
                result = subprocess.run([sys.executable, hotspots.__file__, "--guard", "--repo", str(checkout),
                                         "--output", str(output)], env=env, capture_output=True, text=True)
                self.assertEqual(exit_code, result.returncode, result.stdout + result.stderr)
                return result.stdout + result.stderr

            def check_draft(touched, review=True, checkout=repo):
                text = check(0, review, checkout)
                self.assertIn(f"WARNING: {path}: 9 distinct cards", text)
                self.assertIn("Card draft: ", text)
                self.assertEqual(touched, MARK in text)
                report = json.loads((output / "registry-hotspots.json").read_text())
                self.assertEqual([(path, touched)], [(draft["area"], draft["changedByReviewedCard"])
                                                     for draft in report["cardDrafts"]])
                self.assertEqual([touched], [MARK in warning for warning in report["warnings"]])

            git("init", "-q", "-b", "develop")
            git("config", "user.name", "Fixture")
            git("config", "user.email", "fixture@example.invalid")
            content = "services.AddSingleton<X>();\n" * 10
            commit("base", path, content)
            for card in range(1, 8):
                content += f"// {card}\n"
                commit(f"Integrate AGT-{card}", path, content)
            base = git("rev-parse", "HEAD")
            for card in [8, 9]:
                git("switch", "-qc", f"card-{card}", base)
                # Independent edits at opposite ends merge cleanly.
                change = "// first\n" + content if card == 8 else content + "// last\n"
                commit(f"AGT-{card}: change registration", path, change)
                check(0)
            git("switch", "-q", "develop")
            git("merge", "--no-ff", "-qm", "Integrate AGT-8", "card-8")
            # Exact-result review can be detached and can span several commits.
            git("update-ref", "refs/remotes/origin/develop", base)
            git("switch", "--detach", "-q")
            commit("Revise the same card\n\nAgent-Studio-Task: AGT-8", path, "// same card\n" + content)
            check(0)
            git("checkout", "--detach", "-q", "develop")
            commit("Integrate AGT-9: change registration", path, "// first\n" + content + "// last\n")
            check_draft(touched=True)
            subject = git("rev-parse", "HEAD")
            # The subject names an already counted card, not the owner of this review.
            git("merge", "--no-ff", "-qm", "Integrate AGT-8 follow-up into card work", "card-9")
            check_draft(touched=True)
            commit("AGT-9: finish after local merge", "notes.txt", "done")
            check_draft(touched=True)
            git("checkout", "--detach", "-q", subject)
            commit("Finish the card\n\nIntegrate the notes.\n\nAgent-Studio-Task: AGT-9", "notes.txt", "done")
            ninth = git("rev-parse", "HEAD")
            check_draft(touched=True)
            git("switch", "-q", "develop")
            git("merge", "--no-ff", "-qm", "Integrate AGT-9", "card-9")
            self.assertIn("WARNING", check(0, review=False))
            report = json.loads((output / "registry-hotspots.json").read_text())
            self.assertEqual([path], [draft["area"] for draft in report["cardDrafts"]])
            git("switch", "--detach", "-q")
            commit("AGT-10: unrelated", "notes.txt", "unrelated")
            check_draft(touched=False)
            # Review clones may contain the subject history without a named target branch.
            git("fetch", "-q", ".", "refs/heads/develop")
            git("update-ref", "-d", "refs/remotes/origin/develop")
            git("branch", "-D", "develop")
            check(0)
            git("checkout", "--detach", "-q", ninth)
            check_draft(touched=True)

            # The private review transport fetches the target through a temporary ref.
            git("checkout", "--detach", "-q", ninth + "~2")
            commit(f"Integrate net change from {ninth[:8]}\n\nAgent-Studio-Net-Change-Of: {ninth}",
                   path, "// first\n" + content + "// last\n")
            git("update-ref", "refs/agent-review/fetched", "HEAD")
            git("fetch", "-q", ".", "refs/agent-review/fetched")
            git("update-ref", "-d", "refs/agent-review/fetched")
            commit("AGT-10: unrelated", "notes.txt", "unrelated")
            check_draft(touched=False)
            # Baseline worktrees and clean repeats use the candidate's integration fetch.
            baseline = repo / "baseline"
            git("worktree", "add", "--detach", "-q", str(baseline), "HEAD^")
            check_draft(touched=False, checkout=baseline)
            repeat = repo / "repeat"
            git("clone", "-q", "--shared", "--no-checkout", folder, str(repeat))
            git("-C", str(repeat), "checkout", "-q", "--detach", ninth)
            check_draft(touched=True, checkout=repeat)
            git("fetch", "-q", ".", "refs/heads/card-9")
            self.assertIn("Fetch the 'develop' branch", check(1))

    def review_with_config(self, config, branch="develop"):
        """Review a one-commit card with a copy of the script next to the given config text."""
        with tempfile.TemporaryDirectory() as folder:
            repo, scripts = Path(folder) / "repo", Path(folder) / "scripts"
            repo.mkdir()
            scripts.mkdir()
            script = shutil.copy(hotspots.__file__, scripts)
            if config is not None:
                (scripts / "registry-hotspots.json").write_text(config)
            for args in (["init", "-q", "-b", branch], ["config", "user.name", "Fixture"],
                         ["config", "user.email", "fixture@example.invalid"],
                         ["commit", "--allow-empty", "-qm", "base"], ["switch", "-qc", "card"],
                         ["commit", "--allow-empty", "-qm", "AGT-1: card"]):
                subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True, env=GIT_TIME)
            result = subprocess.run([sys.executable, script, "--guard", "review", "--repo", str(repo),
                                     "--output", str(repo / "report")], capture_output=True, text=True)
            return result.returncode, result.stdout + result.stderr

    def test_review_exits_1_when_the_target_ref_is_unavailable(self):
        config = json.dumps(dict(weeklyCardLimit=8, handled=[]))
        self.assertEqual(0, self.review_with_config(config)[0])
        code, text = self.review_with_config(config, branch="other")
        self.assertEqual(1, code, text)
        self.assertIn("Fetch the 'develop' branch", text)

    def test_review_exits_1_when_the_hotspot_config_is_unreadable(self):
        for config, error in [(None, "FileNotFoundError"), ("{", "JSONDecodeError")]:
            with self.subTest(error=error):
                code, text = self.review_with_config(config)
                self.assertEqual(1, code, text)
                self.assertIn(error, text)

    def test_ledger_filters_project_target_period_and_deduplicates_collisions(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            row = dict(version=1, id="collision", project="Studio", integrationTarget="develop",
                       detectedAtUtc="2026-11-24T00:00:00Z", cardKey="AGT-1",
                       files=[dict(path="a.cs"), dict(path="a.cs")])
            (root / "one.json").write_text(json.dumps(row))
            (root / "duplicate.json").write_text(json.dumps(row))
            (root / "other.json").write_text(json.dumps(row | dict(id="other", project="Fixture")))
            (root / "bad.json").write_text("{")
            start, end = hotspots.instant("2026-11-24"), hotspots.instant("2026-11-25")
            rows, warnings = hotspots.recorded_conflicts(root, "Studio", "develop", start, end)
            self.assertEqual(1, len(rows))
            self.assertEqual([dict(path="a.cs", count=1)], hotspots.rank(rows))
            self.assertEqual(1, len(warnings))
            self.assertEqual([], hotspots.recorded_conflicts(root, "Studio", "main", start, end)[0])

    def test_integrations_measure_net_change_and_count_a_card_once(self):
        with tempfile.TemporaryDirectory() as folder:
            repo = Path(folder)
            def git(*args):
                return subprocess.check_output(["git", "-C", folder, *args], stderr=subprocess.DEVNULL,
                                               env=GIT_TIME).decode().strip()
            git("init", "-q", "-b", "develop")
            git("config", "user.name", "Fixture")
            git("config", "user.email", "fixture@example.invalid")
            (repo / "a.cs").write_text("base\n")
            git("add", ".")
            git("commit", "-qm", "base")
            git("switch", "-qc", "delivery")
            (repo / "a.cs").write_text("base\nentry\n")
            git("add", ".")
            git("commit", "-qm", "AGT-1: entry")
            git("switch", "-q", "develop")
            git("merge", "--no-ff", "-qm", "Integrate AGT-1: entry", "delivery")
            git("commit", "--allow-empty", "-qm", "Integrate AGT-1: repeated receipt")
            start, end = hotspots.instant("2026-11-24"), hotspots.instant("2026-11-27")
            rows, unknown = hotspots.integrated(repo, "HEAD", start, end)
            self.assertEqual([], unknown)
            self.assertEqual([dict(path="a.cs", count=1)], hotspots.rank(rows, True))

    def test_guard_reports_missing_source_commits_without_losing_available_attribution(self):
        with tempfile.TemporaryDirectory() as folder:
            repo = Path(folder)
            def git(*args):
                return subprocess.check_output(["git", "-C", folder, *args], stderr=subprocess.DEVNULL,
                                               env=GIT_TIME).decode().strip()
            git("init", "-q", "-b", "develop")
            git("config", "user.name", "Fixture")
            git("config", "user.email", "fixture@example.invalid")
            (repo / "a.cs").write_text("base\n")
            git("add", ".")
            git("commit", "-qm", "base")
            git("commit", "--allow-empty", "-qm", "AGT-1: available source")
            source = git("rev-parse", "HEAD")
            git("commit", "--allow-empty", "-qm", f"Integrate net change from {source[:8]}")
            # Receipt-only attribution must also work when the source object has been pruned.
            missing_source = "f" * 40
            for message in [f"Integrate net change from {missing_source[:8]}",
                            "Integrate net change\n\nAgent-Studio-Net-Change-Of: " + missing_source]:
                git("commit", "--allow-empty", "-qm", message)
            missing = git("rev-parse", "HEAD~1"), git("rev-parse", "HEAD")
            git("commit", "--allow-empty", "-qm", "Integrate net change from " + missing_source,
                "-m", "Agent-Studio-Task: AGT-2")
            git("commit", "--allow-empty", "-qm", "Integrate AGT-3: named card",
                "-m", "Agent-Studio-Net-Change-Of: " + missing_source)
            output = repo / "reports"
            result = subprocess.run(["python" if os.name == "nt" else "python3",
                                     str(REPO / "scripts/registry-hotspots.py"), "--guard",
                                     "--repo", folder, "--output", str(output)], capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            report = json.loads((output / "registry-hotspots.json").read_text())
            self.assertEqual(set(missing), set(report["unattributedIntegrations"]))
            self.assertEqual({"AGT-1", "AGT-2", "AGT-3"}, {row["card"] for row in report["integrations"]})
            self.assertEqual(3, report["integratedCards"])

    def test_git_fallback_recovers_paths_from_a_resolved_sync_merge(self):
        with tempfile.TemporaryDirectory() as folder:
            repo = Path(folder)
            def git(*args):
                return subprocess.run(["git", "-C", folder, *args], capture_output=True, check=True,
                                      env=GIT_TIME).stdout.decode().strip()
            git("init", "-q", "-b", "develop")
            git("config", "user.name", "Fixture")
            git("config", "user.email", "fixture@example.invalid")
            (repo / "registry.md").write_text("header\nfooter\n")
            git("add", ".")
            git("commit", "-qm", "base")
            git("switch", "-qc", "delivery")
            (repo / "registry.md").write_text("header\ndelivery\nfooter\n")
            git("add", ".")
            git("commit", "-qm", "AGT-2: delivery")
            git("switch", "-q", "develop")
            (repo / "registry.md").write_text("header\nintegration\nfooter\n")
            git("add", ".")
            git("commit", "-qm", "Integrate AGT-1: entry")
            git("switch", "-q", "delivery")
            merge = subprocess.run(["git", "-C", folder, "merge", "--no-commit", "develop"],
                                   capture_output=True, env=GIT_TIME)
            self.assertEqual(1, merge.returncode)
            (repo / "registry.md").write_text("header\nintegration\ndelivery\nfooter\n")
            git("add", ".")
            git("commit", "-qm", "AGT-2: merge develop")
            rows = hotspots.historical_conflicts(repo, "HEAD", hotspots.instant("2026-11-24"),
                                                 hotspots.instant("2026-11-27"))
            self.assertEqual(1, len(rows))
            self.assertEqual(["registry.md"], rows[0]["paths"])
            self.assertEqual("git-replayed-sync", rows[0]["source"])


if __name__ == "__main__":
    unittest.main()
