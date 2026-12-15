using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Link;
using Yawble.Core.Logs;
using Yawble.Core.Policy;
using Yawble.Core.Scheduling;
using Yawble.Core.Scripts;
using Yawble.Core.Skills;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Bus;

/// <summary>The default limits as the docs list them: each is pinned here, and the cooldowns and safety caps that stay are pinned too.</summary>
public sealed class LimitDefaultsTests
{
    [Fact]
    public void TheDoubledDefaults_AreThePinnedNumbers()
    {
        Assert.Equal(10, NetworkAskService.MaxWaitingPerMember);
        Assert.Equal(100, NetworkAskFilter.MaxHostsPerRequest);
        Assert.Equal((6, 20), (CompanionService.MaxPendingPairings, CompanionService.MaxPendingPerClient));
        Assert.Equal((6, 20), (DeviceKeys.MaxPendingPerUser, DeviceKeys.MaxPending));
        Assert.Equal(8, RunScheduler.DefaultMaxConcurrentAgents);
        Assert.Equal(8, GlobalPolicy.Default.App.MaxConcurrentAgents);
        Assert.Equal(64, FloorRules.MaxConcurrentAgentsCeiling);
        Assert.Equal(16, HeavyLease.MaxHeavyAtOnce);
        Assert.Equal((8, 1, 32), (ScriptStore.DefaultRunLimit, ScriptStore.MinRunLimit, ScriptStore.MaxRunLimit));
        Assert.Equal(6, ScriptRunner.MaxRestarts);
        Assert.Equal(8, LogTail.MaxPerViewer);
        Assert.Equal((200, 600), (BusLimits.WritesPerShortWindow, BusLimits.WritesPerLongWindow));
        Assert.Equal(6, BusEngine.MaxAutomaticResumes);
        Assert.Equal(4, DeliverableStallRules.MaxNudges);
        Assert.Equal(16, ConciergeService.MaxCarryOnTurns);
        Assert.Equal(40, HireListRow.MaxCount);
        Assert.Equal(8000, TeamRetros.MaxChars);
        Assert.Equal((16, 12_000), (TeamLessonTopics.MaxTopics, TeamLessonTopics.MaxChars));
        Assert.Equal((128, 8192), (TeamEnv.MaxEntries, TeamEnv.MaxValueLength));
        Assert.Equal((100, 20, 400), (IntegrationService.DefaultDailyCap, IntegrationService.DefaultRunCap, IntegrationService.MaxAllowedRecipients));
        Assert.Equal(20L * 1024 * 1024, IntegrationService.DefaultMaxAttachmentBytes);
        Assert.Equal(6, RunGateway.MaxCloudRateRetries);
    }

    [Fact]
    public void TheCapsAndSafetyLimitsThatStay_AreUnchanged()
    {
        Assert.Equal((1000, 100), (IntegrationService.MaxDailyCap, IntegrationService.MaxRunCap));
        Assert.Equal(25L * 1024 * 1024, IntegrationService.MaxAttachmentBytesCap);
        Assert.Equal(25L * 1024 * 1024, BusLimits.DocumentFileBytes);
        Assert.Equal(TimeSpan.FromMinutes(5), CompanionService.PairingLife);
        Assert.Equal(TimeSpan.FromMinutes(10), DeviceKeys.PendingFor);
    }
}
