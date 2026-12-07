using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HandBrakeConverter.Services;

public class TrashEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalPath { get; set; } = string.Empty;
    public string TrashedPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime Trashed { get; set; } = DateTime.Now;
    public DateTime Expires { get; set; }

    /// <summary>Subtitle files that sat next to the original and are now covered by the converted video; deleted together with the held original.</summary>
    public List<string> RelatedFiles { get; set; } = new();
}

/// <summary>
/// Holding folder for replaced originals; entries are purged after their retention time or can be restored from the admin page.
/// Held files end in ".held", so Jellyfin never adds them to a library even though the folder sits inside the library folder: a held
/// episode that still looked like a video was picked up by Jellyfin's file watcher and listed as a duplicate under a series named
/// from its file name.
/// </summary>
public class TrashStore
{
    private readonly string _file;
    private readonly StateStore _state;
    private readonly ILogger<TrashStore> _log;
    private readonly ActivityLog _activity;
    private readonly object _lock = new();
    private List<TrashEntry> _entries = new();
    private DateTime _lastPurge = DateTime.MinValue;

    public TrashStore(StateStore state, ActivityLog activity, ILogger<TrashStore> log)
    {
        _state = state;
        _activity = activity;
        _log = log;
        _file = Path.Combine(state.DataDir, "trash.json");
        try
        {
            if (File.Exists(_file)) _entries = JsonSerializer.Deserialize<List<TrashEntry>>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not read trash index; starting empty (backup kept)");
            try { File.Copy(_file, _file + ".bad", true); } catch { }
        }

        HideOldEntries();
    }

    /// <summary>Added to every held file, so it no longer has a video extension and no Jellyfin library ever lists it.</summary>
    public const string HeldSuffix = ".held";

    /// <summary>How many files held by an older version were renamed at startup (Jellyfin may still list them; a library scan clears them).</summary>
    public int Hidden { get; private set; }

    /// <summary>Files held by older versions kept their video name; rename them so Jellyfin drops the duplicates it made from them.</summary>
    private void HideOldEntries()
    {
        var changed = false;
        foreach (var e in _entries)
        {
            try
            {
                MarkFolder(Path.GetDirectoryName(e.TrashedPath));
                if (e.TrashedPath.EndsWith(HeldSuffix, StringComparison.Ordinal) || !File.Exists(e.TrashedPath)) continue;
                File.Move(e.TrashedPath, e.TrashedPath + HeldSuffix);
                e.TrashedPath += HeldSuffix;
                changed = true;
                Hidden++;
            }
            catch (Exception ex) { _log.LogWarning(ex, "Could not rename held file {Path}", e.TrashedPath); }
        }

        if (changed)
        {
            try { Save(); } catch (Exception ex) { _log.LogError(ex, "Could not save the trash index"); }
        }
    }

    /// <summary>A ".ignore" file tells Jellyfin's library scan to skip the folder (a second guard next to the ".held" names).</summary>
    private static void MarkFolder(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var ignore = Path.Combine(dir, ".ignore");
        if (!File.Exists(ignore)) File.WriteAllText(ignore, string.Empty);
    }

    public const string HiddenFolderName = ".hb-originals";

    /// <summary>
    /// Where a replaced original is held. Blank setting = a hidden folder inside the same library folder as the video, so the move
    /// stays on the same drive (instant, no copying, nothing written to the system disk). Jellyfin skips folders that contain a
    /// ".ignore" file, which is created in it.
    /// </summary>
    public string HoldingFolderFor(string configured, string sourcePath, IEnumerable<string> libraryRoots)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        string? best = null;
        foreach (var r in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            var root = r.TrimEnd('/', '\\');
            if (sourcePath.StartsWith(root + "/", StringComparison.Ordinal) && (best == null || root.Length > best.Length)) best = root;
        }

        return Path.Combine(best ?? Path.GetDirectoryName(sourcePath)!, HiddenFolderName);
    }

    private void Save()
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
        File.Move(tmp, _file, true);
    }

    /// <summary>Moves a file into the holding folder and records it. Returns the entry.</summary>
    /// <param name="copy">true = keep a real copy and leave the original file where it is (needed when the original is about to be overwritten in place).</param>
    public TrashEntry Add(string sourcePath, int days, string holdingRoot, bool copy = false)
    {
        var root = holdingRoot;
        Directory.CreateDirectory(root);
        MarkFolder(root);
        var entry = new TrashEntry { OriginalPath = sourcePath, Trashed = DateTime.Now, Expires = DateTime.Now.AddDays(Math.Max(1, days)) };
        var folder = Path.Combine(root, entry.Id);
        Directory.CreateDirectory(folder);
        MarkFolder(folder); // the file watcher looks at the file's own folder, not only the top of the holding folder
        entry.TrashedPath = Path.Combine(folder, Path.GetFileName(sourcePath) + HeldSuffix);
        entry.Size = FileMeta.Length(sourcePath);
        if (copy) File.Copy(sourcePath, entry.TrashedPath);
        else File.Move(sourcePath, entry.TrashedPath); // same drive = rename; other drive = copy + delete
        lock (_lock) { _entries.Add(entry); Save(); }
        _activity.Write(ActivityLog.KindFile, $"Held | {sourcePath} | kept {Math.Max(1, days)} day(s), until {entry.Expires:yyyy-MM-dd}{(copy ? " (copy; the file itself is overwritten in place)" : string.Empty)}");
        return entry;
    }

    /// <summary>Records the subtitle files to delete together with this held original.</summary>
    public void SetRelated(string id, IEnumerable<string> files)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => x.Id == id);
            if (e == null) return;
            e.RelatedFiles = files.ToList();
            Save();
        }
    }

    public List<TrashEntry> List()
    {
        lock (_lock) return _entries.OrderBy(e => e.Expires).ToList();
    }

    public long TotalBytes()
    {
        lock (_lock) return _entries.Sum(e => e.Size);
    }

    /// <summary>Deletes expired entries (at most once a minute unless force).</summary>
    public int Purge(bool force = false)
    {
        lock (_lock)
        {
            if (!force && DateTime.Now - _lastPurge < TimeSpan.FromMinutes(1)) return 0;
            _lastPurge = DateTime.Now;
            var due = _entries.Where(e => e.Expires <= DateTime.Now).ToList();
            foreach (var e in due) { Remove(e); _activity.Write(ActivityLog.KindFile, $"Deleted | {e.OriginalPath} | held copy expired"); }
            if (due.Count > 0) Save();
            return due.Count;
        }
    }

    /// <param name="withRelated">also delete the subtitle files recorded with the entry (not when the original is being restored).</param>
    private void Remove(TrashEntry e, bool withRelated = true)
    {
        // Subtitle files next to a video are never deleted: they still belong to the converted file (same name), and an external
        // track can differ from the one inside (SDH, better timing). Lists recorded by older versions (RelatedFiles) are ignored.
        _ = withRelated;

        try
        {
            if (File.Exists(e.TrashedPath)) File.Delete(e.TrashedPath);
            var dir = Path.GetDirectoryName(e.TrashedPath);
            if (dir != null && Directory.Exists(dir))
            {
                var ignore = Path.Combine(dir, ".ignore");
                if (Directory.EnumerateFileSystemEntries(dir).All(f => f == ignore)) Directory.Delete(dir, true);
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "Could not remove trashed file {Path}", e.TrashedPath); }
        _entries.Remove(e);
    }

    public bool DeleteNow(string id)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => x.Id == id);
            if (e == null) return false;
            Remove(e);
            Save();
            _activity.Write(ActivityLog.KindFile, $"Deleted | {e.OriginalPath} | held copy deleted by you");
            return true;
        }
    }

    /// <summary>
    /// Puts the original back next to the converted file as "Name - Original.ext" (Jellyfin lists it as a second version;
    /// the converted file already occupies the original name). Returns the restored path.
    /// </summary>
    public string? Restore(string id)
    {
        lock (_lock)
        {
            var e = _entries.FirstOrDefault(x => x.Id == id);
            if (e == null || !File.Exists(e.TrashedPath)) return null;
            var dir = Path.GetDirectoryName(e.OriginalPath)!;
            var target = e.OriginalPath;
            if (File.Exists(target))
            {
                target = Path.Combine(dir, Path.GetFileNameWithoutExtension(e.OriginalPath) + " - Original" + Path.GetExtension(e.OriginalPath));
                var n = 2;
                while (File.Exists(target))
                    target = Path.Combine(dir, Path.GetFileNameWithoutExtension(e.OriginalPath) + $" - Original {n++}" + Path.GetExtension(e.OriginalPath));
            }

            File.Move(e.TrashedPath, target);
            _state.MarkPath(target);
            Remove(e, withRelated: false);
            Save();
            _activity.Write(ActivityLog.KindFile, $"Restored | {target} | the held original was put back by you");
            return target;
        }
    }
}
