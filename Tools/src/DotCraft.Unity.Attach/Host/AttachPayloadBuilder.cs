using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis.CSharp;

namespace DotCraft.Unity;

internal readonly record struct AttachPayloadFiles(string BridgePath, string? CoreClrEntryPath, string? NewtonsoftPath);

internal static class AttachPayloadBuilder
{
    internal const string DependencyResource = "DotCraft.Unity.CoreClr.Newtonsoft.Json.dll";
    private const string PayloadResources = "DotCraft.Unity.Payload.";
    private const string CoreClrBootstrapResources = "DotCraft.Unity.CoreClrBootstrap.";
    private static readonly Assembly Resources = typeof(AttachPayloadBuilder).Assembly;

    internal static AttachPayloadFiles Prepare(string editorDirectory, AttachRuntime runtime, string runtimeIdentity, string cacheRoot)
    {
        var data = Path.Combine(editorDirectory, "Data");
        var cache = Path.Combine(cacheRoot, "cache");
        var sources = Path.Combine(cacheRoot, "payload", runtimeIdentity, runtime.ToString());
        var bridgeSources = Path.Combine(sources, "bridge");

        if (runtime == AttachRuntime.Mono)
        {
            var mono = Path.Combine(data, "MonoBleedingEdge", "lib", "mono", "unityjit-win32");
            var version = FileVersionInfo.GetVersionInfo(Path.Combine(editorDirectory, "Unity.exe"));
            var entityIds = (version.FileMajorPart, version.FileMinorPart).CompareTo((6000, 7)) >= 0;
            var monoJson = MonoNewtonsoft(data, cacheRoot);
            var references = Directory.GetFiles(Path.Combine(data, "Managed", "UnityEngine"), "*.dll")
                .Concat(new[] { "mscorlib.dll", "System.dll", "System.Core.dll" }.Select(name => Path.Combine(mono, name)))
                .Append(monoJson)
                .Concat(Directory.GetFiles(Path.Combine(mono, "Facades"), "*.dll"));
            // Editors can prepare the same runtime concurrently with different JSON paths.
            bridgeSources = Path.Combine(sources, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(monoJson))));
            ExtractSources(bridgeSources, PayloadResources);
            WriteRuntimeIdentity(bridgeSources, runtimeIdentity, monoJson);
            return new(TargetCompiler.Compile(bridgeSources, references, cache, entityIds: entityIds), null, null);
        }

        var platformReferences = CoreClrReferencePack(editorDirectory);
        var unityModules = CoreClrUnityModules(editorDirectory);
        var json = ExtractNewtonsoft(cacheRoot);
        ExtractSources(bridgeSources, PayloadResources, excludedFile: "Entry.cs");
        WriteRuntimeIdentity(bridgeSources, runtimeIdentity);
        var bridge = TargetCompiler.Compile(bridgeSources,
            UniqueAssemblies(platformReferences.Concat(unityModules).Append(json)).Select(reference => reference.Path),
            cache, runtime: runtime);

        var bootstrapSources = Path.Combine(sources, "bootstrap");
        ExtractSources(bootstrapSources, CoreClrBootstrapResources);
        var entryReferences = platformReferences.Concat(unityModules.Where(path =>
            Path.GetFileName(path) is "UnityEditor.CoreModule.dll" or "UnityEngine.CoreModule.dll"))
            .Append(Path.Combine(data, "Managed", "Bootstrap", "Unity.Scripting.dll"));
        var entry = TargetCompiler.Compile(bootstrapSources, entryReferences, cache, "CoreClrBootstrap_", runtime: runtime);
        return new(bridge, entry, json);
    }

    internal static IEnumerable<string> SnippetReferences(
        string editorDirectory, AttachRuntime runtime, IEnumerable<string> liveReferences, string bridgePath)
    {
        var live = liveReferences.Where(path => IsSnippetReference(path, bridgePath));
        if (runtime == AttachRuntime.Mono) return live;

        var platformReferences = CoreClrReferencePack(editorDirectory);
        var coreClrLibrary = Path.Combine(editorDirectory, "CoreCLR", "lib");
        var sdkRuntimes = Path.Combine(editorDirectory, "Data", "DotNetSdk", "shared", "Microsoft.NETCore.App");
        var liveAndUnity = live
            .Where(path => File.Exists(path) && !IsUnder(path, coreClrLibrary) && !IsUnder(path, sdkRuntimes)
                && !Path.GetFileName(path).Equals("System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase))
            .Concat(CoreClrUnityModules(editorDirectory));

        var references = UniqueAssemblies(new[] { bridgePath }.Concat(platformReferences).Concat(liveAndUnity)).ToArray();
        if (!references.Any(reference => reference.Name.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase)))
            throw new UnityTargetException("UnityAttachDependencyMissing",
                "The Unity CoreCLR bridge did not report its loaded Newtonsoft.Json assembly.");
        return references.Select(reference => reference.Path);
    }

    private static bool IsSnippetReference(string path, string bridgePath)
    {
        var file = Path.GetFileName(path);
        return string.Equals(path, bridgePath, StringComparison.OrdinalIgnoreCase) ||
            (!file.StartsWith("Snippet_", StringComparison.OrdinalIgnoreCase)
                && !file.StartsWith("Attach_", StringComparison.OrdinalIgnoreCase)
                && !file.StartsWith("CoreClrBootstrap_", StringComparison.OrdinalIgnoreCase));
    }

    internal static string[] CoreClrReferencePack(string editorDirectory)
    {
        var packs = Path.Combine(editorDirectory, "Data", "DotNetSdk", "packs", "Microsoft.NETCore.App.Ref");
        if (Directory.Exists(packs))
        {
            var candidates = from path in Directory.EnumerateDirectories(packs)
                let version = Version.TryParse(Path.GetFileName(path), out var parsed) ? parsed : null
                where version?.Major == 10
                orderby version descending
                select Path.Combine(path, "ref", "net10.0");
            foreach (var candidate in candidates)
            {
                if (new[] { "System.Runtime.dll", "mscorlib.dll", "netstandard.dll" }
                    .All(name => File.Exists(Path.Combine(candidate, name))))
                    return Directory.GetFiles(candidate, "*.dll");
            }
        }

        throw new UnityTargetException("UnityAttachReferencePackMissing",
            "The selected Unity CoreCLR Editor does not contain its .NET 10 reference pack.");
    }

    private static string[] CoreClrUnityModules(string editorDirectory)
    {
        var path = Path.Combine(editorDirectory, "Data", "Managed", "UnityEngine");
        if (!File.Exists(Path.Combine(path, "UnityEditor.CoreModule.dll")) ||
            !File.Exists(Path.Combine(path, "UnityEngine.CoreModule.dll")))
            throw new UnityTargetException("UnityAttachReferencePackMissing",
                "The selected Unity CoreCLR Editor does not contain its Unity Editor and Engine modules.");

        return Directory.EnumerateFiles(path, "UnityEngine*.dll", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(path, "UnityEditor*.dll", SearchOption.TopDirectoryOnly))
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static bool IsUnder(string path, string directory) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<(string Path, string Name)> UniqueAssemblies(IEnumerable<string> paths)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (!visited.Add(path) || !File.Exists(path)) continue;
            string? name;
            try { name = AssemblyName.GetAssemblyName(path).Name; }
            catch (Exception error) when (error is BadImageFormatException or FileNotFoundException) { continue; }
            if (name is not null && names.Add(name)) yield return (path, name);
        }
    }

    private static void ExtractSources(string directory, string prefix, string? excludedFile = null)
    {
        var sources = Resources.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".cs", StringComparison.Ordinal)
                && name[prefix.Length..] != excludedFile).ToArray();
        if (sources.Length == 0)
            throw new UnityTargetException("UnityAttachDependencyMissing", "The Attach distribution has no managed sources for the selected runtime.");

        Directory.CreateDirectory(directory);
        foreach (var name in sources)
        {
            using var reader = new StreamReader(Resources.GetManifestResourceStream(name)!);
            AttachStorage.WriteSource(Path.Combine(directory, name[prefix.Length..]), reader.ReadToEnd());
        }
    }

    internal static string MonoNewtonsoft(string data, string cacheRoot)
    {
        var path = Path.Combine(data, "Managed", "Newtonsoft.Json.dll");
        return File.Exists(path) ? path : ExtractNewtonsoft(cacheRoot);
    }

    private static void WriteRuntimeIdentity(string directory, string identity, string? monoJson = null)
    {
        var value = SymbolDisplay.FormatLiteral(identity, quote: true);
        var version = SymbolDisplay.FormatLiteral(AttachStorage.ProductVersion, quote: true);
        var json = monoJson == null ? "null" : SymbolDisplay.FormatLiteral(monoJson, quote: true);
        AttachStorage.WriteSource(Path.Combine(directory, "RuntimeIdentity.cs"),
            $"namespace DotCraft.Unity {{ internal static class RuntimeIdentity {{ public const string Value = {value}; public const string Version = {version}; public const string MonoJson = {json}; }} }}");
    }

    internal static string ExtractNewtonsoft(string cacheRoot)
    {
        using var resource = Resources.GetManifestResourceStream(DependencyResource)
            ?? throw new UnityTargetException("UnityAttachDependencyMissing", "The Attach distribution has no Newtonsoft.Json asset.");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var directory = Path.Combine(cacheRoot, "dependencies", Convert.ToHexString(SHA256.HashData(bytes)));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Newtonsoft.Json.dll");
        if (File.Exists(path)) return path;

        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
        return path;
    }
}
