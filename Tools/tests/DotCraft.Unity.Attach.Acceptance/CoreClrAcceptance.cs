using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotCraft.Unity;

internal static class CoreClrAcceptance
{
    private const string Thread = "coreclr-acceptance";
    private const string Fixture = "Assets/Editor/DotCraftAttachFixture.cs";

    public static async Task Run(UnityAttachService client, int pid, string project, string evidencePath, bool reload)
    {
        using var editor = Process.GetProcessById(pid);
        var started = editor.StartTime;
        var evidence = new JsonObject
        {
            ["pid"] = pid,
            ["editorStartedUtc"] = started.ToUniversalTime(),
            ["scenario"] = reload ? "coreclr" : "coreclr-smoke",
            ["attachAssemblySha256"] = Hash(typeof(UnityAttachService).Assembly.Location)
        };
        var original = Snapshot(project);
        try
        {
            var connected = await client.Connect(Thread, pid);
            var metadata = connected["result"]!;
            Require(string.Equals(Path.GetFullPath(metadata["project"]!.GetValue<string>()),
                project, StringComparison.OrdinalIgnoreCase), "The selected Editor does not own the isolated project.");
            evidence["version"] = metadata["version"]!.DeepClone();
            evidence["runtimeIdentity"] = metadata["runtimeIdentity"]!.DeepClone();

            var first = await Execute(client, """
                using System.Runtime.Loader;
                var main = typeof(UnityEngine.Object).GetMethod("CurrentThreadIsMainThread",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                var before = System.Threading.Thread.CurrentThread.ManagedThreadId;
                await ctx.WaitFrame();
                return new
                {
                    main = (bool)main.Invoke(null, null),
                    before,
                    after = System.Threading.Thread.CurrentThread.ManagedThreadId,
                    core = typeof(object).Assembly.GetName().Name,
                    alc = AssemblyLoadContext.GetLoadContext(System.Reflection.Assembly.GetExecutingAssembly()).Name,
                    fixture = DotCraftAttachFixture.Value + (int)Args["offset"],
                    asset = AssetDatabase.LoadAssetAtPath<MonoScript>(Args["asset"].ToString())
                };
                """, new JsonObject { ["offset"] = 3, ["asset"] = Fixture });
            Require(first["core"]!.GetValue<string>() == "System.Private.CoreLib" && first["main"]!.GetValue<bool>()
                && first["before"]!.GetValue<int>() == first["after"]!.GetValue<int>()
                && first["after"]!.GetValue<int>() == metadata["mainThread"]!.GetValue<int>(),
                "CoreCLR did not execute and resume on the Editor main thread.");
            Require(first["alc"]!.GetValue<string>().StartsWith("User #", StringComparison.Ordinal)
                && first["fixture"]!.GetValue<int>() == 47, "The snippet did not resolve the current User ALC and fixture type.");
            Require(first["asset"]?["assetPath"]?.GetValue<string>() == Fixture
                && ulong.TryParse(first["asset"]?["entityId"]?.GetValue<string>(), out _), "Expected a lossless EntityId for a live Unity object.");
            evidence["firstExecution"] = first.DeepClone();

            var cancellable = await client.Execute(Thread, "await ctx.WaitSeconds(60); return true;", null, true, 0);
            var cancelled = await client.Wait(Thread, Id(cancellable), 5_000, terminate: true);
            Require(cancelled["state"]?.GetValue<string>() == "cancelled", "Cooperative cancellation did not complete.");
            evidence["cancelled"] = true;
            evidence["initialProjectInputsUnchanged"] = original.SequenceEqual(Snapshot(project));
            Require(evidence["initialProjectInputsUnchanged"]!.GetValue<bool>(), "First attach modified project inputs.");

            if (reload) await TestReload(client, pid, project, evidence);

            await using var peer = UnityAttachService.CreateDefault();
            await peer.Connect(Thread, pid);
            await client.Disconnect(Thread);
            Require((await Execute(peer, "return 109;")).GetValue<int>() == 109, "Detaching one client affected its peer.");
            await peer.Disconnect(Thread);
            var connection = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DotCraft.Unity", "attach", "sessions", $"{pid}-{started.ToUniversalTime().Ticks}.json");
            var leases = JsonNode.Parse(File.ReadAllText(connection + ".leases"))!.AsObject();
            Require(leases.Count == 0, "The final client lease was not released.");
            evidence["multipleClientsAndFinalLease"] = true;
            editor.Refresh();
            Require(!editor.HasExited && editor.StartTime == started, "The acceptance Editor restarted or exited.");
            evidence["sameProcess"] = true;
            evidence["passed"] = true;
        }
        catch (Exception error)
        {
            evidence["passed"] = false;
            evidence["error"] = error.ToString();
            throw;
        }
        finally
        {
            evidence["finishedUtc"] = DateTime.UtcNow;
            Directory.CreateDirectory(Path.GetDirectoryName(evidencePath)!);
            File.WriteAllText(evidencePath, evidence.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(evidence);
        }
    }

    private static async Task TestReload(UnityAttachService client, int pid, string project, JsonObject evidence)
    {
        var fixture = Path.Combine(project, Fixture);
        var source = await File.ReadAllBytesAsync(fixture);
        var broken = Path.Combine(project, "Assets", "Editor", "DotCraftAttachBroken_" + Guid.NewGuid().ToString("N") + ".cs");
        var initial = await client.Status(Thread);
        var generation = Generation(initial);
        var key = "dotcraft-acceptance-" + Guid.NewGuid().ToString("N");
        var args = new JsonObject { ["key"] = key };
        try
        {
            await File.WriteAllTextAsync(broken, "public class BrokenCode { public missing identifier; }");
            var failure = await client.Recompile(Thread, 120_000);
            evidence["compilerFailure"] = failure.DeepClone();
            Require(failure["succeeded"]?.GetValue<bool>() == false && failure["errors"]?.AsArray().Count > 0,
                "The requested compilation did not report its errors.");
            Require(Generation(await client.Status(Thread)) == generation, "Compilation failure replaced the current generation.");
            File.Delete(broken);
            File.Delete(broken + ".meta");

            var running = await client.Execute(Thread, """
                var key = Args["key"].ToString();
                SessionState.SetInt(key, SessionState.GetInt(key, 0) + 1);
                await ctx.WaitSeconds(120);
                return true;
                """, args, true, 1_000);
            Require(running["state"]?.GetValue<string>() == "running", "The reload test did not start a running execution.");
            var executionId = Id(running);
            await File.WriteAllTextAsync(fixture, FixtureSource(45));
            var first = await RequireReload(45, generation);
            evidence["firstReload"] = first.DeepClone();
            Require((await client.Wait(Thread, executionId, 0, false))["state"]?.GetValue<string>() == "lost",
                "The old execution handle survived Code Reload.");
            var count = await Execute(client, "return SessionState.GetInt(Args[\"key\"].ToString(), 0);", args);
            Require(count.GetValue<int>() == 1, "The old execution was replayed or did not run.");
            evidence["oldHandleLostWithoutReplay"] = true;

            await File.WriteAllTextAsync(fixture, FixtureSource(46));
            evidence["secondReload"] = await RequireReload(46, first["generation"]!.GetValue<string>());
            var stable = Generation(await client.Status(Thread));
            await VerifyPlayModeWithoutReload(client, stable);
            evidence["noReloadPlayModeStable"] = true;
        }
        finally
        {
            File.Delete(broken);
            File.Delete(broken + ".meta");
            await File.WriteAllBytesAsync(fixture, source);
            try
            {
                var cleaned = await client.Recompile(Thread, 120_000);
                if (cleaned["succeeded"]?.GetValue<bool>() != true)
                    evidence["cleanupError"] = cleaned.ToJsonString();
            }
            catch (Exception error) { evidence["cleanupError"] = error.Message; }
        }

        async Task<JsonObject> RequireReload(int expected, string oldGeneration)
        {
            var compiled = await client.Recompile(Thread, 120_000);
            if (compiled["succeeded"]?.GetValue<bool>() != true || compiled["domainReloaded"]?.GetValue<bool>() != true)
                throw new InvalidOperationException("Expected compilation and Code Reload recovery: " + compiled.ToJsonString());
            var connected = await client.Connect(Thread, pid);
            Require(Generation(connected) != oldGeneration, "A Code Reload did not replace the bridge generation.");
            Require((await Execute(client, "return DotCraftAttachFixture.Value;")).GetValue<int>() == expected,
                "The new generation did not load the updated fixture.");
            return new JsonObject { ["generation"] = Generation(connected), ["epoch"] = connected["result"]!["domainEpoch"]!.DeepClone(),
                ["value"] = expected, ["compilation"] = compiled.DeepClone() };
        }
    }

    private static async Task VerifyPlayModeWithoutReload(UnityAttachService client, string generation)
    {
        var settings = await Execute(client, "return new { enabled = EditorSettings.enterPlayModeOptionsEnabled, options = (int)EditorSettings.enterPlayModeOptions };");
        try
        {
            await Execute(client, """
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload | EnterPlayModeOptions.DisableSceneReload;
                EditorApplication.isPlaying = true;
                return true;
                """);
            await WaitForPlayMode(true);
            await Execute(client, "EditorApplication.isPlaying = false; return true;");
            await WaitForPlayMode(false);
        }
        finally
        {
            await Execute(client, """
                EditorApplication.isPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = (bool)Args["enabled"];
                EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)(int)Args["options"];
                return true;
                """, settings.AsObject());
        }

        async Task WaitForPlayMode(bool playing)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var status = await client.Status(Thread);
                Require(Generation(status) == generation, "Play Mode without Code Reload replaced the bridge generation.");
                if (status["result"]?["playing"]?.GetValue<bool>() == playing) return;
                await Task.Delay(200, deadline.Token);
            }
        }
    }

    private static string FixtureSource(int value) => $"public static class DotCraftAttachFixture {{ public static int Value => {value}; public static int Revision{value}() => {value}; }}";
    private static string Id(JsonObject execution) => execution["executionId"]!.GetValue<string>();
    private static string Generation(JsonObject metadata) => metadata["generation"]!.GetValue<string>();

    private static async Task<JsonNode> Execute(UnityAttachService client, string code, JsonObject? args = null)
    {
        var response = await client.Execute(Thread, code, args, false, 1_000);
        if (response["state"]?.GetValue<string>() != "completed")
            throw new InvalidOperationException("Acceptance execution failed: " + response.ToJsonString());
        return response["result"]!;
    }

    private static string[] Snapshot(string project) => new[] { "Assets", "Packages", "ProjectSettings" }
        .SelectMany(dir => Directory.EnumerateFiles(Path.Combine(project, dir), "*", SearchOption.AllDirectories))
        .Order(StringComparer.Ordinal).Select(file => $"{Path.GetRelativePath(project, file)} {Hash(file)}").ToArray();
    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
