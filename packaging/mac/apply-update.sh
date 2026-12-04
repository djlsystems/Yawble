#!/bin/sh
# Yawble (macOS): installs a downloaded update (Restart to update). The bundle carries this file as
# Yawble.app/Contents/Resources/apply-update-mac.sh (packaging/build.mjs; the core's MacBundleCheck.Helper names the same
# path). The app copies it to a private folder outside any Yawble.app, stops the core, runs the copy detached and quits:
#
#   apply-update-mac.sh <staged Yawble.app> <installed Yawble.app> <log file> [pid ...]
#
# The staged bundle is the one the core has just unpacked and verified (codesign, Gatekeeper, the running app's Team ID
# and identifier) in <data>/updates/mac-staging. The pids are the app's and the core's.
#
# Nothing changes before every given pid has exited and no process runs from the installed bundle (60 s at most; else
# nothing changed). Then the installed bundle is moved aside (into a new folder beside it, on the same volume), the
# staged one is moved into its place, com.apple.quarantine is removed from the bundle just installed (and nowhere else),
# and it is started again with open -n. If moving it in or starting it fails, the old bundle is put back (and started),
# so the app is never lost. Only after the new one has started is the old one deleted. What it did is in the log.
set -u
[ $# -ge 3 ] || { echo "usage: apply-update-mac.sh <staged Yawble.app> <installed Yawble.app> <log file> [pid ...]" >&2; exit 2; }
staged=$1
target=$2
log=$3
shift 3
mkdir -p "$(dirname "$log")" 2>/dev/null
exec >>"$log" 2>&1
say() { echo "$(date -u +%Y-%m-%dT%H:%M:%SZ) update: $*"; }
say "installing $staged as $target"

# What is given must be what the app hands over: two real bundles (never links), the target named *.app.
case "$staged" in /*) ;; *) say "the staged bundle $staged is not an absolute path; nothing changed"; exit 1 ;; esac
case "$target" in /*.app) ;; *) say "$target is not an absolute path to a .app; nothing changed"; exit 1 ;; esac
for p in "$@"; do case "$p" in ''|*[!0-9]*) say "'$p' is not a process id; nothing changed"; exit 1 ;; esac; done
if [ -L "$staged" ] || [ ! -d "$staged" ] || [ ! -f "$staged/Contents/Info.plist" ]; then say "no staged bundle at $staged; nothing changed"; exit 1; fi
if [ -L "$target" ] || [ ! -d "$target" ]; then say "no installed bundle at $target; nothing changed"; exit 1; fi

# Wait for the app and the core (the given pids, and anything still running from the installed bundle) to end.
# The first executable path read from stdin that lies inside the target bundle. A function, so that no case pattern
# sits inside $( ): macOS /bin/sh is bash 3.2, which takes a case pattern's ")" there as the end of the substitution.
first_in_target() {
  while IFS= read -r c; do
    case "$c" in "$target"/*) echo "$c"; return 0 ;; esac
  done
  return 0
}

deadline=$(( $(date +%s) + ${YAWBLE_UPDATE_WAIT:-60} ))
while :; do
  busy=
  for p in "$@"; do if kill -0 "$p" 2>/dev/null; then busy="process $p"; break; fi; done
  if [ -z "$busy" ]; then
    # macOS ps prints each process's executable path in comm.
    running=$(ps -axww -o comm= 2>/dev/null | first_in_target)
    [ -n "$running" ] && busy=$running
  fi
  [ -z "$busy" ] && break
  if [ "$(date +%s)" -ge "$deadline" ]; then say "$busy still runs; nothing changed"; exit 1; fi
  sleep 0.5
done

parent=$(dirname "$target")
aside=$(mktemp -d "$parent/.yawble-before-update.XXXXXX") || { say "cannot make a folder in $parent; nothing changed"; exit 1; }
old="$aside/$(basename "$target")"

# Puts the old bundle back where it was: whatever is at the target (a half-moved new bundle) goes first.
restore() {
  if [ -e "$target" ] || [ -L "$target" ]; then
    rm -rf "$target" || { say "could not remove the new bundle at $target; the old one is kept at $old"; return 1; }
  fi
  if mv "$old" "$target"; then rmdir "$aside" 2>/dev/null; say "the old bundle is back at $target"; return 0; fi
  say "could not put the old bundle back; it is kept at $old"
  return 1
}

if ! mv "$target" "$old"; then
  rmdir "$aside" 2>/dev/null
  [ -d "$target" ] || say "WARNING: $target is gone after a failed move; look in $aside"
  say "could not move $target aside; nothing changed"
  exit 1
fi
say "moved the installed bundle aside to $old"

if ! mv "$staged" "$target"; then
  say "could not move the new bundle in; restoring the old one"
  if restore; then open -n "$target" || say "could not start the old bundle again"; fi
  exit 1
fi
say "moved the new bundle in"

# The quarantine flag only on the bundle just installed (never above it, never elsewhere).
if xattr -dr com.apple.quarantine "$target"; then say "cleared com.apple.quarantine on $target"
else say "could not clear com.apple.quarantine on $target (Gatekeeper may ask once)"; fi

if open -n "$target"; then
  say "installed; started $target"
  rm -rf "$aside"
  exit 0
fi
say "the new bundle did not start; restoring the old one"
if restore; then open -n "$target" || say "could not start the old bundle either"; fi
exit 1
