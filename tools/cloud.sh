#!/usr/bin/env bash
# Steam Cloud helpers for the macOS port.   usage: tools/cloud.sh status | reset | import <folder> | take-cloud <file>...
#
# Why: Steam downloads cloud files only when IT launches the app. A session started by this port gets the file list
# but not the files. If the game wrote its default Admins.json/PlayerBans.json first, Steam marks them as conflicting
# and aborts every later sync, so nothing is ever downloaded or uploaded. `reset` clears that state (with backups);
# the game now blocks cloud writes after a failed cloud read, so it does not recreate the conflict.
# `import` copies saves you downloaded from https://store.steampowered.com/account/remotestorage or copied from a
# Windows PC (%USERPROFILE%\AppData\LocalLow\Pugstorm\Core Keeper\Steam\<id>\) into this port's save folder.
set -euo pipefail

APPID=1621690
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
STEAM_DIR="$HOME/Library/Application Support/Steam"
BUNDLE_ID="${BUNDLE_ID:-local.corekeeper.macport}"   # names the preferences file
SAVES="$HOME/Library/Application Support/Pugstorm/Core Keeper/Steam"
# An app built before the folder was renamed still has its saves here; it copies them over the first time it starts.
OLD_SAVES="$HOME/Library/Application Support/$BUNDLE_ID/Steam"
[[ -d "$SAVES" || ! -d "$OLD_SAVES" ]] || SAVES="$OLD_SAVES"
STAMP="$(date +%Y%m%d-%H%M%S)"
BACKUP="$ROOT/work/backups/cloud-$STAMP"

say() { printf '\033[1;34m[cloud]\033[0m %s\n' "$*"; }
die() { printf '\033[1;31m[cloud] %s\033[0m\n' "$*" >&2; exit 1; }

# The account folder the port reads. A Mac can hold several Steam accounts, so never take "the first one".
account() {
  local found=("$SAVES"/[0-9]*/)
  if [[ ${#found[@]} -eq 1 && -d "${found[0]}" ]]; then basename "${found[0]}"; return; fi
  found=("$STEAM_DIR"/userdata/[0-9]*/)
  if [[ ${#found[@]} -eq 1 && -d "${found[0]}" ]]; then basename "${found[0]}"; return; fi
  die "Cannot tell which account the game uses. Folders in $SAVES and $STEAM_DIR/userdata are ambiguous."
}

require_closed() {
  pgrep -qf "steam_osx" && die "Steam is running. Quit Steam completely (Steam menu > Quit), then run this again."
  pgrep -qf "Core Keeper.app/Contents/MacOS/Core Keeper" && die "Core Keeper is running. Quit it first."
  return 0
}

cmd_status() {
  say "Local saves: $SAVES"
  find "$SAVES" -maxdepth 3 -not -name '*.pugbackup' -not -path '*/mods/*' -not -path '*/modloader/*' 2>/dev/null | sed "s#^$SAVES#  .#" | head -40
  for d in "$STEAM_DIR"/userdata/*/$APPID; do
    [[ -d "$d" ]] || continue
    say "Steam's copy of the cloud files ($d/remote):"
    ls -la "$d/remote" 2>/dev/null | tail -n +2 | head -20
    say "Files Steam knows about (size 0 = listed but not downloaded):"
    python3 -I - "$d/remotecache.vdf" <<'PY'
import re, sys
try: s = open(sys.argv[1]).read()
except OSError: sys.exit()
rows = []
for m in re.finditer(r'"([^"\n]+)"\n\t\{\n((?:\t\t.*\n)+?)\t\}', s):
    d = dict(re.findall(r'"(\w+)"\t\t"([^"]*)"', m.group(2)))
    rows.append((m.group(1), d.get("size", "?"), d.get("syncstate", "?")))
down = sum(1 for r in rows if r[1] not in ("0", "?"))
print("  %d files known, %d downloaded" % (len(rows), down))
for r in rows[:60]: print("  %-34s size=%-8s syncstate=%s" % r)
PY
  done
  grep "AppID $APPID" "$STEAM_DIR/logs/cloud_log.txt" 2>/dev/null | grep -i -E "conflict|failed|Successfully|complete" | tail -5 | cut -c1-200 || true
}

cmd_reset() {
  require_closed
  mkdir -p "$BACKUP"
  say "Backing up to $BACKUP"
  for d in "$STEAM_DIR"/userdata/*/$APPID; do
    [[ -d "$d" ]] || continue
    uid="$(basename "$(dirname "$d")")"
    mkdir -p "$BACKUP/steam-userdata-$uid"
    mv "$d" "$BACKUP/steam-userdata-$uid/"
    say "Cleared Steam's cached cloud state for account $uid (the cloud copy on Valve's servers is untouched)"
  done
  # Local cloud-synced singleton files that were created before any download, and the game's sync bookkeeping.
  for f in "$SAVES"/*/Admins.json "$SAVES"/*/PlayerBans.json "$SAVES"/*/*.pugbackup; do
    [[ -e "$f" ]] || continue
    rel="${f#"$SAVES"/}"; mkdir -p "$BACKUP/local/$(dirname "$rel")"; mv "$f" "$BACKUP/local/$rel"
  done
  for f in "$SAVES"/*/cloudconflicts; do  # saves the game set aside: keep them, out of the way
    [[ -d "$f" ]] || continue
    rel="${f#"$SAVES"/}"; mkdir -p "$BACKUP/local/$(dirname "$rel")"; mv "$f" "$BACKUP/local/$rel"
  done
  python3 -I - "$BUNDLE_ID" <<'PY'
import plistlib, subprocess, sys, os
dom = sys.argv[1]
path = os.path.expanduser("~/Library/Preferences/%s.plist" % dom)
try: keys = [k for k in plistlib.load(open(path, "rb")) if k.startswith("pugcloud/")]
except (OSError, plistlib.InvalidFileException): keys = []
for k in keys: subprocess.run(["defaults", "delete", dom, k], check=False)
print("[cloud] removed %d cloud bookkeeping keys from the game's preferences" % len(keys))
PY
  say "Done. Now: start Steam, run the game once (./build.sh run -safemode) and quit it normally, then run it again."
  say "Steam downloads your cloud files during the exit sync of a session. Check with: tools/cloud.sh status"
}

cmd_import() {
  local src="${1:-}"; [[ -d "$src" ]] || die "usage: tools/cloud.sh import <folder with saves/, worlds/, ...>"
  require_closed
  local acct; acct="$(account)"
  # accept the Steam/<id> folder itself or its parent
  [[ -d "$src/saves" || -d "$src/worlds" ]] || { [[ -d "$src/Steam" ]] && src="$(ls -d "$src"/Steam/*/ | head -1)"; }
  [[ -d "$src/saves" || -d "$src/worlds" ]] || die "no saves/ or worlds/ folder in $src"
  local dest="$SAVES/$acct"; mkdir -p "$dest" "$BACKUP"
  say "Importing $src -> $dest (existing files are backed up to $BACKUP)"
  local n=0 f rel
  while IFS= read -r -d '' f; do
    rel="${f#"$src"/}"
    case "$rel" in mods/*|modloader/*|cloudconflicts/*|*.pugbackup|prefs.json|ServerConfig.json) continue;; esac
    if [[ -e "$dest/$rel" ]]; then mkdir -p "$BACKUP/$(dirname "$rel")"; cp -p "$dest/$rel" "$BACKUP/$rel"; fi
    mkdir -p "$dest/$(dirname "$rel")"; cp -p "$f" "$dest/$rel"; n=$((n+1))
  done < <(find "$src" -type f -print0)
  say "Imported $n files. Start the game: characters appear in the character list; they upload to Steam Cloud on exit."
}

# After a Steam Cloud conflict was settled in Steam by keeping the cloud side, bring those files into the port's folder.
# The game's own sync keeps a local file dated later than the cloud copy, so without this it can go on using the old
# save and later upload it over the cloud one.
cmd_take_cloud() {
  [[ $# -gt 0 ]] || die "usage: tools/cloud.sh take-cloud <file>...   e.g. saves/5.json maps/5/0.mapparts.gzip"
  pgrep -qf "Core Keeper.app/Contents/MacOS/Core Keeper" && die "Core Keeper is running. Quit it first."
  local acct cache dest rel
  acct="$(account)"; cache="$STEAM_DIR/userdata/$acct/$APPID"; dest="$SAVES/$acct"
  [[ -f "$cache/remotecache.vdf" ]] || die "Steam has no cloud cache for this game"
  # Check every file before changing any: Steam must call it synced and hold a copy as new as the cloud's.
  python3 -I - "$cache" "$@" <<'PY' || die "Nothing was changed."
import os, re, sys
cache, names = sys.argv[1], sys.argv[2:]
text = open(cache + "/remotecache.vdf", errors="replace").read()
entries = {n: dict(re.findall(r'"(\w+)"\s+"([^"]*)"', b)) for n, b in re.findall(r'"([^"\n]+)"\n\t\{(.*?)\n\t\}', text, re.S)}
ok = True
for name in names:
    e = entries.get(name)
    if e is None or not os.path.isfile(os.path.join(cache, "remote", name)):
        print("  %s: Steam has no copy of this file" % name); ok = False
    elif e.get("syncstate") != "1" or int(e.get("localtime", 0)) < int(e.get("remotetime", 0)):
        print("  %s: Steam has not downloaded the cloud copy yet (settle the conflict in Steam first)" % name); ok = False
sys.exit(0 if ok else 1)
PY
  mkdir -p "$BACKUP"
  for rel in "$@"; do
    if [[ -e "$dest/$rel" ]]; then mkdir -p "$BACKUP/$(dirname "$rel")"; cp -p "$dest/$rel" "$BACKUP/$rel"; fi
    mkdir -p "$dest/$(dirname "$rel")"; cp -p "$cache/remote/$rel" "$dest/$rel"
    # keep what was taken too: playing overwrites it here, in Steam's cache and in the cloud, which has no history
    mkdir -p "$BACKUP/taken/$(dirname "$rel")"; cp -p "$cache/remote/$rel" "$BACKUP/taken/$rel"
    say "Took the cloud copy of $rel"
  done
  say "Previous files are in $BACKUP, copies of the cloud files in $BACKUP/taken"
}

case "${1:-}" in
  status) cmd_status ;;
  reset) cmd_reset ;;
  import) shift; cmd_import "$@" ;;
  take-cloud) shift; cmd_take_cloud "$@" ;;
  *) sed -n '2,10p' "$0"; exit 2 ;;
esac
