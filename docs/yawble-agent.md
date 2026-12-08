# Yawble Agent

Yawble Agent (`yawble-agent`) is Yawble's own agent CLI. Its model calls go through Yawble Cloud only: the model proxy
of the cloud site this computer is linked to, with the sign-in Yawble Agent got there. There is no endpoint and key of
your own any more.

## What you need

1. Link this computer to Yawble Cloud in **Settings → Cloud Link** (see [Cloud Link](cloud-link.md)).
2. Sign in to Yawble Cloud in **Settings → Agents → Yawble Agent**. The app shows a code and opens the site's page;
   approve the code there. Model calls are billed to your organization on that site.

Until both are done, Yawble Agent cannot be hired and cannot run. The app says what to do in one sentence:

| State | The sentence |
| --- | --- |
| Not linked | Link this computer to Yawble Cloud in Settings → Cloud Link, then sign in to use Yawble Agent. |
| Linked, not signed in (or signing in) | Sign in to Yawble Cloud in Settings → Agents → Yawble Agent to use Yawble Agent. |

The sign-in is kept in the app's credential store, never in a run's files, logs or prompts. A run's model calls go to the
app's gateway, which adds the sign-in to each request to the proxy; the agent never sees it. When Yawble Cloud signs the
computer out, the sign-in is dropped and the sentence above is shown again.

A run starts yawble-agent with `YAWBLE_AGENT_GATEWAY_URL=http://yawble-agent.yawble.internal` (the gateway's model host,
reached through the run's proxy) and the run's own token in `YAWBLE_AGENT_GATEWAY_TOKEN`, which it sends as its bearer.
The variables older builds read (`YAWBLE_AGENT_BASE_URL`, `YAWBLE_AGENT_API_KEY`, `YAWBLE_AGENT_AUTH_MODE`) are never
set, and a run that would carry one is refused.

## The computer policy

While the organization this computer is attached to (Settings → Cloud Link) has a computer policy applied here, every
Yawble Agent run also gets:

- `YAWBLE_INSTANCE_ID`: this computer's instance id on the Cloud Link, so the agent's own sign-in is bound to it.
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

## What is refused while not linked or not signed in

Each of these is refused with the sentence above, error code `unavailable`, before anything is kept or started:

- Hiring a Yawble Agent member: a new team whose Manager is Yawble Agent (`teams.create`), `members.add`, a Manager's
  `hire` (also when the Manager is on Yawble Agent and names no agent), and moving a member onto Yawble Agent
  (`members.update`, the Concierge's `team_agent_change`). A member already on Yawble Agent keeps it.
- Starting a Yawble Agent run: the agent's Terminal or Test session (`agents.test`), a Concierge turn on Yawble Agent
  (`concierge.send`, also when it is the default agent), Generate names, and the script designer's chat and replies.
- A team run of a Yawble Agent member that was hired earlier ends as failed to start, with the sentence as its reason.

A custom agent based on Yawble Agent is treated the same way.

## The core's calls (for the screens)

`credentials.status` → `yawbleAgent`:

```ts
yawbleAgent: {
  mode: 'yawbleCloud';            // always
  cloud: {
    state: 'notLinked' | 'notSignedIn' | 'signingIn' | 'signedIn' | 'refused';
    message: string | null;       // the refusal, or why a sign-in ended (denied, expired, signed out)
    userCode: string | null;      // while signingIn
    verificationUrl: string | null; // while signingIn
    siteHost: string | null;      // the linked site's host
  };
  message: string | null;         // the one sentence above while notLinked / notSignedIn / signingIn; null once signed in
}
```

The own key's fields (`configured`, `endpointHost`, `key`) are gone.

| Call | Answer |
| --- | --- |
| `credentials.setMode { cli: 'yawble-agent', mode }` (any mode) | `bad_params` "Yawble Agent uses Yawble Cloud only" |
| `credentials.remove { which: 'yawbleAgentKey' }` | `bad_params` "Yawble Agent uses Yawble Cloud only" |
| `credentials.setYawbleAgentKey` (kept for an older window) | `bad_params` "Yawble Agent uses Yawble Cloud only"; nothing stored |
| `credentials.startYawbleCloudSignIn` / `cancelYawbleCloudSignIn` | unchanged |
| `credentials.remove { which: 'yawbleCloud' }` | signs out (unchanged) |

## Upgrading from an app with an own endpoint and key

When the core starts, an endpoint and key an older app kept for Yawble Agent (and its source switch) are deleted from the
credential store. This happens once: there is nothing left to delete on the next start. The audit log records it as
`credentials.remove` by the host, naming the store entries that were removed; the key itself is never logged or shown.
