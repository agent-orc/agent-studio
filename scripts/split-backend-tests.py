#!/usr/bin/env python3
"""Split backend.Tests into area test projects (AGT-4750).

Plans every test file with tools/dependency-map, writes the shared
backend.Tests/Directory.Build.props from the former
backend.Tests/OrchestratorApi.Tests.csproj, creates one small project per
target, moves every file with `git mv`, and updates the solution and the
consumers that name the old test project: friend assemblies, project.yml
test commands and suites, scripts, guard baselines and living docs. It
stages the result and never commits.

Run it from the repository root on a clean tree:

    python3 scripts/split-backend-tests.py [--check] [--results DIR]

It is re-runnable. On a split tree it changes nothing. On a newer develop it
keeps the placements of the reviewed plan
(tools/dependency-map/backend-tests.plan.json) and plans new files with the
tool. It computes every edit first and changes nothing when a file has no
target project, a consumer it must update no longer has the expected shape,
or a tracked file would still name the old project afterwards.
"""

import argparse
from dataclasses import dataclass
import json
import math
import os
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

CONFIG = Path("tools/dependency-map/backend-tests-split.json")
REVIEWED_PLAN = Path("tools/dependency-map/backend-tests.plan.json")
TOOL = Path("tools/dependency-map/src")
PROPS_TEMPLATE = Path("tools/dependency-map/templates/backend-tests.props.template")
RUNSETTINGS_TEMPLATE = Path("tools/dependency-map/templates/backend.runsettings")
SOLUTION = Path("agent-taskboard.sln")
PROJECT_YML = Path(".agent-studio/project.yml")
REVIEW_BASE = Path(".agent-studio/review-base.json")
OLD_PROJECT = "backend.Tests/OrchestratorApi.Tests.csproj"
OLD_ASSEMBLY = "OrchestratorApi.Tests"
OLD_ASSEMBLY_CONSTANT = re.compile(rf'(\bconst string \w+ = )"{re.escape(OLD_ASSEMBLY)}";')
SOLUTION_FILTER = "backend.Tests/OrchestratorApi.Tests.slnf"
GUARD_TERMS = ("FullyQualifiedName~.Architecture.", "Category=Guard")
SELECTION_CANDIDATE = "testdata/project-test-selection.project.yml"
GUARD_CHECK = Path("backend/Features/Pipeline/IntegrationBackendGuardCheck.cs")

# Files that record what was true when they were written, or fixture data that
# tests read verbatim. Paths in them are evidence, not references to keep valid.
EVIDENCE = (
    re.compile(r"(^|/)[^/]*\.log$"),
    re.compile(r"^frontend/e2e/fixtures/"),
    re.compile(r"^backend\.Tests/Fixtures/"),
    re.compile(r"^testdata/"),
    re.compile(r"^results/"),
    re.compile(r"^status\.md$"),
    re.compile(r"^CHANGELOG\.md$"),
    re.compile(r"^docs/archive/"),
    re.compile(r"^docs/.*(\d{4}-\d{2}(-\d{2})?|evidence|audit|measurement|histor|workbench\.json|case-log)"),
    re.compile(r"^docs/(integration-lane-throughput|docs-drift-audit|red-test-isolation|merge-gate-economics)/"),
    re.compile(r"^tools/dependency-map/"),
    re.compile(r"^scripts/split-backend-tests"),
)

# Scripts, workflows and living docs whose commands run backend tests: the
# solution filter runs every backend test project with one command.
RUN_ALL = (
    ".agents/skills/runtime-log-analysis/scripts/README.md",
    ".github/workflows/build-profile-validation-windows.yml",
    "docs/concepts/process-termination-scenarios.html",
    "docs/operations/docker-ausfuehrungswelt-migration/index.html",
    "docs/operations/temp-and-cache-hygiene.md",
    "docs/operations/testing/test-host-startup.md",
    "docs/operations/testing/tunnel-loss-drill.md",
    "docs/operations/windows-process-spawn-safety.md",
    "docs/quality/frontend/performance.md",
    "docs/system/cli/skills/cli-claude.md",
    "docs/system/contracts/orchestration-decisions.md",
    "frontend/scripts/run-task-switch-budget.mjs",
    "scripts/fresh-host-recovery-drill.sh",
    "scripts/measure-temp-residue.sh",
    "scripts/operator/verify_full.py",
    "scripts/replay-batch-formations.sh",
    "scripts/scenario.sh",
)
# `dotnet test backend.Tests` (the folder) or the old project file in a command.
RUN_ALL_COMMAND = re.compile(r"(dotnet (?:test|build) \"?(?:\$repo_root/|\.\./)?)backend\.Tests(?:/OrchestratorApi\.Tests\.csproj)?(?=[\s\"'`]|$)")

# Living files that may keep naming the old project: comments that explain
# history, sample commands in tests of command parsing, and docs that cite
# the old command as an example.
OLD_NAME_ALLOWED = (
    re.compile(r"^api\.sh$"),
    re.compile(r"^runner\.Tests/"),
    re.compile(r"^backend\.Tests/"),
    re.compile(r"^frontend/e2e/"),
    re.compile(r"^frontend/src/"),
    re.compile(r"^testsupport/"),
    re.compile(r"^docs/"),
    re.compile(r"^\.agents/"),
    re.compile(r"^scripts/test-historical-runtime-assets\.sh$"),
    re.compile(r"^scripts/agent-check\.test\.py$"),
)


class SplitError(Exception):
    pass


@dataclass(frozen=True)
class TestProject:
    name: str
    role: str
    file: str
    assembly: str
    tests: int
    lines: int

    @property
    def slug(self):
        return self.name.lower()


@dataclass(frozen=True)
class Move:
    source: str
    target: str
    project: str


def git(*args, check=True):
    result = subprocess.run(["git", *args], capture_output=True, text=True)
    if check and result.returncode:
        raise SplitError(f"git {' '.join(args)} failed: {result.stderr.strip()}")
    return result.stdout


def tracked_files():
    return [path for path in git("ls-files", "-z").split("\0") if path]


def read(path):
    with open(path, encoding="utf-8", newline="") as file:
        return file.read()


def write(path, text):
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="") as file:
        file.write(text)


def newline_of(text):
    return "\r\n" if "\r\n" in text else "\n"


def load_json_with_comments(path):
    lines = [line for line in read(path).splitlines() if not line.lstrip().startswith("//")]
    return json.loads("\n".join(lines))


# ---------------------------------------------------------------- plan

def run_tool(results):
    plan_path = results / "backend-tests.plan.json"
    summary_path = results / "backend-tests.plan-summary.md"
    restore = subprocess.run(["dotnet", "restore", str(SOLUTION)], capture_output=True, text=True)
    if restore.returncode:
        raise SplitError(f"dotnet restore failed:\n{restore.stdout[-3000:]}")
    command = ["dotnet", "run", "--project", str(TOOL), "--", "--config", str(CONFIG),
               "--plan", str(plan_path), "--summary", str(summary_path)]
    if REVIEWED_PLAN.exists():
        command += ["--previous-plan", str(REVIEWED_PLAN)]
    code = subprocess.run(command).returncode
    if code == 1:
        raise SplitError(f"Files without a target project; see {summary_path}")
    if code:
        raise SplitError(f"tools/dependency-map failed with exit code {code}")
    return plan_path


def load_plan(path):
    plan = json.loads(read(path))
    if plan.get("schemaVersion") != 1:
        raise SplitError(f"{path} has plan schema {plan.get('schemaVersion')}, expected 1")
    if plan.get("unplaced"):
        names = ", ".join(entry["path"] for entry in plan["unplaced"][:10])
        raise SplitError(f"{path} leaves {len(plan['unplaced'])} file(s) unplaced: {names}")
    projects = [TestProject(entry["name"], entry["role"], entry["projectFile"], entry["assemblyName"],
                            entry["tests"], entry["lines"]) for entry in plan["projects"]]
    moves = [Move(entry["path"], entry["target"], entry["project"]) for entry in plan["files"]]
    return plan, projects, moves, plan.get("shared", [])


def validate(config, projects, moves, files, shared):
    root = config["testsRoot"] + "/"
    names = {project.name for project in projects}
    unknown = sorted({move.project for move in moves} - names)
    if unknown:
        raise SplitError(f"The plan names unknown projects: {', '.join(unknown)}")
    roles = [project.role for project in projects]
    for role in ("guards", "support"):
        if roles.count(role) != 1:
            raise SplitError(f"The plan needs exactly one {role} project")
    planned = {move.source for move in moves} | {move.target for move in moves} | set(shared)
    for path in shared:
        if not path.startswith(root) or not Path(path).is_file() or any(
                path.startswith(f"{root}{project.name}/") for project in projects):
            raise SplitError(f"Shared source {path} must exist under {root} outside every project folder")
    sources = [path for path in files if path.startswith(root) and path.endswith(".cs")]
    missing = sorted(path for path in sources if path not in planned)
    if missing:
        raise SplitError(f"{len(missing)} tracked test file(s) are not in the plan, for example {missing[0]}")
    untracked = git("ls-files", "--others", "--exclude-standard", "--", config["testsRoot"]).split()
    untracked = [path for path in untracked if path.endswith(".cs")]
    if untracked:
        raise SplitError(f"Untracked test sources would not move: {', '.join(untracked[:5])}")
    targets = {}
    for move in moves:
        if not move.target.startswith(f"{root}{move.project}/"):
            raise SplitError(f"{move.source} targets {move.target}, outside project {move.project}")
        if move.target in targets:
            raise SplitError(f"{move.source} and {targets[move.target]} both move to {move.target}")
        targets[move.target] = move.source
        source, target = Path(move.source), Path(move.target)
        if not source.is_file() and not target.is_file():
            raise SplitError(f"{move.source} does not exist")
        if move.source != move.target and source.is_file() and target.exists():
            raise SplitError(f"{move.target} already exists")


# ---------------------------------------------------------------- MSBuild files

def attribute_value(value):
    return value.replace("&", "&amp;").replace("<", "&lt;").replace('"', "&quot;")


def text_value(value):
    return value.replace("&", "&amp;").replace("<", "&lt;")


def node_xml(node, indent):
    if node.tag is ET.Comment:
        return f"{indent}<!--{node.text}-->"
    attributes = "".join(f' {name}="{attribute_value(value)}"' for name, value in node.attrib.items())
    children = list(node)
    text = (node.text or "").strip()
    if not children and not text:
        return f"{indent}<{node.tag}{attributes} />"
    if not children:
        return f"{indent}<{node.tag}{attributes}>{text_value(text)}</{node.tag}>"
    inner = "\n".join(node_xml(child, indent + "  ") for child in children)
    return f"{indent}<{node.tag}{attributes}>\n{inner}\n{indent}</{node.tag}>"


def wildcard_base(pattern):
    """The directory part of an include pattern before its first wildcard segment."""
    parts = re.split(r"[\\/]", pattern)
    base = []
    for part in parts[:-1]:
        if "*" in part or "?" in part:
            break
        base.append(part)
    return "\\".join(base) + "\\" if base else ""


def shared_items(project_xml):
    """Item groups of the old test project, rewritten to work from backend.Tests/."""
    parser = ET.XMLParser(target=ET.TreeBuilder(insert_comments=True))
    root = ET.fromstring(project_xml, parser=parser)
    if root.tag != "Project" or root.attrib.get("Sdk") != "Microsoft.NET.Sdk":
        raise SplitError(f"{OLD_PROJECT} is not a plain Microsoft.NET.Sdk project")
    properties, groups = [], []
    for node in root:
        if node.tag is ET.Comment:
            groups.append(node_xml(node, "  "))
        elif node.tag == "PropertyGroup" and not node.attrib:
            for child in node:
                if child.tag is not ET.Comment and (child.attrib or len(child)):
                    raise SplitError(f"{OLD_PROJECT}: property {child.tag} has attributes or children")
                properties.append(node_xml(child, "    "))
        elif node.tag == "ItemGroup" and not node.attrib:
            items = []
            for item in node:
                if item.tag is ET.Comment or item.tag in ("PackageReference", "Using"):
                    items.append(item)
                elif item.tag == "ProjectReference":
                    item.attrib["Include"] = "$(MSBuildThisFileDirectory)" + item.attrib["Include"]
                    items.append(item)
                elif item.tag == "None" and "$" not in item.attrib.get("Include", "$"):
                    for pattern in item.attrib["Include"].split(";"):
                        copy = ET.Element("None", {"Include": "$(MSBuildThisFileDirectory)" + pattern,
                                                   "LinkBase": wildcard_base(pattern)})
                        copy.attrib.update({name: value for name, value in item.attrib.items() if name != "Include"})
                        items.append(copy)
                else:
                    raise SplitError(f"{OLD_PROJECT}: item {item.tag} has no rule; extend {Path(__file__).name}")
            group = "\n".join(node_xml(item, "    ") for item in items)
            groups.append(f"  <ItemGroup>\n{group}\n  </ItemGroup>")
        else:
            raise SplitError(f"{OLD_PROJECT}: element {node.tag} has no rule; extend {Path(__file__).name}")
    return properties, groups


ORDERER = re.compile(r'\[assembly:\s*TestCaseOrderer\(\s*"(?P<type>[^"]+)"\s*,\s*"(?P<assembly>[^"]+)"\s*\)\]\s*\r?\n')
ASSEMBLY_ATTRIBUTE = re.compile(r"^\s*\[assembly:", re.MULTILINE)


def render_props(project_xml, orderer_type, support, guards, shared=(), tests_root="backend.Tests"):
    properties, groups = shared_items(project_xml)
    sources = "\n".join(
        f'    <Compile Include="$(MSBuildThisFileDirectory){inner}" Link="{inner}" />'
        for inner in (path[len(tests_root) + 1:].replace("/", "\\") for path in shared))
    if sources:
        sources = ("    <!-- Every project compiles these sources: module initializers run once per\n"
                   "         assembly (backend.Tests/Module/BackendTestModule.cs). -->\n" + sources)
    attributes = ""
    if orderer_type:
        attributes = (
            "    <!-- Every test assembly orders its tests with this orderer; it lives in the\n"
            "         support project, which every backend test project references. -->\n"
            '    <AssemblyAttribute Include="Xunit.TestCaseOrdererAttribute">\n'
            f"      <_Parameter1>{orderer_type}</_Parameter1>\n"
            f"      <_Parameter2>{support.assembly}</_Parameter2>\n"
            "    </AssemblyAttribute>")
    text = read(PROPS_TEMPLATE)
    for name, value in (("@PROPERTIES@", "\n".join(properties)), ("@ITEMS@", "\n\n".join(groups)),
                        ("@SHARED_SOURCES@", sources),
                        ("@ASSEMBLY_ATTRIBUTES@", attributes), ("@GUARDS_ASSEMBLY@", guards.assembly)):
        if name not in text:
            raise SplitError(f"{PROPS_TEMPLATE} has no {name} placeholder")
        # An empty placeholder takes its line with it.
        text = text.replace(name, value) if value else text.replace(name + "\n", "")
    return text


DESCRIPTIONS = {
    "area": "Backend tests of the {name} area",
    "fallback": "Backend tests without one main area: the shared kernel, the host,\n       contracts, and files whose references spread over several areas",
    "guards": "Architecture and guard tests of the backend. They may read the tests\n       and helpers of every other backend test project, so this project\n       references them all",
    "support": "Test helpers and fixtures that several backend test projects use;\n       every other backend test project references this one",
}


def relative_project(project, other):
    return "..\\" + str(PurePosixPath(other.file).relative_to(PurePosixPath(project.file).parent.parent)).replace("/", "\\")


def render_csproj(project, projects):
    support = next(other for other in projects if other.role == "support")
    lines = ['<Project Sdk="Microsoft.NET.Sdk">', "",
             f"  <!-- {DESCRIPTIONS[project.role].format(name=project.name)} (AGT-4750).",
             "       Packages, production references and settings come from",
             "       ../Directory.Build.props. -->"]
    if project.role == "support":
        lines += ["  <ItemGroup>"]
        lines += [f'    <InternalsVisibleTo Include="{other.assembly}" />' for other in projects if other is not project]
        lines += ["  </ItemGroup>"]
    else:
        references = [support] + ([other for other in projects if other.role not in ("support", "guards")]
                                  if project.role == "guards" else [])
        lines += ["  <ItemGroup>"]
        lines += [f'    <ProjectReference Include="{relative_project(project, other)}" />' for other in references]
        lines += ["  </ItemGroup>"]
    return "\n".join(lines + ["", "</Project>", ""])


def render_solution_filter(projects):
    """All backend test projects: `dotnet test` on it runs them in parallel."""
    return json.dumps({"solution": {
        "path": "../agent-taskboard.sln",
        "projects": [project.file.replace("/", "\\") for project in projects],
    }}, indent=2) + "\n"


# ---------------------------------------------------------------- test commands

FILTER = re.compile(r'--filter(?:\s+|=)(?:"(?P<quoted>[^"]*)"|(?P<bare>\S+))')
CLASS_DECLARATION = re.compile(
    r"^[ \t]*(?:(?:public|internal|private|protected|sealed|static|abstract|partial|file|readonly|unsafe)\s+)*"
    r"(?:class|record|struct)\s+([A-Za-z_][A-Za-z0-9_]*)", re.MULTILINE)


def class_index(moves, projects):
    """Simple type name to the test projects that declare it."""
    index = {}
    for move in moves:
        path = move.source if Path(move.source).is_file() else move.target
        for name in CLASS_DECLARATION.findall(read(path)):
            index.setdefault(name, set()).add(move.project)
    return index


def top_level_split(expression, separator):
    parts, depth, start = [], 0, 0
    for i, char in enumerate(expression):
        depth += char == "("
        depth -= char == ")"
        if char == separator and depth == 0:
            parts.append(expression[start:i])
            start = i + 1
    parts.append(expression[start:])
    return parts


def strip_parentheses(part):
    """The expression without parentheses that enclose all of it."""
    part = part.strip()
    while part.startswith("(") and part.endswith(")"):
        depth = 0
        for i, char in enumerate(part):
            depth += (char == "(") - (char == ")")
            if depth == 0 and i < len(part) - 1:
                return part
        part = part[1:-1].strip()
    return part


def term_project(term, classes, guards):
    if term in GUARD_TERMS:
        return guards.name
    match = re.fullmatch(r"FullyQualifiedName~([\w.+]+)", term)
    if not match:
        return None
    # The class is the last segment that names a test type: Ns.Class, Class.Method, Outer+Inner.
    owners = set()
    for segment in reversed(match.group(1).replace("+", ".").split(".")):
        if segment in classes:
            owners = classes[segment]
            break
    if len(owners) != 1:
        raise SplitError(f"Filter term {term} names {'no' if not owners else 'an ambiguous'} test class")
    return next(iter(owners))


def split_command(command, projects, classes):
    """The command per test project; a filter that names classes goes to their projects only."""
    guards = next(project for project in projects if project.role == "guards")
    runnable = [project for project in projects if project.tests > 0]
    match = FILTER.search(command)
    expression = match and (match.group("quoted") if match.group("quoted") is not None else match.group("bare"))
    groups = top_level_split(expression, "&") if expression else []
    selected = None
    for index, part in enumerate(groups):
        terms = [term.strip() for term in top_level_split(strip_parentheses(part), "|")]
        owners = [term_project(term, classes, guards) for term in terms]
        if any(owner is None for owner in owners):
            continue
        selected = index, terms, owners
    if selected is None:
        return [(project, command.replace(OLD_PROJECT, project.file)) for project in runnable]
    index, terms, owners = selected
    result = []
    for project in runnable:
        own = [term for term, owner in zip(terms, owners) if owner == project.name]
        if not own:
            continue
        parts = list(groups)
        parts[index] = f"({'|'.join(own)})" if len(own) > 1 or len(groups) > 1 else own[0]
        value = "&".join(part.strip() for part in parts)
        quoted = f'--filter "{value}"'
        replaced = command[:match.start()] + quoted + command[match.end():]
        result.append((project, replaced.replace(OLD_PROJECT, project.file)))
    return result


def split_budget(total, weights):
    """Integer shares of total proportional to weights, at least one each, summing to total."""
    weights = [max(weight, 1) for weight in weights]
    raw = [total * weight / sum(weights) for weight in weights]
    shares = [max(1, math.floor(value)) for value in raw]
    order = sorted(range(len(raw)), key=lambda i: raw[i] - math.floor(raw[i]), reverse=True)
    for i in order:
        if sum(shares) >= total:
            break
        shares[i] += 1
    while sum(shares) > total and max(shares) > 1:
        shares[shares.index(max(shares))] -= 1
    return shares


def suite_id(original, project):
    return original.replace("backend-", f"backend-{project.slug}-", 1) if original.startswith("backend-") \
        else f"{original}-{project.slug}"


def rewrite_project_yml(text, projects, classes, suites=None):
    """The project definition with every backend test command split per project.

    suites, when given, receives each split suite id with its (project, new id) list.
    """
    newline = newline_of(text)
    lines = text.split(newline)
    out = []
    i = 0
    section = None
    while i < len(lines):
        line = lines[i]
        if re.match(r"^\S", line):
            section = line.split(":")[0]
        if section == "commands" and OLD_PROJECT in line and re.match(r"^\s+- dotnet test ", line):
            prefix = line[:line.index("- ") + 2]
            for _, command in split_command(line[len(prefix):], projects, classes):
                out.append(prefix + command)
            i += 1
            continue
        if section in ("testSuites", "stages") and re.match(r"^  - id: ", line):
            end = i + 1
            while end < len(lines) and re.match(r"^    \S", lines[end]):
                end += 1
            block = lines[i:end]
            command_line = next((entry for entry in block if entry.startswith("    command: ")), "")
            if OLD_PROJECT not in command_line:
                out.extend(block)
                i = end
                continue
            fields = {}
            for entry in block:
                key = re.match(r"^  (?:- |  )(\w+): (.*)$", entry)
                if key:
                    fields[key.group(1)] = key.group(2)
            parts = split_command(fields["command"], projects, classes)
            if suites is not None:
                suites[fields["id"]] = [(project, fields["id"] if len(parts) == 1 else suite_id(fields["id"], project))
                                        for project, _ in parts]
            # A whole-suite split weighs projects by size; a class filter gives the
            # guards half, because the architecture and guard tests dominate it.
            whole = len(parts) == len([project for project in projects if project.tests > 0])
            weights = [project.lines if whole else (len(parts) if project.role == "guards" else 1)
                       for project, _ in parts]
            budgets = split_budget(int(fields["expectedDurationSeconds"]), weights) \
                if "expectedDurationSeconds" in fields else [None] * len(parts)
            for number, ((project, command), budget) in enumerate(zip(parts, budgets)):
                for entry in block:
                    key = re.match(r"^  (- |  )(\w+): (.*)$", entry)
                    if not key:
                        if number == 0:
                            out.append(entry)
                        continue
                    lead, name, value = key.groups()
                    if name == "id":
                        value = value if len(parts) == 1 else suite_id(value, project)
                    elif name == "command":
                        value = command
                        if "--results-directory" in value and len(parts) > 1:
                            value = re.sub(r"(--results-directory\s+)(\S+)", rf"\g<1>\g<2>/{project.slug}", value)
                    elif name == "expectedDurationSeconds" and budget is not None:
                        value = str(budget)
                    elif name == "shards" and len(parts) > 1:
                        value = "auto"
                    elif name == "measurementGroup" and len(parts) > 1:
                        value = suite_id(value, project)
                    out.append(f"  {lead}{name}: {value}")
            i = end
            continue
        out.append(line)
        i += 1
    return newline.join(out)


def rewrite_selection_suites(text, suites):
    """testSelection rows name every suite a split suite became, in its place."""
    newline = newline_of(text)
    out, section = [], None
    for line in text.split(newline):
        if re.match(r"^\S", line):
            section = line.split(":")[0]
        row = re.match(r"^(\s+suites: \[)([^\]]*)(\].*)$", line) if section == "testSelection" else None
        if row:
            names = [name.strip() for name in row.group(2).split(",")]
            names = [new for name in names for new in ([new for _, new in suites[name]] if name in suites else [name])]
            line = row.group(1) + ", ".join(names) + row.group(3)
        out.append(line)
    return newline.join(out)


CATEGORY = re.compile(r'\[\s*Trait\s*\(\s*"Category"\s*,\s*"(?P<name>\w+)"\s*\)')


def rewrite_review_base(text, suites, classes, categories):
    """Review-base checks of a split suite, one per project that holds their tests."""
    document = json.loads(text)
    checks = document["checks"] if isinstance(document, dict) else document
    result = []
    for check in checks:
        if check.get("suite") not in suites:
            result.append(check)
            continue
        for project, suite in suites[check["suite"]]:
            copy = {**check, "suite": suite}
            if check.get("category") and project.name not in categories.get(check["category"], set()):
                del copy["category"]
            for key in ("classes", "requiredClasses"):
                if key not in check:
                    continue
                own = [name for name in check[key] if term_project(f"FullyQualifiedName~{name}", classes, None) == project.name]
                if own:
                    copy[key] = own
                else:
                    del copy[key]
            if any(key in copy for key in ("category", "classes", "requiredClasses")):
                result.append(copy)
    if isinstance(document, dict):
        document["checks"] = result
    else:
        document = result
    # Keep short arrays on one line, as the file writes "paths": ["*"].
    return re.sub(r"\[\n\s*([^\[\]{}]{0,60}?)\n\s*\]",
                  lambda match: "[" + re.sub(r",\n\s*", ", ", match.group(1)) + "]",
                  json.dumps(document, indent=2)) + "\n"


# ---------------------------------------------------------------- consumers

def ensure_friend_assemblies(text, projects):
    newline = newline_of(text)
    wanted = [project.assembly for project in projects]
    old = re.compile(rf'^(?P<indent>[ \t]*)<InternalsVisibleTo Include="{re.escape(OLD_ASSEMBLY)}" />[ \t]*\r?\n',
                     re.MULTILINE)
    present = set(re.findall(r'<InternalsVisibleTo Include="([^"]+)" />', text))
    match = old.search(text)
    if match is None:
        anchor = next((re.search(rf'^([ \t]*)<InternalsVisibleTo Include="{re.escape(name)}" />[ \t]*\r?\n',
                                 text, re.MULTILINE) for name in wanted if name in present), None)
        if anchor is None:
            return text
        missing = [name for name in wanted if name not in present]
        insert = "".join(f'{anchor.group(1)}<InternalsVisibleTo Include="{name}" />{newline}' for name in missing)
        return text[:anchor.end()] + insert + text[anchor.end():]
    lines = "".join(f'{match.group("indent")}<InternalsVisibleTo Include="{name}" />{newline}'
                    for name in wanted if name not in present)
    return text[:match.start()] + lines + text[match.end():]


def path_pattern(old):
    return re.compile(rf"(?<![\w.-]){re.escape(old)}(?![\w/-])")


def is_evidence(path):
    return any(rule.search(path) for rule in EVIDENCE)


def names_sample_paths(path):
    """Tests name backend test files as sample paths in fixture repositories.

    A rewrite would change their input, so only guard sources, which name real
    files, follow the moves: Architecture folders and `*GuardTests.cs` files
    (runner.Tests mirrors the CLI invocation guard and its backend path).
    """
    return (path.endswith(".cs") and re.search(r"^[^/]*\.Tests/", path) is not None
            and "/Architecture/" not in path and not path.endswith("GuardTests.cs"))


def text_candidates(files, needles):
    """Tracked files that contain any of the needles (git grep, fixed strings)."""
    with tempfile.NamedTemporaryFile("w", delete=False) as patterns:
        patterns.write("\n".join(needles) + "\n")
    try:
        found = git("grep", "-l", "-I", "-F", "-f", patterns.name, check=False).split("\n")
    finally:
        os.unlink(patterns.name)
    tracked = set(files)
    return [path for path in found if path and path in tracked]


def planned_edits(config, projects, moves, files, classes):
    """Every content change by final path, computed before anything moves."""
    edits = {}
    moved = {move.source: move.target for move in moves if move.source != move.target}

    def current(path):
        return edits.get(path, read(path))

    # Friend assemblies of the production projects.
    for path in files:
        if path.endswith(".csproj") and not path.startswith(config["testsRoot"] + "/"):
            text = current(path)
            if f'<InternalsVisibleTo Include="{OLD_ASSEMBLY}" />' in text:
                edits[path] = ensure_friend_assemblies(text, projects)

    # A constant that names the old test assembly for an xUnit extensibility
    # attribute ([TestCaseOrderer(type, assembly)]) names the assembly its file
    # moves to; xUnit silently falls back to another orderer for a missing one.
    assemblies = {project.name: project.assembly for project in projects}
    for move in moves:
        path = move.source if Path(move.source).is_file() else move.target
        text = current(path)
        if OLD_ASSEMBLY_CONSTANT.search(text):
            edits[path] = OLD_ASSEMBLY_CONSTANT.sub(rf'\g<1>"{assemblies[move.project]}";', text)

    # A stage fixture that mirrors the live project definition's commands.
    stages ="backend.Tests/Fixtures/project-stage-resources/studio-phase-2.yml"
    if stages in files and OLD_PROJECT in current(stages):
        edits[stages] = rewrite_project_yml(current(stages), projects, classes)

    # Test commands and suites, and the review-base checks that name the suites.
    if PROJECT_YML.exists():
        text = current(str(PROJECT_YML))
        if OLD_PROJECT in text:
            suites = {}
            edits[str(PROJECT_YML)] = rewrite_project_yml(text, projects, classes, suites)
            if REVIEW_BASE.exists() and any(f'"{suite}"' in current(str(REVIEW_BASE)) for suite in suites):
                categories = {}
                for move in moves:
                    path = move.source if Path(move.source).is_file() else move.target
                    for match in CATEGORY.finditer(read(path)):
                        categories.setdefault(match.group("name"), set()).add(move.project)
                edits[str(REVIEW_BASE)] = rewrite_review_base(current(str(REVIEW_BASE)), suites, classes, categories)

    # The activation candidate of the shared affected-suite selection is the live
    # definition plus testSelection rows; it is read with the live review-base checks.
    if SELECTION_CANDIDATE in files and OLD_PROJECT in current(SELECTION_CANDIDATE):
        suites = {}
        text = rewrite_project_yml(current(SELECTION_CANDIDATE), projects, classes, suites)
        edits[SELECTION_CANDIDATE] = rewrite_selection_suites(text, suites)

    # Scripts that run every backend test, and other named consumers.
    guards = next(project for project in projects if project.role == "guards")
    for path in RUN_ALL:
        if path in files:
            text = RUN_ALL_COMMAND.sub(rf"\g<1>{SOLUTION_FILTER}", current(path)).replace(OLD_PROJECT, SOLUTION_FILTER)
            if text != current(path):
                edits[path] = text
    gate_script = "scripts/release/promotion-full-gate.sh"
    if gate_script in files and f"for shard in {OLD_PROJECT} " in current(gate_script):
        listed = " ".join(project.file for project in projects if project.tests > 0)
        edits[gate_script] = current(gate_script).replace(f"for shard in {OLD_PROJECT} ", f"for shard in {listed} \\\n    ")
    instance = "scripts/measure-instance-suite.py"
    if instance in files and "backend.Tests/bin/Debug/net10.0/OrchestratorApi.dll" in current(instance):
        edits[instance] = current(instance).replace("backend.Tests/bin/Debug/net10.0/OrchestratorApi.dll",
                                                    "backend/bin/Debug/net10.0/OrchestratorApi.dll")
    historical = "scripts/test-historical-runtime-assets.sh"
    if historical in files:
        text = current(historical)
        for source, target in moved.items():
            text = text.replace(f'"$repo/{source}"', f'"$repo/{target}"')
        edits[historical] = text

    # The fast integration guard pilot runs the guards project.
    if str(GUARD_CHECK) in files:
        text = current(str(GUARD_CHECK))
        old = f'const string Project = "{OLD_PROJECT}";'
        new = f'const string Project = "{guards.file}";'
        if text.count(old) == 1:
            edits[str(GUARD_CHECK)] = text.replace(old, new)
        elif new not in text:
            raise SplitError(f"{GUARD_CHECK} no longer declares the test project as expected")

    # Paths of moved files, and folders all of whose sources moved to one
    # project folder (backend.Tests/Architecture/ is backend.Tests/Guards/Architecture/),
    # in every living text file. Folders keep their data files, so only the
    # folder itself is rewritten, not paths below it.
    if moved:
        patterns = {source: (path_pattern(source), target) for source, target in moved.items()}
        folders = {}
        for move in moves:
            folder = str(PurePosixPath(move.source).parent)
            folders.setdefault(folder, set()).add(str(PurePosixPath(move.target).parent))
        for folder, targets in folders.items():
            if folder != config["testsRoot"] and len(targets) == 1 and next(iter(targets)) != folder:
                patterns[folder + "/"] = (re.compile(rf"(?<![\w.-]){re.escape(folder)}/(?![\w.-])"), next(iter(targets)) + "/")
        for path in text_candidates(files, list(patterns)):
            if is_evidence(path) or path == historical or names_sample_paths(path):
                continue
            text = current(path)
            changed = text
            for source, (pattern, target) in patterns.items():
                if source in changed:
                    changed = pattern.sub(target, changed)
            if changed != text:
                edits[path] = changed
    return edits


def leftover_references(files, edits, moved):
    """Living files that would still name the old project after the edits."""
    found = []
    for path in text_candidates(files, [OLD_PROJECT, f"{OLD_ASSEMBLY}.dll"]):
        if path in moved or is_evidence(path) or any(rule.search(path) for rule in OLD_NAME_ALLOWED):
            continue
        text = edits.get(path, read(path))
        if OLD_PROJECT in text or f"{OLD_ASSEMBLY}.dll" in text:
            found.append(path)
    return found


# ---------------------------------------------------------------- apply

def solution_projects():
    return {match.replace("\\", "/") for match in re.findall(r'"([^"]+\.csproj)"', read(SOLUTION))}


def dotnet(*args):
    result = subprocess.run(["dotnet", *args], capture_output=True, text=True)
    if result.returncode:
        raise SplitError(f"dotnet {' '.join(args)} failed:\n{result.stdout}{result.stderr}")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--plan", type=Path, help="apply this plan instead of running tools/dependency-map")
    # The default stays outside the checkout, so the plan files never end up in a commit.
    parser.add_argument("--results", type=Path,
                        default=Path(os.environ.get("JOB_RESULTS_DIR")
                                     or Path(tempfile.gettempdir()) / "split-backend-tests"),
                        help="where the plan, its summary and the report go")
    parser.add_argument("--check", action="store_true", help="plan and validate; change nothing")
    args = parser.parse_args(argv)
    try:
        return split(args)
    except SplitError as error:
        print(f"split-backend-tests: {error}", file=sys.stderr)
        return 1


def split(args):
    if not SOLUTION.is_file() or not CONFIG.is_file():
        raise SplitError("Run this from the repository root")
    config = load_json_with_comments(CONFIG)
    args.results.mkdir(parents=True, exist_ok=True)
    plan_path = args.plan or run_tool(args.results)
    plan, projects, moves, shared = load_plan(plan_path)
    files = tracked_files()
    validate(config, projects, moves, files, shared)
    support = next(project for project in projects if project.role == "support")
    guards = next(project for project in projects if project.role == "guards")
    classes = class_index(moves, projects)

    # Everything the split writes, computed before the first change.
    # Before the split every generated file is (re)written; on a split tree only
    # missing ones are, so a re-run keeps later edits to the projects.
    generated = {}
    old_project = Path(OLD_PROJECT)
    orderer_file, orderer_type = None, None
    for move in moves:
        path = move.source if Path(move.source).is_file() else move.target
        text = read(path)
        for attribute in ASSEMBLY_ATTRIBUTE.finditer(text):
            match = ORDERER.match(text, text.index("[", attribute.start()))
            if not match:
                raise SplitError(f"{path} declares an assembly attribute without a rule; extend {Path(__file__).name}")
            orderer_file, orderer_type = move, match.group("type")
            if move.project != support.name:
                raise SplitError(f"{path} holds the test case orderer and must be planned to {support.name}")
    props_path = Path(config["testsRoot"]) / "Directory.Build.props"
    if orderer_type is None and props_path.is_file():
        # A run that stopped after removing the attribute from its source keeps
        # the orderer in the props it already wrote.
        written = re.search(r'Include="Xunit\.TestCaseOrdererAttribute">\s*<_Parameter1>([^<]+)</_Parameter1>',
                            read(props_path))
        orderer_type = written.group(1) if written else None
    if old_project.is_file():
        generated[str(props_path)] = render_props(read(old_project), orderer_type, support, guards, shared,
                                                  config["testsRoot"])
    elif not props_path.is_file():
        raise SplitError(f"Neither {OLD_PROJECT} nor {props_path} exists")
    generated[str(Path(config["testsRoot"]) / "backend.runsettings")] = read(RUNSETTINGS_TEMPLATE)
    for project in projects:
        generated[project.file] = render_csproj(project, projects)
    generated[SOLUTION_FILTER] = render_solution_filter(projects)
    edits = planned_edits(config, projects, moves, files, classes)
    moved = {move.source: move.target for move in moves if move.source != move.target}
    leftovers = leftover_references(files, edits, moved)
    if leftovers:
        raise SplitError("These files would still name the old test project; add a rule: " + ", ".join(leftovers))

    overwrite = old_project.is_file()
    generated = {path: text for path, text in generated.items()
                 if not Path(path).is_file() or (overwrite and read(path) != text)}
    changes = len(generated)
    changes += sum(1 for path, text in edits.items() if read(path) != text) + len(moved)
    print(f"{len(moves)} planned files, {len(moved)} to move, {changes} change(s) in total; plan in {plan_path}")
    if args.check:
        return 0

    for move in moves:
        if move.source != move.target and Path(move.source).is_file():
            Path(move.target).parent.mkdir(parents=True, exist_ok=True)
            git("mv", move.source, move.target)
    for path, text in edits.items():
        write(moved.get(path, path), text)
    if orderer_file is not None:
        path = orderer_file.target
        write(path, ORDERER.sub("", read(path), count=1))
    for path, text in generated.items():
        write(path, text)
    listed = solution_projects()
    if OLD_PROJECT in listed:
        dotnet("sln", str(SOLUTION), "remove", OLD_PROJECT)
    missing = [project.file for project in projects if project.file not in listed]
    if missing:
        dotnet("sln", str(SOLUTION), "add", "--solution-folder", config["testsRoot"], *missing)
    if old_project.is_file():
        git("rm", "--quiet", OLD_PROJECT)

    # Keep the placements for the next run: the reviewed plan now names the new paths.
    for entry in plan["files"]:
        entry["path"] = entry["target"]
    write(REVIEWED_PLAN, json.dumps(plan, indent=2) + "\n")
    staged = set(generated) | {moved.get(path, path) for path in edits} | {str(SOLUTION), str(REVIEWED_PLAN)}
    if orderer_file is not None:
        staged.add(orderer_file.target)
    git("add", "--", *sorted(staged))
    report = args.results / "split-report.md"
    write(report, "\n".join(
        ["# Backend test split", "", f"Moved {len(moved)} files.", "", "| Project | Files | Lines |", "|---|---:|---:|"]
        + [f"| {project.name} | {sum(1 for move in moves if move.project == project.name)} | {project.lines:,} |"
           for project in projects]
        + ["", "Changed consumers:", ""] + [f"- `{path}`" for path in sorted(edits)] + [""]))
    print(f"Staged the split; report: {report}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
