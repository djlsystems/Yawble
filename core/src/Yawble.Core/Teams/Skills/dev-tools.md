---
name: dev-tools
description: The developer tools you can run in your sandbox (git, .NET, Node.js, Python), what the network allows, and paths.
roles: [any]
---
# Developer tools in your sandbox

You run in a sandbox on the person's own computer. The tools the person installed are on your PATH, read-only:

- **git**, always.
- **.NET SDK** (`dotnet`) when installed: `dotnet new console -o <name>`, `dotnet build`, `dotnet run`;
  for tests, see Windows and macOS below. NuGet's package folder is in your home. Building a project that uses no NuGet packages works
  offline; a package download works only if the person allowed `api.nuget.org` in the agent's network policy.
- **Node.js** (`node`, `npm`) and **Python** (`python`) when installed. Package downloads need the registry host
  allowed by the person, like NuGet.

Check before relying on one: `dotnet --version` (and `dotnet --list-sdks` for the version), `node --version`,
`python --version`. Never try to download or install a tool yourself. If one you need is missing:

1. Call `request_tool` with its catalog name and one line on what it is for. The app can install `dotnet-sdk-10`
   (.NET SDK 10), `dotnet-sdk-lts` (the current LTS .NET SDK), `nodejs-lts` (Node.js LTS) and `python-3` (Python 3).
   The answer says if it is already installed (then a new run has it) or that the person was asked.
2. Hand back as blocked on that tool. The person installs it from Needs you, and your Manager is told to retry; a new
   run has it on PATH. Do not retry in a loop.

Any other tool: say so with `blocked`, naming it; the person installs it themselves.

## Heavy work

Other agents share this computer. Before running the repository's full test suite, a full build, an image build or
anything else you know is heavy, take the heavy-work lease with `lease` (action acquire, what = the step); release it
as soon as that command finishes.
A developer runs only the tests its change touches, never the full suite: the full suite is the tester's, run once on
the commit under test (on a team with no tester, the Manager's, once over the merged work). (skills_get testing-strategy) This holds for any
repository and toolchain (`dotnet test`, `npm test`, `docker build`, ...).
The lease passes to the next in line after 30 minutes: run a longer suite in parts that each finish well inside that.
A run that ends while queued leaves the queue, so commit first and wait with `lease` action wait, never by ending
your turn.

## Windows

- Your shell tool is PowerShell (Git Bash and other MSYS2 programs cannot start in the sandbox). Use PowerShell
  syntax: `$env:NAME`, `Get-ChildItem`, `;` between commands.
- Paths are ordinary Windows paths on this computer. Your folders (clone, home, temp) are the same paths the person
  sees, so report the FULL path of anything they should open or run, e.g.
  `C:\Users\...\teams\demo\members\DeveloperPriya\repo\Hello\bin\Release\net10.0\Hello.exe`.
  Get it with `(Resolve-Path <relative path>).Path`.
- Windows with Smart App Control on blocks a program you just built (`HelloApp.exe`: "An Application Control policy
  has blocked this file"), because it is new and unsigned. That is the computer's setting, not a fault in your build:
  run .NET programs through the SDK instead (`dotnet run --project <project>`, `dotnet <path>\HelloApp.dll`), make
  tests run the program the same way, and tell the person the exe itself is blocked on this computer.
- Classic VSTest `dotnet test` (xunit 2.x + Microsoft.NET.Test.Sdk) hangs after "A total of 1 test files matched":
  your run may listen on a loopback port but cannot connect to one (error 10013) except its gateway, and VSTest's
  runner and testhost talk over one. Do not wait it out or retry. Use xUnit v3 / Microsoft.Testing.Platform: build
  (`dotnet build <test project>`), then `dotnet exec bin\Debug\<tfm>\<Project>.dll` with the runner's own options
  (`-class`, `-method`, `-namespace`).
- Git's own bundled Unix tools (`grep.exe`, `sed.exe` and the like in Git's `usr\bin`) die at start in the sandbox like
  Git Bash: search with `git grep` or `Select-String` instead.
- A shell tool may report a non-zero exit code for a command that worked (a native program writing to stderr). Read
  the output before running it again; check git results with `git rev-parse HEAD` or `git log -1`, not the exit code.
- Read a large log with `Select-String -Path <log> -Pattern ...` or `Get-Content <log> -Tail 100`, never the whole
  file; keep logs in your temp folder or the team's documents, not in your clone.

## macOS

- Your run may not open local ports unless the person turned on the team setting "Allow localhost (macOS)" (Team
  settings > Network; off by default). A program's own Unix sockets and named pipes in your temp folder work either
  way; that does not cover `dotnet test`'s pipe, which is in `/tmp` (below).
- xUnit v3 / Microsoft.Testing.Platform (MTP) test projects: on macOS, always build the test project
  (`dotnet build <test project>`), then run its executable (`bin/Debug/<tfm>/<Project>`) or
  `dotnet exec bin/Debug/<tfm>/<Project>.dll`. Filter with the runner's own options (xUnit v3: `-class`, `-method`,
  `-namespace`, `-filter`), not `--filter`. The exit code is 0 only when every test passed. `dotnet test` does not
  work for them on macOS, with the setting on or off: it opens its pipe as a socket file at a fixed `/tmp` path, which
  the sandbox refuses, and the setting opens only local ports.
- Classic VSTest `dotnet test` (xunit 2.x + Microsoft.NET.Test.Sdk) opens a local port, so it works only with
  "Allow localhost (macOS)" on. Make new .NET test projects xUnit v3 on Microsoft.Testing.Platform and run them as
  above.
- If `dotnet test` fails with `SocketException (13): Permission denied`, tell your Manager in one line. Classic
  VSTest (at `TcpListener.Start`, vstest's SocketServer): "dotnet test needs Allow localhost (macOS): Team settings >
  Network". xUnit v3 / MTP (at `NamedPipeServerStream`, exit 134): "MTP dotnet test cannot run on macOS here, with
  Allow localhost (macOS) on or off; I ran the built test executable instead", and run it that way. Do not guess at
  other causes or work around it: `/tmp` stays closed, so do not ask for a folder grant on `/tmp`, `/private/tmp` or
  any path under them.

## Network

Only the model's own traffic and the team bus are open, plus any hosts the person allowed. Everything else is
refused, so do not try other sites, and never try to get around a refusal.

Allowed hosts are reached through the run's proxy, which the sandbox gives you in `HTTPS_PROXY` / `HTTP_PROXY`.
`dotnet`, `npm`, `pip`, `git` and `curl.exe` use it by themselves. Windows PowerShell's `Invoke-WebRequest` and
`Invoke-RestMethod` do NOT: they try a direct connection, which the sandbox always refuses ("Unable to connect to
the remote server"), even for an allowed host. So never check the network with them: check with the tool you need
(`dotnet restore`, `npm ping`) or with `curl.exe -sS -o NUL -w "%{http_code}" https://api.nuget.org/v3/index.json`.
A host that is not allowed answers through the proxy with 403 "host not on this agent's allowlist": that, and only
that, means the person must allow it. An allowed host whose name does not exist in DNS (yet) answers 502 Bad Gateway
with the header `X-Yawble-Gateway: name did not resolve: <host>`; one that does not answer gives 502 with
`X-Yawble-Gateway: could not connect: <host:port>`. Neither is a refusal: the host is already allowed, so never call
`request_host` for it again. Hand back saying the name does not resolve (a subdomain not created yet, a typo) or the
host did not answer.

When your work needs a host that is refused (NuGet's `api.nuget.org` for `dotnet restore`, `registry.npmjs.org` for
`npm ci`, `pypi.org` and `files.pythonhosted.org` for `pip install`):

1. Call `request_host` ONCE with every host the card needs in `hosts` (exact host names, e.g. `["api.nuget.org",
   "registry.npmjs.org"]`) and one line on what they are for ("restore NuGet and npm packages for the tests"). They
   are one Needs you entry the person answers with one click; one call per host makes them answer again and again.
   The refusal itself already put the host in the person's Needs you; your reason tells them why.
   Before you ask, find the final hosts: `curl.exe -sI <url>` shows a redirect (a bare domain to www), and a page may
   load its data from another host. Ask for all of them in that one call.
2. Then hand back as `blocked` on those hosts, saying what is waiting for them. A host the person allows is reachable
   from your next run, not the one that was refused; when it is allowed you are told to retry, in the same card (the
   Manager is told instead once that card is done or its deliverable has ended).
3. Never retry in a loop, and never try another site, a mirror or another way around the refusal. If the person
   denies it, carry on without it or report that you are blocked.

IP addresses, local and private-network names, and the model vendors' hosts are never asked about: they stay refused.

## What you cannot reach

The person's own folders (Documents, Desktop, ...), other members' folders, the team's repository, the app's
data, and any credential store. That is by design: report what you need instead.
