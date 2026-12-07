"""Tests for scripts/split-backend-tests.py (AGT-4750). Run with python3 -B."""

import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

SCRIPT = Path(__file__).with_name("split-backend-tests.py")
SPEC = importlib.util.spec_from_file_location("split_backend_tests", SCRIPT)
split = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(split)
REPO = SCRIPT.parent.parent

OLD_PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <IsTestProject>true</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="xunit" Version="2.9.3" />
  </ItemGroup>
  <ItemGroup>
    <None Include="Fixtures\\quota\\claude\\**\\*" CopyToOutputDirectory="PreserveNewest" />
    <None Include="Fixtures\\otlp\\*.pb;Fixtures\\otlp\\template\\*.pb" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\\backend\\OrchestratorApi.csproj" />
    <!-- Aliased so the runner's records do not collide. -->
    <ProjectReference Include="..\\runner\\AgentRunner.csproj">
      <Aliases>Runner</Aliases>
    </ProjectReference>
    <Using Include="AgentStudio.Runner" />
  </ItemGroup>
</Project>
"""


def project(name, role, tests=10, lines=100):
    return split.TestProject(name, role, f"backend.Tests/{name}/OrchestratorApi.{name}.Tests.csproj",
                             f"OrchestratorApi.{name}.Tests", tests, lines)


PROJECTS = [project("Runner", "area", lines=300), project("Tasks", "area", lines=100),
            project("Cross", "fallback", lines=100), project("Guards", "guards", lines=50),
            project("Support", "support", tests=0, lines=20)]


class SplitBackendTestsTests(unittest.TestCase):
    def test_props_keep_the_shared_settings_with_paths_from_backend_tests(self):
        props = split.render_props(OLD_PROJECT, "AgentStudio.Tests.Orderer", PROJECTS[4], PROJECTS[3],
                                   ["backend.Tests/Module/BackendTestModule.cs"])

        root = ET.fromstring(props)
        self.assertIn("GetPathOfFileAbove('Directory.Build.props'", root.find("Import").get("Project"))
        self.assertEqual(root.find("PropertyGroup/TargetFramework").text, "net10.0")
        references = {item.get("Include"): item for item in root.iter("ProjectReference")}
        self.assertEqual(set(references), {"$(MSBuildThisFileDirectory)..\\backend\\OrchestratorApi.csproj",
                                           "$(MSBuildThisFileDirectory)..\\runner\\AgentRunner.csproj"})
        self.assertEqual(references["$(MSBuildThisFileDirectory)..\\runner\\AgentRunner.csproj"].find("Aliases").text,
                         "Runner")
        fixtures = {item.get("Include"): item.get("LinkBase") for item in root.iter("None")}
        self.assertEqual(fixtures, {
            "$(MSBuildThisFileDirectory)Fixtures\\quota\\claude\\**\\*": "Fixtures\\quota\\claude\\",
            "$(MSBuildThisFileDirectory)Fixtures\\otlp\\*.pb": "Fixtures\\otlp\\",
            "$(MSBuildThisFileDirectory)Fixtures\\otlp\\template\\*.pb": "Fixtures\\otlp\\template\\",
        })
        self.assertIn("<!-- Aliased so the runner's records do not collide. -->", props)
        orderer = root.find("ItemGroup/AssemblyAttribute")
        self.assertEqual([orderer.find("_Parameter1").text, orderer.find("_Parameter2").text],
                         ["AgentStudio.Tests.Orderer", "OrchestratorApi.Support.Tests"])
        self.assertEqual([item.get("Include") for item in root.iter("InternalsVisibleTo")], ["OrchestratorApi.Guards.Tests"])
        shared = root.find("ItemGroup/Compile")
        self.assertEqual([shared.get("Include"), shared.get("Link")],
                         ["$(MSBuildThisFileDirectory)Module\\BackendTestModule.cs", "Module\\BackendTestModule.cs"])
        self.assertNotIn("\n\n    <", props.split("<AssemblyAttribute")[0].rsplit("<ItemGroup>", 1)[1])

    def test_old_project_content_without_a_rule_stops_the_split(self):
        for item in ('<Compile Remove="Skipped.cs" />', '<Content Include="x.json" />'):
            with self.subTest(item=item), self.assertRaisesRegex(split.SplitError, "has no rule"):
                split.render_props(OLD_PROJECT.replace("<Using ", f"{item}\n    <Using "), None, PROJECTS[4], PROJECTS[3])

    def test_area_projects_reference_support_and_guards_reference_every_project(self):
        area = ET.fromstring(split.render_csproj(PROJECTS[0], PROJECTS))
        self.assertEqual([item.get("Include") for item in area.iter("ProjectReference")],
                         ["..\\Support\\OrchestratorApi.Support.Tests.csproj"])
        guards = ET.fromstring(split.render_csproj(PROJECTS[3], PROJECTS))
        self.assertEqual([item.get("Include") for item in guards.iter("ProjectReference")], [
            "..\\Support\\OrchestratorApi.Support.Tests.csproj", "..\\Runner\\OrchestratorApi.Runner.Tests.csproj",
            "..\\Tasks\\OrchestratorApi.Tasks.Tests.csproj", "..\\Cross\\OrchestratorApi.Cross.Tests.csproj"])
        support = ET.fromstring(split.render_csproj(PROJECTS[4], PROJECTS))
        self.assertEqual(len(list(support.iter("InternalsVisibleTo"))), 4)

    def test_class_filters_go_to_the_projects_that_declare_the_classes(self):
        classes = {"LeaseTests": {"Runner"}, "BoardTests": {"Tasks"}, "SharedTests": {"Runner", "Tasks"}}
        command = ('dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter '
                   '"(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|FullyQualifiedName~LeaseTests.Renews'
                   '|FullyQualifiedName~BoardTests)"')
        self.assertEqual([(target.name, text) for target, text in split.split_command(command, PROJECTS, classes)], [
            ("Runner", 'dotnet test backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj --no-build --filter '
                       '"(Category!=MachineBound)&(FullyQualifiedName~LeaseTests.Renews)"'),
            ("Tasks", 'dotnet test backend.Tests/Tasks/OrchestratorApi.Tasks.Tests.csproj --no-build --filter '
                      '"(Category!=MachineBound)&(FullyQualifiedName~BoardTests)"'),
            ("Guards", 'dotnet test backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj --no-build --filter '
                       '"(Category!=MachineBound)&(FullyQualifiedName~.Architecture.)"'),
        ])
        whole = split.split_command(
            "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound",
            PROJECTS, classes)
        self.assertEqual([target.name for target, _ in whole], ["Runner", "Tasks", "Cross", "Guards"])
        with self.assertRaisesRegex(split.SplitError, "ambiguous"):
            split.split_command('dotnet test x --filter "FullyQualifiedName~SharedTests"', PROJECTS, classes)
        with self.assertRaisesRegex(split.SplitError, "names no test class"):
            split.split_command('dotnet test x --filter "FullyQualifiedName~MissingTests"', PROJECTS, classes)

    def test_suites_split_per_project_and_keep_their_budget(self):
        old = "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound"
        text = "\n".join([
            "commands:",
            "  test:",
            f"    - {old}",
            "    - dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build",
            "testSuites:",
            "  # The base suite.",
            "  - id: backend-base",
            "    category: base",
            "    expectedDurationSeconds: 90",
            '    command: dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter '
            '"(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard|FullyQualifiedName~LeaseTests)"',
            "  - id: backend-routine",
            "    category: routine",
            "    expectedDurationSeconds: 1000",
            "    # Measured on the gate host.",
            "    shards: 4",
            f"    command: {old}",
            "  - id: backend-coverage",
            "    category: release",
            "    expectedDurationSeconds: 100",
            f"    command: {old} --collect Coverage --results-directory coverage/dotnet/backend",
            "  - id: runner-routine",
            "    category: routine",
            "    command: dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build",
            "cachePaths: []",
            ""])
        result = split.rewrite_project_yml(text, PROJECTS, {"LeaseTests": {"Runner"}})
        lines = result.split("\n")
        commands = [line for line in lines[:lines.index("testSuites:")] if "dotnet test" in line]
        self.assertEqual(len(commands), 5)
        self.assertIn("    - dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build", commands)
        ids = [line.split(": ")[1] for line in lines if line.startswith("  - id: ")]
        self.assertEqual(ids, ["backend-runner-base", "backend-guards-base",
                               "backend-runner-routine", "backend-tasks-routine", "backend-cross-routine",
                               "backend-guards-routine",
                               "backend-runner-coverage", "backend-tasks-coverage", "backend-cross-coverage",
                               "backend-guards-coverage", "runner-routine"])
        budgets = [int(line.split(": ")[1]) for line in lines if line.startswith("    expectedDurationSeconds: ")]
        self.assertEqual(sum(budgets[:2]), 90)
        self.assertEqual(budgets[2:6], [545, 182, 182, 91])
        self.assertEqual(sum(budgets[6:10]), 100)
        self.assertEqual(lines.count("    # Measured on the gate host."), 1)
        self.assertEqual(lines.count("    shards: auto"), 4)
        self.assertIn("--results-directory coverage/dotnet/backend/guards", result)
        self.assertNotIn("OrchestratorApi.Tests.csproj", result)
        # Suite commands equal the command entries, so the gate can shard them.
        routine = [line[len("    command: "):] for line in lines if line.startswith("    command: ")][2:6]
        self.assertEqual(routine, [line[len("    - "):] for line in commands[:4]])

    def test_stages_split_per_project_with_their_measurement_group(self):
        text = "\n".join([
            "stages:",
            "  - id: backend-tests",
            "    kind: test",
            "    command: dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build --filter Category!=MachineBound",
            "    memory: 16 GiB",
            "    measurementGroup: backend-routine",
            "  - id: runner-tests",
            "    command: dotnet test runner.Tests/AgentRunner.Tests.csproj --no-build",
            ""])
        lines = split.rewrite_project_yml(text, PROJECTS, {}).split("\n")
        self.assertEqual([line for line in lines if line.startswith("  - id: ")], [
            "  - id: backend-runner-tests", "  - id: backend-tasks-tests", "  - id: backend-cross-tests",
            "  - id: backend-guards-tests", "  - id: runner-tests"])
        self.assertEqual([line for line in lines if "measurementGroup" in line], [
            "    measurementGroup: backend-runner-routine", "    measurementGroup: backend-tasks-routine",
            "    measurementGroup: backend-cross-routine", "    measurementGroup: backend-guards-routine"])

    def test_review_base_checks_follow_their_classes_and_category(self):
        text = json.dumps([
            {"suite": "backend-routine", "paths": ["*"], "category": "ReviewBase",
             "requiredClasses": ["AgentStudio.Tests.LeaseTests", "AgentStudio.Tests.BoardTests"]},
            {"suite": "orchestrator-engine-routine", "paths": ["task-server/"], "classes": ["Engine.Tests.CutoverTests"]},
        ])
        suites = {"backend-routine": [(PROJECTS[0], "backend-runner-routine"), (PROJECTS[1], "backend-tasks-routine"),
                                      (PROJECTS[2], "backend-cross-routine")]}
        rewritten = split.rewrite_review_base(
            text, suites, {"LeaseTests": {"Runner"}, "BoardTests": {"Tasks"}}, {"ReviewBase": {"Tasks"}})
        self.assertIn('"paths": ["*"],', rewritten)
        checks = json.loads(rewritten)
        self.assertEqual(checks, [
            {"suite": "backend-runner-routine", "paths": ["*"], "requiredClasses": ["AgentStudio.Tests.LeaseTests"]},
            {"suite": "backend-tasks-routine", "paths": ["*"], "category": "ReviewBase",
             "requiredClasses": ["AgentStudio.Tests.BoardTests"]},
            {"suite": "orchestrator-engine-routine", "paths": ["task-server/"], "classes": ["Engine.Tests.CutoverTests"]},
        ])

    def test_selection_rows_name_every_suite_a_split_suite_became(self):
        text = ("testSuites:\n  - id: backend-routine\ntestSelection:\n  - paths: [backend/]\n"
                "    suites: [backend-routine, runner-routine]\n  - paths: [docs/]\n    suites: [docs-check]\n")
        suites = {"backend-routine": [(PROJECTS[0], "backend-runner-routine"), (PROJECTS[1], "backend-tasks-routine")]}
        rewritten = split.rewrite_selection_suites(text, suites)
        self.assertIn("    suites: [backend-runner-routine, backend-tasks-routine, runner-routine]\n", rewritten)
        self.assertIn("    suites: [docs-check]\n", rewritten)
        self.assertIn("  - id: backend-routine\n", rewritten)

    def test_friend_assemblies_replace_the_old_name_once(self):
        text = '<Project>\r\n  <ItemGroup>\r\n    <InternalsVisibleTo Include="OrchestratorApi.Tests" />\r\n  </ItemGroup>\r\n</Project>\r\n'
        once = split.ensure_friend_assemblies(text, PROJECTS)
        self.assertNotIn('"OrchestratorApi.Tests"', once)
        self.assertEqual(once.count("<InternalsVisibleTo "), 5)
        self.assertIn('    <InternalsVisibleTo Include="OrchestratorApi.Guards.Tests" />\r\n', once)
        self.assertEqual(split.ensure_friend_assemblies(once, PROJECTS), once)
        partial = once.replace('    <InternalsVisibleTo Include="OrchestratorApi.Tasks.Tests" />\r\n', "")
        self.assertEqual(split.ensure_friend_assemblies(partial, PROJECTS).count("<InternalsVisibleTo "), 5)

    @unittest.skipIf(shutil.which("dotnet") is None, "needs the dotnet CLI for the solution")
    def test_split_moves_files_updates_consumers_and_changes_nothing_on_a_second_run(self):
        with tempfile.TemporaryDirectory() as directory:
            repo = Path(directory) / "repo"
            outside = Path(directory)
            files = {
                "Directory.Build.props": "<Project />\n",
                "backend.Tests/OrchestratorApi.Tests.csproj": OLD_PROJECT,
                "backend.Tests/LeaseTests.cs": "namespace AgentStudio.Tests;\npublic sealed class LeaseTests { }\n",
                "backend.Tests/Module/BackendTestModule.cs": "namespace AgentStudio.Tests;\n",
                "backend.Tests/Architecture/LayerTests.cs":
                    "namespace AgentStudio.Tests.Architecture;\n// Exempt: backend.Tests/LeaseTests.cs\n",
                "backend.Tests/SampleTests.cs": "// Fixture repository: backend.Tests/LeaseTests.cs\n",
                "runner.Tests/MirrorGuardTests.cs": "// Mirrors backend.Tests/Architecture/LayerTests.cs\n",
                "backend.Tests/Architecture/Fixtures/baseline.txt": "backend.Tests/LeaseTests.cs 2\n",
                "backend.Tests/Fixtures/TestHost/Orderer.cs": '[assembly: TestCaseOrderer(\n    "AgentStudio.Tests.Orderer", '
                                                             '"OrchestratorApi.Tests")]\n\nnamespace AgentStudio.Tests;\n'
                                                             'public sealed class Orderer { public const string '
                                                             'AssemblyName = "OrchestratorApi.Tests"; }\n',
                "backend.Tests/Fixtures/quota/claude/sample.json": "{}\n",
                "backend/OrchestratorApi.csproj": '<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n'
                                                  '    <InternalsVisibleTo Include="OrchestratorApi.Tests" />\n  </ItemGroup>\n</Project>\n',
                ".agent-studio/project.yml": "commands:\n  test:\n    - dotnet test backend.Tests/OrchestratorApi.Tests.csproj "
                                             "--no-build --filter Category!=MachineBound\n",
                split.SELECTION_CANDIDATE: "commands:\n  test:\n    - dotnet test backend.Tests/OrchestratorApi.Tests.csproj "
                                           "--no-build --filter Category!=MachineBound\ntestSuites:\n  - id: backend-routine\n"
                                           "    category: routine\n    command: dotnet test backend.Tests/OrchestratorApi.Tests.csproj "
                                           "--no-build --filter Category!=MachineBound\ntestSelection:\n  - paths: [backend/]\n"
                                           "    suites: [backend-routine]\n",
                "docs/guide.md": "See `backend.Tests/LeaseTests.cs` and the guards under `backend.Tests/Architecture/`.\n",
                "scripts/scenario.sh": 'dotnet test "$repo_root/backend.Tests/OrchestratorApi.Tests.csproj" --no-build\n',
            }
            for path, text in files.items():
                (repo / path).parent.mkdir(parents=True, exist_ok=True)
                (repo / path).write_text(text)
            for path in (split.CONFIG, split.PROPS_TEMPLATE, split.RUNSETTINGS_TEMPLATE):
                (repo / path).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(REPO / path, repo / path)
            subprocess.run(["dotnet", "new", "sln", "-n", "agent-taskboard", "--format", "sln", "-o", str(repo)],
                           check=True, capture_output=True)
            subprocess.run(["dotnet", "sln", "agent-taskboard.sln", "add", "backend.Tests/OrchestratorApi.Tests.csproj"],
                           cwd=repo, check=True, capture_output=True)
            git = ["git", "-C", str(repo), "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                   "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null"]
            subprocess.run([*git, "init", "-q"], check=True)
            subprocess.run([*git, "add", "."], check=True)
            subprocess.run([*git, "commit", "-qm", "fixture"], check=True)
            plan = {"schemaVersion": 1, "projects": [
                {"name": p.name, "role": p.role, "projectFile": p.file, "assemblyName": p.assembly,
                 "tests": p.tests, "lines": p.lines} for p in PROJECTS], "unplaced": [],
                "shared": ["backend.Tests/Module/BackendTestModule.cs"], "files": [
                {"path": "backend.Tests/LeaseTests.cs", "project": "Runner", "target": "backend.Tests/Runner/LeaseTests.cs"},
                {"path": "backend.Tests/Architecture/LayerTests.cs", "project": "Guards",
                 "target": "backend.Tests/Guards/Architecture/LayerTests.cs"},
                {"path": "backend.Tests/SampleTests.cs", "project": "Runner", "target": "backend.Tests/Runner/SampleTests.cs"},
                {"path": "backend.Tests/Fixtures/TestHost/Orderer.cs", "project": "Support",
                 "target": "backend.Tests/Support/Fixtures/TestHost/Orderer.cs"},
            ]}
            (outside / "plan.json").write_text(json.dumps(plan))

            def run():
                return subprocess.run([sys.executable, "-B", str(SCRIPT), "--plan", str(outside / "plan.json"),
                                       "--results", str(outside / "out")],
                                      cwd=repo, capture_output=True, text=True, env={**os.environ, "JOB_RESULTS_DIR": ""})

            first = run()
            self.assertEqual(first.returncode, 0, first.stdout + first.stderr)
            self.assertIn("4 planned files, 4 to move", first.stdout)
            # Guards name real files and follow the moves; other tests keep their sample paths.
            self.assertIn("Exempt: backend.Tests/Runner/LeaseTests.cs",
                          (repo / "backend.Tests/Guards/Architecture/LayerTests.cs").read_text())
            self.assertIn("Fixture repository: backend.Tests/LeaseTests.cs",
                          (repo / "backend.Tests/Runner/SampleTests.cs").read_text())
            self.assertEqual("// Mirrors backend.Tests/Guards/Architecture/LayerTests.cs\n",
                             (repo / "runner.Tests/MirrorGuardTests.cs").read_text())
            self.assertTrue((repo / "backend.Tests/Runner/LeaseTests.cs").is_file())
            self.assertFalse((repo / "backend.Tests/OrchestratorApi.Tests.csproj").exists())
            self.assertTrue((repo / "backend.Tests/Fixtures/quota/claude/sample.json").is_file())
            orderer = (repo / "backend.Tests/Support/Fixtures/TestHost/Orderer.cs").read_text()
            self.assertNotIn("[assembly:", orderer)
            # A class-level [TestCaseOrderer] names the assembly through this constant.
            self.assertIn('const string AssemblyName = "OrchestratorApi.Support.Tests";', orderer)
            props = (repo / "backend.Tests/Directory.Build.props").read_text()
            self.assertIn("<_Parameter1>AgentStudio.Tests.Orderer</_Parameter1>", props)
            self.assertIn('Include="$(MSBuildThisFileDirectory)Module\\BackendTestModule.cs"', props)
            self.assertTrue((repo / "backend.Tests/Module/BackendTestModule.cs").is_file())
            solution = (repo / "agent-taskboard.sln").read_text()
            self.assertNotIn("OrchestratorApi.Tests.csproj", solution)
            self.assertIn("backend.Tests\\Guards\\OrchestratorApi.Guards.Tests.csproj", solution)
            self.assertIn('Include="OrchestratorApi.Support.Tests"', (repo / "backend/OrchestratorApi.csproj").read_text())
            self.assertIn("backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj --no-build",
                          (repo / ".agent-studio/project.yml").read_text())
            self.assertEqual((repo / "docs/guide.md").read_text(),
                             "See `backend.Tests/Runner/LeaseTests.cs` and the guards under `backend.Tests/Guards/Architecture/`.\n")
            self.assertEqual((repo / "backend.Tests/Architecture/Fixtures/baseline.txt").read_text(),
                             "backend.Tests/Runner/LeaseTests.cs 2\n")
            self.assertIn('"$repo_root/backend.Tests/OrchestratorApi.Tests.slnf"', (repo / "scripts/scenario.sh").read_text())
            candidate = (repo / split.SELECTION_CANDIDATE).read_text()
            self.assertNotIn("OrchestratorApi.Tests.csproj", candidate)
            self.assertIn("    suites: [backend-runner-routine, backend-tasks-routine, backend-cross-routine, "
                          "backend-guards-routine]\n", candidate)
            staged = subprocess.run(["git", "-C", str(repo), "status", "--porcelain"], capture_output=True, text=True).stdout
            self.assertIn("R  backend.Tests/LeaseTests.cs -> backend.Tests/Runner/LeaseTests.cs", staged)
            self.assertNotIn("??", staged)
            self.assertFalse([line for line in staged.splitlines() if line[1] != " "], staged)
            reviewed = json.loads((repo / split.REVIEWED_PLAN).read_text())
            self.assertEqual(reviewed["files"][0]["path"], "backend.Tests/Runner/LeaseTests.cs")

            (outside / "plan.json").write_text(json.dumps(reviewed))
            second = run()
            self.assertEqual(second.returncode, 0, second.stdout + second.stderr)
            self.assertIn("4 planned files, 0 to move, 0 change(s) in total", second.stdout)
            self.assertEqual(staged, subprocess.run(["git", "-C", str(repo), "status", "--porcelain"],
                                                    capture_output=True, text=True).stdout)

            # A run that stopped before removing the old project file regenerates the
            # props; the orderer already left its source, so the props keep it.
            subprocess.run(["git", "-C", str(repo), "checkout", "HEAD", "--", "backend.Tests/OrchestratorApi.Tests.csproj"],
                           check=True)
            third = run()
            self.assertEqual(third.returncode, 0, third.stdout + third.stderr)
            self.assertIn("<_Parameter1>AgentStudio.Tests.Orderer</_Parameter1>",
                          (repo / "backend.Tests/Directory.Build.props").read_text())
            self.assertFalse((repo / "backend.Tests/OrchestratorApi.Tests.csproj").exists())


if __name__ == "__main__":
    unittest.main()
