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
- **Checks the game's folder, when the player asks (0.5.0).** "Check my game" on callouts.io's My Callouts page ([src/Check.cs](src/Check.cs)):
  - finds the game through Steam's own list of libraries, and its build number in Steam's `appmanifest` file;
  - compares the folder with the list of every file that Steam build installs. callouts.io makes that list from a real Steam download ([tools/game-files.mjs](tools/game-files.mjs)) and signs it with the update key; the helper refuses a list whose signature is wrong. It reports extra files (mods, ReShade, `dxgi.dll` and similar "boost" files, which Steam's own file check leaves), missing files and changed files. The quick check reads the program files in full and the big data files by size; the full check reads every file;
  - reads whether Easy Anti-Cheat's service is installed and set up for the game (the registry, and the game's own `EasyAntiCheat_EOS_Setup.exe verify-installation`; no administrator rights).
- **Fixes only what the player presses, only while the game is closed.**
  - *Move extra files out:* moves the ticked files the check found into `%LOCALAPPDATA%\Callouts Helper\set-aside`, never deletes them; "Put them back" returns them.
  - *Let Steam repair them:* opens Steam's own "Verify integrity of game files" (`steam://validate/2406770`).
  - *Repair the anti-cheat:* runs the game's own `EasyAntiCheat_EOS_Setup.exe` (`repair`, then `install <the game's product id>`) and sets the service back to start on demand if it was disabled. Windows asks the player for administrator rights once. It runs only if that program's SHA-256 matches the signed list.
  - *Empty the shader caches:* deletes the graphics drivers' shader cache files (NVIDIA, AMD, Intel and DirectX's under `%LOCALAPPDATA%`); the drivers rebuild them.
  - *The game's log:* shows the game's newest log on the page, for the player to copy.
  - *Recent crashes:* lists the game's last crashes from its own `Saved\Crashes` folder (when, the error, and which program files were on the stack, so a crash in a graphics driver or an overlay stands apart from one in the game's code), and opens a crash's folder.
  - *Detailed network log* ([src/Net.cs](src/Net.cs)): adds lines to the player's own `Engine.ini` (`[Core.Log]`) so the game logs each step of connecting, Epic's online services and the anti-cheat; written like any other change to that file (only while the game is closed, a copy kept first). Turned off, the lines it added go and any it changed are put back.
  - *Record the connection:* Windows' own packet monitor (`pktmon`) records the first 128 bytes of each packet (addresses and ports; the game's traffic is encrypted) until the player stops it, or 15 minutes. Windows asks for administrator rights once. The helper then shows who the PC talked to and when answers stopped. The recording stays in the helper's folder.
- **More for "Check my game" (0.6.0)** ([src/Pc.cs](src/Pc.cs)), read without administrator rights:
  - *The PC:* graphics cards with their driver version, date and memory (from the registry), the processor, memory, Windows version, hardware GPU scheduling, Game Mode, and whether the game's drive is an SSD and how much is free.
  - *Windows Firewall:* the inbound rules for the game's programs (read with PowerShell's `Get-NetFirewallApplicationFilter` / `Get-NetFirewallRule`). A match is hosted on a player's PC, so a blocked game cannot be joined. *Let the game through the firewall* removes the game's inbound rules and adds one that allows it, in one elevated `netsh` run (Windows asks once).
  - *Programs beside the game:* only the names on a fixed list in the source (overlays, screen and network recorders, tools the anti-cheat refuses, VPN adapters that are up).
  - *Crash watcher:* a few seconds after the game closes, a crash folder written in the last three minutes means it crashed; a note by the clock says so, and clicking it opens the explained crash on My Callouts.
- **By itself (0.6.1)** ([src/Auto.cs](src/Auto.cs)):
  - after each game session it reads the game's log for known errors (anti-cheat kicks, dropped connections, graphics card crashes and hangs, out of memory) and puts a note by the clock; clicking it opens the explanation on My Callouts;
  - two minutes after it starts, once a day, and when Steam has updated the game, it runs the quick check (never while the game runs) and puts a note up when something new needs the player;
  - after either, it sends a problem report to callouts.io unless *Send problem reports to callouts.io* is off in the tray menu: the check's results (file names), the anti-cheat's state, crash errors and the program files in them, the log's known errors with only those lines, and the PC's details, under a random id made for this install. Never files, the whole log, or a connection recording.
  - Steam's installers (`_CommonRedist`) and what the game and Steam Cloud write under `Saved` are not counted as the game's files.
- **Any game (0.8.0)** ([src/Games.cs](src/Games.cs)): a game's programs, anti-cheat, log, crash folder, groups of known errors and the player's own files in its folder are part of its definition; a game without one simply skips that part. Bodycam and Counter-Strike 2 (the folder check, Windows Firewall, the programs beside it, the PC).
- **How each session ran (0.12.0)** ([src/Sessions.cs](src/Sessions.cs)): while a game is running and in front, every 5 seconds it reads Windows' own performance counters (the ones Task Manager shows: how busy the graphics card and processor are, how much video memory is in use). After the game closes it keeps a summary on the PC (`sessions.json`, the last 60 a game): how long, the middle and high values, what was full, whether it crashed, and the graphics settings listed in [src/Games.cs](src/Games.cs). The panel and callouts.io show it, and with reports on the summary goes to callouts.io, so settings can be compared by graphics card. It opens nothing of the game. If a game ran on the processor's own graphics while the PC has a real card, a button sets Windows' per-game graphics choice to High performance.
- **While you play (0.15.0)** ([src/Sessions.cs](src/Sessions.cs), [src/Link.cs](src/Link.cs)): the numbers show live in the panel and on callouts.io's My game, and a row a minute is kept on the PC so each match can be shown by itself after it ends. The report of a session goes out every five minutes while it is played, not only once the game is closed; it is the same summary under the same session number, never the rows.
  - *The connection:* once a second it pings the PC's own router and callouts.io, and reads how much this PC is sending and receiving. So it can tell trouble at home, trouble after the router, and a connection that held, which means a kick came from the match's host or the game. It cannot see the ping to the host. *Watch the connection while a game runs* turns it off. No addresses are kept or sent.
- **A file list is asked for again (0.14.0)**: the list of a build kept on the PC is fetched again once it is older than 12 hours, so a corrected list reaches PCs that already have the old one; without a connection the kept one is used. [tools/game-files.mjs](tools/game-files.mjs) refuses to make a list while the folder holds files newer than Steam's own last update of it. A crash report carries up to 900 characters of the error (400 before) and the crash's kind, and the panel says in one sentence whether the last settings change helped.
- **Real frame rates, off until the player turns them on (0.13.0)** ([src/Frames.cs](src/Frames.cs)): Windows' own DXGI events, one for each picture a program hands over, asked for only from the running game's process. Windows gives them to administrators and to its group "Performance Log Users". Turning them on adds the player's Windows user to that group with `net localgroup` (one administrator prompt, in effect from the next sign-in); turning them off, or uninstalling, takes the user out again if the helper put them in. The helper never runs as administrator.
- **Its own panel (0.10.0)** ([src/Panel.cs](src/Panel.cs), [src/Panel.html](src/Panel.html)): a click on the icon by the clock opens a dark panel above it, drawn by WebView2 (the page engine that comes with Windows) inside the program. It shows each game found with its problems and one-click fixes, the latest crash in plain words, and the helper's own switches. It has no account and loads nothing from the internet itself; links to callouts.io open in the browser (from 0.16.0 one page of callouts.io is shown in it: next point). Without WebView2 the click opens callouts.io as before. From 0.11.0 the helper's messages and questions show in the panel (Windows' boxes only without WebView2), the icon gets an amber dot while something needs attention, a first install opens a welcome, an update says what changed, the Start menu opens the panel, and the panel is in Windows' language ([src/Panel.i18n.json](src/Panel.i18n.json), 14 languages besides English). From 0.12.0 it shows how the last session ran. From 0.10.1 it is in callouts.io's own style (its colours, buttons and the Inter typeface, built into the program under the SIL Open Font License: [src/fonts/OFL-1.1.txt](src/fonts/OFL-1.1.txt)).
- **What to change after a match that ran badly (0.16.0)** ([src/Advice.cs](src/Advice.cs)): after a session of 8 minutes or more, `https://callouts.io/helper/panel/` is opened out of sight inside the helper. It reads the settings and the sessions, and when there is something new to say (slow with settings too high for this PC, a crash with an extra line on, better or slower since the last change) a note by the clock says it, once for each thing. A click shows the page in the panel under a Back button: one press puts the changes in and restarts the game, one press takes them back.
  - The page is callouts.io's, so its rules get better without a new version. It may ask exactly what callouts.io may ask over 127.0.0.1, through the same code (`Server.Local`), and only from that one address: nothing else loads there. What it reads stays on the PC.
  - The welcome offers real frame rates with one button, and someone who never answered is asked once by the clock. After a kick or a failed join the panel offers the game's detailed connection log, and a way to turn it off again.
- **Sends nothing else anywhere.** The files go between the helper and the callouts.io page in the player's own browser. The helper itself contacts GitHub, to look for updates, and callouts.io, to fetch the signed list of a game's files, to send the problem reports above, and, while a game runs, to send it one small ping a second (0.15.0, with a switch).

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
- **How it installs (0.15.1).** The new program is written beside the running one and started; it closes the old one, puts itself in its place and starts from there. The running program never renames itself: it is one file that loads its parts by name when first needed, so versions up to 0.15.0 could fail after the rename with `FileNotFoundException, code 0x80070002`, the new version on the disk but not started. If the new program cannot be put in place, the installed one is started again.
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

| `POST /v1/check/start?game=[&full=1]`, `GET /v1/check?game=` | Starts the check of the game's folder; how far it is, its result, and the files moved out earlier |
| `POST /v1/fix/aside?game=` (body `{"paths":[...]}`), `POST /v1/aside/back?game=&id=` | Moves extra files the last check found out of the game's folder; puts a set back |
| `POST /v1/fix/verify?game=`, `POST /v1/fix/eac?game=`, `POST /v1/fix/caches?game=` | Steam's file check; the anti-cheat repair; the shader caches |
| `GET /v1/gamelog?game=` | The game's newest log (its last 1 MB) |
| `GET /v1/pc?game=` | The PC's details (0.6.1) |
| `POST /v1/crash/open?game=&id=` | Opens a crash's folder |
| `POST /v1/fix/firewall?game=` | Lets the game's programs through Windows Firewall |
| `POST /v1/fix/netlog?game=&on=1\|0` | The detailed network log on or off |
| `POST /v1/capture/start`, `POST /v1/capture/stop`, `POST /v1/capture/open?id=` (with `?game=`) | Recording the connection |

`GET /v1/hello` and `POST /v1/pair` work without a key.

## Licence

MIT: see [LICENSE](LICENSE).
