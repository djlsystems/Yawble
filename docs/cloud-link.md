# Cloud Link

> Cloud Link is a preview.

Cloud Link lets you view and steer Yawble on your computer from a browser somewhere else. You attach the computer
to a cloud site, by default [cloud.yawble.ai](https://cloud.yawble.ai/), and open it there. The browser shows the
app's own screens: Concierge, Teams, Board, Backlog, Documents, Monitor and most of Settings.

The app works fully without it. Nothing is attached until an Org Admin approves the computer's request.

## Pairing

A computer joins an organization by request: you ask from the computer, the site checks the request against the
organization's rules, and one Org Admin of that organization approves it.

1. In the app, open **Settings > Cloud Link**.
2. Check the **Cloud site address**. It is `https://cloud.yawble.ai/` unless you type another. The address must use
   `https`; plain `http` is accepted only for a site on this computer.
3. Press **Attach to an organization**. Before anything is sent, the app says:

   > Attaching hands control of this computer's org-managed settings to the organization. Its Org Admins decide what
   > runs here. You can detach at any time.

   **Continue** goes on; **Cancel** sends nothing.
4. The app asks the site for a code, shows it, and opens your browser at the site's attach page with the code filled
   in (`https://cloud.yawble.ai/attach?code=XXXX-XXXX`). The code is shown too, so you can type it on another device.
5. On the site, sign in (or create an account), choose the organization and workgroup, name the computer and press
   **Attach**. You can choose a workgroup where you are a Workgroup Owner or Workgroup Member, or any workgroup if you
   are an Org Admin; a Workgroup Visitor cannot ask. The site checks the request at once (the organization is active,
   the plan's computer limit, your role, the code is unused and current, this computer is not already attached or
   waiting anywhere, and this version of Yawble is one the site still supports).
6. The request waits for an Org Admin. The Cloud Link icon in the title bar turns **orange**, and the dialog reads
   "Waiting for an Org Admin of *organization* to approve (requested by *person*; expires *time*)" with
   **Cancel request**. Every Org Admin of the organization sees the request on the site. When you are an Org Admin
   yourself, your request is approved at once.
7. When one Org Admin approves, the app connects by itself: there is nothing more to answer on the computer. The icon
   turns green and the dialog shows the attached computer.

You never paste anything into the app. The app keeps asking the site about the request while it waits, less often as
time goes on (at most every 30 seconds). It keeps the request in `cloud-link.json` in its data folder, so closing and
starting the app again picks up the same request and goes on waiting.

**Cancel** before the code is used, or **Cancel request** while the request waits, stops it; the site is told when a
request was already made. A request that an Org Admin approved before your cancel reached the site goes on to connect.

### When a request ends without attaching

The app goes back to **Not attached** and says why, once, as a notice and in the Cloud Link dialog until you close the
message:

| Outcome | What the app says |
|---|---|
| Denied | An Org Admin denied the request (the site names who). |
| Expired | No Org Admin answered in time (the organization's approval expiry), or the code was not used in time. |
| Expired (unknown request) | The site answered the app's poll with 404: it no longer knows the request. The app says "The cloud site no longer knows this attach request." |
| Cancelled | You cancelled the request. |
| Refused | The site's check refused it, and the app names the rule that failed (the plan's computer limit, for example). An app too old for the site is refused with "Update Yawble to attach". |

To try again, press **Attach to an organization** again for a new code.

### Once attached

The Cloud Link dialog shows the organization and workgroup, whether the computer is connected or offline, who
attached it and since when, the computer's name and Yawble version, the yawble-agent item (see
[yawble-agent](#yawble-agent)) and **Detach this computer**. Settings the organization manages show locked with
"Set by *organization*".

### `link.status` and the window's calls

The window reads the link with `link.status`; the same answer is pushed as `link.state` on every change. It carries:

| Field | What it is |
|---|---|
| `state` | `off`, `starting` (a code is shown, not yet used), `awaiting` (an Org Admin must approve), `connecting`, `connected` or `offline` (attached, retrying the connection). |
| `url`, `defaultUrl` | The cloud site address, and the default one. |
| `machineName`, `appVersion` | This computer's name and the app's version. |
| `code`, `codeExpiresAt`, `pairUrl` | While `starting`: the code, when it expires, and the attach page with the code (`<site>/attach?code=XXXX-XXXX`). |
| `awaiting` | While `awaiting`: `{org, workgroup, requestedBy, expiresAt}`; otherwise `null`. |
| `ended` | `{outcome, reason, rule, at}` after a request ended without attaching (`outcome` is `denied`, `expired`, `cancelled` or `refused`; `rule` names the failed rule of a refusal); `null` otherwise, and after `link.dismissEnded`. |
| `instanceId`, `instanceName`, `org`, `workgroup`, `attachedBy`, `attachedAt` | While attached: the computer's id and name on the site, its organization and workgroup, who attached it and since when. |
| `viewers` | Who is viewing. |
| `cloudVersion` | The site's version. |
| `allows.yawbleAgent` | The yawble-agent item (below). |
| `allows.teamMoves`, `allows.teamMovesLinks` | The Team moves item, and whether its owner confirmed the words that let a move make Connections and integrations ([Move team](move-team.md#the-team-moves-switch)). `teamMovesLinks` is true only while `teamMoves` is. |
| `error` | The last error, or `null`. |

The calls: `link.pair` starts a request (step 4), `link.cancel` cancels one that is `starting` or `awaiting`,
`link.dismissEnded` closes the ended message, `link.forget` detaches (or, while a request is `starting` or
`awaiting`, cancels it on the site, best effort, and forgets it, with no ended message), and
`link.setAllows { yawbleAgent, teamMoves, teamMovesLinks }` sets the yawble-agent and Team moves items and confirms the
words of Team moves. They are the window's alone: refused from the site, the
Concierge, a paired program and an agent.

Some calls of a team move are the window's alone as well. Over the Cloud Link they are refused at every access, a read
among them, and are not on its allow list, because the site says who a viewer is and a code seen through the site proves
nothing: `teams.moveKeyPending` and `teams.moveKeyAnswer` (the key code), `teams.moveRemovePreview` and
`teams.moveRemoveCreated` (Remove what the move made), `teams.readyKeepValue` (Keep this value in Ready on this computer), and `integrations.aliasRemove` (Stop doing this). The refusal reads
"This part of a team move is done on the computer itself: use the Yawble window there". A viewer may read
`integrations.aliases` (names only) and may dismiss a move's notes, but the package code is never sent to a viewer, and a
dismissal from a viewer leaves the code.

`integrations.choosePath` (choosing the file of a CLI such as `gh` or `az` that Yawble did not find) is the window's alone
too: Yawble then runs that file, so it is refused over the Cloud Link at every access and is not on its allow list. A
full viewer reads "Choosing a program's file is done on the computer itself: use the Yawble window there"; a Visitor reads
the usual read-only refusal. Any other caller that is not the window (the Concierge, a trigger, a companion client) reads
"Only the person at the Yawble window on this computer can choose a program's file".

When a request ends without attaching, the app pushes `link.state` (now `off`, with `ended` set) and then `link.ended`
once, carrying the same `{outcome, reason, rule, at}`; the window shows it as the notice.

## How it connects

- The desktop app makes one outbound WebSocket connection to the site. It opens no listening port and needs no
  inbound firewall rule.
- The site relays each viewer's calls over that connection. The app answers them with the same handlers as the
  desktop window, after the checks below.
- While someone is viewing, the app sends its live updates (terminal output, state changes) up the same connection.
  Each one says the least access a viewer needs to receive it (below). A terminal's output goes up only for the
  terminals a viewer has opened, until nobody is viewing.
- The computer's id and secret from pairing are kept in the app's data folder. They are never shown.
- When the connection drops, the app reconnects on its own, waiting a little longer each time (up to 30 seconds).
  The status reads **Not connected (retrying)** meanwhile.
- The app's state is one of `off` (not attached), `starting` (a code is shown), `awaiting` (waiting for an Org
  Admin), `connecting`, `connected` and `offline` (not connected, retrying). The Cloud Link icon in the title bar is
  dim when off, orange while awaiting, green when connected and red when offline.

## What a remote viewer can do

A remote viewer can do what you can do in the window, with the exceptions below. That includes reading and telling
teams, answering their questions, the board and backlog, approving integration requests, answering network
requests (allowing a host an agent was refused, like any other policy change), running the guardrail check, and
changing agents and teams. A network request shows in the remote view's **Needs you** with the same four buttons; if
the computer refuses the answer, the item says why and to answer it in the window. A tool request shows there too,
with the same **Install** and **Not now** as the window (and **Check again**, where the app offers it), for a viewer
with full access; a Workgroup Visitor sees the request without the buttons. The install runs on the computer, and
Windows may ask there for an administrator's permission.

A team's environment variables show their names only. Each value reads **set on the computer** and never leaves it,
for a full viewer and a Workgroup Visitor alike. A full viewer can add a variable, remove one, or type a new value over a hidden
one; a variable saved untouched keeps its value. A value the computer itself cannot read (its data came from another
computer) reads **enter this value again** instead; a full viewer can type it again.

A backlog item has a type: Fix, Feature, Infrastructure, Research or Other. A remote `backlog.add` and
`docs.moveToBacklog` carry `type` like the window's and are refused without one (or with an unknown one) with "type
must be one of: Fix, Feature, Infrastructure, Research, Other"; `backlog.edit` takes `type` to change it; `backlog.list`
and `backlog.item` answer with each item's `type`. The Concierge's `backlog_add` needs `type` too, over the Cloud Link
as in the window, and its `backlog_list` and `backlog_item` show it next to the state (`B006 [pending] [Fix] …`).

Calls from a viewer run as that viewer. Every remote call that changes something, and every refused call, is
written to `cloud-link-audit.log` in the app's data folder, with the time, the viewer and the method.

### Files and long texts

A remote view sends a large file or a long text to the computer in pieces, so no message on the connection is large.
This covers a document added or edited in Documents, images attached to a message (to the Concierge, to a Manager,
with an answer), a script's file, a script made from a file, and a backlog item's text. Anything up to about 256 KB
goes in one message.

- The view begins with `uploads.begin { size }`; the app answers `{ id, chunkBytes }`. The size is at most 25 MB,
  the largest document.
- It sends the pieces in order with `uploads.chunk { id, index, base64 }`. A piece holds at most `chunkBytes`
  (512 KiB).
- It then makes the call the content is for, with `uploadId` in place of the content: `docs.upload` (in place of
  `base64`), `docs.write` and `scripts.write` (`text`), `scripts.import` (`file`), `backlog.add` and `backlog.edit`
  (`body`), and each image of `images` in `concierge.send`, `bus.tellManager` and `bus.answer` (`base64`). The app
  puts the content into the call before it runs, so the call is checked, refused and recorded exactly as one that
  carries the content. `uploads.cancel { id }` drops an upload.

An upload belongs to the view that began it: another view, another person and the app's own window are told it does
not exist. Only a full viewer can send pieces. A piece out of order, too large or past the size the upload began with
ends the upload. The pieces wait in `uploads/` in the app's data folder, which no team, member or agent can reach,
under a name the app makes; an upload nobody adds to for ten minutes is removed, and so is everything there when the
app starts. One view has at most 8 uploads open, and all views together 32. The pieces are not written to the audit
log; the call that uses them is.

A view of a computer whose app does not know these calls sends the content in one message.

## Read-only viewers (Workgroup Visitors)

The site marks each call with the viewer's access: `full` for a Workgroup Owner, a Workgroup Member or an Org Admin,
`read` for a Workgroup Visitor. The app checks it on every call. A call with no access, or any value other than exactly
`full` or `read`, is refused and nothing runs. The app's hello on the connection lists `"access"` in its `caps`; the
site lets a Workgroup Visitor open only a computer that says it.

A read-only viewer sees the same screens and gets the same live updates. The remote view shows a
**Read-only (Workgroup Visitor)** chip and turns off the buttons that would change something. They can:

- see the overview, teams, members, the Monitor, deliverables, goals and the questions waiting;
- read the board, the backlog, cards and the team's documents;
- see integrations, their requests and calls, the programs agents may run and their runs, network and tool requests;
- read the logs, the backup list, the agents and their versions, settings and policies as shown;
- watch the org dashboard: the computer's summary and its live logs (below);
- browse members' code.

They cannot change anything. Telling a manager, answering a question, approving or declining a request, answering a
network or tool request, creating, editing, moving or deleting anything (a goal too, or a deliverable's goal), running the guardrail check, saving a
policy or a setting, git actions, and terminals (opening, attaching to - even just to watch - typing into, resizing
or stopping a member's terminal or a host terminal: `terminal.attach` is refused like the others, so there is no
read-only terminal view) are all refused with:

> You have read-only access to this computer (Workgroup Visitor). Ask a Workgroup Member or a Workgroup Owner for more.

Each refusal is written to `cloud-link-audit.log` like other refusals. Every method the Cloud Link allows is listed in
`RemoteAccess` as a read or a change; a method that is not listed counts as a change, so a new one is refused for
read-only viewers until it is listed as a read.

### Live updates and access

Each live update the app sends up is `{"type": "event", "event": "<name>", "data": ..., "access": "read" | "full"}`.
`access` is the least access a viewer needs to receive it. The site delivers an update marked `full` to full viewers
only, and one marked `read` to every viewer. An update with no `access`, or any other value, is for full viewers only.

These updates are marked `read`; every other one, and any the list does not name, is `full`:

| Event | What it is |
|---|---|
| `board.changed`, `lease.changed`, `network.asksChanged`, `tools.asksChanged`, `folder.asksChanged`, `teams.changed`, `overview.changed` | "Ask again": no data. |
| `concierge.turn`, `concierge.update`, `concierge.plan` | A Concierge chat's reply as it streams, updates posted to it, and its plan. |
| `org.summaryChanged`, `logs.tailEntry` | The org dashboard's summary and live logs (below). |
| `code.changed` | A change in a member's code, for a code browser a cloud viewer opened. |

Terminal output and terminal state (`terminal.output`, `terminal.state`) are `full`: a Workgroup Visitor has no terminal. So are
the Cloud Link's own state (`link.state`), `connections.changed` and `tools.installProgress`.

The remote view learns its access from `core.getInfo`: over the Cloud Link the answer carries
`"remoteAccess": "full"` or `"remoteAccess": "read"`. In the window on the computer the field is absent.

## Signed calls

The site relays each call with the viewer's `user` and `access`. Without signing, the app has only the site's word for
both: whoever controls the site, its database or the relay could make calls as any viewer. With signing, a call the app
accepts carries a signature from a device key that you approved **in the Yawble window on this computer**, and the
access it runs with comes from the app's own record.

### What it protects, and what it does not

- It protects against a site (server, database or relay) that invents a call, changes a call's method or parameters,
  sends a call meant for another computer to this one, replays a call, or raises a viewer's access. None of these
  pass the checks below.
- It does not protect against the site changing the remote view itself. The remote view's code is served by the site,
  so a site that is compromised can serve changed code to a browser you have open, and that code can make the browser
  sign calls with its enrolled key. Signing makes the site's server alone unable to act as you; it does not make a
  browser page the site serves trustworthy.
- Replays are caught while the app runs: the nonces it has seen are kept in memory for 120 seconds. A call replayed
  within its 60-second window right after the app restarts is not detected.
- The site's own reads for its org dashboard (below) are not signed: they run with read access, as before.

### Device keys

Each browser (each origin of the remote view) has one ECDSA P-256 key, made by WebCrypto as non-extractable and kept
in the browser's IndexedDB. Its public key travels as SPKI DER in base64url without padding. Its **kid** is the
lowercase hex SHA-256 of that DER (64 characters). Its **fingerprint**, shown in the window and in the remote view, is
the first 8 bytes of that hash in uppercase hex, in four groups: `A1B2-C3D4-E5F6-0718`.

### Enrolling a browser

1. The remote view calls `device.enroll {deviceName, publicKey}`. The app answers `{kid, fingerprint, state}` and
   records a **pending** request for the call's `user`. `deviceName` is trimmed and must be 1 to 60 characters with
   no control characters, and `publicKey` a P-256 key; otherwise the call fails with `bad_params`. A key already
   enrolled answers `enrolled`; one already pending keeps its first request. At most 6 requests wait per user and 20
   in all (`too_many_requests`); a request waits 10 minutes, then it is dropped.
2. The window shows the request: the person (as the site names them: check it), the device name, the fingerprint and
   the access to give. **Approve** or **Deny** there. Only the window can approve: `link.` calls are refused from the
   site, and the Concierge, a companion or an agent is refused too (`person_only`).
3. The remote view asks `device.status {kid}` until it reads `enrolled`, then signs every call. The answer is
   `{state, signing}`: `state` is `pending`, `enrolled`, `denied` (kept for 10 minutes) or `unknown`, and only for the
   calling user's own requests and keys: anyone else's is `unknown`. `signing` is the computer's signing mode (`off`,
   `warn` or `required`, the same value `link.devices` gives), on every answer.
4. A `denied` answer, from `device.status` or `device.enroll`, also carries `deniedAt` and `retryAt` (UTC ISO times):
   `retryAt` is 10 minutes after `deniedAt`. Until then `device.enroll` with the same key answers `denied` again and
   makes no request; after it the state is `unknown` and `device.enroll` makes a new pending request. Other answers
   carry neither field.
5. Within those 10 minutes the window can still allow the browser (**Denied recently**, `link.allowDeniedDevice`
   below): the key is enrolled at once and the browser's next `device.status` reads `enrolled`, with no second
   `device.enroll`.

Once the app keeps Org Admin browser keys, an Org Admin can also approve the request from Yawble Cloud; this version
does not yet: see "Approvals from Yawble Cloud" below.

`device.enroll` and `device.status` are open to every viewer, with any access and unsigned, in every mode; the site's
own session cannot call them.

### Signing a call

A signed call has `sig` and no outer `params`:

```json
{ "type": "call", "id": "...", "method": "teams.list",
  "sig": { "v": 1, "kid": "<64 hex>", "nonce": "<16 random bytes, base64url>", "ts": 1796270044821,
           "p": "<the params as JSON text>", "s": "<signature, base64url>" } }
```

`s` is the ECDSA P-256 / SHA-256 signature (IEEE P1363, 64 bytes) of the UTF-8 of these six lines joined with `\n`,
with no newline at the end:

```text
yawble-call/1
<the computer's instance id>
<method>
<lowercase hex SHA-256 of the UTF-8 of p>
<nonce>
<ts, Unix milliseconds>
```

The app rebuilds this text with its own instance id, the call's `method` and the hash of `p`, so a call sent to
another computer, a changed method or changed parameters fail. The call runs with `p` as its parameters; any outer
`params` the site adds are ignored.

### The checks, in order

1. `sig` has the right shape: `v` 1, `kid` 64 lowercase hex, `nonce` 22 base64url characters, `ts` an integer, `p` a
   string holding a JSON object, `s` base64url of 64 bytes. Otherwise the reason is `malformed`.
2. `kid` is a key enrolled on this computer (`unknown key`; a removed key is unknown).
3. The key's person is the call's `user` (`another person's key`).
4. `ts` is within 60 seconds of this computer's clock (`stale`: the device's clock may differ from the computer's).
5. The signature verifies (`bad signature`).
6. The key has not used this nonce in the last 120 seconds (`replay`). At most 10,000 nonces are kept per key; over
   that, calls are refused as `replay` until older ones pass the 120 seconds.
7. The call runs with the lower of the person's access recorded on this computer and the site's `access`: the site can
   lower a viewer, never raise one. Then the usual checks apply with that access.

A refused call answers
`{"code": "remote_bad_signature", "message": "This call's signature was refused (<reason>).", "reason": "<slug>"}` and is
written to `cloud-link-audit.log` with that message. `reason` names the check for programs; the message keeps the words:

| Reason in the message | `reason` |
|---|---|
| `malformed` | `malformed` |
| `unknown key` | `unknown_key` |
| `another person's key` | `another_persons_key` |
| `stale` | `stale` |
| `bad signature` | `bad_signature` |
| `replay` | `replay` |
| `bad device key` (Yuri calls only, below) | `bad_device_key` |

### Yuri calls

The site's Yuri page sends a person's one-off action in the session `yuri`, signed at Confirm by the same browser key the
remote view uses, with that key beside it:

```json
{ "type": "call", "session": "yuri", "id": "yuri-...", "method": "...", "user": "...", "access": "full",
  "sig": { "v": 1, "kid", "nonce", "ts", "p", "s" },
  "deviceKey": { "publicKey": "<SPKI DER, base64url>", "kid": "<64 hex>", "fingerprint": "..." } }
```

`sig` and `deviceKey` are both optional. `deviceKey` is read only in the `yuri` session; every other session's is ignored.

- **Signed, with a key already approved** for the call's `user`: checked and run exactly as a viewer's call, with the
  lower of the person's recorded access and the site's.
- **Signed, with a key not approved yet, and `deviceKey`:** the shape of `sig` is checked first, as for any call (a
  malformed `sig` is `malformed`, whatever `deviceKey` holds). Then, as `sig.kid` is not an approved key,
  `deviceKey.kid` and `sig.kid` must both be the SHA-256 of `deviceKey.publicKey` (a P-256 key), otherwise
  `bad device key`. Then `ts`, the signature (against `deviceKey.publicKey`) and the nonce are checked as for any call,
  in that order. Only a call that passes all of them is **held**, and
  the window shows its request: "**Approve this browser and run**" or "**Not now**". A forged, stale or replayed call
  never makes a request. The fingerprint shown is computed from `publicKey`; `deviceKey.fingerprint` is not used. At most
  6 requests wait per user and 20 in all (the same limits as enrolment requests, counted apart); over that the call is
  refused at once as `unknown key`.
  - **Approve this browser and run** enrols the key for the call's `user`, as `link.approveDevice` does (a person new to
    this computer gets `full`; a person already here keeps their access), then checks `ts` again and runs the held call
    with `p`. Its next Yuri action, and the remote view from that browser, need no prompt.
  - **Not now** refuses the call as `unknown key`; the key stays unapproved.
  - **No answer** by the time `ts` leaves its 60 seconds: the site is answered `unknown key`. The request stays in the
    window for 10 minutes; approving it then enrols the key, runs nothing, and the audit log says "Approved the browser;
    the action itself had expired. Ask Yuri again."
  - Held calls and their requests live in memory only: a restart forgets them, and detaching the computer refuses them.
- **Signed, with a key not approved yet, and no `deviceKey`:** `unknown key`, as for any call.
- **Unsigned:** as any unsigned call in the mode (`required` refuses it with `remote_unsigned`; `warn` runs and logs it;
  `off` runs it). An unsigned Yuri call never shows a prompt. With signing `off`, `sig` and `deviceKey` are ignored.

The audit log gets a `waiting:` line naming the key's fingerprint when a call is held, then the call's outcome; never its
parameters.

### Signing modes

Settings › Cloud Link offers three modes; the default is **warn**.

| Mode | A call without `sig` | A call with `sig` |
|---|---|---|
| `off` | Runs as before. | `sig` is ignored: it runs as an unsigned call. |
| `warn` | Runs as before. The Diagnostics log gets `Cloud Link: unsigned call <method> from <user>`, at most once per user and method in 10 minutes (the line says how many were not written). The parameters are never logged. | Checked as above. |
| `required` | Refused: `{"code": "remote_unsigned", "message": "This device is not enrolled on this computer. Enrol it in the remote view, then approve it in the Yawble window on the computer."}` | Checked as above. |

In every mode these run unsigned (and `warn` does not log them): `device.enroll` and `device.status`, and the site's
own reads for its org dashboard, which come in the site's session `org-hub` with read access: `org.summary`,
`org.summary.watch`, `org.summary.unwatch`, `logs.tail`, `logs.untail` and `stats.workSeries`.

#### When the organization sets the mode

An organization's computer policy can decide the mode. Then `signing` (in `link.devices` and in every `device.status`
and `device.enroll` answer) is the mode in effect, and `signingManagedBy` is `{org, version}`: the organization's name
(null when it is not named) and the policy version. Without a policy `signingManagedBy` is null; an older computer
leaves the field out, and the window and the remote view read that as null.

- In Settings › Cloud Link the three choices show the mode in effect, locked, with "<Mode>, set by <Organization>".
  The window reads `signingManagedBy` from the core first and falls back to the policy it already loaded.
- `link.setSigning` is refused with `policy_locked` ("the signed-calls mode is set by your organization's computer
  policy"). The window words it "Your organization sets this mode, so it cannot be changed here."
- Enrolling, approving, denying and removing browsers work as in any mode.

### What the remote view shows

The remote view keeps a banner in one corner while its browser needs attention. It never raises it from the status
check alone:

- **Waiting for approval**: after `device.enroll`, with the fingerprint to compare. "Approve it in the Yawble window on
  the computer; check the fingerprint <fingerprint>." It follows `device.status` until the request is approved, denied
  or gone.
- **This device is not enrolled on <computer>**: shown only when the computer is in **required** mode (or did not say
  its mode) and a call from this view was just refused for a missing or unknown key: `remote_unsigned`, `unknown key`
  or `another person's key`. In **warn** and **off** nothing is refused, so nothing shows. The banner offers a device
  name and **Enrol**, and says when a request was denied or expired (10 minutes) and when it can ask again. It goes
  when the device is enrolled, or when the computer's mode is no longer required.
- **This device's clock differs from <computer>**: a call refused as `stale`. It is not an enrolment problem: the banner
  says to set this device's clock, and that enrolling again will not help. It shows only in **required** mode.
- **This view cannot sign its calls**: the browser gives the page no place to keep a device key.

**Not now** hides the banner until the computer asks again.

### What the app keeps

`cloud-link-devices.json`, next to `cloud-link.json` in the app's data folder, holds the mode and, per person, their
access and enrolled devices (kid, public key, name, when enrolled, when last used; the last use is written at most once
a minute). Pending requests, denials (each keeps the whole request: name, public key, user, cloud access, when
denied), held Yuri calls and seen nonces live in memory only. Detaching the computer (here or on the site)
deletes the file. With no file, the mode is `warn` and no one is enrolled.

### The window's calls

The window reads and changes all of this; every one of these is refused from the site:

- `link.devices` answers `{signing, people: [{user, access, devices: [{kid, fingerprint, name, enrolledAt, lastUsedAt}]}],
  pending: [{kid, fingerprint, name, user, cloudAccess, requestedAt}],
  denied: [{kid, fingerprint, name, user, cloudAccess, deniedAt, retryAt}],
  yuriRequests: [{id, user, method, params, kid, fingerprint, requestedAt, expiresAt}]}`. A Yuri request's `params` is the
  signed `p` as JSON text; `expiresAt` is 10 minutes after `requestedAt`. `denied` (**Denied recently** in the window)
  lists the requests denied in the last 10 minutes, oldest first; `retryAt` is 10 minutes after `deniedAt`.
- `link.approveDevice {kid, access: "full" | "read"}`, `link.denyDevice {kid}`, `link.removeDevice {kid}`,
  `link.setDeviceAccess {user, access}` and `link.setSigning {mode: "off" | "warn" | "required"}` each answer the same.
- `link.allowDeniedDevice {kid, access: "full" | "read"}` allows a browser denied in the last 10 minutes after all: as
  `link.approveDevice` does, the key is enrolled for the request's person (created if new, their access set), with
  `access` lowered to never exceed the `cloudAccess` the request came with. The denial is dropped, the change saved and
  `cloud-link-audit.log` gets `allowed the denied browser <fingerprint> with <access> access`. It answers the same. A
  `kid` not denied, or denied more than 10 minutes ago, fails with `not_found`; a key enrolled meanwhile for someone
  else is refused (`bad_params`) and nothing changes; a `kid` that is not 64 lowercase hex or an `access` other than
  `full` or `read` fails with `bad_params`. Approving another person's request for the same key leaves this denial
  listed.
- `link.answerYuriRequest {id, approve: true | false}` answers a Yuri request ("Approve this browser and run" or "Not
  now", above) and answers the same. An id that is not waiting (unknown, answered, or past its 10 minutes) fails with
  `not_found`; a missing `id` or an `approve` that is not a boolean with `bad_params`.
- The push `link.devicesChanged` carries the same answer to the window on every change. It is never sent to the site.
- An app that keeps Org Admin browser keys also carries them in the answer; this version keeps none and leaves these
  fields out, and the window reads a missing list as empty: `adminKeys` (`{kid, admin, deviceName, fingerprint, via,
  grantedBy, since}`, `via` being `attach`, `window` or `granted`), `offeredKeys` (`{kid, admin, deviceName,
  fingerprint}`), `revokedKeys` (`{kid, admin, deviceName, fingerprint, revokedBy, revokedAt, listed}`),
  `storesFull`, `cloudApprovals` (true or false), `keysAt`, `attachOffer` (`{kid, admin, email, fingerprint}` or null)
  and `notices`. A pending request has `waitingCloud` while it also waits in Yawble Cloud, and a
  denied one `deniedBy` (`window` or `cloud`). The calls that change them are in "Approvals from Yawble Cloud" below.

### Approvals from Yawble Cloud

This version of the app does not keep Org Admin browser keys yet. Each call listed at the end of this section answers
`unavailable` ("this computer does not keep Org Admin browser keys yet"), and `link.devices` carries none of the extra
fields below. The window therefore hides the whole **Approvals from Yawble Cloud** section, its heading and switch
included, and approves browsers itself as described above. The section appears by itself once `link.devices` carries
`cloudApprovals`, true or false. What follows is what the window is built to show then.

An Org Admin can approve a browser's request from Yawble Cloud as well as in the window. The computer accepts a
cloud approval only when it is signed by an Org Admin's browser key that this computer trusts, so the site alone
cannot approve a browser. Approving, denying, removing, setting access and the signing mode in the window work as
described above, and the window can overrule an Org Admin's denial with **Allow it after all**.

In Settings › Cloud Link, under **Approvals from Yawble Cloud**, the window shows:

- **Approvals from Yawble Cloud** on or off (on by default once a key is usable), and when the key list from Yawble
  Cloud last arrived.
- **Admins who may approve browsers**: each usable key with its admin, device name, fingerprint, how it is trusted
  (a root trusted at attach or in Settings, or granted by another admin's key) and since when. **Remove** revokes
  that one key on this computer only.
- **Trust an admin key…** opens a dialog listing the keys the organization lists that this computer does not trust
  yet, each with its fingerprint. **Trust** makes that key a root here. The key comes from Yawble Cloud, so the
  fingerprint is compared with Settings › Cloud Link on another computer that already trusts it, or where the
  browser is enrolled.
- **Revoked admin keys**: each revoked key with who revoked it and when. **Trust again** asks first, because the key
  becomes a root here: it can approve browsers on this computer and revoke every other admin key here. It overrides
  the revocation on this computer only, other keys are unaffected, and the key is usable only while Yawble Cloud
  lists it. A key Yawble Cloud does not list shows "Not listed by Yawble Cloud: an Org Admin must Restore it there".
- A notice for each browser approved from the cloud, each new admin key and each revocation, with **Remove** for a
  key that may approve, **Trust again** for a revoked one, and **OK** to dismiss it.
- When the stores of admin keys and revocations are full (7), the notice "Cloud approvals are stopped on this
  computer: it holds too many admin key revocations. Detach and attach again to start over." The window still
  approves browsers.
- **Denied recently** says "by an Org Admin in Yawble Cloud" for a denial that came from the cloud.

When an Org Admin attaches the computer and their browser has a registered key, the Cloud Link dialog offers it once
after the computer connects: "Let <admin> (<email>) approve browsers on this computer from Yawble Cloud? Their
browser's fingerprint: A1B2-C3D4-E5F6-0718." **Trust** makes the key a root with `via: attach`; **Not now** leaves
it to **Trust an admin key…**. The same comparison hint applies, and the attach page is served by Yawble Cloud too.

A browser request that also went to Yawble Cloud shows "Also waiting for an Org Admin in Yawble Cloud" in the
approval dialog and in Settings. When an Org Admin there approves or denies it, the request leaves the list and the
dialog closes.

The window's calls, each answering like `link.devices`, refused from the site and from the Concierge, a companion or
an agent (`person_only`):

- `link.trustAttachedAdminKey` and `link.dismissAttachedAdminKey` answer the attach notice.
- `link.trustAdminKey {kid}` trusts an offered key, `link.removeAdminKey {kid}` removes a key, and
  `link.trustAdminKeyAgain {kid}` trusts one revoked key again.
- `link.setCloudApprovals {on}` turns approvals from Yawble Cloud on or off, and `link.dismissAdminNotice {id}`
  dismisses a notice.

A computer that keeps no admin browser keys answers each with `unavailable`.

## Embedded in the cloud page

The cloud opens the remote view in a frame as `/i/<id>/ui/remote.html?embed=1&theme=light|dark&view=<token>`. With `embed=1`
the cloud draws one left pane (its own items, then this computer's sidebar items) and one theme switch for the whole
page; the remote view publishes its sidebar to the cloud and does what the cloud asks, over the contract below.
`remote.html` without `embed=1` is the plain remote view, with its own sidebar and theme switch. In embed mode the
viewer's own stored remote theme is neither read nor written: the theme comes from the `theme` query parameter at
load, then from `yawble.theme` messages.

The frame is sandboxed with no `allow-same-origin`: the view runs in an opaque origin, with no cookie and no storage of
the cloud site (what it would keep in the browser, such as pane sizes, lasts while the page is open). Its socket
(`rpc` next to the page) opens with the view token in the page's address, `rpc?view=<token>`. A token opens one socket
once, so when the socket connects anew the view asks the cloud page for a new token (`yawble.viewToken.ask`) and
connects with the answer; with no answer it asks again after the same growing wait as any reconnect
(`shell/src/renderer/src/remoteViewToken.ts`). Without `view` in its address the view connects to `rpc` as it is.

The contract (the cloud has the same text; the TypeScript types are in `shell/src/shared/embedContract.ts`, the
desktop's side in `shell/src/renderer/src/embed.ts`):

```text
CONTRACT (window.postMessage; the desktop takes a message only from window.parent at its location.origin, the cloud's, and posts to the parent at that origin; the cloud takes a message only from the frame's window at the opaque origin "null"; anything else is ignored)
Desktop to cloud: {type:'yawble.nav', version:1, nav} each time anything in it changes, and once on load. nav =
  { places: [{id, label, icon, badge|null, active, disabled}],   // New chat, Concierge, Teams, Goals, Deliverables, Backlog, Kanban board, Scripts, Documents, Monitor, Logs: the same ids/order as Sidebar.vue
    teams:  [{id, name, dot:'idle'|'running'|'waiting'|'queued'|'paused'|'attention', badge|null, active}],
    canNewTeam: bool,
    chats:  [{id, title, active, busy:'deleting'|null, actions:[{id, label, danger}]}],
    runSlots: string|null,           // the line under the sidebar today
    readOnly: bool }                 // a Workgroup Visitor's view
  icon is a short key: newChat, concierge, teams, goals, deliverables, backlog, kanban, scripts, documents, monitor, logs; the cloud draws its own icon for a key it knows.
Cloud to desktop: {type:'yawble.navigate', to:{kind:'place', id} | {kind:'team', id} | {kind:'chat', id} | {kind:'newTeam'} | {kind:'chatAction', id, action}} does exactly what the same click in the desktop sidebar does (including the confirm dialogs for a chat's actions, drawn inside the frame).
Cloud to desktop: {type:'yawble.theme', theme}.
Desktop to cloud: {type:'yawble.ready', version:1} once it listens.
Desktop to cloud: {type:'yawble.viewToken.ask', version:1} when its socket connects anew; the cloud answers {type:'yawble.viewToken', token} (a new view token for this computer, or null).
```

The values the desktop sends:

- **Places**, in this order, as `id` / `icon`: `newChat` / `newChat`, `concierge` / `concierge`, `teams` / `teams`,
  `goals` / `goals`, `deliverables` / `deliverables`, `backlog` / `backlog`, `board` / `kanban` (label Kanban board),
  `scripts` / `scripts` (label Scripts), `documents` / `documents`, `monitor` / `monitor`, `logs` / `logs`. There is no Terminal and no Help place: an agent's terminal is in
  its pane on the team page, and the version and help links are in Settings, which the cloud's own settings button
  opens. Settings itself is not a place. `badge` is a number: Teams has the
  number of teams, Deliverables the number of open deliverables; otherwise, or when it is 0, `null`. `active` is the screen
  shown now; New chat and Logs are never active. `disabled` is `false`.
- **Teams**: `id` is the team's number. `dot` is `running`, `queued`, `paused` or `idle`, as the sidebar's dot; the
  cloud draws a value it does not know as idle. `badge` is how many of its agents are running, or `null`. `active`
  is the team whose page is open.
- **Chats**: `actions` are `{id:'rename', label:'Rename', danger:false}` and `{id:'delete', label:'Delete', danger:true}`,
  and none for a read-only viewer. `busy` is `'deleting'` while the chat is being deleted.
- **runSlots** is the line under the sidebar, such as `Run slots: 1 / 4 in use · 0 queued`, or `null` before the
  computer's first answer. **canNewTeam** is `false` for a read-only viewer.

What the desktop does with the cloud's messages:

- `{kind:'place', id}` takes an `id` from the places above; `{kind:'team', id}` a team's number; `{kind:'chat', id}`
  and `{kind:'chatAction', id, action}` a chat's id, with `action` `rename` or `delete`.
- Delete asks **Delete this chat?** in the frame first; Rename asks for the new title in the frame.
- A message is ignored, as a missing or turned-off button would be, when the team or chat is not in the nav, when a
  read-only viewer asks for New team or a chat's action, or when a Delete is asked while a chat is being deleted. A
  message with another `type`, an unknown `kind`, place, action or theme, or the wrong origin or source is ignored.
- The desktop posts to its own origin only (`location.origin`) and takes messages only from its parent window.
  Opened outside a frame, it posts nothing and listens to nothing.

## Capabilities in the hello

When it connects, the app sends a hello: `{"type": "hello", "name", "os", "version", "caps": [...], "actionKid",
"policy"}`. `caps` says what this computer understands:

| Cap | Meaning |
|---|---|
| `access` | The app checks each call's `access` and refuses a read-only viewer's changes (above). |
| `summary` | The app answers `org.summary`, `org.summary.watch` and `org.summary.unwatch`, and pushes `org.summaryChanged` while watched (below). |
| `logsTail` | The app answers `logs.tail` and `logs.untail`, and pushes `logs.tailEntry` while tailed (below). |
| `actions` | The app takes signed organization actions (below, "Organization actions"). |
| `killSwitch` | The app answers `computer.killSwitch`: pause every team and stop every run (the cloud lets only an Org Admin send it). The cloud tells an older computer apart by it. |
| `killHold` | The app keeps the Kill Switch hold (`computer.killSwitch` with hold, and `computer.killSwitchOn`). |
| `deviceList` | The app reports the enrolled browsers up (`devices.report`) and takes `device.remove` down. |
| `agentAccess` | Listed only while the yawble-agent item is on: the app takes yawble-agent's access on the link (`agent.access`, `agent.access.renew`, `agent.access.ended`). |
| `teamKeys` | Listed once team key reservations are wired: the app reserves its teams' keys and branch parts over the link. |
| `policy2` | Listed once wired: the computer policy messages (`desktop.latest`, `policy.status`, `policy.applied`, `agents.report`). |
| `teamMoves` | Listed only while the **Team moves** item is on (below): the app takes part in moving a team over the link. |
| `teamMovesCheck` | Listed with `teamMoves`: the app shows the two codes of a move, the key code before the move and the package code after it (see [Move team](move-team.md#secrets)). |
| `teamMovesLinks` | Listed with `teamMoves`, and only when the owner confirmed the words of Team moves: a move may make the team's Connections and integrations on this computer, and read them from it. |

The hello also has a field `teamMovesLinks`, `"confirmed"` or `"unconfirmed"`, while the Team moves item is on. It says
whether the owner confirmed those words. The cap of the same name is listed only when it is `"confirmed"`. A hello with no
such field comes from an older version. The site makes a move create nothing unless both the cap and the field say
`"confirmed"` on both computers: a hello without the field counts as older, and one with the field but not the cap, or
the field `"unconfirmed"`, as unconfirmed. A change of the item or of the confirmation reaches the site without a restart of the app.

**The kind of a move.** `links` in `teams.movePreview`, `teams.moveKeyCheck`, `teams.moveExport` and `teams.moveImport`
says whether the move creates Connections and integrations. The kind is part of the key code the person compares, so the
site cannot tell the two computers different kinds. After a computer has shown the key code of a move, another kind in a
later message about that move is refused `move_changed` before anything is downloaded, sealed or written; a key check
file without a kind is not confirmed. `moveKeyCheck` takes the same `not_allowed` check as the others when the computer
has not confirmed the words. Every move with secrets seals a hash of the settings with them (the word `none` when the
package has no `setup.json`), and `moveImport` compares it before the first row: `settings_changed` for a different one,
`secrets_not_tied` for a package with no hash, and `secrets_wrong_key` when the key is not held or does not open them.
The refusal is in `MoveReady`'s reason, and nothing was written. By name, a move writes a secret only into a Connection
the person confirmed at this computer's own window: the app keeps that confirmation out of every answer and package, and a
save over the link never gives it, so such a Connection's secrets come back as secrets to set again.

`actionKid` is the organization key the app pinned (64 hex), or `null` before the first. `policy` is `{"version": n}`, the
computer policy applied, or `null` when none.

The site shows a computer whose hello lacks `summary` as "update Yawble to appear here" on the org dashboard.

## Organization actions

Actions the organization's Org Admins approve (script runs, pushes, rollbacks, the computer policy) reach this computer as
**bundles** signed with the organization's action key. The site relays them; it cannot make one this computer will run.
The code is `core/src/Yawble.Core/Link/ActionKeyTrust.cs`, `ActionBundleVerifier.cs`, `ActionDeliveryClient.cs`,
`OrgActionsStore.cs` and `OrgActionHandlers.cs`.

### The organization key

- **Wire rules.** ES256 (ECDSA P-256, SHA-256), signatures in IEEE P1363 form (64 bytes); public keys as SPKI DER;
  both base64url without padding. `kid` is the lowercase hex SHA-256 of the SPKI DER; the fingerprint is its first 8
  bytes in uppercase hex, in four groups (`A1B2-C3D4-E5F6-0718`). Times are UTC, `yyyy-MM-ddTHH:mm:ss.fffffffZ`.
- **`action.key`** (site → app): `{type, org, current: {kid, publicKey, alg: "ES256", fingerprint, created}, chain:
  [{kid, publicKey, prevKid, created, endorsement}], repin}`. A message whose `current` is not a P-256 key with that kid,
  or whose `alg` is not `ES256`, is ignored.
- **First pin.** With no pin, `current` is pinned at once, with its org id: the trust of the attach itself. The window
  shows a notice with the fingerprint until OK (`link.dismissActionKey`); its "This is not my organization" is the detach.
- **Rotation.** Each link of `chain` (oldest first, at most 20) must follow the key before it (`prevKid`), be its own
  key's kid, and carry the key before's signature (`endorsement`) over the rotation text: the UTF-8 of
  `yawble-action-key/1`, the org id, the new kid, the new public key and `created`, joined with `\n`, no newline at the
  end. The last link is `current`. Then `current` is pinned and the key before it kept for grace. Nobody is asked; an
  Activity line says the key was renewed.
- **Re-pin.** `repin: true` pins nothing. The new key waits for the window's **Trust the new key**
  (`link.trustActionKey {kid}`: pinned, the old pin dropped, the hello sent again with the new `actionKid`) or **Not now**
  (`link.dismissActionKey`: hidden until the site asks again). Every bundle meanwhile is refused `bad_signature`, summary
  "Organization key not confirmed on this computer".
- **A chain that fails** (a bad endorsement, a broken `prevKid`, no chain, a chain that does not end at `current`,
  another org, more than 20 links): no offer to trust. Every bundle is refused `bad_signature`, summary "Organization
  key change could not be verified", until the computer is detached and attached again.
- **Detach** (the window, the site's `detached`, a site that no longer knows the computer) clears the trust record, the
  journal and the results; the Activity lines stay.

### Bundles

`action` (site → app): `{type, bundle: <base64url of the payload bytes>, sig: {v: 1, kid, s}}`. `s` signs
`"yawble-action/1\n"` followed by the payload bytes, exactly as sent: nothing is re-serialised to verify. The payload is
UTF-8 JSON: `v` (1), `kind` (`run`, `rollback`, `policy`), `bundleId` (`ab_` and 12 characters), `org`, `instance`,
`run` (null only for `policy`), `approval`, `requester {id, email, user}`, `approvers` (0 to 3), `issued`, `expires`,
`nonce`, `kid`, `script {id, version, name, contentHash}` or null, `steps` (run: `{n, method, params, summary, undo}`,
1 to 100; rollback: `{n, undo}`; policy: none), `rollbackOf {run, bundleId}` (rollback), `policy {version, settings}`
(policy).

The app checks, in this order; the first that fails answers `action.result` with `status: "refused"` and that code,
with no ack before it:

| Code | When |
|---|---|
| `bad_bundle` | `bundle` is not base64url. (No bundle id can be read: nothing is answered; an Activity line stays.) |
| `too_large` | The payload is over 4 194 304 bytes. |
| `bad_signature` | `sig.kid` is neither the pinned key nor the one before it, a re-pin waits, a key change failed, or `s` does not verify. |
| `bad_bundle` | Only now are the bytes read as JSON: not JSON, `v` ≠ 1, a required field missing or of the wrong type, `issued` more than 5 minutes ahead, or the payload's `kid` ≠ `sig.kid`. |
| `wrong_target` | `org` is not the pinned org, or `instance` not this computer. |
| `expired` | Now is after `expires`. |
| `replayed` | The `bundleId` is known with another `run`, `instance`, `kind`, `steps` or `policy`; a `policy` whose version is not above the one applied; a `rollback` of a bundle already undone. |
| `disabled` | "Actions from my organization" is Never (never for a `policy` bundle). |
| `declined` | The person answered Not now to Ask me first. |

A bundle that passed: **Run and tell me** answers `action.ack {bundleId, state: "running"}` and runs it; **Ask me
first** answers `action.ack {state: "asking"}` and waits for the window (`link.answerOrgAction {bundleId, run}`); a yes
after `expires` is `expired`, and at `expires` an unanswered one is answered `expired`. A `policy` bundle is never asked
about. The same bundle again (same id, same payload but for `nonce`, `issued`, `kid` and the signature) is answered with
its state or its result, never run twice.

- **Running.** One bundle at a time, through the handler of its kind. `action.cancel {bundleId}` (site → app) stops a
  bundle none of whose steps has started (asking or queued): `cancelled`. After a step started it is ignored.
- **`action.result`** (app → site), once per bundle: `{type, bundleId, run, ok, status, code, stepReached, steps: [{n,
  ok, error: {code, message} | null, undoable}], summary, undoUntil, policyVersion, finished}`. `status` is `done`,
  `failed`, `refused`, `cancelled`, `undone` or `undo_failed`; `ok` is true for `done` and `undone`. `steps` is capped at
  the bundle's step count, `summary` and each `message` cut to 400 UTF-16 units, each error `code` to 64. An error's
  `code` or `message` the step does not have is left out, never sent as `""`; `error` is null when it has neither.
- **Kept.** Each result is kept until the site's `action.result.ack {bundleId}` and sent again after each hello, for 30
  days. A bundle's record (the replay check) is kept until its `expires` + 1 day. A bundle queued or running when the
  app stopped ends `failed` at the next start. All of it is in `org-actions.json` in the data folder.

### Running a `run` bundle

The steps run in order, one at a time; the first that fails stops the bundle (`failed`, `step_failed`, `stepReached`
the step that failed; the steps after it do not run). Before each step the app checks again what the cloud checked
before signing, and a step that breaks one runs nothing (its error code `bad_step`): `n` is its place in the bundle;
`method` (and an undo's) is a letter, then letters, digits or `_`, in 1 to 4 dot-separated parts, at most 80 characters;
`params` (and an undo's) is an object of at most 64 000 characters as compact JSON (a quote, backslash or `\n` counts 2,
another control character 6); `summary` is 1 to 500 characters. Every length counts UTF-16 units.

- **A step** is a call to this computer's methods as the bundle's `requester.user` with full access: the same checks as
  the remote view's calls, the same dispatcher, and a line in the Cloud
  Link audit log naming the step (`org action <bundleId>.<n>`). A refusal is the step's error (`remote_refused`).
- **`agent.run`** (a yawble-agent task) launches the yawble-agent the app installed, on this computer as the person:
  `yawble-agent --no-update-check --output-format stream-json --allow-tools <tools> --action-id <bundleId>.<n> --journal
  -p <prompt>`, with `YAWBLE_INSTANCE_ID` set to this computer's id, at most one hour. Its params: `prompt` (required, at
  most 20 000 characters), `allowTools` (up to 50 tool names), `folder` (an absolute path to start in). Exit 0 is done;
  any other exit fails the step (`agent_failed`, the result line's text as the message).
- **Undo.** A step can be undone by the organization when it is not `terminal.run` and it declared an `undo`, or its
  method is journalled here (a yawble-agent task: the agent journals its own file edits). The result's
  `steps[].undoable` says which, and `undoUntil` is the earliest end of their 30-day windows (null when none).
  `settings.set` and `files.write`, which the cloud also expects a desktop to journal, are not methods of this app.
- **The journal** (`org-action-journal.json`, never sent anywhere): per bundle and step, the method and params, the
  declared undo, the state before and a hash of the state after (methods journalled here), when it ran and the end of
  its 30-day window. Entries past it are dropped; a detach forgets them all.
- **Activity.** A line per step (its output kept on this computer, shown under it), whether it can be undone and until
  when, then the result. There is no Undo button for an organization's action: undoing it is the organization's rollback.

### Undoing: a `rollback` bundle

Its `steps` are the original steps in reverse order (`n` strictly falling, else nothing is undone: `undo_unavailable`),
each with the declared `undo` or null ("restore from your journal"). For each, in that order, the app stops at the first
that cannot be undone; the steps after it are not tried:

1. Its journal entry for (`rollbackOf.bundleId`, `n`): missing, past its 30 days, already undone, or a step that could
   not be undone → `undo_unavailable`.
2. A yawble-agent task: `yawble-agent undo --action <bundleId>.<n>`; exit 0 undone, 3 `changed_since`, 4 (or any other
   failure) `undo_unavailable`, its one JSON line's `summary` as the message.
3. Otherwise, for a method journalled here, the state now is compared with the after-state hash: different →
   `changed_since` (the undo would overwrite a later change). Then the bundle's `undo` is called as a step would be, or
   the before-state is put back, or the undo the step declared when it ran is called. A refused or failed undo is
   `undo_unavailable`.

All undone: `undone`. Otherwise `undo_failed` with the first stop's code, `stepReached` the last step tried, `steps[]`
what was undone, and a summary such as "Step 2 changed since the action ran: not undone. Step 3 was undone". A step
undone is never undone again.

### "Actions from my organization"

Run and tell me (`runAndTell`), Ask me first (`askFirst`) or Never (`never`). Until the person chooses, Run and tell me
on Enterprise and Ask me first otherwise. A computer policy may lock it to Run and tell me (`locked`, `lockedBy`); the
window cannot change it then: Settings › Cloud Link shows "Managed by <lockedBy>" with the choices off. A computer
policy that manages any other setting (agent.* keys only, say) leaves the choices on, and the section still says
"Managed by <Org> (version n)": `link.orgActions` returns `managedBy: { org, version }` whenever the policy applied here
manages a setting, and `null` for none or `{}`.

**Ask me first** opens a prompt in the window wherever the person is, oldest first ("1 of 3"), showing only the signed
payload: the script's name ("an action" without one), who asked and who approved ("no approver needed"), each step's
summary with its method and params under show details, which steps the organization could undo (a declared undo or
`settings.set`, `files.write`, `agent.run`, never `terminal.run`; the cloud's prediction) and when the request ends.
Run or Not now; closing it leaves it unanswered (Settings › Cloud Link lists it, with Review). A request that ends or
is cancelled while shown says so. When the window is not in front, the app shows a system notification for each new
Activity line that tells the person something (a request waiting, a start, a result).

### The window's calls

All window-only (refused over the Cloud Link, and to the Concierge, a companion or an agent), each answering like
`link.orgActions`, which is also pushed as `link.orgActionsChanged` on every change (never sent up):

- `link.orgActions`: `{org, key: {kid, fingerprint, created, since, byUser, previous} | null, notice, repin: {kid,
  fingerprint, trusted, since, hidden} | null, broken: {at, why} | null, setting: {value, chosen, default, locked,
  lockedBy}, asking: [{bundleId, kind, issued, expires, payload, undoable: [n]}], activity: [{at, text, dim, detail}]}`
  (`detail`: a step's output, or null).
- `link.trustActionKey {kid}`, `link.dismissActionKey`, `link.setOrgActions {value}`, `link.answerOrgAction {bundleId, run}`.

## The org dashboard

The site's org dashboard shows what every attached computer is running, live. The site stores none of it: it asks each
computer while someone is watching. The app sends only facts it already has. It never sends token counts, cost,
usage, price or "value" figures, though its run records hold token counts. The summary's field names never contain
token, cost, usage or price, and the model usage log is never read for it.

All five methods below are reads: a Workgroup Visitor may call them, and anything a viewer cannot read today stays hidden. Free
text (titles, questions, log lines) is redacted the way the other reads redact it (known secrets and token-shaped text
become `[redacted]`) and cut to one short line.

A dashboard row links into the remote view: `/i/{id}/ui/remote.html#deliverable={wf}` opens that deliverable selected in
its team's Deliverables (the team is found from the deliverable id; `&team={id}` is an optional hint), `#team={id}` opens that
team, and an unknown or malformed id opens the usual start page. The deliverable is looked for among each team's newest
200 (the most `bus.deliverables` returns); one older than that opens a short "Deliverable #N was not found" note instead
(in its `&team=` team's Deliverables when that hint is given). A Workgroup Visitor can open both. `#terminal/{memberId}` is
still an agent's terminal window.

### `org.summary` (contract version 2)

`org.summary` (no parameters) answers one snapshot of this computer:

```json
{
  "summaryVersion": 2,
  "at": "2026-11-16T12:00:00Z",
  "computer": {
    "name": "DESK-1", "label": "Ada's desk", "yawbleVersion": "2026.11.15.1", "platform": "Microsoft Windows 10.0.26200",
    "startedAt": "2026-11-16T09:00:00Z", "uptimeSeconds": 10800,
    "runSlots": { "used": 2, "total": 4 }, "queuedRuns": 1
  },
  "teams": [
    {
      "name": "web", "uid": "...", "key": "WEB", "paused": false, "archived": false, "deliverableExpiryDays": 7, "scripts": 2,
      "agents": { "total": 5, "running": 1, "queued": 1, "waitsForRun": 1, "held": 0, "pending": 0, "idle": 1, "errored": 1, "stopped": 0, "pausedForLimit": 0, "waitingOnYou": 1 },
      "running": [ { "member": "Manager", "role": "Manager", "doing": "card 7: plan the login page", "since": "2026-11-16T11:55:00Z" } ],
      "waiting": [
        { "member": "Ines", "state": "queued", "waitsFor": null },
        { "member": "Wren", "state": "waits-for-run", "waitsFor": "Ines" }
      ]
    }
  ],
  "deliverables": [
    {
      "id": "WEB-D10", "workKey": "q3J0c2hhcmVkS2V5", "team": "web", "title": "Build the login page",
      "item": { "id": "B048", "title": "Live org summary" },
      "state": "running", "status": "running", "cards": { "done": 2, "total": 5 },
      "startedAt": "2026-11-16T10:00:00Z", "lastActivityAt": "2026-11-16T11:59:00Z", "owner": "Manager",
      "endedAt": null, "expiredAt": null, "expiresAt": "2026-11-23T11:59:00Z", "time": { ... }, "waitingFor": null
    }
  ],
  "needsYou": {
    "total": 4, "decisions": 1, "toolCalls": 1, "networkRequests": 1, "toolRequests": 1, "folderRequests": 0, "syncNotes": 0,
    "teams": [
      {
        "team": "web", "total": 2,
        "decisions": { "count": 1, "titles": ["Which login provider?"] },
        "toolCalls": { "count": 1, "titles": ["Ines: gh pr create"] },
        "networkRequests": { "count": 0, "titles": [] },
        "toolRequests": { "count": 0, "titles": [] },
        "folderRequests": { "count": 0, "titles": [] },
        "syncNotes": { "count": 0, "titles": [] }
      }
    ]
  },
  "problems": [
    { "source": "Runs", "team": "web", "member": "Ines", "at": "2026-11-16T11:59:00Z", "level": "error", "message": "run failed: claude exit 1" }
  ]
}
```

- **computer**: the computer's name, `label` (its name on the cloud site; null when not attached), the Yawble version,
  the OS, when the core started and its uptime, the run slots in use and in total, and the runs waiting for a slot.
- **teams**: every team, by name, with its `uid` (stable) and `key` (what its identifiers start with; null for a team not
  yet keyed), paused or archived, and `deliverableExpiryDays` (the team's setting: an open deliverable nobody works
  expires after that many days). `scripts` counts the scripts enabled on it (a script stands by
  itself and may be enabled on several teams: each of them counts it); the team's member for a script is not an
  agent, so it is in none of the agent counts or lists (older cores leave `scripts` out: read absent as 0).
  `agents` counts its agents: `running`; work not started, by why it waits
  (`queued` only in the run queue, for a run slot; `waitsForRun` a hand-back held until the run that sent it ends; `held`
  the team is paused or archived; `pending` anything else); `idle`, and
  `errored` (idle, and its last run failed; not also counted as idle), and `stopped` (idle agents whose last run the
  person stopped: also counted in `idle`, never in `errored`), and `pausedForLimit` (idle agents whose last run a usage
  or rate limit ended: also counted in `idle`, never in `errored`; they resume by themselves). `waitingOnYou` counts the agents with an
  open `needs_decision` for the person, whatever their state (older cores leave it out: read absent as 0). `running`
  lists each running agent: member
  name, role (`Manager` or `Member`), what it is doing (its open card on the board, else its last status line) and
  since when. `waiting` lists each agent with work not started: `member`, `state` (`queued` | `waits-for-run` |
  `held` | `pending`, the agent card's state) and `waitsFor` (the member whose run must end first; only with
  `waits-for-run`, else null).
- **deliverables**: every open deliverable, and those that ended in the last 24 hours, newest activity first. `item` is the
  backlog item it came from (null when none). `cards` counts its cards on the board, done and in total. `owner` is
  the agent that owns it (its Manager). `state` is one of:

  | State | Meaning |
  |---|---|
  | `running` | A run is on it now. |
  | `waitingOnWork` | No run is on it, but work is about to go on: `waitingFor` says what it waits for (`slot`, `lease`, `wake`, `waits-for-run`, `held` or `pending`), as the Deliverables page's Waiting does. |
  | `waitingOnPerson` | A question in it waits for the person. |
  | `blocked` | An agent reported it is blocked, and nothing is working it. |
  | `nobodyWorking` | Open, and nothing is running, queued or waiting to be woken. |
  | `failed` | Open with nobody working it, and its owner's last run failed. |
  | `completed` | Declared done. |
  | `closed` | Closed by a person. |
  | `expired` | Closed by the app after the team's days of quiet (`expiredAt` says when; `endedAt` is its last real activity). |

  `status` is the Deliverables page's own status of the deliverable, the word its row shows: `running`, `needs-you`,
  `waiting`, `idle`, `stopped`, `completed`, `closed` or `expired`, or null when the page has none for it. It tells
  apart what `state` joins: `idle` and `stopped` both leave as `blocked`, `failed` or `nobodyWorking`. `waitingOnPerson`
  can go with a `status` other than `needs-you`, because the open question behind `state` is read apart from the page; the
  `status` is always what the row shows. A change of `status` alone is a change of the `deliverables` section. Older cores
  leave `status` out: read absent as null.

  `completed`, `closed` and `expired` are the ended states. Every other state, `failed` included, is open, so the
  deliverable is listed however long ago its last activity was. `id` is the deliverable's identifier as the screens show it
  (`WEB-D10`; the bare number as text for a team without a key), never a JSON number. `expiresAt` is when an open,
  unworked deliverable expires if nothing happens (null while it is worked, and once ended).

  `workKey` tells which deliverable is the same one on two computers that hold the same team after a move or an import:
  the `id` cannot, since an import gives every deliverable a new one. It is the deliverable's key in the rows of
  `stats.workSeries`, the same on every computer that holds it, and says nothing about the deliverable. Work begun later in
  two copies of a team has different keys, and so has a team imported as a copy. It does not change while the
  deliverable lives. It is null when no other computer can have the deliverable: its team has no `uid`, or it has no
  number in a team. Older cores leave it out: read absent as null.

  `time` is the deliverable's overall time and where it went, the same object as on the `bus.deliverables` item:
  `createdAt`, `startedAt`, `endedAt` and `endedHow` (null while open), `open`, `overallMs`, `rebuilt` (from history,
  for deliverables with no recorded times) and `breakdown` (`[{ "category", "ms" }]`, whose ms add up to `overallMs`).
  It is null when the app has no board. The timeline itself is `timeline.get { "deliverable": id }` (or `{ "card": id }`),
  which a Workgroup Visitor may call.

- **needsYou**: what waits for the person: decisions (questions), tool-call approvals, network requests, tool
  requests, folder requests and sync notes (`decisions`, `toolCalls`, `networkRequests`, `toolRequests`,
  `folderRequests`, `syncNotes`). The totals across every team, then per team the count and the first five short titles of each kind.
- **problems**: the last 20 warning and error entries of the last hour, newest first: failed or cut-short runs,
  refused network calls, and the app's own diagnostics lines that report an error or a warning. Each has its source,
  team and member (null when the entry names none), time, `level` (`warning` or `error`) and a one-line message.

Times are UTC, ISO 8601. New fields may be added; `summaryVersion` changes only when a field changes meaning
or goes away.

### `org.summary.watch`, `org.summary.unwatch` and `org.summaryChanged`

- `org.summary.watch` (no parameters) starts the live updates for this viewer and answers the full snapshot, as
  `org.summary` does.
- While at least one viewer watches, the app rebuilds the snapshot every 2 seconds. When a section changed, it pushes
  the event `org.summaryChanged` once, however much changed in those 2 seconds. The uptime ticking alone is not a
  change, nor is an open deliverable's `time` growing (its `overallMs` and breakdown ms; a new category is a change):
  the deliverables section then carries the current ms with its next real change, so a dashboard counts an open
  deliverable's time on from `overallMs` itself between pushes.
- `org.summary.unwatch` stops it for this viewer and answers `{"watching": false}`.
- A viewer is a sign-in: each viewer's watch is its own. A viewer who leaves (the site's viewer list no longer names
  them) or a dropped connection counts as an unwatch.
- When nobody watches, the app builds nothing and pushes nothing.

The event carries the sections that changed, each in full:

```json
{
  "event": "org.summaryChanged",
  "data": {
    "summaryVersion": 2, "at": "2026-11-16T12:00:02Z", "full": false,
    "changed": ["computer", "needsYou"],
    "sections": { "computer": { ... }, "needsYou": { ... } }
  }
}
```

`full` is true when every section is in it. The site replaces each named section of its copy with the one sent.

### `logs.tail`, `logs.untail` and `logs.tailEntry`

- `logs.tail {level: "default" | "all" | "debug", team?: string, member?: string, app?: boolean}` starts pushing this computer's
  new log entries, as they are written, to this viewer. `default` sends warning and error entries and deliverable events;
  `all` sends every level but debug; `debug` sends debug entries (the Diagnostics log's routine lines) too. `team` and `member` narrow it to one team or one member; `app: true` to the entries about
  no team and no member.
- The activity log carries every audit entry. An entry about a member has its `team` and `member`; one about a
  whole team has `member: "<Team>"` (the team's name in angle brackets) and its `team`; one about the app itself
  (backlog, settings, the link, backups...) has `team: null, member: "app"`. A member filter takes that member's own
  entries only; a team filter takes its members' entries and its `<Team>` entries. `logs.query {source: "activity"}`
  takes the same `team`, `member` and `app: true`, and `logs.sources` says which source offers `app`. Its rows carry
  the `level` the tail gives the same entry, and `logs.query` takes `level` (`default`: every level but debug, `all`,
  or one of `error`, `warning`, `info`, `debug`) for each source whose `logs.sources` entry says `levels: true`
  (All activity and Diagnostics).
- `logs.query` answers one page of a log: `rows`, `asOf` (the time the list is of; send it back with later pages so
  they are of the same list), `next` (the `offset` of the next page, null at the end) and, for a list newest first by
  time, `after`: send it back as `after` with the next page's query and the page is read from where the last one
  ended, however long the log is. A later page asked for by `offset` alone still works. The first page carries
  `total`, the list's length; for a list longer than 10,000 entries `total` is null and `totalAtLeast` is 10,000.
  `part: "rows"` asks for the page without counting the list (it still carries `total` when the page is the whole
  list) and `part: "total"` for the count alone.
- Each entry that passes the filter is pushed as the event `logs.tailEntry`, carrying one entry. `logs.query` rows
  and `logs.tailEntry` entries are redacted the same way, by the same code as the window's Logs page: known secrets
  and token-shaped text become `[redacted]`.
- The filtering happens on the computer. Nothing is kept for the cloud beyond the logs the app already keeps, and with
  no viewer tailing nothing is done.
- `logs.untail` stops it. A viewer who disconnects stops it too.

### Telling a Manager, replying, and opening what an entry names

These are changes (a full viewer only; each is recorded in the audit log).

- `bus.tellManager { teamId, text, images?, deliverableId? }` answers `{ seq, deliverable }`. Without `deliverableId` the
  words start a new deliverable (`deliverable` is the new one's id). With `deliverableId` they are added to that open
  deliverable of the team (`deliverable` is the same id, `seq` the new message). Refused with a named error: 
  `deliverable_not_open` (it has ended; tell without `deliverableId` to start a new one) and `no_such_deliverable` (it is
  not this team's, or does not exist). Nothing is sent when it is refused.
- `bus.replyBlocked { teamId, deliverable, text }` answers a deliverable blocked on the person (same answer shape).
- `app.needsYou` and the `blocked` list of `app.overview` carry `path` on every entry: the first file (a full path, not a
  web link) the blocked entry's ask names, or `null` (a stalled entry always has `null`). `links` still lists every file and
  web link.
- `bus.openPath { teamId, path }` opens that file or folder on the computer with its usual application, and answers
  `{ opened: true, path }` (the full path). `path` is a full path, or a path relative to the team's documents folder.
  Only inside the team's documents folder and its repository folders (the folders themselves are not opened). Refused:
  `bad_path` (empty, with `..`, a `\\server` or device form, a stream (`:`), outside those folders, or through a link),
  `not_found`, and `not_allowed` for a program or script (`.exe`, `.bat`, `.cmd`, `.ps1`, `.js`, `.lnk` and the like:
  opening one would run it).

## What people may do from the browser

The organization's roles decide who gets which access, and the site enforces them: it sends each call with the
viewer's access, `full` or `read`. The computer does not know the organization's roles. It does keep its own
table of what each method does (a read or a change, `RemoteAccess`), and it refuses a change from a `read` viewer
and any method it does not list (see [Read-only viewers](#read-only-viewers-workgroup-visitors)); a signed call
runs with the lower of the site's access and the one recorded on this computer.

- **Org Admins, and the Workgroup Owners and Workgroup Members of the computer's workgroup** may do everything the
  Cloud Link offers on the computer: tell teams what to do, answer their questions and requests, merge their work,
  change teams, the board, the backlog, documents, guardrails and settings, host and agent terminals, installs and
  updates, credentials, connections and sign-ins, backups and restore, log clean-up, Debug runs, the work statistics
  and the code browser of each member's working copy (files that may hold secrets are never shown).
- **Workgroup Visitors** view only (see [Read-only viewers](#read-only-viewers-workgroup-visitors)).

Secret values typed in the browser are never written to the Cloud Link audit log or any other log. What viewers change
is recorded in the Cloud Link audit log in the app's data folder.

Always only on the computer:

- changing the Cloud Link's settings, attaching and detaching (a workgroup's Owners and Members and the Org Admins can
  also detach the computer on the site);
- pairing, approving and revoking `yawble-companion` programs, and answering their requests (nothing of the companion
  is sent up);
- choosing a folder with the computer's folder picker, and restarting the app to install an update.

A Concierge message sent from the site by a full viewer starts a turn with the window's tools; what needs a yes waits
in the bell for an approval, which a full viewer can give from the browser. What the Concierge reads in any turn from
the site keeps to what a cloud viewer may see.

### yawble-agent

In the attached computer's Cloud Link dialog, **yawble-agent** ("Agents on this computer use yawble-agent, billed to
*organization*") says whether agents on this computer may use [Yawble Agent](yawble-agent.md) with the access the
Cloud Link gives. It is on by default, and only the window sets it (`link.status` `allows.yawbleAgent`;
`link.setAllows { yawbleAgent }`).

Linking is all yawble-agent needs: there is no separate sign-in. The site gives this computer its access on the link,
renews it, and bills each model call to the computer's organization and workgroup, attributed to the person who
attached the computer. The access ends when the computer is detached or moves to another organization, when the
organization is suspended or deleted, when the person who attached it leaves the organization, and when an Org
Admin turns yawble-agent off for the organization. While the organization has it off, the item is greyed with "Turned
off by your organization" until an Org Admin turns it back on. Settings → Agents → Yawble Agent says which of these
applies.

## Turning it off

- **Detach this computer** in Settings > Cloud Link closes the link, tells the site, and deletes the computer's id
  and secret.
- Detaching the computer on the site has the same effect: the app notices, forgets the link and shows
  **Not attached**.
- A workgroup's Owners and Members and any Org Admin can detach the computer on the site; a Workgroup Visitor cannot.
- To attach again, press **Attach to an organization** again: it is a new request for an Org Admin to approve.

See also: [Features](features.md), [Connections and integrations](connections-and-integrations.md).
