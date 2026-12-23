# Core Keeper for macOS (unofficial)

Play [Core Keeper](https://store.steampowered.com/app/1621690/Core_Keeper/) natively on an Apple Silicon Mac. This
tool turns **your own** Steam copy of the game into a Mac app, on your Mac. No Wine, CrossOver or emulation.

> **You need to own Core Keeper on Steam.** This repository contains no game files and gives no access to the game:
> the build downloads it with your own Steam account. The app you build contains the game, so **don't share it**.
>
> **Unofficial and non-commercial.** This is a free hobby project for people who own the game and use a Mac. It is not
> sold, makes no money and takes no donations. It is not affiliated with or endorsed by Pugstorm, Fireshine Games,
> Valve, Unity or Apple. Core Keeper and its assets belong to their owners. If you enjoy the game, thank Pugstorm.

## Status

Early. Tried by one person, on one Mac (Apple M3, 16 GB, macOS 26), with game version 1.3.1.3.

**It can freeze your Mac.** During development the game froze the whole machine twice, needing a forced restart. A
likely cause in this port's shader conversion was fixed and it has not happened in the runs since, but that is not
proof. **Save your other work before you play.** You use this at your own risk.

## What you need

- A Mac with Apple Silicon (M1 or newer)
- Core Keeper on Steam, and your Steam login
- About 20 GB of free disk space
- Apple's Command Line Tools (`xcode-select --install`) and [Homebrew](https://brew.sh)

## Build

```sh
git clone https://github.com/kramer2005/core-keeper-mac.git
cd core-keeper-mac
./build.sh deps                          # shows the dependency tree, installs what is missing
STEAM_USER=your_steam_login ./build.sh   # downloads the game and builds the app
./build.sh install                       # copies Core Keeper.app to /Applications
```

steamcmd asks for your password and Steam Guard code itself; this project never sees or stores them. The first build
downloads about 5 GB (the Unity editor package) and takes a while. Downloads are kept in `work/cache/`. `STEAM_USER`
can also go in a `.env` file.

**After a game update**, delete `work/source` and `work/source-windows` (the build reuses them otherwise), then run
the build and install commands again.

| You provide | Installed by `./build.sh deps` | Downloaded by the build |
|---|---|---|
| Apple Silicon Mac | .NET SDK 10+ | steamcmd, and the game's Linux and Windows files |
| Command Line Tools | Python 3.11+ | Unity editor package matching the game |
| Steam, with the game | jq | [game-porter](https://github.com/HYP0x08/game-porter) and HLSLcc (both pinned) |
| | sentry-native (optional) | Unity Burst and `libsteam_api.dylib` (checksummed), Mono.Cecil |

## Play

1. Start Steam, logged in to the account that owns the game.
2. Open **Core Keeper** from Applications.
3. In the launch window, choose **Play with mods** or **Play without mods** (the game's safe mode).

The game does not work correctly without Steam, so both buttons stay disabled until Steam is running; **Open Steam**
starts it. Running is not the same as signed in: if you have just opened Steam, give it a moment. Characters or worlds
that use mod items may lose them when played without mods (a precaution, not tested).

If your cloud characters are missing the first time, don't create new ones: quit with the game's Quit button and open
it again. Steam downloads cloud files as a session closes.

**From Steam's Play button (optional, not yet tried):** `./build.sh steam-setup`. Mac Steam only offers Play for a
Windows-only game when the whole client runs in Windows mode, so this adds `@sSteamCmdForcePlatformType windows` to
Steam's `steam_dev.cfg`. While it is there, Mac versions of your **other** games are not kept up to date and Steam may
not update itself. `./build.sh steam-undo` removes it. Without changing Steam you can also use *Add a Non-Steam Game*.

Mods are untested. For troubleshooting, `./build.sh run` skips the launch window and writes `work/Player.log` (add
`-safemode` for no mods); it also needs Steam running.

## Saves

`~/Library/Application Support/Pugstorm/Core Keeper/Steam/<steam id>/`, the same layout as
`%USERPROFILE%\AppData\LocalLow\Pugstorm\Core Keeper` on Windows. **Back them up** before playing characters you care
about.

**Don't just delete the save folder** to start over: the game remembers what it uploaded, takes the missing files as
deleted by you, and deletes them from Steam Cloud. Quit the game and Steam, then run
`defaults delete local.corekeeper.macport` **before** moving the folder away.

Cloud saves behave differently when Steam did not launch the game. `tools/cloud.sh` helps:

| Command | What it does |
|---|---|
| `tools/cloud.sh status` | what is saved locally, what Steam has downloaded, last sync result |
| `tools/cloud.sh import <folder>` | copy in saves from a Windows save folder or Steam's web download |
| `tools/cloud.sh reset` | clear a stuck sync conflict (quit Steam first; everything is backed up) |
| `tools/cloud.sh take-cloud <file>...` | after a reset, take Steam's downloaded copy of the named files |

## Known issues

- **Leaving a large world can take more than a minute.** The screen stays black while the game finishes generating
  areas, and only then saves. Wait for the title screen; quitting meanwhile loses the world's changes.
- A menu can occasionally flash the title background for one frame.
- A light blur is turned off, so some light edges are a little harder than on Windows.
- Crossplay is disabled. Joining by Game ID through Steam is untested with a second player.
- Controllers use Unity's input (the game's own controller plugin has no Mac version) and are untested.

## How it works

| Step | What happens |
|---|---|
| `source` | downloads the game with your account and reads its Unity version |
| `unity` | takes the Apple Silicon player out of the matching Unity editor package |
| `shaders` | game-porter (plus `src/patches/`) converts data and DirectX shaders to Metal |
| `finish` | `tools/managed-patch` adapts the game's code, `tools/compute-port` converts compute shaders, `tools/burst` compiles the game's jobs for arm64, then icon, metadata, libraries and ad-hoc signing |

## License

The port's code is MIT-licensed ([LICENSE](LICENSE)). Parts are adapted from other projects, above all
[Schedule-I-macport](https://github.com/grovebit/Schedule-I-macport): see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The licence covers only this repository's code, not the game or
anything the build produces from it.
