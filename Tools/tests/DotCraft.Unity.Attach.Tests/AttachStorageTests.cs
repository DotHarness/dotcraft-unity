using System.Diagnostics;
using DotCraft.Unity;
using Xunit;

public sealed class AttachStorageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("attach-home-").FullName;
    private readonly DateTime later = DateTime.UtcNow.AddDays(2);

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task DefaultClientUsesTheConfiguredHomeWithoutWritingOnDiscovery()
    {
        const string variable = "DOTCRAFT_UNITY_HOME";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, " ");
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "dotcraft-unity"), AttachStorage.DefaultRoot);

            Environment.SetEnvironmentVariable(variable, root);
            await using var client = UnityAttachService.CreateDefault();
            using var process = Process.GetCurrentProcess();
            client.PeekState(process.Id);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));

            var session = Session(process.Id, process.StartTime.ToUniversalTime());
            File.WriteAllText(session, """{"project":"test-project"}""");
            Assert.Equal("test-project", client.PeekState(process.Id)?.Project);
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Fact]
    public void ExpiredSessionReclaimsOnlyItsOwnGeneratedFiles()
    {
        var session = Session(int.MaxValue, DateTime.UtcNow);
        var snippet = Snippet(session);
        File.WriteAllText(session + ".state", "idle");
        var note = session + ".notes";
        var other = Path.Combine(Path.GetDirectoryName(snippet)!, "Snippet_custom.dll");
        File.WriteAllText(note, "keep");
        File.WriteAllText(other, "keep");

        AttachCleanup.Collect(root, later);

        Assert.False(File.Exists(snippet));
        Assert.False(File.Exists(session));
        Assert.False(File.Exists(session + ".state"));
        Assert.False(File.Exists(session + ".lock"));
        Assert.True(File.Exists(note));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task OldLiveSessionAndLockedPeerSurviveWhileReusedPidIsCollected()
    {
        using var process = Process.GetCurrentProcess();
        var start = process.StartTime.ToUniversalTime();
        var live = Session(process.Id, start);
        var liveSnippet = Snippet(live);
        var reused = Session(process.Id, start.AddDays(-1));
        var reusedSnippet = Snippet(reused);
        var peer = Session(int.MaxValue, start);
        var peerSnippet = Snippet(peer);
        using (await AttachStorage.Lock(peer, TestContext.Current.CancellationToken))
        {
            AttachCleanup.Collect(root, later);

            Assert.True(File.Exists(live));
            Assert.True(File.Exists(liveSnippet));
            Assert.True(File.Exists(peer));
            Assert.True(File.Exists(peerSnippet));
            Assert.False(File.Exists(reused));
            Assert.False(Directory.Exists(Path.GetDirectoryName(reusedSnippet)));
        }

        AttachCleanup.Collect(root, later);
        Assert.False(File.Exists(peer));
        Assert.False(File.Exists(peerSnippet));
    }

    [Fact]
    public void RecentActivityInEitherDirectoryProtectsTheWholeSession()
    {
        var session = Session(int.MaxValue, DateTime.UtcNow);
        var snippet = Snippet(session);
        var state = session + ".state";
        File.WriteAllText(state, "active");
        File.SetLastWriteTimeUtc(state, later.AddHours(-1));
        AttachCleanup.Collect(root, later);
        Assert.True(File.Exists(snippet));

        File.SetLastWriteTimeUtc(state, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(snippet, later.AddHours(-1));
        AttachCleanup.Collect(root, later);
        Assert.True(File.Exists(state));

        AttachCleanup.Collect(root, later.AddDays(1));
        Assert.False(File.Exists(state));
        Assert.False(File.Exists(snippet));
    }

    private string Session(int pid, DateTime start)
    {
        var path = AttachStorage.Connection(root, pid, start);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".lock", "");
        File.WriteAllText(path, "{}");
        return path;
    }

    private string Snippet(string session)
    {
        var directory = Directory.CreateDirectory(AttachStorage.SnippetDirectory(root, session));
        var path = Path.Combine(directory.FullName, "Snippet_" + new string('A', 64) + ".dll");
        File.WriteAllText(path, "compiled");
        return path;
    }
}
