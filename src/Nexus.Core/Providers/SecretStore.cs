using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Nexus.Core.Providers;

public interface ISecretStore
{
    string? Get(string provider, string name);
    void Set(string provider, string name, string value);
    void Delete(string provider, string name);
}

public static class SecretStores
{
    // ponytail: only Windows has a store. Elsewhere keys are read from NEXUS's own environment;
    // add libsecret / macOS Keychain when NEXUS ships there.
    public static ISecretStore Default() => OperatingSystem.IsWindows() ? new WindowsCredentialStore() : new EnvironmentStore();

    private sealed class EnvironmentStore : ISecretStore
    {
        public string? Get(string provider, string name) => Environment.GetEnvironmentVariable(name);
        public void Set(string provider, string name, string value) =>
            throw new PlatformNotSupportedException($"Set the environment variable {name} before starting NEXUS. Saving keys is only supported on Windows.");
        public void Delete(string provider, string name) { }
    }
}

// Generic credentials in Windows Credential Manager, named "NEXUS/<provider>/<variable>".
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore(string prefix = "NEXUS") : ISecretStore
{
    private string Target(string provider, string name) => $"{prefix}/{provider}/{name}";

    public string? Get(string provider, string name)
    {
        if (!CredReadW(Target(provider, name), Generic, 0, out var ptr)) return null;
        try
        {
            var c = Marshal.PtrToStructure<Credential>(ptr);
            return c.BlobSize == 0 ? "" : Marshal.PtrToStringUni(c.Blob, (int)c.BlobSize / 2);
        }
        finally { CredFree(ptr); }
    }

    public void Set(string provider, string name, string value)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        if (bytes.Length > 2560) throw new ArgumentException("This key is too long for Windows Credential Manager.");
        var blob = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var c = new Credential
            {
                Type = Generic, TargetName = Target(provider, name), UserName = name,
                Blob = blob, BlobSize = (uint)bytes.Length, Persist = 2, // this computer, this user
            };
            if (!CredWriteW(ref c, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.FreeHGlobal(blob); }
    }

    public void Delete(string provider, string name) => CredDeleteW(Target(provider, name), Generic, 0);

    private const uint Generic = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);
    [DllImport("advapi32")] private static extern void CredFree(IntPtr buffer);
}
