#!/bin/sh
# The page driver (Patchright's Node program, which the app talks to the browser through)
# runs on the desktop app's own Node: Electron started as plain Node. Otherwise the package
# carries a second Node, about 116 MB, for this one program. Both are Node 24.
#
# Used two ways:
#   dev      the shell points PLAYWRIGHT_NODEJS_PATH at this file;
#   package  build-desktop.sh puts this file where the driver's own Node was
#            (resources/api/.playwright/node/<platform>/node) and fills in PACKAGED_APP.
#
# The shell names its executable in WIRECOPY_SHELL_NODE. Without it (the app's own binary
# started on its own, as an unattended verb is), PACKAGED_APP finds the app from here.
#
# Needs Electron's RunAsNode fuse, which is on unless a build turns it off: a package that
# turns it off must ship the driver's own Node again.
PACKAGED_APP=''

app=${WIRECOPY_SHELL_NODE:-}
if [ -z "$app" ] && [ -n "$PACKAGED_APP" ]; then
  app="$(dirname "$0")/$PACKAGED_APP"
fi
if [ -z "$app" ] || [ ! -x "$app" ]; then
  echo "wirecopy: the page driver runs on the desktop app's own Node, which was not found${app:+ at $app}" >&2
  exit 127
fi
ELECTRON_RUN_AS_NODE=1 exec "$app" "$@"
