<p align="center">
  <a href="https://yawble.ai">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-dark.png">
      <img src="docs/images/logo.png" alt="Yawble" width="420">
    </picture>
  </a>
</p>

<p align="center"><b>Your AI agents don't care if you can't keep up. Yawble makes you their boss.</b></p>

<p align="center">
  <a href="https://yawble.ai">yawble.ai</a> ·
  <a href="https://yawble.ai/download">Download</a> ·
  <a href="https://yawble.ai/get-started">Get started</a> ·
  <a href="https://cloud.yawble.ai">Cloud</a> ·
  <a href="https://www.youtube.com/@Yawble">YouTube</a> ·
  <a href="https://x.com/_Yawble">X</a>
</p>

# Yawble

Yawble is a desktop app that runs teams of AI coding agents on your own computer. You describe the work. A Manager,
itself an agent, splits it between the other agents on the team, and each of them works on its own branch of your
repository. You review the result and merge it.

Every agent run happens inside its own sandbox: a fenced-off space where the agent can use only its own folders, plus
the folders and websites you allow. What an agent reads there can be sent to the company behind its model, under your
own account with that company.

## What you get

- **Teams.** A Manager and members. Each has its own agent, model and instructions, so different agents work side by
  side in one team.
- **Concierge.** A chat that sees the whole app: it answers questions, recommends, and makes changes when you ask.
- **Kanban board, Backlog and Documents.** Follow the work, hand backlog items to a team, and share documents with it.
- **Integrations.** Give agents your own command-line tools, MCP servers, APIs and website logins, under approval rules
  you set.
- **Scripts.** Steps that repeat become a script: a small JavaScript program that runs them the same way every time, a
  deterministic workflow. It runs in its team's sandbox and can ask an agent for the parts that need judgment.
- **Triggers.** Start an agent or a script on an interval, on a schedule, when files change, or when an integration
  sees something new.
- **Guardrails.** Rules for each member: which files and websites it may use, how long a run may take, and how much disk
  it may fill. A guardrail check tests the sandbox from the inside. A run has no memory, CPU or process limit of its
  own; instead, a new run waits until there is memory for it ([Run limits](docs/run-limits.md)).

## What happens to your repository

A team works on a folder on your computer, or on a clone of any git repository: GitHub, GitLab, Bitbucket, Azure DevOps
or your own server. Each member has its own clone and its own branch, and the team has a branch where the work comes
together.

**If the repository has an origin (a remote server), Yawble pushes to it by default, without asking each time:**

- **After each agent run** it pushes the team's branches (`team/<team>` and `members/<team>/<name>`), with your own git
  sign-in. If you gave the team a folder of yours, any other local branch in it with commits the origin lacks is pushed
  too.
- **After a finished piece of work** it opens a pull request from the team branch. This works for GitHub, GitLab and
  Azure DevOps, through your own `gh`, `glab` or `az`, installed and signed in. Anywhere else the branches are pushed and
  you open the pull request yourself.
- **Once a team branch or member branch is merged** it deletes that branch on the origin.

**What it never does by itself:** force-push over your commits, merge a pull request, or push `main`, `master` or the
branch the team started from. The one exception is the **Never** setting below.

**To change it,** open the team's settings:

| Setting | What it does |
|---|---|
| **Pause and archive > Pushing** | Turn it off and nothing is pushed after a run: the work stays on this computer until you push it. |
| **Repositories > Pull requests** | Set it to **Never** and no pull request is opened. The team then merges into the base branch itself, and Yawble also pushes the main repository's base branch (never forced). |

A repository with no origin keeps every branch on your computer.

## Agents and systems

Yawble runs agents you installed and signed in to yourself. It does not ship, pin or update them. The one exception is
Yawble Agent, which the app can install and update for you.

| Agent | Windows | macOS | Linux | Where your sign-in is during a run |
|---|---|---|---|---|
| Claude Code | Yes | Yes | Yes | Outside the sandbox |
| Codex | Yes | Yes | Yes | Outside the sandbox |
| Grok Build (xAI) | Yes | Yes | Yes | Outside the sandbox |
| GitHub Copilot | Yes | No | No | Outside the sandbox |
| Antigravity | Yes | No | No | Copied into the sandbox, where the agent can read it; removed when the run ends |
| Yawble Agent | Yes | Yes | Yes | No sign-in of its own: it uses this computer's link to Yawble Cloud, kept outside the sandbox |

- **Grok Build (xAI)** needs Grok CLI 1.0.x, installed with xAI's own installer. Grok 2.x is not supported yet.
- **Yawble Agent** needs this computer linked to [Yawble Cloud](https://cloud.yawble.ai), which bills its model use to
  your organization ([Yawble Agent](docs/yawble-agent.md)).

## Requirements

- One of these systems:
  - **Windows 11** 24H2 (build 26100.9278) or later. Newer Windows releases have their own minimum build, listed in
    [Deploying Yawble](docs/deploying.md#requirements); the installer checks it.
  - **macOS 15** or later, on Apple silicon.
  - **Linux** (x64) with bubblewrap 0.5.0 or later and slirp4netns. Yawble checks that both are there, not which version.
- At least one agent from the table above, installed and signed in.
- `git` 2.38 or later. When it is missing or too old the window says so. On Windows with winget, its **Install Git**
  button installs Git for everyone on the computer, so Windows asks for permission.
- For scripts only: Node.js 22 or later.

## Install

Get the file for your system from [yawble.ai/download](https://yawble.ai/download) or this repository's
[Releases](https://github.com/djlsystems/Yawble/releases) page.

- **Windows:** run `Yawble-Setup-<version>-x64.exe`. It installs for you only, with no administrator rights, or for
  everyone on the computer if you choose. It is signed. IT departments: see
  [Deploying Yawble in an organization](docs/deploying.md).
- **macOS:** open `Yawble-<version>-mac-arm64.dmg` and drag Yawble to Applications. It is signed and notarized.
- **Linux:**
  1. Install the two tools the sandbox needs. On Debian and Ubuntu: `sudo apt install bubblewrap slirp4netns`.
  2. Unpack `yawble-<version>-linux-x64.tar.gz` and run its `install.sh`. It needs no root and installs to
     `~/.local/opt/yawble`.
  3. On Ubuntu 24.04 and later, also run this once, or no agent can start:
     `sudo ~/.local/opt/yawble/install-apparmor.sh`. Ubuntu blocks a feature the sandbox needs; this allows it for
     Yawble only. `install.sh` tells you when your system needs it, with the exact command.

Each release also lists its files' checksums: `SHA256SUMS` (Windows), `SHA256SUMS-mac` and `SHA256SUMS-linux`, the last two
with a signature file (`.sig`).

**First steps:** open **Settings > Agents** to see which agents Yawble found and whether they are signed in. Then create a
team, choose its repository, and tell the Manager what you want.

### Updates

Yawble looks for a new version on GitHub (**Settings > General > Updates**), downloads it, checks it, and offers
**Restart to update**. On macOS the app must be in an Applications folder you can change, and on Linux it must be an
install you can change, such as the default one. Otherwise you get a link to the release page.

### Your data, and uninstalling

| System | Where Yawble keeps its data |
|---|---|
| Windows | `%LOCALAPPDATA%\Yawble` |
| macOS | `~/Library/Application Support/Yawble` |
| Linux | `~/.local/share/yawble` |

**Uninstalling removes this data by default on Windows and Linux:** teams, chats, settings, backups and the teams' copies
of your repositories.

- **Windows:** the uninstaller asks first; answer **No** to keep the data. A silent uninstall does not ask: add
  `--keep-data` to keep it.
- **Linux:** `uninstall.sh` does not ask. Run `uninstall.sh --keep-data` to keep the data.
- **macOS:** there is no uninstaller. Moving the app to the Trash leaves the data where it is.

## yawble-companion

`yawble-companion` is installed with the app, in `resources/bin/`. It lets another program on the same computer, such as
Claude Code, see and work with your teams, as an MCP server or from the command line (`yawble-companion help`). It talks
only to the app running on this computer, and nothing of it is reachable over the Cloud Link.

1. **Pair** once per program, with the app running:

   ```bash
   "<install>\resources\bin\yawble-companion.exe" pair --name claude-code --level act
   ```

   The terminal and the Yawble window show the same 6-character code. Approve in the window only when they match.

2. **Add it to Claude Code.** **Settings > Companion** shows the exact command with a Copy button:

   ```bash
   claude mcp add --scope user yawble -- "<install>\resources\bin\yawble-companion.exe" --client claude-code mcp
   ```

   You can pair several programs, each with its own name and level. Each starts the MCP server with its own name:
   `yawble-companion --client <name> mcp`. Once two are paired, a start that names no program is refused.

Each level includes the ones before it:

| Level | What the program may do |
|---|---|
| `read` | See status, activity, documents, backlog, board and git state |
| `act` | Also tell a team what to do, answer its questions, and edit the backlog and board |
| `destructive` | Also ask to push, merge, delete, restore and make other changes. Each one waits until you approve its exact plan in the window; if the plan changed by then, you are asked again. |

**Settings > Companion** lists the paired programs and revokes them. Every call is recorded with the program's name. A
request waiting for you ends when the program cancels or repeats it, after 7 days, or when the app restarts.

From the command line: `yawble-companion status`, or `yawble-companion tell <team> <instruction>`. Exit codes: 0 ok, 1 failed,
2 usage, 3 the app is not running, 4 not paired, 5 refused, 6 waiting for your approval, 130 interrupted.

## Documentation

For people who use Yawble:

- [Features](docs/features.md): what each part of the app does, in detail.
- [Connections and integrations](docs/connections-and-integrations.md): tools for agents, and how their secrets are kept.
- [Cloud Link](docs/cloud-link.md): see and steer the app from a browser through [Yawble Cloud](https://cloud.yawble.ai),
  alone or with people you invite.
- [Yawble Agent](docs/yawble-agent.md): the agent that runs through Yawble Cloud.
- [Run limits](docs/run-limits.md): how many runs go at once, when one waits, and when one is stopped.
- [Export team and Import team](docs/export-import-team.md): save a team to a file, or bring one in.
- [Move team](docs/move-team.md): move a team to another of your computers through Yawble Cloud.
- [Release and deploy programs](docs/host-tasks-release.md): let a team ask to run your release or deploy job.
- [Deploying Yawble in an organization](docs/deploying.md): silent install, update policy, network and removal, for IT.

For developers:

- [Development](docs/development.md): build Yawble from source, run it and test it.
- [Architecture](docs/architecture.md): the processes, the sandbox, the gateway, storage and the security model.
- [Host run reporting](docs/host-run-reporting.md): how a program run on your computer reports its progress and result.
- [Folder asks](docs/folder-asks.md): how an agent's request for a folder works inside the app.
- [Installing and updating Yawble Agent](docs/agent-install.md): how the app does it.
- [The work chart widget](docs/work-chart-widget.md): the Deliverables chart as a web component.
- [code-browser](code-browser/README.md): the read-only code viewer.

## License

[FSL-1.1-ALv2](LICENSE) (Functional Source License, Version 1.1, with Apache 2.0 as the future license).
Copyright DJL Systems, Inc.
