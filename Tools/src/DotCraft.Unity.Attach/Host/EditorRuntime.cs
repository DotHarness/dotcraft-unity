using System.Diagnostics;
using System.Security.Cryptography;

namespace DotCraft.Unity;

internal enum AttachRuntime { Mono, CoreClr }

internal static class EditorRuntime
{
    private const string CoreClrName = "coreclr.dll";
    private const string CoreLibName = "System.Private.CoreLib.dll";
    private const string UnityEditorModule = "UnityEditor.CoreModule.dll";
    private const string UnityEngineModule = "UnityEngine.CoreModule.dll";

    private const string A23EditorBuild = "7000.0.0a23_44b2333ec962";
    private const string A23CoreClr = "A20B4E8458F9495329798F352966D375DCD084AB2D02476743058CD3214496DF";
    private const string A23CoreLib = "088BFF6E63DC62DAF7CFD159CBEED2CA173732DEC423DEF02B7C616806DBDBA3";

    internal static AttachRuntime Detect(Process target)
    {
        try
        {
            var editor = target.MainModule?.FileName
                ?? throw Unsupported("The Unity Editor executable could not be identified.");
            return Detect(editor, NativeInjector.Modules(target));
        }
        catch (UnityTargetException) { throw; }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            throw Unsupported("The Unity Editor's loaded runtime could not be inspected.");
        }
    }

    internal static AttachRuntime Detect(string editor, IReadOnlyList<NativeInjector.Module> modules,
        Func<string, string, bool>? verifyCoreClr = null)
    {
        var mono = modules.Count(m => IsNamed(m, "mono-2.0-bdwgc.dll") || IsNamed(m, "mono-2.0-sgen.dll"));
        var core = modules.Where(m => IsNamed(m, CoreClrName)).ToArray();
        if (mono > 1 || core.Length > 1 || (mono != 0 && core.Length != 0))
            throw Unsupported("The Unity Editor's loaded scripting runtime is ambiguous.");
        if (mono == 1) return AttachRuntime.Mono;
        if (core.Length == 0)
            throw Unsupported("No supported Unity scripting runtime is loaded in the selected Editor.");

        var editorRoot = Path.GetDirectoryName(editor)!;
        var runtimePath = Path.Combine(editorRoot, "CoreCLR", "native", CoreClrName);
        var coreLibPath = Path.Combine(editorRoot, "CoreCLR", "lib", CoreLibName);
        if (!IsAt(core[0], runtimePath))
            throw Unsupported("The loaded CoreCLR module is not from the selected Unity Editor installation.");

        var verified = verifyCoreClr is null
            ? VerifyCoreClr(editor, runtimePath, coreLibPath)
            : verifyCoreClr(runtimePath, coreLibPath);
        if (!verified) throw Unsupported("This Unity CoreCLR build has not been verified for Attach.");

        var assemblyRoot = Path.Combine(editorRoot, "Data", "Managed", "UnityEngine");
        RequireLoaded(modules, CoreLibName, coreLibPath);
        RequireLoaded(modules, UnityEditorModule, Path.Combine(assemblyRoot, UnityEditorModule));
        RequireLoaded(modules, UnityEngineModule, Path.Combine(assemblyRoot, UnityEngineModule));
        return AttachRuntime.CoreClr;
    }

    private static bool VerifyCoreClr(string editor, string runtimePath, string coreLibPath)
    {
        try
        {
            if (FileVersionInfo.GetVersionInfo(editor).ProductVersion != A23EditorBuild) return false;
            using var runtime = File.OpenRead(runtimePath);
            using var coreLib = File.OpenRead(coreLibPath);
            return MatchesFingerprint(runtime, A23CoreClr) && MatchesFingerprint(coreLib, A23CoreLib);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool MatchesFingerprint(Stream stream, string expected) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expected, StringComparison.Ordinal);

    private static bool IsNamed(NativeInjector.Module module, string name) =>
        string.Equals(module.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsAt(NativeInjector.Module module, string path) =>
        string.Equals(module.Path, path, StringComparison.OrdinalIgnoreCase);

    private static void RequireLoaded(IReadOnlyList<NativeInjector.Module> modules, string name, string expectedPath)
    {
        var found = modules.Where(m => IsNamed(m, name)).ToArray();
        if (found.Length > 1 || (found.Length == 1 && !IsAt(found[0], expectedPath)))
            throw Unsupported($"The loaded {name} does not match the verified Unity Editor installation.");
        if (found.Length == 0)
            throw new UnityTargetException("UnityAttachRuntimeNotReady",
                $"The Unity CoreCLR Editor has not loaded {name} yet. Wait for it to finish starting before connecting.");
    }

    private static UnityTargetException Unsupported(string message) => new("UnityAttachRuntimeUnsupported", message);
}
