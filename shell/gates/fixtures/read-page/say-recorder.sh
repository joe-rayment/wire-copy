#!/bin/sh
# Stands in for macOS's say in probe-read-page.mjs. Each passage Wire Copy asks it to say
# goes to SAY_RECORD as one line, and it takes a moment over it, as a voice would; so the
# gate can compare what was said, in order, with the page's body. "-v ?" lists one voice.
voice=""
while [ $# -gt 0 ]; do
  case "$1" in
    -v) voice="$2"; shift 2 ;;
    *) shift ;;
  esac
done
if [ "$voice" = "?" ]; then
  echo "Samantha            en_US    # Hello, my name is Samantha."
  exit 0
fi
text=$(tr '\n' ' ')
printf '%s\n' "$text" >> "${SAY_RECORD:-/dev/null}"
sleep "${SAY_RECORDER_PACE:-0.3}"
