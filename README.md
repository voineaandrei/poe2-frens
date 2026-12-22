# PoE2 Frens — agent

A Windows tray app that keeps your Path of Exile 2 characters up to date on your friend group's site.

- Your characters (gear, passive tree, skills, stats) reach the site from [poe.ninja](https://poe.ninja): the group
  server reads them there by your PoE account name, which you enter in the agent once. No login in the agent.
- The agent checks in with the group server while you play (every 10 minutes), over the private Tailscale network.
- It follows the game's log (`Client.txt`) for your levels, deaths, zones and passive points: the site draws your
  passive tree and shows who got where first. See [Game log](#game-log).

## Install

1. Install [Tailscale](https://tailscale.com/download) and join the group's Tailscale network (accept the invite, then log in).
2. Download `Poe2Frens-<version>-win-x64.zip` from [Releases](../../releases), unzip it and run `Poe2Frens.exe`.
   No .NET install needed. If Windows SmartScreen warns you: "More info" → "Run anyway".
3. Enter your PoE account (`Name#1234`, as pathofexile.com shows it under My Account): click the balloon the agent
   shows, or tray menu → Settings → "Modify PoE account...". It's the `PoeAccount` setting in `config.json`. Your
   characters show up on the site within a minute, if they're public on pathofexile.com (My Account → Privacy).
   Saving checks the account on poe.ninja first and shows the characters it found. If poe.ninja doesn't know it, the
   window says so, with a link to your profile on pathofexile.com to check the name; "Save anyway" keeps it (a new or
   private account looks the same).

That's it. The agent finds the server through Tailscale by itself, and the server recognizes you by your Tailscale account.
It starts with Windows (you can turn that off from the tray menu). Double-click the tray icon to open the site; tray
menu → Settings → "Open config.json" for all the other settings. If a typo makes the file unreadable, the agent keeps
your version as `config.unread.json` next to it.

In game: Ctrl+Shift+S shares the item under the mouse with the friends online, F9 opens the item share settings, and
F10 shows the last items your friends shared, to see one again after it went from the screen (F10 again closes them).
Each key can be changed in the settings. A new bounty and a completed one come with a sound: "Bounty sounds" there sets
how loud, or turns it off (0).

While the game is in front, the open bounties stay on screen as small icons with your count; the mouse on one shows
everyone's progress. A click on the small poster hides the icons, dragging it moves them, and "Show the open bounties in
game" in the settings turns them off (the overlay's browser then closes again when nothing is on screen).

The agent's data lives in `%LOCALAPPDATA%\Poe2Frens` (settings, logs). Agents up to 0.4 logged in to
pathofexile2.com; from 0.5 that login isn't needed, and the agent deletes its old browser profile (the `WebView2`
folder, with the session's cookies) at startup.

## Game log

The game writes `logs\Client.txt` next to its exe. The agent finds it by itself (next to the running game, in Steam's
libraries, or in the usual standalone and Epic folders) and writes the path into `ClientLogPath` in `config.json`. If
yours is elsewhere, set it there (or with Browse in the settings); if that file disappears, the agent looks again.

- The first time, it reads the whole file (your history); after that, only the new lines, every 2 seconds.
  It remembers how far it got in `clientlog.json`, and moves on only once the server has the events.
- It reads the lines on your PC and sends only these, already parsed: a level reached (with the class), a death
  (with the zone), a zone entered (code, name, area level) and a passive allocated or removed (id and name).
- **Never sent:** chat and whispers, other players (their names, their level-ups and deaths), server addresses,
  or any raw line.
- A level-up or death counts only for your account's characters, which the agent learns from the server (poe.ninja
  lists a new character an hour or two after it's made). Until then, a name it doesn't know waits on your PC
  (`clientlog.json`, at most a day): once the account's characters name it, its level-ups and deaths go out with
  their real times; another player's never do.
- **Reading again, when the admin asks** (`resend-log` on the server): the agent reads Client.txt again from a time
  (it finds that line by its time, so only that part is read) with the names it knows now, sends the events (the
  server skips the ones it has) and reports how many. Never on its own, never at startup.
- When a friend is the first of the group to reach a level or a zone in a league, it pops up on your screen
  (with the item overlay). Both are settings (the settings key, F9): "Show when a friend gets somewhere first" and
  "Send my levels, zones and passives (game log)".

## Drops

The group counts some drops (now Divine Orb and Orb of Alchemy; the server's admin sets the list). Two parts:

- **The filter copy.** The agent writes a copy of your item filter next to it, `(Frens)_<name>.filter`, and keeps
  it up to date when yours changes. It looks and sounds the same, but each counted item plays a sound file of its own
  (`poe2frens_divine_orb.wav`, with the same sound in it). The game plays no sound for a hidden item, so where your
  filter hides a counted item (e.g. Scroll of Wisdom in high maps), the copy shows it small and grey, with a quiet sound, and
  it's counted. Select the copy once in the game's options (Game, Item Filter). Turn it off with `MakeDropFilter` in
  `config.json`.
- **The drop watcher** (`Poe2Frens.DropWatcher.exe`, in the zip). The game opens a sound file every time it plays it,
  so each open is a drop. Seeing which program opens a file needs admin rights (Windows' ETW), which the agent doesn't
  have, so a small Windows service does it: install it from the tray menu (Drops, "Install the drop watcher"), and
  approve Windows' admin prompt. It goes to `Program Files\PoE2 Frens Drop Watcher` and runs as LocalService (few rights).
  - It looks only at file names, and passes on only the opens of `poe2frens_*.wav` files: the name, the program's id
    and the time. Every other file open is dropped as soon as its name is seen; nothing is stored.
  - It never touches the game, and the game never waits for it. It doesn't connect to anything: the agent reads from it.
  - It updates with the agent: a new agent brings its drop watcher, and when that one is newer than the installed one, a
    notice stays on screen (not while you play) with an "Update" button. Windows asks for permission, so the agent never
    starts it by itself; until you click, the old one keeps counting.
  - If an install or an update fails, the previous one is put back and started again, and the notification says why. While
    the service is stopped, a warning stays on screen, also over the game, with a "Start" button (admin prompt; a
    restart of the PC starts it too). It goes away by itself when the service runs again. "Hide" closes it until the
    next stop, or the agent's next start. If it doesn't start, reinstall it from the same menu.
  - Remove it from the same menu ("Uninstall the drop watcher").

A drop counts whether it falls from a monster or you drop it from your inventory: both play the sound.

Sometimes the game opens every sound file of the copy at once when it loads the filter, as if every counted item
dropped. The agent checks before each upload: opens closer than 0.1 s that cover all the copy's items but one (with at
least 6 items in the copy) are a filter load, so they're removed from the queue and logged, never sent. Drops younger
than 2 s wait for the next upload, a second later, so a load never gets split in two. Nothing else is delayed.

## Logs

The log is in `%LOCALAPPDATA%\Poe2Frens\logs`, one file per day, kept for 14 days. Tokens never appear in it.

If something isn't working, tell the server admin: they request the logs from the server, and the agent sends them by
itself: at once while it's connected for shared items, otherwise when it connects or at the next sync. Only the last 3
days of log are sent, without tokens, without your Windows account name, and without cookies or any other files.

**About...** in the tray menu says which build runs: the version, the git commit it was built from, since when it
runs and from where, and the agent's state (Ctrl+C copies the text).

## Updates

From v0.3.0 on, the agent updates itself. At startup and every 6 hours it checks the latest release on GitHub,
downloads it, checks the file's SHA-256 against the one GitHub publishes, and restarts on the new version
(a tray notification tells you). Set `AutoUpdate` to `false` in `config.json` to only get a notification instead;
**Check for updates** in the tray menu installs it on demand. Versions before 0.3.0 have to be updated by hand once.

## Build

```powershell
.\publish.ps1
```

The output is `publish\Poe2Frens-<version>-win-x64.zip`. The version is set in `Poe2Frens.Agent/Poe2Frens.Agent.csproj`.

Tests (the game log parser):

```powershell
dotnet test Poe2Frens.Agent.Tests
```

While the agent is running from `bin\Debug`, add `--artifacts-path <temp folder>` so the build doesn't touch its exe.

## Releasing a new version

1. Raise `<Version>` in `Poe2Frens.Agent/Poe2Frens.Agent.csproj`, then run `.\publish.ps1`.
2. Create a GitHub release whose tag is that version with a `v` in front (e.g. `v0.4.0`), and attach the zip:
   `gh release create v0.4.0 publish\Poe2Frens-0.4.0-win-x64.zip --title "PoE2 Frens 0.4.0" --notes "..."`.

Agents install it within 6 hours. They refuse it if the tag doesn't match the exe's version, or if the zip's name
doesn't end in `-win-x64.zip`. A pre-release isn't installed, so it can be used for testing first.
