using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Vesper.Companion;

/// <summary>Where her endpoint keys are kept (never in a file). One service, one entry per user name.</summary>
public interface ICredentialStore
{
    /// <summary>The secret stored for <paramref name="user"/>, or null.</summary>
    string? Get(string user);

    void Set(string user, string secret);

    /// <summary>Removes the entry; false when there was none.</summary>
    bool Delete(string user);
}

/// <summary>
/// The Windows Credential Manager, read and written exactly as Python's <c>keyring</c> (WinVaultKeyring) does, so
/// keys earlier versions stored keep working: a generic credential whose target is the service name, holding the
/// user name and the secret as UTF-16. When a second user is stored for the same service, the first one moves to
/// the target <c>{user}@{service}</c> (Windows keeps one credential per target, keyring works round that).
/// </summary>
public sealed class WindowsCredentialStore(string service = Config.KeyringService) : ICredentialStore
{
    /// <summary>Service <c>se2-vesper</c>, Vesper's entries.</summary>
    public static readonly WindowsCredentialStore Default = new();

    public string Service { get; } = service;

    string Compound(string user) => $"{user}@{Service}";

    public string? Get(string user)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var c = Read(Service);
        if (c is null || (user.Length > 0 && c.Value.User != user)) c = Read(Compound(user));
        return c?.Secret;
    }

    public void Set(string user, string secret)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("the credential store needs Windows");
        if (Read(Service) is { } existing)
            Write(Compound(existing.User), existing.User, existing.Secret); // keyring's dance: the old one moves aside
        Write(Service, user, secret);
    }

    public bool Delete(string user)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var deleted = false;
        foreach (var target in new[] { Service, Compound(user) })
        {
            if (Read(target) is { } c && c.User == user)
            {
                deleted = true;
                Native.CredDeleteW(target, CredTypeGeneric, 0);
            }
        }
        return deleted;
    }

    const int CredTypeGeneric = 1;
    const int CredPersistEnterprise = 3; // keyring's default persistence
    const int ErrorNotFound = 1168;

    [SupportedOSPlatform("windows")]
    static (string User, string Secret)? Read(string target)
    {
        if (!Native.CredReadW(target, CredTypeGeneric, 0, out var p))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound) return null;
            throw new Win32Exception(err);
        }
        try
        {
            var c = Marshal.PtrToStructure<Native.CREDENTIAL>(p);
            var blob = new byte[c.CredentialBlobSize];
            if (c.CredentialBlobSize > 0) Marshal.Copy(c.CredentialBlob, blob, 0, blob.Length);
            return (c.UserName ?? "", Decode(blob));
        }
        finally
        {
            Native.CredFree(p);
        }
    }

    // keyring writes UTF-16 and reads UTF-16, falling back to UTF-8 for entries other tools wrote.
    static string Decode(byte[] blob)
    {
        try
        {
            var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            var s = utf16.GetString(blob);
            return s.StartsWith('\uFEFF') ? s[1..] : s;
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8.GetString(blob);
        }
    }

    [SupportedOSPlatform("windows")]
    static void Write(string target, string user, string secret)
    {
        var blob = Encoding.Unicode.GetBytes(secret);
        var mem = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
        try
        {
            Marshal.Copy(blob, 0, mem, blob.Length);
            var c = new Native.CREDENTIAL
            {
                Type = CredTypeGeneric,
                TargetName = target,
                UserName = user,
                Comment = "Stored by SE2 Vesper",
                CredentialBlobSize = blob.Length,
                CredentialBlob = mem,
                Persist = CredPersistEnterprise,
            };
            if (!Native.CredWriteW(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string? TargetName;
            public string? Comment;
            public long LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string? TargetAlias;
            public string? UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredWriteW(ref CREDENTIAL credential, int flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CredDeleteW(string target, int type, int flags);

        [DllImport("advapi32.dll")]
        public static extern void CredFree(IntPtr buffer);
    }
}

/// <summary>Her endpoint keys in the credential store.</summary>
public static class ApiKeys
{
    /// <summary>Keeps the key of the endpoint at <paramref name="apiBase"/>, for that host only; an empty key removes
    /// it. Storing DeepSeek's key also drops 0.1's entry it replaces.</summary>
    public static void Store(string key, string apiBase, ICredentialStore? store = null)
    {
        store ??= WindowsCredentialStore.Default;
        key = key.Trim();
        if (key.Length > 0) store.Set(Endpoints.KeyUser(apiBase), key);
        List<string> stale = Endpoints.IsDeepseek(apiBase) ? [Config.KeyringLegacy] : [];
        foreach (var user in key.Length > 0 ? stale : [Endpoints.KeyUser(apiBase), .. stale])
            store.Delete(user);
    }

    /// <summary>Keeps the Anthropic API key Claude Code runs on (her chat and jobs); an empty key removes it.</summary>
    public static void StoreAnthropic(string key, ICredentialStore? store = null)
    {
        store ??= WindowsCredentialStore.Default;
        key = key.Trim();
        if (key.Length > 0) store.Set(Config.KeyringAnthropic, key);
        else store.Delete(Config.KeyringAnthropic);
    }
}
