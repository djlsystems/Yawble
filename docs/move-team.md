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
- **Team moves on each computer:** each computer has its own **Team moves** allowance in its Cloud Link settings. It
  is **off** until that computer's owner turns it on. A computer with it off is never asked to move a team, in or
  out. Turning it off while a move runs makes that computer refuse the next step.
- **The team:** it has a team key, it is not archived, and it has no other move in progress.
- **The other computer:** it does not already have this team. A team copied there earlier with Import team counts as
  the same team, so the move is refused.

## Move a team

1. In the cloud web, open **Settings > Teams**. Each team you may move has a **Move team** button.
2. In the dialog, choose the computer under **Move to**. The list holds only your other computers that are online,
   have Team moves on and are not waiting for approval. When there is just one, it is already chosen. When there is
   none, the dialog says why.
3. Click **Move**. The cloud first asks the chosen computer whether it already has the team, then starts the move.
4. The dialog shows each step, with a progress bar and a count where the step has one:
   - **Requested**, **Checking both computers**
   - **Pausing the team**: the team stops starting new work, and the move waits until its running work has finished.
   - **Packing the team**: the same package as Export.
   - **Sending to the cloud**: the package goes up in encrypted parts. A part that fails is sent again.
   - **Receiving on the new computer**: each part is checked as it arrives. A damaged part is fetched again.
   - **Unpacking**: the same import as Import team. If the team's name is taken on that computer, the suggested
     name is used.
   - **Checking the copy**: the team must be there and paused.
   - **Moved: the copy is the team now**, **Switching the new team on**, **Archiving the old team**,
     **Cleaning up**, **Done**.
5. You may close the dialog with **Hide**. The move goes on without it.

When the move is done:

- On the new computer the team is there, **paused**, with the import checklist of Import team. Resume it when you
  are ready.
- Secret values do not move. The team's environment variables arrive by name only, so you enter their values again
  on the new computer.
- On the old computer the team is **archived**. Its files stay there until you delete the team.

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

## Not built yet

- **The Team moves switch** is not yet in the desktop app's Cloud Link window, so a computer cannot turn it on from
  the window yet.
- **The organization setting "Allow team moves"**, for an Org Admin to turn moves off for the whole organization, is
  not built yet.
- **The review before you move:** the old computer does not yet answer the preview of the team (its size, its running
  work, its repositories). The dialog checks only that the new computer does not already have the team.
- **The desktop's own record:** the cloud's Activity lists each move's start, commit, end, cancel, failure and
  roll-back. Each computer also logs every move step in its Cloud Link log. The team's own audit line ("moved out to"
  or "moved in from" another computer) is not written yet.
- **The "Moved to" mark:** the old computer records that the team moved, but its Teams page shows the team as
  archived only. It does not yet say where the team moved to, or when.
