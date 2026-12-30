using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>Tests whose fake git hands out an address: the question to that address is answered without the network.</summary>
internal static class NoNetworkReach
{
    /// <summary>Sets the answer for the calling test's async flow; call it from a method that is not async, so it reaches the test.</summary>
    public static void Answer() => NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));
}
