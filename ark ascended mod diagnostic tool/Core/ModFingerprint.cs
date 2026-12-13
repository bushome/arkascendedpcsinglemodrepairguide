using System.IO;
using System.Globalization;
using System.Text;
using System.Security.Cryptography;

namespace AsaModDoctor.Core;

public enum FingerprintState { Match, Mismatch, Unavailable, ChangedDuringScan }
public sealed record FingerprintResult(FingerprintState State, string Detail)
{
    public bool Match => State == FingerprintState.Match;
    public FingerprintResult(bool match, string detail)
        : this(match ? FingerprintState.Match : FingerprintState.Mismatch, detail) { }
}

/// <summary>
/// CurseForge module fingerprints, as stored in installedFile.modules[].fingerprint.
///
///   file fingerprint   = MurmurHash2 (32-bit, seed 1) over the file's bytes with every
///                        9/10/13/32 byte (tab, LF, CR, space) removed
///   module fingerprint = MurmurHash2 (seed 1) over the ASCII string made by sorting the file
///                        fingerprints of every file in the module folder (recursive) ascending
///                        and concatenating their decimal values with no separator
///
/// Reverse-engineered and verified 55/55 against a real library (see the project notes).
/// </summary>
public static class ModFingerprint
{
    private const uint M = 0x5bd1e995;
    private const int BufferSize = 1 << 20;

    private static bool IsWhitespace(byte b) => b is 9 or 10 or 13 or 32;

    /// <summary>Plain MurmurHash2 over a buffer.</summary>
    public static uint Hash(ReadOnlySpan<byte> data, uint seed = 1)
    {
        var h = seed ^ (uint)data.Length;
        var i = 0;
        while (data.Length - i >= 4)
        {
            var k = (uint)(data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24);
            k *= M; k ^= k >> 24; k *= M;
            h *= M; h ^= k;
            i += 4;
        }
        switch (data.Length - i)
        {
            case 3: h ^= (uint)data[i + 2] << 16; goto case 2;
            case 2: h ^= (uint)data[i + 1] << 8; goto case 1;
            case 1: h ^= data[i]; h *= M; break;
        }
        h ^= h >> 13; h *= M; h ^= h >> 15;
        return h;
    }

    /// <summary>
    /// CurseForge file fingerprint, streamed (mods run to several GB). Two passes: the hash needs
    /// the whitespace-stripped length up front. Reports bytes read (2x the file size in total).
    /// </summary>
    public static uint FileFingerprint(string path, IProgress<long>? progress, CancellationToken ct)
    {
        var buf = new byte[BufferSize];
        long normalizedLength = 0;
        int read;

        using var fs = Open(path);
        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++)
                if (!IsWhitespace(buf[i])) normalizedLength++;
            progress?.Report(read);
        }

        var h = 1u ^ (uint)normalizedLength;
        uint k = 0;
        var count = 0;
        fs.Position = 0;
        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++)
            {
                var b = buf[i];
                if (IsWhitespace(b)) continue;
                k |= (uint)b << (8 * count);
                if (++count == 4)
                {
                    k *= M; k ^= k >> 24; k *= M;
                    h *= M; h ^= k;
                    k = 0;
                    count = 0;
                }
            }
            progress?.Report(read);
        }

        if (count > 0) { h ^= k; h *= M; }
        h ^= h >> 13; h *= M; h ^= h >> 15;
        return h;
    }

    public static uint ModuleFingerprint(IEnumerable<string> files, IProgress<long>? progress, CancellationToken ct)
    {
        var fps = files.Select(f => FileFingerprint(f, progress, ct)).ToList();
        return CombineFingerprints(fps);
    }

    public static uint CombineFingerprints(IEnumerable<uint> fingerprints)
    {
        var joined = string.Concat(fingerprints.Order().Select(x => x.ToString(CultureInfo.InvariantCulture)));
        return Hash(Encoding.ASCII.GetBytes(joined));
    }

    /// <summary>Checks every module of an installed mod against the fingerprints in the library.</summary>
    public static FingerprintResult VerifyEntry(GameInstall install, ModEntry e, IProgress<long>? progress, CancellationToken ct)
    {
        if (install.IsRemote) return new FingerprintResult(FingerprintState.Unavailable, "Use asynchronous remote file verification for this source.");
        try { return VerifyEntryCore(install, e, progress, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new FingerprintResult(FingerprintState.Unavailable, $"File check unavailable: {ex.Message}");
        }
    }

    private static FingerprintResult VerifyEntryCore(GameInstall install, ModEntry e, IProgress<long>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(e.PathOnDisk))
            return new FingerprintResult(FingerprintState.Unavailable, "No install folder is recorded.");
        if (e.InstalledFileId == 0 || e.InstalledFileModId != e.ProjectId)
            return new FingerprintResult(FingerprintState.Unavailable, "The installed-file record is incomplete.");

        var modules = e.Modules;
        if (modules.Count == 0)
            return new FingerprintResult(FingerprintState.Unavailable, "The library records no module fingerprints to check against.");

        var root = install.ResolveModPath(e.PathOnDisk);
        if (!DiskUtil.IsInside(root, install.GameModsDir))
            return new FingerprintResult(FingerprintState.Unavailable, "Recorded folder is outside the mod directory.");
        DiskUtil.EnsureNoReparsePoints(root, install.GameModsDir);
        string? LibraryHash() => File.Exists(install.LibraryJsonPath)
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(install.LibraryJsonPath))) : null;
        var libraryBefore = LibraryHash();
        var before = ObserveFiles(root);
        FingerprintResult result = new(true, "Files match the installed version.");
        foreach (var m in modules)
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.Combine(root, m.Name);
            if (!DiskUtil.IsInside(dir, root))
                return new FingerprintResult(FingerprintState.Unavailable, "A module path is outside the mod folder.");
            if (!Directory.Exists(dir))
                return new FingerprintResult(FingerprintState.Unavailable, $"Module folder \"{m.Name}\" is missing or inaccessible.");

            var files = DiskUtil.SafeFiles(dir).ToList();
            var got = ModuleFingerprint(files, progress, ct);
            if (got != m.Fingerprint)
            {
                result = new FingerprintResult(false,
                    $"Files don't match the installed version (module {m.Name}: expected {m.Fingerprint}, got {got}).");
                break;
            }
        }
        if (libraryBefore != LibraryHash() || !before.SequenceEqual(ObserveFiles(root)))
            return new FingerprintResult(FingerprintState.ChangedDuringScan,
                "The library or mod files changed during the check. Refresh and check again.");
        return result;
    }

    private static List<(string Path, long Size, DateTime Modified)> ObserveFiles(string root) =>
        DiskUtil.SafeFiles(root).OrderBy(p => p, StringComparer.Ordinal).Select(p =>
        {
            var file = new FileInfo(p);
            return (p, file.Length, file.LastWriteTimeUtc);
        }).ToList();

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
}
