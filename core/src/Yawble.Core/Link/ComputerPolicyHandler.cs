using System.Text.Json.Nodes;

namespace Yawble.Core.Link;

/// <summary>
/// Applies a <c>policy</c> bundle (the computer policy an Enterprise org sets): never asked about and never disabled (the
/// delivery sees to that), versions only go up (an older or equal one was refused <c>replayed</c> before it came here; one
/// that slips past is answered done without being applied). The version and its settings are kept
/// (<see cref="ComputerPolicyStore"/>); <c>desktop.orgActionsLock: "run_and_tell"</c> locks "Actions from my organization"
/// to Run and tell me, "Managed by &lt;Org&gt; (version n)", and no lock key gives the person's choice back; the agent.*
/// keys go to every Yawble Agent run (<see cref="ComputerPolicyStore.AgentFile"/>). <c>{}</c> manages nothing: the lock
/// is cleared and no run gets the file. An Activity line says what changed.
/// </summary>
public sealed class ComputerPolicyHandler(ComputerPolicyStore policies, OrgActionsStore actions, Func<string?> orgName, Action? changed) : IOrgActionHandler
{
    public const string AgentPrefix = "agent.";
    public const string OrgActionsLockKey = "desktop.orgActionsLock";
    public const string OrgActionsLockValue = "run_and_tell";

    private readonly Lock _gate = new();

    public Task<OrgActionOutcome> RunAsync(OrgAction action, IOrgActionRun run, CancellationToken ct)
    {
        if (action.Kind != OrgActionKind.Policy || action.PolicyVersion is not { } version || version < 1 || action.PolicySettings is not { } sent)
            return Task.FromResult(Failed("This computer policy could not be read"));
        if (!run.StepStarting(0)) return Task.FromResult(Failed("Cancelled before it was applied"));
        var settings = (JsonObject)sent.DeepClone();
        lock (_gate)
        {
            if (policies.Version is { } have && version <= have)
                return Task.FromResult(new OrgActionOutcome(OrgActionStatus.Done, null, 0, [],
                    $"This computer already has version {have} of the computer policy", PolicyVersion: have));
            var name = orgName();
            var applied = new AppliedComputerPolicy
            {
                InstanceId = action.Instance,
                Org = action.Org,
                OrgName = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                Version = version,
                Settings = settings,
                Issued = ActionKeyTrust.Stamp(action.Issued),
                Applied = actions.Clock.GetUtcNow(),
                BundleId = action.BundleId,
            };
            var locked = settings[OrgActionsLockKey] is JsonValue v && v.TryGetValue<string>(out var value) && value == OrgActionsLockValue;
            var unknown = settings.Select(p => p.Key)
                .Where(k => !k.StartsWith(AgentPrefix, StringComparison.Ordinal) && !(k == OrgActionsLockKey && locked)
                            && !PolicyView.DesktopKeys.Contains(k))
                .ToList();
            policies.Save(applied);
            actions.SetLock(locked, locked ? $"{applied.ShownOrg} (version {version})" : null);
            lock (actions.Gate)
            {
                actions.Note(applied.Managed
                    ? $"{applied.ShownOrg} updated this computer's managed settings (version {version})"
                    : $"{applied.ShownOrg} no longer manages this computer's settings");
                actions.Save();
            }
            changed?.Invoke();
            var summary = applied.Managed ? $"Version {version} of the computer policy applied" : $"Version {version} applied: nothing is managed";
            if (unknown.Count > 0) summary += $"; not known to this version of Yawble: {string.Join(", ", unknown)}";
            return Task.FromResult(new OrgActionOutcome(OrgActionStatus.Done, null, 0, [], summary, PolicyVersion: version));
        }
    }

    private static OrgActionOutcome Failed(string summary) => new(OrgActionStatus.Failed, null, 0, [], summary);
}

/// <summary>The computer policy's place in the Cloud Link: one call wires it, in the app and in the tests alike.</summary>
public static class ComputerPolicy
{
    /// <summary>
    /// Puts the computer policy on <paramref name="link"/>: the policy handler, the hello's version, the plan (Enterprise
    /// while a managed policy is applied) and the detach (every change of the org actions forgets a policy applied on
    /// another attachment, so a detach clears it with the lock). Returns the store the launcher reads each run's file from.
    /// </summary>
    public static ComputerPolicyStore Attach(CloudLink link, string dataDir, Action<string>? log = null)
    {
        var store = new ComputerPolicyStore(dataDir, () => link.InstanceId, log);
        store.ForgetIfDetached();
        var view = new PolicyView(store);
        link.Devices.ManagedSigning = view.SigningMode;
        link.Devices.ManagedSigningBy = () => view.SigningMode() is null ? null : (view.Org, view.Version);
        var actions = link.Actions;
        actions.SetHandler(OrgActionKind.Policy, new ComputerPolicyHandler(store, actions.Store, () => OrgName(link), () => actions.Changed?.Invoke()));
        actions.PolicyVersion = () => store.Version;
        actions.Store.Plan = () => store.Plan;
        var before = actions.Changed;
        actions.Changed = () =>
        {
            store.ForgetIfDetached();
            before?.Invoke();
        };
        return store;
    }

    private static string? OrgName(CloudLink link) =>
        link.Status()["org"] is JsonValue v && v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;
}
