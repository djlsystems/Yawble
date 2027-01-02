# Export team and Import team

**Export** writes a whole team to one file on disk. **Import team** reads such a file and adds the team to this
computer. You can use them to move a team to another computer, keep a copy of it, or hand it to someone.

- The file ends in `.yawble-team`. It is a zip with a manifest that holds a hash of every part. Import checks every
  hash before it changes anything.
- Both need no cloud account and no Cloud Link, and they work on every plan.
- **Export** also works when you reach the app remotely, from a phone or a browser, if you are signed in as a full
  viewer. A read-only viewer cannot start it. A remote export has no save dialog: the file is saved on the computer that
  runs the app, in its `data\exports` folder, named `<team>-<yyyyMMdd-HHmm>.yawble-team`. The dialog shows that path.
- **Import** runs in the desktop app only. It is not offered when you reach the app remotely.
- **Team Settings > Data** shows what the team stores: tables with the size of each part, and for each member a
  **Clean up** button. Clean-up is offered only for a member who is idle, and it asks you to confirm first.

## Export a team

On the **Teams** page:

- **Tiles:** each team's tile has an **Export** button, next to **Settings**. An archived team's tile has no Export
  button, so export it from the Details view.
- **Details view:** each row, archived teams included, has an Export icon button next to Settings.
- **The head of the page:** an **Export** button beside **Import team** (a remote view has no Import, and keeps
  Export). It exports the teams you have ticked, or opens the list when none is ticked. Its arrow offers **Export
  selected teams…**, **Choose teams to export…** and **Export all teams…** (the teams that are not archived). The
  selection toolbar of the Details view has an Export too.

When you click Export:

1. In the desktop app, a save dialog asks where to put the file. It suggests a name with today's date, and the file
   type is `.yawble-team`. If you close the dialog without saving, nothing happens and the team is not paused. When
   you reach the app remotely there is no save dialog: the file goes to `data\exports` on the computer running the
   app, and the Export dialog shows the path.
2. The export starts in the background. The team is paused, and the export waits
   until its runs have finished or stopped. New work does not start. An archived team is already quiet, so it is
   exported straight away.
3. The Export dialog stays open and shows how far the export is: the step, the bytes written, the time it has taken and
   **Cancel**. **Close** leaves the export running in the background. The team's tile (or its row in the Details view) and
   the title bar's indicator show it too (see [The background run](#the-background-run)).
4. When the file is written, the dialog says **Exported to <path>**. The team **stays paused** because you may be about
   to import it on another computer. Resume it when you are ready.

**Several teams:** each team is exported on its own, and each one gets its own file. The **Export teams** dialog ticks
several teams, takes one folder (on the desktop; remotely there is no folder to pick) and starts one background export per team (`teams.exportStart`). Each team then has its own row
with its progress, its own **Cancel** and its result. A team that already has an export running is listed with the reason, and
**Retry failed** starts just the exports that could not start again.

### The background run

The Export teams dialog and the Import team dialog only start the work; the core does it in the background. The Import team
dialog closes at once. The Export dialog stays open to show the progress, and you can close it at any time. Either way you
can leave the page, or even close the window's page, while the work goes on.

- **The Export dialog.** One row per team: the step, the bytes written, the percent when it is known, the time it has taken
  and **Cancel**, then the result: the file's path and size with **Open folder**, the whole error, or that it was cancelled.
  An export that has left the list before its end was seen is shown as no longer listed, with the path of its file.
- **The Teams page.** A team being exported shows one line on its tile, or under its row in the Details view: the step, the
  percent when it is known, the time and **Cancel**. Afterwards it shows the result or the error until you **Dismiss** it.
  A tile shows as many whole lines of a long error as it has room for; **Show all**, there only when some of it is hidden,
  opens the whole text. The Details view always shows the whole error. Both work the same in a remote view.
- **The indicator.** The title bar shows a small turning ring beside the Cloud Link indicator while a background export
  or import runs. It is hidden when there are none. A click opens a list with one entry per task: the team, what it is
  doing now, the bytes written, the percent and the time it has taken. The ring becomes a tick when only finished tasks
  are left.
- **The steps.** An export shows *Pausing the team: waiting for N runs*, *Sealing secrets* (step `secrets`,
  only when the export includes them), *Database*, *Documents*, *Member homes*, *Transcripts*, *Repository <name> bundle* and *Zipping* (it never shows *Checking*). An import shows *Reading the
  file*, *Checking*, *Documents*, *Repository <name> bundle* and *Database*. While the size is only an
  estimate, the percent reads **about 40%**. During *Repository <name> bundle* of an export the task also carries
  `stepPercent`: git's own percent from its "Writing objects: N%" line (an integer 0-100, or null before git prints one
  and in every other step; it starts again at each repository). It is always present in the task's JSON, and the screens
  show it after the step: *Repository <name> bundle: 43%*.
- **Cancel.** Each running task has a **Cancel** button. It deletes the unfinished `.partial` file and the team stays
  paused. The entry then says the export was cancelled.
- **When it ends.** A finished export reads **Exported to <path> (<size>). The team stays paused.** with **Open folder**
  (shows the file in your file manager) and **Resume team**. A failed task shows the reason, and a cancelled one says so.
  **Dismiss** removes an entry; the core also drops a finished entry after 30 minutes.
- **Things to know about an import.** When a finished import left something for you to know, its entry has a folded line
  such as **2 things to know about this import**. Open it for the list: what was not restored, what was kept as it is here,
  and what will ask you again. The list holds at most 100 lines; with more, the last one says how many are left out. It
  stays until you dismiss the entry, or for 30 minutes; the app's log keeps the lines.
- **The watchdog.** If a git step (for example the bundle of a repository) makes no progress for 2 minutes, git is
  stopped and the task fails with: *git bundle for repository <name> stopped responding (no progress for 2 minutes); the
  export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way:
  please report it with the core log.* The verb changes with the step (`git verify`, `git clone`, ...), and
  an import says "the import was stopped". The `.partial` file is deleted.
- **A remote view** shows the progress in all three places read-only: no Cancel, Resume team, Open folder or Dismiss.
- **The log.** The core logs the start of a task, each repository it works on, and its end: done (with the size and the
  time it took), failed or cancelled (with the time). A log line names the team, not the task id, and the other steps
  (documents, database and so on) are not logged.
- **One at a time.** An export is busy per team: a second export of a team that is already being exported is refused as
  *busy*. An import is one at a time on the whole computer, not per team: a second import is refused as *busy* with
  *an import is already running; wait for it to end or cancel it*.
- The Teams tile's **Export** button opens the same Export dialog for that one team. **Continue** asks for the file in a
  save dialog and starts the background export (`teams.exportStart`). If the team is already being exported, the dialog
  shows the *busy* reason.

### What the file holds

- The team, its members and their settings, its **hire list** (each row's role, agent, model, position, count and
  ratio), the Board, the deliverables, the messages and the run history.
- The team's **backlog**: the items **meant for** this team (see the Backlog page), archived ones too. An item meant for
  no team, or only dispatched to this one, is not in the file; the Export dialog says how many items go with each team
  and how many are meant for no team. A link of an item to a deliverable or a team that is not in
  the file is cleared; the item stays. An item gets a new number on the computer it lands on, and the cards and
  deliverables that name it follow; a card whose item is not in the file names no item there. Titles and texts that
  mention a number are not rewritten. The import writes down the old number of each item (the one it had in the file)
  and which old numbers stand in an item's title or spec, and the file carries these lists again: an item keeps the
  numbers of earlier imports beside the new one. When the items get new numbers, the import's list of things to do
  starts with a line that says so (only the "sign in again" lines, and what a move says it could not make, stand above
  it): how many items, how much higher the numbers are, one of them as the example, that texts, messages, documents and
  Git still use the old numbers and, when a note stands under an imported text, that the app shows the new number there.
  A move shows the same line. No items, or numbers that did not move: no line. The file says which app made it
  (the migrations in its manifest): with the step that renumbers imported cards (`0133_imported_card_items`) in that list,
  the cards and the list are already in the file's own numbers and it is read as an ordinary file. A file without it, of a
  team that had itself been imported there, is read by proof, one deliverable at a time (an item pointing at the deliverable
  its dispatch message names): a distance of 0 between the number and the item means it began on the file's computer and
  its cards are the file's ids; exactly one distance above 0 among the others is the offset and gives those items; more
  than one, or a negative one, means those cards name no item and nothing is marked; a deliverable with no proof of its own
  names no item (it may have begun on the file's computer after the import, its number then an id there). A card that already names the proven item by its id
  keeps it. With no proof at all the file cannot be told from an ordinary one. The **files attached** to each carried item (`data/backlog/<label>/`, with the
  `.order` file that keeps their order) come with it, each with a hash the import checks. On the other computer they
  are put under the item's new label, which is known only when the rows are merged; a folder there that already holds
  files is never written into (those files are left out and the import's list of things to do says so), and an
  import that fails or is cancelled leaves none of the files it made. An attachment that looks like a sign-in (see
  *No sign-ins*) is not carried and is named in the file's list of what was left out; the carried `.order` does not
  name it.
- The **goals** of the carried deliverables, with the link of each deliverable to its goal.
- The **scripts** the team uses: each script with its files (without its `.git` history and without a file that looks
  like a sign-in), the team's use of it, its limits and the values it saved. Its run history comes only with the
  *Script-run history* part. A script's files are listed in the manifest on their own, each with a hash that the import
  checks like every other part. Triggers, tells and agents run only the saved version of a script, and the person says
  yes to each save, so the **saved version** is what is carried: its files are read from the script's own history. When
  the working files differ from it (unsaved edits, or a file deleted since the save), they are carried too, as a
  separate list with their own hashes. On the other computer the saved files are committed and stored as the script's
  saved version, then the working files are put in place and left unsaved, so the script shows *unsaved changes* as it
  did on the original computer. A script that was never saved is carried as its working files only and has no saved
  version afterwards. When a script's saved version cannot be read (its history or that version is missing), its
  working files are carried as a script that was never saved, and the manifest's excluded list says so for that script.
- The team's documents, and each member's home folder.
- The transcripts of the team's runs.
- The team's main repository and each writable extra repository. Each one is a git bundle with all its branches, so the
  members' committed work is in the file. The address of a repository's remote is kept as well, but only a clean one:
  for an http or https address the user name, password and token are cut off; an ssh address with a password or another
  login than `git`, an address with a query or a fragment, a local or network path and a `file:` address are not kept.
  The file never holds a password, and an older file that does is cleaned when you preview or import it.
  - On import each repository gets that address as its remote (`origin`) again. An address that cannot be used is listed
    in the import's notes: "The address of <repository> could not be used: the team cannot fetch, push or open pull
    requests there until you set it under Settings > Repositories". Setting it never fails the import.
  - After the import is written, the app asks each address once with your own git (`ls-remote`: nothing is fetched or
    pushed), all together, for at most 20 seconds. An address that does not answer gives a note ("did not answer: sign in
    to it with git on this computer, or check the address"); the import still finishes and the address stays set.
  - The members' own copies keep no remote.
- The **names** of the team's environment variables.
- A **description of each Connection and integration** the team uses, so the import can link it to one on the other
  computer (see [Descriptions of Connections and integrations](#descriptions-of-connections-and-integrations)).
- The folders the team uses on this computer, so the computer you import on can ask you to choose them again.

### Descriptions of Connections and integrations

The file describes each Connection, CLI, MCP server, API, website and mailbox the team uses, also one that is offered to
every team. A Connection that only an integration uses has a description of its own. A description says:

- the type and the name;
- the service: an address, the host an API signs in at, a mailbox's servers, or a program's file name (without its folder)
  and its arguments. Of a Connection the service is known only when it is a mailbox's;
- the account, when it is known. It is never guessed, and a CLI's is never known, because a CLI signs in by itself;
- what its sign-in asks for (the names of the fields, never a value), its scopes, and its path parameters (which parameter of an address is filled from which field of the
  Connection, such as the account number of an address; a binding that does not fit the rules is left out);
- how it is set up: what kind of Connection it is (a secret, a browser sign-in, a website or a mailbox), how an API or an MCP
  server at an address signs in and the name of the header or parameter that carries the key, and the address of an API's
  documentation. Never a value;
- the Connection it uses, and what in the team needs it;
- its setup note;
- the team's allowed actions: what the team may do with it without asking. One that is too long, or that may hold a
  secret, is left out of the file whole, because a shortened one could allow more;
- which parts were left out because they looked like a secret.

A description never holds a sign-in, also when you tick **Include secrets**: those go into the file separately, sealed.

**See them before you export.** In the Export dialog, **Show the descriptions** lists what the file will say about each
one. With several teams, each ticked team has its own button. If the descriptions cannot be read, the dialog says why and
you can still export.

**The setup note.** Write how to set a Connection or an integration up, for whoever imports the team: up to 500
characters. The field is in **Settings > Integrations**, in the dialog that **Edit** opens for a Connection, a CLI, an MCP
server, an API or a website. The note goes into every export of a team that uses it, so never put a password, a key or
another secret in it. A Connection has the field once it has been saved, and a CLI once it has been set up here. A mailbox
has no field of its own: its description uses the note of its Connection.

### What the file does not hold

- **No secret values, unless you tick Include secrets.** Without it, only the names of the team's environment variables
  are in the file. With it, the variables, Connection secrets and sign-in tokens go into the file sealed with a passphrase
  you choose, and the import asks for that passphrase.
- **No sign-ins.** Files that look like a sign-in, a key or a token are left out wherever they are: in the members'
  homes, the documents, the scripts, the transcripts and the files attached to backlog items. Examples:
  `.ssh`, `.aws`, `.azure`, `.gnupg`, `.kube`, `.docker`, gh's config, `auth.json`, `.netrc`, files whose name holds
  `credential`, `token` or `secret`, and `*.key`, `*.pem` and `*.pfx` files.
- **No tool caches.** In the members' homes these folders are left out: `.nuget/packages`, `.npm`, `.cache`,
  `.pnpm-store`, `.gradle`, `.m2`, `go/pkg/mod`, `.cargo/registry`, `AppData/Local/npm-cache`, `AppData/Local/Temp`,
  any folder under `AppData` whose name starts with `Cache`, and the `cache`, `Cache*` and `statsig` folders inside
  `.claude`, `.codex` and `.grok`. The rest of `.claude`, `.codex` and `.grok` (settings, projects, notes) is kept.
- **No build output.** `node_modules` and `__pycache__` anywhere in a home, and `bin` and `obj` folders that sit
  beside a `*.csproj`, `*.fsproj`, `*.vbproj` or `*.sln` file. A folder of notes called `bin` is kept.
  Folders are skipped while the files are collected, so a huge cache is not read.
- The file's manifest records what each of these two rules left out (`leftOut`: the rule, the number of files and
  the bytes), and the import preview shows it. The export dialog shows an estimate of the file's size and of what
  is left out before you save (`teams.exportEstimate`).
- **No working copies.** The members' clones are not copied. Import rebuilds them from the repositories in the file.
  Work a member has not committed is not in the file.
- No read-only reference repositories.
- Nothing that belongs to the computer itself, such as its settings, its Connections or its policy. Of a Connection or an
  integration the file has the description. A key, password or token is in the file only with **Include secrets**, and then
  sealed.
- The import preview lists what the file leaves out, under **Not carried**: one line per group, written as
  *label (count): why*. A group appears only when the team has rows in it, and the count is how many. No table name is
  shown. The groups are:
  - **Connections and integrations**: their descriptions are in the file, but they stay on this computer, so each is
    linked or set up on the computer the team lands on (see [Connect this team](#connect-this-team)). A key, password or
    token is in the file only with **Include secrets**, and then sealed;
  - **What scripts reported and told in their runs**: it belongs to runs that happened on this computer;
  - **Script debugging and code chat**: breakpoints, explanations and the chat about a script's code stay with the
    original script;
  - **Run queue and wakes**: no run is queued or resumed on another computer, so the team starts paused. The work that
    still waited for a member is in the file and starts when you resume the team (see
    [Import a team](#import-a-team));
  - **Members' working copies**: they are rebuilt from the team's repositories;
  - **Folder bindings and program approvals**: folders are chosen again, and each host program is checked before its
    first run;
  - **Old team keys**: an old key belongs to the organization's reservations;
  - **The setup checklist**: the computer it lands on writes its own;
  - **Which deliverable each backlog item started**: the items come, but what they started stays on this computer;
  - **Concierge chats**: your chats with the Concierge, and what they watch for, are yours and not the team's, so they
    stay on this computer. Those in a file made before they were left out are not imported;
  - **Concierge plans and their steps**: the person agreed to them at this computer, so they never run on another one;
  - **The computer's roles**: roles are shared by the whole computer and stay on it. The team's hire list is not in this
    group: it is in the file (see *What the file holds*) and arrives with each row's role, agent, model, position, count
    and ratio. A row whose role is not on the computer it lands on still arrives, and the list of things to know about
    the import (after a move, the move notes) names each such role and says to add it under Settings > Teams > Roles. No
    role is added or changed for you. Until you add it, a hire from that row gets the job the Manager writes for it,
    with the row's agent and model. A hire with no job is refused, and the reason says that the role is missing.

  A file made before the counts were written shows the same groups with no count. A file made before scripts, backlog
  and goals were carried shows a note, *This file was made before scripts, backlog and goals were carried. Export the
  team again to carry them.* It does not block the import.

### If an export fails

- The file is written under a temporary name (`<file>.partial`) and gets its final name only once it is complete.
- If anything goes wrong (the disk is full, a file is locked, a repository cannot be bundled), the temporary file is
  deleted. Nothing half-written is left under the name you chose.
- If the team does not finish pausing, the app says so, exports nothing and changes nothing.
- If the export itself fails, the message says why. The team stays paused.

## Import a team

On the **Teams** page, click **Import team** at the top, next to **New team**. A dialog opens:

1. **Choose the file.** Click **Choose file…**, which shows only `.yawble-team` files, or type the file's path in the
   field and press Enter.
2. **Read the preview.** While the app reads a file you have just chosen or typed, the dialog shows **Reading the
   file…**. It does not show again while a new name or key, or an import as a copy, is checked for the file already
   shown. Reading changes nothing on this computer. The dialog then shows:
   - the team's name and key;
   - how many cards, deliverables, runs and documents the team has;
   - each repository, and its remote's address if it has one;
   - anything that blocks the import, in red;
   - notes on what you will need to do afterwards: environment variable values to enter again, folders to choose again,
     and a key that is already taken here, in which case the team gets a new key;
   - **Connect this team**, when the team uses Connections or integrations (see [Connect this team](#connect-this-team)).
3. **Import.** The button says how many Connections and integrations will be linked, for example **Import and link 3**, and
   they are named above it. **Import** is enabled only when nothing blocks the import. It starts the import in the background
   (`teams.importStart`) and the dialog closes; the title bar's indicator shows how far it is (see
   [The background run](#the-background-run)). If another import is already running (one import at a time, not one per team), the dialog stays open and says *an import is already running*. An export is busy per team: a second export of the same team is refused as busy.

When it is done, the indicator's entry says **Imported <name>. It is paused: resume it when you are ready.** It also
lists what there is to know about the import, when there is something (see [The background run](#the-background-run)). What
still needs you (the Team page lists it, see [Ready on this computer](#ready-on-this-computer)):
- set each team variable that has no value here, and add each Connection or sign-in that is missing here; one that was
  restored from the file, or that this computer already had, needs nothing;
- link each Connection and integration you left for later;
- choose the team's folders on this computer again;
- sign in to the agent CLIs the team uses, if they are not signed in on this computer;
- switch what uses Grok 2.x (the **Grok (unified)** agent), which Yawble does not offer yet, to **Grok Build (xAI)**.

The imported team is **paused** until you resume it, so nothing runs before you have checked it.

**Waiting work comes with the team.** An instruction or a report that still waited for a member when the file was written
is delivered once after you resume the team; an import as a copy gets it too, like its original. What was already done,
and anything of a deliverable that has ended, starts nothing. A file made by an earlier version may hold no waiting work:
send the instruction again.

**Cards arrive as they stood** on the other computer: the same lane, status and history. The export brings the Board up
to date with the team's messages before it writes the file, and the import never applies those messages to the cards
again. So a card that you or the Manager moved stays where it was put.

An earlier version could apply them again after an import: a moved card went back to its old lane, and its history held
lines twice. When Yawble is updated, it puts this right once. A card that you or the Manager had moved to Done goes back
to Done, unless it was given new work or a member reported on it after the move. Lines written twice are kept once. A
card that the end of its deliverable had put in Done (closed by you, expired, declared complete, or closed over a FAIL or as
won't-do) goes back to Done the same way.

**An ended deliverable arrives ended.** The message that ends a deliverable (you closing it, the app expiring it, or the
host declaring it complete) comes with the deliverable, with the same kind, time and reason. Nothing is started by it on this
computer: no retrospective, no stall alert and no Concierge update. A file made by an earlier version has no such message:
the deliverable there still counts as ended, but the file has no end to show for it.

**Alerts you dismissed stay dismissed.** The file holds the bell alerts you dismissed for this team, and no other
team's. The import keeps them under the team's new name and numbers, beside the ones already dismissed on this computer:

- A card left out of Done, and a stalled deliverable. A card alert shows again when a further card is left out.
- A request still waiting for you (an approval, a program, a host, a tool or a folder), and the team's sync note. A sync
  note shows again if its text has changed, for example when it names a branch that the new name renamed.

An alert that belongs to this computer is not carried: a kernel memory warning, a release setup check, a Concierge
action and a finished export or import. A card of a completed deliverable is in the file only with the closed
deliverables, so without them neither the card nor its alert arrives. A file made by an earlier version holds no
dismissed alerts, and an earlier version imports a newer file and leaves them out.

On this computer:
- The team gets its own folder in the app's data, named after its key.
- Its members' clones are rebuilt from the repositories in the file.
- Its transcripts go with the other teams' transcripts.
- Before anything is added to the database, the database is copied to `data/backups/before-import-<date>-<time>.db`.

### Connect this team

The import dialog lists each Connection and integration the file describes, with everything the file says about it. For
each one you choose what it is linked to on this computer: one of those offered, or **Later**. Nothing is linked that is
not named under **Will be linked** beside the Import button.

| What the row shows | When | What is chosen at first |
|---|---|---|
| One to link to, already chosen | exactly one here is the same type, the same service and the same account | that one |
| Several, or one with a warning | the service is the same, but the account is another one or could not be confirmed, or several are equal | **Later** |
| One or more CLIs | the same command is set up here. A CLI signs in by itself, so its account is not known | **Later** |
| One or more Connections whose service is not known | the file does not know the service either. Only a mailbox's Connection has a known one | **Later** |
| *check that this is the same service* | an older file, and one here has the same type and name | **Later** |
| *Not on this computer* | nothing here fits | **Set up** (see [Set up](#set-up)); or leave it for later, in [Ready on this computer](#ready-on-this-computer) |
| *Nothing to do* | the same service and account is on for every team here. For a CLI, the same command is enough | nothing to choose |
| *Nothing to choose* | only an integration uses this Connection, and the integration here brings its own | nothing to choose |

- **The same service** means the same address: the same `http` or `https`, host, port and path. Another subdomain or
  another path is another service. For a program it means the same file name and arguments (a Windows ending, `.exe`, `.cmd`,
  `.bat` or `.com`, does not count in the name), for a mailbox the same servers.
  The name does not count. When one here has the same name but another address, the row says both addresses and does not
  offer it.
- **A Connection whose service is not known** is never chosen for you, also when the account is the same: one address can
  be the account at two services. Those with the same account come first.
- **What the original team could do without asking** is listed under a row you can link. The import allows none of it by
  itself, also when an integration here has the same name. It is allowed only when you link the row and tick **Allow the
  same for this team**, and only for this team.
- **Allowed actions that were not restored.** While a row waits in
  [Ready on this computer](#ready-on-this-computer), its allowed actions wait with it. One that no waiting or linked row
  holds (from an older file, of a row with nothing to do, or left out of the file) is named in the list of things to know
  about the import, which stands with the finished import in the title bar (see [The background run](#the-background-run)).
- **A Connection that is missing** holds the import, as anything else the team needs and this computer lacks. When a row
  can link that Connection to one here under another name, choose it there: it no longer counts as missing, and **Import**
  is enabled when nothing else is missing. If you go back to **Later**, it is missing again. **Go ahead anyway** imports the
  team without what is missing, and still links what you chose.
- Your choices stay while you change the name or the key. Another file starts afresh.
- Linking makes no new Connection or integration, starts no program and calls no address. It is the same as offering the
  integration to the team in **Settings > Integrations**, or choosing the Connection for a program yourself.
- **A file import never creates a Connection or an integration by itself.** [Move team](move-team.md), between two
  computers that confirmed the Team moves words, makes them, and you make one yourself with [Set up](#set-up).
- When a link cannot be made, the team is imported all the same and [Ready on this computer](#ready-on-this-computer)
  lists it with the reason.
- The text in the rows comes from the file and is shown as plain text. A file someone sent you can say anything, so check
  the address and the account before you link.

**A file from an older Yawble** gives only the names of the Connections the team's programs read, so only those have a row.
The dialog says so, and it chooses nothing for you: check that each one is the same service.

### Set up

A Connection, a mailbox, a command-line tool, an MCP server, an API or a website that is not on this computer has a **Set up** button, in
[Connect this team](#connect-this-team) and in [Ready on this computer](#ready-on-this-computer). A row that offers others has it too, for when none of them is
the one you want. It opens one dialog that walks you through making it:

1. **What it is**: its name, what it is for, an API's documentation address in the file, what in the team needs it, what to
   get, and the file's note.
2. **Check the service.** You confirm where the sign-in goes: the IMAP and SMTP servers of an email account, the site of a
   website login, or the provider of an OAuth sign-in. The file gives a mailbox's servers; it has no address for a website
   or OAuth Connection, so you type it. A part the file hid or cut is named and left empty. No password or secret field and
   no sign-in button is there before you confirm. To change a confirmed value, change it here, and confirm again.
3. **Sign in or type the value**, in the form **Settings > Integrations > Connections** uses, filled in from the file. The
   confirmed servers, site or provider are not shown a second time in it. For an OAuth sign-in, the scopes the file asks
   for are named as the file's; none is ticked or filled in, so you choose the access. A mailbox can also use an email
   account that is already here: each is listed with its address, and when the one you pick has another address than the
   file's, the dialog says so before **Use this account**.
4. **Test.** An email account signs in to its servers; a website login is checked after you sign in; for OAuth the sign-in
   is the test. A key or token that nothing here uses yet has no test, and the dialog says so. The reason a test or
   sign-in failed stands directly above the buttons. When a test fails, what you
   typed stays, and trying again changes the same Connection. When a test proves nothing, you can link it as it is.
5. **Linked.** In the import it is listed under **Will be linked** and linked when you import. In the Ready box it is
   linked at once. When what was saved is not what you confirmed, the dialog shows both and asks before it links. It then
   offers the next one that can be set up.

For a program, steps 2 to 4 are these. Nothing is started, and no address is called, before you say so. A file written on
Windows names the program with its ending (`gh.exe`, `npx.cmd`): the dialog fills in the name without it.

- **A command-line tool.** You confirm the program's name. The dialog then shows the file that name would run and the
  folder it would start in. **Approve and run** starts that file to read its version, whether it is signed in and its help.
  When it is not signed in, sign in in a terminal from the dialog and press **Check again**, or link it as it is. When it
  is not found, the dialog shows how to install `gh`, `git` or `az` (you run that yourself), and **Look again**. In the
  window on the computer itself, **Choose file…** picks the program's file instead; **Approve and run** then runs it.
- **An MCP server on this computer.** You confirm the program and its arguments, one per line. Each line has its
  number beside it; a long argument goes on under the same number. When the file left the arguments out, type them or say
  that it takes none. The dialog then shows the exact file, arguments and folder. You type the values of its variables,
  or pick or make the Connection it uses. **Approve and run** saves the server, starts that program and reads its tools.
- **An MCP server at an address.** You confirm the address. Then you give its token, or sign in in the browser, as the file
  says, and the dialog calls the server. A server of that name that is already here is never changed: give this one
  another name. When the file says a header carries the token and does not name it, type its name or pick the usual
  `Authorization: Bearer`.

For an API or a website, the dialog uses the same form as **Settings > Integrations**.

- **An API.** You confirm the service address and the documentation address, which may be empty. **Add and read its
  actions** then saves the API and reads its description. The sign-in starts from what the file says, and **How does this
  API sign in?** names it ("The file says: a token"). When the
  description says something else, you pick which to use. A header or parameter the file does not name is asked for. For
  OAuth the sign-in and token addresses are shown in full above the fields for your app. Then type the key, pick a
  Connection or make one, and press **Save and test**. The service address saved is the one you confirmed.
- **A website.** You confirm the site's address, then pick or make a website login, or none for a public site. **Add and
  check** saves the website and checks the login.
- **The test** of an API calls one of its `GET` actions that needs nothing and is already allowed. A new API usually has
  none, so there is no test. When other APIs use the same Connection, or the service gives no clear answer, the dialog
  says that nothing was proved. A refused sign-in keeps what you typed, and trying again changes the same entry.
- **The actions the original team could do without asking** are offered only when what you set up is the file's service.
  In the Ready box you get an unticked **Allow the same for this team** before the link; in the import, the row has its
  own tick box once the dialog is closed. For another service the dialog says that they were not taken over. An API or
  website whose actions could not be read does not get them, and the dialog names those left out. The dialog also names any
  allowed action of any type that was refused, with the reason.

When what would run changes after you saw it, nothing is started: the dialog shows the new file and asks again.

- What you save stays when you close part way. The row then offers it, if it is the same service as the file's.
- The file's text is never trusted: it is shown as plain text, and an address in it is not a link. A row whose name or
  service has characters that cannot be seen gets no **Set up**, and says why.
- In a view through the Cloud Link, **Set up** has no button for some steps, and says to do them in the Yawble window on
  the computer: an OAuth sign-in (of a Connection, an API or an MCP server), making a new website login, signing in again
  after a failed website or OAuth API test, and choosing a program's file. A terminal sign-in is also done on the
  computer. An API's OAuth sign-in that is already there can be picked, and a website Connection set up on its own has
  **Sign in** after **Save**, whose window opens on the computer. A read-only view has no **Set up**.

### Programs that read a Connection

A program of the team can read a secret from a Connection. After an import or a move such a program has **no Connection**
until you link it, also when a Connection here has the same name or number: it could be another one. There are two
exceptions: a move that creates, and a copy whose original is here (below). In a move that creates, a program gets the
Connection that the move made or reused for it, and no other.

- Until then the program does not run. **Programs agents may run** says why, in place of the Connection.
- Link it in [Connect this team](#connect-this-team), in [Ready on this computer](#ready-on-this-computer), or in the
  program's **Advanced** options. One link does it for every program that read the same Connection.
- A program that reads two Connections is linked to one at a time, and runs when it has both.
- Linking changes the program, so if it had **Always allow** you are asked about it again.

**A copy whose original is here** is the other exception. Its program keeps its Connection when the original's program of the
same name still runs exactly the same thing with the same Connection: the same program, arguments and commands for each
system, repository, folders, parameters, watched files and variables. Any difference, and it has no Connection until you
link it. A program that keeps its Connection asks you at its first run, even if the original had **Always allow**, because
the files it runs came with the team file. The list of things to know about the import names such a program only when the
file carried an **Always allow** for it. The original keeps its own **Always allow**.

### Ready on this computer

After an import or a move, the Team page shows a **Ready on this computer** box. It lists only what still has to be done
here, each with what fails until then and how to fix it. A secret that was restored, or that this computer already had,
is not listed. The team can work while items are open.

- An agent's command-line tool is listed while a member uses that agent. Switch those members to another agent and the
  item goes.
- **✕** closes the box to one small line, which opens it again. It fixes nothing. The box is back by itself when something
  new is listed.
- Set a team variable in **Team settings > Environment**.
- Fix a Connection or a sign-in in **Settings > Integrations > Connections**.
- **This could not be checked now** means that Yawble could not read what it needs to check the item, for example because
  this computer's credential store is locked (it cannot say whether a Connection's secret is stored) or its file cannot be
  read, or because the item's own data cannot be read. It does not mean that the item fails, and the other items are still
  listed. A Connection whose secret is missing is listed this way, and kept, while the store is locked, also when the
  import or the move was done then; it gets its usual words once the store answers, and goes once its value is there. Open
  the page again later: each item is checked every time the list is read. **Keep this value** says that this computer
  cannot say whether a value is here, and removes nothing, while the store is locked. **Allow** on an item that has
  become one that could not be checked says so ("This item could not be checked now, so nothing was allowed. Try again
  later.") and allows nothing.
- An item about a Connection follows it when you rename it: the item of the old name (any capitals) takes the new name in
  every team, and a skipped secret keeps its **Keep this value**. When the new name already has an item, the two become
  one, with every field they name; the item of a skipped secret wins over the plain one. When you delete the Connection,
  a team's item is removed if nothing of that team uses it any more. Something does when an API, website, MCP server or
  mailbox that uses it is on for the team (for every team, or linked to it), or a program of the team takes a variable
  from it. Then the item stays and says to add the Connection. It goes once none of those is left, on for the team and
  without another Connection. A save or delete that is refused changes no item. An item of a Connection that was never on
  this computer stays as it is.
- A Connection whose stored fields cannot be read is shown as needing a reconnect everywhere at once, the Needs You list
  and this box included, without restarting the app. This needs no secret to be read.
- A Connection or an integration you left for later, or whose link failed, has the same row here as in
  [Connect this team](#connect-this-team), matched again with what is on this computer now. Choose one and click **Link**.
  For one that is not on this computer, the item says to press **Set up**; where that button is not shown, it says to set
  it up in **Settings > Integrations** first.
  When the link is refused, the row says why. A read-only viewer sees the item without the choice. There is one row for
  each, for a copy too.
- A Connection that a program reads and that is not on this computer at all is listed once, by that row: it names the
  programs that cannot run without it, and has **Set up**. When an API, website, MCP server or mailbox of the team still
  used a Connection of that name that you deleted, the row also says that calls through the Connection fail. A
  Connection that is here but lacks a value is listed as its secret to enter; its row comes back when the value is there
  and a program still has no Connection.
- When you link that row to another Connection, or link one during the import, the secret item of the old name goes
  too if nothing of the team uses that name any more. While an API, website, MCP server or mailbox still needs it, the
  item stays.
- When you link with **Allow the same for this team** and an allowed action is refused, the link is made and a note names
  the action and the reason. After **Link** the note stands above the box, also when the box has nothing left, until you
  close it with **✕** (or close the app). After **Set up** it is at the end of the dialog.
- A team that uses the **Grok (unified)** agent (Grok 2.x) keeps that setting, and the box has an **Agent not offered** item
  for it, whether or not a Grok CLI is installed here. It says who uses the agent, and: "Yawble does not offer Grok 2.x yet.
  Switch to Grok Build (xAI), which uses Grok 1.0.x." The switch is one click where the agent is set (see
  [Agent CLIs](features.md#agent-clis)). The item goes when no member of the team uses that agent. The import's own check
  lists it with the same words. Checking again does not change it: choose **Go ahead anyway** there, then switch the agent
  once the team is here.
- A custom agent on this computer that is based on **Grok (unified)** has the same item under its own name, for example
  "Ada uses My Grok, which is based on Grok (unified)." and the same notice. Switch it in **Settings > Agents**; you can do
  that before the import, then **Check again**. The item goes when its base is changed or no member of the team uses it.
- Any other custom agent on this computer is checked by the CLI it is based on: that CLI is what must be installed and
  signed in.
- A move asks nothing on the way about these links, so everything it could not find ready here is listed as left for
  later. (A move with **Include secrets** does ask you to compare a key code: see [Move team](move-team.md#secrets).)
- After a move that creates Connections and integrations, the box also holds what the move left to you. It is only on
  the computer's own window that you can act on it:
  - **A value to type.** A Connection that was made without its secret, or an MCP server that lacks a variable, has a
    field for each value still empty, with the address or command the value will go to above it. A secret field hides what
    you type. Choose **Save**. The value goes into that entry, as when you save it on the Integrations page. It is
    never shown again, logged or kept. A field you leave empty is not sent. A refusal shows under the fields. An MCP
    server's secret values are saved together, so **Save** stays off until every secret field is filled (a line names
    those still empty). The fields of an MCP server can include a secret that its Connection also still lacks. A
    Connection that this makes, or that gets a further secret field from it, stays here after **Remove**.
  - **A sign-in.** A sign-in that does not move is listed. An MCP server's sign-in has a **Sign in** button.
  - **Allow.** An MCP server, a CLI or a program that the move left off shows its exact command and an **Allow** button.
    **Allow** turns it on for this team only. Just before it does, the window reads the list again: when the address or
    command is no longer the one you saw, it allows nothing and shows the new one. A program takes the two steps of
    **Always allow**, which shows what the approval covers.
  - **A CLI that was not found.** Its item reads "not found on this computer" and has a **Choose file…** button: pick the
    program's file, and the item then shows **Found at** with its path. That allows nothing yet: press **Allow** after it.
    The button is only in the Yawble window on the computer itself, and only for a CLI, not for an MCP server or a
    program. See [CLIs](connections-and-integrations.md#clis) for where Yawble looks.
  - **Not tested.** A mailbox that the move made or reused is listed until a **Test** of it works on this computer. The
    move itself opens no mailbox. The item has the name that the **Connections** tab shows and is marked **To check**,
    because the mailbox may well work. Press **Test** on it in **Settings > Integrations > Connections**. When the last
    test failed, the item gives the reason: correct the mailbox there and press **Test** again. While its password or
    another value is still missing, only the item that asks for that value is shown.
  - A viewer through the Cloud Link gets a field or **Allow** only where it may make the same change on the Integrations
    or Programs page. Otherwise the item is text with what to do.
  - What is **not** made by a move or **not carried** is in the move notes, not in this box. See
    [What a move brings](move-team.md#what-a-move-brings).
- One that is not on this computer is listed too, whatever its type. Its item says so and shows what the file says about
  it, its note included, but has no **Link** button. It has **Set up**, which links it when it is done (see
  [Set up](#set-up)). What you add in **Settings > Integrations** instead is offered by the item, and you link it here.
- A Connection has a row when a program of the team reads it and has none yet. While the box says that a Connection of that
  name does not work here, only that item is shown.
- From an older file, each Connection the team's programs read is listed, matched by its name. Its integrations are listed
  only for a copy whose original is here: each one the original is offered to and the copy is not is **Not linked** (a CLI,
  an MCP server, an API, a website or a mailbox). The fix is to offer it to the copy in **Settings > Integrations**:
  **CLIs**, **MCP servers**, **APIs** (also for websites), or for a mailbox turn it on for the copy in **Connections**.
- An item goes when it is done. A Connection that does not work goes once its secret is stored on this computer. A row to
  link goes when you link it here or by hand, or when the integration is on for every team; linking another row never
  removes it. With nothing left, there is no box.

### When the name is taken: the name step

Two teams on one computer cannot have the same name. Letter case does not count, so `Alpha` and `alpha` are the same
name. The same rule applies to two names that would give the same branch name.

When the team's name clashes with a team here:
- The import is blocked, and the dialog shows **New name for the imported team**.
- The field already holds a free suggestion, such as **Alpha (2)**.
- You can keep the suggestion or type another name. The app checks each name as you type and enables Import when the
  name is free.
- An empty name, or a name with `/`, is refused.

The team is imported under the new name from the start. Its members' branches use the new name too.

### "This team is already on this computer"

Every team has an identity that never changes, even when it is renamed or exported. The app knows a team by this
identity, not by its name.

If the team in the file is already on this computer (for example, you exported it from this computer and it is still
here), the import is blocked with **This team is already on this computer.** Choosing a new name does not change this,
because it is the same team.

Until you choose **Import as a copy**, the dialog shows no name or key field and lists no name or key problem: there is
nothing to settle, because the file cannot be imported as it is. Any other problem that blocks the import is still
listed. After **Import as a copy** the fields appear, filled in; **Don't import as a copy** hides them again.

The import never merges a file into a team that is already here.

### Import as a copy

When the team in the file is already here, the dialog offers **Import as a copy**. A copy is a new team made from the
file, next to the team that is here. The team that is here is not touched: its rows, files, repository, variables and
Connections are the same before and after, and deleting the copy leaves it whole.

**What the copy gets of its own**
- A new identity, so the two teams are never taken for one.
- A new **team key**. The dialog's *Team key* field holds a free suggestion, which you can keep or type over. A key is 2
  to 10 letters and digits starting with a letter, in any letter case, and it must not be the key of a team here or an
  old key of one. The check runs as you type: from the first change of the key, the old error is gone and **Checking
  the key…** stands under the field until the answer for the text now in it arrives. A key that is refused is explained
  in red directly under the field, in a normal import as well as in a copy. A copy always gets its own key, so the note
  that a taken key will be replaced is not shown for a copy.
- A new name (the same name rules as in the name step), its own folder under the app's data, its own copy of each
  repository with its branches renamed to the new name's branch part, and its own transcripts folder. A folder that
  already holds files is never written into.
- A new value for every text key the original holds here (a run's record), and everything that
  refers to one follows, so the copy's rows never point at the original's.
- Its own scripts: a script is never shared between teams, so each script of the copy gets a key that is free here
  (`sorter` becomes `sorter-2` when `sorter` is taken) and a folder of its own. Editing or deleting it never touches
  the original's. Deleting either team later leaves its scripts on the Scripts page as **Unassigned**. To remove them,
  tick the box to delete them too when you delete the team, or open each one on the Scripts page and choose **Delete**
  in its **⋯** menu. Scripts with the same name show their key there, so you can tell the copy's from the original's.
- Its own backlog items. A goal the copy's deliverables belong to is linked to the goal of the same name that is
  already here, in any letter case, and is not changed; a goal that is missing is made.

**What starts paused.** The copy is paused until you resume it: its triggers start nothing and no member runs. Whatever
state the original was in, the copy lands paused and not pausing.

**What is dropped.** The copy does not share the original's links with the organization, email and integrations. Link its
Connections and integrations in [Connect this team](#connect-this-team) as you import it, or later in
[Ready on this computer](#ready-on-this-computer). A program can keep its Connection (see
[Programs that read a Connection](#programs-that-read-a-connection)). A copy leaves a Connection or sign-in already on
this computer as it is: a value the file carries for a Connection that exists here does not replace the one here, and the
import says it kept it. Connections and sign-ins the import kept are not listed as secrets under
[Ready on this computer](#ready-on-this-computer). The team's own variables are restored as for any import.

A copy does not turn off the checks of the name step: the same name as a team here is still refused, with a suggestion
such as **Alpha (2)**.

### Files the import refuses

The import is blocked, with the reason, when:
- the file is missing;
- the file is not a Yawble team file;
- the file is damaged, because a part is missing or does not match its hash;
- the file was made by a newer Yawble ("This file was made by a newer Yawble. Update Yawble on this computer first.");
- a script's file in it does not match its hash.

A file from an older Yawble is brought up to date during the import.

## Cancel leaves nothing behind

- **Cancel** in the Import team dialog closes it. Choosing and previewing a file change nothing, so there is nothing to
  undo.
- An import adds the team in one step at the end. If it fails part-way, there is no new team, no new row in the
  database, no new team folder and no new script folder. The indicator's entry shows the reason and you can try again.
- **Cancel** on a running task in the indicator stops it the same way (see [The background run](#the-background-run)).
- An export that fails or does not finish pausing leaves no file under the name you chose (see
  [If an export fails](#if-an-export-fails)).
