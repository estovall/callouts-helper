# Callouts Helper

A small Windows program for [callouts.io](https://callouts.io). It lets the site put loadouts and drone settings into **Bodycam** with one click, and show the game's own ones without picking files.

Browsers block web pages from writing in `%LOCALAPPDATA%`, where Bodycam keeps its saves. This program can, and does nothing else.

## What it does

- **Reads and writes a fixed list of files, nothing else** ([src/Games.cs](src/Games.cs)). For Bodycam:
  - `Loadout.sav`, `GlobalUserSettings.sav` and `DroneJoystickSettings.sav` in `Saved\SaveGames`;
  - `GameUserSettings.ini` and `Engine.ini` in `Saved\Config\Windows`.

  A page can't ask for any other path.
- **Writes only while the game is closed.** While Bodycam runs, a change waits and is made when the game closes. If the game changed the file in the meantime, the waiting change is dropped instead of overwriting the game's newer file.
- **Keeps every version.** Each time one of those files changes (in the game, from the site, or by putting an earlier one back), a copy is kept in `%LOCALAPPDATA%\Callouts Helper\history`, the last 100 per file. Any of them can be put back from the site or from the tray menu.
- **Answers only callouts.io.**
  - It listens on 127.0.0.1 (ports 47615 to 47617) and refuses pages from any other site.
  - It refuses requests sent under any name other than 127.0.0.1 or localhost.
  - The browser asks the player once before callouts.io may reach programs on the PC. Then the page gets a key for that browser, with no window from the helper; only a hash of the key is kept. "Disconnect the browsers" in the tray menu drops them all.
- **Starts games and joins lobbies through Steam.** It gives Steam the same `steam://` address the Play button or a lobby invite uses (`steam://rungameid/2406770`, `steam://joinlobby/2406770/...`), so Steam starts the game its normal way, Easy Anti-Cheat included. Only lobbies of the game asked for are accepted.
- **Restarts the game to put a change in, only when the player asks.** It sends the game's window the message its X button sends, waits for the game to close (it never ends the process), makes the waiting change, and has Steam start the game again. If the game has not closed after 25 seconds, it says so and the change goes in whenever the player quits.
- **Never touches the running game.** No reading of game memory, no injecting. It only looks at the list of running programs and windows. Bodycam uses Easy Anti-Cheat; the helper does what a player does by hand with the save files and the Steam library.
- **Sends nothing anywhere.** The files go between the helper and the callouts.io page in the player's own browser. The helper itself only contacts GitHub, to look for updates.

## Installing and removing

- Run `CalloutsHelper.exe`. It installs at once, with no questions and no windows, for the current Windows user only, with no administrator rights:
  - the program goes in `%LOCALAPPDATA%\Programs\Callouts Helper`;
  - it adds a Start menu entry and an entry in Windows' Apps list;
  - it registers `callouts://` links, so the site can start it;
  - it starts with Windows, in the background, which can be turned off in its tray menu.
- Running a newer download installs it in place of the old one the same way.
- It shows a note by the clock only when the player has to do something (the game did not close, or changed a file while a change waited). Everything else shows on callouts.io.
- To remove it, uninstall from Windows' Apps list, or choose "Uninstall…" in the tray menu. You can keep or delete the kept copies of the game's files.

## Updates

- **How it checks.** Every six hours it looks at this repository's latest release. It installs a new version only if all of these hold:
  - the release's `CalloutsHelper.json` is signed with callouts.io's update key (ECDSA P-256; the public half is in [src/Updater.cs](src/Updater.cs));
  - the exe matches the size and SHA-256 that the signed file gives;
  - the version is newer than the installed one.

  So even someone who got into this repository couldn't push a program of their own, or an older one.
- **Turning it off.** Automatic updates can be turned off in the tray menu.

## Releases

1. Raise `<Version>` in `src/CalloutsHelper.csproj`, commit, and push a tag such as `v0.1.1`.
2. The [release workflow](.github/workflows/release.yml) builds the program on GitHub and has it signed through SignPath. It then puts the signed program in a draft release.
3. On callouts.io's build machine, `tools/publish-release.ps1 -Tag v0.1.1 -Key <the update key>` does the rest:
   - checks the Windows signature;
   - signs the update description (`CalloutsHelper.json`) with the update key, which never leaves that machine;
   - uploads it and publishes the release.

See [CODE_SIGNING_POLICY.md](CODE_SIGNING_POLICY.md).

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

## The site's side

callouts.io talks to the helper through `CalloutsHelper` in the site's `chrome.js`. These calls need the player's key:

| Call | What it does |
|---|---|
| `GET /v1/games` | The files, their SHA-256, and whether each game is running |
| `GET /v1/file?game=&name=` | Reads one file |
| `PUT /v1/file?game=&name=&base=<sha>` | Writes one file: 200 written, 202 waiting for the game to close, 409 the file changed since it was read |
| `GET /v1/wait?rev=` | Returns when anything changes |
| `GET /v1/history`, `GET /v1/version`, `POST /v1/restore` | Earlier versions |
| `GET /v1/status` | Whether each game is running |
| `POST /v1/launch?game=` | Starts the game through Steam (nothing if it is running) |
| `POST /v1/join?game=&url=steam://joinlobby/...` | Joins that lobby through Steam |
| `POST /v1/restart?game=` | Closes the game, puts in the change that waits for it, starts it again (only when a change waits) |

`GET /v1/hello` and `POST /v1/pair` work without a key.

## Licence

MIT: see [LICENSE](LICENSE).
