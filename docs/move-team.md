# Move team

**Move team** moves a whole team from one of your computers to another, through Yawble Cloud. You start it in the
cloud web. The cloud tells the first computer to pack the team, carries the package to the second computer, and
the team is unpacked there. The team keeps its agents, work and files.

Without the cloud you can do the same by hand with **Export** and **Import team**
([Export team and Import team](export-import-team.md)).

## Before you start

All of these must be true. The cloud checks them again before every step it sends to a computer.

- **Plan:** Move team is on Trial, Pro and Enterprise. It is not on Free. A running plan preview counts as that plan.
  On Free the button is greyed and says **Move team is on Pro and Enterprise.**
- **Who:** an Org Admin, or a Workgroup Owner of **both** computers' workgroups. Workgroup Members and Visitors do not
  see the button, and they cannot start or cancel a move.
- **Both computers:** in the same organization, attached with the Cloud Link and online.
- **Allow team moves (the organization):** this setting is **on** by default. An Org Admin turns it off in the cloud
  web, under **Settings > Organization**. When it is off, **Move team** is refused with the sentence "An Org Admin has
  turned Team moves off for this organization."
- **Team moves on each computer:** each computer has its own **Team moves** checkbox in its Cloud Link window ("Move
  a team to or from this computer through the cloud"). It is **off** until that computer's owner turns it on. A
  computer with it off is never asked to move a team, in or out. Turning it off while a move runs makes that computer
  refuse the next step.
- **The team:** it has a team key, it is not archived, and it has no other move in progress.
- **The other computer:** it does not already have this team. A team copied there earlier with Import team counts as
  the same team, so the move is refused.

## Move a team

1. In the cloud web, open the organization's or the workgroup's page. On the **Overview** tab, the list of workgroups,
   computers and teams has a **Move** button on the row of each team you may move (on a phone, in the row's **...** menu).
   A workgroup's **Settings > Teams** has the same button.
   - When the move cannot start from the team's computer, the button is off and its tooltip says why: the plan, the
     organization's setting, the computer is offline, Team moves is off on it, or its Yawble is too old.
   - When no other computer can take the team, the button looks greyed but still opens the dialog, which says why.
2. The dialog shows how much data the team has. Under **What to bring**, choose what comes along:
   - **Essentials** always come: the team, its members, skills, lessons, settings, backlog, open deliverables (pieces of
     work), documents, scripts and repositories.
   - You can add closed and expired deliverables, run transcripts, script-run history, host-run records and logs, each
     for all time or for the last days you give, and large files in the members' home folders.
3. Choose the computer under **Move to**. The list holds only your other computers that are online, have Team moves on,
   are not waiting for approval and are not over the plan. When there is just one, it is already chosen. When there is
   none, the dialog names each other computer you can see with its reason: it waits for approval, it is not yours, it is
   over the plan, it is offline, its Yawble is older than 2026.12.18.1 (the first version with Team moves), or Team moves
   is off in its Cloud Link window. **Continue** stays off.
4. An Org Admin can also tick **Include secrets** (see [Secrets](#secrets)). It is off unless you tick it.
5. Click **Continue**. The cloud asks the chosen computer whether it already has the team. Then the move starts.
6. The dialog shows each step, with a progress bar and a count where the step has one:
   - **Requested**, **Checking both computers**: this includes whether the new computer has what the team needs, such as
     an agent, a sign-in or a tool. If something is missing, the dialog says **Waiting: the new computer is missing
     something** and lists it. Nothing is paused yet. Fix it and choose **Check again**, or choose **Go ahead anyway**.
   - **Pausing the team**: the team stops starting new work, and the move waits until its running work has finished.
   - **Packing the team**: the same kind of package as Export makes, with what you chose to bring.
   - **Sending to the cloud**: the package goes up in encrypted parts. A part that fails is sent again.
   - **Receiving on the new computer**: each part is checked as it arrives. A damaged part is fetched again.
   - **Unpacking**: the same import as Import team. If the team's name is taken on that computer, the suggested
     name is used.
   - **Checking the copy**: the team must be there and paused.
   - **Moved: the copy is the team now**, **Switching the new team on**, **Archiving the old team**,
     **Cleaning up**, **Done**.
7. You may close the dialog with **Hide**. The move goes on without it. Until it ends, the team's row shows **moving**, or
   **move waits for you** when the new computer is missing something. Choose the row's **Move** button to open the move
   again, also after you reload the page.

When the move is done:

- On the new computer the team is there, **paused**, with [the import checklist of Import team](export-import-team.md#ready-on-this-computer). Resume it when you
  are ready.
- When the move left something for you to know, such as what was not restored, the team's page there also has a folded
  line such as **2 things to know about this move from <computer>**. Open it for the list; it stays until you choose
  **Dismiss**.
- Without **Include secrets**, no secret value has moved. The team's environment variables arrive by name only, so you
  enter their values again on the new computer. With it, the dialog says how many secrets were carried and how many you
  must set again.
- On the old computer the team is **archived**, and its Teams page marks it **Moved to <computer>** with the time of
  the move. Its files stay there until you delete the team.
- Each team writes the move in its own audit: **moved out to <computer>** on the old computer, **moved in from
  <computer>** on the new one. A move that is refused is written with the refusal sentence. The cloud's Activity lists
  each move's start, commit, end, cancel, failure and roll-back, and each computer logs every step in its Cloud Link
  log.

## Secrets

By default a move carries no secret. **Include secrets**, which only an Org Admin can tick, also moves the values of the
team's environment variables, the secrets of the Connections it uses and the sign-in tokens of its integrations.

- The old computer encrypts them for the new computer only, with a key made for this move. The cloud carries them but
  cannot read them.
- The key that opens them stays in the new computer's memory and is never saved.
- A secret that cannot be put in place on the new computer is counted as one to set again.
- A Connection's secret and an integration's sign-in token go into the Connection of the same name on the new computer.
  A value that Connection already has there is **replaced** by the moved one, for every team that uses the Connection.
  The old value is not kept, so a move cancelled or failed after that does not bring it back.
- When the new computer has no Connection of that name, the move does not make one: its secret is one to set again.

## Cancel

**Cancel the move** is in the dialog until the step **Moved: the copy is the team now**. After that the move can no
longer be cancelled and it goes on to the end.

When you cancel, the dialog says **Cancelling: everything is being put back.** The old computer stops packing or
sending, deletes the package and puts the team back as it was before the move. The new computer stops receiving or
unpacking and removes the copy it had made. The move ends as **Cancelled: the team stays where it was**.

## When something fails

A move that fails before **Moved** is put back the same way as a cancel. It ends as
**Failed: the team stays where it was**, with a sentence on why, for example:

- The target computer already has this team.
- The source computer no longer has this team.
- The target computer could not verify the team, so it stays on the source computer.
- The plan no longer allows team moves.
- The move took too long and was stopped.
- The transfer was interrupted, so the move was stopped and the team stays on the source computer.

What it means for you:

- **Nothing is left half-done.** The new computer removes only the copy this move made. A team that was already there
  is never touched. The downloaded package is deleted.
- **The old team is archived only after the new one is active.** Until the new computer says it has switched the
  team on, the team on the old computer is only paused.
- **A computer that stops mid-move** (closed, restarted) asks the cloud about its open moves when it connects again.
  A move the cloud no longer knows goes back: the old computer puts its team back, and the new computer removes its
  copy. A copy that was still being received or unpacked cannot go on, because the key to the package lived only in
  memory, so the move fails and is put back.
- **The cloud keeps nothing afterwards.** However a move ends, the cloud deletes every part of the package. A
  transfer not finished within 7 days is stopped and deleted.

## Limits

- A package can be up to 20 GiB as stored in the cloud.
- One move at a time per team.
- The package is encrypted. Its key goes only to the new computer and is never written to a log.
