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
downloads about 5 GB (the Unity editor package) and takes a while. Downloads are kept in `work/cache/`. If you put
`STEAM_USER=your_steam_login` in a `.env` file next to `build.sh`, you can run plain `./build.sh`.

**After a game update**, delete `work/source` and `work/source-windows` (the build reuses them otherwise), then run
the build and install commands again. An update can break the port: only 1.3.1.3 has been tried.

| You provide | Installed by `./build.sh deps` | Downloaded by the build |
|---|---|---|
| Apple Silicon Mac | .NET SDK 10+ | steamcmd; the game's Windows files, and its Linux files for the Steam library code |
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

Mod support is not guaranteed (see Known issues). For troubleshooting, `./build.sh run` skips the launch window and
writes `work/Player.log` (add `-safemode` for no mods); it also needs Steam running.

The installed app writes its log to `~/Library/Logs/Pugstorm/Core Keeper/Player.log`. To report a problem,
[open an issue](https://github.com/kramer2005/core-keeper-mac/issues) with your Mac model, macOS and game versions and
what happened. Read a log before you attach it: it may contain your user name or Steam ID.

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
| `tools/cloud.sh reset` | clear a stuck sync conflict; the files it moves are backed up |
| `tools/cloud.sh take-cloud <file>...` | after you settle a conflict in Steam by keeping the cloud copy, copy those files into the port's saves |

`reset` and `import` need both Steam and the game closed; `take-cloud` needs the game closed.

## Known issues

- **Leaving a large world can take more than a minute.** This is expected: the game generates every remaining area
  before it saves, and the screen stays black meanwhile. Wait for the title screen; quitting earlier loses the world's
  changes.
- **The frame rate falls when the Mac heats up.** Standing at a well lit spot, a MacBook Air (which has no fan) went from
  60 fps to between 20 and 40 within two minutes: macOS raised its thermal pressure to heavy and the graphics chip was
  fully busy. This is treated as a limit of the machine (see Measurements).
- **Mod support is not an objective of this port.** Mods might work, but it is not guaranteed.
- Crossplay (with players outside Steam) is disabled: its library exists only for Windows. Joining by Game ID through
  Steam works.
- Discord status and invites don't work: the game's Discord library is replaced by an empty stand-in.
- Controllers use Unity's input (the game's own controller plugin has no Mac version) and are untested.

## Measurements

Taken on 2026-12-23 on a 13-inch MacBook Air (M3, 16 GB), without mods, at the same lit spot of one world. One run of
each, so treat small differences as noise.

| Test | Result |
|---|---|
| Light blur off / on, switching every 10 s, frame cap lifted, 3420x2146 | 30.4 / 30.6 ms per frame |
| One minute standing, 3420x2146 (Retina) | average 40.6 fps, sliding from 60 to 24 |
| One minute standing, 1710x1073 (Retina off) | average 35.9 fps, sliding from 60 to about 20 |

So the blur is on, as on Windows. Retina rendering is off, which draws a quarter of the pixels; it did not stop the
slide, and the picture is scaled up by macOS. To get Retina back, set `NSHighResolutionCapable` to `true` in `build.sh`
and run `./build.sh finish` and `./build.sh install`.

Switches for the installed app are set when you open it (quit the game first):

```sh
open --env MACPORT_NOBLUR=1 -a "Core Keeper"   # turns the light blur off
open --env MACPORT_STATS=1 -a "Core Keeper"    # logs frame times; F9 (often fn+F9) times one minute
```

The results go to the log (see Play).

The same spot again, 1710x1073 with the blur on, while the Mac's load was logged (3 minutes standing). This run was
made later, after unneeded background programs were removed, so don't compare it directly with the runs above:

| Time standing | Frame rate | Graphics chip busy | Thermal pressure |
|---|---|---|---|
| first 40 s | 60 fps | about 90% | nominal, then moderate |
| around 90 s | 26 fps | about 100% | heavy |
| around 170 s | about 40 fps | about 100% | heavy |

The game's busiest processor thread stayed under 60% of a core, memory pressure stayed normal and other programs used
little, so the graphics chip is what runs out. Whether the converted shaders could be made lighter is untested.

## How it works

| Step | What happens |
|---|---|
| `source` | downloads the game with your account and reads its Unity version |
| `unity` | takes the Apple Silicon player out of the matching Unity editor package |
| `shaders` | game-porter (plus `src/patches/`) converts data and DirectX shaders to Metal |
| `finish` | `tools/managed-patch` adapts the game's code, the Windows graphics threading setting is removed from `boot.config`, Retina rendering is turned off, `tools/compute-port` converts compute shaders, `tools/burst` compiles the game's jobs for arm64, then icon, metadata, libraries and ad-hoc signing |

`finish` also adds a small helper library to the game (`tools/rp-probe`). It sets the save folder, reads the
`MACPORT_*` switches, and closes the game if no new frame is drawn for 30 seconds (`MACPORT_NO_WATCHDOG=1` turns that
off).

## License

The port's code is MIT-licensed ([LICENSE](LICENSE)). Parts are adapted from other projects, above all
[Schedule-I-macport](https://github.com/grovebit/Schedule-I-macport): see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The license covers only this repository's code, not the game or
anything the build produces from it.
