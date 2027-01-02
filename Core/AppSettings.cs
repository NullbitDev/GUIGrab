// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Text.Json;

namespace UiGifExtractor.Core;

public sealed class AppSettings
{
    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "UiGifExtractor");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    public static string CrashLogPath => Path.Combine(SettingsDir, "crash.log");

    public static string DefaultUiRefsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini",
        "ui-refs");

    public DestinationMode DestinationMode { get; set; } = DestinationMode.UiRefs;
    public string CustomDestinationFolder { get; set; } = DefaultUiRefsFolder;
    public string LastSourceFolder { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public ExtractionPreset Preset { get; set; } = ExtractionPreset.Balanced;
    public List<ExtractionPreset> RecentPresets { get; set; } = new() { ExtractionPreset.Balanced };
    public bool ShowIgnoreMasks { get; set; } = true;
    public double VideoSampleFps { get; set; } = 4.0;
    public OutputImageFormat OutputFormat { get; set; } = OutputImageFormat.Png;
    public bool CreateSubfolder { get; set; } = false;
    public bool IncludeTimestamp { get; set; } = false;
    public bool WriteSummaryJson { get; set; } = false;
    public List<string> RecentDestinations { get; set; } = new();

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    loaded.VideoSampleFps = Math.Clamp(loaded.VideoSampleFps, 1.0, 30.0);
                    loaded.RecentPresets ??= new List<ExtractionPreset> { loaded.Preset };
                    loaded.RecentDestinations ??= new List<string>();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt settings file
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsDir);
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsPath, json);
        }
        catch
        {
            // Non-fatal if settings can't be persisted
        }
    }

    public void RememberPreset(ExtractionPreset preset)
    {
        Preset = preset;
        RecentPresets.Remove(preset);
        RecentPresets.Insert(0, preset);
        if (RecentPresets.Count > 4)
            RecentPresets.RemoveRange(4, RecentPresets.Count - 4);
    }

    public void RememberDestination(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        RecentDestinations.RemoveAll(d => string.Equals(d, folder, StringComparison.OrdinalIgnoreCase));
        RecentDestinations.Insert(0, folder);
        if (RecentDestinations.Count > 6)
            RecentDestinations.RemoveRange(6, RecentDestinations.Count - 6);
    }
}
