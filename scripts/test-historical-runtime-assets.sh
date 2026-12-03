#!/usr/bin/env bash
# Compile the pre-AGT-4483 production readers from Git and run the same fixture
# suite as the current build. Only the expected outcomes differ.
set -euo pipefail
repo=$(cd "$(dirname "$0")/.." && pwd)
revision=f2b1d3e8757e62c190c15a1eedbd812782ff2de8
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
dotnet test backend.Tests/OrchestratorApi.Tests.csproj --filter 'FullyQualifiedName~RuntimeAssetMatrixTests' -p:NuGetAudit=false
