// The (i) texts of Settings, by tab: for each label a person could not understand on its own, a plain explanation and
// an example. Each tab's component shows its own with InfoTip; keeping them here keeps their wording in one place.

export const generalTips = {
  updatesAuto:
    'Yawble looks for a newer version when it starts and every 6 hours. A new version is downloaded and checked to be really from Yawble, ' +
    'but nothing changes until you choose Restart to update. For example, turn this off on a computer where you choose when to update, and use Check now instead.',
  keepDaily:
    "How many of the daily backups of Yawble's database are kept; when there are more, the oldest daily backup is removed. " +
    'For example, 7 keeps one week: the backup made on day 8 removes the one from day 1.',
};

export const agentsTips = {
  detect:
    'Looks again for the agent CLIs installed on this computer, with their versions and sign-in. ' +
    'For example, after you install Codex in your own terminal, press Detect again and its tile says Found.',
  terminal:
    "Terminal opens the agent's own interactive session in the terminal pane, inside the sandbox, with no prompt. " +
    'For example, use it to ask the agent something yourself, the way a member of a team would run.',
  test:
    'Test opens the same session with a diagnostic prompt: the agent reports its version, its working folder and home folder, and ' +
    'whether it can read and write where it should. For example, run it after an update to see the agent still works in the sandbox.',
  commandLine:
    "Shows the exact command and arguments Yawble starts this agent with, for a team member's run and for a terminal session. " +
    'For example, look here to see which model a run asks for.',
  model:
    'The model this agent uses when the member, role or team does not pick one ("Default model" on its tile). ' +
    'For example, pick a faster, cheaper model for an agent you use for routine reviews.',
  duplicate:
    'Makes your own agent based on this one, with its own name, default model and arguments: you may add arguments and remove built-in ones; ' +
    'the original stays as it is. For example, duplicate Claude Code as "Claude review" on another model and give it to your reviewers.',
  yawbleAgentModel:
    "Yawble Agent's model calls go to Yawble Cloud, with the access this computer's Cloud Link gives: there is no separate sign-in. " +
    'Link this computer (Settings → Cloud Link) and keep its yawble-agent item on there; ' +
    "each run's calls then go through the app's gateway to Yawble Cloud's model proxy and are billed to the computer's organization. " +
    'The agent never sees the access token: the gateway adds it to each request. ' +
    'The access ends when the computer is detached or moves to another organization, when the organization turns yawble-agent off, ' +
    'or when the person who connected the computer leaves the organization; this line then says why. ' +
    'For example, when this line says Ready, press Test ▶ on this tile.',
};

export const conciergeTips = {
  defaultAgent:
    'The agent CLI a new Concierge conversation runs on. "First available on this computer" takes, in a fixed order (Claude Code, Codex, Grok, ' +
    'Copilot, Antigravity), the first agent CLI that is installed and signed in; when none is, Claude Code. ' +
    'Conversations you already have keep their own agent. For example, pick Codex here and your next new conversation runs on Codex.',
  notesLimit:
    "The Concierge's notes are its memory between conversations: where your work stands and what you prefer. Every turn reads them whole, " +
    'so a higher limit remembers more but makes each turn longer. Near the limit it shortens them itself. For example, 10,000 characters is about three pages of text.',
  lessonsLimit:
    'Lessons are short rules the Concierge writes after a plan that cost time, so it does not repeat the mistake; every turn reads them. ' +
    'Near this limit its next retrospective merges similar lessons and drops the least useful. ' +
    'For example, "Ask which repository before planning a change" is one lesson of about 50 characters.',
};

export const teamsTips = {
  defaultAgents:
    'The Manager and members the New Team dialog fills in for you, each on an agent CLI. A member ticked "On new teams" is in every new ' +
    "team's list; one not ticked is offered there with one click. For example, a ticked row Tester on Codex puts a Codex tester in every new " +
    'team, given a first name from Member names below.',
  hireList:
    'The roles the Manager of a new team may hire, each on an agent and model; a role not on the list cannot be hired. How many is guidance: ' +
    'the Manager is told the number you want (Count) or how many per busy member of another role (Ratio), but Yawble does not stop it hiring more. ' +
    'With no rows the Manager may hire anyone. For example, Tester with Ratio "1 per 3 Developer busy" asks the Manager for about one tester per three busy developers.',
  country:
    "The country Generate takes first names from: it asks the Concierge's default agent for 100 popular first names there, which replace the list. " +
    'For example, pick Japan to get names such as Haruto and Yui. Nothing is kept until you press Save.',
  roles:
    'A role is a job a team can hire for: a one-word name, the job (which becomes the member\'s standing instructions), and a suggested agent and model. ' +
    'For example, a role Reviewer with the job "Reviews each change for bugs and missing tests" on Claude Code.',
};

export const scriptsTips = {
  tellOtherTeams:
    'A tell is how a script hands work to an agent: it gives a member a task, the way a Manager does. On, a script may tell a member of another ' +
    'team when it names that team; off, only members of its own team. For example, a nightly script of team Web that tells team Docs to update ' +
    'the changelog needs this on.',
  runLimit:
    "The most script runs that go at the same time, across all teams. A run beyond it waits until one finishes. Agents' runs have their own limit " +
    '(Guardrails, Global run limit). For example, with 4, a fifth script run starts when one of the four ends.',
};

export const networkTips = {
  certChecks:
    "Before a program trusts an https site, it may ask the company that issued the site's certificate whether the certificate was withdrawn " +
    "(an OCSP or CRL check). These checks go to the hosts below over plain http, so every run's gateway lets them through without asking you. " +
    'For example, a git clone from GitHub may check its certificate with ocsp.digicert.com.',
  hosts:
    'Each line is a host the checks may reach and who runs it. A name starting with *. covers every name under it, not the name itself; ' +
    '"only /pki/" means only addresses under that path. For example, *.digicert.com covers ocsp.digicert.com but not digicert.com.',
};

export const skillsTips = {
  name:
    'The name agents load the skill by, so keep it short: lower-case words joined by hyphens. For example, release-notes.',
  description:
    'One line that tells an agent when to load this skill; agents see only this line until they load it. ' +
    'For example, "Writing the release notes for a version: format, tone and where they go".',
  roles:
    'Which members see this skill in their list: the Manager, the members, or everyone. Others never see it. ' +
    'For example, a skill on how to plan cards is offered to the Manager only.',
  body:
    'What the agent reads when it loads the skill, written in Markdown (# headings, - lists, ``` code blocks). ' +
    'For example, a heading "## Steps" followed by a numbered list of the commands to run.',
};

export const guardrailsTips = {
  maxConcurrent:
    'The most agent sandboxes running at the same time on this computer, counting the runs of every team; ' +
    'the Terminal and Test sessions on the Agents tab take no place. ' +
    "A run beyond it waits its turn. For example, with 4, a fifth member's run starts when one of the four finishes.",
  heavyWork:
    'Agents take a turn before heavy work such as a full test suite or a full build, so the computer is not overloaded. This is how many may do ' +
    'heavy work at once; the others wait. For example, with 1, two developers who both want to run all the tests do it one after the other.',
  runMemory:
    'A start gate on the memory all agent runs use together, counting the runs of every team (runs on this computer outside a sandbox do not count). ' +
    'A run waits to start while the agent runs already going use this much memory, and starts once enough is free. ' +
    'A running run is never stopped by it, and one run can always start when no other run is going. ' +
    "Empty uses the default, 60% of this computer's memory. For example, with 8 GB, a queued run waits while the running ones use 8 GB or more.",
  kernelPoolWarn:
    "The kernel paged pool is memory Windows keeps for drivers and the system itself; a leaking driver makes it grow until a reboot. " +
    "Settings > Health warns when it reaches this share of the computer's memory, a whole number from 5 to 95 and lower than the hold. " +
    'For example, with 25 on a 32 GB computer, Health warns once the paged pool reaches 8 GB.',
  kernelPoolHold:
    "When the kernel paged pool reaches this share of the computer's memory, new agent runs are held instead of starting, a whole number from 5 to 95 and higher than the warning. " +
    'A reboot clears the pool, or Run anyway (in Settings > Health) lets them start. ' +
    'For example, with 40 on a 32 GB computer, new runs are held once the paged pool reaches 12.8 GB.',
  wallTimeout:
    'The longest one run may last, from start to finish, whatever it is doing; then it is stopped. ' +
    'For example, with 2 hours, a run still going after 2 hours is stopped even if it is busy.',
  idleTimeout:
    'A headless run is a member working on its own, with no terminal window. If it makes no call to the team bus (progress, the board, a tell and so on) ' +
    'for this long, it is stopped as stuck; time spent only working with the model does not count as activity. ' +
    'For example, with 15 minutes, a run that works with the model for 15 minutes without reporting progress is stopped.',
  allowHosts:
    "Agents' sandboxes reach the internet only through Yawble's gateway, which lets through these hosts besides the model's own service and the team bus. " +
    'A host is a name like api.github.com; *.digicert.com allows every name under digicert.com but not digicert.com itself. For example, add registry.npmjs.org so agents can run npm ci.',
  grantableRoots:
    "The outer folders a team's policy override may grant its agents; a folder the override adds outside these is refused. " +
    "A team's own folder list and folders granted through the loosen block are not limited by this list. " +
    'For example, with D:\\Projects here, a team override may add D:\\Projects\\website, but not C:\\Users.',
  readonly:
    'Folders every agent may open and read but never change. For example, a folder of reference documents or a shared SDK.',
  readwrite:
    'Folders every agent may read and change. For example, a shared output folder that every team writes its reports into.',
  denied:
    'Folders no agent may read or write, even inside a folder allowed elsewhere. For example, the folder with your private keys or tax papers.',
  clipboard:
    'Whether a program in a sandbox may use your clipboard. Only none is accepted for now: saving any other choice is refused, so a sandboxed ' +
    'program never reads or writes your clipboard. For example, an agent cannot see a password you just copied.',
  backend:
    "The part of the operating system that walls each run off from the rest of this computer: ProcessContainer on Windows, bubblewrap on Linux, " +
    'Seatbelt on macOS. For example, on Windows every run is a ProcessContainer.',
  guardrailCheck:
    'Starts a test program in a sandbox under these rules alone and has it try to get out: write outside the allowed folders, read the app\'s data or ' +
    '~/.ssh, reach the network directly. Every try should be blocked. For example, run it after loosening a rule to see nothing else opened up.',
};

export const integrationsTips = {
  cli:
    'A CLI is a command-line tool installed on this computer, such as gh (GitHub) or az (Azure). It runs outside the sandbox with your own sign-in; ' +
    'agents ask to run its commands and get only the output. For example, add gh and allow "gh pr list" so agents can see your pull requests. ' +
    'When an ask names a commit, "Always allow, any commit" allows that exact line with any commit of the team\'s repository; ' +
    'its rule shows <commit> in place of the commit.',
  api:
    'An API is a web service agents call by its address, signing in with a Connection; Yawble reads its description and lists its actions. ' +
    "A website is a site an agent uses in a browser window here. For example, add https://api.example.com as an API, or your company's intranet as a website.",
  mcp:
    'An MCP (Model Context Protocol) server is a small program that gives agents extra tools, such as a database or a ticket system. ' +
    'Add one by the command that starts it or by its web address. For example, npx @modelcontextprotocol/server-filesystem.',
  connections:
    'A Connection is a saved sign-in: an API key or token, a website login or an email account. It stays on this computer, masked, and is never given ' +
    'to an agent; your APIs and programs sign in with it. For example, a GitHub token that the GitHub API signs in with.',
};

export const linkTips = {
  url:
    'The address of the Yawble cloud site this computer pairs with. Keep the usual address unless your organization runs its own site. ' +
    'For example, https://cloud.yawble.ai/.',
  group:
    "The group of your organization on the site that this computer belongs to; everyone with full access in it can use this computer from a browser. " +
    'For example, the group Platform in the organization Contoso.',
  showCode:
    "Lets people viewing from the browser open the Code browser and read the files in each member's working copy. They cannot change them, and " +
    'files that may hold secrets (such as .env) are never shown. For example, turn it off when the code must not leave this computer.',
  allows:
    'Each line below is a kind of action that otherwise only this computer may do. Ticked, anyone with full access in the workgroup may do it from ' +
    'the browser. For example, tick "Installs and updates" to let a colleague update the agent CLIs from home.',
  signing:
    "A signed call proves an action from the browser came from a person's own approved browser, not from the site alone. Off: not checked. " +
    'Warn: checked, and unsigned calls are noted. Required: only approved browsers may act. Access per person: Full may act, Read only may only look. ' +
    'For example, choose Required once everyone who works from the browser has enrolled theirs.',
};

export const systemTips = {
  sandboxSdk:
    "The version of the sandbox library the core isolates runs with, and of its native part on this computer. " +
    'For example, give both numbers when you report that runs do not start.',
  requestContract:
    'The version of the request format the core sends the sandbox to start a run, and whether optional usage reports (telemetry) are sent. ' +
    'For example, "1.0.0 · optional telemetry off" means no usage data leaves this computer.',
  schema:
    "The changes (migrations) the core has made to the layout of Yawble's database, by name. " +
    'For example, after an update a new name at the end shows the update changed the database.',
  backends:
    'The sandbox technologies the core found on this computer: how strong each is (Tier), what it can do (Capabilities) and what is missing (Warnings). ' +
    'For example, on Windows you should see ProcessContainer with no warnings.',
};

export const healthTips = {
  run:
    'Checks this computer: the database, disk space, the sandbox, git, the agent CLIs, the Cloud Link, Connections, teams and logs. Each line says ' +
    'what is wrong and offers a fix where there is one. For example, a Connection that needs signing in again comes with a button that opens it.',
};

/** Every tab's texts, for checks that each one explains and gives an example. */
export const settingsTips = {
  general: generalTips, agents: agentsTips, concierge: conciergeTips, teams: teamsTips, scripts: scriptsTips, network: networkTips,
  skills: skillsTips, guardrails: guardrailsTips, integrations: integrationsTips, link: linkTips, system: systemTips, health: healthTips,
};
