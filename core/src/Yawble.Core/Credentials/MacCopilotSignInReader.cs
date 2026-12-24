namespace Yawble.Core.Credentials;

/// <summary>How asking the person for permission to read Copilot's sign-in ended.</summary>
public enum CopilotPermission
{
    /// <summary>The token was read, now or without asking.</summary>
    Allowed,
    Denied,

    /// <summary>The person has not answered yet (a later answer still counts), or macOS could not ask or was not let.</summary>
    NoAnswer,

    /// <summary>Copilot is not signed in on this computer.</summary>
    NotFound,

    /// <summary>The person is being asked already.</summary>
    Busy,

    /// <summary>This system never asks.</summary>
    NotNeeded,
}

/// <summary>
/// The one way to ask the person for permission. It is apart from <see cref="ICopilotSignInReader"/>, which never asks, and
/// is reached only from the button the person presses.
/// </summary>
public interface ICopilotSignInPermission
{
    /// <summary>Asks, and waits at most <paramref name="limit"/> for the answer.</summary>
    Task<CopilotPermission> AskAsync(TimeSpan limit, CancellationToken ct);
}

/// <summary>
/// macOS: Copilot CLI's generic passwords in the login Keychain, service "copilot-cli", one per GitHub account. The items
/// admit only the program that wrote them until the person permits another, so there are two reads: a silent one, which macOS
/// refuses instead of asking, for every caller; and <see cref="AskAsync"/>, which may ask.
/// <para>
/// A token is kept in memory until the core ends: with "Allow" (once) macOS gives it a single time. It is dropped by
/// <see cref="Forget"/> (GitHub answered 401) and by a <see cref="Find"/> that sees another or a changed item (a new
/// sign-in); every launch starts with one.
/// </para>
/// <para>
/// While the person is being asked, no other Keychain call is made here: macOS handles one access check of a process at a
/// time, so it would wait for the answer too. <see cref="Find"/> then answers what was found before, and a read is refused.
/// </para>
/// <para>
/// macOS gives the permission to the running program, so only <see cref="OwnProgram"/> asks. Started as
/// <c>dotnet yawble-core.dll</c>, the program is dotnet, and Always Allow would permit every .NET program.
/// </para>
/// </summary>
/// <param name="program">The full path of the running program; null: this process's own (a test gives another).</param>
public sealed class MacCopilotSignInReader(IMacKeychainItems items, TimeSpan? limit = null, Func<string?>? program = null)
    : ICopilotSignInReader, ICopilotSignInPermission
{
    public const string Service = "copilot-cli";

    /// <summary>The file name of the one program that may ask the person.</summary>
    public const string OwnProgram = "yawble-core";

    private readonly Func<string?> _program = program ?? (() => Environment.ProcessPath);

    /// <summary>How long a caller waits for one silent Keychain call.</summary>
    public static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(5);

    public const string NoAnswerText = "GitHub Copilot's sign-in could not be read because the Keychain did not answer in time. "
        + "If a Keychain window is open, answer it, then try again.";

    public const string ReadFailedText = "The Keychain did not give GitHub Copilot's sign-in to Yawble. "
        + "Run 'copilot' in your own terminal and sign in again with /login, then try again.";

    private const string What = "GitHub Copilot's sign-in (macOS login Keychain)";

    private readonly TimeSpan _limit = limit ?? CallLimit;

    // Held for one silent Keychain call at a time.
    private readonly object _callGate = new();
    private Task? _unfinished;

    // Guards everything below.
    private readonly object _gate = new();
    private Kept? _kept;
    private long _drops;
    private bool _asking;
    private CopilotSignInEntry? _prompt; // the item macOS is asking about now

    /// <summary>A class, not a record, so that no text form of it holds the token.</summary>
    private sealed class Kept(MacKeychainItem item, string token)
    {
        public MacKeychainItem Item => item;
        public string Token => token;
    }

    public CopilotSignInEntry Find()
    {
        if (Prompt() is { } asked) return asked;
        MacKeychainItem? item;
        try
        {
            item = First(Bounded(() => items.Find(Service)), null);
        }
        catch (TimeoutException)
        {
            return Prompt() ?? new CopilotSignInEntry(false, Service, What, NoAnswerText);
        }
        catch (CredentialStoreException)
        {
            return new CopilotSignInEntry(false, Service, What, ReadFailedText);
        }
        lock (_gate)
        {
            if (_kept is { } kept && kept.Item != item) Drop();
        }
        return item is null ? new CopilotSignInEntry(false, $"the Keychain item \"{Service}\"", What) : Entry(item);
    }

    public CopilotTokenRead Read(string? where = null)
    {
        long drops;
        lock (_gate)
        {
            if (_kept is { } kept && (where is null || where == kept.Item.Account)) return CopilotTokenRead.Of(kept.Token);
            if (_prompt is not null) return CopilotTokenRead.PermissionNeeded;
            drops = _drops;
        }

        MacKeychainItem? item;
        MacKeychainAnswer answer;
        try
        {
            (item, answer) = Bounded(() => First(items.Find(Service), where) is { } found
                ? ((MacKeychainItem?)found, items.ReadSilently(Service, found.Account))
                : (null, MacKeychainAnswer.Not(MacKeychainOutcome.NotFound)));
        }
        catch (TimeoutException)
        {
            return Prompt() is not null ? CopilotTokenRead.PermissionNeeded : CopilotTokenRead.Failed(NoAnswerText);
        }
        catch (CredentialStoreException)
        {
            return CopilotTokenRead.Failed(ReadFailedText);
        }

        switch (answer.Outcome)
        {
            case MacKeychainOutcome.Ok when item is not null && !string.IsNullOrWhiteSpace(answer.Secret):
                lock (_gate)
                {
                    // A 401 or a new sign-in while this read was under way: its token is used once and not kept.
                    if (drops == _drops) _kept = new Kept(item, answer.Secret);
                }
                return CopilotTokenRead.Of(answer.Secret);
            case MacKeychainOutcome.NotFound:
                return CopilotTokenRead.None;
            case MacKeychainOutcome.NotAllowed or MacKeychainOutcome.Denied:
                return CopilotTokenRead.PermissionNeeded;
            default:
                return CopilotTokenRead.Failed(ReadFailedText);
        }
    }

    public bool NeedsPermission(string? where = null) => Read(where).NeedsPermission;

    public void Forget()
    {
        lock (_gate) Drop();
    }

    public async Task<CopilotPermission> AskAsync(TimeSpan limit, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_asking) return CopilotPermission.Busy;
            _asking = true;
        }
        var answer = new TaskCompletionSource<CopilotPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Its own thread: the call lasts until the person answers and cannot be cancelled. A background one never holds up the core's exit.
        new Thread(() =>
        {
            var result = CopilotPermission.NoAnswer;
            try
            {
                result = Ask();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Nothing of it is shown; the person can press the button again.
            }
            finally
            {
                lock (_gate)
                {
                    _asking = false;
                    _prompt = null;
                }
                answer.SetResult(result);
            }
        }) { IsBackground = true, Name = "copilot keychain prompt" }.Start();
        try
        {
            return await answer.Task.WaitAsync(limit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return CopilotPermission.NoAnswer;
        }
    }

    private CopilotPermission Ask()
    {
        // Already permitted, or nothing to ask about: no dialog opens.
        var silent = Read();
        if (silent.Token is not null) return CopilotPermission.Allowed;
        if (!silent.NeedsPermission) return silent.Problem is null ? CopilotPermission.NotFound : CopilotPermission.NoAnswer;
        if (First(items.Find(Service), null) is not { } item) return CopilotPermission.NotFound;
        if (Path.GetFileName(_program()) != OwnProgram) return CopilotPermission.NoAnswer;

        lock (_gate) _prompt = Entry(item);
        var answer = items.ReadAsking(Service, item.Account);
        lock (_gate) _prompt = null;

        switch (answer.Outcome)
        {
            case MacKeychainOutcome.Ok when !string.IsNullOrWhiteSpace(answer.Secret):
                // Signed in again, or out, while the person was being asked: that answer was for the old item.
                var now = First(items.Find(Service), null);
                if (now is null) return CopilotPermission.NotFound;
                if (now != item) return Read().Token is not null ? CopilotPermission.Allowed : CopilotPermission.NoAnswer;
                // A 401 meanwhile was for an earlier token. Should this one be refused too, its own 401 drops it.
                lock (_gate) _kept = new Kept(item, answer.Secret);
                return CopilotPermission.Allowed;
            case MacKeychainOutcome.Denied:
                return CopilotPermission.Denied;
            case MacKeychainOutcome.NotFound:
                return CopilotPermission.NotFound;
            default:
                return CopilotPermission.NoAnswer;
        }
    }

    private CopilotSignInEntry? Prompt()
    {
        lock (_gate) return _prompt;
    }

    private void Drop()
    {
        _kept = null;
        _drops++;
    }

    private static CopilotSignInEntry Entry(MacKeychainItem item) => new(true, item.Account, What);

    /// <summary>The item of Copilot CLI's to use (<see cref="CopilotAccounts.Choose"/>), or the one of that name.</summary>
    private static MacKeychainItem? First(IReadOnlyList<MacKeychainItem> all, string? where) =>
        CopilotAccounts.Choose([.. all.Select(i => i.Account)], where) is >= 0 and var at ? all[at] : null;

    /// <summary>
    /// Runs silent Keychain calls on their own background thread, and stops waiting past the limit. Until a call that did
    /// not end in time does end, every later one is refused at once, so threads never pile up.
    /// </summary>
    private T Bounded<T>(Func<T> call)
    {
        if (!System.Threading.Monitor.TryEnter(_callGate, _limit)) throw new TimeoutException();
        try
        {
            if (_unfinished is { IsCompleted: false }) throw new TimeoutException();
            var answer = new TaskCompletionSource<(T? Value, Exception? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() =>
            {
                try { answer.SetResult((call(), null)); }
                catch (Exception e) { answer.SetResult((default, e)); }
            }) { IsBackground = true, Name = "copilot keychain" }.Start();
            _unfinished = answer.Task;
            if (!answer.Task.Wait(_limit)) throw new TimeoutException();
            return answer.Task.Result switch
            {
                { Error: null } ok => ok.Value!,
                { Error: TimeoutException } => throw new TimeoutException(),
                _ => throw new CredentialStoreException("the Keychain could not be read"),
            };
        }
        finally
        {
            System.Threading.Monitor.Exit(_callGate);
        }
    }
}
