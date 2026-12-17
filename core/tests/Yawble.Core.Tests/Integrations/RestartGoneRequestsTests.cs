using Yawble.Core.Integrations;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// A request that waited for the person when the app last ran and is gone at the next start: its asker's deliverable is told once, naming
/// it. A request still waiting, one answered (its row is kept) and one with no deliverable tell nobody. Fakes only: a file in the
/// test temp folder and a recording tell.
/// </summary>
public sealed class RestartGoneRequestsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rgr-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string Team, string Member, string Text, long Deliverable)> _told = [];

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private RestartGoneRequests Make(IReadOnlyList<PendingRequest> waiting, IReadOnlyList<PendingRequest> existing) =>
        new(Path.Combine(_dir, "pending.json"), () => waiting, () => existing, (team, member, text, deliverable, _) =>
        {
            _told.Add((team, member, text, deliverable));
            return Task.CompletedTask;
        });

    private static PendingRequest Net(long id, long deliverable = 7, string host = "docker.io") => new("network request", id, "Yawble", "Dev", deliverable, host);

    [Fact]
    public async Task RequestsGoneAtRestart_TellTheAskingDeliverableOnce()
    {
        Make([Net(97), Net(98, host: "registry-1.docker.io")], []).Save();

        var restarted = Make([], []);
        Assert.Equal(2, await restarted.CheckAsync(Ct));

        var tell = Assert.Single(_told);
        Assert.Equal(("Yawble", "Dev", 7L), (tell.Team, tell.Member, tell.Deliverable));
        Assert.Contains("network request 97 (docker.io)", tell.Text);
        Assert.Contains("network request 98 (registry-1.docker.io)", tell.Text);
        Assert.Contains("Ask again", tell.Text);

        // The file now holds what waits (nothing), so a second start tells nobody again.
        Assert.Equal(0, await Make([], []).CheckAsync(Ct));
        Assert.Single(_told);
    }

    [Fact]
    public async Task StillWaiting_Answered_AndNoDeliverable_TellNobody()
    {
        Make([Net(1), Net(2), Net(3, deliverable: 0)], []).Save();

        // 1 still waits; 2 was answered (its row is kept); 3 has no deliverable to tell.
        var restarted = Make([Net(1)], [Net(1), Net(2)]);
        Assert.Equal(0, await restarted.CheckAsync(Ct));
        Assert.Empty(_told);
    }

    [Fact]
    public async Task NoFileYet_OrAnUnreadableOne_TellsNobody()
    {
        Assert.Equal(0, await Make([Net(1)], [Net(1)]).CheckAsync(Ct));
        File.WriteAllText(Path.Combine(_dir, "pending.json"), "{ not json");
        Assert.Equal(0, await Make([], []).CheckAsync(Ct));
        Assert.Empty(_told);
    }
}
