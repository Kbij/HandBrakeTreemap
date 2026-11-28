using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace HandBrakeTreemap.Services;

/// <summary>
/// Workaround for Windows' old 260-character path limit (MAX_PATH). .NET handles long paths fine, but
/// HandBrakeCLI, ffmpeg, Explorer, ShellExecute and the recycle bin do not ("unrecognized file type",
/// nothing happens, …). For such paths we hand those tools a short alias instead: a hard link in
/// "&lt;volume&gt;\.hbtreemap\" on the same volume (for a mounted disk like D:\System\Ext2 that is D:\System\Ext2\.hbtreemap). A hard link is a second name for the same data — instant,
/// no copy, no extra space; removing the alias never touches the original.
/// </summary>
public static class LongPath
{
    /// <summary>Paths from this length on get an alias (a little margin below 260).</summary>
    public const int Threshold = 248;

    public const string WorkDirName = ".hbtreemap";

    public static bool IsLong(string path) => path.Length >= Threshold;

    /// <summary>
    /// Root of the volume that really holds <paramref name="path"/>. Not simply "D:\": a folder can be a
    /// mount point of another disk (e.g. D:\System\Ext2), and hard links only work within one volume.
    /// </summary>
    public static string VolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            var sb = new StringBuilder(1024);
            if (GetVolumePathNameW(Extended(full), sb, (uint)sb.Capacity))
            {
                var v = sb.ToString();
                if (v.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) v = @"\\" + v[8..];
                else if (v.StartsWith(@"\\?\", StringComparison.Ordinal)) v = v[4..];
                if (v.Length > 0) return v;
            }
        }
        return Path.GetPathRoot(full) ?? throw new IOException("geen schijf voor " + path);
    }

    /// <summary>"&lt;volume root&gt;\.hbtreemap" (created hidden) on the volume of <paramref name="path"/>.</summary>
    public static string WorkDirFor(string path)
    {
        var dir = Path.Combine(VolumeRoot(path), WorkDirName);
        if (!Directory.Exists(dir))
        {
            var di = Directory.CreateDirectory(dir);
            try { di.Attributes |= FileAttributes.Hidden; } catch { }
        }
        return dir;
    }

    /// <summary>Short, readable unique name: start of the original name + random id + extension.</summary>
    private static string ShortName(string original, string? extOverride = null)
    {
        var ext = extOverride ?? Path.GetExtension(original);
        var stem = Path.GetFileNameWithoutExtension(original);
        var clean = new string(stem.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray()).Trim();
        if (clean.Length > 40) clean = clean[..40].Trim();
        var id = Guid.NewGuid().ToString("N")[..8];
        return (clean.Length > 0 ? clean + " " : "") + id + ext;
    }

    /// <summary>
    /// A path the external tool can open: <paramref name="path"/> itself when it's short enough,
    /// otherwise a hard-link alias (disposed = removed). Falls back to the "\\?\" form when a hard
    /// link isn't possible (e.g. FAT/exFAT or some network drives).
    /// </summary>
    public static Alias ForReading(string path)
    {
        if (!IsLong(path) || !OperatingSystem.IsWindows()) return new Alias(path, null);
        try
        {
            var link = Path.Combine(WorkDirFor(path), ShortName(path));
            if (CreateHardLinkW(Extended(link), Extended(path), IntPtr.Zero))
            {
                Log.Info($"  Lang pad ({path.Length} tekens): tijdelijke korte naam {link}");
                return new Alias(link, link);
            }
            Log.Warn($"  Korte naam (hard link) maken mislukt: Win32-fout {Marshal.GetLastWin32Error()} — {path}");
        }
        catch (Exception ex)
        {
            Log.Warn($"  Korte naam (hard link) maken mislukt: {ex.Message} — {path}");
        }
        // Second option: the volume's 8.3 names (if enabled), e.g. D:\SYSTEM\EXT2\HINATO~1\HINATO~1.MP4
        if (ShortPath8dot3(path) is { } shortName)
        {
            Log.Info($"  Lang pad ({path.Length} tekens): 8.3-naam {shortName}");
            return new Alias(shortName, null);
        }
        Log.Warn("  Geen korte naam mogelijk; HandBrake/ffmpeg kunnen dit bestand waarschijnlijk niet openen. " +
                 "Maak de map- of bestandsnaam korter.");
        return new Alias(Extended(path), null);
    }

    /// <summary>
    /// Where an external tool should write a file that must end up at <paramref name="finalPath"/>:
    /// the path itself when short enough, else a short temp name in the work dir (same volume, so the
    /// final <see cref="File.Move(string,string)"/> is a rename).
    /// </summary>
    public static string WritePathFor(string finalPath, string extension)
    {
        if (!IsLong(finalPath) || !OperatingSystem.IsWindows()) return finalPath;
        try { return Path.Combine(WorkDirFor(finalPath), ShortName(finalPath, extension)); }
        catch { return Extended(finalPath); }
    }

    /// <summary>"\\?\D:\..." — lets Win32 APIs that support it go past 260 characters.</summary>
    public static string Extended(string path)
    {
        if (!OperatingSystem.IsWindows() || path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>The 8.3 short name (e.g. D:\SYSTEM\EXT2\HINATO~1\HINATO~1.MP4) if the volume has them, else null.</summary>
    public static string? ShortPath8dot3(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint n = GetShortPathNameW(Extended(path), sb, (uint)sb.Capacity);
            if (n == 0 || n >= sb.Capacity) return null;
            var s = sb.ToString();
            if (s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) s = @"\\" + s[8..];
            else if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) s = s[4..];
            return s.Length < 260 ? s : null;
        }
        catch { return null; }
    }

    /// <summary>A hard-link alias next to the original, in the same folder (for the recycle bin).</summary>
    public static string? SiblingAlias(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var dir = Path.GetDirectoryName(path);
        if (dir == null || dir.Length > 200) return null;
        var link = Path.Combine(dir, ShortName(path));
        return CreateHardLinkW(Extended(link), Extended(path), IntPtr.Zero) ? link : null;
    }

    /// <summary>
    /// A hard-link alias in "&lt;volume&gt;\.hbtreemap" (for the recycle bin when even the folder path is
    /// too long for <see cref="SiblingAlias"/>). Null when no hard link can be made.
    /// </summary>
    public static string? WorkDirAlias(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var link = Path.Combine(WorkDirFor(path), ShortName(path));
            if (link.Length >= Threshold) return null;
            if (CreateHardLinkW(Extended(link), Extended(path), IntPtr.Zero)) return link;
            Log.Warn($"  Korte naam (hard link) maken mislukt: Win32-fout {Marshal.GetLastWin32Error()} — {path}");
        }
        catch (Exception ex)
        {
            Log.Warn($"  Korte naam (hard link) maken mislukt: {ex.Message} — {path}");
        }
        return null;
    }

    /// <summary>Remove left-overs (aliases, unfinished outputs) in the work dir of a volume.</summary>
    public static void CleanWorkDir(string anyPathOnVolume)
    {
        try
        {
            var dir = Path.Combine(VolumeRoot(anyPathOnVolume), WorkDirName);
            if (!Directory.Exists(dir)) return;
            int n = 0;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); n++; } catch { /* in use (e.g. still playing) */ }
            }
            if (n > 0) Log.Info($"{n} tijdelijk(e) bestand(en) opgeruimd in {dir}");
        }
        catch { }
    }

    public sealed class Alias : IDisposable
    {
        private readonly string? _link;
        public string Path { get; }
        internal Alias(string path, string? link) { Path = path; _link = link; }
        public void Dispose()
        {
            if (_link == null) return;
            try { File.Delete(_link); } catch { }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string lpszFileName, StringBuilder lpszVolumePathName, uint cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder lpszShortPath, uint cchBuffer);
}
