# Export team and Import team

**Export** writes a whole team to one file on disk. **Import team** reads such a file and adds the team to this
computer. You can use them to move a team to another computer, keep a copy of it, or hand it to someone.

- The file ends in `.yawble-team`. It is a zip with a manifest that holds a hash of every part. Import checks every
  hash before it changes anything.
- Both need no cloud account and no Cloud Link, and they work on every plan.
- Both run in the desktop app only. They are not offered when you reach the app remotely, from a phone or a browser.

## Export a team

On the **Teams** page:

- **Tiles:** each team's tile has an **Export** button, next to **Settings**. An archived team's tile has no Export
  button, so export it from the Details view.
- **Details view:** each row, archived teams included, has an Export icon button next to Settings.

When you click Export:

1. A save dialog asks where to put the file. It suggests a name with today's date, and the file type is
   `.yawble-team`. If you close the dialog without saving, nothing happens and the team is not paused.
2. The team is paused, and the export waits until its runs have finished or stopped. New work does not start. An
   archived team is already quiet, so it is exported straight away.
3. While this goes on, the button reads **Exporting…** and the other buttons on the tiles wait.
4. When the file is written, the Teams page says **Exported to <path>.** and tells you the team stays paused. The team
   **stays paused** because you may be about to import it on another computer. Resume it when you are ready.

**Several teams:** each team is exported on its own, and each one gets its own file. To export several teams, click
Export on each team in turn and save each file.

### What the file holds

- The team, its members and their settings, the Board, the backlog items, the deliverables, the messages and the run
  history.
- The team's documents, and each member's home folder.
- The transcripts of the team's runs.
- The team's main repository and each writable extra repository. Each one is a git bundle with all its branches, so the
  members' committed work is in the file. The address of a repository's remote is kept as well.
- The **names** of the team's environment variables.
- The folders the team uses on this computer, so the computer you import on can ask you to choose them again.

### What the file does not hold

- **No secret values.** The values of the team's environment variables never leave this computer, only their names.
- **No sign-ins.** Files in the members' homes that look like a sign-in, a key or a token are left out. Examples:
  `.ssh`, `.aws`, `.azure`, `.gnupg`, `.kube`, `.docker`, gh's config, `auth.json`, `.netrc`, and `*.key`, `*.pem` and
  `*.pfx` files.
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
- Nothing that belongs to the computer itself, such as its settings, its Connections or its policy.
- The import preview lists any part of the database the file leaves out, under **Not carried**.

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
2. **Read the preview.** While the app reads the file, the dialog shows **Reading the file…**. Reading changes nothing
   on this computer. The dialog then shows:
   - the team's name and key;
   - how many cards, deliverables, runs and documents the team has;
   - each repository, and its remote's address if it has one;
   - anything that blocks the import, in red;
   - notes on what you will need to do afterwards: environment variable values to enter again, folders to choose again,
     and a key that is already taken here, in which case the team gets a new key.
3. **Import.** **Import** is enabled only when nothing blocks the import. While the team is copied in, the button reads
   **Importing…**.

When it is done, the dialog says **Imported <name>. It is paused: resume it when you are ready.** It lists what still
needs you:
- enter each environment variable's value again;
- choose the team's folders on this computer again;
- sign in to the agent CLIs the team uses, if they are not signed in on this computer.

**Open the team** takes you to the imported team. It is **paused** until you resume it, so nothing runs before you have
checked it.

On this computer:
- The team gets its own folder in the app's data, named after its key.
- Its members' clones are rebuilt from the repositories in the file.
- Its transcripts go with the other teams' transcripts.
- Before anything is added to the database, the database is copied to `data/backups/before-import-<date>-<time>.db`.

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

The import never merges a file into a team that is already here.

### Files the import refuses

The import is blocked, with the reason, when:
- the file is missing;
- the file is not a Yawble team file;
- the file is damaged, because a part is missing or does not match its hash;
- the file was made by a newer Yawble ("This file was made by a newer Yawble. Update Yawble on this computer first.").

A file from an older Yawble is brought up to date during the import.

## Cancel leaves nothing behind

- **Cancel** in the Import team dialog closes it. Choosing and previewing a file change nothing, so there is nothing to
  undo.
- An import adds the team in one step at the end. If it fails part-way, there is no new team, no new row in the
  database and no new team folder. The dialog shows the reason and you can try again.
- An export that fails or does not finish pausing leaves no file under the name you chose (see
  [If an export fails](#if-an-export-fails)).
