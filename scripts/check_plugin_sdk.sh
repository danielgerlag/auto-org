#!/usr/bin/env bash
# Consume the NuGet artifacts as an external developer would, without falling back to published copies.
set -euo pipefail
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
feed="${1:-$PWD/dist-nuget}"
server="${2:-$PWD/src/maf/AutoOrg.Server/bin/Release/net10.0/aorg-server.dll}"
version=$(dotnet msbuild src/core/AutoOrg.Runtime -getProperty:Version -nologo)
export DOTNET_CLI_HOME="$work" NUGET_PACKAGES="$work/packages"
cat > "$work/NuGet.Config" <<CONFIG
<configuration><packageSources><clear/><add key="local" value="$feed"/></packageSources></configuration>
CONFIG
dotnet new install "$feed"/AutoOrg.Plugin.Templates.*.nupkg
dotnet new autoorg-plugin -n Board --runtime-version "$version" -o "$work/Board"
dotnet run --project "$work/Board/Conformance" -c Release
python3 scripts/package_server_plugin.py "$work/Board/Board.csproj" --output "$work" \
    --id board --entry-type Board.Plugin --version 1.0.0 --export memory:sample_kv
archive="$work/aorg-plugin-board-1.0.0.zip"
dotnet "$server" plugin install "$archive" --sha256 "$(sha256sum "$archive" | cut -d' ' -f1)" --plugin-dir "$work/installed"
dotnet "$server" plugin verify --all --plugin-dir "$work/installed" | grep -Fx 'Verified memory:sample_kv (board)'
