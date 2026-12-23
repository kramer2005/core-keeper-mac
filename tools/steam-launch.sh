#!/bin/bash
# Steam launch option for the port:  "/Applications/Core Keeper.app/Contents/Resources/steam-launch.sh" %command%
# Steam puts the Windows command line in place of %command%; drop it and open the Mac app's launch window, keeping any
# game arguments that follow the .exe. Steam's environment (SteamAppId and friends) is passed on, so this is a normal Steam session.
args=()
seen=0
for a in "$@"; do
  if (( seen )); then args+=("$a"); fi
  case "$a" in *.exe) seen=1 ;; esac
done
export SteamAppId=1621690 SteamGameId=1621690
exec "$(cd "$(dirname "$0")/../MacOS" && pwd)/Core Keeper Launcher" ${args[@]+"${args[@]}"}
