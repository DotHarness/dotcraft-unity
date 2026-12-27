using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using DotCraft.Unity;
using Xunit;

public sealed class TargetCompilerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("dotcraft-target-").FullName;

    [Fact]
    public void CompilerSelectsTheCoreClrProfileAndEmitsTheRequestedAssemblyIdentity()
    {
        var source = Path.Combine(root, "Probe.cs");
        File.WriteAllText(source, """
            public static class Probe {
            #if DOTCRAFT_CORECLR
                public const int Value = 2;
            #elif DOTCRAFT_ENTITY_ID
                public const int Value = 3;
            #else
                public const int Value = 1;
            #endif
            }
            """);
        var references = new[] { typeof(object).Assembly.Location };
        var mono = TargetCompiler.Compile(source, references, root);
        var monoEntity = TargetCompiler.Compile(source, references, root, entityIds: true);
        var coreClr = TargetCompiler.Compile(source, references, root, runtime: AttachRuntime.CoreClr);
        var bootstrap = TargetCompiler.Compile(source, references, root, "Bootstrap_", runtime: AttachRuntime.CoreClr);

        Assert.Equal(1, ReadMarker(mono));
        Assert.Equal(3, ReadMarker(monoEntity));
        Assert.Equal(2, ReadMarker(coreClr));
        Assert.Equal(Path.GetFileNameWithoutExtension(bootstrap), AssemblyName.GetAssemblyName(bootstrap).Name);
    }

    [Fact]
    public void CompilerCacheKeyIncludesTheReferenceBytes()
    {
        var source = Path.Combine(root, "Probe.cs");
        File.WriteAllText(source, "public static class Probe {}");
        var reference = CopyTo(root, typeof(object).Assembly.Location);
        var before = TargetCompiler.Compile(source, new[] { reference }, root);
        using (var file = File.Open(reference, FileMode.Append)) file.WriteByte(0);
        var after = TargetCompiler.Compile(source, new[] { reference }, root);

        Assert.NotEqual(before, after);
    }

    [Fact]
    public void SnippetsObserveReplacedAndRemovedReferences()
    {
        var core = typeof(object).Assembly.Location;
        var dependency = Path.Combine(root, "Library.cs");
        var library = Path.Combine(root, "Library.dll");
        var source = Path.Combine(root, "Probe.cs");
        File.WriteAllText(source, "public static class Probe { public const int Value = Library.Number; }");
        using var compiler = new SnippetReferenceCache();

        void Publish(int number)
        {
            File.WriteAllText(dependency, $"public static class Library {{ public const int Number = {number}; }}");
            File.Copy(TargetCompiler.Compile(dependency, [core], root), library, overwrite: true);
        }

        string Compile() => compiler.Compile(source, [core, library], root, "domain", AttachRuntime.CoreClr,
            TestContext.Current.CancellationToken);

        Publish(1);
        var timestamp = File.GetLastWriteTimeUtc(library);
        var size = new FileInfo(library).Length;
        Assert.Equal(1, ReadMarker(Compile()));

        Publish(2);
        File.SetLastWriteTimeUtc(library, timestamp);
        Assert.Equal(size, new FileInfo(library).Length);
        Assert.Equal(2, ReadMarker(Compile()));

        File.Delete(library);
        Assert.Contains("CS0103", Assert.Throws<InvalidOperationException>(() => Compile()).Message);
    }

    [Fact]
    public void CoreClrUsesTheNewestCompleteTargetRefPack()
    {
        CreateReferencePack("10.0.9");
        var latest = CreateReferencePack("10.0.11");
        CreateReferencePack("10.0.12", complete: false);
        CreateReferencePack("11.0.0");

        var references = AttachPayloadBuilder.CoreClrReferencePack(root);

        Assert.All(references, path => Assert.Equal(latest, Path.GetDirectoryName(path)));
        Assert.Contains(Path.Combine(latest, "System.Runtime.dll"), references);
    }

    [Fact]
    public void CoreClrRefPackMissingDoesNotUseTheHostSdk()
    {
        CreateReferencePack("10.0.11", complete: false);
        var error = Assert.Throws<UnityTargetException>(() => AttachPayloadBuilder.CoreClrReferencePack(root));

        Assert.Equal("UnityAttachReferencePackMissing", error.Code);
    }

    [Fact]
    public void CoreClrSnippetReferencesPreferCurrentBridgeTargetRefPackAndLoadedDependency()
    {
        var pack = CreateReferencePack("10.0.11");
        var runtime = Path.Combine(root, "CoreCLR", "lib");
        var implementation = CopyTo(runtime, typeof(object).Assembly.Location);
        var runtimeFacade = CopyTo(runtime, Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll"));
        var unityModules = Path.Combine(root, "Data", "Managed", "UnityEngine");
        var editor = CopyTo(unityModules, typeof(System.Text.Json.JsonDocument).Assembly.Location, "UnityEditor.CoreModule.dll");
        var engine = CopyTo(unityModules, typeof(System.Reflection.Metadata.MetadataReader).Assembly.Location, "UnityEngine.CoreModule.dll");
        var bridge = CopyTo(Path.Combine(root, "cache"), typeof(TargetCompilerTests).Assembly.Location, "Attach_current.dll");
        var staleBridge = CopyTo(Path.Combine(root, "stale"), typeof(System.Text.RegularExpressions.Regex).Assembly.Location, "Attach_stale.dll");
        var snippet = CopyTo(Path.Combine(root, "cache"), typeof(System.Xml.XmlDocument).Assembly.Location, "Snippet_stale.dll");
        var project = CopyTo(Path.Combine(root, "project"), typeof(AttachPayloadBuilder).Assembly.Location);
        var json = AttachPayloadBuilder.ExtractNewtonsoft(root);
        var loadedJson = CopyTo(Path.Combine(root, "project"), json, "LoadedJsonAlias.dll");

        var references = AttachPayloadBuilder.SnippetReferences(root, AttachRuntime.CoreClr,
            new[] { "", staleBridge, snippet, runtimeFacade, implementation, loadedJson, json, project }, bridge).ToArray();

        Assert.Contains(bridge, references);
        Assert.Contains(project, references);
        Assert.Contains(editor, references);
        Assert.Contains(engine, references);
        Assert.Contains(Path.Combine(pack, "System.Runtime.dll"), references);
        Assert.Contains(loadedJson, references);
        Assert.DoesNotContain(json, references);
        Assert.DoesNotContain(runtimeFacade, references);
        Assert.DoesNotContain(implementation, references);
        Assert.DoesNotContain(staleBridge, references);
        Assert.DoesNotContain(snippet, references);
    }

    [Fact]
    public void MonoSnippetReferencesDoNotRequireAnSdkAndExcludeOtherGenerations()
    {
        var bridge = Path.Combine(root, "Attach_current.dll");
        var unity = Path.Combine(root, "UnityEngine.CoreModule.dll");
        var stale = Path.Combine(root, "Attach_stale.dll");
        var snippet = Path.Combine(root, "Snippet_stale.dll");

        Assert.Equal(new[] { bridge, unity }, AttachPayloadBuilder.SnippetReferences(
            root, AttachRuntime.Mono, new[] { bridge, unity, stale, snippet }, bridge));
    }

    [Fact]
    public void MonoPrefersTheEditorJsonLibraryAndOtherwiseUsesTheBundledCopy()
    {
        var data = Path.Combine(root, "Data");
        var bundled = AttachPayloadBuilder.ExtractNewtonsoft(root);
        Assert.Equal(bundled, AttachPayloadBuilder.MonoNewtonsoft(data, root));

        var editorJson = CopyTo(Path.Combine(data, "Managed"), bundled);
        Assert.Equal(editorJson, AttachPayloadBuilder.MonoNewtonsoft(data, root));
    }

    [Fact]
    public void NewtonsoftAssetIsOfflineContentAddressedAndNotAHostBinding()
    {
        var host = typeof(AttachPayloadBuilder).Assembly;
        var path = AttachPayloadBuilder.ExtractNewtonsoft(root);

        Assert.Equal("Newtonsoft.Json", AssemblyName.GetAssemblyName(path).Name);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), Path.GetFileName(Path.GetDirectoryName(path)));
        Assert.Equal(path, AttachPayloadBuilder.ExtractNewtonsoft(root));
        Assert.DoesNotContain(host.GetReferencedAssemblies(), assembly => assembly.Name == "Newtonsoft.Json");
    }

    private string CreateReferencePack(string version, bool complete = true)
    {
        var referenceRoot = Path.Combine(root, "Data", "DotNetSdk", "packs", "Microsoft.NETCore.App.Ref", version, "ref", "net10.0");
        var runtimeRoot = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        foreach (var file in complete ? new[] { "System.Runtime.dll", "mscorlib.dll", "netstandard.dll" } : new[] { "System.Runtime.dll" })
            CopyTo(referenceRoot, Path.Combine(runtimeRoot, file));
        return referenceRoot;
    }

    private static string CopyTo(string directory, string from, string? filename = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, filename ?? Path.GetFileName(from));
        File.Copy(from, path);
        return path;
    }

    private static object? ReadMarker(string path)
    {
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var stream = File.OpenRead(path);
            return context.LoadFromStream(stream).GetType("Probe", throwOnError: true)!
                .GetField("Value")!.GetRawConstantValue();
        }
        finally { context.Unload(); }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
