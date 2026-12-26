using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VMax.Services;

/// <summary>One input persisted in config.json so the deck is restored on launch.</summary>
public sealed class SavedInput
{
    public string Kind { get; set; } = "";        // Camera | VideoFile | Screen | Image
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";        // video / image file path
    public int CameraIndex { get; set; }
    public int MonitorIndex { get; set; }
    public bool Loop { get; set; } = true;
}

/// <summary>
/// User settings, auto-saved to %APPDATA%\VMax\config.json.
/// Note: the RTMP stream key is stored in plain text in this file (like most
/// desktop switchers); the README warns users to keep the file private.
/// </summary>
public sealed class AppSettings
{
    public string RecordFolder { get; set; } = DefaultRecordFolder();
    public string RtmpUrl { get; set; } = "rtmp://a.rtmp.youtube.com/live2";
    public string RtmpKey { get; set; } = "";
    public int BitrateKbps { get; set; } = 4500;

    public string OverlayTitle { get; set; } = "Welcome to the stream";
    public string OverlaySubtitle { get; set; } = "Live with VMax";
    public bool OverlayEnabled { get; set; }
    public int TransitionMs { get; set; } = 500;

    public double MasterGain { get; set; } = 1.0;
    public double MicGain { get; set; } = 1.0;
    public double SystemGain { get; set; } = 0.75;
    public double VideoGain { get; set; } = 1.0;
    public bool MasterMuted { get; set; }
    public bool MicMuted { get; set; }
    public bool SystemMuted { get; set; }
    public bool VideoMuted { get; set; }

    public List<SavedInput> Inputs { get; set; } = new();
    public int PgmIndex { get; set; }
    public int PvwIndex { get; set; } = 1;

    [JsonIgnore]
    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VMax");

    [JsonIgnore]
    public static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    private static string DefaultRecordFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(videos, "VMax");
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    loaded.Sanitize();
                    return loaded;
                }
            }
        }
        catch
        {
            // Corrupt config: fall back to defaults rather than failing to start.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Sanitize();
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            // Write-then-replace so a crash mid-save cannot corrupt the config.
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch
        {
            // Settings persistence must never crash the switcher.
        }
    }

    private void Sanitize()
    {
        if (string.IsNullOrWhiteSpace(RecordFolder)) RecordFolder = DefaultRecordFolder();
        RtmpUrl ??= "";
        RtmpKey ??= "";
        OverlayTitle ??= "";
        OverlaySubtitle ??= "";
        BitrateKbps = Math.Clamp(BitrateKbps, 2500, 6000);
        TransitionMs = Math.Clamp(TransitionMs, 200, 1500);
        MasterGain = Math.Clamp(MasterGain, 0, 1.5);
        MicGain = Math.Clamp(MicGain, 0, 1.5);
        SystemGain = Math.Clamp(SystemGain, 0, 1.5);
        VideoGain = Math.Clamp(VideoGain, 0, 1.5);
        Inputs ??= new List<SavedInput>();
    }
}
