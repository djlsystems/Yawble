# Features

The reference to what Yawble does, screen by screen. Yawble is a desktop app that runs teams of AI coding agents, using
the agent CLIs you already installed. It is agent-agnostic: each member picks its own CLI and model, and different
agents work side by side in one team. Each agent run is isolated in its own sandbox (Microsoft's MXC sandbox).

This page is long and meant to be searched, not read from top to bottom. Contents:

- [Teams and members](#teams-and-members): teams, keys, roles, hiring, the team page, stalled and expiring deliverables, lessons
- [Agent CLIs](#agent-clis): the agent CLIs, models and sign-in
- [Sandbox and policy](#sandbox-and-policy): what a run may reach; network, tool, folder and program requests; limits
- [Concierge](#concierge): the chat that acts for you
- [Goals](#goals)
- [Board, Backlog and Documents](#board-backlog-and-documents), [Monitor](#monitor) and [Logs](#logs)
- [Repositories and git](#repositories-and-git)
- [Integrations](#integrations), [Triggers](#triggers), [Scripts](#scripts) and [Companion](#companion)
- [Updates](#updates), [Backups and doctor](#backups-and-doctor), [Guardrail check](#guardrail-check) and [Cloud org dashboard](#cloud-org-dashboard) (with the [Kill Switch](#kill-switch))
- [Settings](#settings) and [Limits](#limits)

How the pieces relate: a **backlog item** is work you want done, kept until you dispatch it. A **deliverable** is one
piece of work given to a team's Manager: you tell the Manager, or you dispatch a backlog item (which starts a
deliverable), and it stays open until it is completed, closed or expired. The Manager splits a deliverable into
**cards**: a card is the Kanban board's view of what one member is doing for it, one per member per piece of work. A
**goal** groups deliverables under a name of your own.

The sidebar has **Concierge**, **Teams**, **Goals**, **Deliverables**, **Backlog**, **Kanban board**, **Scripts**, **Documents**, **Monitor** and **Logs**, and the run-slots line at its bottom. **Settings** is the gear button at the top right, just right of the theme switch (on a phone, at the right of the top bar); **File > Settings** and Ctrl+, open it too.

While something waits for you (a member's question, an approval, a program to run on this computer, or a network, tool or folder request), a **bell** with the count shows in the title bar, between the theme switch and the Settings gear. Click it for the list, headed "Notifications (n)": one list, newest first, with each thing that waits and each piece of finished work, each with its team. Choosing one opens that team's page. The n counts every listed item, asks and finished work, and is the bell's number. The bell is purple only while at least one ask waits; when only finished work is listed it shows quiet, with no purple and no pulse; when nothing is listed it is gone. The same bell with the team's own count marks the team on its row in the sidebar and on its tile in the Teams list; those marks count the asks, and with finished work only they are quiet and say "1 notification". A finished export or import is not something that waits: it is a notice that needs no answer, never in the tray or the Yawble needs you notification, and makes no sound. The x and Clear all remove it for good, also from the Teams page; clicking it opens the Teams page and removes it from the bell only, so its row there keeps Open folder and the full error.

The window has light and dark themes: the sun or moon button right of the Cloud Link icon in the title bar switches them (also **View > Theme** and **Toggle theme**); until you choose, the theme follows the OS, and **Theme: Use system setting** follows it again. The Monitor is always dark.

## Teams and members

- A team has one **Manager** and any number of **members**. You tell the Manager what you want. It splits the work,
  tells members, and declares the deliverable complete.
- **New team** asks for a team name, its **Repositories** and its agents, each with a role and a CLI. The Repositories
  list takes addresses (your GitHub repositories, from your own gh, and addresses your teams already use are suggested)
  and folders (**Choose folder…**); the first is the team's main repository, the others are added beside it. A team
  that does not work on code ticks **No repository** and the app makes an empty one. **Create team** checks every
  repository first (an address with git ls-remote, a folder must be a repository or empty) and shows each refusal on
  its row: nothing is made until all pass. It starts from the defaults in
  **Settings > Teams**: the default Manager and the default members ticked **On new teams**; the others are offered as
  one-click **+ name** buttons. The same defaults make the team when the Concierge or the companion creates one, or a
  backlog item is dispatched to a new team, unless the caller names its own Manager, agent or members.
- Every team has a uid (a UUIDv7 made when the team is made, never changed) and a short **key** such as `ENG`: 2 to 10
  letters A-Z and digits, starting with a letter, compared ignoring case and kept upper case; never B and a number
  (a backlog label) and never TEAM, CARD, RUN or NEW. New team suggests one from the name (the initials of 2 or more
  words, or the first 3 letters of one word, with a number added when another team has it) and it can be edited
  there before **Create team**; a team made without one (the Concierge, a dispatch to a new team) gets the
  suggestion. **Settings > Teams > Team keys** changes a team's key; the rule's reason shows under the field. A key
  another team has, now or as an old key, is refused. The old key stays reserved for the team and is listed as an old
  key; the team's own old key can be taken back. A key change renumbers nothing and renames no folder. On a computer
  not linked to an organization a key is checked on this computer only. Linked, the organization holds each team's key,
  old keys and branch part. A key change drops an old key (or the key it replaces) that the organization holds for
  another team: it is not claimed, not kept as an old key, its clash is cleared and the log says "<KEY> is not kept as
  an old key: another team in the organization has it"; only the new key being taken is refused (key_taken). A rename
  keeps the branch part. An old key held on another computer is released there (Settings > Team > Old keys >
  Release), then the clash window's check again (`teams.keyClashes.recheck`) clears it here; offline, the clashes stay
  as they are. After the update that added keys, a one-time
  line lists the keys given to the teams already there, with **Change keys** (Settings > Teams) and **Dismiss**.
- A team's folder in the app's data (its members' working copies and homes, its documents) has a stored name. A team
  made before the name was stored keeps the folder it has, named after the team. A new team's folder is named after its
  key (`ENG`, or `ENG2` when a team or a folder on disk already has that name) and holds `team.json` with the team's uid.
- **Settings > Team > Rename** opens a dialog for the team's new name: not empty, no `/`, and no other team's name in
  any letter case; the reason for a refusal shows in the dialog. The name changes everywhere it is shown (the sidebar,
  the Teams page, the board, the backlog, the Concierge and the agents' tools). The team's key, its folder on this
  computer and its branches stay as they are, and its work waiting to start stays waiting. A team cannot be renamed
  while one of its members runs, has a terminal session or is being reset, or one of its host tasks runs: the dialog
  says which.
- A member's name is usually a job and a first name, for example "Developer Priya". Its id names its folder and branch.
- How members get their names:
  - A Manager hires with the job word alone ("Developer"). The app picks a random first name from the member-name
    list (Settings > Teams) that no member of any team has, archived teams included; Managers do not count.
  - When no free name is found (the list is empty, or 10 random tries all hit used names), the hire is refused and
    the Manager hires again with a full name: a first name common in the list's country, unused on any team. A full
    name whose first name a member already has is refused the same way.
  - On a new team, a New team row or default member whose name is a job word alone gets a free first name from the list.
    A job word is the name of a role (Settings > Teams > Roles), or Developer, Tester or Reviewer, in any letter case.
    When no name is free, the member is named "Reviewer", then "Reviewer 2": the team is always made. A row with a role
    and no name is named for the role in the same way.
  - Any other name on a new team, one word ("challengerx") or more, is used as typed and checked only against that team's
    own names, the Manager's included. A name that is repeated or cannot be used is refused before anything is made, and
    New team shows the reason at that member's row.
  - A name typed in Add member is used as typed and checked only against its own team.
- The member-name list (Settings > Teams) holds one first name per line. Save drops blank lines, surrounding spaces and
  repeats (ignoring case); a line must be one word of the letters A-Z, 2 to 20 characters, a hyphen inside allowed, and
  other lines are listed and not saved. Under it, how many names a member already uses. **Generate** asks the
  Concierge's default agent once, with no Yawble tools and in a folder deleted afterwards, for 100 popular first names
  of the chosen **Country** (default United States). Its names replace the text, unsaved until **Save**. The country is
  saved with the list.
- **Roles** (Settings > Teams > Roles) is the role catalog. A role has a name (one word, which is also the name word a
  member of it gets), a short job description (the member's standing instructions), a suggested agent and a suggested
  model. It starts with Developer, Tester, Reviewer, Researcher, Architect and Writer. You add, edit and remove roles:
  **+ Add a role** and a role's **Edit** open the role in a dialog (**Add a role**, or **Edit role** and its name), whose
  Save keeps it and closes the dialog, and a refused save keeps the dialog open with the reason;
  renaming one renames it in every hire list and on every member hired as it. Removing a role that a team's hire list
  (or the default hire list) uses is refused, and the message names those teams.
- A team's **hire list** (Team settings > Hiring, and "Who the Manager may hire" on New team) says who its Manager may
  hire: rows of a role, an agent (built-in or custom) and a model (the agent's default, or a picked one). A new team
  starts from the default hire list in Settings > Teams. The list is a hard limit:
  - The Manager's `hire` names a role from the list; the name is optional (the role word, with a first name added). The
    member runs with the row's agent and model and gets the role's job. A role not on the list, or a different CLI or
    job, is refused with the reason; the refusal for a role names the roles on the list.
  - The Manager's `hiring` tool lists the rows (role, description, agent, model) and whether each agent can run on this
    computer now.
  - A row of an imported or moved team can name a role that is not on this computer. `hiring` says so on that row, and
    a hire from it takes the job the Manager gives, with the row's agent and model; with no job it is refused, and the
    reason says to give one or to have you add the role under Settings > Teams > Roles. Once the role is added, the row
    is like any other. See [The computer's roles](export-import-team.md#what-the-file-does-not-hold).
  - An empty hire list means any agent and free job text, as for teams made before hire lists.
  - A row may set how many of its role to hire (in the hire list editor, per row: **none**, **count** or **ratio**):
    - **Count** (1 to 40): hire this many of the role.
    - **Ratio**: one of this role for every N (1 to 10) busy members of another role on the same list, for example one
      Tester per 3 Developers.
    - Count and ratio are exclusive, a ratio needs both its role and its number, and its role must be another row of the
      list; anything else is refused when the list is saved, with the reason.
    - The `hiring` tool shows the setting on the row as "count: 2" or "1 per 3 Developer", and nothing when unset.
  - A row with no setting has no count: the Manager hires as many members of the role as it has independent cards
    for, within the computer's run slots, and counts testers for the verify cards those make (one tester for every 2-3
    developers busy at once, at least one whenever a verify card is planned; the same for a reviewer).
  - The member's tile shows its role, and the agent change log records the role with the hire.
- On **New team**, each member row has a role picker beside its agent and model. Choosing a role fills in the role's
  agent and model, and both stay editable, and the member gets the role's job.
- **Member settings** has General (CLI, model, credential, instructions) and Policy (see
  [Sandbox and policy](#sandbox-and-policy)).
- Team **Settings** has the tabs General, Hiring, Pause and archive, Repositories, Environment, Network, Folders,
  Integrations, Reset and Delete:
  - **Pause** starts no new runs; a running one finishes; queued work and triggers wait. **Resume** queues it again,
    oldest first.
  - **Archive** keeps a quiet team whole and paused. **Unarchive** brings it back paused.
  - **Export** on a team's tile or row writes the team to a `.yawble-team` file, and **Import team** on the Teams page
    adds a team from one, paused ([Export team and Import team](export-import-team.md)).
  - **Move team** in the cloud web (the Move button on a team's row in the Overview) moves a team to another of your computers through Yawble Cloud,
    on Trial, Pro and Enterprise, when both computers have Team moves on; the old team is archived only after the new
    one is active, and a cancel or failure puts everything back. When both computers have confirmed the words of Team moves,
    the move also makes the team's Connections, integrations and allowed actions on the new computer, with the team's
    scripts working under their old names. Secrets go only when an Org Admin ticks Include secrets. For 14 days you can
    remove what the move made ([Move team](move-team.md)). The two computers check the package themselves:
    - At the first move between two computers, both Yawble windows show one code. Compare it and choose **Same** in both;
      with secrets, **Same** on the old computer also sends them. Later moves show no code, unless a key changed or a
      computer no longer remembers the other.
    - A later move with secrets asks once on the old computer, before anything is paused: **Send the secrets** or
      **Don't send**.
    - After the move the team's page on the new computer says **Package checked**, and the Teams list on the old one
      says "Moved to" with the computer's name and "Package checked". If the old computer got no receipt, it shows a package
      code and says when to compare it. A package that does not pass its check is not unpacked, and the team stays on the
      old computer.
    - A move without a check (one computer has an older Yawble, or you chose "Move without the check") works with codes:
      a key code on both computers when secrets go, and a package code to compare afterwards. A new computer that has
      compared a code before asks first: **Take it without the check** or **Stop the move**.
    - The Cloud Link window shows this computer's ID and **Computers you compared codes with**, each with **Forget**; after
      that the next move between the two asks you to compare a code again.

    When the Yawble site restarts, is busy or cannot be reached, a move waits and tries again, and stops only after
    30 minutes without a success; time the computer spends asleep does not count.
  - **Delete** removes a quiet team's members, queue, triggers, skills and Board cards. A repository folder you
    picked is never touched. Here and with **Delete** on a team's tile, the question names the scripts only this team
    uses. They stay on the Scripts page as **Unassigned**, unless you tick the box to delete them too (it starts
    unticked). A script another team also uses is not offered and stays. A script that could not be deleted is named
    afterwards, with the reason. **Delete** on several teams selected in Details has no such box: every script stays.
  - **Reset** clears, per member, waiting instructions, the home folder (the CLI's own history), the clone, and the
    team's documents, as you choose.
  - **Repositories** shows each repository's detected provider, with a provider override and an optional link pattern
    (see [Repositories and git](#repositories-and-git)), and for the main and each writable repository whether the app
    opens pull requests after a finished deliverable.
  - **Environment** holds team environment variables; the next runs get them. Every agent on the team can read
    them, so use test accounts and local addresses, never a production key. The values are stored encrypted; the key
    is in this computer's credential store, not in the database. If the app's data is moved or restored to another
    computer, the names are still listed and each value reads **enter this value again**: type the values again and
    save. Until then the team's runs do not get those variables.
  - On a phone it is laid out like the app's Settings on a phone: a list of its sections (one full-width row each, with a
    chevron); a tap opens that section alone under a Back and its title, and Back returns to the list.
- **Deliverables** lists each piece of work with **Nudge** (tell the Manager to pick it up) and **Stop runs**. Every open
  deliverable is listed however old, with the newest completed, closed and expired ones; the cloud dashboard, the Concierge and the
  companion list them the same way (the Concierge also takes a time range, and says how many ended ones it leaves out). Ask the Concierge to close the open ones whose work is done: it checks each one
  and closes only those with nothing left, saying why (on this computer: the remote view's Concierge cannot close
  deliverables).
- Each team's tile on **Teams** lists its 50 newest deliverables and every open one, last updated first, scrolling inside
  the tile; a row opens that deliverable. A row's mark and word are its Deliverables page status (Needs you, Running,
  Waiting, Idle, Stopped, Completed, Closed, Expired); each has its own mark and colour. A deliverable whose core sends no
  status (an older core) says **Unknown**.
- On the team page each member is one framed pane:
  - A title bar: face, name, a role chip and an agent chip, its state and how many instructions wait behind its run,
    and at the right a **☰** menu with every action: Open interactive CLI, Code (when the member has a clone), Settings, Logs,
    Stop and Remove.
  - The agent chip reads agent/model, e.g. `claude/claude-opus-5-5`: the model set on the member, else the agent's
    default model, else the model your own CLI settings name (see Agent CLIs, Models), else (the CLI picks its own)
    the model the member's last run used most, as the provider reported
    it; before a first run it reads `claude/default`. Its tooltip says which of these it is.
  - A row of tabs, **Report | Activity | Terminal**, with the run's details beside them (how its last run ended, its
    queue position, policy problems).
  - One view, the chosen tab's. **Report**: what the member last said, formatted. **Activity**: the Monitor's lines
    for that member (what it was told, its progress, runs and changed files, newest first); a line opens in a dialog
    with its whole text, where **‹ Newer** and **Older ›** (or the left and right arrow keys) step through the member's
    lines. **Terminal**: its runs.
  - The terminal in a pane is never interactive: it is just the screen, always formatted, with no bar of its own and
    no input; an interactive session shows there read-only. **Open interactive CLI** opens the agent's own terminal
    window, where the session starts and takes input. The remote view has no Open interactive CLI.
  - The tab is remembered per member; the Report is the default. Only a terminal that is shown polls; several members'
    terminals can show at once. The Monitor, the palette and the remote view can open a member's terminal: the team
    page shows that pane's Terminal and scrolls it into view.
  - The members are equal tiles in a grid that wraps, like the Teams list: two per row at a 1280 px window by default.
    The gaps right of and below the tiles are width and height handles (drag, or the arrow keys on a focused handle;
    double-click for the default) that resize every tile at once. The size is the team page's own, kept by this
    computer or browser (each remote viewer keeps theirs). The pane fills its tile and its view scrolls inside it.
    Tiles stay in the order given; a sort does not reorder them.
  - Above the tiles or the table, a header puts **New member** and a **Tiles / Details** switch on the right. **New member**
    opens the **New member** dialog: **Job and first name**, the **CLI**, and **Add** (or **Cancel**, Escape or the dialog's
    close). Add is offered once a name is typed; a refused add keeps the dialog open and shows why in it. There is no
    New member tile. The view and the table's sort are remembered on this computer, one setting for every team.
    A read-only (Workgroup Visitor) viewer cannot add.
  - **Details** is a table, one row per member the page shows, the Manager and script members included. The columns are
    the member name, the role (the hire role when the tile shows one, otherwise the role), the last report line, the
    agent / model (the same text and tooltip as the tile's agent chip), the status (the same words and colours as the
    tiles), the last activity (the newest Monitor line for that member, relative, the exact time on hover, an em dash
    when there is none), and the tile's actions. A header click sorts ascending and the next click reverses; Actions
    does not sort. No sort leaves the order given. Shift-click selects a range.
  - Multi-select is Details only: a checkbox per row, a select-all, and a toolbar once rows are selected. Its action is
    **Change agent / model**, a dialog: pick the agent, then a model from that agent's list. Apply updates each member
    that can change. A member who is running, or whose card has an interactive terminal, is skipped and named. A CLI
    that is not installed or not ready shows why and that member is left unchanged while the others change. A CLI the
    member's guardrails would refuse is listed with the reason and two actions, **Remove the conflicting grants** and
    **Cancel**; Cancel leaves those members unchanged, and Remove applies the CLI for them. Going back to Tiles drops
    the selection. The selection clears after the change.
  - On a phone the tiles are one per row, full width, each as tall as its content, with no handles. The table scrolls
    sideways in its own wrapper. The header's New member button and the Tiles / Details switch are 44 px targets.
    A pane is stacked the same way, the view at its own height. The Terminal tab opens the terminal full
    screen with one header row; its **⋯** holds the state line and Stop, and **✕** goes back to the Report. The
    transcript gets at least 60% of the screen's height. Every target is at least 44 px.
- Members ask you through the team page. **Approve** answers once; **Always approve for this team…** remembers it.
- One global run limit (default 8) covers every team. Runs and interactive sessions wait in one first-come,
  first-served queue.
- **Bottleneck line.** When the members who close cards (job word Tester or Reviewer) fall behind, one line says so:
  "TesterWren has 4 cards queued; 5 developers idle: hire a tester?" ("1 developer idle" for one; "hire a reviewer?"
  when the member is a Reviewer).
  - It shows when a tester or reviewer has 2 or more instructions queued, at least one developer is idle, and no other
    tester or reviewer is idle (two testers sharing the queue with one idle: no line). A team with no tester or reviewer
    never gets it. It names the one with the most queued (a tie: by name).
  - It is in the Manager's `status` (beside the run-slot line), as a banner on the team page, and in the Manager's
    wake, only when present. The Manager then hires another tester (within the hire list and the run slots) or gives
    an idle developer work that needs no verify; a developer never verifies its own card.
- After a model usage limit, the Manager is told to pick the work up again once the limit resets, up to 6 times per
  deliverable.
- When a run ends with its deliverable still open and nothing else working on it, the Manager gets one reminder.
- **Stalled deliverables.** At every run end, and once a minute, the app looks for an open deliverable at a dead end: no
  member of its team running or queued, no ask, host task approval, host task run or script run of the team pending, no
  question or blocked report waiting on the person, no wake (wake_me) or automatic resume due within the grace period,
  the team not paused, and a run slot free. One that stays so for the grace period (5 minutes by default, kept on this
  computer, 1 to 240) gets a nudge for its Manager in its thread: "Deliverable N has nothing in motion: ...". At most 4
  nudges per deliverable in 2 hours. After that, or when the Manager's run after a nudge leaves the same dead end, it is
  raised to the person once: a "Team X: deliverable N stalled" entry in Needs you (and its notification) that stays until
  something moves in the deliverable. A deliverable a trigger started is left to the trigger's wake choice. Every nudge and
  raise is written to the app log with the conditions seen. A wake whose delivery fails is tried once more, then given up.
  A member whose read position is past the end of the message log (a team import could leave it so) cannot receive
  anything, a nudge included. Its team's stalled deliverables are not nudged: after the grace period each is raised to the
  person once, and the Needs you entry and the log say "<member> cannot receive messages because its read position is past
  the end of the message log, and restarting Yawble corrects it". At start the app puts such a position back to the end of
  the log, with a log line for each member, and delivers what it passed over since the import, in deliverables that have
  not ended. Imported history is never delivered, and nothing is when the app has no record of the import. Of the automatic
  nudges passed over, at most the newest one in a deliverable is delivered, and none where an instruction is.
  **A Manager blocked on the person.** A Manager's own blocked report that names no request reaches Needs you after 15
  minutes with nothing of that deliverable in motion: only its own runs, queued or pending instructions and cards In
  Progress count (a card waiting in Needs You, such as the Manager's own blocked card, does not), never what the rest of
  the team does. Once listed it stays, and Reply works, until the person answers, the
  deliverable moves again or ends, or the card the report was made on is moved to Done; the bell, the Board's lane,
  system_status, the window's Reply and blocked_reply all read that one rule. A reply given while the Manager is busy is
  queued for that deliverable. A Manager's `blocked` through the tool must carry `sentence`: one line of at most 160
  characters (trimmed; missing, blank, longer or with a line break is refused, never cut) saying what the person must
  do; a member may leave it out, and one it gives follows the same rules. The Manager may add `closes`, up to 10 open
  deliverables of its own team (the run's own included; repeats are dropped; a member's `closes` is refused). Both are
  kept in the report. When `closes` was given and every deliverable in it has ended, the ask ends for the bell, the
  lane, system_status and Reply alike, also when it was already listed. The `app.needsYou` and `app.overview` blocked
  entry carries `sentence` (text, or null for an older report) and `closes` (`[{deliverable, title}]`, the still open
  ones, `[]` when none) next to `ask`, which keeps the full text.
  **What a deliverable will need from the person.** The Manager says it early with `person_needs` (Manager only, for its
  run's deliverable): `action` `set` (the default) stores the whole list, `show` reads it. A list holds at most 20
  lines of `key` (at most 40 characters, unique), `kind` (`program`, `cloud`, `host`, `folder`, `tool`, `sign-in`,
  `merge`, `decision`, `other`), `what` (one line, at most 160), `when` (at most 80), `cards` (at most 20 cards of the
  deliverable), `request` (`host:`, `network:`, `tool:`, `folder:` or `ask:` and its number, of this team and this
  deliverable or of no deliverable) and `done`. A list that breaks a limit is refused and nothing is stored. A line
  is **never an approval**: nothing runs because of one, and releases, deploys, deleting and spending money still ask
  each time. A line's state comes from its request: `waiting`, `allowed`, `declined` (also a closed or gone request),
  otherwise `done` or `expected`. Waiting requests, open questions and blocked reports no line names are added by the
  app. `board` `plan` says to write the list while the deliverable has none. Team export and move do not carry lists;
  removing a team removes them.
  `needs.outlook` (`{teamId?}`, read only) answers the open deliverables of one team or of all: `{at, waiting,
  expected, unlisted, teams: [{teamId, team, deliverables: [{deliverable, title, item, listed, updatedAt, lines}],
  other}]}`, a line being `{key, kind, what, when, state, ask: {kind, id}|null, since, cards: [{card, title}]}`.
  `other` holds the team's waiting asks of no open deliverable. A waiting line is answered only by the method that
  answers its request.
  In the bell, a deliverable **with** a list has one `approval-list` entry in `app.overview` instead of one per ask:
  `{kind, id, fingerprint, title, team, teamId, at, deliverable, waiting, expected, asks: [{kind, id, title, at}]}`.
  It counts as 1 in `needsYou`, so it rings when the count goes from nothing waiting to something waiting. Dismissed, it
  comes back when a new request joins, not when a line is reworded or an ask is answered. With only expected lines it is
  a quiet notification, not counted; with neither it is not there. The Concierge's `needs_you` names each request under
  it. A deliverable **without** a list keeps one entry per ask.
  **What the person sees.** A blocked entry in the Board's **Needs You** lane reads as one plain sentence first (without one:
  "<member> needs an answer from you"), with the team, the deliverable, its title on one line and the age small under it; the
  heading opens the deliverable. When the report lists deliverables to close, their titles show with **Close** and
  **Keep open**: Close closes each listed deliverable one after the other (that stops work still running in it), goes on
  after one that fails and names it with the reason, and counts one that already ended as closed; Keep open tells the
  Manager in one sentence which deliverables to leave open. Neither sends a free reply, which stays possible in every
  case, and what is being typed survives the list loading again. The full ask (formatted as Markdown, with no raw HTML
  let through), its links and its file are behind **Show more**. The bell shows the sentence whole (up to 160 characters;
  without a sentence the deliverable's title and the first line of the ask, cut at 120), also in the notification, and
  choosing it opens that card in the lane; it has no buttons of its own. The team page only shows **Waiting on you**.
  **Before you leave.** A button on the Teams page (every team) and on a team's page (that team) lists what waits for you
  now, what will probably stop before morning with its rough time and the cards it holds, and the deliverables whose
  Manager gave no list, so what they will need is not known. With none of these it says "Nothing waits for you". Each
  waiting line is answered there, one at a time, with the same full text as elsewhere; there is no button that allows
  everything. An expected line has no buttons and says "Not asked yet. This is not an approval." Things under the bell
  that are in no list are counted, with a button that opens the bell. While an answer is being sent the dialog stays
  open. An open deliverable shows the same list for itself under **Needs from you**.
  In the bell, a deliverable with a list has one entry: **Answers needed** while something waits, and a quiet **Later**
  when something is only expected. Choosing it opens that deliverable. It sounds and notifies when it goes from nothing
  waiting to something waiting, not again for each further request.
  A deliverable's view and its timeline say how long it waited for you, for example "Waited for you: 13 h 0 m (work
  stood still 12 h 40 m)"; when the work never stood still they say so. A read-only viewer sees the lines without
  buttons.
  **Dismissing a bell alert.** Every alert under the bell carries an `id` and a `fingerprint` (`app.overview` alerts).
  `alerts.dismiss {kind, id, fingerprint}` keeps a dismissal on this computer, and an alert with the same kind, id and
  fingerprint is hidden and not counted in Needs you (the team's "waiting on you" flag goes too). It approves, denies and
  answers nothing, and the stall, ask or conflict stays as it was. When the fingerprint changes (a new stall, a new
  request, another failing line) the alert shows again. The kinds are question (closed as obsolete instead), stalled, sync,
  kernelMemoryWarn, kernelMemoryHold, approval, program, host, tool, folder, action, release and card. A finished export
  or import (kind `package`) is a notification, not an ask, so it works differently: its `id` is the operation's own and
  its `fingerprint` the time it ended, every alert row carries `info` (true for these) and `outcome` ("done" or "failed"),
  and `app.overview` counts them apart in `notifications`, never in `needsYou` and never as `newest` (the tray and the OS
  notification). The x, Clear all and the Concierge's alert_dismiss (`opened` false or left out) take the finished
  operation off for good, so it goes from the Teams page too and nothing is kept; a second call for one already gone is
  fine and a running one is refused. Clicking the item sends `opened: true`: the bell item is gone for good, and the
  Teams page row stays, with Open folder and the full error, until its own dismiss. The Teams page's dismiss also takes
  the item off the bell, and a later import of the same team shows as a new item. `alerts.dismissed`
  lists what is kept.
  While a nudged deliverable stays at the dead end (nothing moved since the nudge), or its raise stands, the deliverable
  (its row in the Deliverables list and its pane) and its team (tile and Details row) say "stalled since HH:MM, nudged
  automatically" in local time (", raised to you" once raised); the Concierge's team_list, team_status and
  team_deliverables say "stalled" with the time in UTC. Within the grace period, before a nudge, nothing says stalled.
- **Deliverable expiry.** An open deliverable with no activity for the team's **deliverableExpiryDays** (Team settings, 1 to 365,
  default 3; settable from the cloud like the other team settings) is closed by the app as **expired**, distinct from
  closed by a person and from completed. Activity is any message in it (an instruction, a run's report, a hand-back, a
  status change, an answer) and the person's **Extend**.
  - A deliverable never expires while a run works it or waits in the queue for it, while a wake (wake_me) or an automatic
    resume after a usage limit is due in it.
  - A deliverable waiting on the person's answer to a question is warned first: after N-1 days of quiet the Concierge
    posts one **Update** and Needs you shows "#<id> will expire tomorrow; it waits on your answer to question <n>" on
    that question. It expires at N days, and never sooner than a day after its warning (an app that was closed at
    warning time warns first).
  - **Extend** (the deliverable list, or the Concierge's deliverable_extend) starts an open deliverable's idle clock again.
  - An open deliverable's list row shows when it will expire (expiresAt; none while something works it) and the question it
    waits on the person's answer to (question; null when none). An expired one
    reads **expired** in the Deliverables dialog, on the Teams tiles, in the Concierge's team_deliverables and on the cloud
    dashboard. Its recorded end (endedAt) is its last real activity, not the expiry; expiredAt is when the app expired it.
  - New activity reopens an expired deliverable, as it reopens a completed or closed one.
  - Closing a deliverable in any way (completed, closed by a person, expired) ends every card of it not ended yet, with
    the time and how it ended (completed, closed or expired); an expired deliverable's cards end at its last activity.
    Closed and expired move every card to Done, a waiting one too; completed leaves a card waiting on a person where
    it is. Telling the card's member something in the deliverable makes the card live again.
- **Skills** (Settings > Skills) are instructions agents load through the app, offered to chosen roles and teams.
- **How a team learns**. Agents keep no memory between runs, so a team keeps its lessons in one place: its
  **team_retros** skill, a team-scoped skill (offered to every role) with a short list of lessons, each
  "- <lesson> (<date>, deliverable <id>)", under a few headings (Building and testing, Git, Working with the person ...).
  - After a deliverable completes, the Manager looks back on it (a retrospective) and keeps at most a few lessons a later run
    should act on, merging them into team_retros with the Manager-only tool **team_retros_write** (the whole new text).
    Only an eventful deliverable gets one: a small, uneventful deliverable gets no retrospective, and a deliverable that was
    closed or expired instead of completed never does (nor does a retrospective's own deliverable).
    When the Manager declares the deliverable complete, it does the retrospective right then, in the same run: the
    answer to deliverable_complete says so, and the retrospective counts as done when that run reads the deliverable's
    digest and ends normally. Otherwise a separate retrospective follows, at most one per deliverable: when a member
    declared the deliverable (scheduled work), or when the Manager's run failed, was stopped or cut off, or ended
    without reading the digest.
    A separate retrospective runs as its own deliverable, which the lists leave out: the team page, the Monitor, the cloud
    dashboard, and the Deliverables page with its counts. One opened by itself (a link to it) does show on the Deliverables
    page while it is open, marked "Retro of #N" with the deliverable it looks back on.
    The tool writes only its own team's team_retros, nothing else; it refuses a text over 8000 characters (saying its
    size), and refuses a write when the text changed since that run read it (the person edited it meanwhile), so the
    Manager reads it again and merges into the person's text: a person's edit is never reset.
  - **Lesson topics.** A lesson only some work needs (one tool, one part of the repository, releases) goes to a topic
    instead of being dropped: a team skill named `lessons-<topic>` (1 to 30 lower-case letters, digits and hyphens,
    such as `lessons-git`), written with the Manager-only tool **team_lessons_topic_write** (the whole new text, and a
    one-line "about" for a new topic). A topic is not in the prompt: every run of the team sees it in its list of
    skills ("Team lessons: <about>. Load it when your work touches this.") and loads it when its work touches it. A
    team keeps at most 16 topics of at most 12,000 characters each; an empty text removes a topic. Writes are refused
    when the topic changed since that run read it, and every write is a version, as for team_retros.
  - **Lessons review.** At most once a week, after the Manager writes lessons, it gets a review item: check every
    lesson (team_retros and its topics) against the repository as it is now, drop what is no longer true, merge, and
    move lessons to topics, changing nothing but the lessons. A team that keeps no lessons is never asked. The review
    is its own deliverable with the lowest priority, and its completion gets no retrospective.
  - Live at once, no approval: every run of that team, the Manager's and the members', gets the text in its prompt under
    "Lessons from this team's earlier work". No other team's runs get it; the Concierge reads it when it looks, and keeps its own (below).
  - **Settings > Skills**: team_retros is an ordinary team skill there: read it, edit it (your edit is kept by the next
    retro), see who last wrote it ("the retro of deliverable <id>" or you) and its versions, newest first. Every write, the
    Manager's or yours, is kept as a version (who, which deliverable, when; the last 100); **Restore** brings an older text back
    as a new version.
  - **Team settings > General** shows "Lessons: n, last updated <date> by the retro of deliverable <id>" (or "by you"), with
    a link that opens the skill in Settings > Skills; "Lessons: none yet" before the first.

The Concierge learns the same way, across every team. When a plan it carried out in a chat comes to its end and
something in it cost time (a program that failed or could not run, an approved action that failed), it gets one more
turn in that chat for a retrospective: it keeps at most three lessons, or none, and says in a sentence what it kept.
Its lessons are one text, the **concierge_retros** skill, under headings by where a lesson applies (all teams, a kind
of work such as deploys, one team). They may be up to 8,000 characters by default (3,000, 16,000 or 32,000 in
**Settings > Concierge > Lessons**); near the limit its retrospectives merge lessons and drop ones that no longer apply. Every turn of the Concierge gets that text in its prompt, so a lesson from one
team's deploy is there for another team's. **Settings > Concierge** says how many lessons there are and when they
were last written, and links to the text in **Settings > Skills**, where you edit it and restore an earlier version
exactly as you do a team's. The Concierge never overwrites an edit of yours it has not read. Tell it a lesson in a
chat ("keep this as a lesson: ...") and it keeps it at once. It can read a team's own lessons, and does not change
them. What the app could not do is not kept as a lesson: the Concierge says so in its answer, as something for the
backlog.

The Concierge also keeps **notes** across conversations: where work stands on each team, what it dispatched, and your
preferences. Every turn gets the whole notes in its prompt, up to their limit: 32,000 characters by default, and 16,000,
64,000 or 100,000 in **Settings > Concierge > Notes**, which also says how full they are. Each write replaces the whole
text, so the app refuses one that was not made from the notes as they are now (it reads them again and merges), and one
that drops much of them unless the Concierge says it is compacting them. Near the limit it compacts them: finished
work folded into a line each, run-by-run history dropped, every preference and open item kept. Every write is kept (the
newest 50): **Earlier versions** in Settings > Concierge shows each one, and **Restore** brings one back.

## Agent CLIs

- Yawble is agent-agnostic. Supported: **Claude Code**, **Grok Build (xAI)**, **Codex (OpenAI)**, **GitHub Copilot**
  and **Yawble Agent**, which the app can install for you. Each member's CLI and model are its own, so one team can mix
  them, and an agent can be changed later (Member settings, or the Concierge when asked).
- A setting may name an agent Yawble does not offer. Where that agent does not run, every run on it is refused, and
  its screen asks you to choose another agent.
- **Grok Build (xAI)** is the one Grok agent. It runs xAI's Grok CLI 1.0.x. **Grok 2.x is not supported yet.**
  - Install Grok with xAI's standard installer: `irm https://x.ai/cli/install.ps1 | iex` in PowerShell on Windows,
    `curl -fsSL https://x.ai/cli/install.sh | bash` elsewhere. **Install** on its card in Settings > Agents runs the same
    command.
  - When only Grok 2.x is installed, its card shows **Needs Grok 1.0.x** and how to install it, and a run does not start.
    The app tells the versions apart from `grok --version`.
  - It uses Grok models only (`grok-*`). A Grok account also lists other vendors' models; the gateway leaves them out of
    the model list and refuses a request for one.
  - It uses your xAI/Grok session in `~/.grok/auth.json`, held by Yawble: the gateway adds the session to each model
    request, and the app has your own grok renew it before it expires. The runs never see it. You sign in once, with
    `grok login` in your own terminal. A run never opens a sign-in: a run that finds no Grok sign-in says so instead.
- **Settings that already use Grok 2.x.** An earlier version had a second agent for it, **Grok (unified)**. It is no longer
  offered: not in an agent list, not as a card in Settings > Agents, and a Manager cannot newly hire on it, except
  from a team's hire list that already names it.
  - A setting that already names it is kept as it is, and so is an agent of your own based on it. Nothing is changed for
    you. The screen shows it by its name with "Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses
    Grok 1.0.x." and one button, **Switch to Grok Build (xAI)**.
  - This is so for a member, a role, a team's hire list, the default hire list and default members, the Concierge's
    default agent and a script's agent. An agent of your own based on it has the button on its card in Settings > Agents;
    the switch keeps its name and arguments, and is refused, naming the argument, when Grok Build (xAI) does not take one.
    When a member on it has folder grants that Grok Build (xAI) would refuse, you are asked first whether to remove them.
  - The switch changes the agent only when you click. The model stays when Grok Build (xAI) offers it; otherwise it becomes
    the agent's default. A read-only viewer sees the sentence without the button.
  - Until you switch, it goes on running where it ran before. Where it cannot run, the run does not start and says the same
    sentence.
- Yawble does not ship or update them. It detects your own install at every launch and runs it by absolute path. On
  Windows it looks on PATH, then in the vendor's install locations. On macOS and Linux it looks first where your own
  terminal does (your login shell's PATH), so an agent installed with nvm is found, with nvm's Node.js, when the app is
  started from the Dock. A copy that only your terminal finds is passed over when it does not run and another one is
  installed. The app asks your shell at most once a minute and waits up to 3 seconds; when it cannot read the PATH, it
  uses the last one it read, or else looks only on its own PATH and in the vendor's install locations.
- Each run gets the install folders read-only. The CLI's config and credential folders are blocked. Self-update is
  off in the sandbox.
- **Install** (on a CLI that is not found) and **Update** open a terminal that runs the maker's own install or update
  command: PowerShell install scripts for Claude Code and Grok, npm for Codex, winget for GitHub Copilot. You sign in
  to each CLI in that terminal, your own way, then press **Detect again**.
  Yawble Agent is the exception: the app installs and updates it itself, with no terminal, from Yawble Cloud's release
  list, each download checked against its SHA-256 ([agent-install.md](agent-install.md)).
- A member's **Credential** setting does not change the sign-in its runs use today. It lists these choices:
  - Claude Code: the app's switch, a Claude subscription, or an Anthropic API key.
  - Grok Build (xAI): the app's switch, your Grok login, or an xAI API key.

  Whichever you pick, runs use the sign-in that Claude Code or Grok itself has on this computer. No run uses an API key
  from this setting, and no screen in the app stores one.
- Your sign-in stays outside the sandbox. Credentials are kept in the OS credential store and used by the run's gateway
  outside the sandbox; no agent's run, headless or terminal, has your sign-in in its folder, its variables or its files.
- Each agent's card in Settings > Agents says where its sign-in is during its runs, and its Command line dialog says it
  for each run kind:
  - **sign-in held by Yawble**: Claude Code, Grok Build (xAI), GitHub Copilot and Codex, in headless runs and terminal
    sessions. The run has only its run token (Codex: a placeholder file with no secret in it); the gateway adds your
    sign-in to each model request.
  - Yawble Agent has no sign-in of its own: its model calls go through the gateway, which uses this computer's link to
    Yawble Cloud.
- A member may keep files in its own home, including an agent's config. When you change which agent a member runs,
  Yawble removes only the config files it wrote for the other agents. It does not remove chat history, sessions, or
  a file it did not write, and it never changes your own home. The agent you run is set up again, so the next
  Windows Claude Code run denies the Bash tool once more.
- Claude Code on macOS keeps its sign-in in the login Keychain item "Claude Code-credentials". The app's gateway reads
  it there with macOS's own `security` tool, the same tool Claude Code uses to keep the item, so macOS shows no
  Keychain prompt. The gateway keeps the token in memory and reads the item again only shortly before the token
  expires or when the model API refuses it. No sandbox gets the Keychain, and the app never changes the item.
  Settings > Agents shows Claude Code as signed in when that item exists.
- **Settings > Agents** lists detected CLIs (**Detect again**), each with whether you are signed in to it on this
  computer (or how to sign in), and custom agents. A custom agent copies a built-in
  with its own name, default model and command-line arguments. The list is sorted A to Z by each agent's name, whatever
  its letter case.
- **Yawble Agent's card in Settings > Agents.** Its model calls go to Yawble Cloud only; there is no own endpoint or key.
  - Its access comes from the Cloud Link: no separate sign-in, no code to approve. The card's **Yawble Cloud** line
    says where the access stands and why: not linked ("Connect this computer to Yawble Cloud to use yawble-agent",
    with **Open Settings → Cloud Link**), "Turned off for this computer" (the yawble-agent item in Settings → Cloud
    Link is off; with the same button), "Turned off by your organization", ended (with the site's sentence on why:
    detached, moved to another organization, organization suspended or deleted, the connecting person left),
    waiting for the access, ready (billed to the organization), or Yawble Cloud's refusal as it is.
  - **Install** (not installed) and **Update** (installed) open no terminal: the app downloads Yawble Agent from Yawble
    Cloud, checks it and puts it in place, showing **Installing…** or **Updating…** while it works. Then the card says
    the version installed, that it was updated, or that it is up to date, and the list is detected again. A refusal
    (a download that does not match its checksum, for one) shows as the core's own sentence.
  - Hiring a Yawble Agent member, or a Test or Terminal on it, while it has no access is refused with the sentence on
    why, shown as it is.
- **Models.** The model pickers list, in this order and each model once, with where each one comes from:
  - **the CLI**: the CLI's own list, where it gives one without a prompt or a sign-in. Grok: what the app's last
    `grok models` printed (the run that keeps your Grok sign-in fresh; it is never run just for the list) and the
    models cache grok keeps in its folder. Codex: the models cache Codex keeps in `~/.codex` (`models_cache.json`).
    GitHub Copilot: the `--model` choices of `copilot --help`, run with a throwaway home and a time limit.
    Claude Code gives no list.
  - **your settings**: the model your own CLI settings name: the top-level `model` in `~/.codex/config.toml` (or
    `$CODEX_HOME`), `model` or `default_model` in `~/.grok/config.toml`, `model` in `~/.copilot/settings.json` or
    `config.json`, and in `~/.claude/settings.json`.
  - **your runs**: the models this CLI's runs used over the last 90 days, as the providers reported them.
  - **built-in**: Yawble's public model list, read from Yawble Cloud about every 6 hours, so a new model appears without
    a new version of the app; offline, or for an agent it does not name, the list the app carries.
  The app only reads these files; it never writes them. A source that fails or times out adds nothing and the others
  stand. A CLI's list is kept for a few minutes, or until the public list changes; a picker on a screen left open asks
  for a newer one when you open it. You can still type any other model name.
- A member with no model of its own and an agent with no default model run with the model your CLI settings name
  ("Your Codex settings (gpt-6.1-sol)"), passed on the command line, since a member's own CLI folder has no such
  setting. With none there either, the CLI picks its own default. The agent change log notes when the model in effect
  comes from your settings.
- A model the agent no longer offers (a retired name such as `grok-4-fast`, in any letter case, or, where the CLI
  gives its own list, a name that list no longer holds) shows as "<name> (no longer offered)" in Member settings and
  Settings > Agents and cannot be picked again. A run whose member or agent names one uses the next model in the order
  above, normally the agent's default, and says so ("The model grok-4-fast is no longer offered by Grok Build (xAI); this run uses
  the agent's default (grok-4.7)."). **Refresh list** judges the stored name again.
- Claude Code runs stream their steps (`--output-format stream-json`): the text as it is written and
  each tool step once it is done, so the Monitor and the member's terminal follow the run as it goes.
- A team run whose agent never listed or called Yawble's tools fails, on every CLI, whatever the agent said: it could
  not report, hand back or ask. The run's reason says the agent did not load Yawble's tools (its MCP server was not
  started or was blocked). A GitHub Copilot run first checks its held sign-in with GitHub; an expired sign-in fails
  the run before it starts.
- **Terminal** opens an agent's own interface in the window. **Test** runs it with a diagnostic prompt that checks
  its version, folders and access.

## Sandbox and policy

- Every agent run, Concierge turn and guardrail check runs in its own sandbox.
- Each run has its own gateway on this computer. It is the run's only network path, and it adds the real credential
  to model requests outside the sandbox. The sandbox holds no model credential.
- The run gets a random run token. It works only for that run and stops when the run ends.
- A prompt too long for a command line (past about 30,500 characters quoted) is written to `.yawble/prompt.md` in the
  member's home, and the agent is told to read that whole file first and follow it as its prompt. The member's next
  long prompt replaces the file. A prompt that cannot be written there fails the run, saying why.
- Network: model and team traffic go through the gateway. Other hosts are reachable only if allowed; every refusal
  is logged. A host that is not allowed is answered 403 Forbidden "host not on this agent's allowlist": only that
  means the person must allow it. An allowed host whose name does not resolve is answered 502 Bad Gateway with the
  header `X-Yawble-Gateway: name did not resolve: <host>` and a body saying the host is allowed and its name does not
  exist in DNS (yet); an allowed host that does not answer gives 502 with `X-Yawble-Gateway: could not connect:
  <host:port>`. Neither is a refusal: the agent does not ask for the host again, it reports the missing name (a
  subdomain not created yet, a typo) or the silent host.
- **Network requests**: when a run is refused a host name that is not on its allowlist, the person is asked in
  **Needs you**. There is one request per team, member and host (repeats only count up). The agent can add why with
  its `request_host` tool. One member's waiting requests that share a registrable domain (the eTLD+1, by the bundled
  Public Suffix List) are one item: "crl3.digicert.com, ocsp.digicert.com, crl4.digicert.com (3 hosts)". The items
  show in a **Needs you** strip above every view, and in the Board's **Needs You** lane instead when the Board is open
  (its team and member filters apply). Each item shows the member, team, host or hosts, the agent's reason (or what
  was refused: the method and a short path, without its query), how many times it was refused since when, and what a
  package registry is for (api.nuget.org: NuGet; registry.npmjs.org: npm; pypi.org and files.pythonhosted.org: pip).
  The strip is one scrolling box at most half the window high (40% on a phone), so the view below stays usable.
  - **An agent that is refused the same host again and again is told**: a program can swallow the refusal's words and
    retry without end. Once a run has been refused a host 10 times because it is not on the agent's allowlist, the
    answer to the agent's next Yawble tool call starts with a notice: the host, how many times, and to stop the command
    that keeps asking, go on without the site, or ask for it with `request_host`. The words follow the request: waiting,
    denied, allowed from the next run (hand back), or a host you are never asked about. It is said once per host and
    run, and once more if the host is allowed meanwhile. An agent inside a command that never returns makes no tool
    call, so it reads the notice only when the command ends or gives control back. Hosts no allow list can open (model
    vendors, the run's sign-in floor) and a port that is not allowed are not counted. An idle end soon after such refusals names the host
    (run-limits.md, Timeouts).
  - **One item per card**: a member's waiting requests from the same card (or, with no card, the same deliverable)
    are one item, whatever their domains: "For card 12: api.nuget.org, registry.npmjs.org (2 hosts)". This
    covers the refusals of the member's run going, its `request_host` calls and the card's named hosts. Two cards'
    requests are never one item, even under one domain. A refusal with no run going is grouped by domain as above.
  - **One answer for the item**: Allow (for the agent, the team or everywhere) allows every host the item lists, and
    Deny denies each of them and tells the member once. Only the hosts the item listed when you clicked are answered:
    a host that arrives after is its own answer. Each host's decision is stored on its own, as for a single request.
    The domain allow is offered only when every host of the item is under one domain.
  - **Several hosts in one request**: `request_host` takes a list (`hosts`), up to 100 hosts in one call, and they
    are one item. Each entry is read as a host name: case and a trailing dot are normalised, a URL is read as its host
    (https://x.com/a is x.com), a repeat counts once, an empty entry is skipped; a port, a path without a scheme, an IP
    address, a private or vendor name is refused with its reason and not asked. More than 100 refuses the whole call.
    A host already allowed for the member, or denied for it in the last 24 hours, is not asked again.
  - **Hosts named on a card**: the Manager can list the hosts a card's work needs (`board` plan or edit with
    `hosts`, checked the same way; edit replaces the list). When the Manager tells a member that card, the hosts not
    already allowed for that member are asked at once, in one item, before the member's run is refused them.
  - **Answer all**: with two or more items waiting, a bar above them answers every item at once: **Allow all for
    their agents**, **Allow all for their teams**, **Allow all everywhere** or **Deny all**. The first click says what
    it will do; **Confirm** sends it. Each item is answered as its own buttons would with the host choice (never the
    domain allow); an item that does not offer that answer is skipped, and skips and failures are listed.
  - **This host / All of \*.domain**: above the buttons, an item offers what an allow adds: the host (or the item's
    hosts), or the domain allow "All of *.digicert.com", which covers every subdomain of digicert.com but not
    digicert.com itself. The domain choice is offered only when a domain allow may be: never under a shared suffix
    (github.io, herokuapp.com), never over a domain with public suffixes under it (amazonaws.com), never over a
    vendor's or the gateway's domains, and not for the registrable domain itself. On a grouped item that lists the
    registrable domain too, that host is allowed as itself.
  The item has four buttons; on a grouped item each answers every listed host:
  - **Allow for this agent** adds the host (or the domain allow) to the member's loosen block, and closes the member's
    other requests it covers;
  - **Allow for this team** adds it to the team's network allow list, and closes the team's other requests it covers.
    Every run of every member of that team gets the list's hosts, members hired later too, and no other team;
  - **Allow everywhere** adds it to the global allowed hosts, and closes every team's requests it covers;
  - **Deny** closes it; the agent is told (with the note you type above the buttons, if any), and that host is not
    asked again for that member for 24 hours. The 24 hours belong to that member: a member hired later with the same
    name is asked again. Deny on a grouped item denies every listed host and tells the agent once, in one message
    listing all of them.
  Only the host or the domain allow you chose is added, only after your click, through the same checks as a policy
  change; it applies from the member's next run. A later refusal of a host the domain allow covers is not asked about:
  the agent is told the host is allowed from its next run.
  - **Retry in place:** after an allow, each member whose request it closed is told "<host> is now allowed for
    <member>; retry what was blocked" itself, inside the work it already has open: its card not in Done in the
    request's deliverable, a run going, or its newest card not in Done, in a deliverable not ended. No new deliverable
    is started for it. Only when nothing of that member is open is the team's Manager told: in the request's
    deliverable while it is open, else in one new deliverable that retries the blocked card ("This retries card N.").
    A member removed from the team since it asked is told nothing.
  - **30 s batching:** allows reaching one receiver (a member, or the Manager when nothing is open) within 30 seconds
    of each other are one message listing every host ("crl3.digicert.com and ocsp.digicert.com are now allowed for
    Priya; ..."), so it runs once. Who receives it is looked up again when the 30 seconds end. A domain allow is one
    message too, naming the pattern and every member whose requests it closed ("*.digicert.com is now allowed for
    Priya and Bo; ...").
  - **Retry chip:** a deliverable started to retry a card makes no card of its own. The original card gets a "retry"
    line in its trail and, on the board, a small chip "Retried in deliverable N" ("Retried in deliverables N and M"
    for more than one).
  A member whose own override narrows the host list also gets the host in its loosen block for an everywhere
  answer; a team's list is added after the override, so it reaches that member as it is. The allow notice is sent only
  once the member's effective hosts include it. If the policy store refuses the change, the item stays and shows why: in a
  remote view, a call the Cloud Link refuses says to answer it in the window, and any other failure shows its own
  error. **Allow for this team** is one write, checked against every member's run first, so a refusal changes nothing.
  - **The team's allow list** (see Sandbox and policy): a member's policy shows each team host as
    `network.allowHosts + <host> (team)`. The team's settings list who added each host, how and when; a **Remove** of a
    host that is no longer on the list says so.
  - **Never asked about:** IP addresses, local and private-network names, the app's own hosts, floor-rule hosts, and names that are not plain ASCII. A plain ASCII name has only letters, digits, hyphens and dots. Internationalized names, including their `xn--` form, a name ending in a dot, and an underscore all fail this test.
  - **Private-resolving names:** the gateway never looks up a refused name, so an agent cannot make the app query a
    domain of its choosing. An allow looks the name up once. A name that resolves only to loopback, private or
    link-local addresses (`localtest.me`, `x.nip.io`) cannot be allowed, since agents can never reach those
    addresses; Deny closes such a request.
  - **Plain http:** the gateway forwards only https. A request raised by a plain-http refusal says so, and the agent is
    told to use the https:// address: plain http is refused even once the host is allowed. Only a refused plain-http
    request to a real outside host carries this note. A gateway virtual host (`*.yawble.internal`), a model vendor or
    sign-in host, and an https refusal (CONNECT or `https://` absolute-form) never do.
  - **Certificate checks:** the one exception to "only https". A built-in list of certificate-revocation (OCSP and
    CRL) hosts of the major certificate authorities (Let's Encrypt, DigiCert, Amazon Trust, GlobalSign, Google Trust
    Services, Sectigo, Comodo, Entrust, IdenTrust, Microsoft) is reachable from every run without an ask: a plain-http
    absolute-form GET or POST on port 80 to a listed host is forwarded, and for `*.microsoft.com` only under `/pki/`.
    Names are compared after IDN and case normalisation, by label boundary; user info, a trailing dot, a Host header
    naming another host, another port, CONNECT and other methods are handled as for any host. Each forward is a
    counted `cert-check` row in the gateway log, never a refusal. The list is read with `network.certCheckHosts`.
    A certificate check is never a network ask: it adds nothing to Needs you or to the Monitor's "need you" count.
  - **Certificate-check list in Settings:** Settings > Guardrails > Network shows the list read-only: each host's pattern (an exact
    name, or `*.suffix` for any name under it), its certificate authority, and "only /pki/" where a path limit applies,
    with plain http on port 80, GET or POST. It states the known gap: `oneocsp.microsoft.com` is not listed, so its
    checks (outside `/pki/`) are refused like any other plain-http request. When the list cannot be read, it says so in one line instead of
    showing an empty list.
  - **Limit:** at most 10 requests wait per member at once. A host asked alone is one request; the hosts of one
    `request_host` list, or of one card, are together one request of up to 100 hosts. A repeat of a host already waiting
    only counts up. Past the limit a new host is refused with the limit and when a place frees (when you answer one).
  - **Domain allows in the policy editors:** the global allowed hosts (Settings > Guardrails) and a member's Loosen…
    block take an exact host or one leading `*.` over a registrable domain (`*.digicert.com`), and show the core's own
    reason under an entry it refuses (`*.com`, `*.github.io`, `a.*.b`). The team's allow list shows a domain allow with
    what it covers ("every subdomain of digicert.com").
  - **Answering:** one request takes one answer at a time; a second answer given meanwhile is refused.
  - **A member who leaves:** removing a member closes its waiting requests (state closed, in the Approvals log).

  Each request and its answer
  is in the **Approvals** log; the Concierge's status lists the open ones.
- **Tool requests**: an agent missing a developer tool asks with its `request_tool` tool, naming one from the app's
  fixed catalog: **.NET SDK 10**, **.NET SDK (current LTS)**, **Node.js LTS** or **Python 3**. Agents never give a
  package id or command. An unknown name gets the catalog's names back; a tool already installed is said to be there
  (the next run has it on PATH). Otherwise you get one **Needs you** item per team and tool (repeats only count up;
  names that install the same package, such as .NET SDK 10 and the current LTS, are one tool, also for **Not now**),
  with the member, the reason, the publisher, whether it installs for you or for the whole computer, and the exact
  command. The choices:
  - **Install** runs exactly `winget install --id <id> --exact --source winget --silent --accept-package-agreements
    --accept-source-agreements --disable-interactivity` (plus `--scope user` for Python), in the app on this computer,
    the same way as installing Git. From the window, or over the Cloud Link by a viewer with full access; never from
    `yawble-companion`.
    Afterwards the app looks for the program again. When it is found, every open request for that tool closes and each
    team's Manager is told "<tool> is installed; retry what was blocked". When it is not, the item stays open with
    winget's message and **Try again**.
  - **Not now** closes it; the agent is told, and the team is not asked about that tool again for 24 hours.
  On Linux the distribution's package manager comes from `/etc/os-release`: dnf on Fedora and RHEL, pacman on Arch,
  apt-get on Debian and Ubuntu.
  - When `pkexec` is installed (`/usr/bin/pkexec` or `/bin/pkexec`, never taken from PATH), a graphical session is
    running (`WAYLAND_DISPLAY` or `DISPLAY`) and the distribution is one of those, the item offers **Install**, says "Your system asks for your password" and shows the exact command:
    `pkexec /usr/bin/dnf install -y <packages>`, `pkexec /usr/bin/apt-get install -y <packages>` or
    `pkexec /usr/bin/pacman -S --needed --noconfirm <packages>`. The package manager is always run from that fixed path,
    never found on PATH, and the packages are always the catalog's. Only from the window, one install at a time, with
    its progress and result in the item and the **Approvals** log, like winget on Windows.
  - Closing the password window (pkexec exit code 126) or not being authorized (127) installs nothing: the item stays
    open and says so in plain words, with **Install** again; it is not reported as a package failure.
  - Afterwards the app looks for the program again where every sandbox reads it (`/usr/bin`, `/bin`; `/usr/local/bin`
    is on a run's PATH, but the sandbox does not mount `/usr/local`, so only a Node.js there counts, see Scripts). Found: every open request for that tool closes and each Manager is told
    "<tool> is installed; retry what was blocked". Not found: the item stays open with the package manager's output
    and **Try again**. A program found only under your home folder (such as `~/.dotnet/dotnet`) is not one a run can
    use: the item says the sandbox cannot see it.
  - Without pkexec, a graphical session or a known distribution, the item shows the command to run yourself
    (`sudo apt-get install -y ...` for an unknown distribution) and **Not now**; the app installs nothing.
  - **Check again**, on Linux and macOS, looks for the program again after you installed it yourself: found, the
    requests close and the Managers are told, as after an Install; not found, the item stays open and says so. It
    installs nothing, so a Cloud Link view may use it too.

  On macOS the item shows the command to run yourself (`brew ...`); the app installs nothing. The .NET SDK is found
  where Terminal finds it, even when the app was started from the Dock: on the app's PATH, in the folders `/etc/paths`
  and `/etc/paths.d` list (Homebrew's `/opt/homebrew/bin`, the installer's `/usr/local/share/dotnet`), and in those two
  folders. Its real folder (after links, e.g. `/usr/local/share/dotnet`) is readable to every run and on its PATH, so
  **Check again** and the runs agree on whether it is there. Each request, answer and
  result is in the **Approvals** log; the Concierge's status lists the open ones.
  The items show in the same **Needs you** strip above every view, and in the Board's **Needs You** lane when the Board
  is open (its team and member filters apply). On Windows a machine-wide tool says "Windows may ask for permission". While
  winget runs the item says what it is doing (installing, then looking for the program) and its buttons wait; when the
  program is found the item goes and a line says the tool is installed. **Not now** takes an optional note for the
  agent. A remote view with full access shows **Install** and **Not now** as the window does, and on Linux and macOS
  **Check again** too; a Workgroup Visitor's view shows them turned off.
- Files: each member reads and writes only its own clone, home and temp folders. The app's data, the credential
  store, and other members and teams are denied.
- **Settings > Guardrails** is the global policy in five sub-tabs: Check (the Guardrail check card, shown first and
  on opening), Limits (idle and wall-clock timeouts; the wall-clock limit counts work time, with the time waited in the heavy-work queue left out up to an upper bound of four times the limit), Network (allowed hosts, package restore for .NET, npm and
  Python), Files and folders and Desktop. Its **Save global policy** bar
  shows at the end of the page, after the last card, only while there are unsaved changes (or a save's error), so it
  never covers a field.
- A member's **Override** can only tighten the global policy. Widening one agent goes through **Loosen…**: you
  preview the exact list and confirm it.
- A team's **network allow list** holds the hosts allowed for the whole team, each with who added it and when. Each
  member's run gets them as if they were in its loosen block, under the same floor rules; a host the floor refuses is
  never written to the list. The team's settings show the list on their **Network** tab, and each member's settings
  show it on the **Policy** tab next to the member's own policy, each host with who added it, how and when, and **Remove**;
  a removed host is gone from the team's next runs (a member's own loosen block keeps what it has). Adding and removing
  are in the audit log. A host in a member's own loosen block stays there until it is removed from that member's
  policy.
- A team's **folder list** holds folders on this computer, outside the team's own folders, that every member of the
  team may use: read-only (read the files) or read-write (change them too). Agents and scripts' members both get
  them, from their next run, and so do members hired later; no other team does.
  - The team's settings show it on their **Folders** tab: each folder with read-only or read-write, who added it and
    when. **Add a folder** takes a path (**Browse…** opens the folder picker in the desktop window; a remote view types
    the path) and read-only or read-write, then says exactly what it gives and waits for **Give the team this
    folder**. **Remove** asks first; a removed folder is gone from the team's next runs (a member that has it on its
    own Policy tab keeps it). Adding the same folder with the other access changes its access.
  - Every folder is checked for every member before it is added. Folders that hold secrets or keys, Yawble's own data,
    another team's repositories or documents, another member's folder, system folders, a drive root and your user
    profile folder are refused, with the reason shown; so is a folder your policy denies. Nothing is added then.
  - A deny still wins: a folder under a path the global policy or a member's override denies is not given to that
    member, and the team still runs.
  - A member's card says **loosened** for a team folder, and the member's **Policy** tab lists it as coming from the
    team. One member's own folders are on that Policy tab.
  - Only you add or remove a folder, in the window or as a Cloud Link viewer with full access; a Workgroup Visitor sees the
    list. An agent, the Concierge and a paired program cannot. Adding and removing are in the audit log.
- **Folder requests.** An agent that needs a folder outside its own asks for it (read-only or read-write, with its
  reason); the item waits in **Needs you**. Folders that may never be granted are refused at once and you are not
  asked. On the item you pick whom an approval covers: **Only <member>** (the default), **Everyone on <team>** (the
  folder goes on the team's folder list) or **All teams** (it goes into the global policy, for every agent of every
  team). A line says exactly what the approval gives. **Approve** grants what was asked; a read-write request also
  offers **Approve read-only**; never more than was asked. **Deny** closes it and the agent is told. An approval
  applies from the next run, and the team's Manager is told to retry.
  - The Concierge can ask for a folder for you: tell it which team (and member or script) needs which folder, and it
    raises a folder request in **Needs you** ("The Concierge asks, for <member>, ..."). You approve it there for that
    member, the whole team or all teams; the Concierge cannot approve it, add a team folder or remove one. It can tell
    you which folders a team has and which requests are waiting.
- **Allow localhost (macOS)** is a per-team setting on the team's **Network** tab, off by default. Its warning reads:
  "Agents on this team can open local ports and connect to any service listening on this Mac's localhost (your dev
  servers, local databases). Needed for classic `dotnet test` (VSTest) and some other test runners. While it is on, a
  server an agent starts on `0.0.0.0` can be reached from other machines on your network unless the macOS firewall
  blocks it. Keep the macOS firewall on. Outbound traffic still goes only through the gateway."
  - It is off by default and set per team. On, the team's macOS runs may open local ports and reach every service on
    the Mac's loopback. Off, they reach only their own gateway there. It applies from each member's next run.
  - While it is on, a server an agent starts on `0.0.0.0` (any address, not only loopback) can be reached from other
    machines on the network unless the macOS firewall blocks it. Keep the macOS firewall on while the setting is on.
  - Outbound traffic still goes only through the run's gateway: the setting opens local ports and the Mac's loopback,
    never a direct connection to another host.
  - Windows and Linux runs do not read it: their sandboxes give each run a loopback of its own. So when the team runs
    on Windows or Linux, the Network tab does not show the setting while it is off. While it is on, the tab shows the
    checkbox to turn it off and one line, "This matters only when the team runs on a Mac.", without the warning. What
    counts is the computer the team runs on, not the one you look from.
  - Turning it on or off is in the audit log. It is a full-access change: a Cloud Link Workgroup Visitor sees it read-only and
    cannot set it, and the core refuses a Workgroup Visitor's change.
  - Classic VSTest `dotnet test` needs a local port, so on macOS it works only with the setting on.
  - xUnit v3 / Microsoft.Testing.Platform `dotnet test` does not work on macOS with the setting on or off: it opens
    its pipe as a socket file at a fixed `/tmp` path, which the sandbox refuses, and the setting opens only local
    ports. `/tmp` stays closed; there is no grant for it.
  - So the dev-tools skill tells agents on macOS to make test projects xUnit v3 / Microsoft.Testing.Platform, build
    the test project and run its executable (or `dotnet exec` its dll), filtering with the runner's own options. When
    `dotnet test` fails with `SocketException (13)` Permission denied, the agent tells its Manager in one line where
    the setting is, and for an xUnit v3 / Microsoft.Testing.Platform project also that its tests run as the
    executable.
  - A decision can offer it as an answer (see Decisions below): the option "Allow localhost" turns it on for you
    when you pick it, exactly as the Network tab does (the same rights and the same audit entry). An agent can offer
    it only when the team runs on a Mac.
- **Decisions** (`needs_decision`): an agent asks you with a **summary** (the decision in one plain sentence),
  2 to 4 **options** (each a button with a label of at most 40 characters and the reply it sends), and **details**
  (its findings, in Markdown, under the summary). A question may also be one Markdown text (`question`); it is
  shown as that text.
  - At most one option may carry an **action**, from a fixed list the app knows: `team.allowLocalhostMac`
    (turn on the team's Allow localhost (macOS)) and `deliverable.closeOverFail` (below). The agent only names it; nothing changes when it asks. When you
    pick that option the app applies the action first, then sends the option's reply as your answer. Anything else
    named as an action is refused and the question is not asked. So is `team.allowLocalhostMac` when the team does not
    run on a Mac: the agent is told to ask again without that option.
  - **Closing over a tester's FAIL**: `deliverable_complete` is refused (`tester_fail`) while a card's latest
    tester hand-back in the deliverable starts with FAIL (a later PASS clears it). The refusal names the card, quotes the
    FAIL line and gives the ways forward: fix it and have the tester verify again; or ask you with `needs_decision`
    plus `card`, `kind` (`accept-fail`, or `wont-do` with a `reason`) and `reason`. The yes option carries
    `deliverable.closeOverFail` (the app adds a yes and a no when the agent gives no options). Only your pick of that
    option counts as the yes (typed text or the Concierge's answer does not); the declaration then goes through and
    its payload lists the card in `closedOverFail: [{ card, tester, failLine, kind: "accepted" | "wont-do", reason }]`.
  - An option whose action you cannot apply is shown disabled with the reason: a Cloud Link Workgroup Visitor ("Only a
    Workgroup Member, a Workgroup Owner or an Org Admin can change this; you are a Workgroup Visitor"),
    anything but the app or a cloud viewer ("Only the person can pick
    this, in the app"), a computer that is not a Mac ("Only on macOS", on a question that was already open).
  - While a member's question is open, its card and the team status say **Waiting on you** with a link to the
    question, whatever it reported after asking (a hand-back, or the deliverable declared complete). Once you answer it,
    the card shows its last report again.
- Floor rules nobody can loosen:
  - model vendors' API and sign-in hosts are never allowed hosts;
  - Cursor's API and sign-in hosts (`cursor.sh`, `cursorapi.com` and every host under them) are never reachable from
    a run, with or without a run token, whatever any list says. Cursor's website (`cursor.com`) is an ordinary host;
  - a host name is plain ASCII letters, digits, `-` and `.`, and a port is 1 to 5 ASCII digits from 1 to 65535. The
    gateway refuses a request whose host or port is anything else before it looks the name up;
  - a stored host list (global, a member's override or loosen block) that holds a host the floor refuses still
    launches: that host is skipped, with a note in the run's effective policy. Saving a list with such a host is
    refused;
  - no IP addresses, and no wildcard except one leading `*.` over a registrable domain in a domain allow
    (`*.digicert.com`; see Domain allows under Network approvals);
  - no grant may reach the app's data folder;
  - timeouts at most 24 hours.
- Limits on what an agent sends through its tools, so a member caught in a loop cannot fill the database. They are
  far above what a working team sends, and they do not apply to you, the Concierge or the app's own messages:
  - Text sizes, in characters: an instruction to another member 50,000; a hand-back, a blocked report and a
    deliverable's completion 50,000; a progress line 4,000; a question's text and its details 20,000 each; a card's
    description 50,000, a card comment or move note 20,000; a backlog item's text 100,000; a wake note 5,000; a
    script's input and the arguments of one Integration call 100,000; titles 500; reasons 2,000.
  - Rate: each member makes at most 200 writes a minute and 600 in 10 minutes (messages, card and backlog changes,
    requests, hires, wakes, script runs, Integration calls). Reading is never counted.
  - A call over a limit is refused and stores nothing. The agent is told the limit, what it sent and what to do:
    shorten the text or write it to a file in the team's documents and name the file; slow down and end its turn.
  - A member refused 3 times in one run for its rate gets one line in Logs > Audit (`bus.rateLimit`).
  - Agents write the team's documents as files, so a write there is not refused. A documents folder over 10,000
    files, 2 GB, or with a file over 25 MB gets one line in Logs > Audit (`bus.documentsLimit`).

### Read the web

**Read the web** is a per-team setting on the team's **Network** tab, off by default. With it on, the team's runs read
public https sites that are not on their allowlist, without a network request for each one.

- **What it allows.** A run's https connection to a host off its allowlist is read by the run's gateway instead of
  refused. Inside it:
  - only `GET` and `HEAD` pass, exactly as written, with no body and no method-override header (`X-HTTP-Method-Override`,
    `X-HTTP-Method`, `X-Method-Override`);
  - an address may be at most 2048 bytes, and the `Host` must be the host the connection was opened for;
  - a response may be at most 20 MB, and a run may read at most 200 MB in all;
  - the gateway follows no redirect itself: the agent's next request is a new connection, checked again;
  - a site whose certificate this computer's trusted roots do not accept is refused.
  Any other method, or a request that breaks one of these rules, is refused (403), and the person gets one network
  request per host and run in **Needs you**, as for any refused host.
- **Private addresses.** The gateway looks the name up once and checks every address: loopback, private, link-local
  (169.254.169.254), CGNAT, ULA, multicast, reserved, and the IPv4-mapped and translated forms of those are refused.
  It connects only to the addresses it checked.
- **What it logs.** Each request is a row in the gateway log (Logs > Network, kind `read-web`, or `read-web-denied`
  for a refused one): the run, the member, the method, the full address with secret-looking query values masked, the
  status and the bytes passed back.
- **A GET can carry data out in its address.** Its path and query reach the site, and any site can be read. When the
  team works in a repository of yours (its main one is not the app's own empty one, or it has an added one), has
  environment variables, or a Connection reaches its work (through an API, MCP server, mailbox or host task offered to
  the team), turning it on shows a warning that names them. The person must tick "I understand a GET can carry this
  team's data out in its address" before **Turn on** works. The core refuses an unconfirmed turn-on for such a team
  too (`confirm_needed`). A team with none of these turns it on after the same list of what it allows. Turning it off
  takes effect at once, with no confirmation.
- **Sites this team read.** The **Network** tab lists each host the team's runs read through it, with the number of
  requests and the bytes.
- **Passthrough hosts.** A client that pins its certificates cannot read through the app's certificate. A host the
  person lists under **Passthrough hosts** is a plain tunnel for that team instead: not read, not held to GET and HEAD,
  and not logged per request. **+ Add a passthrough host** opens the **Add a passthrough host** dialog for the host
  name; a host the core refuses keeps the dialog open with the reason. A host is added only by the person, never by an agent. It is read like a network
  request's host: case and a trailing dot are normalised, and a URL is read as its host. A port, a path or a trailing
  slash without a scheme, an IP address, an empty text, more than one host, or a private, vendor or app host is
  refused, and nothing changes.
- **The certificate.** The gateway answers these connections with a certificate for the host, signed by this
  computer's Read the web CA. The CA is made on first use and kept in the credential store. Its key never enters a
  run. Only the runs of a team with Read the web on trust it, through files and variables the app gives each run:
  `.yawble/read-web-ca.pem` and `.yawble/read-web-bundle.pem` (the system's roots and the CA) in the member's home,
  `SSL_CERT_FILE`, `REQUESTS_CA_BUNDLE` and `CURL_CA_BUNDLE` (the bundle), `NODE_EXTRA_CA_CERTS` (the CA), and
  git's `http.sslCAInfo` (with `http.schannelUseSSLCAInfo` on Windows). So curl, git, Node.js and npm, and
  Python and other OpenSSL programs (also .NET on Linux) read these sites. No certificate store of this computer is
  changed. Programs that use only the system's certificate store, .NET and PowerShell on Windows, and .NET on macOS,
  are not given the CA, so they cannot read these sites (their connection fails; it is not read).
- **Who may change it.** Turning it on or off, and adding or removing a passthrough host, are in the audit log with
  who did it and from where (the window or a Cloud Link viewer). They are full-access changes: a Cloud Link Workgroup Visitor
  sees the setting and the lists and cannot change them, and the core refuses a Workgroup Visitor's change.
- **The Monitor.** The Monitor's activity list shows each run's requests to one host as one line ("docs.example.com:
  12 reads, 1.5 MB", with how many were refused). The line's counts grow while the run reads; it is never one line
  per request.
- The RPCs: `teams.readWeb` (`{ teamId }` reads; `{ teamId, on, confirm? }` sets; `on` and `confirm` must be true
  or false), `teams.addReadWebPassthrough` and `teams.removeReadWebPassthrough` (`{ teamId, host }`),
  `teams.readWebSites` (`{ teamId }`) and `monitor.readWeb` (`{ sinceMinutes?, limit? }`, grouped per run and host,
  at most four hours back).

## Concierge

- The Concierge is a chat with an agent that knows every team on this computer and acts for you.
- It sees only this computer's teams. Its team, deliverable and backlog lists say so first; when this computer is linked
  to Yawble Cloud they also say that the Organization's Concierge there covers all of the organization's computers, and
  when it is not linked they do not point there.
- Its deliverable list for a team shows when each ended one was completed, closed or expired (an expired one: when it
  expired and its last activity), in this computer's local time. Asked for a range (today, yesterday, or from and to as
  local dates), it lists every deliverable that ended in it, up to 1000 (past that it says how many it left out), and
  every open one, marked open. Without a range it lists the newest 20 deliverables and every older open one, and says how many ended ones it leaves out.
- Its status shows the version this computer runs, the newest release the app has seen and when it checked, for this
  app only. It starts no check of its own, and says that a "do this before the release" note may be out of date when
  it cannot tell.
- Conversations are kept. Each reply is one sandboxed run of the conversation's agent CLI.
- Text typed but not sent stays in the message box while you look at another page, one draft per conversation,
  until the app closes. **Clear**, or Esc pressed twice, empties the box.
- A new conversation starts on the default agent from Settings > Concierge while that agent still exists; otherwise
  on the first CLI that is installed and signed in. Existing conversations keep their own agent.
- It can read teams, status, activity, deliverables, documents, the backlog, the board, git state, integrations,
  usage and the doctor.
- It can read a team's code to answer a question about it: a folder's files, a file's lines, and a search for a
  text. It reads what is committed in the team's repository, at the base branch or at a branch or commit you name,
  and never a member's working folder, so work a member has not committed is not there. It only reads. Files whose
  names may hold secrets (the ones the Code dialog hides) are not read or searched. Paired companion apps do not have these tools.
- It can tell a Manager, answer a team's question, create a team, pause or resume a team, nudge, close or extend a
  deliverable, and add, dispatch, move or comment on backlog items and cards.
- Its `backlog_add` needs a type, one of Fix, Feature, Infrastructure, Research or Other (the tool lists what each
  means, and the Concierge picks the type that best fits the work); `backlog_edit` can change it. `backlog_list` and
  `backlog_item` show it next to the state, e.g. `B006 [pending] [Fix] …`. A paired companion app gets the same
  tools, and the `yawble-companion` command line has `backlog add --type T …` (needed) and `backlog edit <B> --type T`; its
  help lists the types. An unknown type is refused with "type must be one of: Fix, Feature, Infrastructure, Research,
  Other".
- Git and team actions: delete, prune, push or sync branches, open or merge a pull request (GitHub with your `gh`,
  GitLab with your `glab`, Azure DevOps with your `az repos`; see [Repositories and git](#repositories-and-git)),
  archive or delete a team, set environment variables, change an agent.
- Anything destructive first shows the exact list. It runs only after you press **Approve** in the window or say yes in
  a later message in the same conversation.
- It can start a member's branch again from the base branch when you ask, put the old branch back, list the backups with
  their size, and delete one. Each change first shows its whole plan and waits for your yes; when the plan changed
  meanwhile, nothing happens and it shows the new plan. It refuses while the member runs or its terminal is open, as
  realigning a branch does. A paired companion app lists the backups at the `read` level; the changes are at the
  `destructive` level, each approved by you in the window. Agents and Managers do not have these tools.
- When GitHub refused a member's branch because of a secret in an old commit, the Concierge names the branch and
  points to starting it again, when you ask what needs you or ask to tidy branches. It stops once the branch is pushed
  or started again. A branch refused for another reason is not listed there.
- It keeps notes across conversations, and can watch teams and review their updates. In a turn you did not start it
  reads and recommends. It acts in such a turn in two cases only: the next step of a plan you agreed to (below), and the
  next program of what you asked for, after a program's result (see "A program on this computer" under
  [Integrations](#integrations)).
- **A plan** is up to 10 steps you agree to in a chat, to be done after a team finishes a deliverable. The Concierge
  records it in the turn of the message you agree in, written in the app's window on this computer. Each step is a
  finished call: the tool, the team and every argument. The app makes the recorded call, so nothing a team or a program
  writes later changes it. A chat has one plan at a time; a new one replaces it. Without a plan the Concierge does
  nothing later by itself, and it tells you what to write or click, and when.
  - **What a step can do**: tell a Manager, dispatch a ready backlog item to an existing team, pause or resume a team,
    update a checkout, run or ask for a program, delete or prune branches, or realign a member's branch.
  - **Never a release or a deploy.** A program step with a word such as release, deploy, publish, promote, rollback or
    ship in its name, command, values or reason is refused, when it is recorded and again before it runs. A deploy under
    another name is not recognised, so read the steps before you agree.
  - **The panel** above "Keeping tabs on" says "Plan: step 2 of 4" and "Waiting for: ...", with **Stop plan**. Open, it
    lists the steps, each with its team and its state ("Next", "Later", "Running now", "Waiting for your answer",
    "Started, waiting for it to finish", "Done"); **Show the whole call** shows the full instruction or command line.
    It starts open on a desktop and folded on a phone.
  - **What still asks you**: a step marked "You will be asked to click" or "You will be asked to say yes". A program runs
    without asking only when you always allow it. A step that deletes or overwrites first shows its exact list, and waits
    for **Approve** or for a yes in your next message. A yes in the chat does not answer a program's request.
  - **When a step is due**, the Concierge gets one turn for it. It reads the outcome first; when that is not what the
    plan needs, it leaves the step and says why, and the step waits for your word. A yes in your next message does it.
    A failed run, a blocked member or a question in the deliverable gives a review, and the plan keeps waiting.
  - **When no agent can answer a due step** (you are signed out, or the Concierge's saved agent does not run here), the
    app tries again every few seconds. After 5 minutes it posts one Update in the chat: the step, the reason, and what
    helps (sign in in **Settings > Agents**, or choose another agent in **Settings > Concierge**), and that the plan
    goes on by itself, without a message from you, as soon as an agent is ready, and until when it is kept. It says
    it once for each wait, also after the app restarts; the tries that were refused do not count towards the 16 turns.
  - **When it ends**: every step is done; you press **Stop plan** or ask the Concierge to stop it; you agree to a new
    plan; a step fails or can no longer be done as agreed; you answer **Don't allow** or **Don't approve**; the
    deliverable is closed, expires, or its last run does not end well; the time limit passes (48 hours by default, up to
    168); or the next step is due after 16 of the plan's turns in a row without a message from you. An update in the chat
    says why it ended and which steps were not done. Deleting the chat ends its plan too, and takes back a request that
    still waits for it.
  - **After a restart** the plan goes on. A step that was being done when the app closed may have happened, so the plan
    ends and its update names the step to check.
  - **Over the Cloud Link** a plan cannot be recorded, and a message of yours that comes through it pauses the plan:
    "Paused: your last message came through the Cloud Link. Write in the app's window to go on." A click on a request
    that already waits still counts, for that step only. **Stop plan** works there too.
- You can attach images to a message.
- It builds scripts with you: asked for something a team repeats, it proposes a script, creates it on that team with
  unsaved files, checks and test-runs it, and asks before it saves it. When a script that fits exists, it offers to
  enable that script on the team instead (see [Scripts](#scripts)).

## Goals

- A **goal** is your own name for what some deliverables are for, with a description. Every deliverable has at most one
  goal; one with none is **Unassigned**.
- The **Goals** page (left navigation, under Teams) lists every goal with its deliverables (folded away until you open
  them), how many are open, and its time, then the Unassigned deliverables. **New goal** and **Edit** open a dialog for
  the name (unique, ignoring case) and description; deleting a goal keeps its deliverables and makes them Unassigned.
- Each deliverable has a goal picker on the Deliverables page; change it any time and the Goals page follows.
- To give several deliverables one goal, tick their checkboxes on the Deliverables page (Shift with a click ticks the
  rows between two; the header's box ticks all shown) and press **Assign goal…**: the dialog says how many are
  selected and offers every goal and Unassigned. A filter that hides a ticked row unticks it.
- A goal's time is the calendar time its deliverables cover together, each from its first message to its end (or now
  while it is open): two deliverables worked side by side for an hour count one hour.
- The Concierge can list goals, create and rename them, and assign deliverables to them when you ask (it may propose
  goal names from what the teams work on). It deletes a goal only after your yes. Paired companion apps have the same
  tools: listing at the read level, saving and assigning at the act level, deleting at the destructive level (you
  approve it in the window).

## Board, Backlog and Documents

- **Kanban board**: four lanes, **To Do**, **In Progress**, **Needs You** and **Done**. Cards come from the teams' work and
  move with its status. You can move a card, comment, or ask the Manager about it. **Needs You** also lists the
  Connections to reconnect, the network requests, the tool requests and the folder requests waiting for you (see
  Sandbox and policy), with their buttons. The card a member is working on says **Heavy work** while that member holds the heavy-work lease, and
  **Waiting for heavy work** (with its place in the queue) while it waits; the tooltip says what for.
  - **Done** lists its newest 200 cards, with **Show more** for the next 200. Its number (the lane's header and the
    phone's Done tab) counts every finished card that is not cleared and matches the team, member and search filters,
    listed or not, and the total at the top right includes it. When only some are listed the lane says so: "Showing the
    newest 200 of 1,745".
  - **Clear** in Done asks once ("Clear 1,745 finished cards from the board?") and clears all of them, including those
    not listed. With a filter on, only the cards matching the filters are cleared. A card that reaches Done while the
    question is open stays. Nothing is deleted: **Show cleared** lists the cleared cards, with **Restore**, and a
    cleared card that is moved out of Done shows again by itself.
  - With an older core (for example a remote view of a computer that is not updated), **Clear** clears only the cards
    listed, without asking. With a member or search filter on, the number counts only the loaded cards, and the lane
    says so when more are left.
- **Discuss with the Concierge** sits on a member's question, a network request, a tool request, an open Kanban card,
  the team page's branch sync notice, the Git notice and the not-ready-to-run-agents notice:
  it starts a Concierge chat about that team with the request written out (the agent's own words quoted), so you can
  talk it through first. The Concierge advises; you still answer the request yourself.
  - On a team with a tester, verify and test cards go to the tester. The tester tests the developer's branch as the
    developer left it, and reports what ran and the result on the card and in its hand-back.
  - A developer's report never closes a verify card. A tester's card is a card the tester holds now or was ever
    assigned. If anyone other than that tester (the Manager or a developer) moves it to Done before the tester has
    tested it, the move needs a reason (for example "no tester on this team" or "the person asked to skip testing").
    Without one the app refuses the move. With one, the reason shows on the card as a comment. Your own moves never
    need a reason.
  - If someone else's hand-back or finished run would put a tester's card in Done (for example after it was given
    back to a developer), the card stays In Progress. A comment says it is waiting for the tester.
  - When the deliverable is declared complete, a tester's card whose tester finished a run on it (exit code 0) since
    it was last assigned goes to Done, also without a verdict. A comment says so: "Done with deliverable 12:
    TesterWren finished without a verdict on this card." A card nobody started, one still queued or running, one
    whose tester's run was cut off or failed, and one only someone else handed back stay out of Done. A comment says
    why. This never passes over a tester's FAIL.
  - A card has been tested when one tester it was ever assigned to hands back on it, or one of that tester's runs
    finishes having handed back, after the card was last assigned or given new work. A run that failed, a run that
    ended without a hand-back (for example one that was stopped or cut off), a run from before that assignment, and
    progress notes or comments do not count.
  - A card left out of Done when its deliverable was declared complete is listed under the bell and in Needs you, one
    entry per deliverable, until every card it names is in Done, whoever moved it. For each card the entry
    (`app.overview` alerts of kind `card`: `cards: [{ id, why }]`) and the card's own left-out hint say why, for
    example "Nobody started it.", "TesterWren has not tested it since it was last assigned." or "TesterWren's run was
    cut off before it finished."
    Under the bell the entry shows those reasons (with several cards, each with its card) and a **Move to Done** button
    that moves every card the entry still names. A card that cannot be moved is said on the entry, and the cards that
    were moved stay moved. A read-only remote view has no button.
  - How a tester is recognised: a member other than the Manager whose name starts with "Tester" (Tester Wren), or
    whose job title contains the word test, tester, testers, testing or QA, in any case. The job title is the job
    text before its first colon ("Tester: builds and tests"), or its first line if it has no colon. Only whole words
    count, so "latest" or "contest" do not make a tester. "tests" and "tested" do not count either, so
    "Developer: writes the code and its unit tests" is not a tester.
  - Teams with no tester are not asked for a reason.
- **Time accounting**: every card and every deliverable has one overall time, from when it was created to when it was
  last done, and a breakdown of where that time went. The core computes both; the board, the Deliverables list, the
  Concierge (team_deliverables, board_card), the phone and the cloud show the same numbers.
  - A card's overall time runs from when it was planned (created) to the last time it entered Done. A deliverable's runs
    from its first message to when it was completed, closed or expired; an expired deliverable ends at its last activity.
    While open, the time runs to now. A reopened card or deliverable moves its end later, and the time it spent done
    before the reopen counts as **Was done**.
  - A card records its planned time and its started time: the first time it has a member and is queued or told.
    Every change of a card's state is recorded with its time and category.
  - Every moment is in exactly one category, so the categories add up to the overall time: **Agent working** (a run
    is active on it), **Stalled** (a run is active but shows no sign of work for 10 minutes or more: no tool call, no
    progress and no model request going out or answer streaming back; from its last sign of activity to its next
    one, or to the run's end), **Waiting on you** (an open question to you; on a deliverable also any other open ask,
    see below),
    **Waiting for a slot** (its member is in the run queue for a run slot, or its run waits for the heavy-work lease),
    **Waiting on a teammate** (handed back, or its run ended, and it waits for the Manager or a tester; or it has work
    whose member is not in the run queue: busy in another deliverable, its team paused, or a hand-back waiting for its
    sender's run to end), **Blocked** (blocked, or its run failed),
    **Scheduled** (parked until the wake it asked for), **Not started** (planned, no member yet), **Idle** (open,
    nobody working it, nothing scheduled) and **Was done**.
  - A deliverable's cards overlap, so they are not added up: each moment takes the highest category among its cards
    not in Done (and the Manager's own runs), in the order Agent working, Waiting on you, Stalled, Waiting for a slot,
    Waiting on a teammate, Blocked, Scheduled, Not started, Idle, Was done. Its categories add up to its wall-clock
    time.
  - A deliverable's time split, and the Manager's digest of it, also name who was waited on most: the member whose run
    or hand-back the Waiting on a teammate time waited on longest, with that time, for example "Most waited on:
    TesterWren (2 h 10 m)". The line is absent when nothing waited on a teammate.
  - A deliverable's time also says how long it waited for you (`waitedForYou`): the time at least one thing asked of you
    was open, overlaps counted once. That is a question, a request to run a program or a CLI or API call, a request for
    a host, a tool or a folder, and a blocked report that reached you (a member's counts once its Manager has left it
    unanswered for 15 minutes). Each counts from when it was asked to when it was answered, the deliverable's end or now;
    time the deliverable was done before a reopen is left out. A request made outside any deliverable is not counted.
    - While such an ask is open, a moment that would be Waiting on a teammate, Blocked, Scheduled, Not started or Idle is
      **Waiting on you**: the part of the wait in which the deliverable stood still. Working, stalled, slot and host-run
      time stay what they are.
    - The Manager's digest and the Concierge say both in one line, for example "Waited for the person: 13 h 0 m, stood
      still for 12 h 50 m of it". It is absent when nothing was ever asked, and a card does not have it.
    - It is read from what is stored already, so finished deliverables have it too.
  - A card's or a deliverable's timeline (timeline.get) gives one row of category bands per card, the deliverable's summary
    row, and markers for planned, started, reopen, hand-back, question asked and answered, a run ended by the idle
    watchdog, and expired. A Workgroup Visitor can read it.
  - Cards with no recorded times have their timeline rebuilt from their history (planned, assigned, told,
    progress, handed back, done, moved, run ended, failed), marked "rebuilt from history"; a run the idle watchdog
    ended is Stalled from the line before it to its end.
  - The overall time shows as one quiet line (like 1h 12m 05s) on a card's bottom row, under each deliverable in the
    Deliverables dialog and on the deliverable rows of the Teams-list tiles. An open card or deliverable counts on each second.
  - Clicking or tapping the overall time (or Enter on it) opens the **Timeline** dialog; it does not open the card.
    The dialog shows:
    - the overall time, created → ended (or open, still counting) and how it ended;
    - the planned and started line (for a deliverable: first message and first card started), with how long it waited
      before it started;
    - the breakdown table: each category with time, its share (the shares add up to 100%) and the total;
    - "rebuilt from history" when the timeline was rebuilt from an older card's history;
    - the timeline: for a deliverable an **All cards** summary row on top, then one row per card; for a card one row.
      Each row is drawn as category bands on one time axis, with the start time on the left and the end time (or
      now) on the right.
  - Pointing at, tapping or tabbing to a band or a marker says it in the readout under the timeline (its category,
    from and to, and its length; a marker's kind and time). **Events** lists the markers as text.
  - Markers sit on a row under the bands: planned, started, reopen, hand-back, question asked and answered, a run
    ended by the idle watchdog, and expired. The legend lists the categories that appear.
  - **Stalled** is drawn in Agent working's colour, hatched, in the bands, the legend and the table.
  - A long quiet stretch (2 hours or more and over a quarter of the whole, with nothing changing) is drawn shorter
    behind a break mark in each row. The first row shows its real length on the mark (2h 37m), and so does the time
    axis (≈ 2h 37m); that label never covers the start and end times. A band that runs across a break says in the
    readout how much of it is drawn shorter.
  - On a phone the axis scrolls sideways inside the dialog; the page does not. Bands and markers keep their size.
  - An open item's timeline is asked again every 30 seconds while the dialog is open.
  - A Workgroup Visitor sees the overall times and the same Timeline dialog.
  - Time only: no tokens or cost.
- **Backlog**: work you want done, most important first.
  - Add an item, read it and mark it ready, then dispatch it to a team's Manager or to **A new team…**.
  - Every item has a type: **Fix**, **Feature**, **Infrastructure**, **Research** or **Other** (items made before
    types existed are Other). The table has a **Type** column before **Status**; click its header to sort by type (on
    a phone, Type is one of the sort choices). The select in an item's Type cell, and the one next to its label in the
    opened item, changes its type at once; a refused change shows the error and the select goes back to the saved
    type. It is disabled for an archived item (restore it to change its type) and for a Workgroup Visitor.
  - Every item is **meant for** one team or for none. The **Meant for** column shows it, with "sent to" and the team's
    name under it when the item was dispatched to another team. Exporting or moving a team takes the items meant for it
    along, archived ones too, and its Manager sees the live ones in its own backlog list; an item meant for no team
    stays on this computer. Set the team in the New backlog item dialog, in the opened item (saved at once, also on
    an archived item), or for all ticked items with **Meant for…** in the selection bar. Dispatching an item that is
    meant for no team, or for a team that is gone, makes it meant for the team it goes to; an item meant for another
    team keeps that team. The team filter shows the items meant for or dispatched to a team; its **No team** choice
    shows the items meant for none.
  - A team's Manager adds an item on its own only for a real bug or issue that was seen going wrong. Other things it
    notices (a suspected fault, an idea, an improvement) are listed in its report as suggestions, and become an item only
    when you ask for it.
  - **+ Add item** opens the **New backlog item** dialog: a title, its type (required: it starts at "Choose a type…",
    with what each type means listed under the select), the team it is meant for (No team unless you pick one), the spec in Markdown and its attachments (attach, drop or
    paste them on the dialog). **Add** is enabled once there is a title and a type. **Upload document** opens the same
    dialog filled from a Markdown or text file (its first `#` heading is the title). Cancel, Escape or the close
    button closes it without adding; if the add fails, the dialog stays open with the error. What you typed is kept
    while you visit other pages.
  - When an import or a move gives a team's items new numbers, its list of things to do says so first (after any
    "sign in again" line): "Backlog numbers changed: 14 items of this team have new numbers. Every number is 1000 higher:
    B005 is now B1005. Texts, messages, documents and Git still use the old numbers; the app shows the new number under
    imported texts." The last half-sentence is left out when no imported text has such a note; an import without items, or
    one that keeps the numbers, has no line.
  - An item that came in with an import keeps its old number. The opened item says "Was B77 before the import of
    2026-12-30" under its label (one line for each import, newest first; "Was B77 before the import" when the date is
    not known). Under the title and spec, in Read and in Edit, one note for each old number written in the text: "B77 in
    this text, from before the import, is now B1335 Fix the login" (B1335 opens that item), "… is this item", or "… was
    an item that has since been deleted". The search finds an item by its old number, and its row then says "was B77".
    Archived items show the same. A core that does not send them shows none of this.
  - Agents and the Concierge are told the same. An agent's `backlog show` of an item ends with one line for each old
    number in its text ("B77 in this text, from before the import, is now B1335 Fix the login"), and `backlog` with
    action `was` looks an old number up. When the number an agent asks `show` for is also an old number, the answer (or
    the refusal "was not dispatched to your team") says so and names the new one. An agent's look-up covers only its
    own team's imports, and never gives the title of an item that now belongs to another team. The Concierge's
    `backlog_item` shows "Was B77" and the notes, and asked for an old number it names each live or archived item that
    had it, with its team.
  - No text of an item, a message, a document or Git is changed. The files of an imported item that has not been sent
    to a team again from this computer are listed to the agent from the folder of its old number
    (`attachments/<old label>/`), and only those that are the item's own files.
  - When the team declares the work complete, only you mark it implemented.
  - Items can be archived and restored. An item archived longer than Board history's retention (a year by default, see
    [Logs](#logs)) is deleted. **Dispatches** shows each dispatch with its token counts.
  - An item can hold up to 10 attached files of any kind (a pasted screenshot too), each at most 10 MB. They are kept in
    the app's data folder under backlog/<label>/ under safe names (`name-2.ext` when the name
    is taken), and go when the item is deleted; archiving and restoring keep them. A dispatch copies them to the team's
    documents, attachments/<label>/ (replacing what was there), and the Manager's dispatch text and its `backlog` show
    end with their full paths. An item with no files reads as before.
  - An opened item lists each team it went to on one line: **Open team**, **Its board**, and **deliverable #N** (that
    team's latest deliverable for the item), which opens the Deliverables page with that deliverable selected.
- **Deliverables**: every team's deliverables in one table, in the sidebar directly above Backlog (its badge counts the
  open ones).
  - **Ways in**: the sidebar; the board's **Deliverables** button next to Backlog (filtered to the board's team when it
    shows one, else all teams); **All deliverables** in a team's Deliverables dialog and on its tile in the Teams list; a
    Backlog item's **deliverable #N**. A link of the form `#deliverables?t=<team uid>&q=…&sel=ENG-D12` opens it filtered.
  - **Order on the page**: three tiles, the chart, the filters, the table.
  - **Tiles**: **teams** (yours, without the archived ones); **agents working now**; and **in progress / completed**, for
    example "3 / 14" with "since Nov 25" under it. In progress is the deliverables open now. Completed is the ones
    completed over the chart's range, each counted on the day it completed, from the first day of the chart's first
    period: a week, month, quarter or year begins before the range's first day when that day falls inside it, and the date
    names the day the count begins (with the year when it is not this year). With a team chosen, all three count that team
    only; a text or a goal narrows the deliverables, not the teams or the agents. A number that is loading or cannot be
    known is a dash, never 0; the tiles show without the chart too. On a phone they are one compact row.
  - **Filters**: a team (or all teams), a status (or all statuses), and free text: every word, in any order and any case,
    in the id, title, item, team or member names (it filters as you type, the matches highlighted). The team and the text
    apply to the tiles, the chart and the table; the status to the table only. The status drop-down lists **All
    statuses** and then, always all of them and in this order, the words of the Status column, which the cloud's
    Deliverables tab, the Teams list and the Monitor use too: **Needs you**, **Running**, **Waiting**, **Idle**,
    **Stopped**, **Completed**, **Closed** and **Expired**. A deliverable that needs you while a run is on it is
    found under Needs you, as its row says.
    Opened from a goal, the page shows that goal's deliverables and a label with its name; the label's × shows every
    goal's again. **Clear filters** shows while a team, a status, a text or a goal is on, and clears them all. The team, the
    status and the text stay while you move between pages, the team and the text in the page's address too; a fresh start
    of the app begins without them.
  - **Work over time**: a chart below the tiles, of the deliverables the filters show (the core's
    `stats.workSeries`, asked with the list's own filter, again whenever a filter changes). Four lines: **Deliverables**
    per period (left axis; the tooltip splits them into completed, open and closed), and on a shared right axis in
    hours **Agent hours (all agents added up)**, **Busy hours** and **Script run time**. The chart has three measures of
    agent work:
    - **Agent hours** add up every agent's run time: two agents working the same hour count 2 hours.
    - **Busy hours** are clock time with at least one agent running: those two agents count 1 hour.
    - **Agent counts**: the tooltip says how many agents ran in the period, the most at once and the average while
      busy (agent hours over busy hours), for example "Agents: 8, up to 7 at once, 2.6 on average while busy", or "no
      agent ran".

    A core older than busy hours gives neither the busy hours nor the counts: the Busy line has no points, the tooltip
    has no agent line and the table shows "—", never 0. The lines differ by dash and marker as well as colour; each
    legend item hides or shows its line; **Show as table** lists the values (Agent hours, Busy hours, Agents and Peak
    among them); the arrow keys step through the periods. A range
    (last 7 days to last 5 years, remembered) and a period switch **Day / Week / Month / Quarter / Year** (Day up to 30
    days, Week up to about 6 months, Month up to 2 years, else Quarter, until you pick one; your pick is remembered for
    the page). A range of more than 1000 of the picked period (Last 5 years by Day) shows the next larger one that fits;
    your pick stays remembered. Periods are in this computer's time zone: the page sends the zone with each ask, and the axis, tooltip and
    table show local dates, never an ISO or UTC time. A core without the method shows no chart. The same chart is
    the cloud's `<yawble-work-chart>` widget ([work-chart-widget.md](work-chart-widget.md)).
  - **Columns**: **Status** (an icon and a word: Running, Needs you, Waiting (for a slot, the lease or a wake-up),
    Idle (its tooltip counts down to its expiry), Stopped, Completed, Closed, Expired; a deliverable someone is working
    breathes gently, and holds still when the system asks for reduced motion); **Deliverable** (#id and the clean title: a dispatched item's own
    title); **Item** (the backlog label, a link to the Backlog with that item selected, an archived one in the
    archive; "—" when it was not dispatched from the backlog); **Team**; **Who** (the faces of the members working it
    now, then its owner); **Elapsed** (the overall time, ticking while open; it and the timeline icon beside it open
    the Timeline dialog; under it a thin bar of where the time went, in the Timeline's colours, named on hover);
    **Last activity**.
  - **Order**: every deliverable, whatever its status, the newest activity first. Click a header to sort by that column;
    again to reverse; the sort is remembered.
  - **The pane** (click a row, or Enter; Esc closes it; up and down arrows move the selection): the status, #id,
    title, item link, team (Open team, Its board); the item's spec (a few lines, **Show all**); the cards by lane, each
    with its member, status and own time (a card opens in the board's card panel); the last messages newest first
    (commit IDs are links); the overall time with its breakdown and a **Timeline** button.
  - **Actions** in the pane, each asked in the app's confirm dialog: **Nudge** (nobody is working it), **Extend** (it
    will expire), **Stop** (what runs in it) and **Close**. A Workgroup Visitor sees none of them.
  - A new deliverable's row eases in; a deliverable that completes turns its mark into a check. With no deliverable yet, a
    short note and a button to the Backlog; with none that matches the filters, "No deliverables that match" and **Clear
    filters**.
  - On a phone the list comes first and an opened deliverable takes the page (**← Deliverables** goes back). Through the
    Cloud Link a Workgroup Visitor sees the page read-only; the item link and the spec show only when the viewer may read the
    backlog.
  - The Deliverables dialog and a team tile's deliverables show each deliverable's item label as the same link, and a
    deliverable node's panel on the Monitor names its backlog item.
  - Time only: no tokens or cost.
- **Work statistics** (the core's `stats.workSeries`, read only): the deliverables, agent time and script time of the
  Deliverables page's filter, per period, for a chart.
  - Asked with `{ filter, bucket, from, to, tz }`. **filter** is exactly what `deliverables.list` takes (team, text,
    state, goal, retros), read by the same code: the series counts exactly the deliverables the list shows, without the
    list's row cap. **bucket** is `day`, `week`, `month`, `quarter` or `year`; left out, the range picks it (a day up to
    30 days, a week up to about six months, a month up to two years, else a quarter). **from** and **to** are a date
    (`2026-11-01`: that day; as **to**, the whole day) or an ISO time with its offset. **tz** is an IANA zone
    (`Europe/London`); left out, this computer's. On Windows the core finds IANA zones through a table it carries
    (`core/src/Yawble.Core/Stats/iana-windows-zones.tsv`), since it runs without ICU.
  - Each bucket starts at local midnight in that zone (a week on Monday, a quarter on 1 January, April, July or
    October) and is given as a UTC instant, so computers asked with the same zone return the same starts and the cloud
    adds them up per start. A DST day is 23 or 25 hours. Periods with nothing in them are there, as zeros.
  - Each bucket is `{ start, deliverables, agentMs, scriptMs, busyMs, agents, peakAgents }`. **start**: the UTC
    instant above. **deliverables** `{ open, completed, closed }`: each deliverable in every bucket it was open in or
    ended in; in the bucket it ended in by how it ended (closed also counts expired), before that as open.
    **agentMs**: its agents' runs added up (a run across a boundary is split, one still running counts up to now; a
    script's member and interactive sessions are not agent time). **scriptMs**: script runs but Test runs, also split
    and up to now; a run a tell started counts with the deliverable it ran in (when the filter keeps it), any other
    with its team (when the filter's team, or all teams, includes it). The last three come from the same agent runs as
    agentMs, each clipped to the local bucket: **busyMs** is the clock time at least one of them was going (their
    union: two runs over the same hour count 1 hour), at most the bucket's real length (23 or 25 hours on a DST day)
    and at most agentMs; **agents** the distinct members with a run in it; **peakAgents** the most runs going at one
    moment (a run ending as another starts does not overlap it).
  - A team that moved to another computer and came back counts once. Its old copy here has to be deleted before it can come
    back, and that copy's deliverables and host runs stay in the log: one of them is not counted when the team has the
    same one itself (the same key, below), and the team's own says when it ended. The Deliverables page, its counts and the
    completed-today number leave such a deliverable out in the same way, and so do the Goals page's counts. A question
    that was open at the move is asked once: the one in the team's own deliverable. What a deleted team left still counts when no
    team came back with it, or when another team has its name.
  - A bad bucket, date, zone or filter, from after to, or more than 1,000 buckets is a bad-request error.
  - Three optional parameters are for a caller that adds up several computers, since two of them hold the same team
    after a move or an import of a team file. Left out or null, the answer is as above.
    - **teams** `true` adds `teams`: `[{ uid, movedAway, arrived }]`, every team with work in the buckets' range,
      archived ones too. **movedAway**: the team is archived here because this computer moved it to another one.
      **arrived**: when the team was imported here (UTC), or null when that is not known: an import leaves its time
      only beside the team's backlog items, so a team that had none then, a team imported as a copy and a team made
      here all have null.
    - **rows** `[uid, ...]` adds `rows`: for each of these teams that is here `{ team, deliverables: [[key, endMs]],
      runs: [[key, memberKey, startMs, endMs]], scripts: [[key, endMs]], hosts: [[key, endMs]] }`, its work that
      touches the buckets' range (from the first bucket's start to the last one's end, which can be wider than from and
      to). Times are Unix milliseconds; null means not ended. A deliverable's endMs is when it was ended; an expired one
      still counts in the buckets up to its last activity, which is earlier. More than 50,000 rows in all: no `rows`,
      but `rowsTooMany: true`.
    - **except** `{ uid: { deliverables, runs, scripts, hosts } }`, each a list of keys, gives the buckets without
      exactly those pieces. Each list stands alone: leaving out a deliverable does not leave out its runs. Uids and keys
      not known here are ignored. It does not change `teams` and `rows`.
    - A **key** is the same on every computer that holds the piece, and says nothing about it: a hash of the team's uid,
      the kind, the piece's number in the team and when it began. Work done later in two copies of a team has different
      keys, even under the same number. A team **imported as a copy** is a new team with its own uid, so none of its
      keys match the original's.
  - Over the Cloud Link every viewer reads it, a Workgroup Visitor too, as a Workgroup Visitor reads the Deliverables
    page. Reading them is not in the audit log.
- **Documents**: each team has a shared documents folder for reports, specs and plans. The list shows each entry's
  size and when it was last modified.
  - Every member reads and writes it as plain files.
  - You can browse, read, edit, upload (up to 25 MB), rename and delete there.
  - **New file** and **New folder** open a dialog ("New file" / "New folder") with one name field, which has the
    focus, and Cancel and Create. Cancel, Escape or the close button make nothing; a name that cannot be made keeps
    the dialog open with the reason in it. A new file with no extension gets `.md` and opens for editing. **Rename**
    stays a box above the list, filled with the entry's name.
  - An open file has one menu button (☰) in its preview: **Edit**, **View source** (HTML), **Open with default
    program** and **Move to Backlog**.
  - An **HTML** document is shown formatted. It runs no script and loads nothing from the network, so a page that
    draws itself with script looks empty there; **View source** shows its text.
  - **Open with default program** (the desktop window only) opens the file with the program this computer uses for
    its type: an HTML file in your browser, a PDF in your PDF reader. A file that would run as a program or a script
    (`.exe`, `.cmd`, `.ps1`, a shortcut, a file with no extension) is shown in its folder and not opened.
  - **Move to Backlog** (in a text document's menu) opens the **Move to Backlog** dialog: it asks whether to move
    the document and has a required **Type** select (Fix, Feature, Infrastructure, Research or Other, each with its
    meaning listed; none is picked for you). Its **Move to Backlog** button is enabled once a type is picked. The
    document then becomes a backlog item of that type for that team and leaves the team's documents; the dialog and
    the preview close and a note "Moved to the backlog as B…" links to the item in the Backlog. A refused move keeps
    the dialog open with the reason and the document unchanged. Cancel, Escape or the close button moves nothing. A
    Workgroup Visitor can't use it.

## Monitor

- A live wall of every team. **Nodes**: each team is a hub in its own colour; its members orbit it as discs with
  their face and a state ring (running turns, waiting creeps round, blocked, needs you and failed throb, idle is a
  thin line). The Manager wears an outer ring with ticks; queued instructions orbit a member as small dots.
- **Deliverable nodes**: each open deliverable is a small node tied by dashed lines to the members working it (to its team
  while nobody is on it). It flashes green and drifts away when it completes, fades with a cross when it is closed,
  and shows a "!" while it is blocked. Its mark and colour are its Deliverables page status (a question mark for Needs
  you, two linked steps for Running, an hourglass for Waiting, a pause for Idle, a square for Stopped); the hover, the
  legend and the screen reader's list use the page's words, and say **Unknown** for an open deliverable from an older
  core that sends no status (its node keeps the mark it always had). Under it, its number and title ("#3848 Remote UI: xterm's link…"), cut to
  30 characters, with a backlog deliverable's "Backlog item " left out; hover it for the whole title, click it to open the
  deliverable. The label is never smaller than 8 px on screen and dims with its team. When the window is phone-wide
  (under 760 px) and the wall is zoomed out, it shows only "#3848". A desktop window always shows the title, even
  when the sidebar and Activity leave the wall narrow. Labels never cover each other, a member's disc or name, a
  team's name pill, or any team's code map (its folders, folder names and files). A deliverable square drawn on its
  team's map stays on top and takes the hover and the click.
  Where a label has no room, it moves above its node or off to one side. With no room there either, it shrinks to
  "#3848", or it is left out and the hover still gives the title. Blocked and running deliverables go first, then the
  newest. There is no Deliverables panel on the wall.
- **Rhythm**: each member shows its recent tool steps rising off it and what it is doing now; a busier member pulses
  faster, a command or test run shows a ring filling while it runs, then a green or red burst by its exit code when
  that is known, and thinking shimmers softly.
- **Cards**: a Manager's instruction flies to the member with its card number (#373). The hand-back returns along the
  same line with a ✓, or a ✗ when the run failed or was blocked.
- **You node**: at the edge of the wall. Questions, approvals and network or tool asks that wait for you fly to it,
  and it glows with their count until they are answered. Click it to open the Kanban board (every team), whose **Needs You** lane lists them.
- **Focus a team**: click a team's hub and the wall zooms to it and dims the rest; a chip under the counts names it.
  Press **Esc**, click the empty wall or the chip's **×** to see every team again. Not remembered.
- **Density** beside the camera controls: **Calm** moves only the big moments (handbacks, failures, needs you,
  commits, merges), **Normal** (the default) what the teams do without the smallest steps, **Lively** every step and
  message. Remembered. Calm also shows fewer code-map files (72 in all) and at most 3 resting commits per team.
  Reduced motion is respected at every density.
- **Sound** (the speaker beside the density): off unless you turn it on, and remembered. Then a short, quiet tone
  plays for needs you, a failure or block, a finished deliverable, a hand-back, a commit, a merge, a landing on main and
  a push, each kind at most once every 1.5 s. Steps and messages make no sound, nor does a replay.
- On a phone or in the remote view the camera, the cog and the legend share one row; the density and the sound sit
  at the top of the cog's panel, so nothing scrolls sideways at 375 px.
- **Code map**: each team has one tree round its hub, past its members: the repository, then its folders, then their
  files. It builds up over the life of a deliverable.
  - A new file pops in. An edit lights a file bright, a read lights it faint. A folder glows warmer the busier its
    files are.
  - A line runs from each member to every file it touched. A file two members touched wears a double ring. A file a
    commit confirmed wears a ring; hover a file for its path, who touched it and its commit.
  - A file leaves when every deliverable that touched it has ended, or after it has been idle for 2 minutes. It fades
    out over the last 20 seconds.
  - A large map collapses to its busiest folders, each with **+N** for the rest, and a **+N folders** node. All the
    maps together show at most 240 files, and nodes off the screen are not drawn.
- **Code events** on the wall, also listed in **Activity** and marked on the timeline:
  - **commit**: the member's changed files gather into a dot that travels along the member's spoke to the team's hub
    and rests there for a while. Hover it for the message and the short sha.
  - **merge into the team branch**: a burst along the hub's spokes.
  - **landed on main**: a larger burst.
  - **push**: a pulse that runs off the edge of the wall.
- A focused team's code map, commits and merges stay bright; the other teams' maps dim with them.
- With reduced motion nothing travels, pops or pulses: the map just updates, a commit's dot is simply at the hub, a
  comet is a still line with its label, and states are steady marks.
- Counts across the top and an **Activity** panel of messages.
- A timeline replays any moment: the map, the commits and the merges play at their times. **● Back to live** returns.
- The camera is **Auto fit**, **Fit** once, or **Pinned**. The cog beside them opens **Network forces**: link distance,
  link strength, repulsion, gravity, friction and **Team spacing** (how far apart the teams sit), each a multiplier
  (0.25× to 3×) on the wall's own layout. They apply as you drag and are remembered; **Reset** goes back to the
  defaults: distance 0.3×, strength 2.75×, repulsion 0.35×, gravity 2.4×, friction 0.45×, team spacing 1×.
- The teams sit on an oval sized so that, at team spacing 1×, the two nearest teams' clusters (members, deliverable
  nodes and their labels, and the code maps actually drawn) are close but do not overlap. A code map fans out away from
  the other teams, so only the part of it that wraps back toward a neighbour adds to the room between them.
- Under Auto fit at team spacing 1×, once the wall comes to rest it measures the clusters as drawn and slides them so
  the nearest two are about 40 px apart, the same every time the wall opens. Each team's hub stays at its place on
  the oval. Other spacings scale what was measured at 1×. Pinned, focused, or after you move the wall, nothing slides.

**Code map sources.** The app records what really reaches the team repository: each new commit a member's run brings
back (its files and whether each was added, modified, deleted or renamed), each merge into the team branch, each Merge
to main and each push to origin, with the deliverable it came from. It reads them in the team repository, never in a
member's clone. Commit diffs are the truth for a file's existence and status. Transcript steps are only the immediate,
provisional signal, and the only source for reads.

## Logs

**Logs** (in the sidebar under Monitor) is a page that shows every log the app keeps, one at a time, as a table. **Logs** in
the ☰ menu of a member's pane opens the same table as a dialog, at that member's activity.

- **Logs:**
  - **All activity**: everything that happened, by members, teams and the app, gathered from every log below, with
    every Audit entry. Its Member column is the member an entry is about; else the team, as `<Team>` (a team created,
    deleted or changed, a backlog item for it); else `app` (settings, triggers without a member, the Cloud Link,
    backups...). Every member's activity is auditable here. Audit entries keep the team and member names they were
    written with, so an entry about a team or member deleted since still says who it was about.
  - **Accountability**: **Audit** (every change made from the window, a Cloud Link viewer, the Concierge or a paired
    program; reads are not recorded), **Cloud Link**, **Tool calls**, **Approvals**, **Agent changes**, **Programs run on this computer**.
  - **Security**: **Network** and **Runs** (how each sandboxed run ended). Network is what each run's gateway
    decided: host connections allowed and refused, errors and requests answered with anything other than 2xx,
    credential problems, rate limits, and each run's first successful model request per model host (`model`, `grok`,
    `xai`, `copilot`, `codex` `.yawble.internal`) and the first after each credential problem or rate limit on that
    host. The run's other successful model requests are not rows here: they are counted in **Model usage**. Rows
    written one per model request before this are removed when the app updates by the same rule, so an old run still
    shows the success that followed a problem.
    An allowed host whose name does not resolve is logged as an `upstream-error` row with status 502, not
    `connect-denied`: only a host off the allowlist is a refusal.
    A plain-http request to a host that is not allowed (`host-denied`) and a refused HTTPS connection
    (`connect-denied`), refused again in the same run, are both counted on one row: that run's first row for the host
    (for `connect-denied`, the host and port it asked for). A host's plain-http and HTTPS refusals stay two rows. Its
    **Times** column says how many times, and in **All activity** the row's detail ends in ` (Nx)` when it counts
    more than one (` (5x)` for five). Refused paths are not folded into one row: the first few of each in a minute are
    written, and the rest are counted in one more row written at the next such refusal after the minute. The
    refusals an agent CLI makes on its own in every run (the Codex `analytics-events` and `plugins/suggested` paths
    refused with 403, and `/backend-api/ps/mcp` answered 401) are counted on one row per member, path and status for an
    hour, across that member's runs. Every other row's Times is 1.
  - **Usage**: **Model usage**, tokens per model request (`usage_events`).
  - **Agent output**: **Transcripts**.
  - **Work history**: **Team messages**, **Board history**, **Code events**, **Concierge chats**, **Script chats and
    proposals** and **Script runs**. Code events is what reached each team's repository, as the Monitor shows it
    (commits, merges into the team branch, landings, pushes, deleted branches); a deleted team's code events go with
    it. Concierge chats is the person's chats with the Concierge. Script chats and proposals is each script's chat with
    the agent that writes its code, and the scripts Managers proposed with the person's answer. Script runs has one row for each run
    of a script, test runs included: when it started, the team, the script, what started it (`trigger:<id>`, `tell`,
    `agent:<member>`, `person`, `concierge`, `program:<name>`, or `test:concierge` and `test:program:<name>` for a
    test run), what ran (a saved version, the working files or a test run), the outcome
    (`running`, `succeeded`, `failed`, `timed_out`, `stopped`, `interrupted` or `skipped`), the reason of a run that
    did not succeed, the exit code, the seconds it took and the run's number. The Team, Script, Ran and Outcome
    columns filter; the Member filter takes a script's member.
  - **Diagnostics**: what the app itself reported (`<data>/logs/`). Each entry has a time, where it came from (core or
    shell), its message, a **Level** and **Fields**:
    - The levels are error, warning, info and debug. The core gives each of its lines its level; an older line and a
      line the app writes without one (on standard error) get theirs from what they say.
    - Debug is for routine lines: a run admitted, the heavy-work lease held, queued for, handed on or released (a holder
      passing the 30-minute limit is a warning), each clone fetched at start-up, a Grok session check that changed nothing, a trigger that fired a
      script's member (with the script run it started), the daily prune, and the one line per push to origin (every
      branch it pushed). They are hidden unless the Level filter asks for them.
    - Fields are `key=value` pairs with the ids the line is about: `level`, `area` (`teams`, `bus`, `lease`, `grok`,
      `logs`, `link`, `doctor`...) and, where known, `team`, `member`, `deliverable`, `run`, `scriptRun`, `trigger`, `step`, `action`,
      `integration`, `status`, `ms` and `attempt`. A value with a space in it is in double quotes.
    - At start-up one line says how many clones were fetched, how many were behind and, when there are any, how many
      had nothing new and were not fetched ("start-up fetch-back: fetched 3 clones, 1 behind, 20 unchanged"). The
      clones of archived teams are not counted: they are checked and fetched before the member's next run. After that, a clone gets a line only when its state changes. A branch whose work does not merge
      cleanly is a warning. A failed push names the branch, git's exit code and the remote. A failed periodic check
      names the check and the error. When the Cloud Link connection ends, the line gives the exception, how long the
      connection lasted, which connection it was and the delay before the next one. When the cloud site closes the
      connection because it is restarting (a deploy), the line says so; the app reconnects after 1 to 3 s and keeps
      trying every 1 to 3 s while the new site starts (20 tries), then backs off as usual (1 s doubling to 30 s).
- Filters: team, member, each log's own columns, a date range, and free text across every column. The Member filter
  picks a member (that member's entries only), a team as a whole (its members' entries and the team's own), or, in All
  activity, `app` (the app's own entries only); picking one clears the others. In Diagnostics the team and member
  filters read a line's `team` and `member` fields, so a member is not matched by a namesake in another team. A line
  without fields matches when it names both the member and its team. All activity and Diagnostics also have a **Level**
  column and a **Level** filter: every level but debug (the default), one level, or all of them, debug included
  (`logs.query` `level`: `default`, `error`, `warning`, `info`, `debug` or `all`). An All activity entry has the level
  the live tail gives it: a team message by its type (failed is an error; blocked and a decision asked are warnings),
  a run by how it ended, any other by what it says. The other logs have no levels and no Level filter. Every column sorts either way. Pages load as the table scrolls; a row opens to show every field. The line above the table says how many entries match and how many are shown; a list longer than 10,000 entries says `10,000+`, and its exact length once its end is shown.
- **Prune…** deletes a log's entries older than a chosen age, or all of them. It first says how many entries and files
  go, their date range, and what is lost, and deletes only after **Delete**. Approvals still waiting for an answer are
  never pruned, and an answered one is kept by when it was answered. Pruning Approvals also removes answered host tool
  requests (installed, or Not now) with their history, and answered folder requests with their events (Approvals
  lists folder requests too). A folder request still waiting is never pruned. A tool request still waiting or installing, a tool's Not now
  from the last 24 hours (for the team and that tool under any of its names, such as dotnet-sdk-10 and dotnet-sdk-lts),
  and a host denial from the last 24 hours are kept even when pruning all of it, so the 24-hour quiet holds. Team
  messages lose whole deliverables that ended before the chosen age, with their runs: such a deliverable leaves the
  Deliverables page, the team page and its goal, and the Monitor's history starts after it. A deliverable still open,
  one with a question not answered, a card of it still on the board, a backlog item in the list that was given to it,
  anything a member or the board has not read yet, and each member's newest report and newest run are never pruned.
  App events (messages of no deliverable) older than the age go too. One prune takes at most 500 deliverables, oldest
  first; the daily sweep takes the rest on later days. Board history loses the lines of cards in Done older than the
  age; a card in Done, cleared or not, that has not changed and has no line newer than the age goes whole, with its
  time accounting, retries and hosts, unless its deliverable is still open or a goal or a backlog item in the list
  points to that deliverable. A card on the board keeps all of its history. A card in Done also loses its time accounting lines older than the age, all but
  its newest state, so its time and its deliverable's count only what is newer. Backlog items archived before the age go with Board history, with the record of
  their dispatches. Script runs lose their ended runs older than the chosen age, with each run's output and
  result; a team's newest 20 ended runs of each script and a run still going are never pruned, and a script's runs
  all go when the script is deleted, as a team's runs of it do when it is disabled on the team. A run that is gone is said to be gone where its number is asked for (the script's page,
  `script_result`, `script_run_get`). Agent changes lose the changes older than the age, but each agent's newest
  change stays however old; nothing else can delete or change the log.
- Pruning Runs also removes ended terminal sessions older than the age; a session still going is never pruned.
  Code events go by when the app recorded them. Concierge chats lose whole chats with nothing newer than the age, with
  their folder (never through a link, and not while another chat that stays has the same folder); the newest chat and
  a chat with a watch still active are never pruned, and an ended watch goes by when it ended. Script chats and
  proposals lose old chat turns, but each script keeps its newest message from the person and from the agent and a
  turn Undo can still take back; a proposal waiting, one answered Never, and the newest proposal of each name in a team
  are never pruned.
- **Retention…** sets how long each log is kept (or forever). Once a day the app deletes what is older. Defaults: a
  year for accountability, security, usage and work history (Team messages, Board history, Code events, Concierge
  chats, Script chats and proposals), 30 days for transcripts
  and script runs, 14 days for diagnostics. Only All activity has no retention of its own: it is read from the other logs.
  When a day's sweep deletes many rows (10,000, or a tenth of a large file left free), the database file is made
  smaller: at once, a few MB at a time between the app's own writes, once the file is incremental; otherwise at the
  next start (with a recent backup), which also makes the file incremental.
- Rows are redacted when they are read: known secrets and token-shaped text show as `[redacted]`. The Logs page, `logs.query` over the Cloud Link and the live tail all use the
  same redaction, so a row reads the same everywhere.
- **Tool calls** keeps, for every integration (web APIs, websites, Email, MCP servers and CLIs such as gh and az), the
  action, the argument names and only the argument values that are not message content: a body, message, subject or
  title (or a CLI's `--body`, `--title`, `-m`...) keeps only its length, a long or multi-line value keeps only its
  length, and a phone number keeps only its last 4 digits (`...0001`). Rows written before this are not rewritten.
- Over the Cloud Link every viewer can read the logs. A viewer with full access can also preview a prune, prune and
  change retention, as in the window; a Workgroup Visitor cannot (even the preview is refused).
- A Cloud Link viewer can tail the logs live (`logs.tail`): new entries are pushed as they are written, filtered on
  this computer by level (warnings, errors and deliverable events by default, everything but debug with `all`, or
  everything with `debug`), team and member, and
  redacted as above. It stops when the viewer stops it or disconnects.

## Repositories and git

- Each team has a team repository on this computer: a folder you pick, a clone of an address, or one the app makes.
- A team can have several repositories, each with a base branch and an optional name members see.
- Each member works in its own local clone on its own branch, `members/<team>/<name>`, for example
  `members/yawble-engineering-team/developerines`. The Manager's branch is `team/<team>`. `<team>` is the same team
  slug in both, so two teams on one repository with same-named members never push to the same branch.
- Claude Code members have AI attribution turned off in their settings. For every agent, the app refuses to fetch back (or merge) commits that carry an AI attribution trailer (a line starting with `Co-Authored-By:` naming an AI vendor, model or tool, `Claude-Session:`, or "Generated with" an AI tool), tells the member to amend its own unpushed commits, and never rewrites them.
- A member whose clone is still on an older `members/<name>` branch moves to `members/<team>/<name>` at its next
  start, with its commits: the app creates the new branch at the old one's commit and pushes it. The old branch on
  origin is left for you to delete in the Git dialog, where it is listed as old.
- Git cannot hold a branch `members/<x>` beside branches `members/<x>/...`. So an old `members/<x>` branch whose
  name is a team's slug (for example another team's member `members/docs` and a team named Docs) blocks that team's
  `members/<slug>/<member>` branches. Before a member branch is made or pushed, the app looks for such a branch in the
  team's repositories, on origin (as of the last fetch), in the shared view and in the member's clone. The app changes
  nothing then: the member's start fails with a plain message naming the branch, the repository it is in, and what to
  do. Nothing is deleted for you, and another team's branches are never touched. An old-style member that cannot move
  because of such a branch stays on its old branch and keeps working there. At a run's end, a branch that such a branch
  on origin blocks is not pushed, and the push report says why instead of git's error.
- When a member is still on the blocking branch (its old `members/<name>`, of this team or of another team on the same
  repository), the message says whose it is: that member's next start moves it to `members/<its team>/<name>`, which
  frees the name, so start that member first. Such a branch is never deleted from the Git dialog, which is also true
  for any branch another team's member is on.
- A member named like its own team's slug (member Docs of team Docs on `members/docs`) moves through its old branch at
  its next start: the branch is renamed to `members/docs/docs` here and in its clone (the old one cannot be kept beside
  it), and at that run's end origin's old `members/docs` is replaced by the new branch when the new one holds all its
  commits. If origin refuses that, the push report says so.
- The Git dialog lists a blocking branch in its own section, with the repository and whether it is here or on origin.
  **Delete…** goes through the same plan-then-Delete as any other branch; for a branch a member is still on there is no
  Delete, and the section says which member's next start moves it.
- Clones have no remote and no credential helper. After each run the app cleans the clone's git config and fetches
  the member's branch into the team repository. It never runs git inside a clone an agent used.
- When a run finishes but its branch cannot be brought in (it does not merge cleanly, a commit message is refused, a
  file error), the member's card says **Work not brought in** with the reason, and the Manager is told the same. The
  work stays in the member's clone.
- When the team repository has an origin, branches are pushed with your own git setup at each run's end. Pushes are
  never forced. The origin can be on any git host, or there can be none: a team repository with no origin keeps
  every branch on this computer.
- **Team settings > Repositories** says when the main repository or a writable one has no address: the team can commit in
  it, but cannot fetch, push or open pull requests. That is not a fault: a repository the app made has none. To give it
  one, type it under **Address** (already filled in when the app has one to suggest) and press **Set address**; nothing
  is sent before that. The repository's block then says whether the address answered, with the reason when it did not
  (the address stays set). A refused address shows why, and what you typed stays.
- When origin refuses a branch, the Manager's message about the ended run says why, for each refused branch: it was
  rewritten after it was pushed, GitHub's push protection found something shaped like a secret in a commit (with the
  commit and the file and line GitHub names, never the value or the link that allows it), or another rule of the
  repository, in the repository's own short words. The other branches are still pushed.
- Which branches the push takes: every local branch in the team's repository that has commits origin lacks, except
  `main`, `master` and the repository's base branch. When the team works on a folder you picked, that includes your own
  branches in it. The one exception is a repository, the main one or an added writable one, whose **Pull requests**
  setting is **Never**: the app then also pushes its base branch, as a fast-forward of origin's copy only (or when
  origin has none), never forced and never when the two have diverged. Each repository goes by its own setting. What
  the team is told about an added repository's base that could not be brought in starts with the repository's name.
- A team's own branches (`team/<team>`, `members/<team>/<name>`) are deleted on origin once their work is all in
  origin's base branch: right after **Merge**, and at a run's end when the merge happened somewhere else (a pull
  request merged on the host). They stay in the team repository and the members' clones, are not pushed again while
  they add nothing, and return to origin with the team's next new work. A branch with work the base lacks, another
  team's branch and the base branch are never deleted this way. The log records each deleted branch's commit.
- Everything above works with any git remote, or none: branches, fetch, sync, merge, push, delete and Tidy are plain
  git. What depends on the host is only the web links and pull requests below.
- Each repository has a **provider**, detected from its origin: GitHub, GitLab (gitlab.com, or a host with "gitlab" in
  its name), Bitbucket, Azure DevOps (dev.azure.com, `<org>.visualstudio.com`, ssh.dev.azure.com), Gitea (also Forgejo
  and codeberg.org), or none (plain git: any other host, a local folder, or no origin). https, ssh and `git@host:`
  addresses all work.
- **Team settings > Repositories** shows each repository's detected provider. You can override it with **Provider**, and
  set a **Link pattern** for a self-hosted or unknown host, then **Save**. The pattern is one or more address templates
  separated by spaces. Each template is used for the link whose placeholders it holds exactly:

  | Link | Placeholders |
  | --- | --- |
  | commit | `{commit}` |
  | branch | `{branch}` |
  | file at a commit | `{commit}` and `{file}` |
  | compare | `{from}` and `{to}` |
  | pull request | `{pr}` |

  `{base}` (the repository's web address) and `{path}` (its owner/name path) may appear in any template. For example
  `https://git.example.com/{path}/commit/{commit} https://git.example.com/{path}/src/{branch}` gives commit and branch
  links. With no provider (none: detected or chosen), the other kinds get none. On a provider's host (detected or
  chosen) a pattern replaces only the kinds it covers and the other kinds keep the provider's own links: with a GitHub
  origin and a commit-only pattern, a pull request still links to GitHub's `/pull/<n>`. **As detected** and a blank
  pattern go back to detection.
- **Team settings > Repositories > Pull requests** (the main repository and each writable one, saved as soon as you
  change it): **Open automatically after a finished deliverable** (the default) or **Never (the team merges into
  the base branch directly)**, with the repository's base branch named, for a team whose Manager merges the team branch into the base and pushes it. **Never** also makes the app bring the Manager's base branch back and push it at each run's end (see the push paragraph above).
- **A repository's address (`teams.repos`, `teams.setRepoOrigin`).** `teams.repos` gives each repository's `origin` (the
  address with any login hidden, or null) and `suggestedOrigin`: for an added repository that has no origin and was
  added from an address, that address with any user name, password or token cut; always null for the main one.
  `teams.setRepoOrigin { teamId, name?, url }` sets the address of a repository that has none (`name` absent, null or
  `main`: the main one) and answers `{ repo, reached, reason }`: `repo` is the entry as `teams.repos` shows it,
  `reached` whether the person's own git answered `ls-remote` for it (no prompt, no fetch or push, 20 seconds at
  most), `reason` why not, in plain words. Rules:
  - The address follows the one for a team's repository: https, http, ssh, `file:` or `git@host:path`; never an
    option, white space, a control character or a backslash; an address without `://` is only accepted as `git@host:path`.
  - An http(s) address with a user name, password or token (in the address, a query or a fragment) is refused, not
    cut; so is an ssh or `git@host:path` address with a query or fragment, an ssh address whose login holds anything
    but letters, digits, `.`, `_`, `+` and `-`, and a `file://` address with a user part. An ssh login name is
    allowed. The refusal, the audit and the
    log never hold the address.
  - Refusals: `invalid` (not an address, one with a credential, or no such repository), `has_origin` (the repository
    has an address already; it is never replaced), `git_failed`.
  - The address is written under the team's lock; the question to it comes after the lock is released. An address that
    does not answer stays set, with `reached` false.
- **Open on GitHub** (or GitLab, Bitbucket, Azure DevOps, Gitea; **Open in the browser** for a link pattern): the Git
  dialog links the base and team branches, the member branches, their commits (the short commit is the link), the
  conflicting files at the team branch's commit, and **Compare with** the base. A link shows only when the provider
  (or a pattern) can build it and the commit or branch is on origin. A commit not pushed yet has no link, and a
  repository with no provider and no pattern has none. Links open in your browser.
- Pull requests (merge requests on GitLab) are a hosting service's feature, not git's. The app opens, lists and merges
  them for GitHub through your `gh`, GitLab through your `glab` and Azure DevOps through your `az repos`, each installed
  and signed in on this computer. Bitbucket, Gitea and plain git have none from here. The Git dialog's **Pull
  requests** line says whether they work for the repository, and if not, why: the repository has no origin, its
  provider has no pull requests from here, or the provider's CLI is not found on this computer. The pull request is
  then left to the host's own site. Whether the CLI is signed in is not checked there: a CLI that is not signed in shows
  only when a pull request call is refused (the tool or action says so).
- git 2.38 or later is required. When it is missing, too old or not working, a banner at the top of the window says
  so, with **Download Git** and **Check again**; on Windows with winget, **Install Git** (or **Update Git**) installs
  Git for Windows for everyone on the computer, so Windows asks for permission. The app finds a git installed while it
  runs without a restart.
- **Git** on the team page: **Fetch**, **Sync now**, **Merge** (the team branch into the base branch, then pushed
  to origin), and per-member branch state. Old-style `members/<name>` branches are listed beside the member branches,
  marked old. **Delete…** on a branch first shows exactly what will be deleted, here and on origin; nothing is deleted
  until you press **Delete**. A branch whose commits are not merged is deleted only when you tick that you accept
  losing them. If the branches changed since the plan, the dialog says so and shows the new plan. By itself the app
  never forces, rebases or stashes. Two actions move a branch backwards, and each runs only after you say yes:
  realigning a member's branch to its clone, and **Start again from** the base branch (below).
- A member's work that does not merge with its synced branch waits at `refs/sandbox/fetch/<branch>` and shows as that
  member's conflict. Realign, **Start again from** and **Put the old branch back** move that branch by hand, so each
  also sets that ref (to the clone's commit, to the base commit, or removes it) and clears the member's conflict and
  the conflict text left in the member's clone row, in the same step under the team's lock; a realign that is refused or
  fails, and one that only plans, change neither. A realign of a branch already at its clone clears them too, and a
  rolled-back restart keeps them. When a realign works but git cannot set that ref, the Tidy panel shows one more line
  under "Realigned ...": the conflict notice may stay, with the reason, and Sync now tries again (`conflictNote` of the
  answer; an older core sends none). A refused push of a realign, of the Concierge's push or of landing on the base
  gives origin's own reason (a rule, push protection) and says to fetch and try again only when origin moved. **Sync now** looks at each member's clone first (never running git inside it): when
  the clone's branch no longer has the parked commit (it was reset or amended), the ref is set to the clone's tip and
  git judges again, so a reset clone's conflict goes and an amended commit that still conflicts stays, now about the
  new commit. A conflict is never dropped while the clone's branch still has the parked commit, or when the clone
  cannot be read, has no such branch or has an unfinished restart. The same holds in a writable extra repository.
  **Sync now** answers with `remaining`: one plain sentence for each member conflict it left (what clears it, or why
  the clone could not be looked at), and one when other lines of the notice stay; empty when nothing is left. The team
  branch's own conflict is in the note and not repeated there.
- **Start again from `<base>`…** (in **Tidy branches**, on every member branch, also one listed as working; not on a
  scratch branch of a clone) sets the member's branch back to the tip of the repository's base branch, and the button
  names that branch. It is for a member whose branch has gone wrong.
  - Plan, before anything changes: the old and new commit of the member's clone, of the team's copy and of origin's
    copy; the commits with no equivalent on the base branch (the newest 50 are listed, with the full count); that files
    not committed are kept in the backup only; the backup folder and its size; the other branches in the team's
    repository that still hold those commits; and **Only this computer changes** when there is no origin, pushing is
    off for the team, or origin has no copy of the branch (a restart never creates one there).
  - One yes does it. If anything the plan showed changed since, nothing is changed: the dialog shows the new plan and
    asks again. A refusal shows inside the dialog in the core's words. The core refuses when the member has a run or an
    open terminal, when the branch is the base branch, when an earlier restart of the member is not finished, when the
    clone folder is a link, when the base branch has no commit, when the branch is checked out in another folder, and
    when the team has no such member with a clone. If origin refuses the push or cannot be reached, the restart is
    rolled back and nothing is changed.
  - What it does: the member's clone folder moves into a backup, with a bundle of the old commits; the team's copy is
    set to the base tip, and so is origin's copy when origin has one and pushing is on (a push with
    `--force-with-lease` on the commit last fetched); then a new clone is made in its place.
  - The backup is the folder `data/branch-restarts/<id>` in the app's data folder (the clone folder, `old-commits.bundle`
    and `manifest.json`). A member's sandbox never gets that folder. **Backups of restarted branches** in the Tidy
    panel lists every backup with member, branch, date and size, and says why one is not finished or cannot be put
    back. A backup of a team that no longer exists says so and is listed in every team's dialog.
  - **Put the old branch back…** is the way back: the same two steps (plan, then one yes). The clone the member has now
    goes to a backup of its own first. It is refused when the backup's restart is not finished, when it was already
    put back or a delete of it failed halfway, when it no longer holds the old clone folder, when that folder is a
    link, when it holds no commit of the branch, or when the member is on another branch now. A backup of a team that no longer exists can only be deleted.
  - **Delete backup…** shows what it frees and that the old commits and the old clone folder are gone for good, then
    deletes after one yes. A finished backup can be deleted. An unfinished one can only when its team, member or
    repository no longer exists, or the member has no clone of the repository (removed and hired again); the plan then
    says it is the last copy. When such a restart had already set GitHub's copy of the branch to the base (it stopped
    after the push, or the push may have landed and GitHub is asked), the delete first moves the team's copy to the base
    commit too, so a member hired again under that name does not start from the old commits; the plan says so. When
    the restart never changed GitHub's copy (pushing was off), the team's copy still moves and the plan says only the
    team's copy on this computer moves. In every case where the team's copy is at the base or has none, the shared copy
    of the repository is refreshed too. When GitHub's copy was not changed, or the team's copy is at neither the recorded
    commit nor the base, both stay where they are; the plan says they keep the old commits only when GitHub's copy is
    known to hold them, and says what GitHub answered (the short commit, or that it has no such branch) when the push
    may have landed but GitHub is somewhere else. The words "last copy of the old commits" are left out whenever either
    copy keeps them. When GitHub cannot be asked, the delete is refused
    (`push_failed`) and nothing changes; when the team's copy cannot be moved, it is refused and the backup stays whole.
    A backup that is a link, one whose restart or restore is still open, and one that a
    restore in progress uses cannot be deleted, and an unreadable journal can be neither put back nor deleted. A delete
    that stops halfway (a file is locked) leaves the backup listed, and it can then only be deleted.
  - A restart that stops before it is finished (origin cannot be reached, a folder is locked, the app quits) is not
    finished until the app tries again: when the app starts, when the member's next run starts and when a session of
    the member is refused because of it. There is no timer. Until then the member cannot start a run or a session,
    and the branch cannot be moved, pushed or deleted.
- A banner shows when branches could not be brought up to date on their own.
- Each member's working copy has a read-only code browser.
  - It never follows a link and never shows `.git` or likely secrets.
  - After a file or folder is opened, it checks again what was actually opened, on Windows, macOS and Linux (x64 and
    arm64). The real path must still be inside the working copy, not in `.git` and not hidden. A file must have only
    one name, so a hard link is never read. A folder must be the same folder before and after it is listed.
    Otherwise it is not shown.
  - Windows does these checks with `GetFinalPathNameByHandleW` and `GetFileInformationByHandle`.
  - macOS and Linux open with `O_NOFOLLOW` and check with `fstat` (link count, device and inode). The real path comes
    from `F_GETPATH` on macOS and from `/proc/self/fd` on Linux.

## Integrations

Your CLIs (such as `gh`, `git` and `az`), local and remote MCP servers, web APIs described by OpenAPI, and websites
can be offered to teams' agents as tools. Every call runs on this computer, under rules: allowed, ask first, or off.
Calls that ask first wait for your approval. Sign-ins are Connections kept in the OS credential store, which agents
never see.

**A program on this computer.** A deploy, a release or an installer runs outside the sandbox, so an agent cannot run
it: the Concierge or a team's Manager asks you (a member asks its Manager). The request shows under the bell as
**Program to run**, in Needs you on the team's page and in the Board's **Needs You** lane. It says who asks and why
and shows exactly what runs: the program's full path, each argument, the folder, a repository script with its
branch, the time limit, and any secret by its Connection's name. You answer **Allow once**, **Always allow for this
team** or **Don't allow**. Always allow remembers the exact command and the contents of the files it names, and asks
again, saying what changed, when either changes. A script in a team repository runs only from its base branch with a
clean checkout; a file that differs from its commit only in its line endings (as git writes text files on Windows)
does not count as changed. One program runs at a time per entry and per checkout: one you allow (or run with **Run
now**, or that is always allowed) while another uses the same checkout waits its turn, saying "Allowed: waits for run
36 (test-ref-credits) to finish", and starts by itself when that one ends, however it ended. Your answer is kept
meanwhile. **Cancel** takes a waiting run out of the queue (it does not run), and so can the companion client that asked
for it; if the app restarts first, a waiting run does not run and whoever asked is told.
- **Runs at once.** An entry's **Runs at once** (1 to 16, 1 by default) lets that many of its runs start together on
  its checkout; another entry still waits for the checkout. Changing only this keeps Always allow. A host run takes no
  heavy-work lease or run memory, at any setting.
- **The same run twice.** A request for the same entry, team and values as a run that is running or waiting (a commit
  compared as its full sha, at the same checkout commit and pinned files) starts nothing: it **joins** that run, and
  everyone who asked gets its result and is woken with it ("joined run 12 (same task and values)"). A run that has
  ended answers a request on identical inputs (files, command and values) when it **passed**, or when it failed and
  **reported tests** (a passed or failed test counted, or a failing test named); nothing starts and the answer names
  the run. It does not when the failure tested nothing (no counts, only zeros or skipped tests: a server or the network
  may have been missing), when the program never reports tests (a build, a deploy), or when the run was stopped or
  timed out. The latest run decides: after a failure that tested nothing, no older run answers either, and the next
  request runs (the run cap per deliverable still applies). A request with `runAnyway` always runs.
- **An older commit.** A waiting request whose commit is an ancestor of the commit of a newer waiting or running run
  of the same entry and team, every other value equal, is **covered** by it: checked when it is asked for and again
  when its turn comes ("covered by run 12 (1a2b3c4d is an ancestor of 5e6f7a8b)"). When that run passes (exit 0), so
  does the covered request; when it fails, is stopped, cancelled or never runs, the covered request goes back in the
  queue and runs on its own for its own commit ("run 12 failed, so 1a2b3c4d runs on its own as run 10"). Nothing is
  covered across teams or entries, by other values (only commit parameters fold), or by a commit it is not an
  ancestor of.
- **Run anyway.** **Run now** and `host_task_run` (the Concierge, a companion client) take `runAnyway: true`, and so
  does a Manager's `task_run`: the run neither joins nor is covered. A member is refused ("only the person or your
  team's Manager may run a program anyway").
- `host_task_status`, the answers and the wake-ups say which run covered a request and, when it then ran on its own,
  why. What the window reads (`tasks.runs`, `tasks.list`'s `lastRun`, `tasks.run`): a run's `coveredBy`
  `{runId: number, relation: 'same' | 'ancestor', commit: string | null, coveringCommit: string | null} | null`
  (null for a run nothing covers; kept on the record once it is over) and `coverNote` (string | null, the "runs on its
  own" sentence); an entry's `runsAtOnce: number` (in `tasks.list`, on the entry and in its `def`, which `tasks.save`
  takes) and `runningRunIds`; and `tasks.runNow`'s `runAnyway: boolean`. A joined or covered request answers kind
  `queued` with its own `runId`.
- A joined or covered request that gets the covering run's result is recorded as reused from it (`reused: true`,
  `reusedFrom` that run, `durationMs: 0`, its `inputHash` and `testedCommit`; `coveredBy` stays); one that runs on its
  own is a real run with its own duration.

A program can take checked
parameters, so one entry serves every commit to test: an argument that is exactly `{commit}` (or another parameter's
name) is filled in for each run with a value that must pass its check before anything is asked or run. The place may
also stand inside a longer argument (`sha={commit}`): only that text is replaced, the argument stays one argument,
and each parameter has exactly one place. Fast-forwarding master to a verified commit is one entry, `gh api -X PATCH
repos/OWNER/REPO/git/refs/heads/master -f sha={commit} -F force=false`, with a commit parameter. A commit must
be a commit of that repository (a sha, the team's branch, a member's branch or a tag) and is passed as its full sha; a
number must be within its range; a choice must be one of its listed texts. There is no free text. Always allow covers
every value that passes; changing the command, a parameter or a file it runs asks you again. The request shows the
command with its values filled in, and each run records the values it ran with. When the Concierge asked, the
result is posted in that chat and the Concierge then says
what it means and asks for the next program of what you asked for, so several programs in turn need no message
from you between them: you answer each request. In a chat with a recorded plan (see [Concierge](#concierge)) only the
plan's own steps go on. It does so only in a chat you wrote in at this computer, and
after 16 such steps in a row it waits for you to write. An action of the Concierge that cannot simply be
undone (merging a pull request, deleting branches, archiving or deleting a team, a health fix that removes something)
waits the same way: as a request above the chat and under the bell with **Approve** and **Don't approve**, in the
window or from a Cloud Link view with full access (never for a Workgroup Visitor), with no "always" choice. Approve runs exactly what was listed, once; if what it would change moved on
since, nothing runs and the new list waits. The outcome is posted in the chat and the Concierge carries on from there.
Typing yes in the chat still works. When a program fails and its output does not show why, the
Concierge asks for one program that only reads (a log, a status) to find the cause; anything that changes something
waits for you to ask. On Windows the Azure CLI that a program's script starts writes its output as UTF-8, and the log
holds no terminal colour codes. **Settings > Integrations > Programs agents may run** lists what you allowed per team; a team's own programs are also on its **Settings > Programs** tab (the same list, for that team only). Both have
**Revoke** and **Advanced** on each entry and **Add a program yourself**. **Advanced** opens the entry's options in
a dialog; **Add a program yourself** opens the same dialog empty. Cancel or Escape closes it without saving; while
Save runs, the dialog stays open, and if Save fails, it shows the error. **Browse…** next to **Program** picks the
program with the computer's file picker (in a remote view you type its path). **Repository** offers **No repository**,
the default for a program that is not a script of a repository (such as `az`, `npm test` or a program's full path);
a script such as `scripts/deploy.ps1` gets the team's first repository until you choose. With No repository,
**Folder** is one of the team's folders, typed or picked with **Browse…**, or empty for the team's documents folder.
The fields have plain labels (**Name**, **Folder inside it**, **Arguments**, **Time limit (seconds)**, **Secret from
a Connection**, **Check afterwards (optional)**, **Ask me again if these files change (optional)**), and each has an
(i) that opens a short explanation with an example; a second click, Escape or a click elsewhere closes it, and Escape
closes only the explanation, not the dialog. A program can take a secret from a
Connection (such as `GH_TOKEN` for a release script); the value is hidden in the log and never reaches an agent. See
[Connections and integrations](connections-and-integrations.md#programs-agents-may-run).

**The limit on asks.** A team may have at most 10 requests to run a program waiting for you at once (counted over the
last hour); Settings shows the limit next to the list. A request you already answered (allowed or declined) no longer
counts, and a request from a paired companion client does not count, as you told it to ask. Past the limit, the
agent's request is refused with the limit, when it can ask again (when you answer one of them, or in how many minutes
at the latest) and that you can add the program yourself under **Add a program yourself**. A command you declined is
not asked again for 10 minutes.

## Triggers

- **⏰ Triggers** on a team's page sends an instruction to a chosen agent as a new piece of work when the trigger
  fires.
- In the Triggers dialog, **+ New trigger** and a trigger's **Edit** open the trigger in a dialog over the list (**New
  trigger**, or **Edit trigger** and its name); Save keeps it and closes that dialog, a refused save keeps it open with
  the reason. **+ New watch** under **Watches** opens the **New watch** dialog the same way.
- Kinds:
  - **Every**: an interval of at least 10 seconds.
  - **Cron**: 5 or 6 fields, with a timezone.
  - **Once**: at a set time.
  - **Folder**: when files in the team's documents or a folder on this computer change and settle. It can filter by
    file pattern. **Fire on** chooses which changes wake the agent: **Added files** (the default for a new trigger),
    **Added or changed** (a file added or changed in size), or **Any change** (added, removed or changed; folder
    triggers made before this choice keep it). A change that does not match never fires, so an agent that moves the
    files it was woken for out of the folder is not woken again. The instruction lists only the changes that fire.
  - **Event**: when an integration watch reports a new item.
- Options: **Only when the agent is idle**, **Enabled**, **Run now**.
- **Wake the Manager when a run ends**: only on a hand-back or failure (the default), every time, or never.
- A trigger aimed at a script's member takes no instruction and wakes no Manager: each fire runs the script's saved
  version with the fire's details as its trigger (see [Scripts](#scripts)).

## Scripts

A script is a folder of JavaScript files that stands by itself: a deterministic workflow, which runs known steps the
same way every time, and works with the team's agents and integrations. A team uses a script once the script is enabled on
the team; any number of teams can use the same script, and a script can be used by no team while it is being written.
Node.js runs a script inside the sandbox of the team it runs as, under the same policy as that team's agents. If the
steps are known and repeat, make it a script; if it needs judgment, give it to an agent. A script can ask an agent for
the part that needs judgment.

Scripts need Node.js 22 or later; the app does not ship it. A run is refused with "Scripts need Node.js 22 or later"
when none is found, or with the version it found when that is older. Where the app looks, and what a run may read:
- **Windows**: the folder of the first `node.exe` on PATH, on the run's PATH and read-only.
- **Linux**: a system Node.js in `/usr/local/bin`, `/usr/bin` or `/bin` first. In `/usr/bin` or `/bin` nothing is granted
  (every run reads these; it may really be `nodejs` or `node-22` behind a `node` link there). The sandbox does not mount
  `/usr/local`, so a `/usr/local/bin/node` is granted as that file and `/usr/local/lib/node_modules` (never `/usr/local`),
  and a `node` link in `/usr/local/bin` to a differently named program is skipped. A `node` link in a system folder that
  goes into the home is granted like a per-user install. Without one of 22 or later: the app's PATH, then a per-user install: `~/.local/bin`, `~/.local/node/bin`,
  nvm (`~/.nvm/versions/node/*/bin`), Volta (`~/.volta/tools/image/node/*/bin`; its `~/.volta/bin` shim is skipped)
  and fnm (`node-versions/*/installation/bin` under `$FNM_DIR`, `~/.local/share/fnm` or `~/.fnm`), newest version first, after
  links. Its real `bin` folder goes on the run's PATH and its own install folder is granted read-only (for example
  `~/.local/node`), never the home folder, `~/.local`, `~/.nvm` or the app's own folder.
- **macOS**: the app's PATH, `/etc/paths`, `/etc/paths.d`, `/opt/homebrew/bin` and `/usr/local/bin`. A Homebrew
  Node.js's keg (and its libraries' kegs) is granted read-only, with each `<prefix>/opt/<formula>` link its libraries
  are loaded through, granted as the link itself (never `<prefix>/opt` or the prefix). When it loads OpenSSL
  (`openssl@3`), it also gets OpenSSL's config folder `<prefix>/etc/openssl@3` and the folder its `cert.pem` link leads
  to (`<prefix>/etc/ca-certificates`), only inside the prefix. `<prefix>` is `/opt/homebrew`, or `/usr/local` on Intel
  (never `/usr/local` itself). A nodejs.org one is granted as `/usr/local/bin/node` and `/usr/local/lib/node_modules`.

- **A script, and the teams that use it.**
  - **The script** is its files, its saved versions with who saved each, its breakpoints and its own Concierge's
    chat. There is one of each, whichever teams use it. Every team that uses a script runs the same saved version:
    the last one saved.
  - **A team's use of it** is the team's own: the script's member on that team, the setting values, the timeout
    and the most tells per run, the triggers, the saved values, the script's data folder, the list of runs and the
    reports. Two teams' runs of one script never see each other's values, folders or runs.
  - **The script's member pane** on the team's page shows how the last run went and, under it, the newest five lines
    the runs reported (`report()`), newest first, each with its time; a Test run's line says so. A run that reports
    nothing leaves those lines as they are, so a script that checks every few minutes shows what it last did, not
    each check. The team keeps its newest 50 reports. A Cloud Link viewer sees the same pane.
  - **A run is always one team's.** It runs in that team's sandbox with that team's folders, network list,
    integrations and environment. Two teams can run the same script at the same time.
  - **Unassigned** is a script no team uses yet. You can edit, check and save it. It cannot run until it is enabled
    on a team.
- **Enabling a script on a team** gives the team a member for the script (the member has the script's name; a team
  cannot have two members of one name). There are two places for it, and they do the same thing:
  - **Team settings > Scripts** lists every script with a switch. On: the team uses the script.
  - **Teams…** in a script's **⋯** menu on the Scripts page lists every team with a switch.
  - Enabling is refused, with the names, when the script's `script.json` lists an integration the team does not
    have (the saved version's `script.json`; the working file's before the first Save).
  - **Disabling** asks once. It removes the team's member for the script with its triggers, its setting values, its
    saved values and its runs on that team. The member's data folder stays on disk. The script itself and the other
    teams that use it are not changed. While the script is running on the team it cannot be disabled there: stop the run first.
  - A team that is deleted takes its use of each script with it. The scripts stay, unless you tick the box in the
    team's Delete question to delete the ones only that team uses.
- **Node.js** is your own install (version 22 or later), like git. A run without it fails with that reason; the
  Scripts page and the editor work without it.
- **The Scripts page** (sidebar) lists every script with the teams that use it (or **Unassigned**) and how the last
  run went.
  - Scripts with the same name (ignoring case) also show their key, such as `sorter-2`, so you can tell them apart. An
    imported copy of a team brings such scripts.
  - **New script** and **Import…** each open a dialog. Cancel, Escape or the close button closes it without making
    anything; if making the script fails, the dialog stays open with the error.
  - **New script** asks for a name, what it does, the team and what to start from: **Describe it**, a blank script, or a starter
    (watch a folder, poll a page, ask an agent about each new item, a daily report). The team list has
    **Unassigned**: with a team the script is made and enabled on it in one step; with Unassigned no team uses it
    yet. A starter declares the settings it reads; set them in the script's Settings. With **Describe it** you type
    what the script should do: the script opens in the designer and its Concierge writes it from your description.
  - **Import…** makes a new script from an exported script file, enabled on the team you pick or Unassigned; picking
    the file imports it. It
    arrives as working files, not saved: nothing runs it until you read it and press Save, and Save checks it like
    any other script.
- **A script's tile** on a team's page shows that team's last run of it, names the other teams that use it, and
  opens it on the Scripts page as that team.
- **A script is not counted as an agent.** A team's counts say its agents, and the scripts enabled on it apart when
  it has any ("3 agents · 1 script"), in the Teams list, in what the Concierge reads and in the cloud site's summary.
- **The designer** opens when you pick a script: its files on the left, the open file in the middle, the run's output
  below it, and the script's own Concierge on the right (the pane headed **Concierge**; this page calls it the
  code concierge where it must be told from the app's Concierge). The header has **← Scripts**, the script's name, the teams that use it (or **Unassigned**), **Run as**, **Run**, **Debug**, **Stop**,
  **History**, **Save** and a **⋯** menu with **Settings**, **Teams…**, **Duplicate**, **Export** and **Delete**.
  The header says when the script is not saved yet, has unsaved changes, is running, or is paused and where.
  - **Run as** picks the team the designer works as when more than one team uses the script: Run and Debug run as
    that team, and Settings, the output and the list of runs are that team's. The pick is remembered for the script.
    With one team there is nothing to pick and it is not shown.
  - **An Unassigned script** has Run, Debug and Settings turned off, and a line that says to enable it on a team
    first, with a link to **Teams…**. Everything else works: the files, Save, History, its Concierge.
  - **Discard changes** (beside "unsaved changes", for a script that has a saved version) asks once, then puts the
    working files back as the saved version: every change since the last Save is lost, files added since included.
  - **Coming back**: leave the page while a script has unsaved changes and the Scripts place opens that script
    again; with no unsaved changes, or after **← Scripts**, it opens the list.
  - **The panes' widths**: drag the gap beside the files list or the code concierge to make that pane wider or
    narrower (or focus it and use the arrow keys); double-click it for the default width. The widths are remembered,
    and each of the three panes can be made as narrow as a sliver or nearly as wide as the page.
  - **Files** are a tree with folders. The buttons above it make a new file or a new folder and upload text files
    (up to 1 MB each, at most 500 files); each row has Rename and Delete. A run and the code concierge are given every
    file and folder, however many folders the script has; a script's folder that holds more than 20,000 files and
    folders together is not listed, run or copied, and the error says so. **New file** and **New folder** open a dialog
    ("New file" / "New folder") with one path field, which has the focus, and Cancel and Add file / Add folder; Cancel,
    Escape or the close button make nothing, and a path that cannot be made (one already there, say) keeps the dialog
    open with the reason in it. A new file's path starts in the folder of the open file, and an upload goes there.
    Rename edits the row's path in place; renaming to a path in another folder moves the file.
  - **The editor** colours JavaScript and JSON, numbers the lines and finds text with Ctrl+F (Cmd+F on a Mac). What
    you type is written to the script's working files as you go. **Tab** indents the line or the selected lines and
    **Shift+Tab** outdents them; to leave the editor with the keyboard, press **Esc** and then Tab.
  - **When someone else changes the open file** (the Concierge, the code concierge, or the same script open in
    another window), the editor notices. With nothing of yours unwritten it shows the file as it is now. With
    something you typed that is not written yet it writes nothing and asks: **Reload the file** shows it as it is
    now and drops what you typed since; **Overwrite it** writes what your editor shows over it. Save, Run,
    opening another file and a message to the code concierge wait for that choice: the code concierge's Send is
    off and a line above its box says to choose first.
  - **`script.json` opens as a form**: the name, what the script does, the main file, what may start it, the
    settings it declares (name, type, label, default) and the integrations it calls, each picked from a list of
    the app's web APIs and mailboxes. **Edit as text** shows the
    file itself.
  - **Save** checks the files and saves them as a version, which every team that uses the script runs from then
    on. It refuses a JavaScript file that does not parse, a `script.json` that does not read and a main file that is
    not there, each with a link to its file and line; the editor marks the line. Every version records who saved it
    and from where.
    - **A save that would break a team** is not made. When the script now names an integration that a team using it
      does not have, a dialog lists those teams and what each lacks, and offers **Cancel** or **Save and disable on**
      those teams. Cancel saves nothing; then give the team the integration, or take it out of the script. Save and
      disable disables the script on those teams first (as Disabling above), then saves. A save never leaves a team
      using a version it cannot run.
  - **History** lists the saved versions, newest first: when, who saved it and from where (at this computer, or from
    the cloud view), and which files changed. **Restore** asks first, then puts the working files back as that
    version. It changes the working files only: the saved version stays what runs until you press Save.
  - **Run** runs the working files for real, as the Run as team. **Stop** ends a going run. The first time a script
    is run for real on a team, Run asks once and says it plainly: every tell is sent and every integration call
    happens. Once the script ran for real on that team (from the designer, a trigger or a tell), Run starts at once.
  - **A test run** is a run with tells, host tasks (programs on this computer) and integration calls that change something simulated; what the
    script itself writes to files or runs as commands is real. The script's own Concierge tries its changes this way,
    the app's Concierge tries a script this way when you ask it to, and a paired program can too (see below); the
    designer itself starts only real runs. A test run is in the output's list of runs of the team it ran as, marked
    `test run`, and its line says who started it ("Test run by the script's Concierge", "Test run by the
    Concierge"). It does not count as the script's first real run.
  - **Breakpoints**: click left of a line's number in a JavaScript file to set a breakpoint on that line, and again
    to clear it; **F9** does the same for the line the cursor is on. A breakpoint moves with its line as you type.
    - Breakpoints are kept with the script in the app, not in its files or its saved versions. They follow a file
      that is renamed and go with one that is deleted. A script keeps at most 200.
    - A breakpoint on a line that cannot hold one (a blank line, a comment, an `import`) moves to the next line that
      can when a Debug run starts, and stays there.
    - Only a Debug run stops at them. Run, a test run, a trigger, a tell, an agent and the Concierge never do, and a
      `debugger` statement does nothing in those runs.
  - **Debug** runs the working files and stops at the breakpoints. It is a run for real, like Run, and asks once
    before a script's first real run.
    - **When the run pauses** the editor opens the file and marks the line, the header says where, and a panel
      opens under the editor.
    - **Call stack** lists the script's own functions, innermost first. Frames inside Node.js and the Yawble module
      are folded into one row. Click a frame to see its line and its variables.
    - **Variables** shows the selected frame's local, closure and module variables. An object opens one level at a
      time.
    - **Expression** evaluates what you type in the selected frame and keeps the answers, newest first.
    - **Continue** (F5) runs to the next breakpoint or the end. **Step over** (F10) runs the line. **Step into**
      (F11) goes into a function of the script the line calls. **Step out** (Shift+F11) runs to where the current
      function returns. **Stop** ends the run at once. A step never stops inside Node.js or the Yawble module.
    - **An uncaught error** pauses the run before it fails, on the line that threw, with the variables as they were
      at the throw. Continue lets the run fail. An error the script catches does not pause it.
    - **A `debugger` statement** pauses a Debug run like a breakpoint.
    - **Time**: the time a run is paused does not count toward the script's timeout. A run left paused for 30
      minutes with nothing done is stopped, and its reason says so.
    - **What a paused run holds**: its place among the script runs, the heavy-work lease if it took it, and any
      tell or approval it waits for. The panel lists them. The heavy-work lease still goes to the next in line after
      its own 30 minutes.
    - A breakpoint set or cleared while the run goes applies at once.
    - Closing the app ends a Debug run; it is not started again.
    - Debug needs a Node.js with its built-in inspector. A Debug run on one without it fails with that reason; it
      never runs the script without breakpoints.
    - Breakpoints and Debug are in the app's own window, and over the Cloud Link for a viewer with full access. A
      Workgroup Visitor sees the breakpoints, that the run is paused and on which line; it cannot set breakpoints, start a Debug run, step or read the values.
    - Where the editor is the plain text box, there are no breakpoints.
  - **The output** arrives as the script prints. A failed run names its error, with a link to the file and line. A
    list shows earlier runs. An ended run is deleted, with its output, once it is older than 30 days (the Script runs
    retention in Logs sets another age, or forever); a team's newest 20 ended runs of a script always stay. Drag the bar between the editor and the output to resize it.
  - **Settings** holds the Run as team's value for each setting the script declares, a timeout in minutes (empty:
    none) and the most tells one run may send. Each team that uses the script has its own.
  - **Teams…** lists every team with a switch that says whether it uses the script (see Enabling above).
  - **Duplicate** makes a new, separate script from this one's saved version (its working files when it was never
    saved), with the name you give it, Unassigned or enabled on a team you pick. Nothing links the two afterwards.
    It is saved at once when its files check; a duplicate that names an integration its team does not have stays as
    working files, not saved, and the page says what is missing. To use the same script on another team, enable it
    there instead.
  - **Delete** removes the script with its files, its versions and its chat, and every team's use of it. The
    question names the teams that use it, and the script's key when another script has the same name.
  - **Export** saves the saved version as one `.yawble-script.json` file, without its history. Files that are not
    text are left out, and the page names them.
  - **Concierge**, the pane on the right, is the code concierge: a chat about the open script with an agent you pick. Ask it to build the script, fix
    an error or change how it works; it edits the script's files for you.
    - **The agent** is one of the agent CLIs installed on this computer. It starts on the Concierge's default agent;
      the one you pick is remembered for that script.
    - **The model** beside the agent is that agent's model for this script: its default, or one of the models the
      agent offers (the same list as in a team member's settings). The pick is remembered for that script with its
      agent and used from the next message on; picking another agent starts on that agent's default model.
    - **A turn** is one sandboxed run of that agent on a copy of the script's working files. It can reach no other
      script and no team's folders. It has one Yawble tool, a test run (below): it cannot tell an agent, run the
      script for real, save it, enable it on a team or change its settings or triggers. It is given the `scripts`
      skill, the teams that use the script, the names of the Run as team's integrations, agent members and host
      tasks, that team's last run from the designer with its output, and the chat so far. When the
      script's Debug run is paused as the turn starts, it is also given where the run is paused and its call stack
      and variables as they were then. It cannot continue, step or stop the run.
    - **It test-runs its changes.** During a turn it can test-run the script as it stands in its copy, as the Run
      as team: tells, host tasks and changing integration calls are simulated, and it reads the outcome and the last
      lines of the output, fixes what failed and runs again. The run is in that team's list of runs as "Test run by
      the script's Concierge". For an Unassigned script the test run is refused, and its account says to enable the
      script on a team first.
    - **While a turn runs** the editor is read-only and a note says this script's Concierge is working. **Stop** ends the
      turn. When it ends, the files are read again.
    - **After a turn** the chat shows the agent's short account and the files it added, changed and deleted; click a
      file's name to open it. A file the script cannot hold (larger than 1 MB, past 500 files, a `.git` folder, a
      link) is left out, and the chat names it.
    - **Undo** on the latest turn puts the script's files back exactly as they were before that turn, whatever
      changed since. It is not offered for earlier turns, and it is refused once you saved since that turn: History
      has the saved versions.
    - **Nothing it writes runs on a trigger until you press Save.** Read the change and how its test run went, Run it yourself if you want, then Save.
    - The chat is kept with the script and shown again when you open it; deleting the script deletes it. The **✕**
      hides the pane, and **Concierge** in the header shows it again.
    - A full-access Cloud Link viewer uses it as you do. A Workgroup Visitor reads the chat.
  - **On a phone** the designer shows one pane at a time (Files, Editor, Output, Concierge), with a switcher above.
- **What runs a script**: a trigger aimed at its member on a team, a tell to that member, an agent of that team, or
  you from the editor. A trigger, a tell or an agent runs the last saved version, never the working files, and
  nothing until the script is saved once.
- **One run at a time** per team that uses the script. A trigger that fires while that team's run goes is recorded as skipped; a folder trigger's
  changes are kept and run as one run when the going run ends. By default 8 scripts run at once, apart from the
  agents' run limit; **Script runs at once** in Settings > Scripts sets another number (the field takes 1 to 32). A run over the
  number waits its turn. A change applies at once: a higher number starts waiting runs, a lower one lets the runs
  going finish. A run that a tell started also holds one of the computer's run slots while it goes, as an agent's run
  does: the status line's **Run slots** counts it, and the tray, the folded sidebar's badge and the question before
  quitting name it as a script ("2 agents, 1 script running").
- **No timeout** unless the script has one; the time it waits on an agent, on your approval, on a host task or for
  the heavy-work lease does not count. No run goes longer than 30
  days.
- **After the app restarts**, a run a trigger or a tell started begins again from the top (at most 6 times in a
  row, then it fails); a run from the editor does not. A request for your approval that a run left waiting is withdrawn; the run
  that begins again asks again. A script keeps its place with saved values.
- **Three failed runs in a row** on a team put one decision in Needs you, from the script's member on that team.
- **`script.json`** names the script, its main file (`main.js` unless it says otherwise), the trigger kinds it
  accepts, the settings it declares and the integrations it calls.
- **The `yawble` module** is what a script reaches the app through:

  | In a script | What it does |
  |---|---|
  | `trigger` | What started the run: its `kind`, and the changed files, the event's item or a tell's text |
  | `settings` | The setting values of the team the run is for, with the defaults `script.json` declares |
  | `saved.get(name, fallback)`, `await saved.set(name, value)` | Values kept between that team's runs; a set is stored at once |
  | `log(...)` | A line in the run's output |
  | `await output(value)` | The run's result |
  | `await report(text)` | One line on what the run did, shown with its time on the script's member pane of the team; a run that reports nothing leaves the pane as it is |
  | `await tell(member, text, { wait, reply, attach, timeoutSec })` | Tells an agent of the team; with `wait` or `reply` it returns the agent's closing summary |
  | `await tell({ team }, text)` | Tells another team's Manager, where Settings allows telling other teams |
  | `await integration(name).call(operation, args)` | Calls an operation of one of the team's web APIs, under the team's rule for it, or of a mailbox turned on for the team |
  | `await hostTask(name).run({ reason })` | Runs one of the programs you let the team run on this computer (a host task), by its name, and returns its outcome |
  | `await heavyWork(fn, what)` | Runs `fn` while holding the heavy-work lease, and returns what `fn` returns |
  | `folders.data`, `folders.documents` | The script's own data folder on that team and the team's documents |

  - `reply` is the shape the agent's answer must have, such as `{ tobacco: 'string', confidence: 'number' }`; the
    answer is read as JSON and checked, and a mismatch fails the call naming the field.
  - `attach` takes full paths of files in the team's documents or in folders granted to the script or its team.
  - A run sends at most 20 tells by default (the script's setting on a team, 0 to 1000).
  - **Settings > Scripts > Scripts may tell other teams** (on by default) turned off refuses a tell to another
    team, with that reason.
  - A mailbox is called by its name in Settings > Integrations with `list`, `get`, `search`, `thread`, `markRead` or
    `move` and the arguments in [Connections and integrations](connections-and-integrations.md); the result is plain
    JSON (`list` gives `{ messages, cursorReset }`). The app signs in; the password never reaches the run. When a
    mailbox and a web API share a name, `email:name` or `api:name` says which.
  - After a restart, a run that sends the waiting tell the interrupted run sent is handed that deliverable and no
    second one is made.
  - A web API operation the team's rule asks first for waits for your approval, as an agent's call does. The request
    shows in Needs you as asked by the script's member, and the run's output says what it waits for. **Approve**
    (once, or always for the team) sends the call and the script goes on with the result; **Decline** fails the call
    with your note. The wait does not count toward the script's timeout. When the run ends first, the request is
    withdrawn. In a Test run a changing call is not sent and not asked for: its output says `would call`, and that a
    live run waits for your approval first.
  - `hostTask(name).run()` asks for one of the programs you let the team run on this computer (see
    [Integrations](#integrations)), by its name on that list, under the rules an agent of the team has: the same
    checks of your checkout, the same answer from you and the same limits. When you always allow it, it starts at
    once; else the request waits in Needs you for **Allow once** or **Always allow for this team**, shown as asked by
    the script's member, and the run's output says it waits. A script runs only what is on the list: a new program
    is asked for by the team's Manager or the Concierge. The call waits for your answer and for the
    task to end; that time does not count toward the script's timeout.
    - It returns `{ ok, exitCode, timedOut, stoppedBy, seconds, output, log, run, task, commit, checkAfter }`: `ok` is
      true for exit code 0 with no time-out and no stop, `output` is the last 40 lines, and `log` is the file with all
      of it, in the team's documents. A task that ran and failed is returned with `ok` false, not thrown.
    - The call fails with the reason when nothing ran: the task is refused (no such task, the checkout is not clean
      or not on its base branch, the task or its checkout is busy, a request already waits, too many requests) or you
      decline it.
    - A script gives the task's name and, optionally, a one-line `reason` shown with the request. It cannot give
      arguments or environment: you defined those.
    - When the run ends while its request still waits (stopped, timed out, failed, the app closed), the request is
      withdrawn. A task that already started runs to its end.
    - A Test run starts nothing: its output says `would run the host task <name>`, and the call returns `null`.
  - `heavyWork` takes the heavy-work lease that the agents take before a full build or a whole test suite, so a
    script and the agents do not build at the same time. When the lease is taken, the call waits its turn in the
    same queue as the agents, and the run's output says so. The lease is given back when `fn` ends or throws, and
    when the run ends for any reason or is stopped. `what` names the step where the lease is shown (the Monitor's
    heavy-work line). A lease held for 30 minutes goes to the next in line, and the run's output says so. A Test run
    takes no lease.
- A script's files and network are plain Node.js, under the team's folders and its network allow list.
- You change, save, enable, disable, duplicate, export, import and delete scripts, from the window or as a Cloud Link viewer with full
  access: the remote view has the same **Scripts** place, with the designer, the code concierge and the runs' output
  live. A team's agents and a Workgroup Visitor on the Cloud Link cannot; a Workgroup Visitor can read scripts, their files, their
  versions, their runs and the code concierge's chat, with every changing button turned off. The Concierge and a paired program
  change a script only through their script tools.
- **The Concierge's script tools** work on any script. A tool takes the script (its name or key) and, where one
  team's use is meant (a run, a test run, the settings, a trigger), the team; when exactly one team uses the script
  the team can be left out:
  - It reads at any time: `scripts_list` (every script, or the scripts enabled on one team, with the teams that use
    each, saved or not, running or not and the last run), `script_get` (the teams that use it, `script.json` as the
    app reads it, the file list and the text of the files asked for, at most 60,000 characters a call; with a team,
    that team's setting values and limits), `script_runs`, `script_run_get` (a run's status, reason, result and the
    last lines of its output), `script_check` (what a save would refuse, with file and line, and for each team that
    uses the script an integration it lacks) and `script_paused` (the script's breakpoints and, when its Debug run
    is paused, where and why, what the run holds, the call stack and one frame's variables, one level deep; `frame`
    picks another frame and `open` opens one object). It cannot start a Debug run, set a breakpoint, continue, step
    or stop. Over the Cloud Link `script_paused` says where the run is paused, without the stack or the values.
  - When you ask from the window on this computer, it writes and deletes working files (`script_write`) and Test runs
    them as a team (`script_test_run`, with a sample trigger input, setting values for that run and made-up tell
    replies). These need no yes: working files run only in a Test run or your own Run. A script no team uses is not
    test-run: the tool says to enable it on a team first. While the code concierge works on a script, `script_write`
    on that script is refused with that reason, and nothing is changed; it writes again when the turn ends or you
    stop it.
  - These wait for your yes to the exact plan, in a later message: `script_create` (a new script with unsaved files;
    with a team it is enabled on that team, without one it is Unassigned), `script_enable` and `script_disable` (the
    script on one team; the plan for a disable says what goes with it), `script_save` (checks the working files and
    saves them as the version triggers, tells and agents run on every team that uses it), `script_run` (a live run
    of the saved version as one team), `script_trigger_set` (a trigger aimed at the script's member on a team;
    turning one off needs no yes) and `script_settings_set` (one team's setting values, timeout, most tells per
    run). A yes to a save holds only for the files as they were shown: files changed since are shown again.
  - `script_enable` is refused, with the names, when the team lacks an integration the script lists. `script_save`
    does not save a version that would break a team that uses the script: it answers with those teams and what each
    lacks, and nothing is changed.
  - `integration_action_allow { team, integration, action }` adds a team allow rule for exactly one API action (its
    operation id), so a script's call of it no longer waits for your approval each time. It waits for
    your yes too. It is refused for an unknown API or action, an API not turned on for the team, or a sign-in
    action, and answers "already allowed" when the action already is.
  - A version saved this way is listed in the script's versions as saved by the Concierge, with who said yes.
  - `script_test_run` and `script_run` wait up to three minutes for the run; a run still going is read with
    `script_run_get`.
  - It has no tool to delete or duplicate a script or to answer a Manager's proposal. Over the Cloud Link, and in a
    review it starts on its own, it only reads.
- **A team's agents run the scripts enabled on it.** Every run of a team is told of the saved scripts enabled on the
  team. An agent lists them with `scripts_list` and runs one with `script_run` (a name and, when the script takes
  one, an input): it gets the run's outcome, its result and the last lines of its output in one tool call, and
  `script_result` reads a run that was still going. The run is the script's own, as the agent's team, under the
  script's rules. An agent never runs a script as another team and never reads another team's runs.
- **A Manager proposes a script** (`script_propose`) when its team keeps doing the same known steps by hand: a name,
  what it would do, the repeated work it replaces, what should start it, and optionally draft files. One proposal of
  a team waits at a time. You answer it on the Scripts page: **Create it** makes the script with the draft as unsaved
  files and enables it on that team, **Not now** closes it, **Don't suggest this again** closes it and tells the
  Manager so. Nothing a Manager drafted runs until you save it.
  - A Manager can also ask to use a script that exists and is not enabled on its team (its `scripts_list` names
    them). The card then says so, and its button is **Enable it on** the team: your yes enables that script on the
    team, and no second script is made.
- **The `scripts` skill** (Settings > Skills) holds the practice the Concierge and the Managers follow: when a script
  fits, how one is laid out, the `yawble` module, and how to keep a run safe to repeat.
- A script's member on a team has a clone of that team's repositories, like an agent, as its working folder; what a
  run commits there is brought into the team repository when the run ends.

## Companion

`yawble-companion` is a small program installed with the app. It lets a program on this computer, such as Claude Code, see and
work with your teams, as an MCP server (`yawble-companion mcp`) or a CLI.

- It pairs once per program, with a code you approve in the window. Several programs can be paired at the same time,
  each with its own name and level; each starts the MCP server with its name (`yawble-companion --client <name> mcp`).
- Access levels: `read`, `act` and `destructive`. Destructive calls wait for your approval in the window.
- An approval request stays pending until you approve or deny it, however long that takes. The window shows when each
  one was asked. When you approve, Yawble works the plan out again: the same plan runs, and a plan that changed becomes a
  new request with the new plan, so a late approval never runs an outdated plan.
- A request also ends when the program cancels it (`request_cancel`), when the program asks again for the same tool and
  target (the newer request replaces the older one), after 7 days undecided (expired), or when the app restarts:
  requests are kept in memory only.
- It talks only to the running app on this computer. Nothing of it is reachable over Cloud Link.
- Paired programs are listed and revoked in Settings > Companion.
- A paired program has the Concierge's script tools (see [Scripts](#scripts)): the reads at `read`, `script_write` and
  `script_test_run` at `act`, and `script_create`, `script_save`, `script_run`, `script_trigger_set`,
  `script_settings_set` and `integration_action_allow` at `destructive`, each as a request you approve in the window. A save you approve after the
  files changed becomes a new request.
- Programs a team may run on this computer: at `act` a paired program asks for one with `program_request` (the
  program, its arguments, folder and a reason). It shows under the bell like an agent's request, and nothing runs until
  you answer **Allow once**, **Always allow for this team** or **Don't allow**. `host_task_list` and `host_task_status`
  show the list and a run's result; `host_task_run` (at `destructive`) runs one that is on the list.
- A team's network allow list: `team_network_list` at `read`; `team_network_allow` at `destructive`, a request you
  approve in the window that puts an exact host or a `*.domain` on the team's list for every agent and script of the
  team (checked against each member's sandbox first); `team_network_remove` at `act` takes one off.
- Setup is in the [README](../README.md).

## Updates

- Yawble checks GitHub Releases a minute after it starts and every 6 hours (**Settings > General > Updates**:
  **Check for updates automatically**, on by default), or when asked (**Check now**, or **Help > Check for updates**).
- Each system's files are added to a release in their own time. While the newest release has none for this computer,
  the line at the top of the window says they are not ready yet, with **Look again**, and with automatic checks on Yawble
  looks again every 10 minutes for up to 6 hours. After that it is shown as an error, and the usual checks go on.
- A newer release's installer for this computer is downloaded to `<data>/updates/` and checked before it can run: its
  SHA-256 must match the release's `SHA256SUMS`, and it must carry a valid signature by DJL Systems, Inc. A file that
  fails either check is deleted.
- A line at the top of the window then offers **Restart to update**: the app quits, the installer runs silently over
  the installed app (your data stays), and the app starts again. While agents are working it asks first. **Later**
  hides the line until a newer version.
- **Update automatically** (off by default; a setting of this computer, kept in `app_meta` as `updates.autoRestart`)
  restarts to update by itself at a quiet moment once an update is downloaded and verified. It works only while
  **Check for updates automatically** is on, and never in a development run or where the organization manages updates
  (the setting is refused there, and the status gives the reason). The core decides when; the window then runs the same
  install path as **Restart to update** (`updates.installer`), so nothing about the install differs. A quiet moment is
  all of: no agent run going or queued, no host run running or queued, nobody else with the app open (a Cloud Link
  viewer, or another session on this computer as the window reports it), no input in the app window for 10 minutes
  (the window reports input whether it is shown, hidden or minimised), and no Concierge or script chat turn answering.
  Nothing is held while it waits, and it looks again every minute. A quiet moment starts a 2-minute countdown with
  **Restart now** and **Not now**; input in the window cancels it, **Not now** skips this moment and the next try is at
  least an hour later. With no quiet moment 24 hours after the update was ready, the status offers "Waiting for a quiet
  moment to restart (agents have been busy)" for the update banner; **Restart to update** still works at any time.
  The auto-restart and its reason are written to the app log and the call that starts it (`updates.autoBegin`, then
  `updates.installer`) is audited. After the restart the status offers `updatedItself` (version and time) once, until
  the window dismisses it. A remote viewer reads the setting and its status but cannot change it.
  In the window: **Settings > General** has the sub-tabs **Updates**, **Running**, **Backups** in that order, and opens
  on Updates (a link may name another). **Updates** has the **Update automatically** switch under **Check for updates
  automatically**; it is disabled, with the reason beside it, when checks are off, in a development run or where updates
  are managed, and is read-only in a cloud view. The window sends the core a note of keyboard or mouse input at most every
  12 seconds (with the number of other people signed in to this computer); a 2-minute notice at the top gives **Restart
  now** and **Not now**, and any input cancels it. When the core says the restart is due the window calls
  `updates.autoBegin` and then runs the same install as **Restart to update**. After the restart, a line says "Yawble
  updated itself to <version> at <time>" until **Dismiss**.
- While a task runs on this computer itself (a team's host task, such as a release build), **Restart to update** names
  it and its team, and the script that started it ("release-mac (Deploy) is running on this computer; restarting now
  stops it."), and offers **Wait, then restart**, **Restart now** and **Cancel**. **Wait, then restart** shows
  "Restarts when release-mac ends" with **Cancel waiting**; the app restarts to update by itself once no host task
  runs. The app itself holds the wait, not the window: closing the window keeps it (the app stays open until then).
  If the update then fails, the line at the top shows why, and a notification says so.
- **Quit** (the tray's Quit, the menu's Quit, Cmd+Q on macOS, or closing the window when Yawble does not keep
  running in the background) asks first while agents or scripts work or a host task runs, and names them. With a host
  task it offers **Wait, then quit**, **Quit now** and **Keep running**: **Wait, then quit** quits by itself once no
  host task runs, and a notification says it is waiting. Quit from the tray again to quit now or keep it running.
  An older core that does not list host tasks gets the question as before.
- **A start without a display** (a remote login whose only monitor exists while a client is connected): the core starts
  at once and does not wait for the display; the window, the tray and any dialog come when there is one. The window's own
  log (`<data>/logs/shell-<day>.log`) says how far a start got: the single-instance lock, the core's process, waiting
  for Electron to be ready, ready and after how long, and the window, or that Yawble started in the background. Opening
  Yawble again meanwhile is remembered, and the window opens as soon as it can.
- With automatic checks off, a newer release is offered with **Download** instead.
- A Cloud Link viewer is told an update is available; it is installed on the computer itself.
- On Linux the release's file is `yawble-<version>-linux-<arch>.tar.gz`, listed in the release's own
  `SHA256SUMS-linux`, which must carry a valid signature by the publisher's Linux release key in
  `SHA256SUMS-linux.sig` (a release without it is not offered). The tarball's SHA-256 must match that list, and it must hold one
  app folder with nothing inside that leads outside it. **Restart to update** quits the app, a copy of the install's
  `apply-update.sh`, in a new temporary folder that only you can open, waits until nothing runs from the install,
  runs the new `install.sh` over the same folder and starts Yawble again; it writes what it did to `<data>/logs/update.log`. This works for an `install.sh` install that you
  may change (the default `~/.local/opt/yawble`). A system-wide install in `/opt`, or a run from source, gets a link
  to the release page.
- On macOS the release's file is `Yawble-<version>-mac-<arch>.zip` for the Mac's architecture. Yawble is built for Apple
  silicon only, so that is `Yawble-<version>-mac-arm64.zip`, listed in `SHA256SUMS-mac`, which must carry a valid signature by the same publisher key in
  `SHA256SUMS-mac.sig`. A release without the zip for this Mac, `SHA256SUMS-mac` or its signature is not offered. The
  zip's SHA-256 must match that list. It is then unpacked into a folder only you can open (`<data>/updates/mac-staging`):
  it must hold one `Yawble.app` with nothing in it (a file or a link) that leads outside it, and that bundle must pass
  `codesign --verify --deep --strict`, Gatekeeper (`spctl -a -t exec`), and carry the same Team ID (DJL Systems,
  JJJWHP3F52, read from the running app) and bundle identifier as the running app. Any failure changes nothing and the
  Update line says why. This is checked again just before **Restart to update** hands the bundle over. It works when
  Yawble runs from `/Applications` or `~/Applications` (by its real place) and you may change that folder. Run from the
  mounted dmg or another volume, from `~/Downloads` or another folder, or from an Applications folder you may not
  change, the app says why ("this copy cannot update itself: ...", in the Update line at the top of the window and in
  Settings > General, Updates) and gives a link to the release page instead of Download and Restart to update.
  **Restart to update** first checks what the core hands over (the staged bundle exactly
  `<data>/updates/mac-staging/Yawble.app`, its own `Contents/Resources/apply-update-mac.sh`, which is a file and not a
  link, and the installed `Yawble.app` directly in `/Applications` or `~/Applications`), copies that helper into a new
  temporary folder only you can open, stops the core and quits. The helper waits until the app and the core have exited
  (60 s at most, else nothing changes), moves the installed `Yawble.app` aside, moves the new one in, removes
  `com.apple.quarantine` from the new bundle only, and starts it with `open -n`; if moving it in or starting it fails,
  the old bundle is put back and started. It writes what it did to `<data>/logs/update.log`.
- An older version of Yawble does not open data that a newer version has changed. It says so, changes nothing and
  does not start; install the newest version to continue.

## Backups and doctor

- **Backups** (Settings > General) copy the app's database only: teams, members, cards, messages, settings and logs
  held in it. They do not copy the teams' git repositories and the members' working copies (the work is in git; see
  [Repositories and git](#repositories-and-git)), the teams' documents folders, the run transcript files, or the
  secrets and sign-ins in this computer's credential store. They are made:
  - daily, before an update, and on **Back up now**;
  - 7 daily backups are kept by default, plus 5 before-update and 5 manual ones.
  - The backups together take at most three times the database's size, or 2 GB when that is more. Over that, the
    oldest daily backups are deleted; the newest daily one and the before-update and manual ones stay.
  - A new backup is checked before it is kept. One that fails the check is deleted, and the backup counts as failed.
- Passwords and sign-ins are not copied. A backup records which Connections and secret fields existed, never their
  values.
- A team's environment values are in a backup only in encrypted form. They are readable again after a restore on the
  same computer. On another computer they have to be entered again (Team settings > Environment).
- **Restore…** returns teams, cards and messages to that moment. It is applied at the next start.
- Old log entries are deleted daily, by each log's retention (see [Logs](#logs)).
  The disk space they took is given back at a later start of the app, when more than a fifth of a database file over
  50 MB is free. A backup is made first when none is recent.
- **Settings > Health** shows the doctor's checks: Database, Disk space, Sandbox, Git, Agent CLIs, Cloud Link,
  Connections, Teams, Logs, Leftover run processes, Kernel memory (Windows) and Usage limits. Opening it runs nothing:
  it shows the last result and when it was checked ("Checked 14:02, 3 hours ago", local time). **Run checks** runs
  them again. The last result is any finished run's, the app's own ones at start-up and every 15 minutes included. The
  core keeps it in memory only, so a restart forgets it until the next run.
- Each warning says what is wrong and where to fix it. Teams: "N open deliverables nobody is working", with a link
  that opens that team's deliverables. Logs: how much space the logs take over the limit, with a link to the Logs
  page's **Retention**.
- Fixes it offers: open a Connection to reconnect it, remove unused credentials, sync a team that is behind, archive
  a team that is quiet, install or update Git (Windows). Fixes that change something ask first.
- A banner at start-up says when this computer is not ready to run agents, and how to fix it.

## Guardrail check

- The check proves the fence from inside it. It runs a probe in a sandbox under a member's effective policy, or the
  global policy alone, with no model credential.
- The probe tries to:
  - write outside its folders;
  - read the app's data, the credential store and your home's secrets;
  - reach the network directly or through hosts the gateway does not allow;
  - reach host processes.
- The report shows PASSED or what failed. For each probe it gives the verdict, the evidence, and whether the gateway
  logged the refusal.
- Run it from a member's settings or **Settings > Guardrails** (**Run check**).
- It also runs as a command:
  `yawble-core guardrail-check --data-dir <app root>/data [--team T --member M | --cli claude|grok] [--json]`. The
  exit code is 0 for passed, 1 for failed and 2 for a usage error.

## Cloud org dashboard

- The cloud site's org dashboard shows each attached computer live: the site stores nothing and asks the computers
  while someone is watching. See [Cloud Link](cloud-link.md#the-org-dashboard).
- `org.summary` answers one snapshot of this computer (`summaryVersion` 2): the computer (name, label, version,
  platform, uptime, run slots, queued runs), each team's agents (running, queued, idle, errored, and what each running
  agent is doing), the open deliverables and those ended in the last 24 hours (state, including expired; backlog item,
  cards done of total, owner, endedAt and expiredAt), what waits for the person per team (decisions, tool-call approvals, network, tool and folder requests, and sync notes), and the
  last 20 warnings and errors of the last hour.
- While a viewer watches (`org.summary.watch`), the app pushes `org.summaryChanged` with the changed sections, at most
  once every 2 seconds. Nothing is built or pushed while nobody watches; unwatching or disconnecting stops it.
- The summary holds facts only: no token counts, cost, usage or price. Titles and log lines are redacted.
- Workgroup Visitors (read-only viewers) can use the dashboard too. The hello lists `summary` and `logsTail` in its caps.

### Kill Switch

- `computer.killSwitch` (params `{}`) pauses every team on this computer and stops every agent run, interactive terminal
  session, host task run and script run, in one step: the teams are paused first, under the lock every start takes, so
  nothing new starts in between. It answers `{teamsPaused, runsStopped, failed: [{kind, team, id, reason}]}`; `kind` is
  `run`, `terminal`, `hostRun`, `scriptRun` or `team`. A stop that fails is listed in `failed` and the others still stop.
- Nothing resumes by itself: every team stays paused until the person resumes it. A second call stops nothing more
  (`runsStopped` 0, the same `teamsPaused`).
- It is a change: a Visitor is refused, it is audited, and over the Cloud Link only the cloud's Org Admin button sends it.
  A linked call is refused unless its session is exactly `kill-switch` (access alone cannot tell an Org Admin from a
  Workgroup Owner); the window's own call is unaffected.
  Under device signing `required` that one call (session `kill-switch`, method `computer.killSwitch`) is accepted unsigned, so a locked-down computer can still be stopped; every other unsigned call is still refused.
  The hello lists `killSwitch` in its caps, so the cloud can tell an older computer apart and sends it nothing.
- The hold (two-position switch, ON and KILL): the cloud's KILL sends `computer.killSwitch` with params `{"hold": true}`
  (honoured only from the `kill-switch` session; the window's own call never holds). The computer stores the hold (it
  survives a restart and being offline), then pauses and stops as above, and the answer adds `"held": true`. Without
  `hold` nothing changes. While held, no team can be resumed on any path (the window, the companion and Concierge
  tools, the cloud's calls, cancelling a pause that would resume): the refusal has code `kill_switch_held` and the text
  "The organization's Kill Switch is on. An Org Admin must switch it back to ON in Yawble Cloud." Pausing stays allowed.
- `computer.killSwitchOn` (params `{}`, session `kill-switch` only, accepted unsigned under required signing, a change)
  clears the hold, resumes nothing (people resume teams by hand) and answers `{"held": false}`; sending it again is
  harmless. The hello lists `killHold` in its caps for this. `teams.list` rows and `app.overview` team rows (the rows the
  team page reads) carry `killHeld`, and a paused team's page shows the refusal text in its paused banner while the hold
  is on. Setting and clearing the hold raise `teams.changed` (clearing it again raises nothing); a refused resume's error
  line goes when the hold clears or the team runs.

## Settings

| Tab | What it has |
|---|---|
| General | Three sub-tabs: **Updates**, **Running** (**Keep running when the window is closed**, so Yawble stays in the tray, and **Start Yawble when I sign in to this computer**) and **Backups** |
| Agents | Detected CLIs and custom agents |
| Concierge | **Default agent** for new Concierge conversations: an agent, or **First available on this computer** (the first CLI that is installed and signed in) |
| Teams | **Default agents** for new teams (the Manager's name and agent, and optional members, each ticked **On new teams** or offered as a one-click add), and **Member names**: the list new members' first names come from, with **Generate** for a country |
| Skills | Skills and which roles and teams they are offered to |
| Guardrails | The global policy and the global run limit, including the built-in certificate-check (OCSP and CRL) hosts every run reaches over plain http, read-only (see Network approvals) |
| Integrations | CLIs, APIs, MCP servers, Connections, programs agents may run |
| Scripts | **Scripts may tell other teams** (on by default): off, a script's tell to another team is refused. **Script runs at once** (8 by default, 1 to 32): how many script runs go at the same time |
| Cloud Link | Pairing and remote access; see [Cloud Link](cloud-link.md) |
| Health | The doctor |
| Companion | `yawble-companion`: the line to add it to Claude Code, paired programs |
| System | Version, build, platform, sandbox backend and capabilities, About |

- A notification says when Yawble needs you: questions, approvals, network requests, tool requests and Connections to reconnect.
- Every call that changes something is recorded in an audit log, with who made it and how. Keys, tokens and
  messages are never recorded.
- Each run's output is kept in an owner-only transcript file. The terminal shows it as **Formatted** or **Raw**.
- A member's terminal is in its pane on the team page (the **Terminal** side of its toggle). An agent's **Terminal**
  and **Test** sessions from Settings > Agents open in the window's terminal pane.

## Limits

The default limits, doubled from the first release. Cooldowns and wait times did not change, and neither did the size
and safety caps (the largest an email attachment may be, 25 MB; the team documents folder; a person's own settings, which
stay as set). A call refused for a limit says which limit it is and when a place frees up: when the person answers or
decides, when the window passes (a time or seconds), or never in this run.

| Limit | Default | Notes |
| --- | --- | --- |
| Runs at once (`app.maxConcurrentAgents`) | 8 | 1 to 64; a value the person already set stays |
| Heavy work at once (`app.heavyWorkAtOnce`) | up to 16 | the most the setting may take; the default is still 1 |
| Script runs at once | 8 | 1 to 32 (Settings > Scripts) |
| A script's restarts after the app closed | 6 | then it fails |
| Bus writes per member | 200 a minute, 600 in 10 minutes | reads are never counted |
| Waiting network requests per member | 10 | a place frees when the person answers |
| Hosts in one `request_host` | 100 | a size limit |
| Pairings waiting for the person | 6 | each waits 5 minutes at most |
| Requests waiting per paired program | 20 | |
| Devices waiting for approval (Cloud Link) | 6 per user, 20 in all | each waits 10 minutes at most |
| Log viewers per window | 8 | |
| Automatic resumes after a model usage limit | 6 per deliverable | |
| Nudges for a stalled deliverable | 4 | in the nudge window |
| Concierge carry-on turns in a row | 16 | |
| A Concierge plan | 10 steps, 16 turns in a row, 48 hours | the hours can be 1 to 168 |
| Members of one role in a hire list | 40 per row | |
| Team retros text | 8,000 characters | |
| Team lesson topics | 16 topics, 12,000 characters each | |
| Team environment variables | 128 entries, 8,192 characters each | |
| Email sends per team | 100 in 24 hours (1 to 1,000) | |
| Email sends per script run | 20 (1 to 100) | |
| Email recipients and domains allowed per team | 400 | |
| Email attachments per send | 20 MB by default (0 to 25 MB) | |
| Cloud rate-limit retries of one call | 6 | |
