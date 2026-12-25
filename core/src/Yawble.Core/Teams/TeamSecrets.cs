using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Integrations;

namespace Yawble.Core.Teams;

/// <summary>What <see cref="TeamSecrets.Collect"/> found: the secrets to carry, and the names whose value this computer could not read.</summary>
public sealed record SecretCollection(IReadOnlyList<SecretItem> Items, IReadOnlyList<string> NotReadable)
{
    /// <summary>The OAuth sign-ins left out on purpose (<c>leaveOutSignIns</c>), by Connection name.</summary>
    public IReadOnlyList<string> SignInsLeftOut { get; init; } = [];
}

/// <summary>What <see cref="TeamSecrets.Restore"/> did, by name only: written into this computer's own stores, and to be set again by the person.</summary>
public sealed record SecretRestore(IReadOnlyList<string> Restored, IReadOnlyList<string> SetAgain)
{
    /// <summary>Names of Connection and sign-in secrets this computer already had a value for, left as they were (a copy never overwrites them).</summary>
    public IReadOnlyList<string> Kept { get; init; } = [];

    /// <summary><see cref="SetAgain"/> with each one's kind, name and field (data, not a label to parse).</summary>
    public IReadOnlyList<SecretToSet> SetAgainItems { get; init; } = [];

    /// <summary>Every item this call restored, kept or listed to set again, by kind, name and field.</summary>
    public IReadOnlyList<SecretToSet> HandledItems { get; init; } = [];
}

/// <summary>
/// A team's secrets as they leave one computer and arrive on another. The secrets are the team's variables
/// (<see cref="TeamEnvVault"/>, teams.env), the secret fields of the Connections the team reaches (<see cref="ConnectionService"/>:
/// its APIs, MCP servers, mailboxes and host tasks, or offered to every team), and the OAuth tokens kept in the Connections of
/// kind "oauth" (what the integrations sign in with: <see cref="OAuthFlow"/>). A value is read from and written to those
/// stores only, never to a temp file, a log or the audit; the audit and every list name a secret, never its value.
/// </summary>
/// <param name="audit">One line per secret restored or to set again: its name, who carried it, from which computer, how. Never a value.</param>
/// <param name="tokenTest">Calls the integration with a Connection's stored token (by id) and throws when it fails; see <see cref="OAuthTokenTest"/>.</param>
public sealed class TeamSecrets(BusStore store, TeamEnvVault vault, ConnectionService connections,
    Action<string> audit, Func<long, CancellationToken, Task>? tokenTest = null)
{
    public const string ViaFile = "file";
    public const string ViaMove = "move";

    /// <summary>Why a move leaves a secret for the person to set again: its Connection is not confirmed at this computer's window.</summary>
    public const string ConfirmReason = "this Connection was made or changed outside this computer's window (or by a move): check where it leads and what uses it, save it in this window, then enter the value.";

    /// <summary>The test call of an OAuth Connection through the real integration client: it asks for a token that works (refreshing an expired one).</summary>
    public static Func<long, CancellationToken, Task> OAuthTokenTest(OAuthFlow flow) =>
        async (id, ct) => { _ = await flow.AccessTokenAsync(id, ct).ConfigureAwait(false); };

    /// <summary>
    /// The team's secrets with their values, for sealing by <see cref="SecretSeal"/>. A variable whose value this computer
    /// cannot read, and a Connection that could not be loaded, are named in <see cref="SecretCollection.NotReadable"/>.
    /// </summary>
    /// <param name="teamId">The team.</param>
    /// <param name="leaveOutSignIns">
    /// True for a move that creates: the sign-in tokens of OAuth Connections are not read and not carried (the new computer asks for a new
    /// sign-in), so no token is copied beside the original. False (a file, and a move as today) carries them.
    /// </param>
    public SecretCollection Collect(long teamId, bool leaveOutSignIns = false)
    {
        var items = new List<SecretItem>();
        var notReadable = new List<string>();
        var leftOut = new List<string>();
        var env = TeamEnvVault.Read(vault, store.TeamEnvJson(teamId));
        foreach (var (name, value) in env.Values) items.Add(new SecretItem(SecretItem.TeamEnvKind, name, "", value));
        notReadable.AddRange(env.Unreadable);
        foreach (var (conn, id) in TeamConnections(teamId))
        {
            if (leaveOutSignIns && conn.Kind == "oauth") { leftOut.Add(conn.Name); continue; }
            IReadOnlyDictionary<string, string> secrets;
            try { secrets = connections.Secrets(id); }
            catch (CredentialStoreException) { notReadable.Add(conn.Name); continue; }
            var wanted = conn.Fields.Where(f => f.Secret).ToList();
            var kind = conn.Kind == "oauth" ? SecretItem.IntegrationTokenKind : SecretItem.ConnectionKind;
            foreach (var f in wanted)
            {
                if (secrets.TryGetValue(f.Key, out var v)) items.Add(new SecretItem(kind, conn.Name, f.Key, v));
                else notReadable.Add(conn.Name + "/" + f.Key);
            }
        }
        return new SecretCollection(items, notReadable) { SignInsLeftOut = leftOut };
    }

    /// <summary>
    /// Writes each item into THIS computer's own stores through the vault paths: a variable through <see cref="TeamEnvVault"/>, a
    /// Connection's secret field or token through <see cref="ConnectionService"/> (the credential store). An item that cannot be
    /// written (the Connection is not here, the field is not a secret field of it, the name is not valid, the store refuses) is
    /// listed to set again; nothing is written in plain text. One audit line per item.
    /// </summary>
    /// <param name="via">"file" or "move".</param>
    /// <param name="keepExisting">
    /// True for a copy of a team already here: a Connection secret or sign-in token this computer already holds a value for is left
    /// as it is (the Connections are the computer's, shared with the original), and named in <see cref="SecretRestore.Kept"/>.
    /// </param>
    public SecretRestore Restore(long teamId, IReadOnlyList<SecretItem> items, string carriedBy, string computer, string via, bool keepExisting = false)
    {
        if (via is not (ViaFile or ViaMove)) throw new ArgumentException("via is 'file' or 'move'", nameof(via));
        var restored = new List<string>();
        var again = new List<string>();
        var kept = new List<string>();
        var againItems = new List<SecretToSet>();
        var handled = new List<SecretToSet>();
        void Done(SecretItem i) { restored.Add(i.Label); handled.Add(new SecretToSet(i.Kind, i.Name, i.Ref)); Line("restored", i, carriedBy, computer, via, teamId); }
        void Again(SecretItem i, string why) => AgainWhy(i, why, false);
        void AgainWhy(SecretItem i, string why, bool plain)
        {
            again.Add(i.Label);
            var item = new SecretToSet(i.Kind, i.Name, i.Ref) { Why = plain ? why : "" };
            againItems.Add(item);
            handled.Add(item);
            Line("set again (" + why + ")", i, carriedBy, computer, via, teamId);
        }

        var envItems = new List<SecretItem>();
        var rest = new List<SecretItem>();
        foreach (var i in items)
        {
            if (i.Kind == SecretItem.TeamEnvKind) envItems.Add(i);
            else if (i.Kind == SecretItem.McpEnvKind) Again(i, "an MCP server's variable is only written by a move that creates the server");   // nothing is written here
            else rest.Add(i);
        }
        RestoreEnv(teamId, envItems, Done, Again);

        var byName = connections.List().ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var group in rest.GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
        {
            var list = group.ToList();
            if (!byName.TryGetValue(group.Key, out var view)) { foreach (var i in list) Again(i, "no such connection here"); continue; }
            // A move writes a secret by name only into a Connection confirmed at this computer's own window (a save, a sign-in or a new
            // Connection made there, with nothing since that changed where it leads). Any other may have been planted or pointed elsewhere.
            if (via == ViaMove && !connections.IsConfirmed(view.Id))
            {
                var uses = view.UsedBy.Count == 0 ? "" : " It is used by: " + string.Join(", ", view.UsedBy.Select(u => TeamLinkCreate.CleanText(u, TeamLinkCreate.MaxWireName))) + ".";
                foreach (var i in list) AgainWhy(i, ConfirmReason + uses, true);
                continue;
            }
            var secretKeys = view.Fields.Where(f => f.Secret).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            var good = new List<SecretItem>();
            foreach (var i in list)
            {
                if (i.Kind is not (SecretItem.ConnectionKind or SecretItem.IntegrationTokenKind)) Again(i, "unknown kind");
                else if (!secretKeys.Contains(i.Ref) || i.Value.Length == 0) Again(i, "no such secret field");
                else good.Add(i);
            }
            if (keepExisting && good.Count > 0)
            {
                IReadOnlyDictionary<string, string> have;
                try { have = connections.Secrets(view.Id); }
                catch (CredentialStoreException) { have = new Dictionary<string, string>(); }
                foreach (var i in good.Where(i => have.TryGetValue(i.Ref, out var v) && v.Length > 0).ToList())
                {
                    good.Remove(i);
                    kept.Add(i.Label);
                    handled.Add(new SecretToSet(i.Kind, i.Name, i.Ref));
                    Line("kept (already on this computer)", i, carriedBy, computer, via, teamId);
                }
            }
            if (good.Count == 0) continue;
            try
            {
                var fields = view.Fields.Select(f => new ConnectionField(f.Key, f.Label, f.Secret, f.Secret ? null : f.Shown)).ToList();
                connections.Save(view.Id, view.Name, fields, good.ToDictionary(i => i.Ref, i => i.Value, StringComparer.Ordinal), keepStatus: true);
                foreach (var i in good) Done(i);
            }
            catch (Exception e) when (e is CredentialStoreException or ArgumentException)
            {
                foreach (var i in good) Again(i, "the credential store did not keep it");
            }
        }
        return new SecretRestore(restored, again) { Kept = kept, SetAgainItems = againItems, HandledItems = handled };
    }

    private void RestoreEnv(long teamId, List<SecretItem> envItems, Action<SecretItem> done, Action<SecretItem, string> again)
    {
        if (envItems.Count == 0) return;
        var good = new List<SecretItem>();
        foreach (var i in envItems)
        {
            if (TeamEnv.Problems([new(i.Name, i.Value)]).Count != 0 || i.Value == TeamEnv.UnreadableValue) again(i, "not a valid variable");
            else good.Add(i);
        }
        if (good.Count == 0) return;
        var stored = store.TeamEnvJson(teamId);
        // The names already there keep their value (an unreadable one keeps its sealed text); the carried ones replace or join them.
        var merged = new Dictionary<string, string>(TeamEnvVault.Read(vault, stored).Shown, StringComparer.Ordinal);
        foreach (var i in good) merged[i.Name] = i.Value;
        var (json, _) = TeamEnvVault.Write(vault, merged.ToList(), stored);
        if (json is null)
        {
            foreach (var i in good) again(i, "the credential store did not keep the key");
            return;
        }
        store.SetTeamEnv(teamId, json);
        foreach (var i in good) done(i);
    }

    /// <summary>
    /// Test-calls each OAuth token of the team's Connections (only <paramref name="names"/> when given) through the integration
    /// client. A token that fails gives "sign in again: &lt;name&gt;" for the readiness checklist; no reason is kept, as it could echo the token.
    /// </summary>
    public async Task<IReadOnlyList<string>> TestTokens(long teamId, IReadOnlyCollection<string>? names = null, CancellationToken ct = default)
    {
        var failed = new List<string>();
        if (tokenTest is null) return failed;
        foreach (var (conn, id) in TeamConnections(teamId).Where(c => c.Conn.Kind == "oauth"))
        {
            if (names is not null && !names.Any(n => n == conn.Name || n.StartsWith(conn.Name + "/", StringComparison.Ordinal))) continue;
            try { await tokenTest(id, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                failed.Add("sign in again: " + conn.Name);
                audit($"secret token test failed: integrationToken '{conn.Name}' (team {teamId}); sign in again");
            }
        }
        return failed;
    }

    private List<(ManifestConnection Conn, long Id)> TeamConnections(long teamId)
    {
        var byName = connections.List().ToDictionary(c => c.Name, c => c.Id, StringComparer.OrdinalIgnoreCase);
        return store.TeamSecretsManifest(teamId).Connections
            .Where(c => byName.ContainsKey(c.Name)).Select(c => (c, byName[c.Name])).ToList();
    }

    private void Line(string what, SecretItem i, string carriedBy, string computer, string via, long teamId) =>
        audit($"secret {what}: {i.Kind} '{i.Label}' (team {teamId}) carried by {carriedBy} from {computer} via {via}");
}
