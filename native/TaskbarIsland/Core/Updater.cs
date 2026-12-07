using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TaskbarIsland.Core;

public sealed record UpdateInfo(Version Version, string ZipUrl, string ShaUrl)
{
    public string Text => $"{Version.Major}.{Version.Minor}.{Math.Max(0, Version.Build)}";
}

/// <summary>
/// In-app updates: asks GitHub (only this repository's latest release) whether a newer version exists, shortly
/// after start and then every 6 hours. Nothing is installed until the user clicks "Update": then the release zip
/// is downloaded over HTTPS, checked against the SHA-256 published with the release, and the new exe is started,
/// which updates the installed copy through <see cref="Installer"/> (close old, copy, start new).
/// </summary>
public sealed class Updater
{
    public const string Repo = "dpadoveis/taskbar-island";
    const string Asset = "TaskbarIsland-win-x64.zip";
    static readonly string DownloadPrefix = $"https://github.com/{Repo}/releases/download/";

    // test hook: point at a fake "latest release" JSON (then any download URL is accepted)
    static readonly string? TestApi = Environment.GetEnvironmentVariable("TI_UPDATE_API");
    static string Api => TestApi ?? $"https://api.github.com/repos/{Repo}/releases/latest";

    static readonly HttpClient http = CreateClient();
    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("TaskbarIsland-updater"); // GitHub's API requires one
        return c;
    }

    public event Action? Changed;            // background thread
    public UpdateInfo? Available { get; private set; }
    public bool Busy { get; private set; }

    public static Version Current
    {
        get
        {
            var v = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public void Start(CancellationToken ct)
    {
        Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(TestApi != null ? 3 : 30), ct); } catch { return; }
            while (!ct.IsCancellationRequested)
            {
                await Check();
                try { await Task.Delay(TimeSpan.FromHours(6), ct); } catch { return; }
            }
        });
    }

    /// <summary>One look at the latest release; quietly does nothing when offline.</summary>
    public async Task Check()
    {
        try
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync(Api));
            var root = doc.RootElement;
            if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return;
            if (root.TryGetProperty("prerelease", out var pr) && pr.GetBoolean()) return;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v)) return;
            v = new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            string? zip = null, sha = null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString();
                var url = a.GetProperty("browser_download_url").GetString();
                if (url == null || (TestApi == null && !url.StartsWith(DownloadPrefix, StringComparison.Ordinal))) continue;
                if (name == Asset) zip = url;
                if (name == Asset + ".sha256") sha = url;
            }
            // only releases that publish a checksum are offered (older ones can't be verified)
            var found = v > Current && zip != null && sha != null ? new UpdateInfo(v, zip, sha) : null;
            if (found?.Version != Available?.Version) { Available = found; Changed?.Invoke(); }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { }
    }

    /// <summary>Downloads, verifies and starts the new version (which then replaces this one). False on failure.</summary>
    public async Task<bool> Apply()
    {
        var u = Available;
        if (u == null || Busy) return false;
        Busy = true; Changed?.Invoke();
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "TaskbarIsland-update");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);

            var shaText = await http.GetStringAsync(u.ShaUrl);
            var expected = Regex.Match(shaText, "[0-9a-fA-F]{64}").Value.ToLowerInvariant();
            if (expected.Length != 64) throw new InvalidDataException("checksum missing");

            var zipPath = Path.Combine(dir, Asset);
            using (var resp = await http.GetAsync(u.ZipUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                await using var file = File.Create(zipPath);
                await resp.Content.CopyToAsync(file);
            }
            string actual;
            await using (var f = File.OpenRead(zipPath)) actual = Convert.ToHexString(await SHA256.HashDataAsync(f)).ToLowerInvariant();
            if (actual != expected) throw new InvalidDataException("checksum mismatch");

            var exe = Path.Combine(dir, "TaskbarIsland.exe");
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entry = zip.GetEntry("TaskbarIsland.exe") ?? throw new InvalidDataException("exe missing");
                entry.ExtractToFile(exe, overwrite: true); // fixed name in our own folder: nothing else is unpacked
            }
            var fv = FileVersionInfo.GetVersionInfo(exe).FileVersion;
            if (!Version.TryParse(fv, out var got) || new Version(got.Major, got.Minor, Math.Max(0, got.Build)) < u.Version)
                throw new InvalidDataException("unexpected version " + fv);

            // the new exe closes this one, copies itself over the installed copy and starts it (Installer.Run)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = dir });
            return true;
        }
        catch (Exception e)
        {
            App.Log(e);
            return false;
        }
        finally
        {
            Busy = false; Changed?.Invoke();
        }
    }
}
