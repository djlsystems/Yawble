using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Yawble.Core.Credentials;

/// <summary>One entry of the keyring: its attributes, never its secret.</summary>
/// <param name="Id">Names the entry for <see cref="ISecretServiceItems.ReadSecret"/>.</param>
/// <param name="Changed">When the entry was last changed, as the keyring says it (seconds since 1970); 0 when unknown.</param>
public sealed record SecretServiceItem(string Id, bool Locked, string? Username, string? Account, ulong Changed = 0);

public enum SecretServiceFault
{
    /// <summary>libsecret is not installed.</summary>
    NoLibrary,

    /// <summary>No Secret Service answers (no keyring, or no session bus).</summary>
    NoService,

    /// <summary>The keyring answered, but the entry could not be read.</summary>
    ReadFailed,
}

/// <summary>A keyring call failed. The message names the fault alone, never what the keyring said.</summary>
public sealed class SecretServiceException(SecretServiceFault fault) : Exception("Secret Service: " + fault)
{
    public SecretServiceFault Fault { get; } = fault;
}

/// <summary>
/// The native keyring calls of a reader of another program's entries (tests give a fake). Read only: it has no way to
/// store, clear or unlock. Each call blocks, and ends early when its token is cancelled.
/// </summary>
public interface ISecretServiceItems
{
    /// <summary>Every entry whose "service" attribute is <paramref name="service"/>, locked ones too, in the keyring's order.</summary>
    /// <exception cref="SecretServiceException">No libsecret, or no Secret Service.</exception>
    IReadOnlyList<SecretServiceItem> Find(string service, CancellationToken ct);

    /// <summary>The secret of one entry of <paramref name="service"/>; null when it is gone, locked or empty.</summary>
    /// <exception cref="SecretServiceException">As <see cref="Find"/>, or the entry could not be read.</exception>
    string? ReadSecret(string service, string id, CancellationToken ct);
}

/// <summary>
/// <see cref="ISecretServiceItems"/> through libsecret. It searches without SECRET_SEARCH_UNLOCK and loads one entry's
/// secret by itself: secret_password_lookup, which the app's own store uses, may ask the person to unlock the keyring.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxSecretServiceItems : ISecretServiceItems
{
    private const string LibSecret = "libsecret-1.so.0";
    private const string LibGlib = "libglib-2.0.so.0";
    private const string LibGio = "libgio-2.0.so.0";
    private const string LibGObject = "libgobject-2.0.so.0";

    private const int SearchAll = 1 << 1; // SECRET_SEARCH_ALL; UNLOCK (1 << 2) and LOAD_SECRETS (1 << 3) are never given

    public IReadOnlyList<SecretServiceItem> Find(string service, CancellationToken ct)
    {
        var items = new List<SecretServiceItem>();
        Search(service, ct, (item, _) =>
        {
            items.Add(Describe(item));
            return true;
        });
        return items;
    }

    public string? ReadSecret(string service, string id, CancellationToken ct)
    {
        string? secret = null;
        Search(service, ct, (item, cancellable) =>
        {
            if (IdOf(item) != id) return true;
            if (secret_item_get_locked(item) == 0) secret = Load(item, cancellable, ct);
            return false;
        });
        return secret;
    }

    private static string Load(IntPtr item, IntPtr cancellable, CancellationToken ct)
    {
        var error = IntPtr.Zero;
        var loaded = secret_item_load_secret_sync(item, cancellable, ref error);
        Check(error, SecretServiceFault.ReadFailed, ct);
        if (loaded == 0) throw new SecretServiceException(SecretServiceFault.ReadFailed);
        var value = secret_item_get_secret(item);
        if (value == IntPtr.Zero) throw new SecretServiceException(SecretServiceFault.ReadFailed);
        try
        {
            var text = secret_value_get(value, out var length);
            var bytes = new byte[checked((int)length)];
            if (bytes.Length > 0) Marshal.Copy(text, bytes, 0, bytes.Length);
            try
            {
                return Encoding.UTF8.GetString(bytes);
            }
            finally
            {
                Array.Clear(bytes);
            }
        }
        finally
        {
            secret_value_unref(value);
        }
    }

    /// <summary>Hands each entry found to <paramref name="each"/> until it answers false.</summary>
    private static void Search(string service, CancellationToken ct, Func<IntPtr, IntPtr, bool> each)
    {
        if (!NativeLibrary.TryLoad(LibSecret, out _) || !NativeLibrary.TryLoad(LibGio, out _)
            || !NativeLibrary.TryLoad(LibGObject, out _) || !NativeLibrary.TryLoad(LibGlib, out var glib))
            throw new SecretServiceException(SecretServiceFault.NoLibrary);

        var cancellable = g_cancellable_new();
        var table = g_hash_table_new(NativeLibrary.GetExport(glib, "g_str_hash"), NativeLibrary.GetExport(glib, "g_str_equal"));
        var key = Marshal.StringToCoTaskMemUTF8("service");
        var value = Marshal.StringToCoTaskMemUTF8(service);
        var secrets = IntPtr.Zero;
        var list = IntPtr.Zero;
        try
        {
            // Disposing the registration waits for a cancel in progress, so the cancellable outlives it.
            using var cancel = ct.Register(() => g_cancellable_cancel(cancellable));
            g_hash_table_insert(table, key, value);
            var error = IntPtr.Zero;
            secrets = secret_service_get_sync(0, cancellable, ref error);
            Check(error, SecretServiceFault.NoService, ct);
            if (secrets == IntPtr.Zero) throw new SecretServiceException(SecretServiceFault.NoService);
            list = secret_service_search_sync(secrets, IntPtr.Zero, table, SearchAll, cancellable, ref error);
            Check(error, SecretServiceFault.NoService, ct);
            // GList { gpointer data; GList *next; GList *prev; }
            for (var node = list; node != IntPtr.Zero; node = Marshal.ReadIntPtr(node, IntPtr.Size))
                if (!each(Marshal.ReadIntPtr(node), cancellable)) break;
        }
        finally
        {
            for (var node = list; node != IntPtr.Zero; node = Marshal.ReadIntPtr(node, IntPtr.Size)) g_object_unref(Marshal.ReadIntPtr(node));
            if (list != IntPtr.Zero) g_list_free(list);
            if (secrets != IntPtr.Zero) g_object_unref(secrets);
            g_hash_table_unref(table);
            Marshal.FreeCoTaskMem(key);
            Marshal.FreeCoTaskMem(value);
            g_object_unref(cancellable);
        }
    }

    private static SecretServiceItem Describe(IntPtr item)
    {
        var attributes = secret_item_get_attributes(item);
        try
        {
            return new SecretServiceItem(IdOf(item), secret_item_get_locked(item) != 0,
                Attribute(attributes, "username"), Attribute(attributes, "account"), secret_item_get_modified(item));
        }
        finally
        {
            if (attributes != IntPtr.Zero) g_hash_table_unref(attributes);
        }
    }

    private static string? Attribute(IntPtr attributes, string name)
    {
        if (attributes == IntPtr.Zero) return null;
        var key = Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            return Marshal.PtrToStringUTF8(g_hash_table_lookup(attributes, key));
        }
        finally
        {
            Marshal.FreeCoTaskMem(key);
        }
    }

    private static string IdOf(IntPtr item) => Marshal.PtrToStringUTF8(g_dbus_proxy_get_object_path(item)) ?? "";

    private static void Check(IntPtr error, SecretServiceFault fault, CancellationToken ct)
    {
        if (error == IntPtr.Zero) return;
        g_error_free(error);
        ct.ThrowIfCancellationRequested();
        throw new SecretServiceException(fault);
    }

    [DllImport(LibSecret)]
    private static extern IntPtr secret_service_get_sync(int flags, IntPtr cancellable, ref IntPtr error);

    [DllImport(LibSecret)]
    private static extern IntPtr secret_service_search_sync(IntPtr service, IntPtr schema, IntPtr attributes, int flags,
        IntPtr cancellable, ref IntPtr error);

    [DllImport(LibSecret)]
    private static extern IntPtr secret_item_get_attributes(IntPtr item);

    [DllImport(LibSecret)]
    private static extern int secret_item_get_locked(IntPtr item);

    [DllImport(LibSecret)]
    private static extern ulong secret_item_get_modified(IntPtr item);

    [DllImport(LibSecret)]
    private static extern int secret_item_load_secret_sync(IntPtr item, IntPtr cancellable, ref IntPtr error);

    [DllImport(LibSecret)]
    private static extern IntPtr secret_item_get_secret(IntPtr item);

    [DllImport(LibSecret)]
    private static extern IntPtr secret_value_get(IntPtr value, out nuint length);

    [DllImport(LibSecret)]
    private static extern void secret_value_unref(IntPtr value);

    [DllImport(LibGio)]
    private static extern IntPtr g_cancellable_new();

    [DllImport(LibGio)]
    private static extern void g_cancellable_cancel(IntPtr cancellable);

    [DllImport(LibGio)]
    private static extern IntPtr g_dbus_proxy_get_object_path(IntPtr proxy);

    [DllImport(LibGObject)]
    private static extern void g_object_unref(IntPtr instance);

    [DllImport(LibGlib)]
    private static extern IntPtr g_hash_table_new(IntPtr hashFunc, IntPtr equalFunc);

    [DllImport(LibGlib)]
    private static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);

    [DllImport(LibGlib)]
    private static extern IntPtr g_hash_table_lookup(IntPtr table, IntPtr key);

    [DllImport(LibGlib)]
    private static extern void g_hash_table_unref(IntPtr table);

    [DllImport(LibGlib)]
    private static extern void g_list_free(IntPtr list);

    [DllImport(LibGlib)]
    private static extern void g_error_free(IntPtr error);
}
