# Release and deploy programs

How "make a release" or "deploy the cloud" becomes one request that you allow and the app runs on this computer,
outside the sandbox.

You do not set anything up first. Ask in your own words. The Concierge, or the team's Manager, asks to run the
program; you answer the request (see
[Connections and integrations](connections-and-integrations.md#programs-agents-may-run) for the full rules). This
page is about the shape a release or deploy job should have, so that the request is one you can read and allow.

## The rules that shape a release job

- **One script per job.** A request runs one program with a list of arguments, never a shell line: `pwsh` with
  `-NoProfile`, `-File`, `scripts/release.ps1` is fine; `pwsh -Command "build; deploy"` is refused. When a job is a
  chain (build an image, then deploy it), the chain lives **inside one script in the repository**, and the request
  runs that script. Then the request shows the script, and **Always allow** remembers its contents.
- **It runs on the merged base branch, clean.** A script of a repository runs in your checkout of it (not an agent's
  clone), only when that checkout is on its base branch with no uncommitted changes. So the team writes the script,
  you merge it, and then it can be asked for. Release scripts that also check "HEAD is origin/main" fit this well.
- **Its input is closed; nothing can prompt.** There is no person at the program's keyboard. A script that calls
  `Read-Host`, asks "Are you sure? [y/N]", or opens a sign-in window fails or waits until its time limit. Every
  choice must be a parameter or a variable; every sign-in (`az login`, `gh auth login`) must already be done, or come
  from a Connection.
- **A time limit.** 10 to 7200 seconds; 10 minutes when the request gives none. Give a deploy that builds an image in
  a registry enough (an hour or more): the asker can ask for it, and you can change it under **Advanced**. The
  program and everything it started is stopped at the limit.
- **A small environment.** A program gets only the basic variables (`PATH`, `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`,
  `TEMP`, `ProgramFiles`, ...; `TERM=dumb`, `CI=1`, `NO_COLOR=1` are set; `YAWBLE_HOST_TASK` is the task's name and `YAWBLE_TEAM` the team's name), plus **a secret from a Connection**: a
  variable whose value is a secret field of a Connection, read when the program starts, hidden in the log, never
  shown to an agent. Use this for tokens (`GH_TOKEN`).

  A name starting with `YAWBLE_` (or another app or model provider prefix such as `ANTHROPIC_`, `OPENAI_`,
  `HTTPS_PROXY`) can never be given to a program: those belong to the app. A script that reads such a variable must
  work without it (see the desktop example).
  Because `USERPROFILE` and `APPDATA` are passed, a CLI you are already signed in to on this computer (`az`, `gh`,
  `git`'s credential manager) is signed in for the program too.
- **Your answer: Allow once or Always allow.** The request shows the program's full path, each argument, the folder,
  the script with its repository and branch, the time limit and the secret's Connection, and offers **Allow once**,
  **Always allow for this team** and **Don't allow**. Always allow covers exactly what was shown: it asks again when
  the command, the script, a file under **Ask me again if these files change**, or the secret's place changes,
  and the new request shows what changed. Replacing an expired token inside a Connection does not ask.
- **The list.** What you allowed is in **Settings > Integrations > Programs agents may run**, per team, and on each team's **Settings > Programs** tab. **Advanced**
  on an entry holds its name, time limit, secret, **Check afterwards** (a health URL, a release page: it
  goes back to whoever asked with the result, so they know what to look at) and the extra files. Saving a change to what
  runs asks you again the next time; a new description alone does not. Beside **Run now** and **Advanced**, each entry has an **Always allow** switch and
  **Revoke**. Turning on **Always allow** first shows what it covers (the program, its arguments, the folder, the script and the
  files it pins, the secrets' places) and turns on only when you confirm; any later change to those asks again.
  With the switch off, the entry stays and you are asked before every run; **Revoke** takes it off the list.

## Asking for it

Ask in your own words: "make a release", "deploy the cloud". The Concierge, or the team's Manager, runs the entry
that fits when the list has one, and asks for the program when it has none. A request appears under the bell and on
the team's page. Answer **Allow once** (or **Always allow for this team** for a job you run often). The result and
the log path come back when the run ends; then do the check that **Check afterwards** names.

You can also press **Run now** on the entry: the same checks, no request.

## Example: the Yawble desktop release

The repository's `scripts/release.ps1` checks that the checkout is clean and on `origin/main`, runs the release's test
suites ([which ones](development.md#tests-at-release)), tags
`v<yyyy.mm.dd.N>`, pushes the tag, builds the signed Windows installer (`packaging/build.mjs --sign`) and publishes
the GitHub release with `Yawble-Setup-<version>-x64.exe` and `SHA256SUMS`. It takes no input; `-DryRun` checks and
tests only, `-TagOnly` stops after the tag.

1. **A Connection for GitHub.** Make a fine-grained token with **Contents: write** on the Yawble repository only. In
   **Settings > Integrations > Connections**, add an **API key or token** Connection, for example
   `GitHub release (Yawble)`, with the token in its `token` field.
2. **Signing.** The signer signs in through Azure: run `az login` once on this computer with an account that has the
   "Artifact Signing Certificate Profile Signer" role; the program uses that sign-in. Install the Artifact Signing client
   tools and the Windows SDK (for `signtool.exe`). In their default places
   (`%LOCALAPPDATA%\Microsoft\MicrosoftArtifactSigningClientTools`, and the newest x64 `signtool.exe` under
   `Windows Kits\10\bin`) the program needs nothing more.
   For a tool in another place, `packaging/windows-signing.cjs` reads `SIGNING_DLIB` (the full path of
   `Azure.CodeSigning.Dlib.dll`) and `SIGNTOOL` (the full path of `signtool.exe`). Give one to the program under
   **Secret from a Connection**, from a field of a Connection. (Built by hand, the script also reads
   `YAWBLE_SIGNING_DLIB` and `YAWBLE_SIGNTOOL`; a program can never be given a `YAWBLE_` name.)
3. **The request** (team of your choice, repository `main`), as it is asked and as its entry reads once allowed:

   | | |
   |---|---|
   | Program | `pwsh` (or `powershell`) |
   | Arguments | `-NoProfile`, `-File`, `scripts/release.ps1` |
   | Runs in | the repository `main`, folder `.` |
   | Time limit | `3600` |
   | Secret | `GH_TOKEN` from `GitHub release (Yawble)` (`token`) |
   | Name | `release` |

   Under **Advanced**, once it is allowed:

   | | |
   |---|---|
   | Ask me again if these files change | `scripts/release-functions.ps1`, `packaging/**` |
   | Check afterwards | `https://github.com/djlsystems/Yawble/releases/latest shows the new version with the installer and SHA256SUMS` |

   `gh release create` reads `GH_TOKEN`, so `gh` needs no separate sign-in for the program.
4. The same script with `-DryRun` added to its arguments shows the next version and runs the suites without tagging
   anything. Other arguments are another command: it is asked for and allowed on its own.

Ask: "make a release". Answer Allow once; the run takes as long as the suites and the signed build.

## Example: deploying yawble-cloud

In the yawble-cloud repository, two steps make a deploy:

1. **The desktop screens image** `djlacr.azurecr.io/yawble-remote-ui:<commit>`, where `<commit>` is `commit` in
   `remote-ui.lock.json`. It is built only when the lock's commit changes, from a git archive of the public Yawble
   repository at that commit with yawble-cloud's `remote-ui-build/` folder copied in (and its `context.dockerignore`
   copied as `.dockerignore`), by `az acr build --registry djlacr --image yawble-remote-ui:<commit>
   --build-arg GIT_SHA=<commit> --build-arg APP_VERSION=<version> -f remote-ui-build/Dockerfile .` run inside that
   folder. `scripts/deploy-with-screens.ps1` does this step when it is needed (below); yawble-cloud's README (infra
   section 5) and `scripts/deploy.ps1`'s error message also give the command.
2. **`scripts/deploy.ps1`**: checks the tree is clean and on `origin/main`, checks the screens image exists (and stops,
   printing the step 1 command, if not), prints the rollback command, builds `yawble-cloud:<short sha>` in the
   registry `djlacr` with `az acr build`, runs the database migration job `yawble-cloud-migrate` on that image, and
   only when the job ends **Succeeded** rolls the container app `yawble-cloud` (resource group `yawble-cloud`) onto the
   image. It then waits up to 5 minutes for the latest ready revision to run the new image, and stops with an error if
   it does not. Last, it makes one request to `https://cloud.yawble.ai/api/health` and only warns when the version
   there is not the new one. When the migration job fails or does not end in time, the app stays on the version it
   runs. `-Version <yyyy.mm.dd.N>` ships with that desktop release and `-Release` is a cloud-only
   release; both tag the yawble-cloud repository and push the tag. `-DryRun` prints what it would do. It takes no input.

(`scripts/build-remote-ui.ps1` builds the screens into `remote-ui/` locally, for development; it is not part of a
deploy.)

**Setup.** Sign in once on this computer with `az login`, as an account with rights on the resource group
`yawble-cloud` and the registry `djlacr`. `git` must be able to read `origin` (your credential manager). No token
goes into the request.

**The everyday deploy** (repository `yawble-cloud`; the screens image already exists):

| | |
|---|---|
| Program | `pwsh` |
| Arguments | `-NoProfile`, `-File`, `scripts/deploy.ps1` |
| Runs in | the repository `yawble-cloud`, folder `.` |
| Time limit | `4200` (the script waits up to 20 minutes for the image build, 35 for the migration job and 5 for the new revision) |
| Name | `deploy-cloud` |
| Ask me again if these files change (Advanced) | `scripts/version-functions.ps1`, `Dockerfile`, `remote-ui.lock.json` |
| Check afterwards (Advanced) | `https://cloud.yawble.ai/api/health answers 200 with the new version` |

The same script with `-DryRun` is a cheap first request to allow: it runs no `az` that changes anything.

**When the lock's commit changed** (a new desktop release pinned for the screens), the two steps form one chain, and
the chain lives in one script: yawble-cloud's **`scripts/deploy-with-screens.ps1`**. It takes the same parameters as
`scripts/deploy.ps1` (`-Version <yyyy.mm.dd.N>`, `-Release`, `-DryRun`) and no input. It:

1. reads the lock's commit from `remote-ui.lock.json`;
2. builds the screens image `yawble-remote-ui:<lock commit>` in `djlacr` (step 1 above) **only when that tag is
   missing** from the registry, and stops if that build fails; when the tag is already there it builds nothing;
3. then runs `scripts/deploy.ps1` with the parameters it was given, and fails if that fails.

So it is safe to use for every deploy: when the screens image already exists it is the everyday deploy with one
registry check first.

| | |
|---|---|
| Program | `pwsh` |
| Arguments | `-NoProfile`, `-File`, `scripts/deploy-with-screens.ps1` (with `-Version`, `<yyyy.mm.dd.N>` or `-Release` as for `deploy-cloud`) |
| Runs in | the repository `yawble-cloud`, folder `.` |
| Time limit | `7200` (a screens image build, then the deploy's image build, migration job and rollout) |
| Name | `deploy-cloud-with-screens` |
| Ask me again if these files change (Advanced) | `scripts/deploy.ps1`, `scripts/version-functions.ps1`, `Dockerfile`, `remote-ui.lock.json`, `remote-ui-build/**` |
| Check afterwards (Advanced) | `https://cloud.yawble.ai/api/health answers 200 with the new version` |

Adding `scripts/deploy.ps1` and `remote-ui-build/**` to the extra files, beside the script the command names, means a
change to any step asks you again. The setup is the same as for `deploy-cloud` (`az login` with rights on
`yawble-cloud` and `djlacr`). The same script with `-DryRun` is again a cheap first request to allow.

Do not split the job into two programs that must run in order (a screens build, then the deploy): each would be
allowed and run on its own, and nothing would stop the second one running when the first one failed.

Ask: "deploy the cloud". Allow it; the result holds the rollback command the script printed, and **Check
afterwards** says where to confirm it is live.

## Example: the macOS and Linux parts of a desktop release, unattended

`scripts/release.ps1` publishes a release with the Windows installer. A computer that builds another platform's files
runs `scripts/release-platform.mjs` for it, started by a script instead of a person, so no one has to ask.

### Setting up a release computer in one request

On the Mac or the Linux computer, make a team for it (for example **MacOS Deploy** or **Linux Deploy**) with the
repository `djlsystems/Yawble`, add the Connection below, and ask the Concierge: "set up this computer as a release
computer for MacOS Deploy". A paired companion client can ask for the same (`release_computer_setup`). The platform
comes from the computer's OS: macOS gives `mac`, Linux gives `linux`; on any other OS the request is refused with why.

You get **one plan** that lists exactly what it creates or changes, and it waits for one approval (Approve in the
app's window, or your yes in the chat):
- the team and the repository, with the commit its checkout is at;
- the script `release-watcher`, made from `scripts/release-watcher` of that repository at that commit and saved as its
  version;
- its settings (`platform`, `task` = `release-<platform>`, `repo` = `djlsystems/Yawble`, `maxAttempts` = 3) and its
  trigger, **Every 5 minutes**, on;
- `api.github.com` on the team's network allow list;
- each program with its full path, arguments, folder and time limit: `release-<platform>` (`node`,
  `scripts/release-platform.mjs`, `--platform`, `<platform>`, folder `.`, 5400 s), `release-<platform>-check` (the same
  with `--check-setup`, 600 s), and the watcher's own Node.js, which runs the script inside the team's sandbox;
- the Connection the programs take their secrets from, found or missing.

Once you approve, it does every step in order. What is already in place is kept, and the result says so for each
step. A step that fails stops the rest: the result lists which steps are done and which are not, and asking again
picks up from there. Asking again when everything is in place changes nothing. The last step runs
`release-<platform>-check` once and posts its checklist in Needs you (below).

It never answers a prompt of the OS, never runs `sudo` and never makes a secret: a missing Connection is a line in the
plan and in the checklist, for you to add. A program it saves asks on its first run, like any other (Allow once or
Always allow); set `release-<platform>` to **Always allow** so the watcher can start it unattended.

### The Connection and its variables

The programs read their secrets from Connection variables first; the key files below still work, and when both are
set the variable wins. Add an **API key or token** Connection in **Settings > Integrations > Connections**:

| Computer | Connection | Field | Variable | Replaces |
|---|---|---|---|---|
| Mac | `Release keys (Mac)` | `key` | `APPLE_NOTARY_KEY` (the `.p8` contents) | the `.p8` named by `key` in `~/.config/yawble-release/notary.json` |
| Mac | `Release keys (Mac)` | `keyId` | `APPLE_NOTARY_KEY_ID` | `keyId` in `notary.json` |
| Mac | `Release keys (Mac)` | `issuer` | `APPLE_NOTARY_ISSUER` | `issuer` in `notary.json` |
| Mac | `Release keys (Mac)` | `signingKey` | `LINUX_RELEASE_SIGNING_KEY` (PEM contents) | `~/.config/yawble-release/release-signing.pem` |
| Mac | `Release keys (Mac)` | `githubToken` | `GH_TOKEN` | `gh`'s own sign-in |
| Linux | `Release keys (Linux)` | `signingKey` | `LINUX_RELEASE_SIGNING_KEY` (PEM contents) | `~/.config/yawble-release/release-signing.pem` |
| Linux | `Release keys (Linux)` | `githubToken` | `GH_TOKEN` | `gh`'s own sign-in |

The Mac signs `SHA256SUMS-mac` with the same release key as Linux, so the one-request setup binds a `signingKey`
field of `Release keys (Mac)` to `LINUX_RELEASE_SIGNING_KEY` as well: the Mac Connection has five fields (`key`,
`keyId`, `issuer`, `signingKey`, `githubToken`), and a Mac Connection without `signingKey` is reported as not holding
every field, so the setup binds none of them until you add it. Without the variable the key is read from
`release-signing.pem`. The `.p8` from a variable goes to a temporary folder only you can read, removed when the run
ends (success, failure, time limit or a stop); the PEM stays in memory. No value is ever shown in the output or the log. Replacing a value inside the Connection does not
ask again; pointing a variable at another Connection or field does.

### The checklist in Needs you

`--check-setup` checks the computer and prints one line per check, `ok    <what>: <said>` or
`FAIL  <what>: <message>`, each FAIL saying what to do ("Add the Connection Release keys (Mac) with fields key, keyId,
issuer, signingKey, githubToken", "At the Mac: answer Always Allow on the keychain prompt for codesign", "Install Xvfb: sudo dnf
install xorg-x11-server-Xvfb"). Each secret is reported as found, with its source (the Connection variable or the
file), or missing, never with its value.

The result is one checklist entry under Needs you for the team and platform, updated in place: each line shows ok or
the FAIL message as written. **Check again** runs the check once more; the entry closes when every line is ok. A
watcher run that fails for a setup reason posts the same checklist. When `scripts/release-platform.mjs` changes on
`main`, the checklist shows "the release script changed: update the checkout and approve it again", with one action
that updates the team's checkout; the program then asks for your approval again as usual.

### By hand (the alternative)

The same setup can be made by hand, with the key files instead of a Connection. The release program's entry:

| Field | Value |
|---|---|
| Team | one per computer, e.g. **MacOS Deploy** on the Mac, **Linux Deploy** on Linux, with the repository `djlsystems/Yawble` |
| Program | `node` (its full path) |
| Arguments | `scripts/release-platform.mjs`, `--platform`, `mac` (or `linux`) |
| Runs in | the repository, folder `.` |
| Time limit | `5400` (npm installs, the .NET publish, the build and, on the Mac, notarization) |
| Name | `release-mac` (or `release-linux`), set to **Always allow** |
| Check afterwards (Advanced) | the release page: its `-mac-arm64.dmg`, `.zip`, `SHA256SUMS-mac` and `.sig` (or `-linux-x64.tar.gz`, `SHA256SUMS-linux` and `.sig`) |

What it does: it picks the newest published release named `v<yyyy.mm.dd.N>`, stops with "nothing to do" when the
release already has all of the platform's files, and finishes a release that has only some of them (below). Otherwise it
builds at that tag in its own clone (`~/yawble-release/<platform>-build`, never your checkout), after checking the tag is on `origin/main`,
checks every file against its checksum list, and starts the built app as a person would get it (Linux: unpacked from
the tarball; macOS: the signed `Yawble.app`): `packaging/smoke-installed.mjs` must see its window with the bundled
core, and `ELECTRON_RUN_AS_NODE=1` must not make it act as Node. Only then does it upload, with `gh release upload`
(never `--clobber`), and check the release lists each file at its size. Its last line is `RESULT: ...`. One run at a
time per platform. Its programs get the `node` that runs it and `~/.dotnet` first on PATH (a host task's own PATH is
small), so the build uses the same Node and .NET SDK as a build by hand.

When the connection to GitHub fails, it tries again for about 15 minutes in all before it ends. On a release that has
only some of the platform's files, it uploads only the missing ones, from the build still on this computer's disk. It
never replaces or deletes a file of the release. Its exit code says how it ended:

| Exit code | Meaning |
|---|---|
| 0 | uploaded, finished a partial release, or nothing to do |
| 3 | a person must look: the release has files that differ from the build on disk, or that cannot be checked |
| 6 | the connection failed until the 15 minutes were up, or a half-sent file on GitHub did not complete; trying again later may work |
| any other | it failed; the `RESULT:` line says why |

The computer needs, once (the checklist names each one that is missing):
- `GH_TOKEN` from the Connection, or `gh auth login` done for the account that may upload to the repository's
  releases; Node.js 22, .NET and git.
- A .NET SDK that carries runtime 10.0.16 or later (10.0.405 is one): the build refuses an older runtime. See
  [development.md](development.md).
- macOS: the Developer ID Application identity in the login keychain, and an App Store Connect API key for
  notarization: the Connection's `key`, `keyId` and `issuer`, or the file `~/.config/yawble-release/notary.json`: `{ "key": "<path of AuthKey_XXXX.p8>", "keyId": "<Key ID>",
  "issuer": "<Issuer ID>" }`, the `.p8` readable only by you. The key needs no keychain, so notarization works with the
  screen locked. (`{ "profile": "<notarytool keychain profile>" }` works too, while the screen is unlocked.)
- macOS: `codesign` may use the Developer ID key without asking. Each run first signs a scratch file with a one-minute
  limit, so a keychain prompt fails the run at once instead of hanging the build: answer it once at the Mac with
  **Always Allow**.
- Linux: `xvfb-run` (`sudo dnf install xorg-x11-server-Xvfb`) for the smoke check, since a host task has no display;
  without it, and without a display, nothing is uploaded.
- Both: the release key (EC P-256), from `LINUX_RELEASE_SIGNING_KEY` or in `~/.config/yawble-release/release-signing.pem`
  (its first name, `linux-signing.pem`, still works). The script signs the platform's checksum list (`SHA256SUMS-mac` or
  `SHA256SUMS-linux`) with it into `SHA256SUMS-mac.sig` or `SHA256SUMS-linux.sig`, checks that signature against the
  key the app pins (`ReleaseSignature.cs` at the tag), and checks the written files again just before the upload: a
  `.sig` that does not verify, or any of the platform's files missing, uploads nothing. The app offers a Mac or Linux
  update only with a valid `.sig`, so the same key must be on the Mac and on the Linux computer.

The script `scripts/release-watcher` (the one-request setup makes it; by hand, import it on the Scripts page and
enable it on the team) starts it: an **Every**
trigger of 5 minutes asks GitHub's API for the releases (allow `api.github.com` for the team), and when the newest one
lacks any of the platform's files (none are there, only some are, or one whose upload did not complete) it runs the host
task named in its `task` setting, with `platform` set to `mac` or `linux`. It tries a release at most `maxAttempts`
times (3), then reports that it gave up. When the last try ended with exit code 6 (the connection failed, or a half-sent
file on GitHub never completed), that report carries its reason, the text of the `RESULT:` line. Three failed runs in a
row put a question in Needs you. What does not use up a try:
- A try the app's restart cut short, up to 2 in a row (a third in a row counts, so a restart loop still stops).
- A try the connection ended (exit code 6), up to 6 per release in all. From the 7th each one counts, so a long outage
  still ends in giving up. These runs do not count as failed runs. A successful run starts the count again.
- The watcher's own look at GitHub getting no answer (no connection, a time-out or HTTP 5xx). The run does not fail; after
  12 in a row (an hour at 5 minutes) it reports once that it cannot reach GitHub, and it keeps looking. An HTTP 4xx
  fails the run.

When the host task ends with exit code 3, the watcher reports once what a person must look at, with the text of the
`RESULT:` line. It does not run the host task for that release again until the platform's files on it change (a name, a
size or an upload's state), and then only within the tries that are left.

The watcher itself is a script, so it runs on Node.js 22 or later inside the team's sandbox (see
[Scripts](features.md#scripts) for where the app looks for it):
- Linux: a system Node.js in `/usr/local/bin`, `/usr/bin` or `/bin` is used first and needs no grant
  (also when it is really `nodejs` or `node-22` behind a `node` link; a link there into the home is granted like a
  per-user install). Without one of 22
  or later, the app looks on its own PATH, then in `~/.local/bin`, `~/.local/node/bin`, nvm's
  `~/.nvm/versions/node/*/bin`, Volta's `~/.volta/tools/image/node/*/bin` and fnm's `node-versions/*/installation/bin`
  (`$FNM_DIR`, `~/.local/share/fnm`, `~/.fnm`), newest version first, following links. The run gets that Node.js's real `bin`
  folder on its PATH and only its own install folder read-only (`~/.local/node`, `~/.nvm/versions/node/v22.11.0`),
  never the home folder, `~/.local` or `~/.nvm`. A Node.js unpacked straight into `~/.local` is granted as the single
  file `~/.local/bin/node` and `~/.local/lib/node_modules`.
- macOS: the app's PATH, `/etc/paths`, `/etc/paths.d` and `/opt/homebrew/bin`, `/usr/local/bin`. A Homebrew Node.js gets
  its keg and the kegs of the libraries it loads read-only, and each `<prefix>/opt/<formula>` link those libraries are
  loaded through, as the link itself (`/opt/homebrew/opt/libuv`; never `/opt/homebrew/opt`). With OpenSSL among them it
  also gets `<prefix>/etc/openssl@3` (openssl.cnf) and the folder its `cert.pem` link leads to inside the prefix
  (`<prefix>/etc/ca-certificates`), so a fetch to https://api.github.com finds its CA store. Intel Macs: the same under
  `/usr/local` (`/usr/local/opt`, `/usr/local/Cellar`, `/usr/local/etc`), never `/usr/local` itself. A nodejs.org one
  gets the single file `/usr/local/bin/node` and `/usr/local/lib/node_modules`.
The host task (`release-platform.mjs`) runs outside the sandbox with the `node` named in its Program field.
A try by hand: `node scripts/release-platform.mjs --platform linux --dry-run` says what it would do and changes nothing.
`--check-setup` checks the computer itself, with no release needed and nothing built or uploaded: gh signed in, git,
Node.js 22, npm and .NET found on the PATH a host task gets, `GH_TOKEN` (when given) able to see the repository's
releases, and on macOS that notarytool signs in with the notary key and `codesign` uses the Developer ID key without
a prompt; on both that the release key's signature verifies with the pinned key; on Linux that `xvfb-run` is there.
The one-request setup adds it as the second program (`release-mac-check`, arguments `scripts/release-platform.mjs`,
`--platform`, `mac`, `--check-setup`); by hand, add it the same way. Press **Run now** on it once while someone is at
the Mac, to answer the keychain's **Always Allow** for the app.

## Example: signing yawble-agent's checksums, unattended (Linux)

Step 4 of yawble-agent's release (its `docs/releasing.md`) signs `SHA256SUMS` with the Yawble release key, which is kept
on one Linux computer only (`GNUPGHOME=~/.config/yawble-release/gnupg`, fingerprint
`AB950405E905E2EA5AC9D6846E1BD9854D1BD0C3`). On that computer's **Linux Deploy** team:

| Field | Value |
|---|---|
| Program | `node` (its full path) |
| Arguments | `scripts/agent-checksums-sign.mjs` |
| Runs in | the repository, folder `.` |
| Time limit | `1800` |
| Name | `agent-checksums-sign`, set to **Always allow** |

It lists djlsystems/Yawble-agent's **draft** releases titled `staging <v> (not a release)` and takes the oldest that has
`<v>.sealed` (Windows uploads it after its seal stage: one line, the sha256 of the sealed `SHA256SUMS`), `SHA256SUMS`
and the three builds, and no `SHA256SUMS.asc`. It downloads them into a new temp folder, checks the sha256 of
`SHA256SUMS` is the sealed one, that it lists exactly the three builds and that each matches (`sha256sum -c`), signs it
with gpg (never prompting), verifies the signature is by exactly that fingerprint, checks the draft did not change
meanwhile, and only then uploads `SHA256SUMS.asc` (never `--clobber`). Published releases and tags are never touched;
nothing is deleted; the private key is only ever used by gpg. A draft that fails a check is reported once and tried
again only when its files change. `--dry-run` says what it would do and changes nothing.

The script `scripts/agent-signer` runs it on an **Every** trigger of 5 minutes (drafts are only visible to the
person's `gh` sign-in, so the host task does the looking) and reports one line per draft it handled:
`<v>: signed` or `<v>: not signed: <the failing check>`. It needs no network allow.
