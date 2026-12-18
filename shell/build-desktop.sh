#!/bin/bash
# WireCopy Desktop packaging (workspace-mwer).
#
# Stages the shell into a THROWAWAY build dir (the repo dir is a shared volume across
# machines — platform binaries must never persist in it), publishes the self-contained
# .NET API for this host's RID, installs the app's runtime deps there, and runs
# electron-builder. Chromium sandbox stays ON in packages: nothing here passes
# --no-sandbox (that flag is container/CI argv only). ./run terminal flow is untouched.
#
# Usage:
#   shell/build-desktop.sh              # full artifacts (AppImage/tar.gz on linux, zip on mac)
#   shell/build-desktop.sh --dir        # unpacked dir target only (fast; used by the gate)
#
# Output: artifacts + linux-unpacked/mac dirs under the staging dir; the path is printed
# and also written to shell/.last-desktop-build so gates/scripts can find it.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"

case "$(uname -s)-$(uname -m)" in
  Linux-aarch64)  RID=linux-arm64; EB_FLAGS=(--linux) ;;
  Linux-x86_64)   RID=linux-x64;   EB_FLAGS=(--linux) ;;
  Darwin-arm64)   RID=osx-arm64;   EB_FLAGS=(--mac --arm64) ;;
  Darwin-x86_64)  RID=osx-x64;     EB_FLAGS=(--mac --x64) ;;
  *) echo "build-desktop: unsupported host $(uname -s)-$(uname -m)" >&2; exit 1 ;;
esac

DIR_ONLY=0
for a in "$@"; do [ "$a" = "--dir" ] && DIR_ONLY=1; done

STAGE="$(mktemp -d /tmp/wirecopy-desktop-build-XXXXXX)"
echo "build-desktop: staging in $STAGE (RID $RID)"

echo "build-desktop: publishing self-contained WireCopy.API ($RID)..."
# Folder publish, UNTRIMMED, non-AOT: the Playwright node driver (.playwright/) is loose
# content resolved via AppContext.BaseDirectory and cannot live inside a single file.
#
# PublishReadyToRun (workspace-u1is6): MEASURED, not assumed. Twelve boots of the real
# shell against two publishes of the same tree, INTERLEAVED so neither variant got the
# warmer machine, reading the boot marks the app already emits:
#   dotnet-main -> tui-run   base 471.5ms   R2R 303.5ms   median -168ms
#   spawn-tui   -> tui-run   base 532.5ms   R2R 361.5ms   median -171ms
# Every R2R boot's tui-run (633-715ms) came in under every base boot's (804-1140ms). The
# gain is concentrated in host-started -> db-ready — EF's first-use model build, which is
# JIT-heavy — and first PAINT is unchanged (+3ms), because that happens before any of it.
# Costs ~3x the size of the app's own assemblies (Infrastructure.dll 2.1MB -> 5.9MB) in a
# folder publish that is already hundreds of MB, and nothing else: R2R code is verified
# against the runtime and falls back to JIT if it does not match.
# Re-measure with gates/probe-r2r.mjs if this ever looks doubtful; the numbers above are
# from an arm64 Linux container, and the Mac's are the ones that decide whether it stays.
"$ROOT/dotnet" publish "$ROOT/src/WireCopy.API/WireCopy.API.csproj" -c Release -r "$RID" \
  --self-contained true -p:PublishReadyToRun=true -o "$STAGE/app/stage-api" --nologo -v q

# The page driver runs on the app's own Node (driver-node.sh: Electron started as plain
# Node), so the copy of Node the driver package ships, about 116 MB, is replaced by that
# script. Filled in: the way from where it lands (resources/api/.playwright/node/<platform>/)
# to the app's executable, five folders up: the app's root on Linux, Contents/ on macOS.
APP_NAME="$(node -p "require('$HERE/package.json').name")"
PRODUCT_NAME="$(node -p "require('$HERE/package.json').build.productName")"
case "$RID" in
  osx-*) APP_FROM_DRIVER="../../../../../MacOS/$PRODUCT_NAME" ;;
  *)     APP_FROM_DRIVER="../../../../../$APP_NAME" ;;
esac
DRIVER_NODES=("$STAGE/app/stage-api/.playwright/node"/*/node)
if [ ! -f "${DRIVER_NODES[0]}" ]; then
  echo "build-desktop: the publish has no page-driver Node to replace" >&2
  exit 1
fi
for n in "${DRIVER_NODES[@]}"; do
  sed "s|^PACKAGED_APP=''\$|PACKAGED_APP='$APP_FROM_DRIVER'|" "$HERE/driver-node.sh" > "$n"
  chmod 755 "$n"
done

echo "build-desktop: staging shell sources..."
mkdir -p "$STAGE/app/fonts"
for f in main.js menu.js preload.js popup-preload.js overlay-preload.js lens-preload.js drop.js channel.js link-file.js term.html overlay.html package.json; do
  cp "$HERE/$f" "$STAGE/app/"
done
# The HTML panes are whole directories served off the loopback static server. They were
# missing from BOTH hand-maintained file lists (here and package.json build.files), so a
# packaged build shipped a launcher and link tree that 404'd — invisible because
# gate-p7-packaged only checked that the TUI boots (workspace-2dmuu).
for d in launcher linktree handle theme; do
  cp -R "$HERE/$d" "$STAGE/app/"
done
cp "$HERE"/fonts/* "$STAGE/app/fonts/"
# App icon (workspace-2o1s3): electron-builder reads build/ (buildResources) for the
# package icon, and main.js loads build/icon.png at runtime for the window icon.
mkdir -p "$STAGE/app/build/icons"
cp "$HERE"/build/icon.png "$HERE"/build/icon.icns "$STAGE/app/build/"
cp "$HERE"/build/icons/*.png "$STAGE/app/build/icons/"

echo "build-desktop: installing app runtime deps (node-pty, xterm)..."
(cd "$STAGE/app" && npm install --omit=dev --no-fund --no-audit >/dev/null)

echo "build-desktop: running electron-builder..."
EB="$HERE/deps/$(node -p 'process.platform + "-" + process.arch')/node_modules/.bin/electron-builder"
if [ ! -x "$EB" ]; then
  echo "build-desktop: electron-builder missing — run ./run once (installs shell deps), or npm i in the deps dir" >&2
  exit 1
fi
if [ "$DIR_ONLY" = "1" ]; then
  (cd "$STAGE/app" && "$EB" "${EB_FLAGS[@]}" --dir)
else
  (cd "$STAGE/app" && "$EB" "${EB_FLAGS[@]}")
fi

# The page driver has to find the app from where it landed. Run it there on its own (no
# shell to name the app, as for an unattended verb) and have it report its version.
DRIVERS_CHECKED=0
while IFS= read -r drv; do
  if ! ver="$(env -u WIRECOPY_SHELL_NODE "$drv" "$(dirname "$drv")/../../package/cli.js" --version)"; then
    echo "build-desktop: the page driver at $drv does not run" >&2
    exit 1
  fi
  echo "build-desktop: page driver runs on the app's own Node ($ver)"
  DRIVERS_CHECKED=$((DRIVERS_CHECKED + 1))
done < <(find "$STAGE/app/dist" -path '*/.playwright/node/*/node' -type f)
if [ "$DRIVERS_CHECKED" = 0 ]; then
  echo "build-desktop: no page driver found in the package" >&2
  exit 1
fi

echo "$STAGE" > "$HERE/.last-desktop-build"
echo "build-desktop: artifacts:"
du -sh "$STAGE/app/dist"/* 2>/dev/null | sed 's/^/  /'
echo "build-desktop: done — staging kept at $STAGE (throwaway /tmp dir)"
