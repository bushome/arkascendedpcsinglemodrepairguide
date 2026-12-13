using System.IO;
using System.Text.RegularExpressions;

namespace AsaModDoctor.Core;

/// <summary>
/// Read-only view of the game's 5.8 Cosmetics settings, stored in GameUserSettings.ini under
/// [/Script/ShooterGame.ShooterGameUserSettings]:
///   CustomCosmeticSettings=((1408347, (CachedDisplayName="Tribal",bSuppressed=True,LastSeenTimestamp=…)),(…))
///   bCustomCosmeticsDefaultSupressed=False   (the game's spelling)
///   DisableCosmeticsDynamicDownloading=False
/// The game only writes this file when it saves settings or exits. The tool never writes it.
/// </summary>
public sealed class CosmeticSettings
{
    public string? IniPath { get; private init; }
    public HashSet<long> Suppressed { get; } = [];
    public bool SuppressByDefault { get; private init; }
    public bool DynamicDownloadingDisabled { get; private init; }
    public bool Found => IniPath is not null;

    private static readonly Regex EntryStart = new(@"\((\d+),\s*\(", RegexOptions.Compiled);

    public static CosmeticSettings Load(GameInstall install)
    {
        if (install.IsServer) return new CosmeticSettings();
        foreach (var path in install.GameUserSettingsCandidates())
        {
            try
            {
                if (!File.Exists(path)) continue;
                var text = File.ReadAllText(path);
                var settings = new CosmeticSettings
                {
                    IniPath = path,
                    SuppressByDefault = Flag(text, "bCustomCosmeticsDefaultSupressed"),
                    DynamicDownloadingDisabled = Flag(text, "DisableCosmeticsDynamicDownloading"),
                };

                var line = Regex.Match(text, @"^CustomCosmeticSettings=([^\r\n]*)", RegexOptions.Multiline);
                if (line.Success)
                {
                    // Split at each "(<projectId>, (" so names containing brackets don't confuse us.
                    var value = line.Groups[1].Value;
                    var starts = EntryStart.Matches(value);
                    for (var i = 0; i < starts.Count; i++)
                    {
                        var from = starts[i].Index;
                        var to = i + 1 < starts.Count ? starts[i + 1].Index : value.Length;
                        var segment = value[from..to];
                        if (segment.Contains("bSuppressed=True", StringComparison.OrdinalIgnoreCase) &&
                            long.TryParse(starts[i].Groups[1].Value, out var projectId))
                            settings.Suppressed.Add(projectId);
                    }
                }
                return settings;
            }
            catch
            {
                // Unreadable ini: behave as if not found.
            }
        }
        return new CosmeticSettings();
    }

    private static bool Flag(string text, string key)
    {
        var m = Regex.Match(text, "^" + Regex.Escape(key) + @"=(\w+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return m.Success && m.Groups[1].Value.Equals("True", StringComparison.OrdinalIgnoreCase);
    }
}
