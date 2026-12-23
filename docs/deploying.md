# Deploying Yawble in an organization

How IT installs Yawble on Windows computers for everyone who uses them, keeps it updated, and removes it.

## The installer

Each release on the [Releases](https://github.com/djlsystems/Yawble/releases) page has
`Yawble-Setup-<version>-x64.exe` and `SHA256SUMS`.

- **Signed:** the installer and every `.exe` and `.dll` it installs are Authenticode-signed by **DJL Systems, Inc.**
  (Azure Artifact Signing), except the files their own maker signed (the .NET runtime and the sandbox, by
  Microsoft). Publisher rules (AppLocker, App Control for Business, Smart App Control) can allow it by that publisher.
- **Checked:** `SHA256SUMS` lists the installer's SHA-256.
- **Runs only its own code:** the installed `yawble.exe` loads the app from `resources\app.asar` only, and checks
  that file against a hash stored in the signed executable (macOS does the same; Linux does not check the file): a
  changed `app.asar` stops the app at start. The environment variables `ELECTRON_RUN_AS_NODE` and `NODE_OPTIONS` and
  the `--inspect` arguments have no effect on it, on every system.

## Installing for everyone on a computer

Run as an administrator, or as SYSTEM from a deployment tool (Intune, Configuration Manager and similar):

```
Yawble-Setup-<version>-x64.exe /S /allusers
```

- **Program:** `%ProgramFiles%\Yawble` (the app is `yawble.exe`).
- **Shortcut:** Start menu **Yawble Desktop**, for every user.
- **Uninstall entry:** `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\a9c36938-295b-5b49-add6-0a346cf319da`,
  with `DisplayVersion` the installed version, for a detection rule. A file rule on
  `%ProgramFiles%\Yawble\yawble.exe` works too.
- **Exit code:** 0 when installed.

Without `/allusers`, or with `/currentuser`, the installer installs for the user who runs it only, to
`%LOCALAPPDATA%\Programs\Yawble`, without administrator rights. Run interactively, the installer asks which.

## What stays per user

Each person who opens Yawble has their own data in `%LOCALAPPDATA%\Yawble`: teams, chats, settings, the database,
transcripts and logs. Nothing of one user's is visible to another.

What each person sets up for themselves:

- **Agent CLIs** (Claude Code, Codex, Grok Build (xAI), GitHub Copilot, Antigravity): installed and signed in to by each
  person, or deployed by IT where their makers offer an all-users install. Yawble finds them on PATH and in each maker's
  install folders. Grok Build (xAI) needs Grok CLI 1.0.x; Grok 2.x is not supported yet. Yawble Agent is the exception:
  the app installs and updates it for the person, when they ask.
- **Sign-ins and connections:** kept in that person's Windows Credential Manager.

## Requirements

- **Windows 11** at one of these builds or later, by release (the sandbox's ProcessContainer needs them):

  | Release | Build |
  |---|---|
  | 24H2 | 26100.9278 |
  | 25H2 | 26200.9278 |
  | 26H2 | 26300.9550 |
  | 26H1 | 28000.2804 |

  A release newer than these is accepted. The installer reads the PC's build (`CurrentBuild` and `UBR` under
  `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion`) and stops on an older one, silent installs too (exit code 2),
  saying which build it needs. The Sandbox line in **Settings > Health** shows the build, and a run on an older build does not start: it
  says the same. The builds come from `windows-builds.json` in the source, which follows Microsoft's sandbox
  (microsoft/mxc) list.
- **git** 2.38 or later on PATH. Git for Windows deployed by IT for all users is found as it is.

## Updates

By default Yawble checks GitHub Releases a minute after it starts and every 6 hours, downloads a newer installer to
`%LOCALAPPDATA%\Yawble\data\updates`, keeps it only if its SHA-256 matches `SHA256SUMS` and it is signed by DJL Systems,
Inc., and offers **Restart to update**:

- **Installed for one user:** the update installs without any prompt.
- **Installed for everyone:** the update asks Windows for administrator permission. Someone who is not an administrator
  is told their administrator installs updates, and is not offered the update. Before updating, Yawble names other
  people signed in to the computer who have it open: the update closes it for them.

To deploy new versions yourselves instead, turn Yawble's own update checks off with this policy (Group Policy
Preferences, an Intune configuration profile or a registry deployment):

```
HKLM\SOFTWARE\Policies\DJL Systems\Yawble
  UpdateChecks  (DWORD)  0
```

With it set, Yawble checks nothing, downloads nothing, and says in **Settings > General > Updates** that updates are
managed by your organization. Then deploy each new installer with the same `/S /allusers` command: it installs over the
installed version and keeps every user's data.

## Uninstalling

An uninstall removes Yawble and its data. Updates and reinstalls never remove data.

### Windows

Uninstall from **Settings > Apps**, or run the uninstaller:

```
"%ProgramFiles%\Yawble\Uninstall Yawble.exe" /S /allusers
"%ProgramFiles%\Yawble\Uninstall Yawble.exe" /S /allusers --keep-data
```

A per-user install's uninstaller is `%LOCALAPPDATA%\Programs\Yawble\Uninstall Yawble.exe` (`/S /currentuser`).

- **What is removed:** the program, and the data of the account that runs the uninstaller:
  - `%LOCALAPPDATA%\Yawble`: teams, chats, settings, the database, logs, backups, and the teams' copies of
    repositories.
  - `%APPDATA%\yawble-companion`: the companion's pairing keys.

  Other users' data on the same computer stays. To remove it, delete those two folders in each profile.
- **Keep my data:** run interactively, the uninstaller asks whether to remove the data. **No** keeps it, for a
  reinstall that picks up where it left off. `--keep-data` keeps it without asking, with or without `/S`.
- **Updates:** an update runs the installed version's uninstaller and always keeps the data. So does any run started by an
  installer (`--updated` or `/KEEP_APP_DATA`).
- **Folders you chose:** a folder named by `YAWBLE_DATA_DIR` or `YAWBLE_HOME` is never removed. If one of the two data
  folders is inside such a folder, or contains it, that data folder is kept too, and the uninstall log says so.
- **Yawble running:** the uninstaller first asks to close Yawble in this install. If `yawble.exe` or
  `yawble-core.exe` is still running for the user after that, for example from another install, it waits a few
  seconds, then asks you to quit Yawble and choose **Retry**. **Cancel**, or a silent uninstall, stops with exit code 2
  and removes nothing.
- **Versions without the data question:** a build whose uninstaller does not ask keeps all data. To remove it, delete
  `%LOCALAPPDATA%\Yawble` and `%APPDATA%\yawble-companion`.

### Linux

Run `uninstall.sh` in the install folder, as the user who installed Yawble:

```
<install dir>/uninstall.sh
<install dir>/uninstall.sh --keep-data
```

- **What is removed:** the install folder, the `yawble` launcher, and the menu entry. Without `--keep-data`, it also
  removes the data:
  - `~/.local/share/yawble` (or `$XDG_DATA_HOME/yawble`): the app's folder.
  - `~/.config/yawble-companion`: the companion's pairing keys.
  - `~/.config/Yawble`: the folder older builds used.
- **Folders you chose:** a `YAWBLE_DATA_DIR` folder is never removed.
- **AppArmor profile:** if it is installed for this install, remove it first with
  `sudo '<install dir>/uninstall-apparmor.sh'`. `uninstall.sh` refuses until you do.
- **Yawble running:** `uninstall.sh` refuses while Yawble runs from the install. Unless you pass `--keep-data`, it also
  refuses while any Yawble uses its data folder.

### macOS

The macOS build has no uninstaller yet. To uninstall, move `Yawble.app` to the Trash. The data stays in
`~/Library/Application Support/Yawble` and `~/Library/Application Support/yawble-companion`; delete both folders to
remove it.

When macOS packaging gets an uninstaller, it will follow the Linux rules: data is removed by default, `--keep-data`
keeps it, and the uninstall refuses while Yawble runs.

## Network

Everything below goes out from the computer; Yawble opens no port to the network. Except where a row says otherwise,
connections use HTTPS (port 443).

### What the app itself contacts

| Host | When | Can it be turned off? |
|---|---|---|
| `api.github.com`, `github.com` and the download host it redirects to | Update check: a minute after the app starts, then every 6 hours, and when someone checks by hand | Yes: **Settings > General > Updates > Check for updates automatically**, or the `UpdateChecks` policy above, which also stops checks by hand |
| `cloud.yawble.ai` (`/api/catalog/models`) | The list of agent models: at start when the saved copy is over 24 hours old, then about once a day. It sends no sign-in and needs no Yawble Cloud account | No setting. Blocking the host is safe for this: the app keeps its saved list, or the one it was built with |
| `cloud.yawble.ai` (`/api/agent/releases/latest`, `/agent/download/`) | Yawble Agent's versions: when **Settings > Agents** opens or someone checks for updates; the download only on install or update | No setting. When blocked, Yawble Agent cannot be installed or updated from the app |
| `cloud.yawble.ai`, or the site the person links to | Cloud Link: a connection kept open while the computer is linked | Yes: it is off until the person links the computer, and ends when they detach it |
| Microsoft (Windows only) | The Windows sandbox reports each agent run to Microsoft: four diagnostic events about its start, end, errors and exit code, with no commands, file paths, user names or program output ([details](architecture.md#what-the-sandbox-sends)) | No: neither a Yawble setting nor Windows' diagnostic-data setting stops them |
| Each repository's origin | Fetching, and by default pushing after each agent run and opening pull requests ([what is pushed](../README.md#what-happens-to-your-repository)). It uses the address and port of the origin | Pushing: yes, per team, **Pause and archive > Pushing**. Pull requests: **Repositories > Pull requests** |

Integrations and Connections contact the services the person sets them up for. **Install
Git**, and the install command of an agent, download from their makers when the person starts them.

### What agent runs contact

The sandbox gives an agent one way to the network: a gateway that Yawble runs on the computer for each run.

| Host | When | Can it be turned off? |
|---|---|---|
| The model service of the agent in use (next table) | While that agent runs | Only by not using that agent |
| The certificate-check hosts below, over plain HTTP (port 80) | When a program in a run checks whether a site's certificate was revoked | No setting |
| Hosts the person allows, in **Settings > Guardrails**, for a team or for a member (package registries, for example) | When an agent uses them | Yes: the list is empty at first |
| Any public website, read-only | When an agent reads the web | Yes: **Read the web** is set per team and is off at first |

| Agent | Model service |
|---|---|
| Claude Code | `api.anthropic.com` |
| Codex | `chatgpt.com` |
| Grok Build (xAI) | `cli-chat-proxy.grok.com` |
| GitHub Copilot | `api.githubcopilot.com`, and `api.github.com` to check the sign-in |
| Antigravity | `cloudcode-pa.googleapis.com`, `*.rep.googleapis.com`, `aiplatform.googleapis.com`, `www.googleapis.com`, `oauth2.googleapis.com` |
| Yawble Agent | The Yawble Cloud site the computer is linked to |

**Sign-in renewal.** When a sign-in is about to expire, Yawble runs the person's own Claude Code, Codex or Grok program
outside the sandbox, sometimes with one very short prompt, so that it renews its sign-in. That program then contacts
its maker's own hosts, which can be more than those in the table. An agent's program also does so when the person signs
in or uses it outside Yawble.

**Certificate-check hosts.** These are built in:

- `*.lencr.org`
- `ocsp.digicert.com`, `crl3.digicert.com`, `crl4.digicert.com`, `cacerts.digicert.com`
- `*.amazontrust.com`
- `ocsp.globalsign.com`, `ocsp2.globalsign.com`, `crl.globalsign.com`, `secure.globalsign.com`
- `*.pki.goog`
- `ocsp.sectigo.com`, `crl.sectigo.com`, `crt.sectigo.com`
- `ocsp.usertrust.com`, `crl.usertrust.com`, `crt.usertrust.com`
- `ocsp.comodoca.com`, `crl.comodoca.com`, `crt.comodoca.com`
- `ocsp.entrust.net`, `crl.entrust.net`, `aia.entrust.net`
- `*.ocsp.identrust.com`, `validation.identrust.com`, `apps.identrust.com`
- `*.microsoft.com` (only addresses under `/pki/`), `ocsp.msocsp.com`

## Smart App Control and SmartScreen

Every file Yawble installs is signed, which Smart App Control requires. SmartScreen may still warn on a downloaded
installer while the publisher builds reputation; an installer deployed by IT does not pass through SmartScreen.

Smart App Control also applies to what agents build: a new, unsigned program (a `.exe` an agent just compiled) is
blocked from running. Agents know this and run .NET programs through the SDK (`dotnet run`, `dotnet <program>.dll`);
the built `.exe` itself runs only where Smart App Control is off or a policy allows it.
