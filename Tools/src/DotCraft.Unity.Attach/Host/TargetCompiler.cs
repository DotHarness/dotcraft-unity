using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Security.Cryptography;
using System.Text;

namespace DotCraft.Unity;

internal static class TargetCompiler
{
    public static string Compile(string sourcePath, IEnumerable<string> references, string cache, string prefix = "Attach_",
        string generation = "", AttachRuntime runtime = AttachRuntime.Mono, bool entityIds = false)
    {
        var paths = ReferencePaths(references);
        return Emit(sourcePath, cache, prefix, generation, runtime, entityIds,
            paths.Select(FingerprintReference), paths.Select(path => MetadataReference.CreateFromFile(path)));
    }

    internal static string[] ReferencePaths(IEnumerable<string> references) =>
        references.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();

    internal static string Emit(string sourcePath, string cache, string prefix, string generation,
        AttachRuntime runtime, bool entityIds, IEnumerable<string> fingerprints, IEnumerable<MetadataReference> references)
    {
        var sourcePaths = Directory.Exists(sourcePath)
            ? Directory.GetFiles(sourcePath, "*.cs").Order(StringComparer.Ordinal).ToArray()
            : new[] { sourcePath };
        var sources = sourcePaths.Select(File.ReadAllText).ToArray();
        var identity = $"CSharp9|Debug|{runtime}|{entityIds}|{prefix}|{generation}\n" +
            string.Join('\n', sources.Select(source => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))))) + "\n" +
            string.Join('\n', fingerprints);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        Directory.CreateDirectory(cache);
        var output = Path.Combine(cache, prefix + hash + ".dll");
        if (File.Exists(output)) return output;
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp9);
        if (runtime == AttachRuntime.CoreClr) parseOptions = parseOptions.WithPreprocessorSymbols("DOTCRAFT_CORECLR", "DOTCRAFT_ENTITY_ID");
        else if (entityIds) parseOptions = parseOptions.WithPreprocessorSymbols("DOTCRAFT_ENTITY_ID");
        var compilation = CSharpCompilation.Create(prefix + hash,
            sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, parseOptions, sourcePaths[index])),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        if (!result.Success) throw new InvalidOperationException(string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        var temporary = output + "." + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temporary, stream.ToArray());
        try { File.Move(temporary, output, false); }
        catch (IOException) when (File.Exists(output)) { File.Delete(temporary); }
        return output;
    }

    private static string FingerprintReference(string path)
    {
        using var reference = File.OpenRead(path);
        return Fingerprint(path, reference);
    }

    internal static string Fingerprint(string path, Stream reference) =>
        path + "|" + Convert.ToHexString(SHA256.HashData(reference));
}
