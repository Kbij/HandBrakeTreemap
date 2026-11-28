using System;
using System.Diagnostics;
using System.IO;

namespace HandBrakeTreemap.Services;

/// <summary>Deleting (optionally to the recycle bin) and opening files/folders in the OS shell.</summary>
public static class FileOps
{
    public static bool RecycleBinSupported => OperatingSystem.IsWindows();

    public static void Delete(string path, bool toRecycleBin)
    {
        if (toRecycleBin && OperatingSystem.IsWindows())
        {
            if (LongPath.IsLong(path))
            {
                RecycleLongPath(path);
                return;
            }
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
        }
        else
        {
            File.Delete(path);
        }
        Log.Info($"Verwijderd{(toRecycleBin && OperatingSystem.IsWindows() ? " (prullenbak)" : "")}: {path}");
    }

    /// <summary>
    /// The recycle bin (shell) can't handle 260+ characters. Options, in order:
    /// 1) the volume's 8.3 short path — the file keeps its real name in the recycle bin;
    /// 2) a hard link with a short name in the same folder (when that folder path is short enough);
    /// 3) a hard link in "&lt;volume&gt;\.hbtreemap" (works even when the folder name itself is huge).
    /// For 2/3 the alias is recycled and the long name dropped: the data ends up in the recycle bin
    /// under the short name.
    /// </summary>
    private static void RecycleLongPath(string path)
    {
        if (LongPath.ShortPath8dot3(path) is { } shortPath)
        {
            SendToRecycleBin(shortPath);
            if (!File.Exists(path))
            {
                Log.Info($"Verwijderd (prullenbak, via 8.3-naam want het pad is {path.Length} tekens lang): {path}");
                return;
            }
            // Still there (cancelled, or the shell didn't take it): try the alias route.
        }

        var alias = LongPath.SiblingAlias(path) ?? LongPath.WorkDirAlias(path)
            ?? throw new IOException("pad te lang voor de prullenbak en geen korte naam (8.3 of hard link) mogelijk — zet 'Naar prullenbak' uit of hernoem de map");
        try
        {
            SendToRecycleBin(alias);
        }
        catch
        {
            TryDelete(alias); // don't leave the extra name behind; the original stays untouched
            throw;
        }
        if (File.Exists(alias))
        {
            TryDelete(alias); // recycle cancelled: remove the extra name, keep the original
            return;           // caller sees the original still exists
        }
        File.Delete(path);
        Log.Info($"Verwijderd (prullenbak, als '{Path.GetFileName(alias)}' want het pad is {path.Length} tekens lang): {path}");
    }

    private static void SendToRecycleBin(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
            path,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>
    /// Open a file in its default app (video player) or a folder in Explorer.
    /// Returns false (and logs why) when nothing could be started.
    /// </summary>
    public static bool Open(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            Log.Warn($"Openen: bestaat niet: {path}");
            return false;
        }

        // Shell/players can't open 260+ characters: use the 8.3 name, or a short alias in <drive>\.hbtreemap
        // (a hard link; it stays while the player has it open and is cleaned up at the next start/scan).
        var original = path;
        if (LongPath.IsLong(path) && File.Exists(path))
        {
            var alt = LongPath.ShortPath8dot3(path);
            if (alt == null)
            {
                var a = LongPath.ForReading(path); // not disposed on purpose: the player needs it
                alt = a.Path.StartsWith(@"\\?\", StringComparison.Ordinal) ? null : a.Path;
            }
            if (alt != null)
            {
                Log.Info($"Lang pad ({path.Length} tekens), open via: {alt}");
                path = alt;
            }
        }

        // 1) Normal shell open (uses the file association).
        try
        {
            Log.Info($"Openen: {original}");
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path) ?? string.Empty
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Openen via bestandskoppeling mislukt ({ex.Message}) — probeer via Verkenner.");
        }

        // 2) Fallback on Windows: let Explorer open it (also follows the association).
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = false });
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Openen via Verkenner mislukt", ex);
            }
        }
        return false;
    }

    /// <summary>Show a file selected in Explorer (Windows) or open its folder elsewhere.</summary>
    public static void Reveal(string filePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Log.Info($"Toon in Verkenner: {filePath}");
                var target = filePath;
                if (LongPath.IsLong(filePath))
                {
                    // Explorer can't select a 260+ character path. Use the 8.3 name if the volume has
                    // them, otherwise just open the folder.
                    var shortName = LongPath.ShortPath8dot3(filePath);
                    if (shortName == null)
                    {
                        Log.Info($"  Pad is {filePath.Length} tekens: Verkenner kan het bestand niet aanduiden, de map wordt geopend.");
                        Open(Path.GetDirectoryName(filePath) ?? filePath);
                        return;
                    }
                    target = shortName;
                }
                // Explorer wants exactly: /select,"C:\path\file.ext"
                using var p = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"")
                {
                    UseShellExecute = false
                });
            }
            else
            {
                Open(Path.GetDirectoryName(filePath) ?? filePath);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Toon in Verkenner mislukt", ex);
        }
    }
}
