using Yawble.Core.Bus;

namespace Yawble.Core.Ui;

/// <summary>
/// Open interactive CLI in a Release core whose sandbox launcher is off: every start is refused with the launcher's
/// reason. It starts nothing and takes no run slot.
/// </summary>
public sealed class UnavailableInteractiveSessions(string? problem) : IInteractiveSessions
{
    public Task StartAsync(MemberRow member, string channel, CancellationToken ct, Launch.PtySize? size = null) =>
        throw new BusRefusal("no_launcher",
            $"{member.Name} cannot open an interactive session: the sandbox launcher is off on this computer ({problem ?? "no agent launcher in this build"})");
}
