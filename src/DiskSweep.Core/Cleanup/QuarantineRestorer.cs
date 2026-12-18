using DiskSweep.Core.IO;
using DiskSweep.Core.Logging;
using DiskSweep.Core.Safety;

namespace DiskSweep.Core.Cleanup;

/// <summary>Puts quarantined items back, or sends them on to the Recycle Bin. Never overwrites and never deletes permanently.</summary>
public sealed class QuarantineRestorer
{
    private readonly IActionLog _log;
    private readonly IRecycleBin _recycleBin;

    public QuarantineRestorer(IActionLog log, IRecycleBin? recycleBin = null)
    {
        _log = log;
        _recycleBin = recycleBin ?? new WindowsRecycleBin();
    }

    /// <summary>Moves the item back to its original path. Returns an error, or null on success.</summary>
    public string? Restore(QuarantineBatch batch, QuarantineEntry entry)
    {
        if (WhyNotActionable(batch, entry, out string stored) is { } notActionable) return notActionable;

        if (!PathNormalizer.TryNormalize(entry.OriginalPath, out string original, out _) || original.Length <= 3 ||
            !PathUtil.AreSame(original, entry.OriginalPath))
            return "The original location isn't a valid path.";
        if (!PathUtil.IsOnDrive(original, batch.Folder))
            return $"It came from another drive letter ({PathUtil.DriveRoot(original)}). Move it back by hand from {stored}.";
        // The journal is an ordinary file, so its "original location" is never trusted to point into Windows itself.
        if (WhyNotRestoreTarget(original) is { } badTarget) return badTarget;
        if (PathUtil.IsSameOrUnder(original, Path.GetDirectoryName(batch.Folder)!))
            return "The recorded original location is inside quarantine.";

        // Never restore through a link: a junction put in place of a parent folder would send the item somewhere else.
        string parent = PathUtil.Parent(original) ?? PathUtil.DriveRoot(original);
        for (string? folder = parent; folder is not null && folder.Length > 3; folder = PathUtil.Parent(folder))
        {
            if (FastDirectory.Exists(folder) != false && !QuarantineBatch.IsLocalItem(folder, true))
                return $"A folder on the way back is a link, cloud folder or unreadable: {folder}. Move it back by hand from {stored}.";
        }

        try
        {
            Directory.CreateDirectory(parent);
            string target = FreeName(original, entry.IsDirectory);
            FileMoves.Move(stored, target, entry.IsDirectory);
            entry.RestoredTo = target;
            Finish(batch, entry, QuarantineState.Restored);
            _log.Info($"Restored from quarantine: {stored} → {target}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log.Error($"Restore failed: {stored}", ex);
            return $"Couldn't move it back: {ex.Message}";
        }
    }

    /// <summary>Sends a quarantined item to the Recycle Bin (only when the Bin can really take it). Returns an error, or null.</summary>
    public string? SendToRecycleBin(QuarantineBatch batch, QuarantineEntry entry)
    {
        if (WhyNotActionable(batch, entry, out string stored) is { } notActionable) return notActionable;

        var result = _recycleBin.Recycle(stored, entry.SizeBytes);
        if (result.Status != RecycleStatus.Recycled) return result.Detail;

        Finish(batch, entry, QuarantineState.Recycled);
        _log.Info($"Moved from quarantine to the Recycle Bin: {stored} (originally {entry.OriginalPath})");
        return null;
    }

    private static string? WhyNotRestoreTarget(string original)
    {
        string windows = PathUtil.NormalizeLoose(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\Windows";
        if (PathUtil.IsSameOrUnder(original, windows) && !PathUtil.IsStrictlyUnder(original, Path.Join(windows, "Temp")))
            return "Its recorded original location is inside Windows. DiskSweep never restores into Windows; move it by hand if you're sure.";
        var segments = PathUtil.Segments(original);
        if (SafetyGuard.RootProtectedNames.Contains(segments[0], PathUtil.Comparer) ||
            segments.Any(s => SafetyGuard.ProtectedSegmentReason(s) is not null))
            return "Its recorded original location is protected. Move it by hand if you're sure.";
        return null;
    }

    /// <summary>
    /// True when the item is sitting in the quarantine folder. That includes "Pending" entries whose move finished
    /// but whose journal line didn't (a crash right after the move).
    /// </summary>
    public static bool IsInQuarantine(QuarantineBatch batch, QuarantineEntry entry) =>
        IsStored(batch.PathOf(entry), entry);

    private static bool IsStored(string stored, QuarantineEntry entry) =>
        entry.State is QuarantineState.Quarantined or QuarantineState.Pending &&
        stored.Length > 0 && QuarantineBatch.IsLocalItem(stored, entry.IsDirectory);

    private static string? WhyNotActionable(QuarantineBatch batch, QuarantineEntry entry, out string stored)
    {
        stored = batch.PathOf(entry);
        if (!IsStored(stored, entry)) return "It's no longer in the quarantine folder or its location can't be verified.";

        try
        {
            long size;
            if (entry.IsDirectory)
            {
                var stats = FolderMeasure.Measure(stored, CancellationToken.None);
                if (stats.MoveRefusal is { } refusal) return refusal;
                size = stats.TotalBytes;
            }
            else size = new FileInfo(stored).Length;

            return size == entry.SizeBytes ? null : "Its size differs from the quarantine record. Check it by hand.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return $"Couldn't check the quarantined item: {ex.Message}";
        }
    }

    private void Finish(QuarantineBatch batch, QuarantineEntry entry, QuarantineState state)
    {
        batch.RecordCompletedMove(entry, state, _log);
        batch.RemoveEmptySlot(entry);
    }

    /// <summary>The original path, or "name (restored).ext", "name (restored 2).ext"… when something already exists there.</summary>
    internal static string FreeName(string original, bool isDirectory)
    {
        if (IsAvailable(original)) return original;
        string folder = Path.GetDirectoryName(original)!;
        string name = isDirectory ? Path.GetFileName(original) : Path.GetFileNameWithoutExtension(original);
        string extension = isDirectory ? "" : Path.GetExtension(original);
        for (int n = 1; ; n++)
        {
            string candidate = Path.Join(folder, $"{name} (restored{(n == 1 ? "" : $" {n}")}){extension}");
            if (IsAvailable(candidate)) return candidate;
        }

        static bool IsAvailable(string path) => !(FastDirectory.Exists(path) ??
            throw new IOException($"Can't verify whether the restore destination exists: {path}"));
    }
}
