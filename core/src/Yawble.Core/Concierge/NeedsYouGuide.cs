namespace Yawble.Core.Concierge;

/// <summary>
/// For every kind of item the bell can show (the kinds of app.overview's alerts): a plain sentence on why it needs the
/// person and one on what resolves it. needs_you prints them beside each item; a test fails when a kind the overview
/// can raise has none.
/// </summary>
public static class NeedsYouGuide
{
    /// <summary>One kind: why the person is needed, and what resolves it.</summary>
    public sealed record Entry(string Why, string Resolves);

    /// <summary>Each kind the bell lists, with its two sentences.</summary>
    public static readonly IReadOnlyDictionary<string, Entry> Kinds = new Dictionary<string, Entry>(StringComparer.Ordinal)
    {
        ["question"] = new("A team asked the person a question and is waiting for the answer before it goes on.",
            "Answer it (in the bell or on the deliverable), or close the deliverable if it is obsolete."),
        ["approval-list"] = new("A deliverable with a list of what it needs from the person: everything that waits in it is shown as one entry (with nothing waiting, what may be asked later).",
            "Answer each waiting request as its own kind says; nothing answers them all at once, and what is only expected needs nothing yet."),
        ["blocked"] = new("A Manager or member reported it is blocked on the person (a decision, a file to review or a reply) and cannot go on without them.",
            "Reply to the blocked deliverable (that tells the team's Manager), or do what the ask says; it clears when the team moves again."),
        ["stalled"] = new("The stall watcher found a deliverable with no progress for longer than its grace and raised it to the person.",
            "Nudge the deliverable's Manager, extend its time, or close it; it clears when anything moves in the deliverable."),
        ["card"] = new("A deliverable was declared complete while one or more of its cards is still In Progress, because the tester has not seen its last change.",
            "Move the card to Done with a note, or give it to a tester; it clears once the card is Done or worked again."),
        ["sync"] = new("A team's repository could not be brought up to its base, a fetch back failed, or a member's merge conflict was escalated.",
            "Open the team's Git dialog and resolve it (merge, realign or retry); it clears when the next sync succeeds."),
        ["approval"] = new("An agent asked to run a call with one of the person's tools or connections (gh, az, an API, an MCP server) and it waits for approval.",
            "Allow once, Always allow or Don't allow it under the bell; the agent is woken with the answer."),
        ["program"] = new("An agent asked to run a program on this computer, and a program only runs once the person allows it.",
            "Allow once, Always allow or Don't allow it under the bell."),
        ["host"] = new("An agent reached for a host its team's network allow list does not have and was refused; it waits for the person.",
            "Allow the host for that team (or all teams) or refuse it, under the bell or in the team's Settings > Network."),
        ["tool"] = new("An agent asked for a tool (.NET, Node.js, Python, ...) that is not installed here, and only the person installs one.",
            "Allow the install or refuse it under the bell."),
        ["folder"] = new("An agent asked to read or write a folder outside its sandbox, and only the person grants one.",
            "Grant it (for that member, the team or all teams, read or read and write) or refuse it, under the bell."),
        ["release"] = new("A release setup checklist for a platform has lines that are not ok, so a release from this computer would fail.",
            "Fix the failing lines the checklist names (or ask the Concierge to set the computer up); it clears when every line is ok."),
        ["package"] = new("Nothing waits on the person: a background export or import of a team ended, done or failed, and this only tells them (a failed one says why).",
            "No answer is needed. Dismiss it (that also removes it from the Teams page), or open it to see the result on the Teams page."),
        ["action"] = new("The Concierge (or a paired client) prepared a change that needs the person's yes before it runs.",
            "Approve or refuse the plan under the bell; nothing runs until then."),
        ["kernelMemoryWarn"] = new("Windows' kernel paged pool is large for this computer's RAM; the watchdog warns once per app start.",
            "Restart the computer (it frees the pool) or dismiss the warning; agents keep running meanwhile."),
        ["kernelMemoryHold"] = new("The kernel paged pool passed the hold level, so the watchdog holds queued runs back instead of starting more.",
            "Restart the computer, or choose Run anyway to start the queued runs against the watchdog's advice."),
    };

    /// <summary>A member's branch origin refuses because of a secret in an old commit: no bell row of its own, needs_you lists it after them.</summary>
    public static readonly Entry SecretInBranch = new("GitHub checks every commit of the branch, so no later commit gets it through: its work stays on this computer until that commit is gone.",
        $"Start the branch again from the base branch: {ConciergeActions.RestartTool} shows the whole plan first and keeps a backup. A real secret should also be replaced where it is used.");

    /// <summary>The why/resolves entry for a kind; a generic one for a kind the guide does not know (a test keeps that from happening).</summary>
    public static Entry For(string kind) => Kinds.TryGetValue(kind, out var e) ? e
        : new("The app lists it under the bell for the person to look at.", "Open it in the bell and do what it names.");
}
