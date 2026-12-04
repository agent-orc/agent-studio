#!/usr/bin/env bash
# Compile the pre-AGT-4483 production readers from Git and run the same fixture
# suite as the current build. Only the expected outcomes differ.
set -euo pipefail
repo=$(cd "$(dirname "$0")/.." && pwd)
revision=f2b1d3e8757e62c190c15a1eedbd812782ff2de8
verifier=
if [[ $# -gt 0 ]]; then
    verifier=$(realpath "$1")
fi
tree=$(mktemp -d)
trap 'rm -rf -- "$tree"' EXIT
git -C "$repo" archive "$revision" | tar -x -C "$tree"
cp -R "$repo/backend.Tests/Fixtures/runtime-assets" "$tree/backend.Tests/Fixtures/"
{ echo '#define HISTORICAL_ASSET_READER'; cat "$repo/backend.Tests/RuntimeAssetMatrixTests.cs"; } > "$tree/backend.Tests/RuntimeAssetMatrixTests.cs"
# Keep the historical framework, package versions and friend assembly name.
# Compile just this matrix against the historical production projects.
python3 - "$tree/backend.Tests/OrchestratorApi.Tests.csproj" <<'PYTHON'
from pathlib import Path
import sys
import xml.etree.ElementTree as ET

target = Path(sys.argv[1])
project = ET.parse(target)
root = project.getroot()
settings = root.find("PropertyGroup")
ET.SubElement(settings, "EnableDefaultCompileItems").text = "false"
for group in root.findall("ItemGroup"):
    for child in list(group):
        if child.tag == "ProjectReference" and not any(
            name in child.get("Include", "") for name in ("OrchestratorApi.csproj", "AgentStudio.TestSupport.csproj")
        ):
            group.remove(child)
        elif child.tag in ("Using", "None"):
            group.remove(child)
ET.SubElement(ET.SubElement(root, "ItemGroup"), "Compile", Include="RuntimeAssetMatrixTests.cs")
project.write(target, encoding="utf-8")
PYTHON
cd "$tree"
dotnet test backend.Tests/OrchestratorApi.Tests.csproj --filter 'FullyQualifiedName~RuntimeAssetMatrixTests' \
    -p:NuGetAudit=false -p:RunAnalyzersDuringBuild=false

if [[ -n "$verifier" ]]; then
    fixture="$tree/publication-fixture"
    mkdir -p "$fixture/.agent-studio"
    cp backend.Tests/Fixtures/runtime-assets/project.yml "$fixture/.agent-studio/project.yml"
    echo true > "$fixture/.agent-studio/prepare"
    cp backend.Tests/Fixtures/runtime-assets/review-required.json "$fixture/.agent-studio/review-base.json"
    request="$tree/publication-request.json"
    python3 - "$fixture" "$request" <<'PYTHON'
import json
import sys
with open(sys.argv[2], "w", encoding="utf-8") as request:
    json.dump({"Fixture": sys.argv[1], "Project": True, "Review": True, "Quality": False}, request)
PYTHON
    dotnet "$verifier" --runtime-asset-probe "$request" > "$tree/candidate-probe.json"
    dotnet "$verifier" --runtime-asset-assembly-probe "$request" "$tree/backend/bin/Debug/net10.0/OrchestratorApi.dll" > "$tree/historical-probe.json"
    python3 - "$tree/candidate-probe.json" "$tree/historical-probe.json" <<'PYTHON'
import json
import sys
from pathlib import Path

candidate, historical = (json.loads(Path(path).read_text()) for path in sys.argv[1:])
assert candidate["Compatible"], candidate
assert not historical["Compatible"] and "requiredClasses" in historical["Detail"], historical
print(historical["Detail"])
PYTHON
fi
