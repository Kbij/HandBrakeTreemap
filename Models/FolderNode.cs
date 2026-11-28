using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using HandBrakeTreemap.ViewModels;

namespace HandBrakeTreemap.Models;

/// <summary>
/// One folder in the WinDirStat-style tree. Holds its own video files plus sub-folders,
/// and aggregates (recursively) what's still to convert and what's already been saved.
/// </summary>
public sealed class FolderNode : ViewModelBase
{
    public FolderNode(string fullPath, string name, FolderNode? parent)
    {
        FullPath = fullPath;
        Name = name;
        Parent = parent;
    }

    public string FullPath { get; }
    public string Name { get; }
    public FolderNode? Parent { get; }

    public ObservableCollection<FolderNode> Children { get; } = new();
    public List<VideoFile> Files { get; } = new();

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetField(ref _isExpanded, value);
    }

    // --- Checkbox (select folders to convert) -------------------------------------------
    // true = this folder and everything below is ticked, false = nothing,
    // null = partly (some sub-folders ticked). _ownChecked tracks this folder's own files.
    private bool? _isChecked = false;
    private bool _ownChecked;

    /// <summary>Raised on the root node whenever any checkbox in the tree changes.</summary>
    public event System.Action? CheckChanged;

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            // The UI only toggles; clicking a partly-ticked folder ticks it completely.
            var v = value ?? true;
            if (!v && _isChecked == null) v = true;
            SetCheckedDown(v);
            Parent?.UpdateCheckFromChildren();
            RootNode.CheckChanged?.Invoke();
        }
    }

    private FolderNode RootNode
    {
        get
        {
            var n = this;
            while (n.Parent != null) n = n.Parent;
            return n;
        }
    }

    private void SetCheckedDown(bool v)
    {
        _ownChecked = v;
        foreach (var c in Children)
            c.SetCheckedDown(v);
        _isChecked = v;
        Raise(nameof(IsChecked));
    }

    /// <summary>Derive this folder's state from its own files and its children; then the parent's.</summary>
    private void UpdateCheckFromChildren()
    {
        for (var n = this; n != null; n = n.Parent)
            n.DeriveCheck();
    }

    private void DeriveCheck()
    {
        bool any = false, all = true;
        if (Files.Count > 0)
        {
            if (_ownChecked) any = true; else all = false;
        }
        foreach (var c in Children)
        {
            if (c._isChecked == true) any = true;
            else if (c._isChecked == null) { any = true; all = false; }
            else all = false;
        }
        bool? s = any ? (all ? true : null) : false;
        if (s != _isChecked)
        {
            _isChecked = s;
            Raise(nameof(IsChecked));
        }
    }

    /// <summary>Re-derive every folder bottom-up (e.g. after empty folders were pruned).</summary>
    public void RefreshCheckRecursive()
    {
        foreach (var c in Children)
            c.RefreshCheckRecursive();
        if (Files.Count > 0 || Children.Count > 0)
            DeriveCheck();
    }

    /// <summary>Untick everything in this sub-tree.</summary>
    public void ClearChecks()
    {
        SetCheckedDown(false);
        RootNode.CheckChanged?.Invoke();
    }

    public bool AnyChecked => _isChecked != false;

    /// <summary>Video files in ticked folders (each ticked folder's own files; not via the parent).</summary>
    public IEnumerable<VideoFile> CheckedFiles()
    {
        if (_isChecked == false) yield break;
        if (_ownChecked)
            foreach (var f in Files)
                yield return f;
        foreach (var c in Children)
            foreach (var f in c.CheckedFiles())
                yield return f;
    }

    /// <summary>Paths of folders whose own files are ticked (to restore the ticks after a rescan).</summary>
    public IEnumerable<string> CheckedPaths()
    {
        if (_isChecked == false) yield break;
        if (_ownChecked) yield return FullPath;
        foreach (var c in Children)
            foreach (var p in c.CheckedPaths())
                yield return p;
    }

    /// <summary>The highest fully-ticked folders (a ticked folder's sub-folders are not listed separately).</summary>
    public IEnumerable<FolderNode> CheckedTopFolders()
    {
        if (_isChecked == true) { yield return this; yield break; }
        if (_isChecked == false) yield break;
        foreach (var c in Children)
            foreach (var n in c.CheckedTopFolders())
                yield return n;
    }

    /// <summary>Tick the folders listed (own files only; sub-folders get their own entry).</summary>
    public void ApplyCheckedPaths(ISet<string> paths)
    {
        _ownChecked = paths.Contains(FullPath);
        foreach (var c in Children)
            c.ApplyCheckedPaths(paths);
        if (Files.Count > 0 || Children.Count > 0)
            DeriveCheck();
        else
        {
            _isChecked = _ownChecked;
            Raise(nameof(IsChecked));
        }
    }

    // --- Aggregates (recursive) ---------------------------------------------------------
    public long PendingBytes { get; private set; }
    public int PendingCount { get; private set; }
    public int ConvertedCount { get; private set; }
    public long ConvertedOriginalBytes { get; private set; }
    public long ConvertedMkvBytes { get; private set; }
    public int FailedCount { get; private set; }
    public int NotWorthCount { get; private set; }
    public long NotWorthBytes { get; private set; }

    public long SavedBytes => ConvertedOriginalBytes - ConvertedMkvBytes;

    /// <summary>Everything in this folder is converted.</summary>
    public bool IsDone => PendingCount == 0 && (ConvertedCount > 0 || NotWorthCount > 0);

    /// <summary>Share (0..100) of the parent's still-to-convert bytes, for the bar.</summary>
    public double PendingFraction =>
        Parent == null
            ? (PendingBytes > 0 ? 100 : 0)
            : Parent.PendingBytes <= 0 ? 0 : PendingBytes * 100.0 / Parent.PendingBytes;

    public string PendingDisplay => PendingBytes > 0 ? Format.Bytes(PendingBytes) : "—";
    public string CountDisplay => PendingCount > 0 ? PendingCount.ToString() : "";
    public string SavedDisplay => ConvertedCount > 0 ? Format.Bytes(SavedBytes) : "";

    /// <summary>
    /// Somewhere in this folder (or below) an original sits next to its .mkv and has not been
    /// cleaned up yet — the tree row is tinted light red.
    /// </summary>
    public bool HasLeftoverOriginals => ConvertedCount > 0;

    /// <summary>A file in this folder (or below) is being converted right now — row tinted blue.</summary>
    public bool IsConverting { get; private set; }

    /// <summary>Tooltip for the tree row.</summary>
    public string? RowTip
    {
        get
        {
            var parts = new List<string>();
            if (IsConverting) parts.Add("Wordt nu omgezet");
            if (ConvertedCount > 0)
                parts.Add($"{ConvertedCount} omgezet(te) origine(e)l(en) nog niet verwijderd ({Format.Bytes(ConvertedOriginalBytes)})");
            return parts.Count > 0 ? string.Join("\n", parts) : null;
        }
    }

    public bool IsEmpty => Files.Count == 0 && Children.Count == 0;

    public IEnumerable<VideoFile> AllFiles()
    {
        foreach (var f in Files)
            yield return f;
        foreach (var c in Children)
            foreach (var f in c.AllFiles())
                yield return f;
    }

    /// <summary>Recompute this folder from its own files and its children's (already current) totals.</summary>
    public void RecalculateSelf()
    {
        long pBytes = 0, cOrig = 0, cMkv = 0;
        int pCount = 0, cCount = 0, failed = 0, nwCount = 0;
        long nwBytes = 0;
        bool converting = false;

        foreach (var f in Files)
        {
            if (f.IsConverting) converting = true;
            if (f.IsPending || f.IsConverting)
            {
                pBytes += f.SizeBytes;
                pCount++;
                if (f.Status == FileStatus.Failed) failed++;
            }
            else if (f.IsNotWorth)
            {
                nwCount++;
                nwBytes += f.SizeBytes;
            }
            else if (f.IsConverted)
            {
                cCount++;
                cOrig += f.SizeBytes;
                cMkv += f.MkvBytes ?? 0;
            }
        }

        foreach (var c in Children)
        {
            pBytes += c.PendingBytes;
            pCount += c.PendingCount;
            failed += c.FailedCount;
            cCount += c.ConvertedCount;
            cOrig += c.ConvertedOriginalBytes;
            cMkv += c.ConvertedMkvBytes;
            nwCount += c.NotWorthCount;
            nwBytes += c.NotWorthBytes;
            if (c.IsConverting) converting = true;
        }

        IsConverting = converting;
        PendingBytes = pBytes;
        PendingCount = pCount;
        FailedCount = failed;
        ConvertedCount = cCount;
        ConvertedOriginalBytes = cOrig;
        ConvertedMkvBytes = cMkv;
        NotWorthCount = nwCount;
        NotWorthBytes = nwBytes;

        Raise(nameof(PendingBytes), nameof(PendingCount), nameof(FailedCount),
              nameof(ConvertedCount), nameof(ConvertedOriginalBytes), nameof(ConvertedMkvBytes),
              nameof(NotWorthCount), nameof(NotWorthBytes),
              nameof(SavedBytes), nameof(IsDone), nameof(PendingFraction),
              nameof(PendingDisplay), nameof(CountDisplay), nameof(SavedDisplay),
              nameof(HasLeftoverOriginals), nameof(IsConverting), nameof(RowTip));

        // Siblings' share of this folder changed too.
        foreach (var c in Children)
            c.Raise(nameof(PendingFraction));
    }

    /// <summary>Recompute this folder and every ancestor up to the root.</summary>
    public void RecalculateUpwards()
    {
        for (var n = this; n != null; n = n.Parent)
            n.RecalculateSelf();
    }

    /// <summary>Remove empty sub-folders (after originals were deleted).</summary>
    public void PruneEmpty()
    {
        foreach (var c in Children.ToList())
        {
            c.PruneEmpty();
            if (c.IsEmpty)
                Children.Remove(c);
        }
    }

    public FolderNode? Find(string fullPath)
    {
        if (string.Equals(FullPath, fullPath, System.StringComparison.OrdinalIgnoreCase))
            return this;
        foreach (var c in Children)
        {
            var hit = c.Find(fullPath);
            if (hit != null) return hit;
        }
        return null;
    }

    /// <summary>Sort sub-folders: most still-to-convert first, then most saved, then by name.</summary>
    public void SortRecursive()
    {
        var sorted = Children
            .OrderByDescending(c => c.PendingBytes)
            .ThenByDescending(c => c.ConvertedOriginalBytes)
            .ThenBy(c => c.Name, System.StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        Children.Clear();
        foreach (var c in sorted)
        {
            c.SortRecursive();
            Children.Add(c);
        }
    }
}
