using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Agents;
using Xunit;

namespace Yawble.Core.Tests.Credentials;

/// <summary>
/// A login Keychain described as data. A silent read gives a secret only once the person chose Always Allow; the asking read
/// waits for <see cref="Answer"/>. It counts every call; nothing real is looked up and no dialog opens.
/// </summary>
internal sealed class FakeMacKeychain : IMacKeychainItems
{
    private readonly List<(MacKeychainItem Item, string Secret)> _items = [];
    private readonly HashSet<string> _always = [];
    private int _finds;
    private int _silent;
    private int _asked;

    public int Finds => Volatile.Read(ref _finds);
    public int SilentReads => Volatile.Read(ref _silent);
    public int Prompts => Volatile.Read(ref _asked);

    public enum Person { Allow, AlwaysAllow, Deny }

    /// <summary>What the person presses. Unset, the dialog stays open.</summary>
    public TaskCompletionSource<Person> Answer { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set once a dialog is open.</summary>
    public ManualResetEventSlim Open { get; } = new();

    public MacKeychainOutcome? AskGives { get; set; }
    public MacKeychainOutcome? SilentGives { get; set; }
    public bool SearchFails { get; set; }
    public ManualResetEventSlim? Hang { get; set; }
    public Action? DuringSilentRead { get; set; }
    public List<bool> OnBackgroundThread { get; } = [];

    public FakeMacKeychain Add(string account, string secret, string changed = "1")
    {
        lock (_items) _items.Add((new MacKeychainItem(account, changed), secret));
        return this;
    }

    public FakeMacKeychain Clear()
    {
        lock (_items) _items.Clear();
        return this;
    }

    public FakeMacKeychain Permit(string account)
    {
        lock (_items) _always.Add(account);
        return this;
    }

    public IReadOnlyList<MacKeychainItem> Find(string service)
    {
        Interlocked.Increment(ref _finds);
        Enter(service);
        if (SearchFails) throw new CredentialStoreException("the Keychain could not be searched (OSStatus -25307)");
        lock (_items) return [.. _items.Select(i => i.Item)];
    }

    public MacKeychainAnswer ReadSilently(string service, string account)
    {
        Interlocked.Increment(ref _silent);
        Enter(service);
        DuringSilentRead?.Invoke();
        if (SilentGives is { } fault) return MacKeychainAnswer.Not(fault);
        lock (_items) return _always.Contains(account) ? Secret(account) : MacKeychainAnswer.Not(MacKeychainOutcome.NotAllowed);
    }

    public MacKeychainAnswer ReadAsking(string service, string account)
    {
        Interlocked.Increment(ref _asked);
        Enter(service);
        if (AskGives is { } fault) return MacKeychainAnswer.Not(fault);
        MacKeychainAnswer held;
        lock (_items) held = Secret(account);
        Open.Set();
        var pressed = Answer.Task.GetAwaiter().GetResult();
        if (pressed == Person.Deny) return MacKeychainAnswer.Not(MacKeychainOutcome.Denied);
        if (pressed == Person.AlwaysAllow) Permit(account);
        return held;
    }

    private MacKeychainAnswer Secret(string account) =>
        _items.Where(i => i.Item.Account == account).Select(i => MacKeychainAnswer.Of(i.Secret)).FirstOrDefault() ?? MacKeychainAnswer.Not(MacKeychainOutcome.NotFound);

    private void Enter(string service)
    {
        Assert.Equal("copilot-cli", service);
        lock (OnBackgroundThread) OnBackgroundThread.Add(Thread.CurrentThread.IsBackground);
        Hang?.Wait();
    }
}

/// <summary>
/// Copilot's own sign-in on macOS: which Keychain item counts, that finding and every ordinary read never ask, what a press
/// of the button gives, that an open dialog holds nobody up, how long a token is kept, and that no text holds it.
/// </summary>
public class MacCopilotSignInReaderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Alice = "https://github.com:alice";
    private static readonly string Token = "gho_" + "FAKEmacCopilotOne0000000000000000000";
    private static readonly string Other = "gho_" + "FAKEmacCopilotTwo0000000000000000000";
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    private readonly FakeMacKeychain _keychain = new();

    /// <summary>The program of an installed Mac app: the one that may ask.</summary>
    internal const string OwnProgram = "/Applications/Yawble.app/Contents/Resources/core/yawble-core";

    private MacCopilotSignInReader Reader(TimeSpan? limit = null) => new(_keychain, limit ?? Long, () => OwnProgram);

    private Task<CopilotPermission> OpenPrompt(MacCopilotSignInReader reader, TimeSpan? limit = null)
    {
        var asking = reader.AskAsync(limit ?? Long, Ct);
        Assert.True(_keychain.Open.Wait(Long, Ct));
        return asking;
    }

    // ------------------------------------------------------------------ which item

    [Theory]
    [InlineData("https://github.com:alice")]
    [InlineData("https://github.com:alice:github")]
    public void Finding_ReadsAttributesOnly(string account)
    {
        _keychain.Add(account, Token);
        var entry = Reader().Find();
        Assert.Equal((true, account, null), (entry.Found, entry.Where, entry.Problem));
        Assert.Equal((1, 0, 0), (_keychain.Finds, _keychain.SilentReads, _keychain.Prompts));
    }

    [Fact]
    public void OfTwoAccounts_TheFirstListedIsUsed_AndANamedOneIsReadByName()
    {
        _keychain.Add("https://github.com:zoe", Token).Add(Alice, Other).Permit("https://github.com:zoe").Permit(Alice);
        Assert.Equal("https://github.com:zoe", Reader().Find().Where);
        Assert.Equal(Token, Reader().Read().Token);
        Assert.Equal(Other, Reader().Read(Alice).Token);
    }

    [Theory]
    [InlineData("https://github.com:alice", "https://github.com:alice:github")]
    [InlineData("https://github.com:alice:github", "https://github.com:alice")]
    public async Task OfOneLoginsTwoItems_TheNewerNameIsFoundReadAndAskedAbout_WhateverTheOrder(string first, string second)
    {
        const string newer = Alice + ":github";
        string Secret(string account) => account == newer ? Token : Other;
        _keychain.Add(first, Secret(first)).Add(second, Secret(second));
        _keychain.Answer.SetResult(FakeMacKeychain.Person.AlwaysAllow);
        var reader = Reader();
        Assert.Equal(newer, reader.Find().Where);
        Assert.Equal(CopilotPermission.Allowed, await reader.AskAsync(Long, Ct));
        Assert.Equal(Token, reader.Read().Token);
        reader.Find();
        Assert.Equal(Token, reader.Read(newer).Token); // finding again chose the same item: kept
        Assert.Equal(1, _keychain.Prompts);

        // Always Allow was given for that item alone, and it is the one a new core reads silently.
        Assert.Equal(Token, Reader().Read().Token);
        Assert.True(Reader().Read(Alice).NeedsPermission);
    }

    [Fact]
    public void TheFirstLoginListedWins_AlsoWhenOnlyTheSecondHasTheNewerName()
    {
        const string zoe = "https://github.com:zoe";
        _keychain.Add(zoe, Token).Add(Alice + ":github", Other).Permit(zoe).Permit(Alice + ":github");
        Assert.Equal(zoe, Reader().Find().Where);
        Assert.Equal(Token, Reader().Read().Token);
    }

    [Theory]
    [InlineData("https://acme.ghe.com:alice")]
    [InlineData("https://github.com:alice:entra")]
    [InlineData("https://github.com.evil.example:alice")]
    [InlineData("https://github.com:")]
    [InlineData("https://github.com:alice:copilot-mcp-oauth")]
    [InlineData("copilot-mcp-oauth")]
    [InlineData("alice")] // how the GitHub CLI names its entries
    [InlineData("")]
    public async Task AnyOtherItem_IsNeverRead_NorAskedAbout(string account)
    {
        _keychain.Add(account, Token).Permit(account);
        var reader = Reader();
        Assert.False(reader.Find().Found);
        Assert.Null(reader.Read().Token);
        Assert.Null(reader.Read().Problem);
        Assert.Equal(CopilotPermission.NotFound, await reader.AskAsync(Long, Ct));
        Assert.Equal((0, 0), (_keychain.SilentReads, _keychain.Prompts));

        // Listed first, it does not hide Copilot's own.
        _keychain.Add(Alice, Other).Permit(Alice);
        Assert.Equal(Other, reader.Read().Token);
    }

    // ------------------------------------------------------------------ the silent read

    [Fact]
    public void WithoutPermission_AReadIsRefusedWithTheSentence_AndNothingIsAsked()
    {
        _keychain.Add(Alice, Token);
        var reader = Reader();
        for (var i = 0; i < 3; i++)
        {
            var read = reader.Read();
            Assert.Null(read.Token);
            Assert.True(read.NeedsPermission);
            Assert.Equal("Yawble needs your permission to read GitHub Copilot's sign-in from the Keychain. Press \"Allow access\" in Settings, then Agents, "
                + "and choose Always Allow.", read.Problem);
        }
        Assert.True(reader.NeedsPermission());
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public void AfterAlwaysAllow_AFreshReaderReadsSilently()
    {
        _keychain.Add(Alice, Token).Permit(Alice);
        var reader = Reader();
        for (var i = 0; i < 3; i++) Assert.Equal(Token, reader.Read().Token);
        Assert.False(reader.NeedsPermission());
        Assert.Equal((1, 0), (_keychain.SilentReads, _keychain.Prompts)); // kept in memory
    }

    [Fact]
    public void AKeychainThatFails_SaysSo_AndIsNotAPermissionMatter()
    {
        _keychain.Add(Alice, Token).SilentGives = MacKeychainOutcome.Failed;
        Assert.Equal((MacCopilotSignInReader.ReadFailedText, false), (Reader().Read().Problem, Reader().Read().NeedsPermission));
        _keychain.SilentGives = null;
        _keychain.Permit(Alice).Clear().Add(Alice, " ");
        Assert.Equal(MacCopilotSignInReader.ReadFailedText, Reader().Read().Problem);
        _keychain.SearchFails = true;
        Assert.Equal((false, MacCopilotSignInReader.ReadFailedText), (Reader().Find().Found, Reader().Find().Problem));
        Assert.Equal(MacCopilotSignInReader.ReadFailedText, Reader().Read().Problem);
    }

    [Fact]
    public void AKeychainThatHangs_IsGivenUpOnAtTheLimit_AndNoOtherCallStartsUntilItEnds()
    {
        using var hang = new ManualResetEventSlim();
        _keychain.Add(Alice, Token).Permit(Alice).Hang = hang;
        var reader = Reader(TimeSpan.FromMilliseconds(200));
        Assert.Equal(MacCopilotSignInReader.NoAnswerText, reader.Find().Problem);
        for (var i = 0; i < 5; i++) Assert.Equal(MacCopilotSignInReader.NoAnswerText, reader.Read().Problem);
        Assert.Equal(1, _keychain.Finds);
        hang.Set();
        Assert.True(SpinWait.SpinUntil(() => reader.Read().Token == Token, Long));
    }

    // ------------------------------------------------------------------ who may ask

    [Theory]
    [InlineData(OwnProgram, 1, CopilotPermission.Allowed)]
    [InlineData("/usr/local/share/dotnet/dotnet", 0, CopilotPermission.NoAnswer)]
    [InlineData("/usr/local/share/dotnet/yawble-core.dll", 0, CopilotPermission.NoAnswer)]
    [InlineData("/Applications/yawble-core/dotnet", 0, CopilotPermission.NoAnswer)]
    [InlineData(null, 0, CopilotPermission.NoAnswer)]
    public async Task OnlyYawblesOwnProgramAsks(string? program, int prompts, CopilotPermission expected)
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.AlwaysAllow);
        var reader = new MacCopilotSignInReader(_keychain, Long, () => program);
        Assert.Equal(expected, await reader.AskAsync(Long, Ct));
        Assert.Equal(prompts, _keychain.Prompts);
        Assert.Equal(prompts == 0, reader.Read().NeedsPermission);
    }

    [Fact]
    public async Task ThisProcess_IsNotYawblesOwnProgram_SoByDefaultItDoesNotAsk()
    {
        _keychain.Add(Alice, Token);
        Assert.Equal(CopilotPermission.NoAnswer, await new MacCopilotSignInReader(_keychain, Long).AskAsync(Long, Ct));
        Assert.Equal(0, _keychain.Prompts);
    }

    [Fact]
    public async Task AnotherProgram_StillSaysWhatNeedsNoQuestion()
    {
        var reader = new MacCopilotSignInReader(_keychain, Long, () => "/usr/local/share/dotnet/dotnet");
        Assert.Equal(CopilotPermission.NotFound, await reader.AskAsync(Long, Ct));
        _keychain.Add(Alice, Token).Permit(Alice);
        Assert.Equal(CopilotPermission.Allowed, await reader.AskAsync(Long, Ct));
        Assert.Equal(0, _keychain.Prompts);
    }

    // ------------------------------------------------------------------ asking

    [Theory]
    [InlineData((int)FakeMacKeychain.Person.Allow, true)]
    [InlineData((int)FakeMacKeychain.Person.AlwaysAllow, false)]
    public async Task Allow_LastsUntilTheCoreEnds_AlwaysAllow_AfterThatToo(int pressed, bool neededAfterARestart)
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult((FakeMacKeychain.Person)pressed);
        var reader = Reader();
        Assert.Equal(CopilotPermission.Allowed, await reader.AskAsync(Long, Ct));
        Assert.Equal(Token, reader.Read().Token);
        Assert.Equal(Token, reader.Read(Alice).Token);
        Assert.False(reader.NeedsPermission());
        // Pressed again: the token is there, so no second dialog.
        Assert.Equal(CopilotPermission.Allowed, await reader.AskAsync(Long, Ct));
        Assert.Equal(1, _keychain.Prompts);
        Assert.Equal(neededAfterARestart, Reader().NeedsPermission()); // a new core
        Assert.Equal(1, _keychain.Prompts);
    }

    [Fact]
    public async Task Deny_ChangesNothing_AndIsNotAskedAgainByItself()
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Deny);
        var reader = Reader();
        Assert.Equal(CopilotPermission.Denied, await reader.AskAsync(Long, Ct));
        for (var i = 0; i < 3; i++) Assert.True(reader.Read().NeedsPermission);
        reader.Find();
        Assert.Equal(1, _keychain.Prompts);
        await reader.AskAsync(Long, Ct); // only another press asks
        Assert.Equal(2, _keychain.Prompts);
    }

    [Theory]
    [InlineData((int)MacKeychainOutcome.NotAllowed, CopilotPermission.NoAnswer)] // no screen to ask on
    [InlineData((int)MacKeychainOutcome.Failed, CopilotPermission.NoAnswer)]
    [InlineData((int)MacKeychainOutcome.NotFound, CopilotPermission.NotFound)]
    public async Task WhenMacOSCannotAsk_NothingIsClaimedOfThePerson(int gives, CopilotPermission expected)
    {
        _keychain.Add(Alice, Token).AskGives = (MacKeychainOutcome)gives;
        Assert.Equal(expected, await Reader().AskAsync(Long, Ct));
    }

    [Fact]
    public async Task WhileTheDialogIsOpen_ASecondPressIsBusy_AndOtherCallersAreAnsweredAtOnce()
    {
        _keychain.Add(Alice, Token);
        var reader = Reader();
        var asking = OpenPrompt(reader);
        var before = (_keychain.Finds, _keychain.SilentReads);

        Assert.Equal(CopilotPermission.Busy, await reader.AskAsync(Long, Ct));
        Assert.True(reader.Read().NeedsPermission);
        Assert.True(reader.NeedsPermission(Alice));
        Assert.Equal((true, Alice), (reader.Find().Found, reader.Find().Where));
        // No Keychain call was made for them: it would have waited for the person too.
        Assert.Equal(before, (_keychain.Finds, _keychain.SilentReads));
        Assert.Equal(1, _keychain.Prompts);
        Assert.False(asking.IsCompleted);

        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        Assert.Equal(CopilotPermission.Allowed, await asking);
        Assert.Equal(Token, reader.Read().Token);
    }

    [Fact]
    public async Task PastTheLimit_ItIsNoAnswer_StillBusy_AndALateAnswerCounts()
    {
        _keychain.Add(Alice, Token);
        var reader = Reader();
        var asking = OpenPrompt(reader, TimeSpan.FromMilliseconds(500));
        Assert.Equal(CopilotPermission.NoAnswer, await asking);
        Assert.Equal(CopilotPermission.Busy, await reader.AskAsync(Long, Ct));
        Assert.True(reader.Read().NeedsPermission);

        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        Assert.True(SpinWait.SpinUntil(() => reader.Read().Token == Token, Long));
        Assert.Equal(1, _keychain.Prompts);
    }

    [Fact]
    public async Task ACallerThatGoesAway_LeavesTheDialogToThePerson()
    {
        _keychain.Add(Alice, Token);
        var reader = Reader();
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var asking = reader.AskAsync(Long, gone.Token);
        Assert.True(_keychain.Open.Wait(Long, Ct));
        await gone.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        Assert.True(SpinWait.SpinUntil(() => reader.Read().Token == Token, Long));
    }

    [Fact]
    public async Task EveryKeychainCallRunsOnABackgroundThread_SoNoneHoldsUpTheCoresExit()
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        var reader = Reader();
        reader.Find();
        await reader.AskAsync(Long, Ct);
        Assert.True(_keychain.OnBackgroundThread.Count >= 4);
        Assert.All(_keychain.OnBackgroundThread, Assert.True);
    }

    // ------------------------------------------------------------------ dropped

    [Fact]
    public async Task ARefusalByGitHub_DropsTheToken_SoAllowOnceIsNeededAgain()
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        var reader = Reader();
        await reader.AskAsync(Long, Ct);
        reader.Forget();
        Assert.True(reader.Read().NeedsPermission);
    }

    [Fact]
    public async Task ANewSignIn_DropsTheToken_WhenLookedForAgain()
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        var reader = Reader();
        await reader.AskAsync(Long, Ct);
        reader.Find();
        Assert.Equal(Token, reader.Read().Token); // the same item: kept

        _keychain.Clear().Add(Alice, Other, changed: "2");
        reader.Find();
        Assert.True(reader.Read().NeedsPermission);

        _keychain.Clear(); // signed out
        reader.Find();
        Assert.Equal((null, null), (reader.Read().Token, reader.Read().Problem));
    }

    [Fact]
    public void ARefusalDuringASilentRead_KeepsNothingOfThatRead()
    {
        _keychain.Add(Alice, Token).Permit(Alice);
        var reader = Reader();
        _keychain.DuringSilentRead = reader.Forget;
        Assert.Equal(Token, reader.Read().Token);
        _keychain.DuringSilentRead = null;
        reader.Read();
        Assert.Equal(2, _keychain.SilentReads);
    }

    [Fact]
    public async Task ARefusalWhileTheDialogIsOpen_WasForAnEarlierToken_SoTheAnswerCounts()
    {
        _keychain.Add(Alice, Token);
        var reader = Reader();
        var asking = OpenPrompt(reader);
        reader.Forget();
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        Assert.Equal(CopilotPermission.Allowed, await asking);
        Assert.Equal(Token, reader.Read().Token);
    }

    [Theory]
    [InlineData((int)FakeMacKeychain.Person.Allow, true, CopilotPermission.NoAnswer)]
    [InlineData((int)FakeMacKeychain.Person.AlwaysAllow, true, CopilotPermission.Allowed)]
    [InlineData((int)FakeMacKeychain.Person.Allow, false, CopilotPermission.NotFound)]
    public async Task ASignInChangedWhileTheDialogIsOpen_NeverKeepsTheOldToken(int pressed, bool signedInAgain, CopilotPermission expected)
    {
        _keychain.Add(Alice, Token);
        var reader = Reader();
        var asking = OpenPrompt(reader);
        _keychain.Clear();
        if (signedInAgain) _keychain.Add(Alice, Other, changed: "2");
        _keychain.Answer.SetResult((FakeMacKeychain.Person)pressed);
        Assert.Equal(expected, await asking);
        Assert.Equal(expected == CopilotPermission.Allowed ? Other : null, reader.Read().Token);
    }

    // ------------------------------------------------------------------ dialogs on or off, for the whole process

    private sealed class Setting(bool allowed = true)
    {
        public bool Allowed = allowed;
        public bool GetFails, SetFails;
        public MacKeychainInteraction Interaction(TimeSpan? wait = null) => new(() => GetFails ? null : Allowed, v =>
        {
            if (SetFails) return false;
            Allowed = v;
            return true;
        }, wait);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASilentCall_HasDialogsOff_AndPutsBackWhatWasThere_AfterAFailureToo(bool before)
    {
        var setting = new Setting(before);
        var interaction = setting.Interaction();
        Assert.False(interaction.Silent(() => setting.Allowed));
        Assert.Equal(before, setting.Allowed);
        Assert.Throws<InvalidOperationException>(() => interaction.Silent<int>(() => throw new InvalidOperationException()));
        Assert.Equal(before, setting.Allowed);
        Assert.Equal(before, interaction.Ordinary(() => setting.Allowed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenDialogsCannotBeTurnedOff_TheSilentCallIsNotMade(bool getFails)
    {
        var setting = new Setting { GetFails = getFails, SetFails = !getFails };
        var made = false;
        Assert.Throws<CredentialStoreException>(() => setting.Interaction().Silent(() => made = true));
        Assert.False(made);
    }

    [Fact]
    public async Task AnOrdinaryCall_NeverRunsWhileDialogsAreOff()
    {
        var setting = new Setting();
        var interaction = setting.Interaction(Long);
        using var silent = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        var off = Task.Run(() => interaction.Silent(() =>
        {
            silent.Set();
            end.Wait(Ct);
            return setting.Allowed;
        }), Ct);
        silent.Wait(Ct);
        var ordinary = Task.Run(() => interaction.Ordinary(() => setting.Allowed), Ct);
        await Task.Delay(100, Ct);
        Assert.False(ordinary.IsCompleted);
        end.Set();
        Assert.False(await off);
        Assert.True(await ordinary);
    }

    [Fact]
    public async Task ASilentCall_DoesNotWaitForAnOpenDialog_AndOrdinaryOnesGoOn()
    {
        var setting = new Setting();
        var interaction = setting.Interaction(TimeSpan.FromMilliseconds(50));
        using var open = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        var dialog = Task.Run(() => interaction.Ordinary(() =>
        {
            open.Set();
            end.Wait(Ct);
            return true;
        }), Ct);
        open.Wait(Ct);
        Assert.Throws<TimeoutException>(() => interaction.Silent(() => 1));
        Assert.True(setting.Allowed);
        Assert.Equal(1, interaction.Ordinary(() => 1));
        end.Set();
        await dialog;
    }

    [Theory]
    [InlineData(0, false, MacKeychainOutcome.Ok)]
    [InlineData(-25300, false, MacKeychainOutcome.NotFound)]
    [InlineData(-25308, false, MacKeychainOutcome.NotAllowed)]
    [InlineData(-25315, false, MacKeychainOutcome.NotAllowed)]
    [InlineData(-25293, false, MacKeychainOutcome.NotAllowed)] // how securityd refuses when it may not ask
    [InlineData(-25293, true, MacKeychainOutcome.Denied)]
    [InlineData(-128, true, MacKeychainOutcome.Denied)]
    [InlineData(-25308, true, MacKeychainOutcome.NotAllowed)] // no screen: the person was not asked
    [InlineData(-67701, true, MacKeychainOutcome.Failed)]
    public void AStatus_MeansOneThing(int status, bool asked, MacKeychainOutcome expected)
    {
#pragma warning disable CA1416 // no Keychain call: the mapping alone
        Assert.Equal(expected, MacKeychainItems.OutcomeOf(status, asked));
#pragma warning restore CA1416
    }

    // ------------------------------------------------------------------ the switch, and what is shown

    [Fact]
    public void MacOSIsSwitchedOff_AndLooksForNothing()
    {
        Assert.False(CopilotSignInSystems.IsOn(TargetOs.MacOS));
        _keychain.Add(Alice, Token).Permit(Alice);
        SignInCatalog.CopilotReader = Reader();
        Assert.Equal(SignInStatus.Pending, SignInCatalog.Copilot(new FakeHost(TargetOs.MacOS, "/Users/alice").Host()).Status);
        Assert.Equal((0, 0, 0), (_keychain.Finds, _keychain.SilentReads, _keychain.Prompts));
    }

    [Fact]
    public async Task NoTextFormHoldsTheToken()
    {
        _keychain.Add(Alice, Token);
        _keychain.Answer.SetResult(FakeMacKeychain.Person.Allow);
        var reader = Reader();
        var texts = new List<string?> { reader.Read().ToString(), (await reader.AskAsync(Long, Ct)).ToString(), reader.Read().ToString(),
            reader.Find().ToString(), reader.ToString(), MacKeychainAnswer.Of(Token).ToString() };
        Assert.All(texts, t => Assert.DoesNotContain("FAKEmac", t));
    }
}
