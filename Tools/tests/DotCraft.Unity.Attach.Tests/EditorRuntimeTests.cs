using System.Diagnostics;
using DotCraft.Unity;
using Xunit;

public sealed class EditorRuntimeTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "example-editor");
    private static string Editor => Path.Combine(Root, "Unity.exe");
    private static string NativeCoreClr => Path.Combine("CoreCLR", "native", "coreclr.dll");
    private static string CoreLib => Path.Combine("CoreCLR", "lib", "System.Private.CoreLib.dll");

    [Theory]
    [InlineData("mono-2.0-bdwgc.dll")]
    [InlineData("mono-2.0-sgen.dll")]
    public void MonoIsSelectedFromLoadedRuntime(string name)
    {
        Assert.Equal(AttachRuntime.Mono, EditorRuntime.Detect(Editor, [Module(name)]));
    }

    [Fact]
    public void UnknownOrAmbiguousRuntimeIsUnsupported()
    {
        AssertUnsupported([Module("Unity.dll")]);
        AssertUnsupported([Module("mono-2.0-bdwgc.dll"), Module("mono-2.0-sgen.dll")]);
        AssertUnsupported([Module("mono-2.0-bdwgc.dll"), Module(NativeCoreClr)]);
        AssertUnsupported([Module(NativeCoreClr), Module("coreclr.dll")]);
    }

    [Fact]
    public void VerifiedCoreClrRequiresCurrentEditorModules()
    {
        var modules = CoreModules();
        Assert.Equal(AttachRuntime.CoreClr, EditorRuntime.Detect(Editor, modules, Verify));
        foreach (var missing in modules.Skip(1))
        {
            var error = Assert.Throws<UnityTargetException>(() =>
                EditorRuntime.Detect(Editor, modules.Where(module => module != missing).ToArray(), Verify));
            Assert.Equal("UnityAttachRuntimeNotReady", error.Code);
        }

        static bool Verify(string runtime, string coreLib)
        {
            Assert.Equal(Path.Combine(Root, NativeCoreClr), runtime);
            Assert.Equal(Path.Combine(Root, CoreLib), coreLib);
            return true;
        }
    }

    [Fact]
    public void CoreClrFromAnotherInstallOrUnverifiedBuildIsRejected()
    {
        AssertUnsupported([Module("coreclr.dll"), .. CoreModules().Skip(1)]);
        AssertUnsupported(CoreModules(), (_, _) => false);
        AssertUnsupported([.. CoreModules().Take(3), Module("UnityEngine.CoreModule.dll")], (_, _) => true);
    }

    [Fact]
    public void ChangedTargetIdentityIsRejectedBeforeBootstrap()
    {
        using var process = Process.GetCurrentProcess();
        var directory = Directory.CreateTempSubdirectory("attach-runtime-");
        try
        {
            var attempt = new AttachAttempt(process.Id, Path.Combine(directory.FullName, "startup.bootstrap"));
            var native = AttachStorage.ExtractNative(directory.FullName);
            var staleStart = process.StartTime.ToUniversalTime().AddSeconds(-1);
            var error = Assert.Throws<UnityTargetException>(() =>
                NativeInjector.Inject(process.Id, native, native, Path.Combine(directory.FullName, "connection"),
                    attempt, expectedStartedUtc: staleStart));
            Assert.Equal("UnityTargetUnavailable", error.Code);
            Assert.True(attempt.RetrySafe);
            Assert.False(File.Exists(Path.Combine(directory.FullName, "startup.bootstrap")));
        }
        finally { directory.Delete(true); }
    }

    private static void AssertUnsupported(NativeInjector.Module[] modules, Func<string, string, bool>? verify = null) =>
        Assert.Equal("UnityAttachRuntimeUnsupported",
            Assert.Throws<UnityTargetException>(() => EditorRuntime.Detect(Editor, modules, verify)).Code);

    private static NativeInjector.Module Module(string relativePath) =>
        new(Path.GetFileName(relativePath), Path.Combine(Root, relativePath), 0, 0);

    private static NativeInjector.Module[] CoreModules() => [
        Module(NativeCoreClr),
        Module(CoreLib),
        Module(Path.Combine("Data", "Managed", "UnityEngine", "UnityEditor.CoreModule.dll")),
        Module(Path.Combine("Data", "Managed", "UnityEngine", "UnityEngine.CoreModule.dll"))
    ];
}
