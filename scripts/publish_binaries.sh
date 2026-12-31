#!/usr/bin/env bash
set -euo pipefail

if [ "$#" -lt 3 ]; then
  echo "Usage: $0 <rid> <version> <out_dir> [--smoke-test]" >&2
  exit 1
fi

RID="$1"
VERSION="$2"
OUT_DIR="$3"
SMOKE_TEST=false
if [ "${4:-}" = "--smoke-test" ]; then
  SMOKE_TEST=true
fi

mkdir -p "$OUT_DIR"
WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

IS_WIN=false
EXT=""
case "$RID" in
  win-*)
    IS_WIN=true
    EXT=".exe"
    ;;
esac

publish_tool() {
  local name="$1"
  local csproj="$2"
  local pub_dir="$WORK_DIR/pub-$name"
  local stage_dir="$WORK_DIR/stage-$name"
  local bin_file="${name}${EXT}"

  # Bash 3.2 on macOS treats expansion of an empty array as unbound under set -u.
  local props=()
  if [ "$IS_WIN" = true ]; then props+=("-p:IncludeAllContentForSelfExtract=true"); fi
  if [ "$name" = aorg ]; then
    local solver="${AORG_STAGED_Z3:-}"
    if [ -z "$solver" ]; then
      python3 scripts/prepare_z3.py "$RID" "$WORK_DIR/solver"
      solver="$WORK_DIR/solver/z3$EXT"
    fi
    if [ "$IS_WIN" = true ]; then solver="$(cygpath -w "$solver")"; fi
    props+=("-p:BundledZ3Path=$solver")
  fi

  echo "==> Publishing ${name} (${RID}, v${VERSION})"
  dotnet publish "$csproj" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -p:Version="$VERSION" \
    ${props[@]+"${props[@]}"} \
    -o "$pub_dir" \
    --nologo \
    -v minimal

  mkdir -p "$stage_dir"
  cp "$pub_dir/$bin_file" "$stage_dir/$bin_file"

  if [ "$IS_WIN" = true ]; then
    local archive="$OUT_DIR/${name}-${RID}.zip"
    rm -f "$archive"
    local win_src win_dst
    win_src="$(cygpath -w "$stage_dir/$bin_file" 2>/dev/null || echo "$stage_dir/$bin_file")"
    win_dst="$(cygpath -w "$archive" 2>/dev/null || echo "$archive")"
    powershell.exe -NoProfile -NonInteractive -Command \
      "Compress-Archive -LiteralPath '$win_src' -DestinationPath '$win_dst' -Force"
  else
    chmod +x "$stage_dir/$bin_file"
    local archive="$OUT_DIR/${name}-${RID}.tar.gz"
    tar -C "$stage_dir" -czf "$archive" "$bin_file"
  fi

  if [ "$SMOKE_TEST" = true ]; then
    echo "==> Smoke-testing ${name} (${RID})"
    local out
    out="$("$stage_dir/$bin_file" --version)"
    echo "    $out"
    if [ "$name" = aorg ]; then
      local cache="$WORK_DIR/solver-cache"
      if [ "$IS_WIN" = true ]; then cache="$(cygpath -w "$cache")"; fi
      (
        unset AORG_SMT_SOLVER
        export AORG_SOLVER_CACHE="$cache"
        "$stage_dir/$bin_file" prove packaging/z3/smoke.aorg | grep -F 'bundled Z3'
        "$stage_dir/$bin_file" verify packaging/z3/smoke.aorg --backend z3 | grep -F '1 decision(s) proved'
        if AORG_SMT_SOLVER=none "$stage_dir/$bin_file" prove packaging/z3/smoke.aorg; then
          echo "error: solver disable override ignored" >&2
          exit 1
        fi
      )
    fi
    case "$out" in
      *"$VERSION"*) ;;
      *)
        echo "error: expected version '$VERSION' in output '$out'" >&2
        exit 1
        ;;
    esac
  fi
}

publish_tool "aorg" "src/core/AutoOrg.Cli/AutoOrg.Cli.csproj"
publish_tool "aorg-server" "src/maf/AutoOrg.Server/AutoOrg.Server.csproj"

ls -lh "$OUT_DIR"
