# PoE2 Frens — agent (PUBLIC repo)

A Windows tray app (C# .NET 10, WinForms + WebView2 for the overlay). It follows the game's log, the drops and the item
share, and talks to the group server over Tailscale. The characters themselves (gear, passives, skills) reach the
server from poe.ninja, read by the server; the agent has no PoE login. The server and the site live in the private `poe2-frens-server` repo, usually cloned next to
this one, in `../server`.

## Security rules (public repo)

- **Never in the repo:** real IPs (including 100.x Tailscale ones), tailnet or device names, tokens, cookies,
  emails, local paths containing the user's name, PoE accounts. In docs and comments use generic examples (`100.x.y.z`).
- **Before every commit and push:** check the diff for the data above. Commit and push only when the user asks.
- Tokens never appear in the log (see `Log.cs`, `Redact`). The agent has no PoE session any more; the old one
  (agents up to 0.4, the `WebView2` folder) is deleted at startup.

## When the agent acts (no fixed tick)

- config.json is read once at startup and kept in memory; `FileWatcher` reloads it when the file is edited by hand.
  One it can't read (a typo) is copied to `config.unread.json` before the agent writes its own. Code that waits for the
  server asks for the settings again after it (`Func<Settings>`), so it never saves over an edit made meanwhile.
- `FrontWatcher`: whether the game is in front, from Windows' event, only while it runs. `ItemOverlay.SetBounties` then
  shows the open bounties (the page gets `bounties: true` with the settings) and keeps the page open meanwhile.
- `GameMonitor`: the game's start comes from Client.txt (`***** LOG FILE OPENING *****`), its end from Windows (the
  process's Exited event). Only without a game log does it look for the game, once a minute.
- `TrayApp` has one alarm (one-shot timer) per job: the periodic sync with the server, the update check (6 h), the
  drops upload (3 s after a drop). Don't add a polling loop for these.
- Client.txt itself is still read every 2 s: the game keeps it open, and Windows doesn't reliably report its appends.
  Also while the server is away (the zone and the game's start are needed at once); only sending waits. An event the
  server refuses (400) is left out alone, found by halving the batch (`ClientLog.SendSplitAsync`).
- `DropFilter` rebuilds the copy of the item filter (`(Frens)_<name>.filter`) when the game's settings or the filter
  change (`FileWatcher` on the game's Documents folder), when the server says the counted items changed (`drop-items`
  on the item connection), after each (re)connection and each sync, and when its setting changes. It writes files only when their content changes. A filter is a copy because of its
  `# poe2frens-source:` line, never because of its name, so a copy is never copied again or a player's filter
  overwritten. The filter in use comes from `poe2_production_Config.ini`, which the game rewrites within seconds of a
  change in its options (Client.txt doesn't say which filter is picked). When it changes to a filter that isn't the
  copy, `CopyReminder` has the overlay remind the player to pick the (Frens) one, once per change.
- Drops come only from the drop watcher service (`Poe2Frens.DropWatcher`, ETW, see README "Drops"); no polling of the
  sound files. `DropWatch` reads its pipe and reconnects with `ServerApi.Backoff`; the service only talks (one JSON
  line per message, `WatcherProtocol.cs`, compiled into both). It never updates itself: the user approves each
  install, update or start (admin prompt), from the menu or from the notice.
- `WatcherNotices` decides which notice about the drop watcher stays on screen (`WatcherNoticeForm`): stopped (after 15 s,
  also over the game), or older than the agent's own (`DropWatch.IsNewer`, not while the game runs). Nothing for a
  friend who never installed it, and nothing changes on screen while an install runs. While the service is stopped,
  `DropWatch` asks Windows for its state every 5 s instead of trying the pipe. The agent never opens the admin prompt
  by itself, only on a click.
- In a dev build, publish the drop watcher next to `bin\Debug` (the `dotnet publish` line for it
  in `publish.ps1`, with `-o` the agent's output folder), or the menu has nothing to install.
- `ServiceSwap` installs the service's exe: a failed step puts the previous exe back and starts it again. The installer
  is the exe in the zip, not the installed one (only its bytes are copied: an EFS-encrypted exe can't run as LocalService), so a change only to the install needs no new drop watcher version (a
  new version asks every friend for admin).
- Each drop goes into drops.json at once (`DropQueue`, with a GUID of its own) and waits there until the server
  answers it has it; only the ids in the answer leave the file. Sent twice, a drop is stored once (the server keeps
  ids). Character and zone come from the game log (`ClientLog.Place`).
- Before each upload, `FilterLoad.Sort` removes filter loads (opens within 0.1 s covering all the copy's items but one,
  at least 6 items; `PendingDrop.Opened` keeps the exact time) and keeps drops younger than 2 s for the next round.
  No extra wait: the upload already runs 3 s after a drop. Groups of 4+ kinds that aren't a load are logged once.

## How we read the data

- Characters come from poe.ninja, read by the server (its README, "Characters from poe.ninja"). The agent's sync
  (`CharacterSync`) only asks the server for the account's characters (`/api/my-characters`, to know their names in the
  game log), sends the `PoeAccount` setting when the server's differs (`/api/my-poe-account`; an empty setting takes
  the server's), reports that it's alive (`/api/sync`) and sends the logs when the admin asks. No request to
  pathofexile2.com, and no scraping.
- The game's `Client.txt` (`ClientLog.cs`) gives levels, deaths, zones and passives. Only parsed events leave the PC:
  never chat (lines whose text starts with `@ # $ & %`), other players' names or server addresses. A level-up or death
  counts only for the account's own characters (state.json, or named by `Character X has ... build`, a line the game
  stopped writing in Dec 2026); an unknown name's level-ups and deaths wait in the parser's `Strangers` until a sync
  names them (at most a day), so a new character's first hours aren't lost.
- After a login the log names the character only at its next level-up or death (hours at a high level), so until then
  a zone goes out as the last character played's (`ParserState.Last`): a first can't wait that long. Everything else
  (passives) still waits for the name, so a character switch doesn't put them on another tree.
- The game log is read again only when the server asks (`resend-log` on the item connection, or `resendLogSince` in the
  sync's answer): `ClientLog.Reread`, from a time found by a binary search on the lines' times. Never at startup.

## Build and run

```powershell
cd Poe2Frens.Agent; dotnet build
.\publish.ps1        # the zip for Releases
dotnet test Poe2Frens.Agent.Tests --artifacts-path <temp folder>   # the temp folder: the running agent locks bin\Debug
```

The agent's data lives in `%LOCALAPPDATA%\Poe2Frens` (config.json, state.json, logs).

## Auto-update (`Updater.cs`)

- The agent installs the latest GitHub release of this repo by itself; see "Releasing a new version" in README.md.
  The release tag must equal the csproj `<Version>` (with a `v` in front), or agents refuse the update.
- Only the published single-file exe updates itself. A `dotnet build` exe only reports a newer version.
- To test without publishing a release, set `POE2FRENS_UPDATE_URL` to a local URL serving a JSON shaped like GitHub's
  "latest release" answer (`tag_name`, `assets[].name`, `.digest`, `.browser_download_url`).
- A change to the update logic only reaches friends one release later: their running agent uses its own copy.
  What the new agent does when it starts (`Program.cs`) works at once, so a fix for a stuck handover goes there too.
- After `Updater.Install` the old agent runs no new code: the exe is single-file and loads its assemblies lazily
  from its own path, where the new exe is now. It hides the tray icon and calls `Environment.Exit`, no cleanup.
  The new agent waits 30 s for it, then closes it (same process name, same session) and takes over, without a window.

## Conventions (one way to do each thing)

When the code already solves a kind of problem, use that solution. If it doesn't fit, change it for everyone
instead of adding a second way, and update this list.

- Requests to the group server go only through `ServerApi` (address, token, JSON, timeouts, User-Agent).
  No new HttpClient. The Updater keeps its own: it talks to GitHub, not to our server.
- One rule for failures: no answer or 5xx means try again later, with `ServerApi.Backoff`; 4xx means skip
  that item, log it and report why. One refused item never stops a whole round.
- Files the agent reads back (config.json, state.json, clientlog.json, drops.json) are written with
  `AtomicFile.WriteAllText`. Logs may be written directly.
- Back to the UI thread through a `SynchronizationContext` captured on the UI thread. No hidden Control
  created only for BeginInvoke.
- The game's process, folder and window come only from `GameWatcher` (one rule: `IsPoe2`). No new loops
  over processes.
- What the server tells the agent besides items (the counted drops changed, send the logs) comes as `live` on the
  item connection, `{ type, data }`, with types from `AgentTypes` (ItemFeed.cs, the same list as the server's). A new
  one goes in that list, never as an item text prefix. The item connection stays open while the agent runs, item
  overlays on or off (`ShowItems` tells the server), and `InGame` tells the server when PoE2 starts or closes
  (`GameMonitor.Running`; the bounty board counts friends in the game); the sync stays as the fallback (an older
  server, a dropped connection).
- Code that can be tested without a window gets a test in Poe2Frens.Agent.Tests (a fake handler for
  ServerApi, see ServerApiTests).

### Planned, not in the code yet

The direction agreed on; don't build a different way meanwhile. Until they land, follow the code as it is.

- Live data from the server goes through one SignalR channel, to agents and to the site alike, in one
  envelope `{ type, data }` with types from one closed list. No type guessed from the text (today a meme is
  recognized by its "Meme: " prefix).
- Admin commands to an agent (memes, log requests) go through the live channel when the agent is online. Log
  requests already do: `send-logs` and `resend-log` on the item connection (Conventions, above).
- One time format everywhere (UTC "yyyy-MM-ddTHH:mm:ssZ"), through one helper on each side.

## Style

- Everything is in English: user-facing texts (tray, messages), comments, docs and commit messages.
- Simple, direct code; no new dependencies without a reason.

## Working on GitHub: everything goes through review

The project owner is `voineaandrei`. Only the owner brings code into `main`, after reviewing it.
Find out who you are with `gh api user --jq .login`.

If you are not `voineaandrei` (collaborator):
- Never push to `main`, never merge pull requests, and never force-push to branches that aren't yours.
- Work on a new branch started from an up-to-date `main`: `<your-name>/<topic>`, e.g. `mihai/top-items`.
- Small commits with clear messages. Before pushing, check the diff (see the security rules above).
- Push the branch and open a pull request into `main` (`gh pr create`). In the description, say what it does, why,
  and how you tested it.
- If `main` has moved in the meantime, bring it into your branch (rebase or merge); never rewrite `main`'s history.
- After review, `voineaandrei` merges or asks for changes; make them on the same branch.

The owner may work directly on `main`.
