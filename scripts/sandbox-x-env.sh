#!/usr/bin/env bash
# Rebuilds the user-space X display the shell gates and probes need, in a container
# with no root and no apt install: Xvfb, xkbcomp, xdotool, openbox, ImageMagick's
# `import`, and every shared library Electron wants. Idempotent; a container reset
# wipes ~/.local, so run this again after one (about a minute, ~200 MB).
#
#   bash scripts/sandbox-x-env.sh          # install / repair
#   bash scripts/sandbox-x-env.sh --webkit # ...and a headed WebKit, Safari's engine, for
#                                          # probe-phone.mjs --webkit (about 300 MB more)
#   bash scripts/sandbox-x-env.sh --audio  # ...and sound: a speech program (espeak-ng), a
#                                          # sound server with no sound card (PulseAudio's
#                                          # null sink) and a transcriber (faster-whisper),
#                                          # for probe-speak.mjs (about 300 MB more)
#   source ~/.local/bin/x-env.sh           # then, in the shell that runs a probe
#
# What it leaves behind:
#   ~/.local/apt/pkgs        dpkg -x of the packages (nothing is "installed")
#   ~/.local/xshim/xkbshim.so  LD_PRELOAD shim: Xvfb execs the compiled-in
#                            /usr/bin/xkbcomp through sh -c; the shim rewrites that one
#                            path to $XKBCOMP_PATH. Without it Xvfb dies with
#                            "Failed to activate virtual core keyboard".
#   ~/.local/bin/x-env.sh    PATH, LD_LIBRARY_PATH, XVFB_PRELOAD, XVFB_XKBDIR, fonts,
#                            GTK pixbuf loaders, ImageMagick module paths
#   ~/.local/webkit          (--webkit) Playwright's WebKit build, its driver, and
#                            minibrowser.sh, the launcher the phone probe starts it with
#   ~/.local/speech-check    (--audio) a Python environment holding faster-whisper; uv,
#                            which builds it, lands in ~/.local/bin
# Start a display by hand:
#   LD_PRELOAD="$XVFB_PRELOAD" nohup Xvfb :96 -screen 0 1500x950x24 -xkbdir "$XVFB_XKBDIR" &
set -euo pipefail

WEBKIT=0
AUDIO=0
for arg in "$@"; do
  case "$arg" in
    --webkit) WEBKIT=1 ;;
    --audio) AUDIO=1 ;;
    *) echo "sandbox-x-env: unknown option $arg (--webkit, --audio)" >&2; exit 2 ;;
  esac
done
PLAYWRIGHT_CORE=1.56.1 # the driver; it decides which WebKit build is fetched

A="$HOME/.local/apt"
ETC="$HOME/.local/etc"
SHIM_DIR="$HOME/.local/xshim"
mkdir -p "$A/lists/partial" "$A/cache/archives/partial" "$A/pkgs" "$A/debs" "$ETC/fonts" "$SHIM_DIR" "$HOME/.local/bin"

APT=(apt-get -o "Dir::State::lists=$A/lists" -o "Dir::Cache=$A/cache"
     -o Dir::State::status=/var/lib/dpkg/status -o Debug::NoLocking=1)

WANT=(xvfb x11-xkb-utils xkb-data xdotool openbox xauth x11-utils imagemagick-6.q16
      libgtk-3-0t64 libnss3 libasound2t64 libgbm1 libxss1 libatk-bridge2.0-0t64 libcups2t64
      libxkbcommon0 libxcomposite1 libxdamage1 libxrandr2 libatspi2.0-0t64
      adwaita-icon-theme hicolor-icon-theme librsvg2-2 librsvg2-common fonts-dejavu-core
      libglib2.0-bin desktop-file-utils # gio launch + desktop-file-validate: the droplet check (workspace-80vp3)
      zbar-tools) # zbarimg: reads the Collect screen's QR code off a screenshot, as a phone would (workspace-20vcl)
# Pulled in as dependencies but useless here (an init system, a print stack, big icon
# and font sets) - skipping them halves the download.
SKIP='^(systemd|systemd-sysv|systemd-dev|libsystemd-shared|libsystemd0|libudev1|libpam-systemd|dbus-user-session|libcryptsetup12|libdevmapper1\.02\.1|libfdisk1|libkmod2|libargon2-1|libjson-c5|poppler-data|libgs10|libgs10-common|libgs-common|fonts-urw-base35|humanity-icon-theme|ubuntu-mono|libspectre1|libijs-0\.35|libjbig2dec0|libpaper1|libidn12)$'

if [ ! -x "$A/pkgs/usr/bin/Xvfb" ] || [ ! -x "$A/pkgs/usr/bin/xdotool" ] || [ ! -x "$A/pkgs/usr/bin/gio" ] || [ ! -x "$A/pkgs/usr/bin/zbarimg" ] || ! ls "$A/pkgs/usr/bin/"import* >/dev/null 2>&1; then
  echo "sandbox-x-env: fetching packages into $A (no root needed)..." >&2
  "${APT[@]}" update >/dev/null 2>&1 || { echo "sandbox-x-env: apt-get update failed (network?)" >&2; exit 1; }
  mapfile -t PKGS < <("${APT[@]}" -s install --no-install-recommends "${WANT[@]}" 2>/dev/null \
                       | awk '/^Inst /{print $2}' | grep -vE "$SKIP")
  [ "${#PKGS[@]}" -gt 0 ] || { echo "sandbox-x-env: apt resolved no packages" >&2; exit 1; }
  (cd "$A/debs" && "${APT[@]}" download "${PKGS[@]}" >/dev/null 2>&1) \
    || { echo "sandbox-x-env: apt-get download failed" >&2; exit 1; }
  for deb in "$A"/debs/*.deb; do dpkg -x "$deb" "$A/pkgs"; done
fi

# --webkit: a headed WebKit for the phone probe (workspace-20vcl.4). The page script the
# iPhone shortcut runs is Safari's to run; Safari is WebKit, and Playwright publishes a
# WebKit build for Linux. Its own launcher resets LD_LIBRARY_PATH to its bundle, which
# drops everything unpacked here, so the probe starts it through minibrowser.sh instead.
WK="$HOME/.local/webkit"
if [ "$WEBKIT" = 1 ]; then
  WK_WANT=(libgtk-4-1 libicu74 libatomic1 libenchant-2-2 libepoxy0 libevent-2.1-7t64 libflite1
           libgles2 libegl1 libegl-mesa0 libgl1-mesa-dri libgstreamer-gl1.0-0
           libgstreamer-plugins-bad1.0-0 libgstreamer-plugins-base1.0-0 libgstreamer1.0-0
           libharfbuzz-icu0 libhyphen0 libjpeg-turbo8 liblcms2-2 liblzo2-2 libmanette-0.2-0
           libopus0 libsecret-1-0 libvpx9 libwayland-client0 libwayland-egl1 libwayland-server0
           libwebp7 libwebpdemux2 libwoff1 libxml2 libxslt1.1 libx264-164 libavif16)
  if ! ls "$A"/pkgs/usr/lib/*/libgtk-4.so.1 >/dev/null 2>&1 || ! ls "$A"/pkgs/lib/*/liblzo2.so.2 >/dev/null 2>&1; then
    echo "sandbox-x-env: fetching WebKit's libraries into $A..." >&2
    "${APT[@]}" update >/dev/null 2>&1 || { echo "sandbox-x-env: apt-get update failed (network?)" >&2; exit 1; }
    mapfile -t PKGS < <("${APT[@]}" -s install --no-install-recommends "${WK_WANT[@]}" 2>/dev/null \
                         | awk '/^Inst /{print $2}' | grep -vE "$SKIP")
    [ "${#PKGS[@]}" -gt 0 ] || { echo "sandbox-x-env: apt resolved no packages for WebKit" >&2; exit 1; }
    mkdir -p "$A/debs-webkit"
    (cd "$A/debs-webkit" && "${APT[@]}" download "${PKGS[@]}" >/dev/null 2>&1) \
      || { echo "sandbox-x-env: apt-get download failed (WebKit's libraries)" >&2; exit 1; }
    for deb in "$A"/debs-webkit/*.deb; do dpkg -x "$deb" "$A/pkgs"; done
  fi
  mkdir -p "$WK"
  if [ ! -d "$WK/node_modules/playwright-core" ]; then
    (cd "$WK" && { [ -f package.json ] || npm init -y >/dev/null 2>&1; } \
      && npm i --no-audit --no-fund "playwright-core@$PLAYWRIGHT_CORE" >/dev/null 2>&1) \
      || { echo "sandbox-x-env: could not install playwright-core (network?)" >&2; exit 1; }
  fi
  if ! ls -d "$WK"/browsers/webkit-*/minibrowser-gtk >/dev/null 2>&1; then
    echo "sandbox-x-env: fetching the WebKit build (about 250 MB)..." >&2
    # The installer ends by checking for system libraries it cannot see here; the build
    # is on disk by then, so its exit code is not the answer - the folder is.
    PLAYWRIGHT_BROWSERS_PATH="$WK/browsers" node "$WK/node_modules/playwright-core/cli.js" install webkit >/dev/null 2>&1 || true
    ls -d "$WK"/browsers/webkit-*/minibrowser-gtk >/dev/null 2>&1 \
      || { echo "sandbox-x-env: the WebKit build did not arrive (network?)" >&2; exit 1; }
  fi
  cat > "$WK/minibrowser.sh" <<'WKEOF'
#!/bin/sh
# Written by scripts/sandbox-x-env.sh --webkit: starts Playwright's WebKit with the
# libraries unpacked under ~/.local/apt still on its path, and a software GL driver.
D="$(ls -d "$HOME"/.local/webkit/browsers/webkit-*/minibrowser-gtk | tail -1)"
P="$HOME/.local/apt/pkgs"
T="$(uname -m)-linux-gnu"
export WEBKIT_EXEC_PATH="$D/bin" WEBKIT_INJECTED_BUNDLE_PATH="$D/lib"
export LD_LIBRARY_PATH="$D/lib:$D/sys/lib:$P/usr/lib/$T:$P/lib/$T:$P/usr/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export __EGL_VENDOR_LIBRARY_DIRS="$P/usr/share/glvnd/egl_vendor.d" LIBGL_DRIVERS_PATH="$P/usr/lib/$T/dri" LIBGL_ALWAYS_SOFTWARE=1
WEBKIT_FORCE_COMPLEX_TEXT=1 exec "$D/bin/MiniBrowser" "$@"
WKEOF
  chmod +x "$WK/minibrowser.sh"
fi

# --audio: what probe-speak.mjs needs to hear the app read aloud (workspace-76pwr). A
# container has no sound card: PulseAudio's null sink plays to nowhere at the right speed
# and lets the probe record what was played; espeak-ng is the speech program Wire Copy
# finds on Linux; faster-whisper turns the recording back into words.
SC="$HOME/.local/speech-check"
if [ "$AUDIO" = 1 ]; then
  AUDIO_WANT=(espeak-ng espeak-ng-data libespeak-ng1 libpcaudio0 libsonic0 pulseaudio pulseaudio-utils
              libpulse0 libsndfile1 libflac12t64 libogg0 libvorbis0a libvorbisenc2 libopus0 libmp3lame0
              libmpg123-0t64 libasyncns0 libltdl7 libtdb1 libsoxr0 libspeexdsp1 libwebrtc-audio-processing1
              liborc-0.4-0t64 libfftw3-single3 libdbus-1-3 libsm6 libice6 libxtst6 libunwind8)
  if [ ! -x "$A/pkgs/usr/bin/espeak-ng" ] || [ ! -x "$A/pkgs/usr/bin/pulseaudio" ] || [ ! -x "$A/pkgs/usr/bin/parec" ]; then
    echo "sandbox-x-env: fetching the speech program and sound server into $A..." >&2
    "${APT[@]}" update >/dev/null 2>&1 || { echo "sandbox-x-env: apt-get update failed (network?)" >&2; exit 1; }
    mkdir -p "$A/debs-audio"
    # Named one by one, not resolved: apt's own answer drags in an init system and ffmpeg.
    (cd "$A/debs-audio" && "${APT[@]}" download "${AUDIO_WANT[@]}" >/dev/null 2>&1) \
      || { echo "sandbox-x-env: apt-get download failed (sound packages)" >&2; exit 1; }
    for deb in "$A"/debs-audio/*.deb; do dpkg -x "$deb" "$A/pkgs"; done
  fi
  if ! command -v uv >/dev/null 2>&1 && [ ! -x "$HOME/.local/bin/uv" ]; then
    echo "sandbox-x-env: installing uv..." >&2
    curl -LsSf https://astral.sh/uv/install.sh -o "$A/uv-install.sh" \
      || { echo "sandbox-x-env: could not download the uv installer (network?)" >&2; exit 1; }
    UV_INSTALL_DIR="$HOME/.local/bin" UV_NO_MODIFY_PATH=1 sh "$A/uv-install.sh" >/dev/null 2>&1 \
      || { echo "sandbox-x-env: the uv installer failed" >&2; exit 1; }
  fi
  if ! "$SC/bin/python" -c 'import faster_whisper' >/dev/null 2>&1; then
    echo "sandbox-x-env: building the transcriber's Python environment (about 260 MB)..." >&2
    PATH="$HOME/.local/bin:$PATH" uv venv --clear -q "$SC" >/dev/null 2>&1 \
      && PATH="$HOME/.local/bin:$PATH" uv pip install -q --python "$SC/bin/python" faster-whisper >/dev/null 2>&1 \
      || { echo "sandbox-x-env: could not install faster-whisper (network?)" >&2; exit 1; }
  fi
fi

cat > "$SHIM_DIR/xkbshim.c" <<'EOF'
#define _GNU_SOURCE
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
/* Xvfb runs the keymap compiler as execl("/bin/sh","sh","-c",cmd) with the compiled-in
   /usr/bin/xkbcomp. Rewrite that one path to $XKBCOMP_PATH. */
int execl(const char *path, const char *arg, ...) {
  char *argv[64]; int n = 0; va_list ap; va_start(ap, arg);
  argv[n++] = (char *)arg;
  while (n < 63 && (argv[n] = va_arg(ap, char *)) != NULL) n++;
  argv[n] = NULL; va_end(ap);
  const char *repl = getenv("XKBCOMP_PATH");
  const char *needle = "/usr/bin/xkbcomp";
  if (repl) for (int i = 0; i < n; i++) {
    char *p = strstr(argv[i], needle);
    if (p) {
      size_t pre = (size_t)(p - argv[i]);
      char *s = malloc(strlen(argv[i]) + strlen(repl) + 1);
      memcpy(s, argv[i], pre); strcpy(s + pre, repl); strcat(s, p + strlen(needle));
      argv[i] = s;
    }
  }
  return execv(path, argv);
}
EOF
gcc -shared -fPIC -O2 -o "$SHIM_DIR/xkbshim.so" "$SHIM_DIR/xkbshim.c"

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cat > "$ETC/fonts/fonts.conf" <<EOF
<?xml version="1.0"?>
<!DOCTYPE fontconfig SYSTEM "fonts.dtd">
<fontconfig>
  <dir>$A/pkgs/usr/share/fonts</dir>
  <dir>/usr/share/fonts</dir>
  <dir>$REPO/shell/fonts</dir>
  <cachedir>$HOME/.cache/fontconfig</cachedir>
</fontconfig>
EOF

LIB="$A/pkgs/usr/lib/aarch64-linux-gnu"
[ -d "$LIB" ] || LIB="$A/pkgs/usr/lib/$(uname -m)-linux-gnu"
IM_MODULES="$(find "$LIB" -maxdepth 2 -type d -name 'modules-Q16' | head -1)"
IM_ETC="$(find "$A/pkgs/etc" -maxdepth 1 -type d -name 'ImageMagick-6*' | head -1)"

cat > "$HOME/.local/bin/x-env.sh" <<EOF
# Source me. Written by scripts/sandbox-x-env.sh - user-space X + GTK/Chromium libraries.
A=$A
export PATH=$HOME/.local/bin:\$A/pkgs/usr/bin:\$PATH
export LD_LIBRARY_PATH=$LIB:\$A/pkgs/usr/lib\${LD_LIBRARY_PATH:+:\$LD_LIBRARY_PATH}
export XVFB_XKBDIR=\$A/pkgs/usr/share/X11/xkb
export XKBCOMP_PATH=\$A/pkgs/usr/bin/xkbcomp
export XVFB_PRELOAD=$SHIM_DIR/xkbshim.so
export XDG_DATA_DIRS=\$A/pkgs/usr/share:/usr/local/share:/usr/share
export FONTCONFIG_FILE=$ETC/fonts/fonts.conf
export GDK_PIXBUF_MODULE_FILE=$ETC/gdk-loaders.cache
export LIBGL_DRIVERS_PATH=$LIB/dri
export MAGICK_CONFIGURE_PATH=$IM_ETC
export MAGICK_CODER_MODULE_PATH=$IM_MODULES/coders
export MAGICK_FILTER_MODULE_PATH=$IM_MODULES/filters
export GIO_LAUNCH_DESKTOP=$A/pkgs/usr/lib/aarch64-linux-gnu/glib-2.0/gio-launch-desktop
EOF
# shellcheck disable=SC1091
source "$HOME/.local/bin/x-env.sh"

Q="$(find "$A/pkgs" -name gdk-pixbuf-query-loaders | head -1)"
if [ -n "$Q" ]; then
  # shellcheck disable=SC2046
  "$Q" $(find "$A/pkgs" -path '*gdk-pixbuf-2.0*loaders*' -name '*.so') > "$ETC/gdk-loaders.cache" 2>/dev/null || true
fi
# dpkg -x runs no triggers, so the shared-mime-info database is never compiled. GTK sniffs image
# types through it: without mime.cache every SVG icon is "unrecognized" and a GTK file chooser
# (Chromium's "Load unpacked" folder window) aborts the browser.
UMD="$A/pkgs/usr/bin/update-mime-database"
[ -x "$UMD" ] && [ -d "$A/pkgs/usr/share/mime/packages" ] && "$UMD" "$A/pkgs/usr/share/mime" >/dev/null 2>&1 || true
# Same for GSettings: GTK's file chooser reads org.gtk.Settings.FileChooser and aborts the process
# ("No GSettings schemas are installed") when the schemas were never compiled.
GCS="$(find "$A/pkgs" -name glib-compile-schemas -type f | head -1)"
[ -n "$GCS" ] && [ -d "$A/pkgs/usr/share/glib-2.0/schemas" ] && "$GCS" "$A/pkgs/usr/share/glib-2.0/schemas" >/dev/null 2>&1 || true
# The gates call `import`; Ubuntu ships it as import-im6.q16 behind an alternatives link
# that dpkg -x does not create.
IMPORT_BIN="$(ls "$A"/pkgs/usr/bin/import-im6* 2>/dev/null | head -1)"
[ -n "$IMPORT_BIN" ] && ln -sf "$IMPORT_BIN" "$HOME/.local/bin/import"

fail=0
for b in Xvfb xkbcomp xdotool openbox import; do
  p="$(command -v "$b" || true)"
  if [ -z "$p" ]; then echo "sandbox-x-env: MISSING $b" >&2; fail=1; continue; fi
  miss="$(ldd "$p" 2>/dev/null | grep -c 'not found' || true)"
  [ "$miss" = 0 ] || { echo "sandbox-x-env: $b has $miss unresolved libraries" >&2; fail=1; }
done
ELECTRON="$REPO/shell/deps/linux-$(uname -m | sed 's/aarch64/arm64/;s/x86_64/x64/')/node_modules/electron/dist/electron"
if [ -x "$ELECTRON" ]; then
  miss="$(ldd "$ELECTRON" | grep -c 'not found' || true)"
  [ "$miss" = 0 ] || { echo "sandbox-x-env: electron has $miss unresolved libraries" >&2; fail=1; }
else
  echo "sandbox-x-env: note - $ELECTRON not installed yet (./run installs shell deps on first launch)" >&2
fi
if [ "$WEBKIT" = 1 ]; then
  WKD="$(ls -d "$WK"/browsers/webkit-*/minibrowser-gtk 2>/dev/null | tail -1)"
  T="$(uname -m)-linux-gnu"
  miss="$(LD_LIBRARY_PATH="$WKD/lib:$WKD/sys/lib:$A/pkgs/usr/lib/$T:$A/pkgs/lib/$T:$A/pkgs/usr/lib" ldd "$WKD/bin/MiniBrowser" "$WKD/bin/WebKitWebProcess" 2>/dev/null | grep -c 'not found' || true)"
  if [ -z "$WKD" ]; then echo "sandbox-x-env: MISSING the WebKit build" >&2; fail=1
  elif [ "$miss" != 0 ]; then echo "sandbox-x-env: WebKit has $miss unresolved libraries" >&2; fail=1
  else echo "sandbox-x-env: WebKit ready - node gates/probe-phone.mjs --webkit" >&2; fi
fi
if [ "$AUDIO" = 1 ]; then
  PULSE_LIBS="$A/pkgs/usr/lib/$(uname -m)-linux-gnu/pulseaudio:$(ls -d "$A"/pkgs/usr/lib/pulse-*/modules 2>/dev/null | tail -1)"
  miss=0
  for b in espeak-ng pulseaudio parec; do
    [ -x "$A/pkgs/usr/bin/$b" ] || { echo "sandbox-x-env: MISSING $b" >&2; fail=1; continue; }
    n="$(LD_LIBRARY_PATH="$PULSE_LIBS:$LD_LIBRARY_PATH" ldd "$A/pkgs/usr/bin/$b" 2>/dev/null | grep -c 'not found' || true)"
    miss=$((miss + n))
  done
  if [ "$miss" != 0 ]; then echo "sandbox-x-env: the sound programs have $miss unresolved libraries" >&2; fail=1
  elif ! "$SC/bin/python" -c 'import faster_whisper' >/dev/null 2>&1; then echo "sandbox-x-env: MISSING the transcriber (faster-whisper)" >&2; fail=1
  else echo "sandbox-x-env: sound ready - node gates/probe-speak.mjs" >&2; fi
fi
[ "$fail" = 0 ] && echo "sandbox-x-env: ready - source ~/.local/bin/x-env.sh" >&2
exit "$fail"
