using System;
using System.IO;
using System.Text.Json;

namespace RocksmithToTabGUI;

public class AppSettings
{
    private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
    {
        WriteIndented = true
    };

    public string OutputFolder { get; set; } = string.Empty;
    public string FileNameTemplate { get; set; } = "{artist} - {title}";
    public int OutputFormat { get; set; } = 0; // 0 = gp+a (GP8 + Embedded Audio)
    public bool Incremental { get; set; } = false;
    public bool SmoothTempo { get; set; } = true;
    public bool PreserveRests { get; set; } = true;
    public bool AnchorFingering { get; set; } = true;
    public bool SplitArrangements { get; set; } = false;
    public bool IncludeLead { get; set; } = true;
    public bool IncludeRhythm { get; set; } = true;
    public bool IncludeBass { get; set; } = true;

    public static string SettingsPath
    {
        get
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(baseDir))
                baseDir = AppContext.BaseDirectory;
            return Path.Combine(baseDir, "RocksmithToTab", "settings.json");
        }
    }

    public static AppSettings Load()
    {
        try
        {
            string path = SettingsPath;
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded != null)
                    return loaded;
            }
        }
        catch
        {
            // Fall back to defaults if settings file is unreadable or corrupt
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            string path = SettingsPath;
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch
        {
            // Ignore persistence errors on read-only paths
        }
    }
}
