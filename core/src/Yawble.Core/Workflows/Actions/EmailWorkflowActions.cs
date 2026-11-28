using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Email;
using Yawble.Core.Integrations;
using Yawble.Core.Workflows.Engine;
using Yawble.Core.Workflows.Language;
using Yawble.Core.Workflows.Running;
using IntegrationCaller = Yawble.Core.Integrations.WorkflowCaller;
using RunCaller = Yawble.Core.Workflows.Running.WorkflowCaller;

namespace Yawble.Core.Workflows.Actions;

/// <summary>What an Email action does to the mailbox: reads it, changes it (a dry run does not perform these), or sends mail (no action has this class).</summary>
public enum EmailActionClass
{
    Read,
    Change,
    Send,
}

/// <summary>One action of the Email integration: its name (as a workflow's <c>requires</c> lists it), what it does, its arguments and result.</summary>
public sealed record EmailActionSpec(string Name, EmailActionClass Class, WorkflowActionSignature Signature);

/// <summary>
/// The Email integration's actions for workflows (kind "email"): the mailbox operations of <see cref="MailOperations"/>, each with its
/// arguments as a JSON schema and the schema its result has.
/// </summary>
public static class EmailActions
{
    public const string Kind = "email";

    public const string List = MailOperations.List;
    public const string Get = MailOperations.Get;
    public const string Search = MailOperations.Search;
    public const string Thread = MailOperations.Thread;
    public const string MarkRead = MailOperations.MarkRead;
    public const string Move = MailOperations.Move;

    public static readonly IReadOnlyList<EmailActionSpec> All =
        [.. MailOperations.All.Select(o => new EmailActionSpec(o.Name, o.Changes ? EmailActionClass.Change : EmailActionClass.Read, new(ArgsSchema(o), ResultOf(o.Name))))];

    public static EmailActionSpec? Find(string action) => All.FirstOrDefault(a => a.Name == action);

    private static string ResultOf(string operation) => operation switch
    {
        MailOperations.List => "EmailList",
        MailOperations.Search or MailOperations.Thread => "list<EmailMessage>",
        _ => "EmailMessage",
    };

    /// <summary>The operation's arguments as a JSON schema: an optional one may be null; a date-time is a string of that format.</summary>
    private static JsonObject ArgsSchema(MailOperation operation)
    {
        var properties = new JsonObject();
        foreach (var a in operation.Arguments)
        {
            var type = a.Type == MailOperations.Instant ? "string" : a.Type;
            var p = new JsonObject { ["type"] = a.Required ? type : new JsonArray(type, "null") };
            if (a.Type == MailOperations.Instant) p["format"] = "date-time";
            p["description"] = a.Description;
            properties[a.Name] = p;
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. operation.Arguments.Where(a => a.Required).Select(a => (JsonNode)a.Name)]),
        };
    }
}

/// <summary>The "email" kind's catalog: the fixed actions above; changing unless a read; each with its signature.</summary>
public sealed class EmailWorkflowActionCatalog : IWorkflowActionCatalog, IWorkflowActionSignatures
{
    public static readonly EmailWorkflowActionCatalog Instance = new();

    public bool HasAction(string kind, string action) => kind == EmailActions.Kind && EmailActions.Find(action) is not null;

    public bool IsChanging(string kind, string action) =>
        kind != EmailActions.Kind || EmailActions.Find(action) is not { Class: EmailActionClass.Read };

    public WorkflowActionSignature? Signature(string kind, string action) => kind == EmailActions.Kind ? EmailActions.Find(action)?.Signature : null;
}

/// <summary>What the workflow's Email actions need from the integrations: one call on a signed-in mailbox. <see cref="IntegrationWorkflowEmail"/> is the real one.</summary>
public interface IWorkflowEmail
{
    /// <summary><see cref="IntegrationService.UseEmailForWorkflowAsync"/>: refusals throw <see cref="WorkflowApiRefusedException"/>.</summary>
    Task<T> UseAsync<T>(IntegrationCaller caller, string integration, string action, JsonObject args, Func<EmailMailbox, Task<T>> work, CancellationToken ct);
}

/// <summary><see cref="IWorkflowEmail"/> over the app's <see cref="IntegrationService"/>, which is made after the workflow runner: a call waits for it.</summary>
public sealed class IntegrationWorkflowEmail(Task<IntegrationService> service) : IWorkflowEmail
{
    public IntegrationWorkflowEmail(IntegrationService service) : this(Task.FromResult(service)) { }

    public async Task<T> UseAsync<T>(IntegrationCaller caller, string integration, string action, JsonObject args, Func<EmailMailbox, Task<T>> work, CancellationToken ct)
    {
        var svc = await service.WaitAsync(ct);
        return await svc.UseEmailForWorkflowAsync(caller, integration, action, args, work, ct);
    }
}

public sealed class EmailWorkflowActionsProvider(IWorkflowEmail email) : IWorkflowActionsProvider
{
    public IWorkflowActionCatalog Catalog => EmailWorkflowActionCatalog.Instance;

    public IWorkflowActions For(RunCaller caller) => new EmailWorkflowActions(email, caller);
}

/// <summary>
/// One run's Email actions: the step's <c>use</c> is bound (per member) to one of the team's Email integrations. The args are checked against
/// the action's signature before anything is opened; a refusal, a bad argument or a mail failure fails the step with its reason. A changing
/// action in a dry run without a catalog is not performed (the engine's "would" result).
/// </summary>
public sealed class EmailWorkflowActions(IWorkflowEmail email, RunCaller caller) : IWorkflowActions, IWorkflowActionCatalog, IWorkflowActionSignatures
{
    public bool HasAction(string kind, string action) => EmailWorkflowActionCatalog.Instance.HasAction(kind, action);

    public bool IsChanging(string kind, string action) => EmailWorkflowActionCatalog.Instance.IsChanging(kind, action);

    public WorkflowActionSignature? Signature(string kind, string action) => EmailWorkflowActionCatalog.Instance.Signature(kind, action);

    public async Task<JsonNode?> InvokeAsync(WorkflowActionCall call, CancellationToken ct)
    {
        if (call.Kind != EmailActions.Kind) throw new WorkflowActionException($"{call.Use}: '{call.Kind}' is not email");
        var spec = EmailActions.Find(call.Action) ?? throw new WorkflowActionException($"{call.Use}: email has no action '{Clip(call.Action)}'");
        var args = call.Args ?? [];
        CheckArgs(call.Use, spec, args);
        if (!caller.Bindings.TryGetValue(call.Use, out var integration) || string.IsNullOrWhiteSpace(integration))
            throw new WorkflowActionException($"'{call.Use}' is not bound to one of {caller.Team}'s Email integrations");
        if ((caller.DryRun || call.DryRun) && spec.Class != EmailActionClass.Read)
            return new JsonObject { ["dryRun"] = true, ["wouldCall"] = spec.Name };

        var who = new IntegrationCaller(caller.Team, caller.Member ?? ApiWorkflowActions.TestRunMember,
            caller.RunId.ToString(CultureInfo.InvariantCulture), caller.DryRun || call.DryRun);
        try
        {
            return await email.UseAsync<JsonNode?>(who, integration, spec.Name, args, mailbox => MailOperations.RunAsync(mailbox, MailOperations.Find(spec.Name)!, args, ct), ct);
        }
        catch (WorkflowApiRefusedException e) { throw new WorkflowActionException(e.Message); }
        catch (MailException e) { throw new WorkflowActionException($"{call.Use} {spec.Name}: {e.Message}"); }
        catch (ArgumentException e) { throw new WorkflowActionException($"{call.Use} {spec.Name}: {e.Message}"); }
    }

    /// <summary>The args against the signature: no other argument, the required ones there, each of its JSON type; else the step fails.</summary>
    public static void CheckArgs(string use, EmailActionSpec spec, JsonObject args)
    {
        var props = spec.Signature.Args["properties"] as JsonObject ?? [];
        var unknown = args.Select(p => p.Key).Where(k => !props.ContainsKey(k)).ToList();
        if (unknown.Count > 0)
            throw new WorkflowActionException($"{use} {spec.Name}: no argument '{Clip(unknown[0])}' (it takes {string.Join(", ", props.Select(p => p.Key))})");
        var problems = JsonSchemaValidator.Validate(spec.Signature.Args, args);
        if (problems.Count > 0) throw new WorkflowActionException($"{use} {spec.Name}: {problems[0]}");
        foreach (var (key, value) in args)
            if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Trim().Length == 0 && Required(spec, key))
                throw new WorkflowActionException($"{use} {spec.Name}: '{key}' is empty");
        if (MailOperations.WholeOf(args, "max") is < 0) throw new WorkflowActionException($"{use} {spec.Name}: max cannot be negative");
    }

    private static bool Required(EmailActionSpec spec, string key) =>
        (spec.Signature.Args["required"] as JsonArray)?.Any(r => (string?)r == key) == true;

    private static string Clip(string s) => s.Length <= 60 ? s : s[..60] + "...";
}
