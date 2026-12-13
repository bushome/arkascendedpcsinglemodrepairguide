using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AsaModDoctor.Core;

internal interface ICurseForgeKeyStore
{
    string? Read();
    void Save(string key);
    void Delete();
}

/// <summary>Local, per-user Windows Credential Manager storage; no key in profiles or hosted service.</summary>
internal sealed class WindowsApiKeyStore : ICurseForgeKeyStore
{
    private const uint Generic = 1;
    private const uint PersistOnThisComputer = 2;
    private const int NotFound = 1168;
    private const int MaximumBlobBytes = 5 * 512;
    private readonly string target;

    internal WindowsApiKeyStore(string target = "AsaModDoctor/CurseForge/CoreApiKey")
    {
        if (!target.StartsWith("AsaModDoctor/", StringComparison.Ordinal) || target.Length > 300 || target.Any(char.IsControl))
            throw new ArgumentException("Invalid application credential target.");
        this.target = target;
    }

    public string? Read()
    {
        if (!CredRead(target, Generic, 0, out var pointer))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            throw new IOException("The saved API key could not be read from Windows Credential Manager.");
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.Type != Generic || credential.CredentialBlob == IntPtr.Zero ||
                credential.CredentialBlobSize is 0 or > MaximumBlobBytes || credential.CredentialBlobSize % 2 != 0)
                throw new IOException("The saved API credential is invalid. Forget it and save the key again.");
            return Marshal.PtrToStringUni(credential.CredentialBlob, checked((int)credential.CredentialBlobSize / 2));
        }
        finally { CredFree(pointer); }
    }

    public void Save(string key)
    {
        var size = Encoding.Unicode.GetByteCount(key);
        if (size is <= 0 or > MaximumBlobBytes) throw new IOException("This key is too long for local Windows credential storage. Session use is still available.");
        var secret = Marshal.StringToCoTaskMemUni(key);
        try
        {
            var credential = new Credential
            {
                Type = Generic, TargetName = target, UserName = "CurseForge Core API",
                Comment = "ASA Mod Doctor — saved by user choice", Persist = PersistOnThisComputer,
                CredentialBlobSize = (uint)size, CredentialBlob = secret,
            };
            if (!CredWrite(ref credential, 0))
                throw new IOException("The API key could not be saved locally. The current key remains available for this session.");
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(secret); }
    }

    public void Delete()
    {
        if (!CredDelete(target, Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw new IOException("The saved API key could not be removed from Windows Credential Manager.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }
    [DllImport("Advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("Advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}
