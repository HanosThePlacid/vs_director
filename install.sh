#!/usr/bin/env bash
# Builds VS Director Fork and installs the new zip into the game's Mods folder.
# Older vsdirectorfork_*.zip files in Mods are moved to mods_removed_from_Mods
# (never deleted), so a rollback is a file move.
#
# Usage (WSL):
#   ./install.sh                 test, build, install the version in modinfo.json
#   ./install.sh --bump          raise 1.0.4-pre.N to pre.N+1 first, then the same
#   ./install.sh --skip-tests    skip the core tests
#   ./install.sh --no-install    build only
#   ./install.sh --force         install even while the game is running
#
# Paths can be overridden with environment variables:
#   VS_PATH       game install to build against  (default: Optimum)
#   VSIMGUI_PATH  extracted vsimgui_1.2.7 zip
#   VS_DATA       VintagestoryData folder (holds Mods)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VS_PATH="${VS_PATH:-/mnt/c/Users/John/AppData/Local/Programs/Optimum}"
VSIMGUI_PATH="${VSIMGUI_PATH:-/mnt/e/GitHub/VintageStory/vsimgui_1.2.7}"
VS_DATA="${VS_DATA:-/mnt/e/VintagestoryData}"
WIN_DOTNET="/mnt/c/Program Files/dotnet/dotnet.exe"
export PATH="$HOME/.dotnet:$PATH"

bump=0 tests=1 install=1 force=0
for arg in "$@"; do
  case "$arg" in
    --bump) bump=1 ;;
    --skip-tests) tests=0 ;;
    --no-install) install=0 ;;
    --force) force=1 ;;
    -h|--help) sed -n '2,18p' "$0"; exit 0 ;;
    *) echo "unknown option: $arg" >&2; exit 2 ;;
  esac
done

version() { python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$ROOT/modinfo.json"; }

game_running() {
  [ -x /mnt/c/Windows/System32/tasklist.exe ] || return 1
  /mnt/c/Windows/System32/tasklist.exe 2>/dev/null | grep -qiE '^(optimum|vintagestory)[^ ]*\.exe'
}

if [ "$install" = 1 ] && [ "$force" = 0 ] && game_running; then
  echo "Vintage Story is running. Close it first (or pass --force)." >&2
  exit 1
fi

old="$(version)"
if [ "$bump" = 1 ]; then
  if [[ "$old" =~ ^(.*-pre\.)([0-9]+)$ ]]; then
    new="${BASH_REMATCH[1]}$((BASH_REMATCH[2] + 1))"
  else
    echo "cannot bump version '$old' (expected ...-pre.N)" >&2
    exit 1
  fi
  sed -i "s/${old//./\\.}/$new/g" "$ROOT/modinfo.json" "$ROOT/VSDirector.csproj"
  echo "version $old -> $new"
fi
ver="$(version)"
if ! grep -q "$ver" "$ROOT/VSDirector.csproj"; then
  echo "modinfo.json says $ver but VSDirector.csproj does not; fix the versions first." >&2
  exit 1
fi

if [ "$tests" = 1 ]; then
  echo "== core tests"
  if [ -x "$WIN_DOTNET" ]; then
    # Some tests use Windows paths, so they run on Windows dotnet.
    log="$(mktemp)"
    "$WIN_DOTNET" run --project "$(wslpath -w "$ROOT/tests/VSDirector.CoreTests/VSDirector.CoreTests.csproj")" -c Release \
      "-p:VintageStoryPath=$(wslpath -w "$VS_PATH")" "-p:VSImGuiPath=$(wslpath -w "$VSIMGUI_PATH")" >"$log" 2>&1 \
      && status=0 || status=$?
    grep -E '^FAIL| error ' "$log" || true
    grep -E '^[0-9]+/[0-9]+ smoke tests passed' "$log" || true
    if [ "$status" != 0 ]; then
      tail -n 30 "$log" >&2
      rm -f "$log"
      echo "core tests failed" >&2
      exit 1
    fi
    rm -f "$log"
  else
    dotnet run --project "$ROOT/tests/VSDirector.CoreTests/VSDirector.CoreTests.csproj" -c Release \
      "-p:VintageStoryPath=$VS_PATH" "-p:VSImGuiPath=$VSIMGUI_PATH"
  fi
fi

echo "== build $ver"
dotnet build "$ROOT/VSDirector.csproj" -c Release \
  "-p:VintageStoryPath=$VS_PATH" "-p:VSImGuiPath=$VSIMGUI_PATH" -p:ModDeploymentDirectory= \
  | grep -E ' error |warning CS|Build succeeded|Build FAILED' | sort -u
zip="$ROOT/artifacts/vsdirectorfork_${ver}.zip"
[ -f "$zip" ] || { echo "build produced no $zip" >&2; exit 1; }

if [ "$install" = 0 ]; then
  echo "built $zip (not installed)"
  exit 0
fi

echo "== install"
mods="$VS_DATA/Mods"
removed="$VS_DATA/mods_removed_from_Mods"
mkdir -p "$removed"
shopt -s nullglob
for previous in "$mods"/vsdirectorfork_*.zip; do
  name="$(basename "$previous")"
  [ "$name" = "$(basename "$zip")" ] && continue
  target="$removed/$name"
  [ -e "$target" ] && target="$removed/${name%.zip}-$(date +%Y%m%d-%H%M%S).zip"
  mv "$previous" "$target"
  echo "moved $name -> $(basename "$removed")/"
done
cp "$zip" "$mods/"
echo "installed $(basename "$zip") ($(md5sum "$zip" | cut -c1-8))"

settings="$VS_DATA/clientsettings.json"
if [ -f "$settings" ] && grep -q "\"vsdirectorfork@$ver\"" "$settings"; then
  echo "note: vsdirectorfork@$ver is on the disabled list in clientsettings.json; enable it in the mod manager."
fi
