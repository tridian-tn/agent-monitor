# Agent Monitor

A Windows tray icon that tells you when a local coding agent has finished and is
waiting for you, so you can get on with something else in the meantime.

It works with Claude Code and Codex, including the CLI and desktop app of each.

| Icon | Meaning |
|---|---|
| 🔴 Red, with a **!** | A session is stuck partway through a task until you approve something or answer a question, and you haven't looked at it yet. |
| 🟢 Green | A session has finished, and you haven't looked at it yet. |
| 🟠 Amber | At least one session is working, and none is waiting for you. |
| ⚪ Grey | Nothing needs you. Sessions are idle or already seen, or nothing is running. |

## Install

You need 64-bit Windows and the
[.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). If
the runtime is missing, `AgentMonitor.exe` prompts you with a download link.

1. Download the latest zip from [Releases](../../releases). Most PCs need
   `AgentMonitor-<version>-win-x64.zip`. If yours has an ARM processor, such as a
   Snapdragon, get `AgentMonitor-<version>-win-arm64.zip` and the Arm64 version of the
   runtime.
2. Unzip it somewhere permanent, such as `C:\Tools\AgentMonitor`, and keep the files
   together.
3. Run `AgentMonitor.exe`. The icon appears in the system tray. If you can't see it,
   click the **^** arrow next to the clock.

The app has no main window. Left-click the icon to see your sessions, or right-click it
for the menu. Only one copy runs at a time, so starting it again does nothing.

## Usage

Left-click the icon and a list of recently active sessions pops up above it. Each one has
a dot in the icon's colours: red for blocked, green for finished, amber (pulsing) for
working and grey for idle. A paler dot means you've already looked at it. The list closes
when you click elsewhere, press Esc, or move the mouse off it for two seconds. Until the
mouse has been over it, it waits six seconds, so you can read it without moving there.

The right-click menu lists the same sessions. Blocked sessions come first and are marked
with a ⚠, and finished ones you haven't looked at are marked with a ★. Sessions that
aren't working or blocked, and haven't updated in 30 minutes, are left off both lists.

Click a session in the list, the menu or its notification to bring its window to the front. For
the Claude and Codex desktop apps, this also switches to the session. In a terminal with
several tabs, you'll need to pick the tab yourself. Codex sessions from anywhere else, such
as the CLI or an IDE plugin, can't be opened, because there's no way to tell which window
they're in.

Windows doesn't say which notification was clicked. If you click one when several sessions
have notified you in the last 30 seconds, the list opens so you can choose.

A session stops counting as waiting for you, and stops turning the icon red or green,
when one of these happens:

- You open it from the list, the menu or its notification.
- You focus the session's window. This only works if the window has a single session,
  because Windows can't tell which tab you're looking at. A terminal or Claude desktop
  window with several sessions stays red or green, and so do Codex sessions.
- The session starts working again or exits.
- Five minutes pass. This doesn't apply to blocked sessions, because they can't get any
  further until you do something.

### Precise mode (Claude Code only)

Recent versions of Claude Code record each session's status, including when it's waiting
for permission, and the app reads that directly. You don't need precise mode with them.

With older versions, the app works out the status from the transcript. A session that
goes quiet for 30 seconds is assumed to be waiting for you, so a long build can turn the
icon green by mistake. Precise mode fixes this by having Claude Code report its status
through hooks. To turn it on, right-click the icon and choose
**Precise mode (hooks) > Install hooks**.

This adds four hooks to your Claude Code `settings.json` and saves the previous
version as `settings.json.bak`. Running sessions pick up the change on their next
turn. **Remove hooks**, in the same menu, takes them out again.

If `settings.json` isn't valid JSON, the app shows an error and leaves the file alone.

Codex doesn't need this, because its logs already record when turns start and finish.

### What counts as blocked

A session is blocked when it's stopped partway through a task to wait for you:

- **Claude Code:** it's asking for permission to use a tool, or asking you a question.
  With older versions of Claude Code, this needs precise mode, and without it these
  sessions show as finished.
- **Codex:** it's asking you to approve a command or give it more access. Blocked Codex
  sessions drop off the list after four hours, rather than the usual 15 minutes, because
  there's no way to tell whether they're still open.

### Codex approvals

The icon turns red about three seconds after Codex asks you to approve a command or give
it more access. There are a few limits:

- After you approve a command, the session can still show as blocked until the command first
  reports back. That took about 10 seconds when we tried it.
- A command you've already allowed can show as blocked while it runs.
- Other requests, such as for MCP tools or network access, might still show as working.

### Settings

Right-click the icon and choose **Settings…** to tick or untick these, then press **OK**.

| Setting | Default | What it does |
|---|---|---|
| **Notify when ready** | On | Shows a notification when a session starts waiting for you, and once about each new version. |
| **Flash a circle when ready** | On | Shows a large circle in the top-right corner of the active monitor for about five seconds when a session starts waiting for you. It's red if the session is blocked, and green if it's finished. |
| **Show blocked sessions in red** | On | Tells blocked sessions apart from finished ones. Untick it to have them show as finished, as they used to. |
| **Start with Windows** | Off | Starts the app when you sign in. |
| **Check for new versions** | On | Asks GitHub for the latest release when the app starts and once a day after that. If there's a newer one, the menu shows **Version X is available**, which opens its page. If **Notify when ready** is on, you also get one notification about it. Nothing about you or your sessions is sent. |

### If something looks wrong

The app carries on when it can't read something, and notes the problem in
`%LocalAppData%\AgentMonitor\problems.log`. To see it, right-click the icon and choose
**Open problem log**. The item is greyed out if there haven't been any problems.

Claude Code and Codex can change their files at any time, so this is the first place to
look if a session is missing or shows the wrong status.

### Moving the app

Hooks and **Start with Windows** both store the app's full path. After moving the
folder, run the app from its new location and choose **Install hooks** again, which
replaces the old ones. If **Start with Windows** is on, open **Settings…** and press **OK**,
which updates the path it starts from.

### Uninstall

1. Choose **Precise mode (hooks) > Remove hooks**. Otherwise, Claude Code will keep
   trying to run a program that no longer exists.
2. In **Settings…**, untick **Start with Windows** and press **OK**.
3. Choose **Exit** and delete the app's folder.

These files may be left behind, and you can delete them:

- `%USERPROFILE%\.claude\agent-monitor`: session status files from precise mode.
- `%USERPROFILE%\.claude\settings.json.bak`: the settings backup.
- `%AppData%\AgentMonitor`: the app's saved settings.
- `%LocalAppData%\AgentMonitor`: the problem log.

---

# Technical notes

The rest of this document is for anyone building or extending the app.

## Building from source

You need Windows and the .NET 10 SDK.

```sh
dotnet build -c Release
dotnet run --project src/AgentMonitor.Tray -c Release
dotnet test
```

## Projects

| Project | Target | Purpose |
|---|---|---|
| `AgentMonitor.Core` | `net10.0` | Shared session model, `ISessionProvider` and `StatusAggregator`. Contains nothing specific to a tool or OS. |
| `AgentMonitor.Providers.ClaudeCode` | `net10.0` | Reads Claude Code's session registry, transcripts and hook markers. |
| `AgentMonitor.Providers.Codex` | `net10.0` | Reads the Codex desktop app's thread database and rollout logs. |
| `AgentMonitor.HookSink` | `net10.0` | Small executable run by Claude Code hooks. Writes a status file for each session. |
| `AgentMonitor.Tray` | `net10.0-windows` | WinForms app: icon, polling, menu, session list, notifications, attention tracking and the hook installer. |
| `tests/AgentMonitor.Tests` | `net10.0` | xUnit tests for status logic, both providers, the hook installer and settings. |

`tools/smoke` is a console app outside the solution. It prints what both providers can
see on your machine and checks the hook interpreter against a running `claude` process.

Each provider keeps its knowledge of the tool's file formats in its `Internal/` folder.
These formats are undocumented and can change, so this limits what a change can break.

Anything that's caught and ignored should be passed to `Problems.Report` if it could mean
a format has changed. Each kind of problem is logged once per run. Set `mayBeTemporary`
for errors that happen in normal use, such as a locked file, and they're only logged if
the same file fails on three polls in quick succession.

## Claude Code status

Claude Code's files are read from `~/.claude`, or from `CLAUDE_CONFIG_DIR` if it's set.
The formats described here are from Claude Code 2.1.x.

- `sessions/<PID>.json` is written for each running session, from both the CLI and the
  desktop app. It provides the session list. The app keeps interactive sessions whose
  PID still belongs to a `claude` process, which filters out stale files and reused PIDs.
- `projects/<slug>/<sessionId>.jsonl` is the session transcript, used to work out status.

### From the registry

Recent versions of Claude Code keep a `status` in the registry file. When it's there,
it's used whether or not hooks are installed:

| `status` | Result |
|---|---|
| `busy` | Working |
| `waiting` | Blocked, with the reason from `waitingFor` |
| `idle` | Awaiting you (finished), or idle if the session hasn't had a turn yet |
| `shell` | As `idle`, but a background command is still running |

Finished sessions are dated by their last assistant record rather than by
`statusUpdatedAt`, so reopening an old session doesn't turn the icon green.

The registry also provides the session's name, which is used as its title unless Claude
Code generated it. Otherwise the title is the working directory's name.

The next two sections only apply to sessions with no `status`, or one we don't recognise.

### Without hooks

Status comes from the transcript's last assistant record and last write time, checked
in this order:

| Condition | Status |
|---|---|
| The last assistant record has `stop_reason: end_turn` | Awaiting you (finished) |
| The file was written in the last 6 seconds | Working |
| The file hasn't been written for 30 seconds or more | Awaiting you (idle) |
| Anything else | Working |

The third rule is a guess. A session waiting at a permission prompt and a session
running a long tool look the same in the transcript, since both stop at a `tool_use`
record.

### With hooks

Precise mode registers `AgentMonitor.HookSink.exe` for four events. It writes a file
per session to `agent-monitor/status/` under the Claude config directory.

| Hook event | Result |
|---|---|
| `UserPromptSubmit` | Working |
| `Stop` | Awaiting you (finished) |
| `Notification` | Blocked if `notification_type` is `permission_prompt`, `elicitation_dialog` or `elicitation_url_dialog`, otherwise awaiting you |
| `SessionEnd` | Status file deleted |

There are no per-tool hooks, so the overhead stays low.

Claude Code also sends a `Notification` with `idle_prompt` a minute after a turn finishes
if you haven't typed, which is why the type matters. Older versions don't send a type, and
those notifications count as awaiting you.

`SessionEnd` doesn't always run, for example if a session is killed. When the app starts,
it deletes status files that are over a week old, unless their session is still open.

If the transcript has an assistant record from more than 2 seconds after a `Stop` or
`Notification`, the session has resumed, for example because you approved a tool, and it's reported as
working. Sessions with no status file use the transcript rules above.

A registry record can also carry an explicit `tempo` (`active`, `idle` or `blocked`),
as daemon-backed sessions do, and `blocked` reads as blocked. This takes priority over everything else.

`RegistryStatusInterpreter`, `HookStatusInterpreter` and `HeuristicStatusInterpreter`
implement this logic behind `ISessionStatusInterpreter`.

## Codex status

Codex's files are read from `~/.codex`, or from `CODEX_HOME` if it's set.

Status comes from the rollout logs at `sessions/YYYY/MM/DD/rollout-*.jsonl`, which
record turn events explicitly. Only the last turn-lifecycle event counts: `task_started`,
`task_complete`, `turn_aborted` or an approval request. Other events, such as
`token_count`, are ignored. During a turn, tool calls that need your approval count too.

| Condition | Status |
|---|---|
| The last turn-lifecycle event is `task_complete` | Awaiting you (finished) |
| The last turn-lifecycle event is `turn_aborted`, because it hit its budget limit | Awaiting you |
| The last turn-lifecycle event is `turn_aborted`, for any other reason | Idle (interrupted) |
| The last turn-lifecycle event is an approval request | Blocked (needs approval) |
| A tool call that needs your approval was made at least 3 seconds ago and has no result | Blocked (needs approval) |
| The last turn-lifecycle event is `task_started`, or there's a record from the last 6 seconds | Working |
| Anything else | Unknown |

Current versions of Codex leave approval requests out of the log, so the approval event rule
only applies if a version writes them. Instead, we look for calls to `request_permissions`,
and commands with `sandbox_permissions` set to `require_escalated`. A call is answered when
there's an output record with the same `call_id`. Calls are ignored if the turn's
`approvals_reviewer` isn't `user`, because Codex is reviewing them itself.

A `PermissionRequest` hook wouldn't do better. It doesn't run for `request_permissions`,
which the desktop app uses, and no hook runs at the moment you approve a command.

Times come from the log's own records, because the file's write time can be much earlier
than the end of the turn.

Sessions are found in one of two ways:

- **Desktop app database (preferred).** If `state_5.sqlite` exists, its `threads` table
  provides thread titles, an archived flag and the time of the last turn's start, and
  points to the rollout files. The app is using this database, so we query a copy of it and its WAL.
- **File scan (fallback).** Otherwise, the provider looks through `sessions/` for
  recently modified logs and names each session after its working directory.

Both look back a day, so that a long turn isn't missed, and then the log shows how recent
each session really is. They only run every five seconds, because they're slow, but the
logs of the sessions they found are checked every second. Only what's been added to a log
is read.

A log's first record names the program that started the session, and only the desktop app's
own sessions get a link.

Threads that have no local rollout file, such as cloud threads, aren't monitored. Neither
are old ones that Codex has compressed to `.jsonl.zst`.

Codex has no per-session process registry, which has two consequences:

- A session is only listed if it was active in the last 15 minutes, or blocked in the last
  four hours, and a `codex` process is running. Other sessions drop off the list after
  that, even if they're still open.
- Sessions have no process ID, so focusing a window can't clear their red or green status.

## Choosing the icon colour

Providers report each session's raw status. `AttentionTracker` lives in the tray app,
because it depends on window focus and elapsed time, and it picks the colour:

- **Red:** a session is `Blocked` and hasn't been acknowledged. There's no time limit.
- **Green:** no session qualifies for red, and a session is `AwaitingInput`, started
  waiting less than 5 minutes ago, and hasn't been acknowledged.
- **Amber:** no session qualifies for red or green, and at least one is `Working`.
- **Grey:** everything else.

A session counts as acknowledged when the foreground window's process is on the same
parent/child chain as the session's process, and no other session is on that chain.
Windows exposes no per-tab signal, so a window hosting several sessions can't acknowledge
any of them. If it could, a background tab finishing would be cleared just because the
app happened to be in front. See `ForegroundWindow`.

A session that goes between `Blocked` and `AwaitingInput` without being seen to work in
between is treated as news, and notifies you again even if you'd acknowledged it.

The aggregator keeps `Blocked` sessions in the list however long ago they stopped, as it
does for `Working` ones.

## Adding a provider

1. Implement `ISessionProvider`. `GetSessions()` runs every second on a background thread,
   never twice at once, so it should be cheap and shouldn't throw. Map the tool's states onto `SessionStatus`, and set `LastActivity`
   to the time the session entered its current state.
2. Add the provider to the list in the `TrayApplicationContext` constructor.

Nothing else needs to change. `AgentMonitor.Providers.Codex` is a good example to follow.

## Versioning

`Directory.Build.props` sets the base version and adds the short git commit, giving a
version like `0.1.0+ab12cd34`. The About box shows this. Release builds take the version
number from the git tag.

## CI and releases

CI (`.github/workflows/ci.yml`) builds and tests on x64 and ARM64 Windows for every pull
request and every push to `main`.

It also publishes the app and runs `tools/check-publish.ps1`, which checks that the files
are for the right processor, that the hook sink writes a status file, and that the tray app
starts and keeps running. Nothing checks the icon, notifications or opening windows, so
those need trying by hand.

Pushing a `v*` tag runs `.github/workflows/release.yml`. It does the same checks on
framework-dependent `win-x64` and `win-arm64` builds of the tray app and hook sink, and
zips each one. If both pass, it creates a GitHub release with the two zips.

```sh
git tag v0.2.0
git push origin v0.2.0
```
