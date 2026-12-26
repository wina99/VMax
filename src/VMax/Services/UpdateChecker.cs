using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace VMax.Services;

/// <summary>Result of a GitHub Releases update check.</summary>
public sealed record UpdateInfo(
    Version LatestVersion,
    string TagName,
    string ReleaseUrl,
    string? InstallerUrl,
    string? InstallerName);

/// <summary>
/// Auto-updater: checks the latest GitHub Release of wina99/VMax, and on
/// user confirmation downloads the VMax-Setup-x64.exe asset and launches it.
/// </summary>
public static class UpdateChecker
{
    private const string LatestReleaseApi =
        "https://api.github.com/repos/wina99/VMax/releases/latest";

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 2, 0);

    public static async Task<UpdateInfo?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var http = CreateClient();
        using var response = await http.GetAsync(LatestReleaseApi, cancellationToken);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
        var releaseUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : "";
        var versionText = tag.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var latest))
            return null;

        string? installerUrl = null;
        string? installerName = null;
        if (root.TryGetProperty("assets", out var assets) &&
            assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameEl)
                    ? nameEl.GetString() ?? "" : "";
                if (name.Equals("VMax-Setup-x64.exe", StringComparison.OrdinalIgnoreCase) &&
                    asset.TryGetProperty("browser_download_url", out var dlEl))
                {
                    installerName = name;
                    installerUrl = dlEl.GetString();
                    break;
                }
            }
        }
        return new UpdateInfo(latest, tag, releaseUrl, installerUrl, installerName);
    }

    public static bool IsNewer(UpdateInfo info) =>
        Normalize(info.LatestVersion) > Normalize(CurrentVersion);

    private static Version Normalize(Version v) =>
        new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Download the installer to %TEMP% and launch it. Returns the file path.</summary>
    public static async Task<string> DownloadAndLaunchInstallerAsync(
        UpdateInfo info, IProgress<int>? progressPercent = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(info.InstallerUrl))
            throw new InvalidOperationException("This release has no installer asset to download.");
        var dest = Path.Combine(Path.GetTempPath(),
            info.InstallerName ?? "VMax-Setup-x64.exe");
        using var http = CreateClient();
        using var response = await http.GetAsync(
            info.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? -1;
        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var file = File.Create(dest))
        {
            var buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                copied += read;
                if (total > 0)
                    progressPercent?.Report((int)(copied * 100 / total));
            }
        }
        Process.Start(new ProcessStartInfo
        {
            FileName = dest,
            UseShellExecute = true,
        });
        return dest;
    }

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VMax-Updater");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }
}
