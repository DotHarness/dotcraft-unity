using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.Win32.SafeHandles;

namespace DotCraft.Unity;

internal sealed class SnippetReferenceCache : IDisposable
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(1);
    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private Timer? expiry;
    private string? generation;
    private bool disposed;

    public void SelectGeneration(string generation)
    {
        lock (gate)
        {
            if (this.generation == generation) return;
            Clear();
            this.generation = generation;
        }
    }

    public string Compile(string sourcePath, IEnumerable<string> references, string cache, string generation,
        AttachRuntime runtime, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            SelectGeneration(generation);

            if (expiry is null)
            {
                using (ExecutionContext.SuppressFlow())
                    expiry = new Timer(_ => Clear(), null, Timeout.Infinite, Timeout.Infinite);
            }
            try
            {
                var paths = TargetCompiler.ReferencePaths(references);
                foreach (var (path, entry) in entries)
                {
                    if (Array.BinarySearch(paths, path, StringComparer.Ordinal) >= 0) continue;
                    entries.Remove(path);
                    entry.Dispose();
                }
                var current = paths.Select(GetEntry).ToArray();
                return TargetCompiler.Emit(sourcePath, cache, "Snippet_", generation, runtime, false,
                    current.Select(entry => entry.Fingerprint), current.Select(entry => entry.Reference));
            }
            finally { expiry.Change(IdleTimeout, Timeout.InfiniteTimeSpan); }
        }
    }

    private Entry GetEntry(string path)
    {
        using var stream = File.OpenRead(path);
        var stamp = FileStamp.Read(stream);
        if (entries.TryGetValue(path, out var previous) && stamp.HasValue && previous.Stamp == stamp)
            return previous;

        var fingerprint = TargetCompiler.Fingerprint(path, stream);
        if (previous?.Fingerprint == fingerprint)
        {
            previous.Stamp = stamp;
            return previous;
        }

        previous?.Dispose();
        return entries[path] = new Entry(path, stamp, fingerprint);
    }

    public void Clear()
    {
        lock (gate)
        {
            expiry?.Dispose();
            expiry = null;
            foreach (var entry in entries.Values) entry.Dispose();
            entries.Clear();
            generation = null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            Clear();
        }
    }

    private sealed class Entry(string path, FileStamp? stamp, string fingerprint) : IDisposable
    {
        private AssemblyMetadata? metadata;
        private PortableExecutableReference? reference;
        public FileStamp? Stamp { get; set; } = stamp;
        public string Fingerprint { get; } = fingerprint;
        public PortableExecutableReference Reference => reference ??= Load();

        private PortableExecutableReference Load()
        {
            using var stream = File.OpenRead(path);
            if (Stamp is { } expected && FileStamp.Read(stream) != expected)
                throw new IOException($"Assembly changed while preparing snippet references: {path}");
            metadata = AssemblyMetadata.CreateFromStream(stream, PEStreamOptions.PrefetchMetadata);
            return metadata.GetReference(filePath: path);
        }

        public void Dispose() => metadata?.Dispose();
    }

    private readonly record struct FileStamp(long Created, long Written, long Changed, long Length)
    {
        public static FileStamp? Read(FileStream stream)
        {
            const int fileBasicInfo = 0;
            if (!OperatingSystem.IsWindows() ||
                !GetFileInformationByHandleEx(stream.SafeFileHandle, fileBasicInfo, out var info, Marshal.SizeOf<BasicInfo>()) ||
                info.ChangeTime == 0) return null;
            return new(info.CreationTime, info.LastWriteTime, info.ChangeTime, stream.Length);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
            public uint FileAttributes;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandleEx(
            SafeFileHandle file, int infoClass, out BasicInfo info, int size);
    }
}
