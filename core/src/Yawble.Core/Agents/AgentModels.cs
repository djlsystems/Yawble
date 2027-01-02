using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Yawble.Core.Policy;
using Yawble.Core.Storage;

namespace Yawble.Core.Agents;

/// <summary>
/// Where a run's model came from: the member's own setting, the agent's default, the model the person's own CLI settings
/// name (~/.codex/config.toml and the like, <see cref="ICliModelSettings"/>), or the CLI's own default.
/// </summary>
public static class ModelSources
{
    public const string Member = "member", Agent = "agent", Settings = "settings", Cli = "cli", Policy = "policy";
}

/// <summary>
/// The model a run uses and why. <see cref="Model"/> is empty only for <see cref="ModelSources.Cli"/>: the CLI picks its own.
/// <see cref="Replaced"/> is the stored name the agent no longer offers that this resolution passed over, or null.
/// </summary>
public sealed record ModelResolution(string Model, string Source, string? Replaced = null, bool ReplacedByPolicy = false);

/// <summary>Default model resolution: member override, then the agent's default, then the CLI settings' model, then the CLI's default.</summary>
public static class AgentModels
{
    public static ModelResolution Resolve(string? memberModel, string? agentDefault, string? settingsModel = null)
    {
        if (!string.IsNullOrWhiteSpace(memberModel)) return new(memberModel.Trim(), ModelSources.Member);
        if (!string.IsNullOrWhiteSpace(agentDefault)) return new(agentDefault.Trim(), ModelSources.Agent);
        if (!string.IsNullOrWhiteSpace(settingsModel) && IsValidModel(settingsModel.Trim())) return new(settingsModel.Trim(), ModelSources.Settings);
        return new("", ModelSources.Cli);
    }

    /// <summary>The settings' model, asked only when nothing above it names one (the file is not read otherwise).</summary>
    public static ModelResolution Resolve(string? memberModel, string? agentDefault, AgentCli cli, ICliModelSettings? settings) =>
        !string.IsNullOrWhiteSpace(memberModel) || !string.IsNullOrWhiteSpace(agentDefault) || settings is null
            ? Resolve(memberModel, agentDefault)
            : Resolve(memberModel, agentDefault, settings.DefaultModel(cli));

    /// <summary>
    /// <see cref="Resolve(string?, string?, string?)"/>, passing over each name <paramref name="offered"/> refuses: the member's
    /// model, then the agent's default, then the settings' model (read only when reached), down to the CLI's own default.
    /// The first name passed over is kept as <see cref="ModelResolution.Replaced"/>.
    /// </summary>
    public static ModelResolution Resolve(string? memberModel, string? agentDefault, Func<string?> settingsModel, Func<string, bool> offered) =>
        Resolve(memberModel, agentDefault, settingsModel, offered, null, null);

    /// <summary>
    /// As above, also passing over each name <paramref name="allowed"/> (the computer policy) refuses, and, when nothing the
    /// member or the agent names stands, using <paramref name="policyDefault"/> (the policy's default, already allowed)
    /// before the settings' model. <see cref="ModelResolution.ReplacedByPolicy"/> says the first name passed over was the
    /// policy's doing, not the agent's.
    /// </summary>
    public static ModelResolution Resolve(string? memberModel, string? agentDefault, Func<string?> settingsModel, Func<string, bool> offered,
        Func<string, bool>? allowed, string? policyDefault)
    {
        string? replaced = null;
        var byPolicy = false;
        string? Keep(string? model)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            var name = model.Trim();
            if (allowed is not null && !allowed(name))
            {
                if (replaced is null) byPolicy = true;
                replaced ??= name;
                return null;
            }
            if (offered(name)) return model;
            replaced ??= name;
            return null;
        }
        var member = Keep(memberModel);
        var agent = member is null ? Keep(agentDefault) : agentDefault;
        ModelResolution r;
        if (member is null && agent is null && !string.IsNullOrWhiteSpace(policyDefault) && offered(policyDefault.Trim()))
            r = new(policyDefault.Trim(), ModelSources.Policy);
        else
        {
            var settings = member is null && agent is null
                ? settingsModel() is { } s && IsValidModel(s.Trim()) ? Keep(s) : null
                : null;
            r = Resolve(member, agent, settings);
        }
        return replaced is null ? r : r with { Replaced = replaced, ReplacedByPolicy = byPolicy };
    }

    /// <summary>What a run says when it passed over a name: "The model grok-4-fast is no longer offered by Grok; this run uses the CLI's default."</summary>
    public static string ReplacedNote(ModelResolution r, AgentCli cli) =>
        $"The model {r.Replaced} is no longer offered by {cli.DisplayName()}; this run uses " + r.Source switch
        {
            ModelSources.Agent => $"the agent's default ({r.Model}).",
            ModelSources.Policy => $"your organization's default ({r.Model}).",
            ModelSources.Settings => $"the model your {cli.DisplayName()} settings name ({r.Model}).",
            ModelSources.Cli => "the CLI's default.",
            _ => $"{r.Model}.",
        };

    /// <summary>How a resolution is shown:"Agent default (opus)", "Your Codex settings (gpt-6.1-sol)", "The CLI's default".</summary>
    public static string Label(ModelResolution r, AgentCli cli) => r.Source switch
    {
        ModelSources.Agent => $"Agent default ({r.Model})",
        ModelSources.Policy => $"Organization default ({r.Model})",
        ModelSources.Settings => $"Your {cli.DisplayName()} settings ({r.Model})",
        ModelSources.Cli => "The CLI's default",
        _ => r.Model,
    };

    /// <summary>A model name is passed as one argv item; refuse what is not a plain model id (also what the compiler accepts).</summary>
    public static bool IsValidModel(string model) => model.Length is > 0 and <= 128 && Regex.IsMatch(model, "^[A-Za-z0-9._:/@-]+$");
}

/// <summary>The default model per built-in agent (agent_defaults, 0033). Empty or absent: the CLI's own default.</summary>
public sealed class AgentDefaultsStore(string connectionString, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>A default changed (which changes every member following it): the old and new value, "" for the CLI's default.</summary>
    public event Action<AgentCli, string, string>? Changed;

    public string Get(AgentCli cli)
    {
        using var c = Open();
        return c.Scalar("SELECT default_model FROM agent_defaults WHERE cli = $c;", ("$c", cli.Id())) as string ?? "";
    }

    public IReadOnlyDictionary<AgentCli, string> All() =>
        Enum.GetValues<AgentCli>().ToDictionary(c => c, Get);

    /// <summary>Sets the default; returns the old one. Raises <see cref="Changed"/> only when it differs.</summary>
    public string Set(AgentCli cli, string model)
    {
        model = model.Trim();
        if (model.Length > 0 && !AgentModels.IsValidModel(model))
            throw new ArgumentException("a model is 1-128 of [A-Za-z0-9._:/@-]");
        var before = Get(cli);
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO agent_defaults (cli, default_model, updated_at) VALUES ($c, $m, $at)
                ON CONFLICT (cli) DO UPDATE SET default_model = excluded.default_model, updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$c", cli.Id());
            cmd.Parameters.AddWithValue("$m", model);
            cmd.Parameters.AddWithValue("$at", _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            cmd.ExecuteNonQuery();
        }
        if (!string.Equals(before, model, StringComparison.Ordinal)) Changed?.Invoke(cli, before, model);
        return before;
    }

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(connectionString);
        return c;
    }
}

/// <summary>
/// The models a picker offers per CLI: the union of four sources, in this order, each model once (the first source that
/// names it is the one shown):
/// <list type="number">
/// <item>the CLI's own listing (<see cref="ICliModelListing"/>: Grok's keeper's last <c>grok models</c>, Codex's models
/// cache, <c>copilot --help</c>); never a prompt or a sign-in, with a timeout. For Yawble Agent, when its CLI gives none,
/// Yawble Cloud's model list instead (<see cref="IYawbleCloudModels"/>, with the Cloud Link's access), which counts as its listing;</item>
/// <item>the model the person's own CLI settings name (<see cref="ICliModelSettings"/>, read only);</item>
/// <item>the models this CLI's runs used over the last 90 days (<see cref="IModelsUsed"/>, usage_events);</item>
/// <item>the public model catalog (<see cref="Known"/>): the copy fetched every 6 hours, else the one built into the app.</item>
/// </list>
/// A source that fails or is not given adds nothing. The result is kept per CLI for <see cref="CacheFor"/>; a refresh asks
/// again, and a newly fetched catalog drops every kept result (<see cref="Forget"/>). The person can still type any other model name (custom text), which is passed exactly as typed.
/// A name the agent no longer offers is left out: one of <see cref="Retired"/>, and, when the CLI gave its own listing
/// (<see cref="Listing.Listed"/>), any name it does not list: the other three sources add nothing then. <see cref="IsOffered"/>
/// is the same check for one name.
/// </summary>
public sealed class ModelCatalog(
    ICliModelListing? listing = null,
    ICliModelSettings? settings = null,
    IModelsUsed? used = null,
    TimeProvider? clock = null,
    IYawbleCloudModels? cloud = null,
    Func<CatalogDocument>? published = null)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RunsWithin = TimeSpan.FromDays(90);

    /// <summary>One model and where it comes from (<see cref="ModelListFrom"/>), with the picker's label for that source.</summary>
    public sealed record Item(string Model, string From, string FromLabel);

    /// <summary>
    /// <see cref="Source"/> is the first item's source (the best one that named any model). <see cref="Listed"/>: the CLI
    /// gave its own listing, so a name not in <see cref="Models"/> is one it no longer offers.
    /// </summary>
    public sealed record Listing(IReadOnlyList<string> Models, string Source, IReadOnlyList<Item> Items, bool Listed = false);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<AgentCli, (DateTimeOffset At, Listing Listing)> _cache = [];
    /// <summary>Goes up with every <see cref="Forget"/>: a list whose building began under an earlier number is not kept.</summary>
    private int _round;

    /// <summary>
    /// Drops every kept list, so the next call builds it again. A list being built meanwhile still goes to its caller but is
    /// not kept: it may hold the old catalog's names.
    /// </summary>
    public void Forget()
    {
        lock (_lock)
        {
            _cache.Clear();
            _round++;
        }
    }

    /// <summary>The person's CLI settings reader this catalog uses (also for model resolution), or null.</summary>
    public ICliModelSettings? Settings => settings;

    /// <summary>The list for <paramref name="cli"/>: from the cache when it is younger than <see cref="CacheFor"/>, unless <paramref name="refresh"/>.</summary>
    public async Task<Listing> ListAsync(AgentCli cli, bool refresh, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        int round;
        lock (_lock)
        {
            if (!refresh && _cache.TryGetValue(cli, out var hit) && now - hit.At < CacheFor) return hit.Listing;
            round = _round;
        }
        var items = new List<Item>();
        void Add(IEnumerable<string>? models, string from)
        {
            foreach (var m in models ?? [])
            {
                var model = m.Trim();
                if (!AgentModels.IsValidModel(model) || IsRetired(cli, model)
                    || items.Any(i => string.Equals(i.Model, model, StringComparison.Ordinal))) continue;
                items.Add(new Item(model, from, ModelListFrom.Label(from, cli)));
            }
        }
        Add(await Safe(async () => listing is null ? null : await listing.ListAsync(cli, ct)), ModelListFrom.Cli);
        // Yawble Agent's CLI on this computer may not be signed in (its runs go through the Cloud Link's access): then the
        // linked site's own model list is its listing.
        if (items.Count == 0 && cli == AgentCli.YawbleAgent && cloud is not null)
            Add(await Safe(() => cloud.ListAsync(ct)), ModelListFrom.Cloud);
        var listed = items.Count > 0;
        // The CLI's own listing says what it offers now: every other source (the settings' model, the runs' models, the
        // built-in list) could only add a name it does not list, so with a listing they add nothing.
        if (!listed)
        {
            Add(await Safe(() => Task.FromResult<IReadOnlyList<string>?>(settings?.DefaultModel(cli) is { } s ? [s] : null)), ModelListFrom.Settings);
            Add(await Safe(() => Task.FromResult<IReadOnlyList<string>?>(used?.Used(cli, RunsWithin))), ModelListFrom.Runs);
            Add(Known(cli, published?.Invoke()), ModelListFrom.Builtin);
        }
        var result = new Listing([.. items.Select(i => i.Model)], items.Count > 0 ? items[0].From : ModelListFrom.Builtin, items, listed);
        lock (_lock)
        {
            if (round == _round) _cache[cli] = (now, result);
        }
        return result;

        async Task<IReadOnlyList<string>?> Safe(Func<Task<IReadOnlyList<string>?>> source)
        {
            try { return await source(); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Logs.Diag.Debug("agents", $"a model list source for {cli.Id()} failed: {e.GetType().Name}: {e.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// The models <paramref name="catalog"/> names for the agent, the names its CLI resolves itself (opus) first. Older versions
    /// stay; only retired ones are left out. Last in the merge (the other sources come first). A catalog that names none for the agent, or none given: the one built into
    /// the app, so an incomplete answer never empties a picker.
    /// </summary>
    public static IReadOnlyList<string> Known(AgentCli cli, CatalogDocument? catalog = null)
    {
        var id = cli.Id();
        List<string> Of(CatalogDocument d) => [.. d.Models
            .Where(m => m.State != "retired" && string.Equals(m.Agent, id, StringComparison.Ordinal))
            .OrderByDescending(m => m.Alias).Select(m => m.Id)];
        return catalog is not null && Of(catalog) is { Count: > 0 } named ? named : Of(CatalogSnapshot.Document);
    }

    /// <summary>
    /// Names a CLI is known to have dropped: never offered, and a run whose stored model is one of them runs on the
    /// agent's default instead, whether or not the CLI gives a listing. Grok (unified) reads Grok's settings and listing,
    /// so it drops the same names.
    /// </summary>
    public static IReadOnlyList<string> Retired(AgentCli cli) => cli switch
    {
        AgentCli.Grok or AgentCli.GrokUnified => GrokRetired,
        _ => [],
    };

    /// <summary>Whether <paramref name="model"/>, trimmed and in any letter case, is one of <see cref="Retired"/>.</summary>
    public static bool IsRetired(AgentCli cli, string? model) =>
        model is not null && Retired(cli).Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the agent still offers <paramref name="model"/>: not <see cref="Retired"/>, and, when the CLI gave its own
    /// listing, one of the items that listing named (not a settings or built-in one). Without a listing any other name
    /// stands (custom text is passed as typed).
    /// </summary>
    public static bool IsOffered(Listing listing, string model, AgentCli cli) =>
        !IsRetired(cli, model)
        && (!listing.Listed || listing.Items.Any(i => ModelListFrom.IsListing(i.From) && string.Equals(i.Model, model, StringComparison.Ordinal)));

    /// <summary><see cref="IsOffered"/> against this CLI's list (from the cache when fresh); a list that fails leaves only the retired check.</summary>
    public async Task<Func<string, bool>> OfferedAsync(AgentCli cli, CancellationToken ct)
    {
        Listing list;
        try { list = await ListAsync(cli, false, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Logs.Diag.Debug("agents", $"the model list for {cli.Id()} failed: {e.GetType().Name}: {e.Message}");
            list = new Listing([], ModelListFrom.Builtin, []);
        }
        return model => IsOffered(list, model, cli);
    }

    public static IReadOnlyList<string> GrokUnifiedModels => Sandboxing.AgentPresets.GrokUnifiedModels;
    public static IReadOnlyList<string> GrokRetired { get; } = ["grok-4-fast"];
    /// <summary>Yawble Agent's own default deployment (what it runs with when nothing names one).</summary>
    public static IReadOnlyList<string> YawbleAgentModels { get; } = ["gpt-5.4-mini"];}

/// <summary>The command line as recorded on a run: the prompt cut, secrets and run tokens redacted.</summary>
public static class RunArgv
{
    public const int PromptLimit = 200;
    public const string Redacted = "<redacted>";

    private static readonly Regex TokenShaped = new(@"(sk-[A-Za-z0-9_-]{8,}|gh[opsu]_[A-Za-z0-9_]{8,}|xai-[A-Za-z0-9_-]{8,}|Bearer\s+\S+|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_.-]+)", RegexOptions.Compiled);

    public static IReadOnlyList<string> ForRecord(IReadOnlyList<string> argv, string? prompt, IEnumerable<string?> secrets)
    {
        var secretList = secrets.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4).Select(s => s!).ToList();
        var result = new List<string>(argv.Count);
        foreach (var a in argv)
        {
            var x = a;
            if (prompt is not null && a == prompt && a.Length > PromptLimit) x = a[..PromptLimit] + "…";
            foreach (var s in secretList) x = x.Replace(s, Redacted, StringComparison.Ordinal);
            result.Add(TokenShaped.Replace(x, Redacted));
        }
        return result;
    }
}

/// <summary>The CLI's own update command, run in a visible terminal by the person (never silent, never in tests).</summary>
public static class UpdateCommands
{
    /// <summary>Null when the app does not know an update command for the CLI.</summary>
    public static IReadOnlyList<string>? For(AgentCli cli, string executable) => cli switch
    {
        AgentCli.Claude => [executable, "update"],
        AgentCli.Grok => [executable, "update"],
        AgentCli.GrokUnified => [executable, "update"],
        AgentCli.Codex => ["npm", "install", "-g", "@openai/codex@latest"],
        AgentCli.Copilot => [executable, "update"],
        // Yawble Agent is updated by the core from Yawble Cloud's release list (YawbleAgentInstaller, agents.update).
        _ => null,
    };
}

/// <summary>
/// The install command each CLI's maker documents for Windows, run in a visible terminal when the person asks (Settings >
/// Agents, Install): the person sees it, answers anything it asks, and signs in afterwards. Null for a CLI
/// with no such command and for Yawble Agent, which the core installs itself (YawbleAgentInstaller). The app finds an installed CLI without PATH (each detector also looks
/// in its maker's install folder); PATH matters to the person, who runs the CLI once to sign in. Claude Code's installer
/// leaves %USERPROFILE%\.local\bin off PATH, so its command adds it to the person's PATH when missing. The PowerShell
/// window stays open, with PATH as it is now, for that sign-in.
/// </summary>
public static class InstallCommands
{
    /// <summary>Puts %USERPROFILE%\.local\bin on the person's PATH (and this window's) when it is not there yet.</summary>
    public const string ClaudeOnPath =
        "$b = Join-Path $HOME '.local\\bin'; $p = [string][Environment]::GetEnvironmentVariable('Path', 'User'); " +
        "if (($p -split ';') -notcontains $b) { [Environment]::SetEnvironmentVariable('Path', (($p.TrimEnd(';') + ';' + $b).TrimStart(';')), 'User'); " +
        "Write-Host ('Added ' + $b + ' to your PATH.') }; if (($env:Path -split ';') -notcontains $b) { $env:Path = $env:Path + ';' + $b }; " +
        "Write-Host 'Next: run claude here to sign in.'";

    public static IReadOnlyList<string>? For(AgentCli cli) => cli switch
    {
        AgentCli.Claude => PowerShell("irm https://claude.ai/install.ps1 | iex; " + ClaudeOnPath),
        AgentCli.Grok => PowerShell($"{GrokDetector.WindowsInstall}; Write-Host 'Next: here, {GrokSignIn.LoginWords.Replace("'", "''")}.'"),
        AgentCli.Codex => ["npm", "install", "-g", "@openai/codex"],
        AgentCli.Copilot => ["winget", "install", "--id", "GitHub.Copilot", "--exact", "--source", "winget"],
        // Yawble Agent is installed by the core from Yawble Cloud's release list (YawbleAgentInstaller), with no terminal.
        _ => null,
    };

    private static IReadOnlyList<string> PowerShell(string script) => ["powershell", "-NoExit", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", script];
}

/// <summary>Opens a visible terminal that runs a command and stays open. A fake in tests.</summary>
public interface IUpdateTerminal
{
    void Open(string title, IReadOnlyList<string> command);
}

/// <summary>Windows: a new console window (cmd /k) so the person sees the update and its result.</summary>
public sealed class WindowsUpdateTerminal : IUpdateTerminal
{
    public void Open(string title, IReadOnlyList<string> command)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("opening a terminal for an update is supported on Windows only");
        // cmd /k "<"item" "item">": each item quoted (cmd strips the outer pair), so no metacharacter is interpreted.
        var line = string.Join(' ', command.Select(c => "\"" + c.Replace("\"", "") + "\""));
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = true, Arguments = "/k \"" + line + "\"" });
    }
}
