using Yawble.Core.Credentials;
using Xunit;

namespace Yawble.Core.Tests.Credentials;

#pragma warning disable CA1416 // every native call is a fake, so this is safe off macOS

/// <summary>
/// A silent Keychain call that never returns keeps the process's dialogs off. The app's own store then gives up with one
/// sentence instead of waiting for ever, makes no native call meanwhile, and works again once that call returns.
/// </summary>
public sealed class MacKeychainStoreWaitTests : IDisposable
{
    private const string Key = "slot-under-test";
    private const string Value = "value-under-test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal) { [Key] = Value };
    private readonly List<string> _made = [];
    private readonly ManualResetEventSlim _returns = new();
    private readonly MacKeychainInteraction _interaction;
    private readonly MacKeychainStore _store;
    private bool _dialogs = true;

    public MacKeychainStoreWaitTests()
    {
        _interaction = new MacKeychainInteraction(() => _dialogs, v =>
        {
            _dialogs = v;
            return true;
        }, ordinaryWait: TimeSpan.FromMilliseconds(50));
        _store = new MacKeychainStore(_interaction, new MacKeychainStore.NativeCalls(
            key => { Made("get"); return _items.GetValueOrDefault(key); },
            (key, value) => { Made("set"); _items[key] = value; },
            key => { Made("has"); return _items.ContainsKey(key); },
            key => { Made("delete"); return _items.Remove(key); }));
    }

    public void Dispose() => _returns.Set();

    private void Made(string call)
    {
        Assert.True(_dialogs, call + " ran while dialogs were off");
        _made.Add(call);
    }

    /// <summary>A silent call that macOS does not answer until <see cref="_returns"/> is set.</summary>
    private Task HangSilently()
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = Task.Factory.StartNew(() => _interaction.Silent(() =>
        {
            inside.SetResult();
            _returns.Wait();
            return true;
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        inside.Task.Wait(Ct);
        return call;
    }

    [Fact]
    public async Task WhileASilentCallHangs_EveryOperationEndsWithTheSentence_AndAllWorkOnceItReturns()
    {
        var hanging = HangSilently();
        Action[] operations = [() => _store.Get(Key), () => _store.Set(Key, "other"), () => _store.Has(Key), () => _store.Delete(Key)];
        foreach (var operation in operations)
            Assert.Equal(MacKeychainInteraction.NoAnswerText, Assert.Throws<CredentialStoreException>(operation).Message);
        Assert.Empty(_made);
        Assert.Equal(Value, _items[Key]);
        Assert.False(_dialogs);

        _returns.Set();
        await hanging.WaitAsync(Ct);
        Assert.True(_dialogs);
        Assert.Equal(Value, _store.Get(Key));
        _store.Set(Key, "other");
        Assert.Equal("other", _store.Get(Key));
        Assert.True(_store.Has(Key));
        Assert.True(_store.Delete(Key));
        Assert.False(_store.Has(Key));
        Assert.Equal(["get", "set", "get", "has", "delete", "has"], _made);
    }

    [Fact]
    public void TheLimitIsLongerThanTheReadersOwn_AndTheSentenceSaysWhatToDo()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), MacKeychainInteraction.OrdinaryLimit);
        Assert.True(MacKeychainInteraction.OrdinaryLimit > MacCopilotSignInReader.CallLimit);
        Assert.Contains("if a Keychain window is open, answer it, then try again", MacKeychainInteraction.NoAnswerText);
        Assert.Contains("restart Yawble", MacKeychainInteraction.NoAnswerText);
    }

    /// <summary>An item that macOS gives only by asking; asking goes through the same setting as the store.</summary>
    private sealed class AskedItem(MacKeychainInteraction interaction) : IMacKeychainItems
    {
        public bool Asked { get; private set; }

        public IReadOnlyList<MacKeychainItem> Find(string service) => [new("https://github.com:alice")];

        public MacKeychainAnswer ReadSilently(string service, string account) => MacKeychainAnswer.Not(MacKeychainOutcome.NotAllowed);

        public MacKeychainAnswer ReadAsking(string service, string account) => interaction.Ordinary(() =>
        {
            Asked = true;
            return MacKeychainAnswer.Of("never-given");
        });
    }

    [Fact]
    public async Task TheButtonThatAsks_AnswersNoAnswer_WhileASilentCallHangs()
    {
        var hanging = HangSilently();
        var items = new AskedItem(_interaction);
        var reader = new MacCopilotSignInReader(items, TimeSpan.FromSeconds(20), () => MacCopilotSignInReader.OwnProgram);
        Assert.Equal(CopilotPermission.NoAnswer, await reader.AskAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.False(items.Asked);

        // The button can be pressed again, and then asks.
        _returns.Set();
        await hanging.WaitAsync(Ct);
        Assert.Equal(CopilotPermission.Allowed, await reader.AskAsync(TimeSpan.FromSeconds(20), Ct));
        Assert.True(items.Asked);
    }
}
