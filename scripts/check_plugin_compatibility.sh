#!/usr/bin/env bash
# Run after the Release build. Build previous providers exclusively from their original source.
set -euo pipefail
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
server="${1:-$PWD/src/maf/AutoOrg.Server/bin/Release/net10.0/aorg-server.dll}"
old="$work/old"
base="$work/base"
mkdir "$old" "$base"
# v0.1.0-preview.14 predates the typed SDK, which first shipped in #448.
git archive 033ee02975a70b8ee396f7a1eb6ca22dcbaa0ab9 src/core src/maf src/Directory.Build.props \
    examples/MemoryPlugin scripts/package_server_plugin.py README.md assets/icons | tar -x -C "$old"
git archive 7487731538281c868b1982c06b322708148b06c8 src/core src/maf src/Directory.Build.props \
    README.md assets/icons | tar -x -C "$base"
(
    cd "$old"
    python3 scripts/package_server_plugin.py examples/MemoryPlugin/MemoryPlugin.csproj \
        --id previous-board --version 1.0.0 --entry-type Example.BoardPlugin --export memory:board_kv
    python3 scripts/package_server_plugin.py src/maf/AutoOrg.Persistence.S3/AutoOrg.Persistence.S3.csproj \
        --id previous-s3 --version 1.0.0 --entry-type AutoOrg.Persistence.S3.Plugin --export file:s3
)
for archive in "$old"/dist-release/*.zip; do
    dotnet "$server" plugin install "$archive" --sha256 "$(sha256sum "$archive" | cut -d' ' -f1)" --plugin-dir "$work/plugins"
done
dotnet "$server" plugin verify --all --plugin-dir "$work/plugins" | tee "$work/exports"
grep -Fx 'Verified memory:board_kv (previous-board)' "$work/exports"
grep -Fx 'Verified file:s3 (previous-s3)' "$work/exports"

# SDK package validation compares the full shared public surface, including runtime domain types.
for project in core/AutoOrg.Plugin.Sdk core/AutoOrg.Core core/AutoOrg.Runtime maf/AutoOrg.Runtime.Maf maf/AutoOrg.Plugin.Abstractions; do
    dir="$work/baseline/$project"
    dotnet pack "$base/src/$project" -c Release -o "$dir"
    baseline=("$dir"/*.nupkg)
    dotnet pack "src/$project" -c Release --no-build -o "$work/current" -p:EnablePackageValidation=true \
        -p:PackageValidationBaselinePath="${baseline[0]}" -p:_ApiCompatValidatePackageSemaphoreFile="$dir/checked"
done
