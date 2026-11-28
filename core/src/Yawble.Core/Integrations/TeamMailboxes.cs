using System.Text.Json.Nodes;

namespace Yawble.Core.Integrations;

/// <summary>
/// What a caller outside the integrations needs of the mailboxes (the Email integrations): whether a name is one, and
/// one operation on one for a member of a team. <see cref="IntegrationTeamMailboxes"/> is the real one; tests fake it.
/// </summary>
public interface ITeamMailboxes
{
    /// <summary>Whether there is a mailbox of that name ("name" or "email:name"), turned on for any team or none.</summary>
    Task<bool> ExistsAsync(string name, CancellationToken ct);

    /// <summary><see cref="IntegrationService.CallMailboxAsync"/>: a refusal throws <see cref="WorkflowApiRefusedException"/>.</summary>
    Task<MailboxResult> CallAsync(WorkflowCaller caller, string mailbox, string operation, JsonObject args, CancellationToken ct);
}

/// <summary><see cref="ITeamMailboxes"/> over the app's <see cref="IntegrationService"/>, which may be made later than its user: a call waits for it.</summary>
public sealed class IntegrationTeamMailboxes(Task<IntegrationService> service) : ITeamMailboxes
{
    public IntegrationTeamMailboxes(IntegrationService service) : this(Task.FromResult(service)) { }

    public async Task<bool> ExistsAsync(string name, CancellationToken ct) => (await service.WaitAsync(ct)).HasEmailIntegration(name);

    public async Task<MailboxResult> CallAsync(WorkflowCaller caller, string mailbox, string operation, JsonObject args, CancellationToken ct) =>
        await (await service.WaitAsync(ct)).CallMailboxAsync(caller, mailbox, operation, args, ct);
}
