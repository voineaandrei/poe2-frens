# PoE2 Frens — agent

A Windows tray app that keeps your Path of Exile 2 characters up to date on your friend group's site.

- It logs in to pathofexile2.com in its own window (WebView2). The session and cookies stay only on your PC.
- It reads your characters and their equipment while you play (every 10 minutes) and once after you close the game.
- It sends only what changed to the group server, over the private Tailscale network.

## Install

1. Install [Tailscale](https://tailscale.com/download) and accept the share invite from whoever runs the server.
2. Download `Poe2Frens-<version>-win-x64.zip` from [Releases](../../releases), unzip it and run `Poe2Frens.exe`.
   No .NET install needed. If Windows SmartScreen warns you: "More info" → "Run anyway".
3. Log in to Path of Exile 2 in the window that opens.

That's it. The agent finds the server through Tailscale by itself, and the server recognizes you by your Tailscale account.
It starts with Windows (you can turn that off from the tray menu).

The agent's data lives in `%LOCALAPPDATA%\Poe2Frens` (settings, logs, local snapshots).

## Logs

The log is in `%LOCALAPPDATA%\Poe2Frens\logs`, one file per day, kept for 14 days. Tokens never appear in it.

If something isn't working, use **Send logs to the server** from the tray menu. Only the last 3 days of log are sent,
without tokens, without your Windows account name, and without cookies or any other files. The server admin can also
request the logs; the agent then sends them by itself at the next sync.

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

## Releasing a new version

1. Raise `<Version>` in `Poe2Frens.Agent/Poe2Frens.Agent.csproj`, then run `.\publish.ps1`.
2. Create a GitHub release whose tag is that version with a `v` in front (e.g. `v0.4.0`), and attach the zip:
   `gh release create v0.4.0 publish\Poe2Frens-0.4.0-win-x64.zip --title "PoE2 Frens 0.4.0" --notes "..."`.

Agents install it within 6 hours. They refuse it if the tag doesn't match the exe's version, or if the zip's name
doesn't end in `-win-x64.zip`. A pre-release isn't installed, so it can be used for testing first.
