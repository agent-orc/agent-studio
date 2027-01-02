"""Plan the local author check against the repository's solution."""

from contextlib import contextmanager
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET


SOLUTION = Path("agent-taskboard.sln")
# Folders and root documents whose changes run only the .NET guards that read them.
READ_PLACES = ("frontend", "docs", "root")
GUARD_READERS = Path("backend.Tests/Architecture/agent-check-guard-readers.json")
DOTNET_SUFFIXES = {".cs", ".csproj", ".props", ".targets", ".sln", ".slnf", ".slnx", ".razor", ".cshtml", ".resx"}
PROJECT_LINE = re.compile(r'^Project\("[^"]+"\) = "[^"]+", "([^"]+\.csproj)", "([^"]+)"', re.MULTILINE)


def git(*args):
    return subprocess.check_output(["git", *args])


def paths(output):
    return {Path(os.fsdecode(value)) for value in output.split(b"\0") if value}


@contextmanager
def artifact_registry():
    git_dir = Path(os.fsdecode(git("rev-parse", "--absolute-git-dir")).rstrip("\n"))
    registry = git_dir / "agent-check-artifacts"
    registry.mkdir(exist_ok=True)
    # Serialize untracked scans with artifact creation and rename across the checkout.
    with (registry / ".lock").open("a+b") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        yield registry


def records_for(registry, directory):
    return registry / hashlib.sha256(os.fsencode(directory)).hexdigest()


@contextmanager
def artifact_records(results):
    if not results.is_relative_to(Path.cwd()):
        yield None
        return
    with artifact_registry() as registry:
        records = records_for(registry, results)
        records.mkdir(exist_ok=True)
        yield records


def artifact_identity(info):
    return f"{info.st_dev}:{info.st_ino}"


def record_artifact(records, name, info):
    if records is not None:
        (records / name).write_text(artifact_identity(info))


def is_artifact(registry, checkout, path):
    records = records_for(registry, checkout / path.parent)
    try:
        return (records / path.name).read_text() == artifact_identity(path.lstat())
    except FileNotFoundError:
        return False


def snapshot(base):
    head = git("rev-parse", "HEAD").decode().strip()
    merge_base = git("merge-base", head, base).decode().strip()
    checkout = Path.cwd()
    with artifact_registry() as registry:
        untracked = paths(git("ls-files", "--others", "--exclude-standard", "-z"))
        untracked = {path for path in untracked if not is_artifact(registry, checkout, path)}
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


BUILD_FILES = ("Directory.Build.props", "Directory.Build.targets")
THIS_FILE = "$(MSBuildThisFileDirectory)"
PROPERTY = re.compile(r"\$\(([\w-]+)\)")
CHAINED_IMPORT = re.compile(r"GetPathOfFileAbove\('Directory\.Build\.(props|targets)'")


def build_files(project):
    """Directory.Build files from the project folder up to the checkout root.

    MSBuild imports the nearest of each name, which by convention imports the
    next one up, so counting all of them can only overinclude references.
    """
    directory = project.parent
    while True:
        yield from (directory / name for name in BUILD_FILES if (directory / name).is_file())
        if directory == directory.parent:
            return
        directory = directory.parent


def project_references(document, source, project):
    """The literal references one file declares for a project, or None when MSBuild must resolve them."""
    found = set()
    for item in document.iter("ProjectReference"):
        value = item.get("Include", "")
        base = project.parent
        if source != project and value.startswith(THIS_FILE):
            value, base = value[len(THIS_FILE):], source.parent
        if not value or re.search(r"[$@%*?;]", value):
            return None
        found.add(local_path(base, value))
    return found


def affected_projects(solution, projects, changed, owners):
    # Solution-only edges and imported or computed references require MSBuild's
    # full solution. Literal conditional references are safe to overinclude.
    # Directory.Build files may chain to the next one up and declare literal
    # references relative to themselves (the backend test projects, AGT-4750).
    if "ProjectSection(ProjectDependencies)" in solution:
        return None
    references = {}
    roots = set(owners)
    for project in projects:
        xml = ET.parse(project).getroot()
        if xml.tag != "Project" or xml.findall(".//Import") or xml.findall(".//MSBuild"):
            return None
        references[project] = set()
        for source in (project, *build_files(project)):
            document = xml if source == project else ET.parse(source).getroot()
            if source != project and (document.findall(".//MSBuild") or any(
                    not CHAINED_IMPORT.search(item.get("Project", "")) for item in document.iter("Import"))):
                return None
            # A source every project below a Directory.Build file compiles (a module
            # initializer) makes each of them a root when it changes.
            for item in document.iter("Compile") if source != project else ():
                value = item.get("Include", "")
                if not value.startswith(THIS_FILE) or re.search(r"[$@%*?;]", value[len(THIS_FILE):]):
                    return None
                if local_path(source.parent, value[len(THIS_FILE):]) in changed:
                    roots.add(project)
            dependencies = project_references(document, source, project)
            if dependencies is None or not dependencies <= projects:
                return None
            references[project] |= dependencies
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
    # Directory.Build files are read for references above; any other local
    # props/targets file can inject references into any affected project.
    if any(path.suffix in {".props", ".targets"} and path.name not in BUILD_FILES for path in inputs):
        return "solution", projects
    graph = affected_projects(solution, projects, changed, owners)
    if graph is None:
        return "solution", projects
    affected, references = graph
    selected = closure(affected | tests, references)
    return ("solution", projects) if selected == projects else ("project-graph", selected)


def changed_place(path):
    """The place of READ_PLACES that holds this path, or None for every other path."""
    if path.suffix.lower() in DOTNET_SUFFIXES:
        return None
    if len(path.parts) == 1:
        return "root" if path.suffix.lower() == ".md" else None
    return path.parts[0] if path.parts[0] in ("frontend", "docs") else None


class ProjectProperties:
    """The values that the MSBuild project files of the checkout can give a property.

    Every definition in any file counts as a candidate. A property is known only
    where the file or a Directory.Build file above it sets it without a condition.
    Everything else, such as an environment variable or a property function,
    raises a ValueError, and the caller must treat the project as affected.
    """

    def __init__(self, documents):
        self.projects = [source for source in documents if source.suffix == ".csproj"]
        self.values = {}
        self.defined = {}
        for source, document in documents.items():
            names = self.defined[source] = set()
            for group in document.iter("PropertyGroup"):
                for element in group:
                    self.values.setdefault(element.tag.lower(), []).append((source, element.text or ""))
            for group in document.findall("PropertyGroup"):
                if "Condition" not in group.attrib:
                    names.update(element.tag.lower() for element in group if "Condition" not in element.attrib)
            # A task computes this value while the build runs.
            for element in document.iter("Output"):
                self.values.setdefault(element.get("PropertyName", "").lower(), []).append((source, None))

    def directories(self, source):
        """The folders a project directory can stand for: an imported file serves any project."""
        owners = [source] if source.suffix == ".csproj" else self.projects
        return {Path.cwd() / owner.parent for owner in owners}

    def definitions(self, name, source):
        if name == "msbuildthisfiledirectory":
            return [(source, f"{Path.cwd() / source.parent}/")]
        if name == "msbuildprojectdirectory":
            return [(source, str(directory)) for directory in self.directories(source)]
        found = self.values.get(name, [])
        if name == "configuration":
            # The author check never passes another configuration.
            return [(source, "Debug"), *found]
        known = any(name in self.defined.get(file, ()) for file in (source, *build_files(source)))
        return found if known else []

    def expand(self, value, source, pending=()):
        """Every text the value can stand for in this file."""
        match = PROPERTY.search(value)
        if match is None:
            if "$(" in value:
                raise ValueError(value)
            return {value}
        name = match.group(1).lower()
        definitions = self.definitions(name, source)
        if name in pending or not definitions or any(text is None for _, text in definitions):
            raise ValueError(match.group())
        return {
            text
            for file, definition in definitions
            for replacement in self.expand(definition.strip(), file, (*pending, name))
            for text in self.expand(value[:match.start()] + replacement + value[match.end():], source, pending)
        }


def input_pattern(directory, value):
    """A regular expression for the absolute paths that one MSBuild path without properties names.

    Item metadata can hold anything, so it matches like a wildcard. That can
    only overinclude project inputs.
    """
    value = re.sub(r"%\([^()]*\)", "**", value.strip().replace("\\", "/"))
    # An item list names no path here; the declaration of its items is checked itself.
    if not value or value.startswith("@("):
        return None
    parts = re.split(r"(\*\*/?|\*|\?)", os.path.normpath(directory / value))
    wildcards = {"**/": "(?:.*/)?", "**": ".*", "*": "[^/]*", "?": "[^/]"}
    return re.compile("".join(wildcards.get(part, re.escape(part)) for part in parts) + "$", re.IGNORECASE)


def project_inputs(changed, inputs):
    """The changed paths that a .NET project file names as an input of any kind.

    The second value names the first input path that cannot be resolved. Its
    project can take any changed path, so the caller must count it as affected.
    """
    found = set()
    unresolved = None
    documents = {source: ET.parse(source).getroot() for source in sorted(inputs)
                 if source.suffix in {".csproj", ".props", ".targets"} and source.is_file()}
    properties = ProjectProperties(documents)
    absolute = {path: str(Path.cwd() / path) for path in changed}
    for source, document in documents.items():
        # MSBuild resolves an item of an imported file from the project, and an import from the file.
        directories = properties.directories(source) | {Path.cwd() / source.parent}
        for element in document.iter():
            # Commands such as Exec and property values name their files as plain text.
            for value in (*element.attrib.values(), element.text or ""):
                text = value.replace("\\", "/")
                found.update(path for path in changed if str(path) in text)
            for name in ("Include", "Update", "SourceFiles", "Inputs", "Project"):
                value = element.get(name, "")
                if CHAINED_IMPORT.search(value):
                    continue
                try:
                    expanded = properties.expand(value, source)
                except ValueError as error:
                    unresolved = unresolved or f"{source} names an input through {error}, which cannot be resolved"
                    continue
                for part in {part for text in expanded for part in text.split(";")}:
                    for directory in directories:
                        pattern = input_pattern(directory, part)
                        if pattern is not None:
                            found.update(path for path in changed if pattern.match(absolute[path]))
    return found, unresolved


def read_scope(changed, inputs, full, recovery):
    """The changed places when only their guards must run, and why the full checks run otherwise."""
    if full:
        return None, "--full was given"
    if recovery:
        return None, "the build outputs of an interrupted check must be replaced"
    if not changed:
        return None, "no changed path was found"
    places = {path: changed_place(path) for path in changed}
    other = sorted(path for path, place in places.items() if place is None)
    if other:
        return None, f"{other[0]} is not a frontend file, a document or Markdown in the repository root"
    taken, unresolved = project_inputs(changed, inputs)
    if taken:
        return None, f"a .NET project takes {min(taken)} as an input"
    if unresolved:
        return None, unresolved
    return [place for place in READ_PLACES if place in places.values()], None


def recorded_guards(places):
    """Test folder to the recorded guard classes that read one of these places."""
    record = json.loads(GUARD_READERS.read_text(encoding="utf-8"))
    guards = {}
    for key in (*places, "undetermined"):
        for folder, classes in record[key].items():
            guards.setdefault(folder, set()).update(classes)
    return {folder: sorted(classes) for folder, classes in sorted(guards.items()) if classes}


def tests_scope(solution, projects, tests):
    """The test projects and everything they reference, for a change outside all .NET inputs."""
    if not tests:
        return "none", set()
    if "ProjectSection(ProjectDependencies)" in solution:
        return "solution", projects
    references = {}
    for project in projects:
        references[project] = set()
        sources = [project, *build_files(project)]
        for source in sources:
            document = ET.parse(source).getroot()
            if document.tag != "Project" or document.findall(".//MSBuild"):
                return "solution", projects
            for item in document.iter("Import"):
                value = item.get("Project", "")
                if CHAINED_IMPORT.search(value):
                    continue
                if not value.startswith(THIS_FILE) or re.search(r"[$@%*?;]", value[len(THIS_FILE):]):
                    return "solution", projects
                imported = local_path(source.parent, value[len(THIS_FILE):])
                if imported not in sources:
                    sources.append(imported)
            dependencies = project_references(document, source, project)
            if dependencies is None:
                return "solution", projects
            # MSBuild itself builds a referenced project that the solution does not list.
            references[project] |= dependencies & projects
    selected = closure(tests, references)
    return ("solution", projects) if selected == projects else ("project-graph", selected)


def write_filter(directory, root, projects):
    target = directory / "author.slnf"
    target.write_text(json.dumps({"solution": {
        "path": str(root / SOLUTION),
        "projects": [str(project).replace("/", "\\") for project in sorted(projects)],
    }}))
    return target
