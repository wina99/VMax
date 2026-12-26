using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VMax.Services;

/// <summary>One input persisted in config.json so the deck is restored on launch.</summary>
public sealed class SavedInput
{
    public string Kind { get; set; } = "";        // Camera|VideoFile|Screen|Image|Browser|Slides|Window|Network|Mobile
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";        // video / image / slides folder / pptx path
    public string Url { get; set; } = "";         // browser / network stream URL
    public string WindowTitle { get; set; } = ""; // window capture: match by title on restore
    public int CameraIndex { get; set; }
    public int MonitorIndex { get; set; }
    public bool Loop { get; set; } = true;
    public int SlideIntervalSeconds { get; set; }
    public string Pin { get; set; } = "";         // mobile camera: 6-digit pairing PIN

    // Per-input effects (chroma key / virtual set / LUT), v0.2.
    public bool ChromaEnabled { get; set; }
    public string KeyColorHex { get; set; } = "#00B140"; // broadcast green
    public double ChromaTolerance { get; set; } = 0.25;
    public double ChromaSoftness { get; set; } = 0.15;
    public int VirtualSetIndex { get; set; } = -1;       // -1 none, 0-11 built-in, 12 custom
    public string CustomBackgroundPath { get; set; } = "";
    public string LutPath { get; set; } = "";
    public string LookName { get; set; } = "None";
    public double LutIntensity { get; set; } = 1.0;
}

/// <summary>A saved lower-third (name/title/subtitle/style) for quick recall.</summary>
public sealed class LowerThirdPreset
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public int Style { get; set; }
}

/// <summary>
/// User settings, auto-saved to %APPDATA%\VMax\config.json.
/// Note: RTMP stream keys are stored in plain text in this file (like most
/// desktop switchers); the README warns users to keep the file private.
/// </summary>
public sealed class AppSettings
{
    // Stream 1
    public string RecordFolder { get; set; } = DefaultRecordFolder();
    public string RtmpUrl { get; set; } = "rtmp://a.rtmp.youtube.com/live2";
    public string RtmpKey { get; set; } = "";
    public int BitrateKbps { get; set; } = 4500;
    public string PlatformPreset { get; set; } = "YouTube";

    // Stream 2 (multi-stream second destination)
    public string Rtmp2Url { get; set; } = "rtmp://live.twitch.tv/app";
    public string Rtmp2Key { get; set; } = "";
    public int Bitrate2Kbps { get; set; } = 4500;
    public string Platform2Preset { get; set; } = "Twitch";

    // Output
    public int OutputHeight { get; set; } = 720;        // 720 or 1080 (16:9)
    public string UdpOutputUrl { get; set; } = "udp://127.0.0.1:1234";
    public string ThemeName { get; set; } = "Obsidian";
    public bool CheckUpdatesOnStartup { get; set; } = true;

    // Graphics
    public string OverlayTitle { get; set; } = "Welcome to the stream";
    public string OverlaySubtitle { get; set; } = "Live with VMax";
    public bool OverlayEnabled { get; set; }
    public int LowerThirdStyle { get; set; }            // 0 Classic,1 Minimal,2 Gradient,3 Amber
    public List<LowerThirdPreset> LowerThirdPresets { get; set; } = new();
    public bool TickerEnabled { get; set; }
    public string TickerText { get; set; } = "Welcome to VMax live production  •  ";
    public int TickerSpeed { get; set; } = 120;         // px per second at 720p
    public bool TitleCardEnabled { get; set; }
    public string TitleCardTitle { get; set; } = "VMax Live";
    public string TitleCardSubtitle { get; set; } = "Starting soon";
    public bool ClockEnabled { get; set; }
    public int TransitionMs { get; set; } = 500;

    // Mixer gains/mutes
    public double MasterGain { get; set; } = 1.0;
    public double MicGain { get; set; } = 1.0;
    public double SystemGain { get; set; } = 0.75;
    public double VideoGain { get; set; } = 1.0;
    public double BgmGain { get; set; } = 0.8;
    public double MobileGain { get; set; } = 1.0;
    public bool MasterMuted { get; set; }
    public bool MicMuted { get; set; }
    public bool SystemMuted { get; set; }
    public bool VideoMuted { get; set; }
    public bool BgmMuted { get; set; }
    public bool MobileMuted { get; set; }

    // Audio DSP (15-band EQ gains in dB + compressor), Mic and Master chains
    public double[] MicEqGains { get; set; } = new double[15];
    public double[] MasterEqGains { get; set; } = new double[15];
    public bool MicEqEnabled { get; set; } = true;
    public bool MasterEqEnabled { get; set; } = true;
    public bool MicCompEnabled { get; set; }
    public double MicCompThresholdDb { get; set; } = -18;
    public double MicCompRatio { get; set; } = 3;
    public double MicCompAttackMs { get; set; } = 10;
    public double MicCompReleaseMs { get; set; } = 150;
    public double MicCompMakeupDb { get; set; }
    public bool MasterCompEnabled { get; set; }
    public double MasterCompThresholdDb { get; set; } = -12;
    public double MasterCompRatio { get; set; } = 2;
    public double MasterCompAttackMs { get; set; } = 10;
    public double MasterCompReleaseMs { get; set; } = 200;
    public double MasterCompMakeupDb { get; set; }

    // Auto-ducking (system/BGM under mic) + BGM player + devices
    public bool DuckingEnabled { get; set; }
    public double DuckAmountDb { get; set; } = 12;
    public string BgmFilePath { get; set; } = "";
    public bool BgmLoop { get; set; } = true;
    public string MicDeviceId { get; set; } = "";       // "" = Windows default
    public string MonitorDeviceId { get; set; } = "";   // "" = Windows default
    public bool MonitorEnabled { get; set; }

    // Remote control + tally
    public bool RemoteEnabled { get; set; }
    public int RemotePort { get; set; } = 8765;
    public string RemotePin { get; set; } = "";
    public bool TallyEnabled { get; set; }
    public int TallyPort { get; set; } = 8766;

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
        RtmpUrl ??= ""; RtmpKey ??= ""; Rtmp2Url ??= ""; Rtmp2Key ??= "";
        PlatformPreset ??= "Custom"; Platform2Preset ??= "Custom";
        OverlayTitle ??= ""; OverlaySubtitle ??= "";
        TickerText ??= ""; TitleCardTitle ??= ""; TitleCardSubtitle ??= "";
        BgmFilePath ??= ""; MicDeviceId ??= ""; MonitorDeviceId ??= "";
        RemotePin ??= ""; ThemeName ??= "Obsidian"; UdpOutputUrl ??= "udp://127.0.0.1:1234";
        BitrateKbps = Math.Clamp(BitrateKbps, 2500, 6000);
        Bitrate2Kbps = Math.Clamp(Bitrate2Kbps, 2500, 6000);
        TransitionMs = Math.Clamp(TransitionMs, 200, 1500);
        OutputHeight = OutputHeight >= 1080 ? 1080 : 720;
        LowerThirdStyle = Math.Clamp(LowerThirdStyle, 0, 3);
        TickerSpeed = Math.Clamp(TickerSpeed, 20, 600);
        RemotePort = Math.Clamp(RemotePort, 1024, 65535);
        TallyPort = Math.Clamp(TallyPort, 1024, 65535);
        DuckAmountDb = Math.Clamp(DuckAmountDb, 0, 30);
        MasterGain = Math.Clamp(MasterGain, 0, 1.5);
        MicGain = Math.Clamp(MicGain, 0, 1.5);
        SystemGain = Math.Clamp(SystemGain, 0, 1.5);
        VideoGain = Math.Clamp(VideoGain, 0, 1.5);
        BgmGain = Math.Clamp(BgmGain, 0, 1.5);
        MobileGain = Math.Clamp(MobileGain, 0, 1.5);
        MicEqGains = FixEq(MicEqGains);
        MasterEqGains = FixEq(MasterEqGains);
        Inputs ??= new List<SavedInput>();
        LowerThirdPresets ??= new List<LowerThirdPreset>();
    }

    private static double[] FixEq(double[]? gains)
    {
        var result = new double[15];
        if (gains != null)
            for (int i = 0; i < Math.Min(15, gains.Length); i++)
                result[i] = Math.Clamp(gains[i], -15, 15);
        return result;
    }
}
