# Installing and updating Yawble Agent

This is an internal contract, for people who work on Yawble's code. To use Yawble Agent, read
[Yawble Agent](yawble-agent.md).

The app installs and updates `yawble-agent` itself, in the core, from Yawble Cloud's release list. Nothing opens a
terminal and nothing runs a script: the core downloads one binary, checks it, and moves it into place. Every other
agent CLI is still installed and updated by its maker's own command in a visible terminal ([features.md](features.md)).

Code: `core/src/Yawble.Core/Agents/YawbleAgentInstaller.cs` (download, checks, placing) and
`core/src/Yawble.Core/Agents/YawbleAgentManifest.cs` (the release list's parser, the only code that reads its shape).
The RPCs are in `core/src/Yawble.Core/Agents/AgentInfoRpc.cs`.

## The release list

`GET https://cloud.yawble.ai/api/agent/releases/latest` (the site is injectable; tests use a fake handler and never
reach the network).

**Shape.** This is the list yawble-agent's release publishes. All reading of it is in `YawbleAgentManifest.Parse`.

```json
{
  "version": "2026.12.09.4",
  "date": "2026-12-09",
  "assets": [
    { "os": "windows", "arch": "amd64", "file": "yawble-agent-2026.12.09.4-windows-amd64.exe", "sha256": "<64 hex>", "size": 20572480 },
    { "os": "linux",   "arch": "amd64", "file": "yawble-agent-2026.12.09.4-linux-amd64",       "sha256": "<64 hex>", "size": 19964064 },
    { "os": "darwin",  "arch": "arm64", "file": "yawble-agent-2026.12.09.4-darwin-arm64",      "sha256": "<64 hex>", "size": 19009456 }
  ]
}
```

- `version` is required: digits and dots (`2026.12.09.1`), an optional leading `v` and suffix. Without it the list is
  unreadable.
- `assets` is required (an array). An entry needs `os` and `arch` (read trimmed, any letter case); an entry without
  them, or not an object, is skipped. Unknown fields are ignored. The first entry for this computer's OS and
  architecture is used.
- `os` and `arch` use Go's names and are read as the app's: `darwin` is macOS, `amd64` (or `x86_64`) is x64,
  `aarch64` is arm64. `windows`, `linux` and `arm64` are read as they are.
- The download is the entry's `url` when it has one, otherwise its `file` under the site's `/agent/download/`, for
  example `https://cloud.yawble.ai/agent/download/yawble-agent-2026.12.09.4-windows-amd64.exe`. A `file` that is not a
  plain file name (a path, `..`, a query, a space) gives no download, and the installer refuses that entry.
- The list is read with a 30 s limit and at most 1 MB.

## What an install or update does

1. Reads the release list (always fresh for an install or update).
2. Picks the asset for this computer: `windows`, `macos` or `linux`, and `x64` or `arm64`.
3. Refuses, before downloading anything, an asset whose `url` is not an absolute `https://` address, whose `sha256` is
   not 64 hex characters (either case), or whose `size` is not a whole number above 0.
4. Downloads to a temporary file `.yawble-agent-<random>.download` in the target folder (10 minute limit). A redirect
   must stay on https. A Content-Length other than `size`, or a body longer or shorter than `size`, is refused; then
   the SHA-256 of what arrived must equal `sha256`.
5. Off Windows: the temporary file gets mode 755, and on macOS the `com.apple.quarantine` attribute is dropped.
6. Moves it into place in one rename, at the layout the detector already looks in first:
   - Windows: `%LOCALAPPDATA%\Programs\yawble-agent\yawble-agent.exe`
   - macOS and Linux: `~/.local/bin/yawble-agent`

   On Windows a binary already there (it may be running) is renamed aside to `yawble-agent.exe.old-<random>` first,
   then removed when it can be; one still running is removed by the next install or update.

Any refusal or failure deletes the temporary file and leaves the installed binary as it was. One install or update
runs at a time.

**Update rule.** `agents.update` replaces the binary only when the release list's version is newer than the detected
one: the first run of digits and dots in each (`2026.12.09.1+dev.abc` reads `2026.12.09.1`) compared part by part as
numbers, a missing part as 0. An installed version the app could not read counts as older. Only the copy at the
path above is updated; a yawble-agent found anywhere else is the person's own and is refused.

Runs still start yawble-agent with `YAWBLE_AGENT_NO_UPDATE=1`: it never updates itself.

## The RPCs (the contract the shell builds on)

Permission for `agents.install` and `agents.update` is unchanged from `agents.install`: the person in the window, or a
Cloud Link viewer with full access; anyone else gets `forbidden` (a Workgroup Visitor gets the read-only refusal).
Both are audited.

### `agents.install` `{cli: "yawble-agent"}`

```json
{ "installed": true, "version": "2026.12.09.1", "path": "C:\\Users\\me\\AppData\\Local\\Programs\\yawble-agent\\yawble-agent.exe" }
```

`version` is the release list's version just installed; `path` is where it is. Other CLIs keep the terminal answer
`{ "opened": true, "command": [...] }`.

### `agents.update` `{cli: "yawble-agent"}`

```json
{ "updated": true, "version": "2026.12.09.1", "path": "..." }
```

`updated: false` means it was already the newest: then `version` is the installed (detected) version and nothing was
downloaded. Any other `cli` is refused (`unavailable`: use Check for updates for it).

### `agents.versionStatus` `{cli: "yawble-agent"}`

Its usual `{cli, detected, lastRun, changed}` plus `latest` (the release list's version, `null` when it cannot be
read; reused for 10 minutes) and `updateAvailable` (`detected` and `latest` both known and `latest` newer). Other CLIs'
answers are unchanged.

### `agents.checkForUpdates` `{cli: "yawble-agent"}`

No terminal: `{ "opened": false, "command": [], "latest": "2026.12.09.1", "updateAvailable": true }`, from a fresh read
of the release list. `agents.update` does the update.

### Errors

Every refusal is `RpcException` code `unavailable` with one plain sentence:

| When | Message |
| --- | --- |
| already installed (install) | `yawble-agent is already installed (<path>); use Update` |
| not installed (update) | `Yawble Agent is not installed on this computer; use Install.` |
| installed elsewhere (update) | `Yawble Agent at <path> was not installed by the app; update it where you installed it.` |
| release list unreadable | `Yawble Cloud's release list for Yawble Agent could not be read; nothing was installed.` |
| no build for this computer | `Yawble Cloud has no Yawble Agent build for this computer (<os> <arch>); nothing was installed.` |
| url not https | `Yawble Cloud's release list gives a download address that is not https; nothing was installed.` |
| no or bad sha256 | `Yawble Cloud's release list gives no checksum for the download; nothing was installed.` |
| no or bad size | `Yawble Cloud's release list gives no size for the download; nothing was installed.` |
| redirected to http | `The download was sent to an address that is not https; nothing was installed.` |
| wrong size | `The download was not the size Yawble Cloud's release list gives; nothing was installed.` |
| checksum mismatch | `The download did not match its checksum; nothing was installed.` |
| HTTP error on the download | `The download failed (HTTP <code>); nothing was installed.` |
| network error on the download | `The download failed; nothing was installed.` |
| target folder cannot be made | `The folder <folder> could not be made (<reason>); nothing was installed.` |
| target cannot be written | `The new Yawble Agent could not be put at <path> (<reason>); nothing was installed.` |

For `agents.update` the sentences end `nothing was updated.`; for `agents.checkForUpdates` the unreadable list ends
`nothing was checked.`
