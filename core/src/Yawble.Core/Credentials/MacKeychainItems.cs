using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Yawble.Core.Credentials;

/// <summary>One Keychain item of another program: its attributes, never its secret.</summary>
/// <param name="Changed">The item's modification date as the Keychain writes it; empty when unknown.</param>
public sealed record MacKeychainItem(string Account, string Changed = "");

public enum MacKeychainOutcome
{
    Ok,

    /// <summary>macOS would have to ask the person (access to the item, or the Keychain's password), and was not let.</summary>
    NotAllowed,

    /// <summary>The person was asked and said no.</summary>
    Denied,

    NotFound,

    Failed,
}

/// <summary>What one read of an item's secret gave. Not a record: its text form never holds the secret.</summary>
public sealed class MacKeychainAnswer
{
    private MacKeychainAnswer(MacKeychainOutcome outcome, string? secret)
    {
        Outcome = outcome;
        Secret = secret;
    }

    public MacKeychainOutcome Outcome { get; }

    /// <summary>Set only with <see cref="MacKeychainOutcome.Ok"/>.</summary>
    public string? Secret { get; }

    public static MacKeychainAnswer Of(string secret) => new(MacKeychainOutcome.Ok, secret);

    public static MacKeychainAnswer Not(MacKeychainOutcome outcome) => new(outcome, null);

    public override string ToString() => "Keychain: " + Outcome;
}

/// <summary>
/// The native calls of a reader of another program's Keychain items (tests give a fake). Read only: it has no way to add,
/// change or delete an item, or to change who may read it. No call can be cancelled.
/// </summary>
public interface IMacKeychainItems
{
    /// <summary>Every generic password of <paramref name="service"/>, in the Keychain's order: attributes only, so nothing is asked.</summary>
    IReadOnlyList<MacKeychainItem> Find(string service);

    /// <summary>The secret, when macOS gives it without asking the person anything; otherwise <see cref="MacKeychainOutcome.NotAllowed"/>.</summary>
    MacKeychainAnswer ReadSilently(string service, string account);

    /// <summary>The secret; macOS may ask the person, and the call then lasts until they answer.</summary>
    MacKeychainAnswer ReadAsking(string service, string account);
}

/// <summary>
/// Whether macOS may show a Keychain dialog for this process. The setting (SecKeychainSetUserInteractionAllowed) is one for
/// the whole process, so every Keychain call of the core goes through here: a silent call has the process to itself while
/// the setting is off, and puts back what was there before; calls that need the ordinary setting share.
/// </summary>
/// <param name="wait">How long a silent call waits for the ordinary ones under way.</param>
/// <param name="ordinaryWait">How long an ordinary call waits for a silent one; null: <see cref="OrdinaryLimit"/>.</param>
public sealed class MacKeychainInteraction(Func<bool?> get, Func<bool, bool> set, TimeSpan? wait = null, TimeSpan? ordinaryWait = null)
{
    /// <summary>Longer than a caller waits for a silent call (<see cref="MacCopilotSignInReader.CallLimit"/>), so only one that hangs is given up on.</summary>
    public static readonly TimeSpan OrdinaryLimit = TimeSpan.FromSeconds(10);

    public const string NoAnswerText = "The Keychain did not answer in time, so Yawble could not use the credentials it keeps there: "
        + "if a Keychain window is open, answer it, then try again, and if this happens again, restart Yawble.";

    private readonly ReaderWriterLockSlim _lock = new();
    private readonly TimeSpan _wait = wait ?? TimeSpan.FromSeconds(1);
    private readonly TimeSpan _ordinaryWait = ordinaryWait ?? OrdinaryLimit;

    /// <summary>Runs <paramref name="call"/> with the setting as it is, never with a silent call's.</summary>
    /// <exception cref="CredentialStoreException">A silent call is under way and does not end. Dialogs may still be off, so the call was not made.</exception>
    public T Ordinary<T>(Func<T> call)
    {
        if (!_lock.TryEnterReadLock(_ordinaryWait)) throw new CredentialStoreException(NoAnswerText);
        try { return call(); }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>Runs <paramref name="call"/> with dialogs off.</summary>
    /// <exception cref="TimeoutException">An ordinary call is under way and does not end (it may be asking the person).</exception>
    /// <exception cref="CredentialStoreException">Dialogs could not be turned off, so the call was not made.</exception>
    public T Silent<T>(Func<T> call)
    {
        if (!_lock.TryEnterWriteLock(_wait)) throw new TimeoutException();
        try
        {
            if (get() is not { } before) throw new CredentialStoreException("the Keychain's dialogs could not be turned off");
            try
            {
                if (!set(false)) throw new CredentialStoreException("the Keychain's dialogs could not be turned off");
                return call();
            }
            finally
            {
                set(before);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }
}

/// <summary>
/// <see cref="IMacKeychainItems"/> through the Security framework, in this process, so that a permission the person gives is
/// given to the core's own signed program. /usr/bin/security would get it for every program that can run that tool.
/// <para>
/// What keeps a read of a login (file-based) Keychain item silent, from Apple's published source
/// (github.com/apple-oss-distributions/Security): SecKeychainSetUserInteractionAllowed(false) makes the read send
/// credentials without a prompt sample (Globals::itemCredentials, OSX/libsecurity_keychain/lib/Globals.cpp), and securityd
/// asks only when they hold one (SecurityServerAcl::validate, securityd/src/acls.cpp). It refuses with
/// errSecAuthFailed as well as errSecInteractionNotAllowed. SecItemCopyMatching's authentication-UI options are not looked
/// at on that path (OSX/libsecurity_keychain/lib/SecItem.cpp).
/// </para>
/// <para>
/// A locked Keychain is told apart first and not read: the credentials that would ask for its password are chosen when the
/// Keychain is first opened, so the setting may come too late for that dialog.
/// </para>
/// <para>
/// A development build is not signed, so macOS may ask again after each build. Run as <c>dotnet yawble-core.dll</c>, the
/// program that asks would be dotnet: <see cref="MacCopilotSignInReader"/> then never asks.
/// </para>
/// </summary>
[SupportedOSPlatform("macos")]
public sealed partial class MacKeychainItems : IMacKeychainItems
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const uint GenericPassword = 0x67656E70; // 'genp'
    private const uint ServiceAttribute = 0x73766365; // 'svce'
    private const uint AccountAttribute = 0x61636374; // 'acct'
    private const uint ChangedAttribute = 0x6D646174; // 'mdat'
    private const uint UnlockedState = 1;

    /// <summary>The setting of this process. The app's own store shares it.</summary>
    public static MacKeychainInteraction Interaction { get; } = new(
        () => SecKeychainGetUserInteractionAllowed(out var allowed) == 0 ? allowed != 0 : null,
        allowed => SecKeychainSetUserInteractionAllowed(allowed ? (byte)1 : (byte)0) == 0);

    public IReadOnlyList<MacKeychainItem> Find(string service) => Interaction.Silent(() =>
    {
        var found = new List<MacKeychainItem>();
        Search(service, (_, item) =>
        {
            found.Add(item);
            return true;
        });
        return found;
    });

    public MacKeychainAnswer ReadSilently(string service, string account) =>
        Interaction.Silent(() => ReadFirst(service, account, onlyUnlocked: true));

    public MacKeychainAnswer ReadAsking(string service, string account) =>
        Interaction.Ordinary(() => ReadFirst(service, account, onlyUnlocked: false));

    /// <summary>What a status of a read means.</summary>
    internal static MacKeychainOutcome OutcomeOf(int status, bool asked) => status switch
    {
        0 => MacKeychainOutcome.Ok,
        -25300 => MacKeychainOutcome.NotFound, // errSecItemNotFound
        -128 or -25293 => asked ? MacKeychainOutcome.Denied : MacKeychainOutcome.NotAllowed, // errSecUserCanceled, errSecAuthFailed
        // errSecInteractionNotAllowed, errSecInteractionRequired (the one Apple documents for dialogs turned off), errSecInDarkWake
        -25308 or -25315 or -25320 => MacKeychainOutcome.NotAllowed,
        _ => MacKeychainOutcome.Failed,
    };

    private static MacKeychainAnswer ReadFirst(string service, string account, bool onlyUnlocked)
    {
        var answer = MacKeychainAnswer.Not(MacKeychainOutcome.NotFound);
        Search(service, (item, about) =>
        {
            if (about.Account != account) return true;
            answer = onlyUnlocked && !IsUnlocked(item) ? MacKeychainAnswer.Not(MacKeychainOutcome.NotAllowed) : ReadSecret(item, asked: !onlyUnlocked);
            return false;
        });
        return answer;
    }

    private static bool IsUnlocked(IntPtr item)
    {
        if (SecKeychainItemCopyKeychain(item, out var keychain) != 0 || keychain == IntPtr.Zero) return false;
        try { return SecKeychainGetStatus(keychain, out var state) == 0 && (state & UnlockedState) != 0; }
        finally { CFRelease(keychain); }
    }

    private static MacKeychainAnswer ReadSecret(IntPtr item, bool asked)
    {
        var status = SecKeychainItemCopyContent(item, IntPtr.Zero, IntPtr.Zero, out var length, out var data);
        if (status != 0) return MacKeychainAnswer.Not(OutcomeOf(status, asked));
        var bytes = new byte[length];
        try
        {
            if (length > 0) Marshal.Copy(data, bytes, 0, bytes.Length);
            return MacKeychainAnswer.Of(Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            Array.Clear(bytes);
            SecKeychainItemFreeContent(IntPtr.Zero, data);
        }
    }

    /// <summary>Hands each item of <paramref name="service"/> to <paramref name="each"/> until it answers false.</summary>
    private static unsafe void Search(string service, Func<IntPtr, MacKeychainItem, bool> each)
    {
        var name = Encoding.UTF8.GetBytes(service);
        fixed (byte* text = name)
        {
            // Both stay in place until the search ends.
            var wanted = new KeychainAttribute { Tag = ServiceAttribute, Length = (uint)name.Length, Data = (IntPtr)text };
            var list = new KeychainAttributeList { Count = 1, Attributes = (IntPtr)(&wanted) };
            Check(SecKeychainSearchCreateFromAttributes(IntPtr.Zero, GenericPassword, (IntPtr)(&list), out var search));
            Each(search, each);
        }
    }

    private static void Each(IntPtr search, Func<IntPtr, MacKeychainItem, bool> each)
    {
        try
        {
            while (true)
            {
                var status = SecKeychainSearchCopyNext(search, out var item);
                if (status == -25300) return; // errSecItemNotFound: no more
                Check(status);
                try
                {
                    if (!each(item, Describe(item))) return;
                }
                finally
                {
                    CFRelease(item);
                }
            }
        }
        finally
        {
            CFRelease(search);
        }
    }

    private static unsafe MacKeychainItem Describe(IntPtr item)
    {
        var attributes = stackalloc KeychainAttribute[2];
        attributes[0] = new KeychainAttribute { Tag = AccountAttribute };
        attributes[1] = new KeychainAttribute { Tag = ChangedAttribute };
        var list = new KeychainAttributeList { Count = 2, Attributes = (IntPtr)attributes };
        // Neither a length nor a data pointer is given, so the secret is not decrypted.
        Check(SecKeychainItemCopyAttributes(item, IntPtr.Zero, (IntPtr)(&list), IntPtr.Zero, IntPtr.Zero));
        try
        {
            return new MacKeychainItem(Text(attributes[0]), Text(attributes[1]).TrimEnd('\0'));
        }
        finally
        {
            SecKeychainItemFreeContent((IntPtr)(&list), IntPtr.Zero);
        }
    }

    private static string Text(KeychainAttribute attribute) =>
        attribute.Data == IntPtr.Zero || attribute.Length == 0 ? "" : Marshal.PtrToStringUTF8(attribute.Data, checked((int)attribute.Length));

    private static void Check(int status)
    {
        if (status != 0) throw new CredentialStoreException($"the Keychain could not be searched (OSStatus {status})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeychainAttribute
    {
        public uint Tag;
        public uint Length;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeychainAttributeList
    {
        public uint Count;
        public IntPtr Attributes;
    }

    [LibraryImport(Security)]
    private static partial int SecKeychainGetUserInteractionAllowed(out byte state);

    [LibraryImport(Security)]
    private static partial int SecKeychainSetUserInteractionAllowed(byte state);

    [LibraryImport(Security)]
    private static partial int SecKeychainSearchCreateFromAttributes(IntPtr keychainOrArray, uint itemClass, IntPtr attributes, out IntPtr search);

    [LibraryImport(Security)]
    private static partial int SecKeychainSearchCopyNext(IntPtr search, out IntPtr item);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemCopyKeychain(IntPtr item, out IntPtr keychain);

    [LibraryImport(Security)]
    private static partial int SecKeychainGetStatus(IntPtr keychain, out uint state);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemCopyContent(IntPtr item, IntPtr itemClass, IntPtr attributes, out uint length, out IntPtr data);

    [LibraryImport(Security, EntryPoint = "SecKeychainItemCopyContent")]
    private static partial int SecKeychainItemCopyAttributes(IntPtr item, IntPtr itemClass, IntPtr attributes, IntPtr noLength, IntPtr noData);

    [LibraryImport(Security)]
    private static partial int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(IntPtr cf);
}
