using System.Text.Json.Nodes;

namespace Yawble.Core.Scripts;

/// <summary>
/// What a new script may start from: a main file and what its script.json declares (the trigger kinds it accepts and
/// its settings). The person names the script; the starter gives it something that runs at once.
/// </summary>
/// <param name="Id">What scripts.create is given ("watch-folder").</param>
/// <param name="Name">The starter's name in the New script form.</param>
/// <param name="Description">One line on what the starter does.</param>
/// <param name="Main">The text of main.js.</param>
public sealed record ScriptStarter(string Id, string Name, string Description, string Main, IReadOnlyList<string> Triggers, IReadOnlyList<ScriptSetting> Settings)
{
    /// <summary>The script.json of a script made from this starter.</summary>
    public ScriptManifest Manifest(string name, string description) =>
        ScriptManifest.New(name, description) with { Triggers = Triggers, Settings = Settings };
}

/// <summary>The starters the app ships. Each uses only Node.js's own modules and the yawble module.</summary>
public static class ScriptStarters
{
    public const string BlankId = "blank";

    private static ScriptSetting Text(string name, string label, string value) => new(name, "string", label, JsonValue.Create(value));

    public static readonly ScriptStarter Blank = new(BlankId, "Blank", "A few lines that run at once: what started the run, a value kept between runs, a result.",
        """
        // What started this run is in `trigger`; `settings` are this script's settings; `saved` keeps values between runs.
        import { trigger, settings, saved, log, tell, output } from 'yawble';

        log('started by', trigger.kind);

        const runs = saved.get('runs', 0) + 1;
        await saved.set('runs', runs);
        log(`this is run ${runs}`);

        await output({ runs });

        """, ScriptManifest.TriggerKinds, []);

    public static readonly IReadOnlyList<ScriptStarter> All =
    [
        Blank,
        new("watch-folder", "Watch a folder", "Handles each new file a folder trigger reports.",
            """
            // Runs when a folder trigger aimed at this script reports new files.
            // Make the trigger on the Triggers page: watch a folder, and aim it at this script.
            import { trigger, settings, log, output } from 'yawble';
            import { extname } from 'node:path';

            const endings = String(settings.endings ?? '').split(',').map((e) => e.trim().toLowerCase()).filter(Boolean);
            const added = trigger.kind === 'folder' ? trigger.added ?? [] : [];
            const files = added.filter((f) => endings.length === 0 || endings.includes(extname(f).toLowerCase()));

            if (files.length === 0) log('no new files to handle');
            for (const file of files) {
              // The known steps for one new file go here.
              log('new file', file);
            }

            await output({ handled: files.length });

            """, ["folder"], [Text("endings", "File endings to handle, separated by commas (empty: every file)", ".jpg,.png")]),
        new("poll-page", "Poll a page", "Checks a web page each time a trigger fires and tells an agent only when it changed.",
            """
            // Checks a web page each time it runs, and tells an agent only when the page changed.
            // Aim an "every" trigger at this script. The page's host must be on the team's network allow list.
            import { settings, saved, log, tell, output } from 'yawble';
            import { createHash } from 'node:crypto';

            if (!settings.url) throw new Error("set the page to check in this script's Settings");

            const response = await fetch(settings.url);
            if (!response.ok) throw new Error(`${settings.url} answered ${response.status}`);
            const hash = createHash('sha256').update(await response.text()).digest('hex');

            const last = saved.get('hash', null);
            await saved.set('hash', hash);
            const changed = last !== null && last !== hash;
            log(last === null ? 'first check: the page is remembered' : changed ? 'the page changed' : 'no change');

            if (changed && settings.member) {
              await tell(settings.member, `${settings.url} changed. Look at what is different and say what it means for us.`);
            }

            await output({ changed });

            """, ["every", "cron", "once"],
            [Text("url", "The page to check", ""), Text("member", "The agent to tell when it changed (empty: nobody)", "")]),
        new("ask-agent", "Ask an agent about each new item", "Asks an agent one question per new file and keeps each answer; the script does the rest.",
            """
            // For each new file a folder trigger reports, asks an agent one question and keeps the answer.
            // The script does the listing and the keeping; the agent does only the part that needs judgment.
            import { trigger, settings, saved, log, tell, output } from 'yawble';

            if (!settings.member) throw new Error("name the agent to ask in this script's Settings");

            const items = trigger.kind === 'folder' ? trigger.added ?? [] : [];
            const answers = saved.get('answers', {});
            let asked = 0;

            for (const item of items) {
              if (answers[item]) continue; // an earlier run asked about it
              const reply = await tell(settings.member, `${settings.question}\n\nItem: ${item}`, {
                reply: { summary: 'string', needsAttention: 'boolean' },
              });
              asked++;
              if (!reply) { log('no reply for', item); continue; } // a Test run without a made-up reply
              answers[item] = reply;
              await saved.set('answers', answers); // stored at once: a later failure keeps what is answered
              log(item, '->', reply.summary);
            }

            await output({ asked });

            """, ["folder"],
            [Text("member", "The agent to ask", ""), Text("question", "What to ask about each item", "Describe this item in one sentence, and say whether it needs attention.")]),
        new("daily-report", "A daily report", "Writes a dated report into the team's documents each time it runs.",
            """
            // Writes a short report into the team's documents each time it runs. Aim a daily trigger at this script.
            import { settings, saved, folders, log, output } from 'yawble';
            import { mkdirSync, writeFileSync } from 'node:fs';
            import { join } from 'node:path';

            if (!folders.documents) throw new Error('this run has no team documents folder');

            // The local date (this computer's zone), not the UTC one: a report written late in the evening keeps its own day.
            const now = new Date();
            const pad = (n) => String(n).padStart(2, '0');
            const today = `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`;
            const count = saved.get('reports', 0) + 1;

            // Gather the numbers here: read files, or call one of the team's integrations.
            const lines = [
              `# ${settings.title} - ${today}`,
              '',
              `This is report ${count}.`,
            ];

            const folder = join(folders.documents, 'reports');
            mkdirSync(folder, { recursive: true });
            const file = join(folder, `${today}.md`);
            writeFileSync(file, lines.join('\n') + '\n');
            await saved.set('reports', count);
            log('wrote', file);

            await output({ file });

            """, ["every", "cron", "once"], [Text("title", "The report's title", "Daily report")]),
    ];

    public static ScriptStarter? Find(string id) => All.FirstOrDefault(s => s.Id == id);
}
