using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DotCraft.Unity;

internal static partial class AttachCleanup
{
    [GeneratedRegex(@"\A([1-9][0-9]*)-([1-9][0-9]*)\.json\.lock\z")]
    private static partial Regex SessionLock();

    [GeneratedRegex(@"\ASnippet_[0-9A-F]{64}\.dll\z")]
    private static partial Regex SnippetAssembly();

    internal static void Collect(string root, DateTime nowUtc)
    {
        var cutoff = nowUtc.AddDays(-1);
        var sessions = new DirectoryInfo(Path.Combine(root, "sessions"));
        var cache = new DirectoryInfo(Path.Combine(root, "cache"));
        try
        {
            if (!sessions.Exists || Redirected(sessions) || (cache.Exists && Redirected(cache))) return;
            foreach (var marker in sessions.EnumerateFiles("*.json.lock"))
            {
                try { CollectSession(root, marker, cutoff); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void CollectSession(string root, FileInfo marker, DateTime cutoff)
    {
        if (Redirected(marker) || marker.LastWriteTimeUtc > cutoff) return;
        var match = SessionLock().Match(marker.Name);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var pid)
            || !long.TryParse(match.Groups[2].Value, out var ticks) || ticks > cutoff.Ticks
            || !HasExited(pid, ticks)) return;

        var connection = marker.FullName[..^".lock".Length];
        var directory = new DirectoryInfo(AttachStorage.SnippetDirectory(root, connection));
        using (marker.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var name = Path.GetFileName(connection);
            var records = marker.Directory!.EnumerateFiles(name + "*")
                .Where(file => IsSessionSuffix(file.Name[name.Length..])).ToArray();
            if (records.Any(file => Redirected(file) || file.LastWriteTimeUtc > cutoff)) return;

            if (directory.Exists)
            {
                if (Redirected(directory)) return;
                var snippets = directory.EnumerateFiles().Where(file => SnippetAssembly().IsMatch(file.Name)).ToArray();
                if (snippets.Any(file => Redirected(file) || file.LastWriteTimeUtc > cutoff)) return;
                foreach (var snippet in snippets) snippet.Delete();
                if (!directory.EnumerateFileSystemInfos().Any()) directory.Delete();
            }

            foreach (var record in records) record.Delete();
        }
        marker.Delete();
    }

    private static bool IsSessionSuffix(string suffix) =>
        suffix is "" or ".tmp" or ".bootstrap" or ".error" or ".state" or ".state.tmp"
            or ".lifecycle" or ".lifecycle.tmp" or ".leases" or ".leases.tmp"
        || (suffix.StartsWith(".bootstrap.", StringComparison.Ordinal)
            && Guid.TryParseExact(suffix.AsSpan(".bootstrap.".Length), "N", out _));

    private static bool Redirected(FileSystemInfo entry) => (entry.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool HasExited(int pid, long ticks)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (process) return process.StartTime.ToUniversalTime().Ticks != ticks;
    }
}
