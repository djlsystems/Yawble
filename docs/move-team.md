# Move team

**Move team** moves a whole team from one of your computers to another, through Yawble Cloud. You start it in the
cloud web. The cloud tells the first computer to pack the team, carries the package to the second computer, and
the team is unpacked there. The team keeps its agents, work and files. Between two computers that have confirmed the
words of **Team moves** (below), the move also makes the team's Connections and integrations on the new computer.

Without the cloud you can do the same by hand with **Export** and **Import team**
([Export team and Import team](export-import-team.md)). A file import makes no Connections or integrations.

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
- **Team moves on each computer:** each computer has its own **Team moves** checkbox in its Cloud Link window. It is
  **off** until that computer's owner turns it on. A computer with it off is never asked to move a team, in or out.
  Turning it off while a move runs makes that computer refuse the next step. See [The Team moves switch](#the-team-moves-switch).
- **The team:** it has a team key, it is not archived, and it has no other move in progress.
- **The other computer:** it does not already have this team. A team copied there earlier with Import team counts as
  the same team, so the move is refused.

### The Team moves switch

The checkbox has these words: "Move a team to or from this computer through the cloud. It also lets a move create the
team's Connections, integrations and allowed actions on the new computer, and read them from this one. Secrets go only
when an Org Admin ticks Include secrets."

- **Turning it on** shows the words, and turning it on counts as confirming them.
- **A computer that had it on before these words** keeps it on and shows a notice with the words and a **Confirm**
  button. Until you choose **Confirm**, moves from and to this computer work as before and create nothing.
- **Turning it off** takes the confirmation away. Turning it on again confirms it again.
- The computer tells the cloud whether it has confirmed. A move creates Connections and integrations only when both
  computers have confirmed and both are current versions. The dialog says so for the one that has not: "has not confirmed
  the new words of Team moves", or that its Yawble is older.
- When one computer has not confirmed, or the **old** computer has an older Yawble, the move still works. Nothing is
  created. Connections are found by name, one with the same name is replaced, and what is missing is to be set again, as
  in earlier versions. See [Secrets](#secrets).
- When the **new** computer has an older Yawble than the old one, the move is refused if the newer Yawble stores its data
  in another way, because the new computer could not read the team. The dialog says so and **Continue** stays off:
  "<new computer> has an older Yawble than <old computer> and cannot take the team. Update Yawble on <new computer>
  first. Nothing was paused and nothing was changed." It is checked again before the team is paused. An older new computer
  that stores its data in the same way and says so can still take the team; one too old to say so cannot. When the old
  computer is too old to say how it stores its data, nothing is checked and the move goes on as before.
- The confirmation is the computer's own. It can be given or taken back only in that computer's window, not from the
  cloud.

## Move a team

1. In the cloud web, open the organization's or the workgroup's page. On the **Overview** tab, the list of workgroups,
   computers and teams has a **Move** button on the row of each team you may move (on a phone, in the row's **...** menu).
   A workgroup's **Settings > Teams** has the same button.
   - When the move cannot start from the team's computer, the button is off and its tooltip says why: the plan, the
     organization's setting, the computer is offline, Team moves is off on it, or its Yawble is too old.
   - When no other computer can take the team, the button looks greyed but still opens the dialog, which says why.
2. The dialog has these parts, in this order. The first parts are shown before you choose **Continue**.
   - **From and to.** Choose the computer under **Move to**. The list holds only your other computers that are online,
     have Team moves on, are not waiting for approval and are not over the plan. When there is just one, it is already
     chosen. When there is none, the dialog names each other computer you can see with its reason: it waits for approval,
     it is not yours, it is over the plan, it is offline, its Yawble is older than 2026.12.18.1 (the first version with
     Team moves), or Team moves is off in its Cloud Link window. **Continue** stays off.
   - **Name on the new computer.** The field starts with the team's present name. The new computer checks the name as you
     type: "Free on ...", or that a team of that name is already there, with a suggestion and a **Use it** button. When
     the present name is taken, the suggestion is filled in for you. A name has at most 80 characters and no "/". The team
     keeps its key and its numbers. A new computer that is too old to check a name cannot take another name: the field is
     read only and says so.
   - The new computer that gets a name refuses the move when that name is taken here, or the team's key is held by
     another team, and takes no other name or key. A present name that is longer than 80 characters, which the cloud
     cannot ask about, moves as it is, and is refused in the same way when it is taken. Only a move from an older cloud,
     which sends no name and cannot ask you, goes as it always did: a name that is taken becomes the free one the new
     computer suggests ("Alpha (2)"), and a key that is taken gives the team a new key.
   - **What comes along.** The size of the team, its members, repositories, scripts and open work, and **What to bring**:
     - **Essentials** always come: the team, its members, skills, lessons, settings, backlog, open deliverables (pieces of
       work), documents, scripts and repositories.
     - You can add closed and expired deliverables, run transcripts, script-run history, host-run records and logs, each
       for all time or for the last days you give, and large files in the members' home folders.
   - **Connections and integrations.** Each Connection and integration of the team, by name and kind, with what becomes of it
     and its full address or exact command. See [What a move brings](#what-a-move-brings). Here too is the **Include
     secrets** box (see [Secrets](#secrets)). It is off unless you tick it, and only an Org Admin sees it as a choice.
   - **Is the new computer ready?** Whether it has the agent program and the sign-in the team needs, whether it has the
     disk space, and which versions run. Too little disk space keeps **Continue** off. When something is missing, the button
     reads **Continue anyway**.
   - **What will happen.**
3. Click **Continue**. The cloud asks the chosen computer whether it already has the team and whether the name is still
   free. Then the move starts.
4. The dialog shows each step, with a progress bar and a count where the step has one:
   - **Requested.**
   - **Compare the key code**, only with **Include secrets**. See [Secrets](#secrets). Nothing is paused until you have
     compared it.
   - **Checking both computers**: this includes whether the new computer has what the team needs, such as
     an agent, a sign-in or a tool. If something is missing, the dialog says **Waiting: the new computer is missing
     something** and lists it. Nothing is paused yet. Fix it and choose **Check again**, or choose **Go ahead anyway**.
   - **Pausing the team**: the team stops starting new work, and the move waits until its running work has finished.
   - **Packing the team**: the same kind of package as Export makes, with what you chose to bring. When the move creates
     Connections and integrations, the package also holds their settings, without any secret value.
   - **Sending to the cloud**: the package goes up in encrypted parts. A part that fails is sent again.
   - **Receiving on the new computer**: each part is checked as it arrives. A damaged part is fetched again.
   - **Unpacking**: the same import as Import team. The new computer makes the entries of the move here too.
   - **Checking the copy**: the team must be there and paused.
     Instructions still waiting for a member go with the team and start on the new computer when you resume it there.
   - **Moved: the copy is the team now**, **Switching the new team on**, **Archiving the old team**,
     **Cleaning up**, **Done**.
5. You may close the dialog with **Hide**. The move goes on without it. A tap outside the dialog and the Esc key do not
   close it; only its own buttons do. While the move is starting, nothing closes it. Above the teams a line says where the move
   is, for example "The move of web from Maple to Birch: Unpacking.", or says that it **waits for you**. Choose **Open the move**
   on that line to open the move again, also after you reload the page. Until it ends, the team's row shows **moving**, or
   **move waits for you** when the new computer is missing something or a key code is to be compared; the row's **Move**
   button opens the move too.

When the move is done:

- The dialog links to the team on the new computer and lists **Left to do on <computer>**: what to type again, what to
  sign in to, what arrived switched off, what was reused, what was renamed and what was not created. It also tells you
  to compare the package code (see [Secrets](#secrets)) and, last, to delete the archived copy on the old computer when
  you are content. The line above the teams stays, saying that the move is done (or failed, or was cancelled, and that the
  team stays where it was), with **See the result**, until you choose **Close** in the dialog. Hide and the link to the team
  leave it. When you open the dialog again after Hide or after reloading the page, the list comes back without the addresses, the commands and the reasons that some entries were not created. It is kept only in the same browser tab: in another tab or browser, or after you sign out, the list is shorter, so note anything you need before you close the tab.
- On the new computer the team is there, **paused**, with [the import checklist of Import team](export-import-team.md#ready-on-this-computer)
  and the move notes. Resume it when you are ready.
- Without **Include secrets**, no secret value has moved. The team's environment variables arrive by name only, so you
  enter their values again on the new computer. With it, the dialog says how many secrets were carried and how many you
  must set again.
- On the old computer the team is **archived**, and its Teams page marks it **Moved to <computer>** with the time of
  the move and, when both computers can show one, the package code. Its files stay there until you delete the team.
  Deleting it leaves its scripts on that computer's Scripts page as **Unassigned**. To remove them, tick the box to delete
  them too when you delete the team, or open each one on the Scripts page and choose **Delete** in its **⋯** menu.
  The Connections and integrations stay there too: a move deletes nothing on the old computer.
  Finishing the move takes the waiting instructions off the old team, so they do not start there if someone unarchives
  it; their text stays in its history.
- Each team writes the move in its own audit: **moved out to <computer>** on the old computer, **moved in from
  <computer>** on the new one. When the move creates, the new computer's line also says, by name, which entries were
  created, reused or not created, and the old computer's says whose settings were put into the package. A move that is refused is written with the refusal sentence. The cloud's
  Activity lists each move's start, commit, end, cancel, failure and roll-back, and each computer logs every step in its
  Cloud Link log.

## What a move brings

The team's cards arrive as they stood on the old computer, so a card that you or the Manager moved to Done stays there.
Alerts that you dismissed for this team on the old computer stay dismissed on the new one. A card of a completed
deliverable moves only when you include closed deliverables.
See [Import a team](export-import-team.md#import-a-team).

When both computers have confirmed the Team moves words, the move brings the team's **Connections**, **integrations**
(APIs, websites, mailboxes, MCP servers and CLIs) and **allowed actions**, as well as the team itself. The old computer
puts their settings into the package: names, addresses, actions and rules. It puts in no secret value, unless you ticked
**Include secrets**. Nothing is started, tested or called while the package is made.

An API's actions come with the description of their parameters. A default, an example or another value in it that looks
like a secret, or that belongs to a parameter named like one, is left out, and such a part of a description reads
"[hidden]". An action with a secret in its route, its id or a parameter's name is left out whole. To get what was left
out, refresh the API's actions on the new computer.

The new computer treats what arrives as untrusted. Each entry passes the same checks as one you add by hand. The
dialog shows, next to each entry, its full address or exact command as the new computer reads it, so that you never
type a secret beside a name alone. An address that held a login or a secret is shown without it. A long one is cut in the
dialog; the new computer shows it in full before you allow it or type a secret.

For each entry the move does one of these:

- **Reused.** An entry on the new computer that is the same service and the same account is used as it is. Its secret is
  never written. An API, a website or a mailbox is turned on for the moved team. Nothing of another team changes.
- **Created.** Anything else is made. It has a Connection that this move made, or none: a created entry is never
  joined to a Connection that was already there.
- **Renamed.** Names are unique on a computer. When a name is taken, the new entry gets a free name: a Connection or a
  mailbox "Twilio (2)", an API or a website "Twilio 2", an MCP server "Twilio-2". A CLI is never renamed: one with the
  same command name is reused. The team's scripts go on working: each name that led them to an entry on the old computer
  leads them to the same entry here, also after a move back, when two entries had the same name. See [Names in scripts](connections-and-integrations.md#names-in-scripts-after-a-move). Instructions
  that name the old entry must be changed to say the new name: the dialog lists each one when the move is done.
- **Left off until you allow it.** An MCP server and a CLI are made but not turned on for the team, and a program of the
  team arrives asking before each run. Each is listed in **Ready on this computer** with its exact command and an
  **Allow** button. An MCP server or CLI that was already here and is on for all teams is on for the moved team too.
- **Not created.** An entry that fails its check is listed with the reason, and the move goes on. Examples: its address
  is not an http or https address, its text holds hidden characters, or part of its address was a secret and was taken
  out. Add such an entry by hand. When another API, website or mailbox on the new computer already has its name, the
  team's scripts are refused that name, so that they never use the other entry by mistake. When the name led to the entry
  only with its kind, as `email:Twilio` does, only that way of writing it is refused. The move notes say so. **Stop doing
  this** on the Integrations page ends it.

Also:

- **Sign-ins to do again.** A Connection that signs in through a provider is made but is not signed in, because its
  sign-in never moves. A website's sign-in session and the agent's own sign-in never move either. The dialog lists each
  sign-in to do again.
- **Allowed actions.** The team's rules for each entry come along for this team only, also on an entry that was reused.
  The new computer's rules for all teams are joined with them, and copied for this team where that is needed. What the old
  computer made ask or refuse is never allowed here without asking, and what the new computer's rules for all teams
  refuse stays refused. Where rules overlap only in part, the result can be stricter than it was. Each rule that was not
  carried or became stricter is named in the move notes. When a strict rule could not come along, every action of that
  entry asks until you check the rules. No rule for all teams is written or changed. An "Always allow, any commit" rule for
  every team does not loosen a CLI rule that the move wrote for this team as ask or refuse. That holds until you change the
  team's rule, or choose "Always allow, any commit" for this team. Saving the rule again as it was changes nothing.
- **A mailbox's send policy** comes along for this team in the same way.

A move that creates nothing (a computer has not confirmed or is older, or the cloud is older) brings none of this.
It works as earlier versions did.

## Ready on this computer, and the move notes

After a move the team's page on the new computer has two boxes.

**Ready on this computer** lists what you still have to do, each with what fails until then. See
[Ready on this computer](export-import-team.md#ready-on-this-computer). A move adds:

- a secret or an open field to type for a created Connection or MCP server,
- a sign-in to do again,
- an MCP server, CLI or program that is off, with **Allow** for this team,
- a mailbox that is **Not tested** on this computer, or whose last test failed. Press **Test** on it in
  **Settings > Integrations > Connections**. A reused mailbox that already works here is not listed.

An item goes by itself when it is done. A field that is not a secret and was empty on the old computer is not asked for.

**Move notes** (a folded line such as "2 things to know about this move from <computer>") hold what you only need to
know: what was not created and why, what was renamed, an entry made without its Connection, an MCP server or CLI that was
reused, and the rules that were not carried or are stricter now. The notes stay until
you choose **Dismiss**.

## Secrets

By default a move carries no secret. **Include secrets** also moves the values of the team's environment variables and
the secrets of the Connections the move creates. Only an Org Admin can tick it.

It is offered only when both computers are current versions and can compare a key code. When one is older, the dialog
says which, and the move goes without secrets. A current computer never sends secrets to a key whose code you did not
compare.

**The key code.** With **Include secrets**, the move waits before anything is paused.

- The new computer makes a one-time key for the move. Each computer shows a code of 20 letters and digits in four groups
  of five: the old computer shows the code of the key it was given, the new computer shows the code of the key it made.
- The code is made from the move, the key and the **kind** of the move: whether it creates Connections and integrations
  on the new computer, or creates nothing. The kind is part of what you confirm, and the notice on each computer says next
  to the code which kind it is: "This move makes the team's Connections and integrations here: secrets go into the ones it
  makes", or "This move creates nothing here: secrets go only into Connections of the same name that you confirmed at this computer's window; the others are listed in the Ready list here, to set again". The old computer
  names the new one instead of "here", and says "there" for the Ready list. If the cloud tells the two computers
  different kinds, the two codes differ and you answer **Not the same**. If the kind changes after the key was shown,
  on either computer, the move is refused with "The kind of this move changed after its key code was compared" before
  anything is sealed, sent or written (`move_changed`). Cancel the move and start it again.
- Compare the two codes in the Yawble windows of the two computers themselves, not through the cloud. A notice at the top
  of the window shows it, on any page. The cloud's dialog shows no code and says that it waits for you.
- On the old computer, choose **Same** or **Not the same**. The new computer only shows its code. If the new computer
  shows no code for this move, or another one, choose **Not the same**.
- **Same** lets the move go on. **Not the same** ends it, and nothing has been paused or sent. When the code changes
  while you compare, nothing is confirmed: a new code is shown only when you ask for it, and you compare again.
- When the connection to Yawble's core is lost while you answer and the code is then gone, the window says that it does
  not know whether the answer arrived: look at the move in Yawble Cloud.
- You have 10 minutes. A move that is not answered in that time ends, and nothing was paused. The new computer keeps its
  code until the move begins, is cancelled, or 6 hours have passed.
- The old computer seals the secrets only to the key whose code you confirmed. Another key is refused.
- After **Same** you can no longer take the answer back in the window. If it was a mistake, cancel the move in Yawble
  Cloud. Once the secrets are on their way, a cancel is the only thing that undoes it.

**What goes with it.** The secrets are sealed to the new computer's one-time key. The cloud carries them sealed and cannot
read them, unless it had swapped the key, which is what the key code shows. The new computer keeps its key in memory only
and never saves it.

- The team's variables go into the new team.
- The secret of a Connection that the move **created** is written into that Connection. A value that looked like a
  secret and was cut out of the settings (an account number, for example) is written into it as well. Without **Include
  secrets** you type these values yourself.
- The secret of a Connection that the move **reused** is never written. The Connection keeps what it has.
- A sign-in through a provider is never carried: sign in again on the new computer.
- The move does not test what it made: its only call to an address that came in the package is this: after the move is written it asks each repository's
  address once with your own git (`ls-remote`: nothing is fetched or pushed, at most 20 seconds in all), and a repository
  that does not answer gives a note while the move still finishes. It starts no program. The
  Connections stay "untested" until you press **Test** on them. For a mailbox, **Ready on this computer** says so with a
  **Not tested** item. Reading that list opens no mailbox either.
- Every move with secrets, whatever its kind, seals the secrets with a hash of the settings (`setup.json`; a package
  without one seals the word `none` in its place), and the new computer compares it before it writes the first row, not
  even a variable. A package whose settings were changed after the secrets were sealed fails with "The settings changed
  on the way; nothing was changed." (`settings_changed`): changed settings cannot receive the secrets. A `setup.json`
  added to or taken out of the package counts as a change. The hash does not prove who sealed the secrets, which is why
  you compare the package code.
- A package whose secrets carry no hash comes from an older Yawble on the old computer, which does not tie them to
  the package. The move fails with "The old computer's Yawble is older and does not tie its secrets to the package, so
  they cannot be trusted. Nothing was changed. Update Yawble there, or move the team without Include secrets."
  (`secrets_not_tied`), also when the move creates nothing.
- When the new computer no longer holds the key, or cannot open the secrets with it (it was restarted, 6 hours passed),
  the move is refused before anything is written. Nothing is restored without the check.
- A secret that cannot be put in place is counted as one to set again.

**A move that creates nothing** (an older or unconfirmed computer, or an older cloud) brings the secrets by name only,
and only into Connections you have **confirmed at this computer's own window**. A Connection's secret and an
integration's sign-in token go into the Connection of the same name on the new computer, when that Connection was made
by you in the app's window, or saved or signed in to there since, and nothing has changed where it leads. A value that Connection
already has there is **replaced** by the moved one, for every team that uses the Connection. The old value is not kept,
so a move cancelled or failed after that does not bring it back. When the new computer has no Connection of that name,
the move does not make one: its secret is one to set again. After such a move, a sign-in that was put into one of your
own Connections is checked with the call that Connection already makes, to the address you saved there; no address from
the package is called.

Any other Connection gets no secret by name from a move, and its secrets are listed in **Ready on this computer** to set
again. The reason says that the Connection was made or changed outside this computer's window (or by a move), and names
what uses it: check where it leads and what uses it, save it in the window, then enter the value. A Connection is
confirmed by the app's own window only: a new Connection, **Save** (also with nothing changed) or a completed sign-in
that was started there. A save, or a sign-in, from the cloud viewer, the Concierge, an external client, a trigger or an
agent never confirms. What was saved over the cloud does not count, even when nothing in it changed.

Every secret a move left this way has its own entry, also when the Connection already holds a value, and the entry stays on
each later read. When a value is there it says so: the team keeps working with the value that is here, which may be the old
one. The entry is done when the Connection is confirmed at the window (a save or a sign-in) and has its value; confirmed
with no value, the plain entry for a missing value takes its place. Or press **Keep this value**: that says the present
value is right and takes the entry away, without confirming the Connection, so a later move still leaves its secret to you.
**Keep this value** is shown at the window only and is refused with no value here. The entry never stops the team from running.

The confirmation is taken away, in the same step, by anything outside the window that changes where the Connection
leads: its name, kind, a plain field's value, the set of its fields, or a sign-in's client ID or addresses. It is also
taken away when an API, a website, a mailbox, an MCP server or a program's Connection binding is made or changed outside
the window so that the Connection is newly used, or what uses it goes to another address, command or sign-in. A change
of only a secret's value, a token refresh, a test, and a move's own write of a secret neither give nor take it. The
write that takes it away comes before the change to the entry, so a stop in between leaves the Connection unconfirmed.
A move that creates can bind a program to a Connection that was already here (a Connection of the same key): that
Connection loses its confirmation. It is also taken away outside the window when an import keeps a program's binding
(a copy whose original team is here, with the same program and the same binding), because that program now arrives from
off the window. And it is taken away when a repository is added under a name a program uses, or made the main one,
outside the window: such a program now runs something else. An API, mailbox or MCP server that a creating move makes is only given a Connection
the same move made.
An API with no service URL that Discover then fills from its spec, or whose spec sets its sign-in, loses the confirmation of its Connection when Discover was not started at the window, and so does one whose documentation link is changed outside the window while it has no service URL.

**Connections from before this change** all start unconfirmed: nothing on a Connection says who made it, and a wrong
guess would send a secret to a stranger's address. The cost is one **Save** in the window for each Connection that should
take a moved secret by name.

A separate mark says that a move made a Connection and you have not taken it over: any save of yours clears it, over the
cloud too, and the removal of what a move made uses it. It is not the confirmation. Neither is shown in the window or put
in a package. A file import and a copy keep their rule: a copy never overwrites a value the Connection already has.

**The package code.** The settings and the team's data travel in a package. The cloud holds the package's key in memory
while the move runs, and holds the encrypted package. A cloud that someone has taken over could change the package on
the way, for example scripts, instructions, settings or allowed actions. Nothing stops this, but you can see it.

- Each computer shows a package code of 20 letters and digits in four groups of five, made from the package it made or
  received. The new computer shows it in its move notes. The old computer shows it beside **Moved to** on the team's page
  and in the Teams list.
- Compare the two in the two computers' own windows, after the move. The codes are shown only in the computer's own
  window, never to a cloud viewer or the Concierge.
- If the new computer shows no code, it has an older version of Yawble, or the package was changed on the way. Check its
  version there.
- **If the codes differ, do not use the new team.** On the new computer, choose **Remove what the move made** first, when
  it is offered (below). Then delete the team. On the old computer, open Teams, choose **Unarchive** (the team comes back
  paused) and resume it. Anything the new team did meanwhile is lost. If secrets came along, replace them at their service.

## Remove what the move made

The move notes have a button **Remove what the move made** for **14 days** after the move. It is offered only at the
computer's own window and only while something can still be removed.

- It opens a list of the entries the move created, with whether each holds a secret and which scripts, watches and
  programs of this team use it. It ends with: "This removes these entries and their secrets; this team's scripts that
  use them will stop working."
- It removes an entry only when the entry is still as the move made it, and no other team uses it and it is not turned
  on for all teams. Otherwise the entry is **kept** and listed with why: "changed since the move", "used by or turned on
  for other teams", or "already gone". After a Remove that kept entries, the button stays for the rest of the 14 days and
  lists them with the reasons. Once the reason is gone (for example, no other team uses an entry any more), **Remove**
  takes it there. Or remove it by hand if you want it gone sooner. An entry that is gone drops off the list.
  An API or website for which you chose another Connection counts as changed; signing in again does not.
- A Connection that signs in through a provider is kept as changed when you signed in to it or saved it yourself, or when
  its client ID or one of its addresses is another one than the move made. A token refresh or a test does not count.
- A secret you typed into another kind of Connection does **not** keep it: when nothing else in it changed, **Remove**
  takes the Connection and the secret. You ask for the removal here, and it is the first step when the package codes
  differ.
- Before it removes anything, it reads the list again. When the list changed since you opened it, nothing is removed and
  the new list is shown.
- Another team uses an entry also when it only has rules, choices or a send policy for it, or an open item for it in
  **Ready on this computer**. So an MCP server or CLI that a second moved team waits for is kept, with its Connection and
  that team's rules.
- What the move **reused** is not touched. A Connection that you made later, when you typed a secret for an MCP server, is
  yours and stays.
- After the 14 days the button is gone and the entries are ordinary entries. Remove them on the Integrations and
  Connections pages.
- **Dismiss** on the move notes ends the offer too, and the notes say so beside the button. Dismissing in the computer's
  own window also takes away the package code. Dismissed from a cloud viewer or the Concierge, the notes go and the code stays,
  and so does the button.
- If you delete the team first, the notes go with it, and so does the button. The entries are then ordinary entries.

### A renamed integration that was removed

When a script's team reads an old name as a renamed entry, and that entry is later removed (by hand or by **Remove what the
move made**), the script does not fall back to another entry of that name. It stops with "'Twilio' was removed".

- The Integrations page lists such names together above its tabs, and the team's page lists the removed ones for that team.
  A renamed entry that is still there has a line at its own card: "Team Alpha reads 'Twilio' as 'Twilio 2'".
- **Stop doing this**, at the computer's own window, asks once and ends the alias. From then on that team's scripts look
  for an entry that really has the old name.

## Cancel

**Cancel the move** is in the dialog until the step **Moved: the copy is the team now**. After that the move can no
longer be cancelled and it goes on to the end.

When you cancel, the dialog says **Cancelling: everything is being put back.** The old computer stops packing or
sending, deletes the package and puts the team back as it was before the move. The new computer stops receiving or
unpacking and removes the copy it had made. The move ends as **Cancelled: the team stays where it was**.

On the new computer the entries the move made are taken back too: Connections, mailboxes, APIs, websites, MCP servers and
CLIs, and their secrets. An entry is kept when another team uses it or waits for it, or it is turned on for all teams. An
entry that you changed in the meantime is kept too, and so is a Connection you have taken over (below). The audit says
what was removed and what was kept. An entry that was reused is not touched, and its rules for this team go with the team.
The old computer deletes nothing.

## When something fails

A move that fails before **Moved** is put back the same way as a cancel. It ends as
**Failed: the team stays where it was**, with a sentence on why, for example:

- The target computer already has this team.
- The source computer no longer has this team.
- The target computer could not verify the team, so it stays on the source computer.
- The target computer could not import the team. Nothing is lost: the team runs on the source computer again. The reason is in Logs on the target computer.
- The plan no longer allows team moves.
- The move was not finished within 2 days, for example because a computer was offline, so it was stopped. The team stays on the old computer and is put back as it was as soon as that computer is online.
- The transfer was interrupted, so the move was stopped and the team stays on the source computer.
- The key code was not compared in 10 minutes, or it changed.
- The settings changed on the way; nothing was changed.
- The kind of this move changed after its key code was compared.
- The old computer's Yawble does not tie its secrets to the package.

What it means for you:

- **Nothing is left half-done.** The new computer removes only the copy this move made, with the Connections and
  integrations it made. A team that was already there is never touched. An entry that another team already uses stays, and
  so does one you changed or took over, as said below.
  The downloaded package is deleted.
- **The old team is archived only after the new one is active.** Until the new computer says it has switched the
  team on, the team on the old computer is only paused.
- **A computer that stops mid-move** (closed, restarted) asks the cloud about its open moves when it connects again.
  A move the cloud no longer knows goes back: the old computer puts its team back, and the new computer removes its
  copy. A copy that was still being received or unpacked cannot go on, because the key to the package lived only in
  memory, so the move fails and is put back. A put-back that did not finish is tried again each time the computer
  connects.
- **A connection that drops just after the upload** does not stop the move. The old computer keeps the package's key in
  memory until the move ends and sends it to the cloud again each time it connects. If its Yawble was restarted, the key
  is gone and cannot be sent again.
- **What you changed in the meantime is kept.** When the new computer puts a move back only after such a stop, at a
  later try, or because the move is cancelled, it keeps an entry that you changed since the move made it, with its
  Connection and secret. It also keeps a Connection that you have taken over, with its secret: you typed a key or an open
  field into it and saved it, or you signed in to it. The API, website, mailbox or MCP server that uses it stays with it.
  An import that fails by itself is put back at once and keeps none of this. The copy of the team still goes, and its
  rules for that entry with it. The audit names what was kept. When you move the team again
  with a move that creates entries, a secret is never written into a kept Connection. The move reuses a kept entry only
  when it is surely the same service and account. Otherwise it makes a new one beside it, such as "Twilio 2". A move that
  creates nothing can replace a kept Connection's secret: see **A move that creates nothing** under [Secrets](#secrets).
- **The cloud keeps nothing afterwards.** However a move ends, the cloud deletes every part of the package. A
  transfer not finished within 2 days is stopped and deleted (the cloud checks when it starts and then every hour; a
  storage rule that runs about once a day removes anything still there). The old computer keeps the team and puts it
  back as it was as soon as it is online.

## Limits

- A package can be up to 20 GiB as stored in the cloud.
- One move at a time per team.
- A move makes at most 200 entries. An entry that is over a size limit is not created and is listed.
- The package is encrypted. The old computer makes its key and the cloud passes it to the new computer. The cloud holds
  the key in memory until the move ends, and no computer logs it. While the move runs, the cloud
  holds both the key and the encrypted package. Only the package code shows a change made there.
