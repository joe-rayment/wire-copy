#!/bin/sh
# Stands in for macOS's say on a computer that is not a Mac (probe-speak.mjs --mac).
# It takes say's command line as Wire Copy uses it - "-v ?" to list voices, "-r N" and
# "-v NAME" to speak standard input - and speaks with espeak-ng. It proves what Wire Copy
# asks of say and what it does with the answers; it is not say, and proves nothing about
# what the real one does.
#   SAY_STAND_IN_LOG         a file that gets one line per run: the arguments, nothing else
#   SAY_STAND_IN_LIST_DELAY  seconds the voice list takes to come back (a Mac with many voices)
#   SAY_STAND_IN_VOICES      the voice list to print, in place of say-voices.txt
log="${SAY_STAND_IN_LOG:-/dev/null}"
printf '%s\n' "$*" >> "$log"
rate=175
voice=""
while [ $# -gt 0 ]; do
  case "$1" in
    -v) voice="$2"; shift 2 ;;
    -r) rate="$2"; shift 2 ;;
    *) shift ;;
  esac
done
if [ "$voice" = "?" ]; then
  [ -n "$SAY_STAND_IN_LIST_DELAY" ] && sleep "$SAY_STAND_IN_LIST_DELAY"
  cat "${SAY_STAND_IN_VOICES:-$(dirname "$0")/say-voices.txt}"
  exit 0
fi
case "$voice" in
  "Daniel (Enhanced)")
    # In the listing, not usable: what say prints when a voice is not installed.
    cat > /dev/null
    echo "Voice \`$voice' not found." >&2
    exit 1 ;;
  "Evan (Enhanced)")
    # Returns at once having said nothing, without an error.
    cat > /dev/null
    exit 0 ;;
esac
exec espeak-ng --stdin -s "$rate"
