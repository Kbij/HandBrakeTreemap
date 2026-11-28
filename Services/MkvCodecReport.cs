using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using HandBrakeTreemap.Models;

namespace HandBrakeTreemap.Services;

public sealed record MkvCodecEntry(string Path, long Bytes, MkvInfo Info, bool OriginalNextToIt)
{
    /// <summary>Average total bitrate (video + audio) in Mbit/s, if the duration is known.</summary>
    public double? Mbps => Info.DurationSeconds is double s && s > 1 ? Bytes * 8.0 / s / 1_000_000 : null;
}

/// <summary>
/// Walks a folder for existing .mkv files and reads their video codec natively (<see cref="MkvProbe"/>),
/// to find files that are not H.265 yet and might be worth converting again.
/// </summary>
public static class MkvCodecReport
{
    public static List<MkvCodecEntry> Run(string root, Action<int, int, string>? progress, CancellationToken token)
    {
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        var files = Directory.EnumerateFiles(root, "*.mkv", opts)
            .Where(f => !f.EndsWith(FolderScanner.TempSuffix, StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + LongPath.WorkDirName + Path.DirectorySeparatorChar,
                                    StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var result = new List<MkvCodecEntry>(files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var f = files[i];
            progress?.Invoke(i, files.Count, f);
            long len = 0;
            try { len = new FileInfo(f).Length; } catch { }
            result.Add(new MkvCodecEntry(f, len, MkvProbe.Probe(f), HasOriginal(f)));
        }
        progress?.Invoke(files.Count, files.Count, "");
        return result;
    }

    /// <summary>Is the source this .mkv was made from still next to it ("film.avi" or "film.avi.mkv" style)?</summary>
    private static bool HasOriginal(string mkvPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(mkvPath)!;
            var stem = Path.GetFileNameWithoutExtension(mkvPath); // "film" or "film.avi"
            var ext = Path.GetExtension(stem).TrimStart('.');
            if (ext.Length > 0 && FolderScanner.VideoExtensions.Contains(ext) && File.Exists(Path.Combine(dir, stem)))
                return true;
            foreach (var other in Directory.EnumerateFiles(dir, stem + ".*"))
            {
                var e = Path.GetExtension(other).TrimStart('.');
                if (!e.Equals("mkv", StringComparison.OrdinalIgnoreCase)
                    && FolderScanner.VideoExtensions.Contains(e)
                    && Path.GetFileNameWithoutExtension(other).Equals(stem, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Summary + list of non-H.265 files, for the log.</summary>
    public static List<string> Describe(IReadOnlyList<MkvCodecEntry> all, string root)
    {
        var lines = new List<string>
        {
            $"Codec-controle .mkv in {root}: {all.Count} bestand(en), {Format.Bytes(all.Sum(e => e.Bytes))}"
        };
        foreach (var g in all.GroupBy(e => e.Info.CodecName).OrderByDescending(g => g.Sum(e => e.Bytes)))
            lines.Add($"  {g.Key,-26} {g.Count(),5} bestand(en)  {Format.Bytes(g.Sum(e => e.Bytes)),10}");

        var candidates = all.Where(e => e.Info.Ok && !e.Info.IsModern)
                            .OrderByDescending(e => e.Bytes).ToList();
        if (candidates.Count > 0)
        {
            lines.Add($"Niet H.265/AV1 — kandidaten om opnieuw om te zetten ({candidates.Count}, " +
                      $"{Format.Bytes(candidates.Sum(e => e.Bytes))}), grootste eerst:");
            foreach (var e in candidates)
                lines.Add($"  {Format.Bytes(e.Bytes),10}  {e.Info.CodecName,-22} {e.Info.Resolution,-10} " +
                          $"{(e.Mbps is double m ? $"{m,5:0.0} Mbit/s" : "      ?     ")}  " +
                          (e.OriginalNextToIt ? "[origineel staat ernaast]  " : "") + System.IO.Path.GetRelativePath(root, e.Path));
        }
        else
            lines.Add("Alle leesbare .mkv-bestanden zijn al H.265 (of AV1).");

        foreach (var e in all.Where(e => !e.Info.Ok))
            lines.Add($"  onleesbaar ({e.Info.Error ?? "geen videospoor"}): {System.IO.Path.GetRelativePath(root, e.Path)}");
        return lines;
    }

    /// <summary>Write all entries to a CSV (';' + local decimal comma, opens directly in Excel).</summary>
    public static string WriteCsv(IReadOnlyList<MkvCodecEntry> all)
    {
        var dir = Path.GetDirectoryName(Log.FilePath)!;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"mkv-codecs-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
        var c = CultureInfo.CurrentCulture;
        string Q(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        var sb = new StringBuilder();
        sb.AppendLine("Codec;H.265;Kandidaat;Resolutie;Duur (min);Grootte (GB);Bitrate (Mbit/s);Audiosporen;Gemaakt met;Origineel ernaast;Map;Bestand");
        foreach (var e in all.OrderBy(e => e.Info.IsModern).ThenByDescending(e => e.Bytes))
        {
            var i = e.Info;
            sb.Append(Q(i.CodecName)).Append(';')
              .Append(i.IsHevc ? "ja" : "nee").Append(';')
              .Append(i.Ok && !i.IsModern ? "ja" : "nee").Append(';')
              .Append(Q(i.Resolution)).Append(';')
              .Append(i.DurationSeconds is double s ? (s / 60).ToString("0.0", c) : "").Append(';')
              .Append((e.Bytes / 1e9).ToString("0.00", c)).Append(';')
              .Append(e.Mbps?.ToString("0.0", c) ?? "").Append(';')
              .Append(i.AudioTracks).Append(';')
              .Append(Q(i.WritingApp ?? i.Error)).Append(';')
              .Append(e.OriginalNextToIt ? "ja" : "nee").Append(';')
              .Append(Q(Path.GetDirectoryName(e.Path))).Append(';')
              .Append(Q(Path.GetFileName(e.Path))).AppendLine();
        }
        // BOM so Excel reads the UTF-8 (accents in names) correctly.
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        return path;
    }
}
