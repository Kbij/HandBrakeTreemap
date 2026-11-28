using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HandBrakeTreemap.Models;

namespace HandBrakeTreemap.Services;

/// <summary>Result of updating one external tool.</summary>
public sealed record ToolUpdateResult(string Tool, bool Ok, bool Updated, string? Version, string? Path, string? Error);

/// <summary>
/// Downloads the latest HandBrakeCLI and ffmpeg (Windows x64) from their official GitHub releases into
/// %LOCALAPPDATA%\HandBrakeTreemap\tools, so the app always works with current versions.
/// - HandBrakeCLI: github.com/HandBrake/HandBrake, asset "HandBrakeCLI-x.y.z-win-x86_64.zip"
/// - ffmpeg:       github.com/GyanD/codexffmpeg (gyan.dev builds), asset "ffmpeg-x.y-essentials_build.zip"
/// A download is skipped when the installed version is already the latest one. The new exe is
/// written next to the old one and only swapped in after a complete, successful extract.
/// </summary>
public static class ToolUpdater
{
    public static string ToolsDir =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                               "HandBrakeTreemap", "tools");

    public static string HandBrakeCliPath => System.IO.Path.Combine(ToolsDir, "HandBrakeCLI.exe");
    public static string FfmpegPath => System.IO.Path.Combine(ToolsDir, "ffmpeg.exe");

    private sealed record ToolSpec(string Name, string Repo, Regex Asset, string ExeInZip, string Target);

    private static readonly ToolSpec HandBrake = new(
        "HandBrakeCLI", "HandBrake/HandBrake",
        new Regex(@"^HandBrakeCLI-[\d.]+-win-x86_64\.zip$", RegexOptions.IgnoreCase),
        "HandBrakeCLI.exe", HandBrakeCliPath);

    private static readonly ToolSpec Ffmpeg = new(
        "ffmpeg", "GyanD/codexffmpeg",
        new Regex(@"^ffmpeg-[\d.]+-essentials_build\.zip$", RegexOptions.IgnoreCase),
        "ffmpeg.exe", FfmpegPath);

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HandBrakeTreemap", "1.0"));
        return http;
    }

    /// <summary>Update both tools. onProgress gets (description, percent 0–100).</summary>
    public static async Task<List<ToolUpdateResult>> UpdateAllAsync(Action<string, double>? onProgress, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            return new List<ToolUpdateResult>
            {
                new("tools", false, false, null, null, "automatisch downloaden kan alleen op Windows (x64)")
            };

        Directory.CreateDirectory(ToolsDir);
        using var http = CreateClient();
        var results = new List<ToolUpdateResult>();
        foreach (var spec in new[] { HandBrake, Ffmpeg })
        {
            token.ThrowIfCancellationRequested();
            results.Add(await UpdateOneAsync(http, spec, onProgress, token));
        }
        return results;
    }

    private static string VersionFile(ToolSpec spec) => System.IO.Path.Combine(ToolsDir, spec.Name + ".version");

    public static string? InstalledVersion(string tool)
    {
        try
        {
            var f = System.IO.Path.Combine(ToolsDir, tool + ".version");
            return File.Exists(f) ? File.ReadAllText(f).Trim() : null;
        }
        catch { return null; }
    }

    private static async Task<ToolUpdateResult> UpdateOneAsync(HttpClient http, ToolSpec spec,
        Action<string, double>? onProgress, CancellationToken token)
    {
        string? tmpZip = null, tmpExe = null;
        try
        {
            onProgress?.Invoke($"{spec.Name}: laatste versie opzoeken…", 0);
            var url = $"https://api.github.com/repos/{spec.Repo}/releases/latest";
            using var resp = await http.GetAsync(url, token);
            if (!resp.IsSuccessStatusCode)
                return new(spec.Name, false, false, null, null, $"GitHub antwoordde {(int)resp.StatusCode} ({url})");

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "?";
            string? assetName = null, assetUrl = null;
            long assetSize = 0;
            foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var n = a.GetProperty("name").GetString() ?? "";
                if (!spec.Asset.IsMatch(n)) continue;
                assetName = n;
                assetUrl = a.GetProperty("browser_download_url").GetString();
                assetSize = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                break;
            }
            if (assetUrl == null)
                return new(spec.Name, false, false, tag, null, $"geen Windows-download gevonden in release {tag}");

            var installed = InstalledVersion(spec.Name);
            if (installed == tag && File.Exists(spec.Target))
            {
                Log.Info($"{spec.Name} is al de laatste versie ({tag}): {spec.Target}");
                return new(spec.Name, true, false, tag, spec.Target, null);
            }

            Log.Info($"{spec.Name} downloaden: {tag} ({assetName}, {Format.Bytes(assetSize)}) van {assetUrl}");
            tmpZip = System.IO.Path.Combine(ToolsDir, assetName + ".download");
            using (var dl = await http.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead, token))
            {
                dl.EnsureSuccessStatusCode();
                long total = dl.Content.Headers.ContentLength ?? assetSize;
                await using var src = await dl.Content.ReadAsStreamAsync(token);
                await using var dst = File.Create(tmpZip);
                var buf = new byte[1 << 16];
                long done = 0;
                int read, lastPct = -1;
                while ((read = await src.ReadAsync(buf, token)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), token);
                    done += read;
                    if (total > 0)
                    {
                        int pct = (int)(done * 100 / total);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            onProgress?.Invoke($"{spec.Name} {tag} downloaden: {Format.Bytes(done)} / {Format.Bytes(total)}", pct);
                        }
                    }
                }
            }

            onProgress?.Invoke($"{spec.Name}: uitpakken…", 100);
            tmpExe = spec.Target + ".new";
            using (var zip = ZipFile.OpenRead(tmpZip))
            {
                var entry = zip.Entries.FirstOrDefault(e =>
                    e.Name.Equals(spec.ExeInZip, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                    return new(spec.Name, false, false, tag, null, $"{spec.ExeInZip} niet gevonden in {assetName}");
                entry.ExtractToFile(tmpExe, overwrite: true);
            }

            // Keep the previous version as "<name>.previous.exe" (+ its version): a new release may need a
            // newer GPU driver (NVENC), then you can pick the old one again with "Zoeken…".
            if (File.Exists(spec.Target))
            {
                var prev = System.IO.Path.Combine(ToolsDir, spec.Name + ".previous.exe");
                File.Copy(spec.Target, prev, overwrite: true);
                if (installed != null) File.WriteAllText(System.IO.Path.Combine(ToolsDir, spec.Name + ".previous.version"), installed);
                Log.Info($"  Vorige versie bewaard: {prev}" + (installed != null ? $" ({installed})" : ""));
            }

            // Swap in the new exe (fails cleanly when the old one is still running).
            File.Move(tmpExe, spec.Target, overwrite: true);
            tmpExe = null;
            File.WriteAllText(VersionFile(spec), tag);
            Log.Info($"{spec.Name} bijgewerkt naar {tag}: {spec.Target}");
            return new(spec.Name, true, true, tag, spec.Target, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"{spec.Name} bijwerken mislukt", ex);
            return new(spec.Name, false, false, null, null, ex.Message);
        }
        finally
        {
            TryDelete(tmpZip);
            TryDelete(tmpExe);
        }
    }

    private static void TryDelete(string? path)
    {
        try { if (path != null && File.Exists(path)) File.Delete(path); } catch { }
    }
}
