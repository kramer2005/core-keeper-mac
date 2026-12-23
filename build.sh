#!/usr/bin/env bash
# Core Keeper native macOS (Apple Silicon) port builder. Builds from your own copy of the game.
#
#   ./build.sh deps          show the dependency tree and install what is missing (Homebrew)
#   ./build.sh               build build/Core Keeper.app (audit, source, unity, shaders, finish)
#   ./build.sh install       copy the app to /Applications
#   ./build.sh run [args]    start the game with a log in work/Player.log (Steam running; -safemode for no mods)
#   ./build.sh steam-setup   make Steam's Play button start the port (changes Steam, see README); steam-undo
#   ./build.sh package       create a DMG        ./build.sh clean     remove the build, keep the downloads
#   Single stages: audit source unity tools shaders finish
#
# Environment (may also be set in a .env file next to this script):
#   STEAM_USER      Steam account that owns Core Keeper (steamcmd asks for the password itself).
#   GAME_SRC        Path to an existing Windows install of Core Keeper, to skip that download (the Linux files
#                   are still downloaded).
#   UNITY_VERSION   Override the Unity version detected from the game.
#   STEAM_API_DYLIB Use this macOS libsteam_api.dylib instead of downloading the pinned one.
#   SKIP_BURST=1    Do not compile the Burst code (much slower game).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WORK="$ROOT/work"
CACHE="$WORK/cache"
BUILD="$ROOT/build"
APP="$BUILD/Core Keeper.app"
INSTALLED="${INSTALL_DIR:-/Applications}/Core Keeper.app"
DMG="$ROOT/CoreKeeper-macOS-arm64.dmg"
APPID=1621690
BUNDLE_ID="${BUNDLE_ID:-local.corekeeper.macport}"
STATE="$WORK/state.env"   # values detected by earlier stages
if [[ -f "$ROOT/.env" ]]; then set -a; source "$ROOT/.env"; set +a; fi

log()  { printf '\033[1;34m[corekeeper]\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33m[warn]\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[1;31m[error]\033[0m %s\n' "$*" >&2; exit 1; }
save() { mkdir -p "$WORK"; grep -v "^$1=" "$STATE" 2>/dev/null > "$STATE.tmp" || true; printf '%s=%q\n' "$1" "$2" >> "$STATE.tmp"; mv "$STATE.tmp" "$STATE"; }
load() { [[ -f "$STATE" ]] && source "$STATE" || true; }

# ---------------------------------------------------------------- dependencies
have_dotnet() { command -v dotnet >/dev/null && dotnet --list-sdks 2>/dev/null | grep -q '^1[0-9]\.'; }
have_python() { command -v python3 >/dev/null && python3 -c 'import sys; sys.exit(sys.version_info < (3, 11))' 2>/dev/null; }
mark() { if "$@" >/dev/null 2>&1; then printf 'ok     '; else printf 'MISSING'; fi; }

dependency_tree() {
  cat <<TREE
Core Keeper.app
|-- you provide
|   |-- $(mark test "$(uname -m)" = arm64) Apple Silicon Mac
|   |-- $(mark xcode-select -p) Command Line Tools: clang, codesign, Metal   (xcode-select --install)
|   |-- $(mark test -d "$HOME/Library/Application Support/Steam") Steam client, logged in, owning Core Keeper ($APPID)
|-- installed by ./build.sh deps (Homebrew)
|   |-- $(mark have_dotnet) .NET SDK 10 or newer       cask dotnet-sdk     patches the game's managed code
|   |-- $(mark have_python) Python 3.11 or newer       formula python      converters
|   |-- $(mark command -v jq) jq                         formula jq          Unity download lookup
|   |-- $(mark test -f /opt/homebrew/lib/libsentry.dylib) sentry-native              formula             library the game's crash reporter loads (optional)
|-- downloaded by the build (pinned or checksummed, cached in work/)
    |-- steamcmd (Valve)                       game files: the Linux and the Windows depot
    |-- Unity editor package (game's version)  the Apple Silicon Mono player, about 5 GB
    |-- game-porter ${GAMEPORTER_COMMIT:0:8}                  shader and data converter
    |   |-- HLSLcc 3ea1fcd6                    DXBC to Metal translator, compiled locally
    |-- Unity Burst package (game's version)   compiles the game's jobs for arm64, sha1 checked
    |-- Mono.Cecil 0.11.6 (NuGet)              used by tools/managed-patch
    |-- libsteam_api.dylib, Steamworks 1.55    signed by Valve, sha256 checked
TREE
}

stage_deps() {
  local missing=()
  have_dotnet || missing+=(--cask:dotnet-sdk)
  have_python || missing+=(--formula:python)
  command -v jq >/dev/null || missing+=(--formula:jq)
  [[ -f /opt/homebrew/lib/libsentry.dylib ]] || missing+=(--formula:sentry-native)
  if [[ ${#missing[@]} -gt 0 ]]; then
    command -v brew >/dev/null || die "install Homebrew first (https://brew.sh), then run ./build.sh deps"
    local m
    for m in "${missing[@]}"; do log "brew install ${m%%:*} ${m#*:}"; brew install "${m%%:*}" "${m#*:}"; done
  fi
  dependency_tree
}

# ---------------------------------------------------------------- audit
stage_audit() {
  log "Checking the environment"
  [[ "$(uname -m)" == arm64 ]] || die "Apple Silicon (arm64) host required, got $(uname -m)"
  xcode-select -p >/dev/null 2>&1 || die "Apple's Command Line Tools are missing: xcode-select --install"
  local missing=0 t
  for t in git curl jq tar hdiutil file lipo otool install_name_tool codesign xattr clang swiftc pkgutil plutil sips iconutil strings shasum; do
    command -v "$t" >/dev/null || { warn "missing tool: $t"; missing=1; }
  done
  have_dotnet || { warn ".NET SDK 10+ missing"; missing=1; }
  have_python || { warn "Python 3.11+ missing"; missing=1; }
  [[ $missing -eq 0 ]] || die "run ./build.sh deps and retry"
}

# ---------------------------------------------------------------- source
find_data_dir() { # prints the *_Data dir under $1 that holds globalgamemanagers
  local f; f="$(find "$1" -maxdepth 3 -name globalgamemanagers -path '*_Data/*' 2>/dev/null | head -1)"
  [[ -n "$f" ]] && dirname "$f"
}

stage_source() {
  # PLATFORM=linux (default) or windows. The Windows depot is the one with D3D11 shaders that can be
  # translated to Metal; the Linux depot is kept for its macOS-compatible managed plugins.
  local platform="${PLATFORM:-linux}" src="" suffix=""
  [[ "$platform" == windows ]] && { suffix="-windows"; src="${GAME_SRC:-}"; }
  if [[ -z "$src" ]]; then
    src="$WORK/source$suffix"
    if [[ -z "$(find_data_dir "$src" || true)" ]]; then
      [[ -n "${STEAM_USER:-}" ]] || die "set STEAM_USER (your Steam login) and run: STEAM_USER=you ./build.sh"
      local steamcmd="$WORK/steamcmd/steamcmd.sh"
      if [[ ! -x "$steamcmd" ]]; then
        log "Downloading steamcmd"
        mkdir -p "$WORK/steamcmd"
        curl -fsSL https://steamcdn-a.akamaihd.net/client/installer/steamcmd_osx.tar.gz | tar -xz -C "$WORK/steamcmd"
      fi
      log "Downloading Core Keeper ($APPID, $platform depot) - steamcmd will prompt for your password / Steam Guard"
      "$steamcmd" +force_install_dir "$src" +@sSteamCmdForcePlatformType "$platform" \
        +login "$STEAM_USER" +app_update "$APPID" validate +quit
    fi
  fi
  local data; data="$(find_data_dir "$src")" || die "no *_Data/globalgamemanagers found under $src"
  [[ -f "$data/Managed/Assembly-CSharp.dll" ]] || die "missing $data/Managed/Assembly-CSharp.dll"
  local ver="${UNITY_VERSION:-$(strings -n 6 "$data/globalgamemanagers" | grep -Eo -m1 '^[0-9]{4}\.[0-9]+\.[0-9]+[fpb][0-9]+')}"
  [[ -n "$ver" ]] || die "could not read the Unity version from globalgamemanagers"
  if [[ "$platform" == windows ]]; then
    [[ -f "$src/CoreKeeper.exe" ]] || warn "CoreKeeper.exe not found in $src"
    [[ ! -e "$src/GameAssembly.dll" ]] || die "this is an IL2CPP build; the Mono build is required"
    save WIN_DATA "$data"; save WIN_ROOT "$src"
  else
    save GAME_DATA "$data"; save GAME_ROOT "$src"
  fi
  save UNITY_VER "$ver"
  log "Game data ($platform): $data"
  log "Unity version: $ver"
}

# ---------------------------------------------------------------- unity
stage_unity() {
  load
  local ver="${UNITY_VERSION:-${UNITY_VER:-}}"; [[ -n "$ver" ]] || die "run the 'source' stage first (or set UNITY_VERSION)"
  mkdir -p "$CACHE"
  local pkg="$CACHE/Unity-$ver-arm64.pkg"
  if [[ ! -f "$CACHE/.pkg-$ver.done" ]]; then
    local url; url="$(curl -fsS "https://services.api.unity.com/unity/editor/release/v1/releases?version=$ver&limit=1" \
      | jq -r '.results[0].downloads[] | select(.platform=="MAC_OS" and .architecture=="ARM64") | .url')"
    [[ "$url" == https://* ]] || die "Unity $ver not found in the releases API"
    log "Downloading Unity Editor package (~5 GB, resumable): $url"
    curl -fL -C - --retry 5 -o "$pkg" "$url"
    touch "$CACHE/.pkg-$ver.done"
  fi
  local exp="$CACHE/pkg-$ver" out="$CACHE/player-$ver"
  if [[ ! -d "$out" ]]; then
    log "Extracting the macOS Mono player template"
    rm -rf "$exp"; pkgutil --expand "$pkg" "$exp"
    mkdir -p "$out"
    local payload
    while IFS= read -r payload; do
      tar -xf "$payload" -C "$out" \
        --include '*MacStandaloneSupport/Variations/*mono*' \
        --include '*Unity.app/Contents/MonoBleedingEdge*' \
        --include '*MacStandaloneSupport/MonoBleedingEdge*' \
        --include '*MacStandaloneSupport/Source/Player/MacPlayer/MacPlayerEntryPoint*' \
        --include '*Unity.app/Contents/Info.plist' \
        --include '*Unity.app/Contents/MacOS/Unity' \
        --include '*Unity.app/Contents/Resources/unity_builtin_extra' \
        --include '*Unity.app/Contents/Resources/PackageManager/ProjectTemplates/libcache*' 2>/dev/null || true
    done < <(find "$exp" -name Payload -type f)
    rm -rf "$exp"
  fi
  local player
  player="$(find "$out" -type d -name 'UnityPlayer.app' -path '*nondevelopment_mono*' | head -1)"
  [[ -n "$player" ]] || player="$(find "$out" -type d -name 'UnityPlayer.app' | head -1)"
  [[ -n "$player" ]] || die "UnityPlayer.app not found in extracted package; inspect $out"
  local bin; bin="$(find "$player/Contents/MacOS" -type f -perm -u+x | head -1)"
  lipo -info "$bin" | grep -q arm64 || die "player binary has no arm64 slice: $(lipo -info "$bin")"
  save PLAYER_APP "$player"
  local mbe; mbe="$(find "$out" -type d -path '*Unity.app/Contents/MonoBleedingEdge/etc' | head -1)"
  [[ -n "$mbe" ]] || die "MonoBleedingEdge/etc not found in the extracted package; inspect $out"
  save MONO_ETC "$mbe"
  local entry; entry="$(find "$out" -type d -path '*MacPlayer/MacPlayerEntryPoint' | head -1)"
  [[ -f "$entry/Info.plist" && -d "$entry/Resources/MainMenu.nib" ]] || die "MacPlayerEntryPoint (Info.plist, MainMenu.nib) not found; inspect $out"
  save MAC_ENTRY "$entry"
  # Editor 'Contents' folder (layouts source for the shader converter)
  local ed; ed="$(find "$out" -type d -path '*/Unity.app/Contents' -maxdepth 4 | head -1)"
  [[ -f "$ed/MacOS/Unity" && -f "$ed/Info.plist" && -f "$ed/Resources/unity_builtin_extra" ]] \
    || die "Editor files for the shader converter missing under $out"
  save UNITY_CONTENTS "$ed"
  log "Player template: $player ($(lipo -info "$bin" | sed 's/.*are: //'))"
}

# ---------------------------------------------------------------- tools (game-porter)
GAMEPORTER_REPO="https://github.com/HYP0x08/game-porter.git"
GAMEPORTER_COMMIT="88690fb1f0560e646b9af2c43d9215784c1fa22b"
GAMEPORTER="$WORK/tools/game-porter"

stage_tools() {
  load
  if [[ ! -d "$GAMEPORTER/.git" ]]; then
    log "Cloning game-porter @ ${GAMEPORTER_COMMIT:0:8}"
    mkdir -p "$WORK/tools"
    git clone --quiet "$GAMEPORTER_REPO" "$GAMEPORTER"
    git -C "$GAMEPORTER" checkout --quiet "$GAMEPORTER_COMMIT"
  fi
  # Local fixes: D3D11+Vulkan shaders and multi-segment (chunked) shader blobs
  if ! git -C "$GAMEPORTER" diff --quiet; then :; else
    git -C "$GAMEPORTER" apply "$ROOT/src/patches/game-porter-core-keeper.patch"
  fi
  [[ -x "$GAMEPORTER/tools/hlslcc/build/hlslcc_cli" ]] || (cd "$GAMEPORTER" && zsh setup.sh)
  printf '{"unity_roots": ["%s"]}\n' "${UNITY_CONTENTS:?run the unity stage first}" > "$GAMEPORTER/converter/local.json"
}

build_helpers() {
  log "Building the patcher and the runtime helper"
  dotnet build "$ROOT/tools/managed-patch" -c Release -o "$WORK/bin/managed-patch" -v q --nologo >"$WORK/managed-patch.log" \
    || die "managed-patch failed to build (see work/managed-patch.log)"
  dotnet build "$ROOT/tools/rp-probe" -c Release -o "$WORK/bin/rp-probe" -v q --nologo -p:ManagedDir="${GAME_DATA:?}/Managed" >"$WORK/rp-probe.log" \
    || die "the runtime helper failed to build (see work/rp-probe.log)"
}

# ---------------------------------------------------------------- shaders (D3D11 -> Metal, graphics API list)
stage_shaders() {
  stage_tools; load
  local win="${WIN_ROOT:?run: PLATFORM=windows ./build.sh source}"
  local trim="$WORK/source-windows-trim"
  log "Preparing trimmed Windows depot (without the Unity 2021 updater in StreamingAssets/Patcher)"
  rm -rf "$trim"; mkdir -p "$trim"; cp -cR "$win/." "$trim/"   # "/." so a symlinked game folder is copied, not linked
  rm -rf "$trim"/*_Data/StreamingAssets/Patcher
  rm -rf "$WORK/converted"; mkdir -p "$WORK/converted"
  log "Converting shaders and data (this takes several minutes)"
  (cd "$GAMEPORTER/converter" && python3 -m gameport.convert "$trim" "$WORK/converted" --allow-missing-packages --no-unity)
  [[ -d "$WORK/converted/CoreKeeper.app" ]] || die "game-porter did not produce an app"
}

# ---------------------------------------------------------------- finish (managed patches, natives, signing)
# Valve's library, from the Steamworks 1.55 copy in the repository of the Steam wrapper the game uses. The version
# matters: it is the one that exports every function the game's own Linux library has.
STEAM_API_URL="https://raw.githubusercontent.com/Facepunch/Facepunch.Steamworks/0fda7e39fe8ee98ffd6f4408f30a5dc660d3d98f/UnityPlugin/redistributable_bin/osx/libsteam_api.dylib"
STEAM_API_SHA256="88dc79403f68e81b6674c927ed362ef3cf69046f587ed009fdc6ad85d85e97f2"

steam_api_dylib() {
  if [[ -n "${STEAM_API_DYLIB:-}" ]]; then
    [[ -f "$STEAM_API_DYLIB" ]] || die "STEAM_API_DYLIB does not exist: $STEAM_API_DYLIB"
    echo "$STEAM_API_DYLIB"; return
  fi
  local f="$CACHE/libsteam_api-1.55.dylib"
  mkdir -p "$CACHE"
  [[ -f "$f" ]] || { curl -fsSL "$STEAM_API_URL" -o "$f.part" && mv "$f.part" "$f"; } || die "could not download libsteam_api.dylib"
  echo "$STEAM_API_SHA256  $f" | shasum -a 256 -c - >/dev/null 2>&1 || die "checksum mismatch for $f (delete it and retry)"
  echo "$f"
}

# The icon is the one inside your copy of the Windows executable.
make_icon() { # <Resources folder>
  local set="$WORK/AppIcon.iconset" png="$WORK/icon.png" s
  python3 -I "$ROOT/tools/exe_resources.py" icon "${WIN_ROOT:?}/CoreKeeper.exe" "$png" >/dev/null || return 1
  rm -rf "$set"; mkdir -p "$set"
  for s in 16 32 128 256 512; do
    sips -z $s $s "$png" --out "$set/icon_${s}x$s.png" >/dev/null
    sips -z $((s * 2)) $((s * 2)) "$png" --out "$set/icon_${s}x$s@2x.png" >/dev/null
  done
  iconutil -c icns "$set" -o "$1/AppIcon.icns"
}

stage_finish() {
  load
  [[ -d "$WORK/converted/CoreKeeper.app" ]] || die "run the shaders stage first"
  [[ -f "${GAME_DATA:-}/Managed/Facepunch.Steamworks.Posix.dll" ]] || die "run the Linux 'source' stage first (needed for Facepunch.Steamworks.Posix.dll)"
  build_helpers
  log "Assembling $APP"
  rm -rf "$APP"; mkdir -p "$BUILD"
  cp -cR "$WORK/converted/CoreKeeper.app" "$APP"
  local contents="$APP/Contents"
  cp "$WORK/bin/rp-probe/MacPortRpProbe.dll" "$contents/Resources/Data/Managed/MacPortRpProbe.dll"  # diagnostic helper, see tools/rp-probe
  dotnet "$WORK/bin/managed-patch/managed-patch.dll" "$contents/Resources/Data/Managed" "$GAME_DATA/Managed/Facepunch.Steamworks.Posix.dll"
  # The data comes from the Windows build, whose boot.config asks for native graphics jobs. On Metal that showed frames
  # half drawn (menus blinking out, black flashes). Without these lines the player uses its own render thread.
  sed -i '' -e '/^gfx-threading-mode=/d' -e 's/^gfx-enable-gfx-jobs=.*/gfx-enable-gfx-jobs=0/' "$contents/Resources/Data/boot.config"
  # game-porter converts graphics shaders only; convert the compute shaders (water, lighting, SSAO, blurs) to Metal too
  log "Converting compute shaders to Metal"
  python3 -I "$ROOT/tools/compute-port/compute_port.py" "$contents/Resources/Data" --check --porter "$WORK/tools/game-porter" \
    || die "compute shader conversion failed"

  mkdir -p "$contents/PlugIns"
  # Burst: the Windows lib_burst_generated.dll is x64 only; without an arm64 build every Burst job runs as slow managed code
  if [[ "${SKIP_BURST:-0}" != 1 ]]; then
    log "Compiling Burst code for arm64 (cached by input hash; the first run takes several minutes)"
    local blib; blib="$(python3 -I "$ROOT/tools/burst/burst_aot.py" "$contents/Resources/Data" "$WORK" "${WIN_DATA:?}/Managed" | tail -1)" \
      || die "Burst AOT failed (set SKIP_BURST=1 to skip)"
    cp "$blib" "$contents/PlugIns/lib_burst_generated.bundle"; chmod u+w "$contents/PlugIns/lib_burst_generated.bundle"
    log "lib_burst_generated.bundle <- $blib"
  fi
  local api; api="$(steam_api_dylib)"
  cp "$api" "$contents/PlugIns/libsteam_api.dylib"; chmod u+w "$contents/PlugIns/libsteam_api.dylib"
  install_name_tool -id @rpath/libsteam_api.dylib "$contents/PlugIns/libsteam_api.dylib" 2>/dev/null
  echo "$APPID" > "$contents/MacOS/steam_appid.txt"
  clang -shared -arch arm64 -install_name @rpath/discord_game_sdk.dylib \
    -o "$contents/PlugIns/discord_game_sdk.dylib" "$ROOT/src/shims/discord_game_sdk.c"
  if [[ -f /opt/homebrew/lib/libsentry.dylib ]]; then
    cp /opt/homebrew/lib/libsentry.dylib "$contents/PlugIns/"; chmod u+w "$contents/PlugIns/libsentry.dylib"
    install_name_tool -id @rpath/libsentry.dylib "$contents/PlugIns/libsentry.dylib" 2>/dev/null
  else
    warn "libsentry.dylib not available (./build.sh deps); the game's crash reporter will be inactive"
  fi
  # Unity on macOS reports Application.version from Info.plist. The game compares versions when joining, so use the
  # real one (stored in the Windows build's globalgamemanagers, e.g. 1.3.1.3-35bc) instead of the converter's 0.1.0.
  local gver; gver="$(strings -n 5 "${WIN_DATA:?}/globalgamemanagers" | grep -Eo -m1 '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+-[0-9a-f]+$' || true)"
  if [[ -n "$gver" ]]; then
    plutil -replace CFBundleShortVersionString -string "$gver" "$contents/Info.plist"
    plutil -replace CFBundleVersion -string "$gver" "$contents/Info.plist"
    save GAME_VERSION "$gver"; log "Game version: $gver"
  else
    warn "could not read the game version; multiplayer version checks may fail"
  fi
  # Stable bundle identifier: it names the preferences file. "local." because this is not the publisher's own app.
  # Saves do not follow it: managed-patch puts them in ~/Library/Application Support/Pugstorm/Core Keeper.
  plutil -replace CFBundleIdentifier -string "$BUNDLE_ID" "$contents/Info.plist"
  local short="${gver:-unknown}"
  plutil -replace CFBundleName -string "Core Keeper" "$contents/Info.plist"
  plutil -replace CFBundleDisplayName -string "Core Keeper" "$contents/Info.plist"
  plutil -replace CFBundleDevelopmentRegion -string en "$contents/Info.plist"
  plutil -replace CFBundleGetInfoString -string "Core Keeper $short, unofficial macOS build" "$contents/Info.plist"
  plutil -replace NSHumanReadableCopyright -string "Core Keeper (c) Pugstorm. Unofficial macOS build from your own copy; do not redistribute." "$contents/Info.plist"
  # No Retina backing: the game would draw every pixel of the scaled desktop (3420x2224 on a 13" MacBook Air, more than
  # its 2560x1664 panel). Without it the game draws at the desktop's point size, a quarter of the pixels.
  plutil -replace NSHighResolutionCapable -bool false "$contents/Info.plist"
  plutil -replace LSSupportsGameMode -bool true "$contents/Info.plist"
  plutil -replace GCSupportsGameMode -bool true "$contents/Info.plist"
  if make_icon "$contents/Resources"; then
    plutil -replace CFBundleIconFile -string AppIcon "$contents/Info.plist"
    rm -f "$contents/Resources/PlayerIcon.icns"
  else
    warn "could not extract the game's icon; the app keeps the generic one"
  fi
  cp "$ROOT/tools/steam-launch.sh" "$contents/Resources/steam-launch.sh"; chmod +x "$contents/Resources/steam-launch.sh"
  # The launch window is the app's main executable: play with or without mods, then it replaces itself with the game.
  log "Compiling the launch window"
  swiftc -O -swift-version 5 -target arm64-apple-macos11.0 -o "$contents/MacOS/Core Keeper Launcher" \
    "$ROOT/src/launcher/Launcher.swift" || die "the launch window failed to compile"
  plutil -replace CFBundleExecutable -string "Core Keeper Launcher" "$contents/Info.plist"
  # Steam skips its 'launched outside Steam' restart check when the app id is in the environment
  plutil -insert LSEnvironment -json "{\"SteamAppId\":\"$APPID\",\"SteamGameId\":\"$APPID\"}" "$contents/Info.plist" 2>/dev/null || true

  chmod -R u+w "$APP"
  local bad=0 f
  while IFS= read -r f; do
    if otool -L "$f" 2>/dev/null | grep -q '/opt/homebrew'; then warn "Homebrew reference in $f"; bad=1; fi
  done < <(find "$contents" -name '*.dylib')
  [[ $bad -eq 0 ]] || die "unresolved /opt/homebrew references (see warnings)"
  codesign --force --deep --sign - "$APP" 2>&1 | tail -1
  log "Assembled"
}

# ---------------------------------------------------------------- install, run, Steam
stage_install() {
  [[ -d "$APP" ]] || die "build the app first (./build.sh)"
  pgrep -qf "Core Keeper.app/Contents/MacOS/Core Keeper" && die "Core Keeper is running; quit it first"
  rm -rf "$INSTALLED"; cp -cR "$APP" "$INSTALLED" 2>/dev/null || cp -R "$APP" "$INSTALLED"
  # make Launch Services read the new Info.plist (icon, Steam app id in LSEnvironment) now
  /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f "$INSTALLED"
  log "Installed: $INSTALLED (Steam must be running when you start it)"
}

stage_run() {
  [[ -d "$APP" ]] || die "build the app first (./build.sh)"
  pgrep -qf steam_osx || die "Steam is not running; start it first"
  log "Log: $WORK/Player.log"
  cd "$APP/Contents/MacOS" && SteamAppId=$APPID SteamGameId=$APPID exec ./"Core Keeper" -logfile "$WORK/Player.log" "$@"
}

# Mac Steam offers Play for a Windows-only game only when it runs in Windows mode, set by one line in steam_dev.cfg.
STEAM_CFG="$HOME/Library/Application Support/Steam/Steam.AppBundle/Steam/Contents/MacOS/steam_dev.cfg"
STEAM_LINE="@sSteamCmdForcePlatformType windows"
stage_steam_setup() {
  [[ -d "$INSTALLED" ]] || die "install the app first (./build.sh install)"
  [[ -d "$(dirname "$STEAM_CFG")" ]] || die "Steam's application folder not found"
  cat <<WARN
This switches the whole Steam client to Windows mode, not only Core Keeper:
  - your library offers the Windows versions of games; Mac versions of other games are no longer kept up to date
  - Steam may not update itself while the line is there
  - undo at any time with ./build.sh steam-undo
WARN
  if [[ "${1:-}" != --yes ]]; then
    local answer; read -r -p "Continue? [y/N] " answer; [[ "$answer" == [yY] ]] || die "nothing changed"
  fi
  # a last line without a newline would swallow ours
  [[ ! -s "$STEAM_CFG" || -z "$(tail -c1 "$STEAM_CFG")" ]] || echo >> "$STEAM_CFG"
  grep -qxF "$STEAM_LINE" "$STEAM_CFG" 2>/dev/null || printf '%s\n' "$STEAM_LINE" >> "$STEAM_CFG"
  cat <<NEXT

Now:
  1. Quit Steam completely and start it again.
  2. Install Core Keeper from your library (this downloads the Windows files; the port does not use them).
  3. Core Keeper > Properties > General > Launch Options, paste exactly:

     "$INSTALLED/Contents/Resources/steam-launch.sh" %command%

  4. Press Play.
NEXT
}

stage_steam_undo() {
  if [[ -f "$STEAM_CFG" ]]; then
    grep -vxF "$STEAM_LINE" "$STEAM_CFG" > "$STEAM_CFG.tmp" || true
    if [[ -s "$STEAM_CFG.tmp" ]]; then mv "$STEAM_CFG.tmp" "$STEAM_CFG"; else rm -f "$STEAM_CFG" "$STEAM_CFG.tmp"; fi
  fi
  log "Steam is back to Mac mode. Restart it, and clear Core Keeper's launch options."
}

# ---------------------------------------------------------------- package
stage_package() {
  [[ -d "$APP" ]] || die "build the app first"
  log "Signing (ad-hoc) and creating DMG"
  xattr -cr "$APP"
  codesign --force --deep --sign - "$APP"
  codesign --verify --deep --strict "$APP"
  local stage="$BUILD/dmg"; rm -rf "$stage" "$DMG"; mkdir -p "$stage"
  cp -R "$APP" "$stage/"; ln -s /Applications "$stage/Applications"
  hdiutil create -volname "Core Keeper" -srcfolder "$stage" -ov -format UDZO "$DMG" >/dev/null
  log "Created $DMG"
}

stage="${1:-all}"; [[ $# -gt 0 ]] && shift
case "$stage" in
  deps)        stage_deps ;;
  audit)       stage_audit ;;
  source)      stage_source ;;
  unity)       stage_unity ;;
  tools)       stage_tools ;;
  shaders)     stage_shaders ;;
  finish)      stage_finish ;;
  install)     stage_install ;;
  run)         stage_run "$@" ;;
  steam-setup) stage_steam_setup "$@" ;;
  steam-undo)  stage_steam_undo ;;
  package)     stage_package ;;
  clean)       rm -rf "$BUILD" "$DMG" "$WORK/converted" ;;
  all)         stage_audit; PLATFORM=linux stage_source; PLATFORM=windows stage_source; stage_unity
               stage_shaders; stage_finish; log "Done. Next: ./build.sh install" ;;
  *) die "unknown command '$stage' (deps|all|install|run|steam-setup|steam-undo|package|clean|audit|source|unity|tools|shaders|finish)" ;;
esac
