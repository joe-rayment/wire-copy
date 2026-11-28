#!/bin/bash
# Makes the Wire Copy droplet: an icon that takes dropped documents (workspace-80vp3).
#
#   scripts/make-droplet.sh [output directory]      default: shell/deps/<platform>-<arch>
#
# `./run` launches Electron's own app bundle, and that bundle does not declare that it
# opens documents — so the icon it shows in the Dock refuses a dropped file. (The packaged
# WireCopy.app does declare it and takes drops on its own icon.) The droplet is the icon
# for the `./run` way of working: drop a PDF, Word or PowerPoint file on it and it runs
# `./run <file>…`, which starts the app or hands the file to the app already running.
# The file is read where it lies and held in memory only; nothing about it is written
# here: no copy, no log line, no list of recent files.
#
#   macOS  "Wire Copy.app"      an AppleScript droplet — keep it in the Dock
#   Linux  "Wire Copy.desktop"  a launcher that takes files — put it on the desktop or dock
#
# GUI launchers start with a bare PATH (no Homebrew, no nvm), and ./run needs node: the
# PATH of the shell that ran this script is baked into the droplet.
set -e
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
case "$(uname -s)" in Darwin) plat=darwin ;; *) plat=linux ;; esac
case "$(uname -m)" in arm64|aarch64) arch=arm64 ;; *) arch=x64 ;; esac
OUT="${1:-$ROOT/shell/deps/$plat-$arch}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

if [ "$plat" = darwin ]; then
    app="$OUT/Wire Copy.app"
    command -v osacompile >/dev/null 2>&1 || { echo "wirecopy: cannot make the droplet — osacompile is missing (it ships with macOS)" >&2; exit 1; }
    # AppleScript string literals: backslash and double quote are the only escapes.
    as_string() { printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'; }
    script="$(mktemp -t wirecopy-droplet).applescript"
    cat > "$script" <<APPLESCRIPT
-- Wire Copy droplet (made by scripts/make-droplet.sh). Runs ./run with the dropped files.
property launchLine : "PATH=" & quoted form of "$(as_string "$PATH")" & " /bin/bash " & quoted form of "$(as_string "$ROOT/run")"

on run
	do shell script launchLine & " >/dev/null 2>&1 &"
end run

on open theFiles
	set fileArgs to ""
	repeat with oneFile in theFiles
		set fileArgs to fileArgs & " " & quoted form of (POSIX path of oneFile)
	end repeat
	do shell script launchLine & fileArgs & " >/dev/null 2>&1 &"
end open
APPLESCRIPT
    rm -rf "$app"
    osacompile -o "$app" "$script"
    rm -f "$script"
    # The app's own icon instead of the generic script icon (a droplet's icon file is droplet.icns).
    if [ -f "$ROOT/shell/build/icon.icns" ]; then
        for icon in "$app/Contents/Resources/droplet.icns" "$app/Contents/Resources/applet.icns"; do
            [ -f "$icon" ] && cp "$ROOT/shell/build/icon.icns" "$icon"
        done
        touch "$app"
    fi
    echo "$app"
else
    desktop="$OUT/Wire Copy.desktop"
    # Desktop Entry spec, Exec key: arguments in double quotes, with \ " \` $ escaped.
    exec_quote() { printf '"%s"' "$(printf '%s' "$1" | sed -e 's/\\/\\\\\\\\/g' -e 's/"/\\"/g' -e 's/`/\\`/g' -e 's/\$/\\$/g')"; }
    {
        echo "[Desktop Entry]"
        echo "Type=Application"
        echo "Name=Wire Copy"
        echo "Comment=Drop a PDF, Word or PowerPoint file here to read it privately (memory only, nothing saved)"
        echo "Exec=env $(exec_quote "PATH=$PATH") $(exec_quote "$ROOT/run") %F"
        echo "Icon=$ROOT/shell/build/icon.png"
        echo "Terminal=false"
        echo "Categories=Office;Viewer;"
        echo "MimeType=application/pdf;application/vnd.openxmlformats-officedocument.wordprocessingml.document;application/vnd.openxmlformats-officedocument.presentationml.presentation;"
    } > "$desktop"
    chmod +x "$desktop"
    echo "$desktop"
fi
