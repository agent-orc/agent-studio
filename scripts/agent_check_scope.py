"""Plan the local author check against the repository's solution."""

import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET


SOLUTION = Path("agent-taskboard.sln")
PROJECT_LINE = re.compile(r'^Project\("[^"]+"\) = "[^"]+", "([^"]+\.csproj)", "([^"]+)"', re.MULTILINE)


def git(*args):
    return subprocess.check_output(["git", *args])


def paths(output):
    return {Path(os.fsdecode(value)) for value in output.split(b"\0") if value}


def snapshot(base, results):
    head = git("rev-parse", "HEAD").decode().strip()
    merge_base = git("merge-base", head, base).decode().strip()
    untracked = paths(git("ls-files", "--others", "--exclude-standard", "-z"))
    if results.is_relative_to(Path.cwd()):
        output = results.relative_to(Path.cwd())
        # Keep tracked files and unrelated untracked inputs even when the
        # caller puts wrapper output inside a source directory.
        untracked = {path for path in untracked if not (
            path.parent == output
            and any(path.match(pattern) for pattern in ("verify-*.log", "verify-*.json", ".verify-*.tmp"))
        )}
    changed = paths(git("diff", "--name-only", "--no-renames", "-z", merge_base, "--")) | untracked
    inputs = paths(git("ls-files", "--cached", "-z")) | untracked
    digest = hashlib.sha256(f"{head}\n{merge_base}\n".encode())
    for path in sorted(inputs | changed):
        digest.update(os.fsencode(path) + b"\0")
        try:
            info = path.lstat()
        except FileNotFoundError:
            digest.update(b"missing\n")
            continue
        # ctime also detects an edit that restores both content and mtime.
        digest.update(f"{info.st_ino}:{info.st_mode}:{info.st_size}:{info.st_ctime_ns}\n".encode())
    return head, merge_base, digest.hexdigest(), changed, inputs


def solution_projects(solution):
    return {Path(path.replace("\\", "/")) for path, _ in PROJECT_LINE.findall(solution)}


def default_test_build(solution, project):
    entries = {line.strip() for line in solution.splitlines()}
    for path, identifier in PROJECT_LINE.findall(solution):
        if Path(path.replace("\\", "/")) == project:
            config = f"{identifier}.Debug|Any CPU"
            return all(f"{config}.{setting} = Debug|Any CPU" in entries for setting in ("ActiveCfg", "Build.0"))
    return False


def source_owners(changed, projects):
    owners = set()
    for path in changed:
        matches = {project for project in projects if project.parent in path.parents}
        if path.suffix != ".cs" or len(matches) != 1:
            return None
        owners.update(matches)
    return owners


def local_path(directory, value):
    return Path(os.path.normpath(directory / value.replace("\\", "/")))


def affected_projects(solution, projects, changed, owners):
    # Solution-only edges and imported or computed references require MSBuild's
    # full solution. Literal conditional references are safe to overinclude.
    if "ProjectSection(ProjectDependencies)" in solution:
        return None
    references = {}
    roots = set(owners)
    for project in projects:
        xml = ET.parse(project).getroot()
        if xml.tag != "Project" or xml.findall(".//Import") or xml.findall(".//MSBuild"):
            return None
        references[project] = set()
        for item in xml.iter("ProjectReference"):
            value = item.get("Include", "")
            if not value or re.search(r"[$@%*?;]", value):
                return None
            dependency = local_path(project.parent, value)
            if dependency not in projects:
                return None
            references[project].add(dependency)
        for item in xml.iter("Compile"):
            value = item.get("Include")
            if value:
                if re.search(r"[$@%*?;]", value):
                    return None
                if local_path(project.parent, value) in changed:
                    roots.add(project)
    return closure(roots, {
        project: {consumer for consumer in projects if project in references[consumer]}
        for project in projects
    }), references


def closure(roots, edges):
    selected = set(roots)
    pending = list(roots)
    while pending:
        for project in edges[pending.pop()] - selected:
            selected.add(project)
            pending.append(project)
    return selected


def build_scope(solution, projects, changed, inputs, tests, full):
    owners = source_owners(changed, {path for path in inputs if path.suffix == ".csproj"})
    if full or not changed or owners is None or not owners <= projects:
        return "solution", projects
    # Repository-wide imports currently contain only version and warning policy.
    # A local props/targets file can inject references into any affected project.
    if any(path.suffix in {".props", ".targets"} and path not in {
        Path("Directory.Build.props"), Path("Directory.Build.targets"),
    } for path in inputs):
        return "solution", projects
    graph = affected_projects(solution, projects, changed, owners)
    if graph is None:
        return "solution", projects
    affected, references = graph
    selected = closure(affected | tests, references)
    return ("solution", projects) if selected == projects else ("project-graph", selected)


def write_filter(directory, root, projects):
    target = directory / "author.slnf"
    target.write_text(json.dumps({"solution": {
        "path": str(root / SOLUTION),
        "projects": [str(project).replace("/", "\\") for project in sorted(projects)],
    }}))
    return target
