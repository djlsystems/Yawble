using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Link;

/// <summary>The computer policy this computer applied: who sent it, its version and its settings as the signed bundle had them.</summary>
public sealed class AppliedComputerPolicy
{
    /// <summary>The attachment it was applied on (the Cloud Link's instance id): another attachment never inherits it.</summary>
    public string InstanceId { get; set; } = "";

    /// <summary>The org's id, as the bundle named it.</summary>
    public string Org { get; set; } = "";

    /// <summary>The org's name as the Cloud Link shows it, when known.</summary>
    public string? OrgName { get; set; }

    public int Version { get; set; }

    /// <summary>Every key the version manages (agent.* and desktop.*); empty: nothing is managed.</summary>
    public JsonObject Settings { get; set; } = new();

    /// <summary>When the cloud signed it, in the cloud's time form.</summary>
    public string Issued { get; set; } = "";

    /// <summary>When this computer applied it.</summary>
    public DateTimeOffset Applied { get; set; }

    public string BundleId { get; set; } = "";

    /// <summary>A version with no key manages nothing (the org left Enterprise, or an Admin cleared every key).</summary>
    [JsonIgnore]
    public bool Managed => Settings.Count > 0;

    /// <summary>The name shown for the org: its name, else its id.</summary>
    [JsonIgnore]
    public string ShownOrg => string.IsNullOrWhiteSpace(OrgName) ? Org : OrgName.Trim();
}

/// <summary>
/// The computer policy on this computer, in computer-policy.json next to cloud-link.json: the last version applied, kept
/// for the hello's <c>policy: { version }</c>, for the up-only check of the next bundle, for the plan the org is on and for
/// the file every Yawble Agent run reads (<see cref="AgentFile"/>). It belongs to one attachment: once the Cloud Link is
/// detached (or attached anew, with another instance id) it is forgotten and its file deleted.
/// </summary>
public sealed class ComputerPolicyStore
{
    public const string FileName = "computer-policy.json";

    /// <summary>The plan a managed policy means: only Enterprise orgs send one.</summary>
    public const string EnterprisePlan = "enterprise";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _file;
    private readonly Func<string?> _instanceId;
    private readonly Action<string>? _log;
    private readonly Lock _gate = new();
    private AppliedComputerPolicy? _data;

    /// <param name="instanceId">This computer's instance id on the Cloud Link now (null: not attached).</param>
    public ComputerPolicyStore(string dataDir, Func<string?> instanceId, Action<string>? log = null)
    {
        _file = Path.Combine(dataDir, FileName);
        _instanceId = instanceId;
        _log = log;
        try
        {
            if (File.Exists(_file)) _data = JsonSerializer.Deserialize<AppliedComputerPolicy>(File.ReadAllText(_file), Json);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            _log?.Invoke($"Computer policy: {FileName} unreadable, ignored: {e.Message}");
        }
        if (_data is { } d && (d.Version < 1 || d.Settings is null)) _data = null;
    }

    public string FilePath => _file;

    /// <summary>The policy applied on this attachment; null when none (one applied on another attachment is forgotten here).</summary>
    public AppliedComputerPolicy? Current
    {
        get
        {
            lock (_gate)
            {
                DropIfDetached();
                return _data;
            }
        }
    }

    /// <summary>The version applied (also one that manages nothing); null when none. What the hello says.</summary>
    public int? Version => Current?.Version;

    /// <summary>"enterprise" while a managed policy is applied, else null (not known).</summary>
    public string? Plan => Current is { Managed: true } ? EnterprisePlan : null;

    /// <summary>Keeps <paramref name="policy"/> as the one applied, written at once.</summary>
    public void Save(AppliedComputerPolicy policy)
    {
        lock (_gate)
        {
            _data = policy;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                var temp = _file + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(policy, Json));
                File.Move(temp, _file, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"Computer policy: {FileName} not written: {e.Message}");
            }
        }
    }

    /// <summary>The detach: the policy and its file go.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _data = null;
            try
            {
                if (File.Exists(_file)) File.Delete(_file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log?.Invoke($"Computer policy: {FileName} not deleted: {e.Message}");
            }
        }
    }

    /// <summary>Forgets the policy when the Cloud Link is no longer on the attachment it was applied on; true when it did.</summary>
    public bool ForgetIfDetached()
    {
        lock (_gate) return DropIfDetached();
    }

    private bool DropIfDetached()
    {
        if (_data is null && !File.Exists(_file)) return false;
        if (_data is not null && string.Equals(_data.InstanceId, _instanceId(), StringComparison.Ordinal)) return false;
        Forget();
        return true;
    }

    /// <summary>
    /// What a Yawble Agent run is given: this computer's instance id and the file it reads, in the shape of the cloud's
    /// GET /api/agent/policy answer (org, managed, version, settings, instanceId, issued, sig) with the agent.* keys only.
    /// Null when no policy is applied or the applied version manages nothing.
    /// </summary>
    public YawbleAgentPolicyFile? AgentFile()
    {
        if (Current is not { Managed: true } p || !AgentPresets.IsInstanceId(p.InstanceId)) return null;
        var body = new JsonObject
        {
            ["org"] = new JsonObject { ["id"] = p.Org, ["name"] = p.ShownOrg },
            ["managed"] = true,
            ["version"] = p.Version,
            ["settings"] = AgentSettings(p.Settings),
            ["instanceId"] = p.InstanceId,
            ["issued"] = p.Issued,
            ["sig"] = null,
        };
        return new YawbleAgentPolicyFile(p.InstanceId, body.ToJsonString(SandboxJson.Indented));
    }

    /// <summary>
    /// The org and version when the applied policy turns yolo mode off (agent.noYolo is the boolean true; any other value,
    /// or no such key, leaves it on); null otherwise. Read at each launch, so a change counts from the next run.
    /// </summary>
    public YawbleAgentNoYolo? NoYolo()
    {
        if (Current is not { Managed: true } p) return null;
        return p.Settings[YawbleAgentNoYolo.Key] is JsonValue v && v.GetValueKind() == JsonValueKind.True
            ? new YawbleAgentNoYolo(p.ShownOrg, p.Version)
            : null;
    }

    /// <summary>The agent.* keys of <paramref name="settings"/>, as sent; the desktop's own keys are left out.</summary>
    public static JsonObject AgentSettings(JsonObject settings)
    {
        var agent = new JsonObject();
        foreach (var (key, value) in settings)
            if (key.StartsWith(ComputerPolicyHandler.AgentPrefix, StringComparison.Ordinal)) agent[key] = value?.DeepClone();
        return agent;
    }
}
