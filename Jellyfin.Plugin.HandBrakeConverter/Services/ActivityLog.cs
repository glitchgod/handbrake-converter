using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Jellyfin.Plugin.HandBrakeConverter.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HandBrakeConverter.Services;

/// <summary>
/// The plugin's own log file, <c>hbconverter.log</c>, in Jellyfin's log folder. One line per event, three kinds:
/// <c>transcode</c> (a playback Jellyfin had to convert: file, app, Jellyfin's reason), <c>file</c> (a video was added, scanned,
/// skipped, converted, failed, swapped in, held, restored or deleted) and <c>decision</c> (why a file was queued or skipped, and the
/// settings used). Today's lines are in <c>hbconverter.log</c>; at midnight it becomes <c>hbconverter-yyyyMMdd.log</c> and files older
/// than 14 days are deleted. File paths are written as they are and the log never leaves the server unless it is downloaded.
/// Writing never throws: a log that can't be written must not stop a conversion.
/// </summary>
public sealed class ActivityLog
{
    public const string KindTranscode = "transcode";
    public const string KindFile = "file";
    public const string KindDecision = "decision";

    public static readonly string[] Kinds = { KindTranscode, KindFile, KindDecision };

    private const string FileName = "hbconverter.log";
    private const string ArchivePrefix = "hbconverter-";
    private const string ArchiveFormat = "yyyyMMdd";
    private const int KeepDays = 14;
    private const int MaxRemembered = 20000;

    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly string _dir;
    private readonly string _current;
    private readonly ILogger<ActivityLog> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _once = new(StringComparer.Ordinal);
    private DateTime _day = DateTime.Today;

    public ActivityLog(IApplicationPaths paths, ILogger<ActivityLog> log)
    {
        _log = log;
        _dir = paths.LogDirectoryPath;
        _current = Path.Combine(_dir, FileName);
        lock (_lock)
        {
            try
            {
                // A file left from an earlier day (the server was off at midnight) is archived under the day it was last written.
                if (System.IO.File.Exists(_current) && System.IO.File.GetLastWriteTime(_current).Date < DateTime.Today) Archive(System.IO.File.GetLastWriteTime(_current).Date);
                Purge();
            }
            catch (Exception ex) { _log.LogWarning(ex, "Could not tidy the plugin log"); }
        }
    }

    /// <summary>Adds one line. A line break inside the message becomes a space, so every event stays on one line.</summary>
    public void Write(string kind, string message)
    {
        try
        {
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " [" + kind + "] "
                + message.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal) + Environment.NewLine;
            lock (_lock)
            {
                if (DateTime.Today != _day)
                {
                    if (System.IO.File.Exists(_current)) Archive(_day);
                    _day = DateTime.Today;
                    Purge();
                }

                Directory.CreateDirectory(_dir);
                System.IO.File.AppendAllText(_current, line, Utf8);
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not write to the plugin log");
        }
    }

    /// <summary>
    /// Adds a line unless the same <paramref name="key"/> was last logged with the same message (a library scan repeats every few
    /// minutes and must not repeat every skip each time). A changed message is logged again.
    /// </summary>
    public void WriteOnce(string kind, string key, string message)
    {
        lock (_lock)
        {
            if (_once.TryGetValue(key, out var last) && last == message) return;
            if (_once.Count >= MaxRemembered) _once.Clear();
            _once[key] = message;
        }

        Write(kind, message);
    }

    /// <summary>The newest lines (newest first) of the chosen kinds; at most <paramref name="max"/> of them.</summary>
    public List<string> Tail(int max, ISet<string> kinds)
    {
        var result = new List<string>();
        lock (_lock)
        {
            foreach (var path in LogFiles(newestFirst: true))
            {
                foreach (var line in ReadLines(path).AsEnumerable().Reverse())
                {
                    if (!Wanted(line, kinds)) continue;
                    result.Add(line);
                    if (result.Count >= max) return result;
                }
            }
        }

        return result;
    }

    /// <summary>Everything that is kept (up to 14 days), oldest line first, as one text.</summary>
    public string All()
    {
        var sb = new StringBuilder();
        lock (_lock)
            foreach (var path in LogFiles(newestFirst: false))
                foreach (var line in ReadLines(path)) sb.Append(line).Append('\n');
        return sb.ToString();
    }

    // ------------------------------------------------------------------ settings, in one line

    /// <summary>The settings a conversion uses, in one short line for the log.</summary>
    public static string Describe(HandBrakeSettings hb, string container, bool replaceOriginal) =>
        $"video {hb.Encoder} q{hb.Quality} {hb.EncoderPreset}, container {container.TrimStart('.')}, max height {(hb.MaxHeight > 0 ? hb.MaxHeight + "p" : "none")}, "
        + $"audio {hb.AudioMode}, subtitles {hb.SubtitleMode}, {(replaceOriginal ? "replaces the original" : "keeps the original")}";

    // ------------------------------------------------------------------ files

    private IEnumerable<string> LogFiles(bool newestFirst)
    {
        var files = new List<(DateTime Day, string Path)>();
        try
        {
            if (Directory.Exists(_dir))
                foreach (var f in Directory.EnumerateFiles(_dir, ArchivePrefix + "*.log"))
                    if (ArchiveDay(f) is { } d) files.Add((d, f));
        }
        catch (Exception ex) { _log.LogDebug(ex, "Could not list the plugin logs"); }

        var ordered = files.OrderBy(x => x.Day).Select(x => x.Path).ToList();
        if (System.IO.File.Exists(_current)) ordered.Add(_current);
        if (newestFirst) ordered.Reverse();
        return ordered;
    }

    private static List<string> ReadLines(string path)
    {
        var lines = new List<string>();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Utf8);
            string? line;
            while ((line = reader.ReadLine()) != null)
                if (line.Length > 0) lines.Add(line);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return lines;
    }

    /// <summary>Lines look like "2026-12-06 14:03:11 [file] ..."; the kind sits after the 20-character time stamp.</summary>
    private static bool Wanted(string line, ISet<string> kinds)
    {
        if (kinds.Count == 0) return true;
        if (line.Length < 23 || line[20] != '[') return false;
        var end = line.IndexOf(']', 21);
        return end > 21 && kinds.Contains(line.Substring(21, end - 21));
    }

    private static DateTime? ArchiveDay(string path)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path);
        if (!name.StartsWith(ArchivePrefix, StringComparison.Ordinal)) return null;
        return DateTime.TryParseExact(name[ArchivePrefix.Length..], ArchiveFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    /// <summary>Moves the current file to the archive of <paramref name="day"/> (added to it if that archive already exists).</summary>
    private void Archive(DateTime day)
    {
        var target = Path.Combine(_dir, ArchivePrefix + day.ToString(ArchiveFormat, CultureInfo.InvariantCulture) + ".log");
        if (System.IO.File.Exists(target))
        {
            System.IO.File.AppendAllText(target, System.IO.File.ReadAllText(_current, Utf8), Utf8);
            System.IO.File.Delete(_current);
        }
        else System.IO.File.Move(_current, target);
    }

    private void Purge()
    {
        var oldest = DateTime.Today.AddDays(-KeepDays);
        if (!Directory.Exists(_dir)) return;
        foreach (var f in Directory.EnumerateFiles(_dir, ArchivePrefix + "*.log"))
        {
            try { if (ArchiveDay(f) is { } d && d < oldest) System.IO.File.Delete(f); }
            catch (Exception ex) { _log.LogDebug(ex, "Could not delete the old plugin log {File}", f); }
        }
    }
}
