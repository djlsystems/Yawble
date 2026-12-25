using System.Text.Json.Nodes;
using Yawble.Core.Connections;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;

namespace Yawble.Core.Bus;

/// <summary>
/// The engine's part of a team's secrets in an export, an import and a cloud move: the stores they are read from and written to
/// (<see cref="SecretsService"/>), and the sealing of what an export carries. A value is only ever in memory here; the log and the
/// audit get names and counts.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>Reads and writes a team's secrets through this computer's own stores; null until <see cref="UseSecretStores"/> (a computer that cannot keep them refuses to carry them).</summary>
    public TeamSecrets? SecretsService { get; set; }

    /// <summary>Gives the engine this computer's variable vault and Connections, so a team's secrets can be carried and restored.</summary>
    public void UseSecretStores(TeamEnvVault vault, ConnectionService connections, Func<long, CancellationToken, Task>? tokenTest = null)
    {
        SecretsService = new TeamSecrets(_store, vault, connections, AuditSecretLine, tokenTest);
        _linkConnections = connections;
    }

    private ConnectionService? _linkConnections;

    /// <summary>One line per secret restored or to set again: the name, never the value. To the audit log and the core log.</summary>
    private void AuditSecretLine(string line)
    {
        Log(line);
        Audit?.Record(new Actor(Actor.Host, null), "teams.secrets", new JsonObject(), line);
    }

    /// <summary>Refuses a passphrase that is too short or missing (<c>passphrase_too_short</c>), a bad destination key, or a computer that cannot carry secrets.</summary>
    private void CheckSecrets(ExportSecrets? secrets)
    {
        if (secrets is null) return;
        secrets.Check();
        if (SecretsService is null) throw new BusRefusal("secrets_unavailable", "This computer cannot carry secrets: it has no secret store to read them from.");
    }

    /// <summary>
    /// Collects the team's secrets and seals them as <paramref name="secrets"/> says; null when none is asked for or the team has none.
    /// A value that cannot be read on this computer is left out and stays listed (not carried) in the manifest.
    /// </summary>
    private async Task<PackagedSecrets?> SealSecretsAsync(long teamId, ExportSecrets? secrets, CancellationToken ct)
    {
        if (secrets is null) return null;
        var service = SecretsService ?? throw new BusRefusal("secrets_unavailable", "This computer cannot carry secrets.");
        var collected = await WithGate(() => service.Collect(teamId, secrets.LeaveOutSignIns), ct);
        var names = collected.Items.Select(i => (i.Kind, i.Name, i.Ref)).ToList();
        if (secrets.BindsHashes)
        {
            // The hashes of setup.json and manifest.json exist only once the export has written them: it seals last, through this. The values the
            // setup's cleaning dropped are known only then too, so even a team with no secret may have something to seal.
            Log($"export: {collected.Items.Count} secret(s) will be sealed with the package's hashes; {collected.NotReadable.Count} not readable here; {collected.SignInsLeftOut.Count} sign-in(s) left out");
            return new PackagedSecrets("", names)
            {
                SealWith = (hashes, dropped) =>
                {
                    if (collected.Items.Count + dropped.Count == 0) return null;
                    if (dropped.Count > 0) Log($"export: {dropped.Count} value(s) the setup left out join the sealed secrets");
                    return secrets.Seal([.. collected.Items, .. dropped], hashes);
                },
            };
        }
        if (collected.Items.Count == 0) return null;
        var entry = await Task.Run(() => secrets.Seal(collected.Items), ct);
        Log($"export: {collected.Items.Count} secret(s) sealed ({(secrets.RecipientKey is null ? "passphrase" : "destination key")}); {collected.NotReadable.Count} not readable here");
        return new PackagedSecrets(entry, names);
    }
}
