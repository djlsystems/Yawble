# Yawble Agent

Yawble Agent (`yawble-agent`) is Yawble's own agent CLI. Its model calls go through Yawble Cloud only: the model proxy
of the cloud site this computer is linked to, with the access that site gives this computer over its Cloud Link. There
is no endpoint and key of your own, and no separate sign-in: no code to approve, no browser.

## What you need

1. Link this computer to Yawble Cloud in **Settings → Cloud Link** (see [Cloud Link](cloud-link.md)).
2. Keep the **yawble-agent** item on in Settings → Cloud Link ("Agents on this computer use yawble-agent, billed to
   <organization>"). It is on by default.

The site then gives this computer its yawble-agent access on the link, renews it by itself, and bills every model call
to the computer's organization and workgroup, attributed to the person who connected the computer (the person who
attached it, whose request an Org Admin approved).

The access is kept in the app's memory only, never on disk, in a run's files, logs or prompts. A run's model calls go to
the app's gateway, which adds the access to each request to the proxy; the agent never sees it.

## Where the access stands

**Settings → Agents → Yawble Agent** shows one line saying where it stands and why:

| State | The line |
| --- | --- |
| Not linked | Connect this computer to Yawble Cloud to use yawble-agent (with **Open Settings → Cloud Link**) |
| Turned off for this computer | Turned off for this computer (the yawble-agent item is off in Settings → Cloud Link; with **Open Settings → Cloud Link**) |
| Turned off by your organization | Turned off by your organization (an Org Admin turned yawble-agent off on Yawble Cloud) |
| Ended | The site's own sentence on why (below) |
| Waiting | Linked, the access not given yet (the line updates by itself) |
| Ready | Ready on <site>: model calls are billed to <organization> |
| Refused | Yawble Cloud's refusal as it is |

## When the access ends

The site ends the access, and tells this computer on its link, when:

- the computer is detached (by itself, or on Yawble Cloud by an Org Admin, a Workgroup Owner or a Workgroup Member);
- the computer moves to another organization (the new organization's access follows);
- the organization is suspended or deleted;
- the person who attached the computer leaves the organization ("The person who attached this computer is no longer in
  the organization, so yawble-agent is not available. Detach it and attach it again to use yawble-agent.");
- an Org Admin turns yawble-agent off for the organization. The item in Settings → Cloud Link is then greyed, with
  "Turned off by your organization", until an Org Admin turns it back on; the access then comes back by itself.

The person who connected the computer signing out of Yawble Cloud, or changing their password, does not end it: the
access is the computer's. Workgroup Visitors cannot attach a computer.

While there is no access, Yawble Agent cannot be hired and cannot run; the refusal says why in one sentence.

A run starts yawble-agent with `YAWBLE_AGENT_GATEWAY_URL=http://yawble-agent.yawble.internal` (the gateway's model host,
reached through the run's proxy) and the run's own token in `YAWBLE_AGENT_GATEWAY_TOKEN`, which it sends as its bearer.
The variables older builds read (`YAWBLE_AGENT_BASE_URL`, `YAWBLE_AGENT_API_KEY`, `YAWBLE_AGENT_AUTH_MODE`) are never
set, and a run that would carry one is refused.

## Terminal and Test

Yawble Agent's tile (and each of your own agents based on it) has a **Terminal / Test model** picker: the models
`agents.models` lists for yawble-agent, its default first, and Custom… for any other name. Terminal and Test run the
picked model (`agents.test { model }`, as `--model` and `YAWBLE_AGENT_MODEL`); the default leaves the model as before.
The pick is for these sessions only: the agent's own default model is not changed.

A Terminal or Test session is not a team member, so it has no bus run. Its bus MCP server (yawble-bridge) is still
started, and the session's gateway answers it as an MCP server with no tools: `initialize` succeeds and no error is
printed.

## The computer policy

While the organization this computer is attached to (Settings → Cloud Link) has a computer policy applied here, every
Yawble Agent run also gets:

- `YAWBLE_INSTANCE_ID`: this computer's instance id on the Cloud Link, so the agent's access is bound to it.
- `YAWBLE_AGENT_POLICY`: the path of `<member's home>/.yawble/agent-policy.json`, which the app writes fresh before the
  run starts. It has the shape of Yawble Cloud's `GET /api/agent/policy` answer (`org`, `managed`, `version`,
  `settings`, `instanceId`, `issued`, `sig: null`) with the `agent.*` keys only; the desktop's own keys
  (`desktop.orgActionsLock`) are never in it.

Without a policy, or with a version that manages nothing (`{}`), neither variable is set and the file is removed before
the run. The applied policy itself is kept in the app's data folder (`computer-policy.json`) and is cleared when the
computer is detached. A policy with `desktop.orgActionsLock: "run_and_tell"` locks "Actions from my organization" to Run
and tell me, shown as "Managed by <Org> (version n)"; versions only go up.

Yawble Agent members always run with `--yolo`. While the applied policy sets `agent.noYolo` to `true` (only the
boolean; any other value, or no such key, leaves yolo mode on), every Yawble Agent run is refused before anything
starts, with the reason "<Org>'s policy for this computer (version n) turns off yolo mode (agent.noYolo), so Yawble
Agent members cannot run here. Other agents still can." Members on other agents (Claude Code, Codex, Copilot, ...) run as
usual. The policy is read at each launch, so a change counts from the next run; a run already going is not stopped.

## What is refused while there is no access

Each of these is refused with the sentence on why (not linked, turned off, ended, waiting), error code `unavailable`,
before anything is kept or started:

- Hiring a Yawble Agent member: a new team whose Manager is Yawble Agent (`teams.create`), `members.add`, a Manager's
  `hire` (also when the Manager is on Yawble Agent and names no agent), and moving a member onto Yawble Agent
  (`members.update`, the Concierge's `team_agent_change`). A member already on Yawble Agent keeps it.
- Starting a Yawble Agent run: the agent's Terminal or Test session (`agents.test`), a Concierge turn on Yawble Agent
  (`concierge.send`, also when it is the default agent), Generate names, and the script designer's chat and replies.
- A team run of a Yawble Agent member that was hired earlier ends as failed to start, with the sentence as its reason.

A custom agent based on Yawble Agent is treated the same way.

## The core's calls (for the screens)

This section is an internal contract, for people who work on Yawble's code.

`credentials.status` → `yawbleAgent`:

```ts
yawbleAgent: {
  mode: 'yawbleCloud';            // always
  cloud: {
    state: 'notLinked' | 'off' | 'orgOff' | 'ended' | 'waiting' | 'ready' | 'refused';
    message: string | null;       // the sentence for the state (why it ended, the refusal); null when there is none
    siteHost: string | null;      // the linked site's host
    orgName: string | null;       // the organization the calls are billed to
  };
}
```

The screen reads it once when Yawble Agent's card is shown, and again every few seconds only while the state is
`waiting` (and the window is visible).

`link.status` → `allows.yawbleAgent` (boolean, on by default) is the yawble-agent item; `link.setAllows { yawbleAgent }`
turns it on or off, from the window only. The other two fields of `allows` are not about the agent: `teamMoves` is the
Team moves item, and `teamMovesLinks` says whether its owner confirmed the words that let a move make Connections and
integrations ([Move team](move-team.md#the-team-moves-switch)). `link.setAllows` sets them too, from the window only.

The own key's fields (`configured`, `endpointHost`, `key`) and the device-code sign-in's fields (`userCode`,
`verificationUrl`) are gone, and so are `credentials.startYawbleCloudSignIn` and `credentials.cancelYawbleCloudSignIn`.

| Call | Answer |
| --- | --- |
| `credentials.setMode { cli: 'yawble-agent', mode }` (any mode) | `bad_params` "Yawble Agent uses Yawble Cloud only" |
| `credentials.remove { which: 'yawbleAgentKey' }` | `bad_params` "Yawble Agent uses Yawble Cloud only" |
| `credentials.setYawbleAgentKey` (kept for an older window) | `bad_params` "Yawble Agent uses Yawble Cloud only"; nothing stored |

The standalone yawble-agent CLI, on a computer without this app, keeps its own device-code sign-in with Yawble Cloud;
a yawble-agent the app starts always uses the Cloud Link's access.

## Upgrading from an app with an own endpoint and key

When the core starts, an endpoint and key an older app kept for Yawble Agent (and its source switch) are deleted from the
credential store. This happens once: there is nothing left to delete on the next start. The audit log records it as
`credentials.remove` by the host, naming the store entries that were removed; the key itself is never logged or shown.
