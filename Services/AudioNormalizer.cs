using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HandBrakeTreemap.Services;

public sealed class NormalizeResult
{
    public bool Success { get; init; }
    public bool Skipped { get; init; }      // e.g. no audio track
    public bool Cancelled { get; init; }
    public long MkvBytes { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Optional step after HandBrake: normalise the loudness of every audio track of the new .mkv with
/// ffmpeg's EBU R128 "loudnorm" filter, independent of the source format. Video, subtitles and
/// chapters are copied untouched; only the audio is re-encoded (AAC). Writes to a temp file and
/// only replaces the .mkv when ffmpeg succeeded, so a failure leaves the HandBrake result intact.
/// </summary>
public static class AudioNormalizer
{
    /// <summary>Target loudness (LUFS), loudness range and true peak — common streaming values.</summary>
    public const string Filter = "loudnorm=I=-16:LRA=11:TP=-1.5,aresample=48000";
    public const string Description = "ffmpeg loudnorm (EBU R128, −16 LUFS)";

    private static string ExeName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    /// <summary>ffmpeg next to the app, on PATH, or where winget / the usual zips put it.</summary>
    public static string? LocateFfmpeg()
    {
        // Downloaded with "Tools bijwerken" (latest version) first, then next to the app.
        var candidates = new List<string> { ToolUpdater.FfmpegPath, Path.Combine(AppContext.BaseDirectory, ExeName) };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try { candidates.Add(Path.Combine(dir.Trim(), ExeName)); } catch { }
        }
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            candidates.Add(Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
            candidates.Add(Path.Combine(pf, "ffmpeg", "bin", "ffmpeg.exe"));
            candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
            try
            {
                var pkgs = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(pkgs))
                    foreach (var d in Directory.EnumerateDirectories(pkgs, "*FFmpeg*"))
                        candidates.AddRange(Directory.EnumerateFiles(d, "ffmpeg.exe", SearchOption.AllDirectories));
            }
            catch { }
        }
        else
        {
            candidates.Add("/usr/bin/ffmpeg");
            candidates.Add("/usr/local/bin/ffmpeg");
            candidates.Add("/opt/homebrew/bin/ffmpeg");
        }
        // The ffmpeg bundled with ImageMagick is old (4.x) and fails on mono/odd channel layouts:
        // only use it when nothing better is installed.
        return candidates.Where(File.Exists)
                         .OrderBy(p => p.Contains("ImageMagick", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                         .FirstOrDefault();
    }

    /// <summary>AAC bitrate per track from its channel count.</summary>
    private static string BitrateFor(int channels) => channels switch
    {
        1 => "96k",
        0 or 2 => "192k",
        <= 6 => "384k",
        _ => "512k"
    };

    public static async Task<NormalizeResult> NormalizeAsync(
        string ffmpeg, string mkvPath, Action<double>? onPercent, CancellationToken token)
    {
        var info = MkvProbe.Probe(mkvPath);
        if (info.Error != null)
            return new NormalizeResult { Error = ".mkv niet leesbaar: " + info.Error };
        if (info.AudioTracks == 0)
            return new NormalizeResult { Skipped = true, MkvBytes = new FileInfo(mkvPath).Length, Error = "geen audiospoor" };

        var dir = Path.GetDirectoryName(mkvPath) ?? "";
        // "film.norm.hbtmp.mkv": the scanner reports a left-over *.hbtmp.mkv, it is never taken for a result.
        // For paths of 260+ characters: short alias for the input, short temp name for the output.
        var tmpFinal = Path.Combine(dir, Path.GetFileNameWithoutExtension(mkvPath) + ".norm" + FolderScanner.TempSuffix);
        var tmp = LongPath.WritePathFor(tmpFinal, FolderScanner.TempSuffix);
        TryDelete(tmp);
        using var src = LongPath.ForReading(mkvPath);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var a = psi.ArgumentList;
        foreach (var x in new[] { "-hide_banner", "-nostdin", "-y", "-i", src.Path, "-map", "0", "-c", "copy", "-c:a", "aac" })
            a.Add(x);
        var channels = info.AudioChannels ?? Array.Empty<int>();
        for (int i = 0; i < info.AudioTracks; i++)
        {
            int ch = i < channels.Count ? channels[i] : 0;
            a.Add($"-b:a:{i}");
            a.Add(BitrateFor(ch));
            if (ch > 0)
            {
                // Explicit channel count: gives every track a known channel layout. Without it, older
                // ffmpeg builds fail with "Cannot select channel layout for the link between filters"
                // (e.g. mono tracks written by HandBrake).
                a.Add($"-ac:a:{i}");
                a.Add(ch.ToString(CultureInfo.InvariantCulture));
            }
        }
        foreach (var x in new[] { "-af", Filter, "-progress", "pipe:1", "-nostats", tmp })
            a.Add(x);
        Log.Info("Audio normaliseren: " + Quote(ffmpeg) + " " + string.Join(" ", a.Select(Quote)));

        var stderr = new StringBuilder();
        double durUs = (info.DurationSeconds ?? 0) * 1_000_000;
        try
        {
            using var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, e) =>
            {
                // "-progress" lines: out_time_us=12345678 (older builds: out_time_ms, also in µs)
                var l = e.Data;
                if (l == null || durUs <= 0) return;
                int eq = l.IndexOf('=');
                if (eq < 0) return;
                var key = l[..eq];
                if ((key == "out_time_us" || key == "out_time_ms") &&
                    double.TryParse(l[(eq + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var us) && us >= 0)
                    onPercent?.Invoke(Math.Min(100, us * 100 / durUs));
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (stderr)
                {
                    stderr.AppendLine(e.Data);
                    if (stderr.Length > 64_000) stderr.Remove(0, stderr.Length - 32_000);
                }
            };

            if (!proc.Start()) return new NormalizeResult { Error = "kon ffmpeg niet starten" };
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            using (token.Register(() => { try { if (!proc.HasExited) proc.Kill(true); } catch { } }))
            {
                try { await proc.WaitForExitAsync(token); }
                catch (OperationCanceledException) { }
            }

            if (token.IsCancellationRequested)
            {
                try { proc.WaitForExit(5000); } catch { }
                TryDelete(tmp);
                return new NormalizeResult { Cancelled = true, Error = "geannuleerd" };
            }

            if (proc.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                src.Dispose();   // drop the alias (a second name for the old .mkv) before replacing it
                File.Move(tmp, mkvPath, overwrite: true);
                onPercent?.Invoke(100);
                return new NormalizeResult { Success = true, MkvBytes = new FileInfo(mkvPath).Length };
            }

            TryDelete(tmp);
            string log;
            lock (stderr) log = stderr.ToString();
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(Log.FilePath)!, "ffmpeg-laatste-fout.log");
                File.WriteAllText(path, log);
                Log.Info($"  Volledig ffmpeg-log: {path}");
            }
            catch { }
            var tail = log.Replace("\r", " ").Replace("\n", " ").Trim();
            if (tail.Length > 300) tail = "…" + tail[^300..];
            return new NormalizeResult { Error = $"ffmpeg exit {proc.ExitCode}. {tail}" };
        }
        catch (Exception ex)
        {
            TryDelete(tmp);
            return new NormalizeResult { Error = ex.Message };
        }
    }

    private static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
