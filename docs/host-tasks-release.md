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
  a registry enough (30 to 60 minutes): the asker can ask for it, and you can change it under **Advanced**. The
  program and everything it started is stopped at the limit.
- **A small environment.** A program gets only the basic variables (`PATH`, `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`,
  `TEMP`, `ProgramFiles`, ...; `TERM=dumb`, `CI=1`, `NO_COLOR=1` are set), plus **a secret from a Connection**: a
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
  the command, the script, a file under **Extra files whose change asks you again**, or the secret's place changes,
  and the new request shows what changed. Replacing an expired token inside a Connection does not ask.
- **The list.** What you allowed is in **Settings > Integrations > Programs agents may run**, per team. **Advanced**
  on an entry holds its name, time limit, secret, **What to check after it ran** (a health URL, a release page: it
  goes back to whoever asked with the result, so they know what to look at) and the extra files. Saving an entry asks
  you again the next time. **Ask me each time** keeps the entry and asks before every run; **Revoke** takes it off
  the list.

## Asking for it

Ask in your own words: "make a release", "deploy the cloud". The Concierge, or the team's Manager, runs the entry
that fits when the list has one, and asks for the program when it has none. A request appears under the bell and on
the team's page. Answer **Allow once** (or **Always allow for this team** for a job you run often). The result and
the log path come back when the run ends; then check what **What to check after** says.

You can also press **Run now** on the entry: the same checks, no request.

## Example: the Yawble desktop release

The repository's `scripts/release.ps1` checks that the checkout is clean and on `origin/main`, runs the suites, tags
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
   **A secret from a Connection**, from a field of a Connection. (Built by hand, the script also reads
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
   | Extra files whose change asks you again | `scripts/release-functions.ps1`, `packaging/**` |
   | What to check after it ran | `https://github.com/djlsystems/Yawble/releases/latest shows the new version with the installer and SHA256SUMS` |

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
   registry `djlacr` with `az acr build`, rolls the container app `yawble-cloud` (resource group `yawble-cloud`) onto
   it and waits for `https://cloud.yawble.ai/api/health` to answer the new version. `-Version <yyyy.mm.dd.N>`
   ships with that desktop release, `-Release` is a cloud-only release, `-DryRun` prints what it would do. It takes
   no input.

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
| Time limit | `2400` (the script waits up to 20 minutes for the image build and 5 for the new revision) |
| Name | `deploy-cloud` |
| Extra files whose change asks you again (Advanced) | `scripts/version-functions.ps1`, `Dockerfile`, `remote-ui.lock.json` |
| What to check after it ran (Advanced) | `https://cloud.yawble.ai/api/health answers 200 with the new version` |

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
| Time limit | `3600` (a screens image build, then the deploy's image build and rollout) |
| Name | `deploy-cloud-with-screens` |
| Extra files whose change asks you again (Advanced) | `scripts/deploy.ps1`, `scripts/version-functions.ps1`, `Dockerfile`, `remote-ui.lock.json`, `remote-ui-build/**` |
| What to check after it ran (Advanced) | `https://cloud.yawble.ai/api/health answers 200 with the new version` |

Adding `scripts/deploy.ps1` and `remote-ui-build/**` to the extra files, beside the script the command names, means a
change to any step asks you again. The setup is the same as for `deploy-cloud` (`az login` with rights on
`yawble-cloud` and `djlacr`). The same script with `-DryRun` is again a cheap first request to allow.

Do not split the job into two programs that must run in order (a screens build, then the deploy): each would be
allowed and run on its own, and nothing would stop the second one running when the first one failed.

Ask: "deploy the cloud". Allow it; the result holds the rollback command the script printed, and **What to check
after** says where to confirm it is live.

## Example: the macOS and Linux parts of a desktop release, unattended

`scripts/release.ps1` publishes a release with the Windows installer. A computer that builds another platform's files
runs `scripts/release-platform.mjs` for it, started by a script instead of a person, so no one has to ask:

| Field | Value |
|---|---|
| Team | one per computer, e.g. **MacOS Deploy** on the Mac, **Linux Deploy** on Linux, with the repository `djlsystems/Yawble` |
| Program | `node` (its full path) |
| Arguments | `scripts/release-platform.mjs`, `--platform`, `mac` (or `linux`) |
| Runs in | the repository, folder `.` |
| Time limit | `5400` (npm installs, the .NET publish, the build and, on the Mac, notarization) |
| Name | `release-mac` (or `release-linux`), set to **Always allow** |
| What to check after it ran (Advanced) | the release page: its `-mac-arm64.dmg`, `.zip`, `SHA256SUMS-mac` and `.sig` (or `-linux-x64.tar.gz`, `SHA256SUMS-linux` and `.sig`) |

What it does: it picks the newest published release named `v<yyyy.mm.dd.N>`, stops with "nothing to do" when the
release already has the platform's files and refuses when it has only some of them. Otherwise it builds at that tag in
its own clone (`~/yawble-release/<platform>-build`, never your checkout), after checking the tag is on `origin/main`,
checks every file against its checksum list, and starts the built app as a person would get it (Linux: unpacked from
the tarball; macOS: the signed `Yawble.app`): `packaging/smoke-installed.mjs` must see its window with the bundled
core, and `ELECTRON_RUN_AS_NODE=1` must not make it act as Node. Only then does it upload, with `gh release upload`
(never `--clobber`), and check the release lists each file at its size. Its last line is `RESULT: ...`. One run at a
time per platform. Its programs get the `node` that runs it and `~/.dotnet` first on PATH (a host task's own PATH is
small), so the build uses the same Node and .NET SDK as a build by hand.

The computer needs, once:
- `gh auth login` done for the account that may upload to the repository's releases; Node.js 22, .NET and git.
- macOS: the Developer ID Application identity in the login keychain, and an App Store Connect API key for
  notarization in `~/.config/yawble-release/notary.json`: `{ "key": "<path of AuthKey_XXXX.p8>", "keyId": "<Key ID>",
  "issuer": "<Issuer ID>" }`, the `.p8` readable only by you. The key needs no keychain, so notarization works with the
  screen locked. (`{ "profile": "<notarytool keychain profile>" }` works too, while the screen is unlocked.)
- macOS: `codesign` may use the Developer ID key without asking. Each run first signs a scratch file with a one-minute
  limit, so a keychain prompt fails the run at once instead of hanging the build: answer it once at the Mac with
  **Always Allow**.
- Linux: `xvfb-run` (`sudo dnf install xorg-x11-server-Xvfb`) for the smoke check, since a host task has no display;
  without it, and without a display, nothing is uploaded.
- Both: the release key (EC P-256) in `~/.config/yawble-release/release-signing.pem` (its first name,
  `linux-signing.pem`, still works). The script signs the platform's checksum list (`SHA256SUMS-mac` or
  `SHA256SUMS-linux`) with it into `SHA256SUMS-mac.sig` or `SHA256SUMS-linux.sig`, checks that signature against the
  key the app pins (`ReleaseSignature.cs` at the tag), and checks the written files again just before the upload: a
  `.sig` that does not verify, or any of the platform's files missing, uploads nothing. The app offers a Mac or Linux
  update only with a valid `.sig`, so the same key must be on the Mac and on the Linux computer.

The script `scripts/release-watcher` (import it on the Scripts page, enable it on the team) starts it: an **Every**
trigger of 5 minutes asks GitHub's API for the releases (allow `api.github.com` for the team), and when the newest one
has none of the platform's files it runs the host task named in its `task` setting, with `platform` set to `mac` or
`linux`. It tries a release at most `maxAttempts` times (3); three failed runs in a row put a question in Needs you.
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
Node.js 22, npm and .NET found on the PATH a host task gets, and on macOS that notarytool signs in with notary.json and
`codesign` uses the Developer ID key without a prompt; on both that the release key's signature verifies with the
pinned key; on Linux that `xvfb-run` is there. Add it as a second program on the team (`release-mac-check`, arguments
`scripts/release-platform.mjs`, `--platform`, `mac`, `--check-setup`) and press **Run now** once while someone is at
the Mac, to answer the keychain's **Always Allow** for the app.
