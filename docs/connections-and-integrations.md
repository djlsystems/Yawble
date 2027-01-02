# Connections and integrations

An **integration** is a tool on your computer that you offer to your teams' agents. Agents run in a sandbox with
no sign-ins, and their only network path is the run's gateway, which reaches only the hosts the policy allows (see
[Network requests](#network-requests-are-not-integrations)). Integrations let them use your services anyway, through
the app, under rules you set. The app runs each call on your computer, with your sign-in, and the agent gets only
the result.

A **Connection** is a sign-in (an API key, a token, an OAuth sign-in or a website login) that integrations and
the programs agents may run share. Such a program can take a secret from a Connection (see
[A secret from a Connection](#a-secret-from-a-connection)). Connections are kept on this computer; agents
never see them.

Everything here is in **Settings > Integrations**, which has four tabs: **CLIs**, **APIs**, **MCP servers** and
**Connections**. **Programs agents may run** is listed below the tabs.

## Kinds of integration

| Kind | What it is | How it runs | What agents get |
|---|---|---|---|
| CLI | A command-line program you installed, such as `gh`, `git` or `az` | On this computer, in your checkout of the team's repository, with your own sign-in | A tool named after the CLI, plus `cli_help` and `cli_commands` |
| MCP server, local | A server program you run, defined by a command, arguments and environment variables | Started on this computer | One tool per server tool, named `server__tool` |
| MCP server, remote | A server at an `https` address | Called from this computer | One tool per server tool, named `server__tool` |
| API | A web service described by an OpenAPI spec | Called from this computer, with a Connection's secret | One tool per API, named `api_<name>` |
| Website | A site agents use in a browser window of this app | In the app's window on this computer | One tool per site, named `web_<name>` |
| Email | A mailbox, signed in with an [Email account](#email-accounts) Connection | Read over IMAP and sent over SMTP from this computer | Nothing: scripts use it (see [Email](#email)) |

### CLIs

- The app knows `gh` (GitHub CLI), `git` and `az` (Azure CLI) well. Each comes with default rules: read-only
  commands allowed, changes asking first, a few destructive commands off.
- `az` prints secrets in the clear from many reads (app settings, container environment variables, deployment
  outputs), so its defaults are narrower: a named list of reads that print no setting values runs (`group list`,
  `group show`, `resource list`, `acr list`, `acr repository list`, `account show`, `account list`, `version`
  and logs), every other `list` and `show` asks first, and `delete` is off. The reads that print values are floors
  (see [Rules](#rules)). In any JSON `az` prints, the values under the keys `appSettings`, `env`,
  `environmentVariables`, `secrets`, `outputs` and `connectionStrings` are replaced by `[redacted]`, whatever their
  shape, before the agent or the call log sees them. Only the `name`, `type` and `secretRef` of an entry in a list
  of `{name, value}` are kept; in a map every entry's value is replaced, whatever its key. Output in another format
  (`-o table`, `-o tsv`) only gets the token redaction every CLI gets.
- That redaction looks for JSON anywhere in the output, also after lines that are not JSON (`WARNING: ...`,
  `[INFO] ...`): from each `{` or `[` it reads on, and where that fails before anything was read it keeps the text up
  to the next `{` or `[` as it is and tries again there. Text with no JSON in it comes back as it is. It fails
  closed: once a name, a value or a whole `{}` or `[]` was read, where the JSON cannot be read further (Python's
  `NaN`, a stray word), everything from that point on is replaced by `[redacted]`.
- Any other CLI can be added by name with **+ Add CLI**. It starts with help and version allowed and everything else
  asking first.
- System and destructive programs can never be added: `shutdown`, `format`, `diskpart`, `reg`, `del`, `rm`,
  `taskkill`, `cmd`, `powershell`, `pwsh`, `msiexec`, `schtasks`, `icacls` and similar.
- The app finds the program, its version, and whether it is signed in (using the CLI's own status command).
- **Where the app looks.** On Windows: the folders on PATH. On macOS and Linux, in this order, because an app started
  from the Dock or a menu often gets a shorter PATH than your terminal:
  1. the PATH Yawble started with;
  2. the folders listed in `/etc/paths` and in the files of `/etc/paths.d`;
  3. on macOS `/opt/homebrew/bin` and `/usr/local/bin`, on Linux `/home/linuxbrew/.linuxbrew/bin` and `/usr/local/bin`.
- **Choosing the file yourself.** A CLI that is in none of those folders reads "not found on this computer". Press
  **Choose file…** and pick the program's file. The button is on the CLI's row, in its **Edit** dialog, under
  **+ Add CLI** when the name you typed was not found, and on the CLI's item in the
  [Ready on this computer](export-import-team.md#ready-on-this-computer) box.
  - The file must have the CLI's name (on Windows with an ending such as `.exe` or `.cmd`) and must start. On macOS and
    Linux it must be executable. Otherwise the app says why and keeps nothing.
  - Choosing a file offers the CLI to no team: you still choose the teams, or press **Allow**.
  - The chosen file is used for the CLI integration: Discover, Allow and the calls of your teams' agents (their
    `pr_open` and `pr_status` too). For `gh`, `glab` and `az` it is also used for the pull requests that Yawble itself
    opens, lists and merges, in the window or through the Concierge, and for the GitHub repositories suggested for a
    new team. It counts from the next call, with no restart. When the file is no longer there, Yawble looks in the
    folders above again.
  - On Windows, prefer an `.exe` when there is one. A `.cmd` or `.bat` runs through the command shell, so a call with a
    line break or one of `& | < > ^ % ! "` in an argument, such as a pull request's description, is refused with the
    reason. The Azure CLI's own `az.cmd` does not have this limit: Yawble starts the Python that comes with it.
  - The button is only in the Yawble window on the computer itself. A view through the Cloud Link, on a phone too, says
    to do it there.
  - On macOS the file window hides folders such as `/opt`: press Cmd+Shift+G in it and type the folder.
- **Login via terminal** opens a terminal window on this computer where you run the CLI's own sign-in. When the app
  cannot open a terminal, it says which command to run in your own. In a remote view the button is not offered: the
  view names the command to run on the computer instead. Agents never run a sign-in.
- Calls never go through a shell. Arguments are passed as a list, stdin is closed, there is no prompt, a call is
  stopped after 2 minutes, and output is cut at 64 KB.
- `git` as an integration only reads your checkout (log, status, diff, show, blame and similar). Every command that
  changes it is off. Agents have git in their own clones for their own work. Options that make git start another
  program, write a file, or read files outside the repository (such as `--output`, `--no-index`, `--contents`,
  `--ext-diff`, `--extcmd`, `-O`) are never run, whatever your rules say. So are branch deletes and renames.
- `cli_help` takes a command's words only (`pr`, `create`), never options, and reads no help for a command that is
  refused.
- Agents can also get `pr_open` (open a pull request from the team branch) and `pr_status` (the team branch's pull
  requests). Each call follows its repository's provider (your override in **Team settings > Repositories**, else the
  one detected from the origin) and runs as that provider's CLI: `gh` for GitHub, `glab` for GitLab (merge requests),
  `az repos` for Azure DevOps. It is that CLI's integration call, decided by its `pr_open` / `pr_status` row.
  - **When the tools are offered:** `gh`, `glab` or `az` is enabled for the team and, for at least one of the team's
    repositories, either that CLI is the one its provider needs, or its provider has no pull requests from here
    (Bitbucket, Gitea, an unknown host, provider set to none). In that second case the tools are offered but only
    answer "pull requests are not supported for <provider or host> from here (…); …" and point to the host's site. Nothing runs.
  - **What a call answers instead of running:** a repository with no origin gets "… has no remote (no origin) …".
    A provider with pull requests whose CLI is not enabled for the team gets an error naming the CLI it needs (for
    example `glab`) and how to sign it in. Nothing runs. For example, with a GitLab origin and only `gh` enabled, an
    agent's `pr_open` says it needs `glab` and never runs `gh pr create`.
  - **Rows and preset:** `gh`, `glab` and `az` each have `pr_open` and `pr_status` rows in their checklist, with the
    same preset: `pr_status` runs, `pr_open` asks first. (`glab` is not in the app's catalog: add it with
    **+ Add CLI**, and it gets these two rows as well.) The CLI has to be installed and signed in on this computer.
- What works with any git remote, or none: everything plain git does (branches, fetch, sync, merge, push, delete). With
  one of the five providers (GitHub, GitLab, Bitbucket, Azure DevOps, Gitea), or a link pattern you set in **Team
  settings > Repositories**, the app also gets **Open on …** links to commits, branches, files and compares. On a
  provider's host a pattern replaces only the kinds its templates cover, and the other kinds keep the provider's own
  links; only with no provider (none) does a pattern limit the links to the kinds its templates cover. See
  [Repositories and git](features.md#repositories-and-git).

### MCP servers

- **+ Add MCP server** offers **On this computer** (a command) or **Remote (URL)**. You can fill the form or
  **Paste config** from a server's install instructions.
- **Import from this computer** reads servers already set up for Claude Code, Claude Desktop, Cursor and VS Code.
  Their secrets go into a Connection.
- A local server's environment variables can be marked secret. A secret value is kept in a Connection, not with
  the server.
- A remote server signs in with **No sign-in**, **A token** (sent as `Authorization: Bearer`), an API key in a named
  header, or **The server signs me in** (MCP OAuth).
- **Check** starts the server and lists its tools. **Discover** lists and classifies them for the checklist.

### APIs

- **+ Add API** takes the service's address and, optionally, its documentation address.
- Discover finds the OpenAPI spec: the documentation address itself, spec links on that page, then the usual
  places on the service address. It sends no sign-in while looking.
- Each operation becomes an action, named by its method and route (for example `GET /pets/{petId}`).
- The sign-in comes from the spec: a token, an API key in a header or in the address, a user name and password, or
  OAuth.
- Calls go only to the service's own address. The sign-in headers, cookies and framing are the app's; an agent
  cannot set them.

### Websites

- **+ Add website** takes the site's address and a website login, or **None (public site)**.
- Agents get six actions: `open`, `read` and `screenshot` (allowed by default), and `click`, `fill` and `submit`
  (off by default).
- Agents stay on the site. Pages outside it are never opened.

### Email

The built-in **Email** integration is one mailbox (an [Email account](#email-accounts) Connection) that a team's
scripts can read. It is offered to teams like the other integrations: to every team, or to some. A script names it by
its name (`integration('Support inbox')`) and uses it when it is turned on for the script's team (see
[Scripts](features.md#scripts)).

- Setting up: `integrations.emailSave { id?, name, connectionId }` names it and picks the email account (only an
  email account); `integrations.emailEnable { name, all?, teamId?, on? }` offers it; `integrations.emailList` lists
  them (`{ id, name, kind: "email", connectionId, connection, enabledAll, teamIds }`); `integrations.emailRemove { name }`
  removes it and keeps the Connection. The Connection's **Used by** shows `Email: <name>`.
- A call from a team the integration is not turned on for fails with
  `refused: <name> is not turned on for <team>`. With its Connection removed: `refused: <name> has no email account`.
- Every call is logged in the call history as `email:<name>` once it is done, with the script's member as the caller,
  the operation, the argument names and their plain values, the script run, the mail server's host, how long it took
  and how many messages came back, or the mail error when it failed (exit 1; a sign-in that was refused says so).
  Message content is never logged. A member's `list` calls that succeed are one row per member per hour (`N calls this
  hour`); a failure is always its own row. The password stays in the credential store; it is never in the database, a
  log, a result or a call's error.
- Reading never marks a message read: folders are opened read-only (`EXAMINE`), and bodies are fetched with
  `BODY.PEEK`. Only `markRead`, `move` and `send` change anything, and a Test run does none of them (its output says
  `[test run] would call <name> markRead ...`, or for a send `[test run] would send to <recipients>: <subject>`).
- There is no delete operation. `move` refuses a server that offers neither `MOVE` nor `UIDPLUS`, because there it could
  only move by expunging the whole folder.
- `send` goes out only under the team's [send policy](#sending-mail) for the mailbox; with none set, nothing can be sent.
- The Email integration has no reply or delete operation.

#### Sending mail

`send` sends one message over the mailbox's SMTP server, signed in by the app (the password never reaches the script):

```js
await integration('Releases').call('send', {
  to: 'releases@example.com', cc: ['qa@partner.example'], subject: 'Release 4.2', text: 'Notes attached.',
  attach: ['C:\\...\\Team docs\\release-4.2.pdf'],
});
```

Each team has its own **send policy** per mailbox (`email_send_policies`):

| Field | Default | Meaning |
|---|---|---|
| `recipients` | `[]` | Who the team may send to: exact addresses (`releases@example.com`) and domains (`@partner.example`). Compared without case. A domain allows that exact domain only: `@example.com` does not allow `x@sub.example.com` or `x@example.com.evil.test`. **No recipients: nothing can be sent.** At most 400 addresses and domains per team and mailbox. |
| `mode` | `send` | `send` sends at once; `ask` waits for the person's approval in **Needs you** (like a web API action that asks first). It is approved once; there is no "always". |
| `dailyCap` | 100 (1 to 1000) | The team's sends through this mailbox in the last 24 hours. |
| `runCap` | 20 (1 to 100) | One script run's sends through this mailbox. |
| `maxAttachmentBytes` | 20 MB (0 to 25 MB) | All of one send's files together; 0 attaches nothing. |

- Every `to` and `cc` must be one bare address, ASCII only, and allowed by the policy. Refused, naming the address:
  a display name (`"X <x@example.com>"`), a list in one string (`"a@x.com, b@x.com"` or with `;`), a second `@`
  (`x@example.com@evil.test`), a space, a line break, an empty `to`. A subject with a line break is refused (no header
  can be added through it). `bcc` is not an argument.
- `attach`: full paths of files in the team's documents or a folder granted to the script's member or its team, checked
  by real path: `..` is resolved first, and a link or junction below the folder (the file itself too) is not followed.
  At most 10 files.
- Past a cap the call fails and names the cap and when it frees: `refused: the daily send cap of 100 mail in 24 hours is reached: <team> already sent 100 through <mailbox>; the oldest of them is 24 hours old at <time> UTC, and a place frees then`,
  `refused: the per-run send cap of 20 mail is reached: this run already sent 20 through <mailbox>; it does not free up in this run, a new run starts with its own 20`. A send the server refuses
  does not count.
- Each send is one row in the call history (`email:<mailbox>`, action `send`): the team, the script's member, the
  script, `to <recipients>`, `subject: <subject>` and `sent` (or `failed: <why>`); never the body. The run's output gets
  `[yawble] sent mail through <mailbox> to <recipients>: <subject>`.
- A Test run checks the recipients and attachments, sends nothing, counts nothing and writes
  `[test run] would send to <recipients>: <subject>`.
- The one way to send is the integration call (`IntegrationService.CallMailboxAsync`): a script, an agent or the
  Concierge would go through the same policy, caps and log.
- RPCs for the screen: `integrations.emailPolicy { name, teamId }` reads and `integrations.emailPolicySet { name, teamId,
  mode?, recipients?, dailyCap?, runCap?, maxAttachmentBytes? }` sets (what is not given stays; `recipients` replaces the
  list). Both give `{ name, teamId, team, mode, recipients, dailyCap, runCap, maxAttachmentBytes, sentLast24h }`.
- What deletes the rows: a policy goes with its mailbox (`integrations.emailRemove`) or its team; the counted sends
  (`email_sends`: mailbox, team, run and time only) are deleted by the next send once older than 2 days, and with
  their mailbox or team.

#### Mailbox operations for scripts

A script names the mailbox and calls an operation by its plain name. The script's `script.json` lists the mailbox
among its `integrations`, and a save refuses a name no mailbox or web API has. When a mailbox and a web API share a
name, `email:<name>` says the mailbox:

```js
import { integration, saved } from 'yawble';

const res = await integration('Support inbox').call('list', {
  folder: 'INBOX', after: saved.get('lastId') ?? null, since: '2026-11-20T00:00:00Z', unreadOnly: true,
});
```

| Operation | Arguments (JSON types; `?` is optional and may be `null`) | Result | Changes the mailbox |
|---|---|---|---|
| `list` | `folder`: string; `since?`: string (ISO-8601); `unreadOnly?`: bool; `max?`: int; `after?`: string (an `id` from an earlier `list` result) | `EmailList`: `{ messages: array of EmailMessage, cursorReset: bool }` | no |
| `get` | `id`: string; `folder?`: string | `EmailMessage`, with `body` | no |
| `search` | `folder`: string; `query`: string | array of `EmailMessage` | no |
| `thread` | `threadId`: string | array of `EmailMessage` | no |
| `markRead` | `id`: string; `folder?`: string | `EmailMessage` (as it is now) | yes |
| `move` | `id`: string; `folder`: string (the folder to move it to) | `EmailMessage` (in its new place) | yes |
| `send` | `to`: string or array of strings; `cc?`: string or array; `subject`: string; `text`: string; `html?`: string; `attach?`: string or array of full paths | `{ sent: true, to, cc, subject, messageId }` | sends mail (see [Sending mail](#sending-mail)) |

- `search` and `thread` give at most 200 messages, the newest, oldest first (by `receivedAt`, then the folder's UID).
- `list`: `unreadOnly` keeps only unread messages, and `list` returns the **first** `max` of them in its order
  (default and limit 200). `cursorReset` is always present; it is `false` unless `after` no longer applied (below).
  - **With `after`**, while the folder's UIDVALIDITY is the one in that `id`: only the messages with a higher UID than
    that message (IMAP `UID SEARCH UID n+1:*`), ordered by UID ascending (arrival order), the first `max` of them.
    `unreadOnly` still applies. `since`, if given too, is ignored. Dates play no part, so messages that share a second,
    or that arrive with an old date, are all returned in turn.
  - **With `after` of another UIDVALIDITY** (the server renumbered the folder; rare, e.g. after the folder was
    rebuilt): the `id` no longer applies, and `cursorReset` is `true`. With `since`, the result is the plain `since`
    list (below). Without `since`, it starts from now: no messages.
  - **Without `after`**: `since` is a plain time filter for first runs and searches, with no exactly-once promise. It
    is **exclusive**: only messages whose `receivedAt` is **later** than `since`. Without `since`, the whole folder.
    The oldest `max` come first, ordered by (INTERNALDATE, UID). `receivedAt` is whole seconds, so `since` set to a
    message's `receivedAt` also leaves out the other messages of that second.
  - A malformed `after` fails the call as an argument error: `Support inbox list: after '...' is not a message id (...)`.
- **The poll pattern:** `list { folder, after: <the saved id>, since: <first-run time> }`. After each `list`, if
  `messages` is **not empty**, keep the `id` of the **last** message returned (the newest) with `saved.set` and pass
  it as `after` on the next run. When `messages` is empty, keep the id you have. The first run has no id (`null`), so
  `since` picks where it starts. On `cursorReset` the script keeps going from what it got: it saves the last id of
  those messages as usual. **Once the script has a saved id** (every `list` with an `after` that applies),
  this gets every message exactly once in arrival order, however small `max` is (even 1), when several messages share
  a second, and when mail arrives between polls. Marking a polled message read or moving it out of the folder does not
  disturb the saved id.
  - **The limit:** the first run (no saved id) and a `cursorReset` run use the `since` list, which is ordered by date,
    not by UID. If that result is cut by `max`, a message with an earlier UID but a later date than the last one
    returned can be skipped: the next run's `after` starts above the saved message's UID. For example, UID 1 dated
    10:02 and UID 2 dated 10:01, both after `since`, `max` 1: the first run returns UID 2 and saves its id, and UID 1
    is never returned. To avoid it, make the first run's `max` large enough to take everything after `since` (the
    limit is 200), or accept the gap.

  ```js
  const res = await integration('Support inbox').call('list', {
    folder: 'INBOX', after: saved.get('lastId') ?? null, since: '2026-11-20T00:00:00Z', unreadOnly: true, max: 200,
  });
  for (const message of res.messages) log(message.receivedAt, message.from.address, message.subject);
  if (res.messages.length) await saved.set('lastId', res.messages.at(-1).id);
  ```

- An `id` is **opaque**: keep it as the string you got; do not build or compare ids yourself. It is **per folder**:
  it names the message in the folder (or Gmail label) it was read from, its `folder`, and is **stable while the
  message stays in that folder or label**. A message moved to another folder has another id there, and one moved out
  and back gets a new id (a new UID), so a poll returns it again. Today an id is `"UIDVALIDITY:UID"` of its folder
  (`"31:7"`); on Gmail `"gm:<X-GM-MSGID>:<UIDVALIDITY>:<UID>"` (`"gm:1789000000000000001:600:7"`).
- `get`, `markRead`: `folder` is a hint where to look. Without it the id is enough. On Gmail they find the message by
  the `X-GM-MSGID` in the id: in the `folder` given (the result keeps that folder's id), else in All Mail (the result's
  `folder` is `[Gmail]/All Mail` and its `id` is the All Mail one). Any id of the same Gmail message works.
- `search`: on Gmail the query is Gmail's own search syntax (`X-GM-RAW`, e.g. `from:lee is:unread`); elsewhere it is
  IMAP `SEARCH TEXT` (the words anywhere in the message).
- `thread`: on Gmail every message with that `X-GM-THRID`, across All Mail (Sent included); their ids are All Mail's.
  Elsewhere the messages in the inbox and the Sent folder whose Message-ID, In-Reply-To or References carry the thread's id.
- `move`: on Gmail a label move: the folder's label is added and the inbox label taken off (moving to `INBOX` only
  adds the inbox label), found by the `X-GM-MSGID`. Elsewhere IMAP `MOVE`. Either way the result's `id` and `folder`
  are the new ones (on Gmail the same `X-GM-MSGID` with the new label's UIDVALIDITY and UID).
- The arguments are checked when the call is made: an argument the operation does not take, a missing required one,
  or one of the wrong type fails the call and names the argument (`Support inbox list: 'folder' is required`).
- A failure fails the call with its reason, as an error the script can catch:
  `Support inbox list: the mailbox has no folder named 'Nowhere'`,
  `Support inbox get: no message with id 31:9 in the mailbox (...)`,
  `Support inbox list: the IMAP server at <host>:<port> refused the user name or password`.

**EmailList** (`list`'s result):

| Field | JSON type | What it is |
|---|---|---|
| `messages` | array of EmailMessage | The messages, in the list's order (by UID with `after`, else by `receivedAt`, then UID); the last is the newest. |
| `cursorReset` | boolean | Always present. `true` when `after` no longer applied (the folder's UIDVALIDITY changed): `messages` is then the `since` list, or empty without `since`. Otherwise `false`. |

**EmailMessage**:

| Field | JSON type | What it is |
|---|---|---|
| `id` | string | Opaque, per folder: stable while the message stays in that folder or label; `list`'s `after`. `"UIDVALIDITY:UID"` of its folder (`"31:2"`); Gmail `"gm:<X-GM-MSGID>:<UIDVALIDITY>:<UID>"`. |
| `threadId` | string | Gmail: the `X-GM-THRID` in decimal. Otherwise the thread's first Message-ID (References, else In-Reply-To, else its own), else `id`. |
| `messageId` | string or null | The Message-ID header, without `<` and `>`. |
| `folder` | string | The folder it was read from (`INBOX`; for a Gmail `get` without `folder`, `[Gmail]/All Mail`). |
| `from` | EmailAddress | The sender. |
| `to` | array of EmailAddress | The To recipients. |
| `cc` | array of EmailAddress | The Cc recipients. |
| `subject` | string | The subject line (`""` when none). |
| `receivedAt` | string | The server's INTERNALDATE: a UTC ISO-8601 string in whole seconds, e.g. `"2026-11-20T09:10:00Z"`. |
| `snippet` | string | The first 500 characters of the plain text, runs of white space as one space. |
| `hasAttachments` | boolean | Whether it has attachments. |
| `unread` | boolean | Whether it is unread (no `\Seen` flag). |
| `body` | string | `get` only: the whole plain text. An HTML-only message's text is converted from its HTML. |

**EmailAddress**: `{ name: string or null, address: string }`.

### Entries a move makes

[Move team](move-team.md) can make a team's Connections and integrations on the new computer. It does so only when both
computers confirmed the Team moves words. Each entry goes through the same checks as one you add by hand, for its kind. An
entry that fails is not created, and the move notes say why.

- A Connection, mailbox, API, website, MCP server or CLI that is the same service and account as one already here is
  **reused**. Otherwise it is **created**. A created entry is never joined to a Connection that was there before.
- A Connection is made with its non-secret values and without its secrets, which you type or which come sealed with
  **Include secrets**. A Connection that signs in through a provider is made as "needs reconnect": sign in again.
- An API or website brings its actions, a mailbox its send policy. The team's allowed actions come along for this team
  only, also on a reused entry, joined with the rules for all teams here. The result is never looser than the old team had.
- An API, website or mailbox, made or reused, is turned on for the moved team. An MCP server and a CLI are **not** turned
  on: **Allow** in [Ready on this computer](export-import-team.md#ready-on-this-computer) does it, for this team only.
  A CLI is made without a path and is not run. A program of the team arrives asking before each run.
- What a move made is recorded, so that a cancel or failure takes it back and **Remove what the move made** can remove it
  within 14 days. See [Move team](move-team.md#remove-what-the-move-made).

### Names in scripts after a move

Names are unique on a computer, so a created entry can have another name than on the old computer: a mailbox "Twilio
(2)", an API or website "Twilio 2", an MCP server "Twilio-2". A CLI is never renamed. An API, website or mailbox that was
reused can also have another name here.

The team's scripts go on working under the old name. For the moved team, the old name stands for that entry:

- `integration('Twilio')` in the team's scripts and the editor's checks read the old name as the new entry. So does
  `integration_action_allow`, for an API. The run log says it once per run: `Twilio → Twilio 2`.
- **The alias wins** over an entry that has exactly the old name, for that team only. Another "Twilio" turned on for all
  teams is not used instead.
- `api:Twilio` and `email:Twilio` look at that kind only. A name without a prefix is a mailbox's alias first, then an API's.
- The alias follows the entry, not its name: renaming it by hand changes nothing.
- An entry can have several such names. After a second move, "Twilio" and "Twilio 2" both lead to the entry they led to
  before, also when the move goes back to the first computer. An entry that none of the team's names led to, because
  the alias of another entry of its kind has its name, gets no alias.
- A mailbox can have the name that is an API's alias: `Twilio` is then the API, and only `email:Twilio` is the mailbox. When
  a move renames that mailbox, its old name counts only with the kind: `email:Twilio` leads to the mailbox and `Twilio`
  still to the API. The run log and the lines below then show the name with its kind.
- A name that was refused on the old computer because its entry was removed, or is not turned on for the team, is
  refused here too.
- When the entry is removed, a call by the old name fails with "'Twilio' was removed". It never goes to another entry of
  that name. A mailbox's removed alias also stops a call for an API alias of the same name.
- A watch looks up its CLI first, because a move never renames a CLI.
- Scripts, triggers and remembered values are not changed. An agent's tool names come from the entry's real name, so
  instructions that name the old one must be changed.
- Adding an entry yourself under the old name is allowed. The alias still wins for that team.

The Integrations page shows a line at each entry that a team reads under another name: "Team Alpha reads 'Twilio' as
'Twilio 2'". An alias that is the entry's name here has no line; it still counts, and the line shows once the entry is
renamed. Names whose entry was removed stand together above the tabs, and on the team's page for that team.
**Stop doing this** ends the alias: the team's scripts then look for an entry that really has that name. It asks once.

The calls: `integrations.aliases {teamId?}` answers `[{teamId, team, kind: "api" | "email", alias, name, removed, kindOnly?}]`,
with `name` left out when `removed` is true, and `[]` when there is none. `kindOnly: true` is there only for a name that
counts only with its kind; `alias` is the name without the kind. An alias that is the entry's present name is left out. It lists one team's names, or every team's without
`teamId`, and holds names only. A viewer through Cloud Link may read it. `integrations.aliasRemove {name, teamId}` takes the
alias away, with `name` as `"<kind>:<alias>"` so that a name that is both a mailbox's and an API's alias is never the wrong
one. **It works only at the computer's own window.** Over the Cloud Link it is refused at every access.

These calls of a move are the computer's own window's too, refused over the Cloud Link at every access and not on its
allow list: `teams.moveKeyPending`, `teams.moveKeyAnswer` (the key code), `teams.moveRemovePreview` and
`teams.moveRemoveCreated` (Remove what the move made), `teams.readyKeepValue` (Keep this value). See [Cloud Link](cloud-link.md#capabilities-in-the-hello).

### Watches

A watch runs one of a team's allowed, read-only integration commands every few minutes (for example
`gh pr list --json number,title,url`). Each new item in its JSON output becomes an event for the team. No model
runs for a watch. Add one with **+ New watch** in the team's integration settings.

### Programs agents may run

Some work has to run on this computer itself, outside the sandbox: a deploy, a release, an installer, a test that
needs the real machine. An agent cannot run such a program. It asks you, and you allow it.

- **Who asks.** The Concierge, and each team's Manager. A member that needs a program run asks its Manager.
- **What is asked.** A program and its arguments as a list (never a shell line), where it runs (a repository of the
  team and a folder inside it, the team's documents folder, or a folder on the team's list), and one sentence on why.
  Optionally a short name, a time limit, and one secret from a Connection, named by its Connection and field.
- **The request.** It appears under the bell in the title bar, in Needs you on the team's page, and in the Board's
  **Needs You** lane. It says who asks and why, and shows exactly what runs: the program's full path, each argument,
  the folder it runs in, for a script of a repository the repository, its branch and the script's path, the time
  limit, and any secret by its Connection's name, never its value. One line warns: it runs outside the sandbox, as you.
- **Your answer.** **Allow once** runs it this one time. **Always allow for this team** runs it now and from then on
  without asking, for exactly that command. **Don't allow** runs nothing and leaves nothing allowed. Nothing runs
  before your answer, and only your click answers: no agent, the Concierge or a paired program can.
- **What Always allow remembers.** The exact command, and the contents of the files it names: a script or other file
  of the repository as it is on the base branch, and a file outside every repository by its bytes. When the command
  or one of those files changes, you are asked again, and the request says what changed.
- **In a repository.** A program or script in a team repository runs in your own checkout of it, only when that
  checkout is on its base branch with nothing uncommitted. So a script that runs is code you merged.
- **The run.** It has a time limit (10 to 7200 seconds; 10 minutes when none is given), after which the program and
  everything it started is stopped. Its input is closed, so it cannot prompt. Secrets are hidden in its log. The
  outcome (exit code, the end of the output, the log's path) goes back to whoever asked, and is recorded.
- **Refused before it reaches you.** A shell with an inline command, a folder that is not the team's, a program or
  folder that is not there, a repository that is not on its base branch or not clean, a secret that cannot be read,
  the same command again within 10 minutes of **Don't allow**, and a team that already has 10 requests waiting for
  you (counted over the last hour).

**Settings > Integrations > Programs agents may run** lists, per team, what you allowed. A team's own programs are
also on that team's **Settings > Programs** tab: the same list for that team alone, with no Team picker, the same
buttons and the same rules on a phone's read-only view. Each entry shows the command in one line, its description
(or, when it has none, who asked and why), when it last ran and how it ended, and whether it is always allowed or asks each time.
Each entry's **Always allow** switch sits beside **Revoke**. Turning it on first shows exactly what it covers: the
command, where it runs, the script and its commit, the extra files, and each secret's place (its variable, Connection
and field). **Turn on Always allow** confirms that, without a run, and is recorded like an **Always allow** answer on a
request. A later change to the command, the script, the extra files or a secret's place asks you again; replacing a
value inside a Connection does not. Turning the switch off is **Ask me each time**. On cloud.yawble.ai only a
full-access viewer sees the switch; the computer refuses a Workgroup Visitor's call.
**Revoke** takes an entry off the list. Requests that still wait are shown above the list with the same three
answers. **Advanced** on an entry opens its options: its name (agents and scripts run it by this name), the time
limit, a secret from a Connection, what to check after it ran, and extra files whose change asks you again; an entry
that is always allowed also has **Ask me each time**. Saving an entry asks you again the next time it is wanted.
**Add a program yourself** opens the same form empty, to set one up by hand. **Run now** runs an entry yourself.

For release and deploy jobs, see [Release and deploy programs](host-tasks-release.md).

#### A secret from a Connection

A program gets only a few basic variables. A secret adds one more variable whose value comes from a Connection: a
variable name, a Connection, and one of that Connection's secret fields. A release script that needs `GH_TOKEN`, for
example, takes it from a Connection that holds a GitHub token.

- **How to add one.** In the entry's **Advanced**, under **A secret from a Connection**, press **+ Add a secret**,
  type the variable name, pick the Connection, then pick the field. A Connection with one secret field fills the
  field in. **Remove** takes a row out. The name cannot be one the app sets itself (`PATH`, `HOME`, `TERM`, `CI`,
  `NO_COLOR` and the other basic variables). An agent's request can name one secret the same way.
- **What is shown.** The request says "the token from your GitHub release connection (as GH_TOKEN)": the field, the
  Connection's name and the variable, never the value.
- **What is remembered.** The secret's place is part of the command. Adding, removing or re-pointing one asks you
  again. The value is not: replacing an expired token in the Connection asks nothing.
- **At run time.** The value is read from the Connection when the program starts and set in its environment only. It
  is hidden in the log, and it never reaches an agent: not in the request, the result, the log, the call record or
  the board.
- **When it cannot be read.** If the Connection is gone, its field is empty, or it needs reconnecting, the program
  does not start. The asker is told which secret is missing, by variable and Connection name, and the run record
  notes it. Fix the Connection and ask again.
- **Over Cloud Link** secrets show by name only. A viewer with full access can add, remove or re-point them from the
  browser.
- **A secret's value must be at least 8 characters**, so the log can hide it; a shorter one stops the run as above. A
  value over several lines (a key file) is hidden line by line.

#### Example: a release job that uploads to GitHub

A team publishes a build to each new GitHub release of a repository.

1. On GitHub, make a fine-grained personal access token with **Contents: write** on that one repository only, and
   nothing else.
2. In **Settings > Integrations > Connections**, add an **API key or token** Connection named, for example,
   `GitHub release (Yawble)`, and paste the token into its `token` field.
3. Tell the team's Manager what a release is: it runs the release script in the repository (for example `bash` with
   the argument `packaging/release.sh`) and needs `GH_TOKEN` from the Connection `GitHub release (Yawble)`, field
   `token`.
4. Offer `gh` to the team and give the team a watch on `gh release list --json tagName`. Add an **Event** trigger on
   that watch that tells the team's Manager when a new release appears.
5. When a new release appears, the Manager asks to run it, with its reason. The request shows under the bell and on
   the team's page with the command, the script and the secret's Connection. Answer **Always allow for this team**;
   later releases run without asking, until the command or the script changes.

Why this shape is safe:

- The token can reach only that one repository, and only its contents.
- Agents never see the token. They name the task; the app reads the token and starts the program on this computer.
- A change to the program, its command line or the binding asks you again before the next run.
- Removing the Connection stops the job: the task refuses to start without it.

## Who gets an integration

Each integration has **Offer to**: **Every team** or the teams you pick. Only offered teams' agents see its tools.
Team settings also have an **Integrations** tab.

## Rules

Every call is decided before it runs. There are three outcomes:

- **allowed**: it runs at once.
- **ask first**: it waits for you. The agent must give a one-line reason, which you see.
- **off**: it never runs. The agent is told it is refused.

Rules are checked in this order:

1. **Floors.** Commands that reveal or change a sign-in are refused for every CLI, known or not, before any rule is
   read. The check is by word: `token`, `secret`, `password`, `credential`, `apikey`, `oauth`, `cookie`, `kubeconfig`,
   `api key`, `list keys`, `get-access-token` and more. Known CLIs add their own (`gh auth token`, `gh secret`,
   `az keyvault secret show`, `git config` and others). Floors are never loosened.
   `az`'s floors also refuse every read that prints setting values: anything with `appsettings`, `connection-string`
   or `secret` in it, a `config` show or list (`webapp config show`, `functionapp config appsettings list`),
   `containerapp show` and `containerapp list` (both print the template with its environment variable values),
   `deployment ... show` and `deployment ... list` at every scope (they print the deployment's outputs), and any
   `env list`, and `--debug` anywhere in the call (it prints the response bodies as `DEBUG:` lines, which are not
   JSON, so the value redaction cannot blank them). A floor holds whatever the order of the arguments: options before
   the command (`az --only-show-errors containerapp show`, `az -o json deployment group show`) are skipped when it is
   matched. A lone `--` among them is skipped like an option for az, gh and every other CLI (az runs
   `az -- containerapp show`, so it is still refused). Only for git does a lone `--` end the options: git refuses a
   `--` before its command, so what follows it are paths, and `git --no-pager log -- config` is not refused.
2. **The team's rules.**
3. **The rules for every team.**
4. **The CLI's defaults.**
5. Nothing matches: **ask first**.

Within a layer the most specific pattern wins. On a tie, off beats ask first, which beats allowed. A CLI pattern is
matched against the arguments joined by spaces, case-insensitively; `*` matches anything. For example, `pr merge*`
matches `pr merge 12 --squash`. API actions and MCP tools are matched by their exact name.

### A team allow rule from the Concierge or the companion

A script's call of an API action whose rule asks first waits for your approval, like an agent's: the request shows
on the team's page as asked by the script's member, with the script's name and its run, and the script's run output
says what it waits for. Approved, the call is sent and the script goes on with its result; declined, the call fails
with your note. The wait does not count toward the script's timeout. A request is withdrawn when the script's run ends
before you answer, and when the app starts again.

A script that runs unattended should not wait for you each time. The Concierge, or a program paired through the
companion, can ask to allow the action with `integration_action_allow { team, integration, action }`:

- It adds one **team** allow rule for exactly that API operation id (for example `CreateMessage`), the same rule
  **Always allow** for this team saves. It never allows a whole API or a pattern.
- It always waits for your yes in the window.
- It is refused for an unknown API or action, an API that is not turned on for the team, or a sign-in action. When the action is already allowed it answers "already allowed" and changes nothing.
- Over [Cloud Link](#over-cloud-link) it runs in a Concierge turn a viewer with full access started.
- The rule is an ordinary rule: you can see, edit or remove it in the API's checklist for the team.

### The checklist

**Discover** builds a checklist of what an integration can do:

- For a CLI it walks the CLI's help. Each command is classified by the floors, the CLI's defaults and its verb.
  Commands it still cannot place can be classified by the team's model, which sees only the command's path and its
  one-line summary.
- For an MCP server it lists the tools. For an API it reads the spec.

You tick what is **allowed** or **ask first** and leave the rest **off**. **tick all read-only** is a shortcut. A
command that reveals a sign-in is locked and cannot be ticked. Discovering again keeps your choices.

## Approving a request

A call that asks first shows on the team's page with the agent's reason and the exact command. You choose:

| Button | Effect |
|---|---|
| **Approve once** | Runs this call only. |
| **Always allow** | Runs it and allows this command from now on. |
| **Always allow read-only GitHub lookups** | Runs it and allows `gh api` lookups that only read from now on. Shown in place of **Always allow** for such a lookup. |
| **Always allow, any commit** | Runs it and allows this exact line from now on with any commit of the team's repository in place of its commit sha. Offered only for the pass-through lines described below. |
| **Keep asking** | Runs it and keeps asking each time. |
| **Decline** | Does not run it. You can add a note for the agent. |
| **Never** | Does not run it and turns this command off. |

**Always allow**, **Always allow read-only GitHub lookups**, **Always allow, any commit**, **Keep asking** and **Never**
apply to **this team** or **every team**, as you choose. They save an ordinary rule, which you can edit or remove later. Apart
from the read-only lookups below, an approval is remembered for the command you saw, never for a whole family of
commands. Pass-through commands (`gh api`, `az rest`, anything named `api`, `rest` or `graphql`) are otherwise
remembered only as the exact line. A tool that reveals a sign-in cannot be always allowed. When nothing can be always
allowed, the request shows why and has no Always button.

**Always allow read-only GitHub lookups** is for a `gh api` line that only reads something in a repository. Beside it
you choose where the lookups may run:

- **the team's repositories** (the choice it starts on). With **every team**, this means the repositories of whichever
  team makes the call.
- **any repository your GitHub sign-in can read**. This includes your other private repositories, and the agents can read
  what is in them. It is the only choice when the repository in the request is not one of the team's, and the request
  says so.

A line counts as read-only when all of these hold:

- it is `gh api` with one address under `repos/<owner>/<repo>` (a path or a full `https` address), on github.com or the
  host of one of the team's repositories;
- every option is on a short list that cannot change anything, such as `--method GET`, `--paginate`, `--include`,
  `--jq` or `--template` with a harmless expression, and the `Accept` or `X-GitHub-Api-Version` header.

Everything else still asks as before: another method (`POST`, `PATCH`, `DELETE`), a field or body (`-f`, `-F`,
`--input`), `graphql`, an address outside `repos/`, an unknown option, and a `--jq` or `--template` expression that reads
anything outside the answer, such as an environment variable. Every call the rule allows is logged with that rule.

A deny rule still wins, and an ask rule you wrote about the line still asks. A rule for one exact address, which is what
**Keep asking** saves, does not cover that address with a query added (`.../pulls?state=open`). End the rule with `*`
(`api repos/{owner}/{repo}/pulls*`) to cover those too.

To take it back, open the `gh` integration's checklist. The rule is listed under **Other rules** in plain words, with
where it applies, and has a **Remove** button.

**Always allow, any commit** is for a pass-through line whose only changing part is a commit, such as moving a branch to
a new commit: `gh api -X PATCH repos/<owner>/<repo>/git/refs/heads/master -f sha=<sha> -F force=false`. The rule saved
is the line with that sha replaced by `<commit>`, and the rules list marks it as a commit rule. Its safety rules:

- It is offered only when the line has exactly one commit sha (7 to 40 hex characters, a whole word or the value of
  `key=value`), names one owner/repo that is the origin of one of the team's repositories, does not force (no
  `force=` other than `false`, no `--force`, no `+` refspec), reads no body from a file (`--input`), and no sign-in floor
  refuses it.
- A later call runs without asking only when every other word is identical, in the same order and the same letter case
  (method, path, owner/repo, branch, every flag), and its commit word is a sha, a team branch or a tag that resolves to a
  commit in your checkout of that repository. Anything else (an unknown sha, a value that is not a commit, another
  branch, flag or method, a line that forces) asks as before; it is never allowed by mistake.
- A floor and a deny rule still win over it.
- For a team that was moved here, a commit rule for **every team** does not count for a call that the old computer made
  ask or refused. Choose **this team** for such a call, or change the team's rule.
- Every call it allows is logged with the full commit sha it ran with.

The agent does not wait. It is woken in the same deliverable with the result.

Every call is logged with its decision, the rule that decided it, the team and member, and who started the work. For a
 web API (an agent's or a script's) and for Email, the log keeps the action, the HTTP status (or exit code) and the
 argument names, with values only for fields that are not message content: a body, text, message or subject keeps only
 its length, and a phone number its last 4 digits. The request itself is sent whole. A script's call says the script run it
 came from.

## Network requests are not integrations

A host an agent reaches itself (a package registry for `dotnet restore` or `npm ci`, say) is network policy, not an
integration: no sign-in is involved and the agent's own program makes the call, through the run's gateway. When the
gateway refuses a host that is not allowed, or the agent asks for one with its `request_host` tool, a network request
shows in **Needs you** with four buttons: **Allow for this agent**, **Allow for this team**, **Allow everywhere** and
**Deny**. An allow changes the network policy (the member's allowed hosts, every team member's, or the global allowed
hosts in **Settings > Guardrails**) and applies from the member's next run. See [Features](features.md#sandbox-and-policy).

## Connections

The **Connections** tab lists every Connection, its status (**untested**, **works** or **needs reconnect**) and what
uses it. **Test** checks a Connection.

An imported team may need a Connection or a mailbox that is not on this computer. The import dialog and the team's
**Ready on this computer** box then have **Set up**, which fills these forms in from the team file after you confirm
the service (see [Set up](export-import-team.md#set-up)). In a view through the Cloud Link, **Set up** has fewer
sign-in buttons than these pages: it says which sign-ins to do in the Yawble window on the computer.

A Connection that a program agents may run takes a secret from also says which programs use it. You can still
remove it: the removal warns you, and those programs then refuse to start until they take the secret from another
Connection.

### How secrets are kept

- Secret values are kept in the operating system's credential store: Windows Credential Manager, the macOS
  Keychain, or the Secret Service on Linux. The one exception is Linux with no Secret Service running (no keyring):
  there they go in a file that only your account can read, protected by its file permissions alone, and the app
  warns you once. Setting `YAWBLE_CREDENTIAL_STORE=file` makes any system use that file.
- The database holds a Connection's name, kind, non-secret fields and status. It never holds a secret.
- Screens show a secret masked: the first and last four characters of a value of 16 characters or more, the last two
  of one of 8 to 15, and dots only for a shorter one. A value is never shown in full again after you save it. To change it, paste a
  new one.
- Before any text reaches an agent, a log or a call record, every known secret is removed and replaced with
  `[redacted]`. This covers each value as written and in its JSON-escaped and URL-encoded forms, and the
  `Authorization: Basic` form of a user name and password. CLI output is also scrubbed of anything shaped like a token.
- Saving the same secret twice reuses the existing Connection.
- Backups list which secrets exist, never their values.

### Sign-in kinds

| Kind | Used by | How you sign in |
|---|---|---|
| **API key or token** | APIs, remote MCP servers, local MCP servers' secret variables | Paste the value. It is sent as a bearer token, in a named header, as a query parameter, or as a user name and password, as the API needs. |
| **OAuth sign-in** | APIs | Your own OAuth app (its client ID, and a secret if it has one). The app finds the provider's sign-in and token addresses from its metadata or the API's spec, asks for the scopes the allowed actions need, and opens your browser. Register the redirect address `http://127.0.0.1/callback` (any port) in your app. |
| **MCP OAuth** | Remote MCP servers ("The server signs me in") | The app finds the server's sign-in service, registers itself there, and opens your browser. |
| **Website login** | Websites | You sign in once in a window of this app, then press **Done**. The session stays in that window on this computer. Agents use the site, never your password. |
| **Email account** | Mailboxes (IMAP and SMTP) | The address, the IMAP and SMTP servers and ports, a user name and a password. See [Email accounts](#email-accounts). |

OAuth sign-ins use PKCE and a random state, accept only `https` addresses (or `http` to this computer), and follow
no redirects. Tokens are refreshed on this computer shortly before they expire. When a refresh is refused, the
Connection is marked **needs reconnect** and you sign in again. Changing an OAuth app's client ID or addresses
drops its old tokens. If the API or MCP server a sign-in is for (or an API, MCP server, host program or mailbox that uses the Connection) is changed or removed, or the repository such a program runs in is added, replaced or moved to another folder,
while your browser is open, the sign-in saves nothing, confirms nothing and attaches nothing, and tells you to sign in again.

### Email accounts

An **Email account** Connection signs in to one mailbox over IMAP and SMTP. Add one in
**Settings > Integrations > Connections** with **+ Add connection**, then **Email account**.

| Field | What it is |
|---|---|
| **Email address** | The mailbox's address, e.g. `name@example.com`. It is also the Connection's name when you give none. |
| **IMAP server** and **Port** | Where mail is read, e.g. `imap.example.com` and `993`. |
| **SMTP server** and **Port** | Where mail is sent, e.g. `smtp.example.com` and `465`. |
| **User name** | The name to sign in with. Left empty, it is the email address. |
| **Password** | Secret. It is kept in the operating system's credential store, like every Connection secret, and never in the database or a log. |

- **Gmail** fills in `imap.gmail.com` port 993 and `smtp.gmail.com` port 465. Gmail needs a Google app password,
  which needs 2-Step Verification on the Google account. The form says so beside the password.
- Ports 993 (IMAP) and 465 (SMTP) use TLS from the start. Any other port must offer STARTTLS. Only a server on this
  computer (`localhost`, `127.0.0.1`, `::1`) may be used without TLS. Server certificates are checked as the
  operating system checks them, revocation included, and no certificate is ever accepted that the system refuses,
  with one exception on a Mac (next point).
- **An unknown revocation status.** Some certificates name only a certificate revocation list (CRL) for checking.
  Windows and Linux read CRLs, so there an unknown or unreachable status still refuses the connection. A Mac reads
  no CRL, so every such certificate comes out unknown there: on a Mac, when that is the only problem, the connection
  is made and a line in the log says so. The revocation check stays on, so a certificate the Mac knows to be
  revoked is still refused. The catch: on a Mac, a revoked certificate that only a CRL lists may not be noticed.
  A wrong name, an expired or not yet valid certificate, one that is not trusted, and any of these together with an
  unknown status are refused on every system.
- When a certificate is refused, the message names the server and the real reason: the revocation status could not be
  checked, the certificate was revoked, is for another name, has expired or is not valid yet, is not trusted, or
  no TLS connection could be started (the server may not speak TLS on that port, or only a version this computer
  refuses). Each failure is also written to the log with the server, the protocol, the
  policy errors, the chain flags and the underlying error, never the password, user name or address.
- **Test** signs in to IMAP and lists the folders, then signs in to SMTP and disconnects. It sends nothing. When both
  sign-ins succeed, the status is **works** and says how many folders there are. When either fails (the password is
  refused, a server cannot be reached, or no secure connection can be made), the status is **needs reconnect** and
  says what failed.
- Editing keeps the stored password when you leave the box empty. A new address, server, port or user name with no
  new password makes the Connection **untested** again.
- An email account cannot sign in a web API or an MCP server.
- Over [Cloud Link](#over-cloud-link) an email account is shown and changed by a viewer with full access, like every
  Connection.

## What agents see

- The tools of the integrations offered to their team, with their descriptions.
- `cli_commands`, which lists the discovered commands and what each does for that team: run, ask,
  refused, or never.
- The result of each call: exit code, output (cut at 64 KB) and any error, with secrets removed. A website
  `screenshot` returns an image.
- For an asked call: that it waits for your approval, and later the outcome.

Agents never see a Connection, a secret, a session, a rule they could change, or your sign-in to a CLI of the
integrations. They run their own agent CLI, and its sign-in stays outside the sandbox
(see [Architecture](architecture.md)).

## Over Cloud Link

A remote viewer through [Cloud Link](cloud-link.md) with full access (an Org Admin, or a Workgroup Owner or Workgroup
Member of the computer's workgroup) can do here what the window does: see integrations, approve or decline requests,
answer network requests, see and change Connections and the secrets programs take from them, sign in (OAuth, website
logins and MCP server sign-ins, each finished on the computer, where the browser opens; for a CLI the view names the
command to run on the computer), add, remove or discover APIs, import and change MCP servers, set up programs agents may run, add CLIs, and
**Install** a tool an agent asked for. A Workgroup Visitor sees integrations and changes nothing (see
[What people may do from the browser](cloud-link.md#what-people-may-do-from-the-browser)).

See also: [Features](features.md).
