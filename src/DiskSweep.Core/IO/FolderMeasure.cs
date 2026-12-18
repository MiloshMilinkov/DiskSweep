using DiskSweep.Core.Safety;

namespace DiskSweep.Core.IO;

/// <param name="NewestChangeUtc">
/// Newest creation or last-write time of the folder itself and everything inside it. Scanners store it as
/// <c>ScanItem.LastModifiedUtc</c>, and cleanup refuses a folder whose value has moved on since the scan.
/// </param>
public sealed record FolderStats(
    long TotalBytes,
    int FileCount,
    int FolderCount,
    int ExecutableCount,
    DateTime NewestChangeUtc,
    string? FirstReparsePoint,
    string? FirstCloudItem,
    string? FirstUnreadable,
    bool Truncated,
    string? FirstProtectedItem)
{
    public bool IsFullyReadable => FirstUnreadable is null && !Truncated;

    public string? MoveRefusal =>
        FirstReparsePoint is not null ? $"It contains a junction, symbolic link or other reparse point: {FirstReparsePoint}" :
        FirstCloudItem is not null ? $"It contains cloud files: {FirstCloudItem}" :
        FirstProtectedItem is not null ? $"It contains a protected item: {FirstProtectedItem}" :
        FirstUnreadable is not null ? $"Not everything inside can be read: {FirstUnreadable}" :
        Truncated ? "It's too large to re-check completely." : null;
}

/// <summary>Walks a folder tree without following links and summarises it.</summary>
public static class FolderMeasure
{
    public static FolderStats Measure(string root, CancellationToken token, int maxEntries = 250_000, Action<string>? onFile = null)
    {
        long bytes = 0;
        int files = 0, folders = 0, executables = 0, seen = 0;
        string? reparse = null, cloud = null, unreadable = null, protectedItem = null;

        // The folder's own times count too (renaming or emptying it changes its last-write time).
        var self = new DirectoryInfo(root);
        DateTime newest = self.Exists
            ? (self.CreationTimeUtc > self.LastWriteTimeUtc ? self.CreationTimeUtc : self.LastWriteTimeUtc)
            : DateTime.MinValue;
        bool truncated = false;

        var stack = new Stack<string>();
        stack.Push(root);
        var buffer = new List<FsEntry>(256);

        while (stack.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string dir = stack.Pop();
            if (FastDirectory.GetAttributes(dir, out _) is not { } attributes) { unreadable ??= dir; continue; }
            if (FileAttributeFlags.IsReparsePoint(attributes)) { reparse ??= dir; continue; }
            if (FileAttributeFlags.IsCloudManaged(attributes)) { cloud ??= dir; continue; }
            if (!FastDirectory.TryList(dir, buffer, out int error))
            {
                unreadable ??= $"{dir} ({FastDirectory.DescribeError(error)})";
                continue;
            }

            foreach (var e in buffer)
            {
                token.ThrowIfCancellationRequested();
                if (++seen > maxEntries) { truncated = true; break; }
                if (e.NewestChangeUtc > newest) newest = e.NewestChangeUtc;

                if (e.IsReparsePoint)
                {
                    reparse ??= $"{e.FullPath} ({FileAttributeFlags.DescribeReparseTag(e.ReparseTag)})";
                    continue; // never followed
                }
                if (e.IsCloudPlaceholder) { cloud ??= e.FullPath; continue; }
                if (SafetyGuard.ProtectedSegmentReason(e.Name) is not null)
                {
                    protectedItem ??= e.FullPath;
                    continue;
                }

                if (e.IsDirectory)
                {
                    folders++;
                    stack.Push(e.FullPath);
                }
                else
                {
                    files++;
                    bytes = checked(bytes + e.Size);
                    if (FileKinds.IsExecutable(e.Name)) executables++;
                    onFile?.Invoke(e.FullPath);
                }
            }
            if (truncated) break;
        }

        return new FolderStats(bytes, files, folders, executables, newest, reparse, cloud, unreadable, truncated, protectedItem);
    }
}
