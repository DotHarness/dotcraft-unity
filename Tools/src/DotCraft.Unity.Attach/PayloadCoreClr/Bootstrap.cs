using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.Assemblies;

namespace DotCraft.Unity.CoreClrBootstrap
{
    public static class Entry
    {
        const int Starting = 100;
        const int Failed = 130;
        const int Inactive = 200;
        static readonly object Gate = new object();
        static Configuration configuration;
        static Action stopForReload;
        static bool queued, starting, observing, reloading, resumeRequested, failed;
        static uint bootstrapThread;
        static ulong epoch = 1;

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [UnmanagedCallersOnly]
        public static int Register(nint argument)
        {
            Configuration requested = null;
            try
            {
                requested = Configuration.Parse(Marshal.PtrToStringUni(argument));
                lock (Gate)
                {
                    if (configuration != null && !configuration.Matches(requested))
                        return unchecked((int)0x800700AA);
                    configuration ??= requested;
                    if (failed) return unchecked((int)0x80004005);
                    if (queued || starting || stopForReload != null) return 0;
                    bootstrapThread = GetCurrentThreadId();
                    if (reloading) resumeRequested = true;
                    else QueueStart();
                    return 0;
                }
            }
            catch (Exception error)
            {
                if (requested != null) WriteError(requested, error);
                return error.HResult;
            }
        }

        static void QueueStart()
        {
            queued = true;
            ChangeUpdate(add: true);
        }

        static void ChangeUpdate(bool add)
        {
            EditorApplication.CallbackFunction previous;
            do { previous = EditorApplication.update; }
            while (!ReferenceEquals(Interlocked.CompareExchange(ref EditorApplication.update,
                (EditorApplication.CallbackFunction)(add
                    ? Delegate.Combine(previous, (EditorApplication.CallbackFunction)StartOnUpdate)
                    : Delegate.Remove(previous, (EditorApplication.CallbackFunction)StartOnUpdate)), previous), previous));
        }

        static void StartOnUpdate()
        {
            ChangeUpdate(add: false);
            lock (Gate)
            {
                if (!queued) return;
                queued = false;
                if (reloading || failed) return;
                starting = true;
            }

            Action stop = null;
            try
            {
                WriteStage(Starting);
                if (!observing)
                {
                    ObserveCodeLoad();
                    observing = true;
                }
                BindNewtonsoft(configuration.Newtonsoft);
                var assembly = CurrentAssemblies.LoadFromPath(configuration.Bridge);
                if (AssemblyLoadContext.GetLoadContext(assembly) == AssemblyLoadContext.Default)
                    throw new InvalidOperationException("Unity did not load the Attach bridge into its project assembly context.");
                var type = assembly.GetType("DotCraft.Unity.Bridge", throwOnError: true);
                var start = type.GetMethod("StartCoreClr", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string), typeof(uint), typeof(uint), typeof(ulong) }, null);
                if (start == null || start.ReturnType != typeof(Action))
                    throw new MissingMethodException(type.FullName, "StartCoreClr");
                stop = (Action)start.Invoke(null, new object[] { configuration.Rendezvous, bootstrapThread, GetCurrentThreadId(), epoch });
                if (stop == null) throw new InvalidOperationException("The Attach bridge did not return a reload callback.");
                EditorApplication.quitting += StopOnQuit;
                AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
                WriteStage(0);
                lock (Gate) stopForReload = stop;
            }
            catch (Exception error)
            {
                try { stop?.Invoke(); }
                catch (Exception cleanupError) { error = new AggregateException(error, cleanupError); }
                Fail(error);
            }
            finally
            {
                lock (Gate) starting = false;
            }
        }

        static void BindNewtonsoft(string path)
        {
            var expected = AssemblyName.GetAssemblyName(path);
            var current = CurrentAssemblies.GetLoadedAssemblies()
                .Select(assembly => assembly.GetName())
                .Where(name => string.Equals(name.Name, expected.Name, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (current.Length == 0)
            {
                var loaded = CurrentAssemblies.LoadFromPath(path).GetName();
                if (string.Equals(loaded.FullName, expected.FullName, StringComparison.OrdinalIgnoreCase)) return;
            }
            else if (current.All(name => string.Equals(name.FullName, expected.FullName, StringComparison.OrdinalIgnoreCase))) return;
            throw new InvalidOperationException($"The current Unity assembly context cannot bind the Attach dependency {expected.FullName}.");
        }

        static void ObserveCodeLoad()
        {
            // Unity clears ordinary Editor callbacks on code-scope exit. The scope tracker retains callbacks owned by the Default ALC.
            var assembly = typeof(DelegateAutoCleanup).Assembly;
            var scope = assembly.GetType("Unity.Scripting.LifecycleManagement.CodeLoadedScope", throwOnError: true);
            var transition = assembly.GetType("Unity.Scripting.LifecycleManagement.ScopeTransitionType", throwOnError: true);
            var constructor = typeof(DelegateAutoCleanup).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(Action), typeof(Type), transition, typeof(string) }, null)
                ?? throw new MissingMethodException(typeof(DelegateAutoCleanup).FullName, ".ctor");
            constructor.Invoke(new object[] { (Action)BeforeReload, scope, Enum.Parse(transition, "Exiting"), "DotCraft Unity Attach" });
            constructor.Invoke(new object[] { (Action)AfterReload, scope, Enum.Parse(transition, "Entering"), "DotCraft Unity Attach" });
        }

        static void BeforeReload()
        {
            Action stop;
            lock (Gate)
            {
                if (reloading || failed) return;
                reloading = true;
                epoch++;
                if (queued)
                {
                    queued = false;
                    resumeRequested = true;
                    ChangeUpdate(add: false);
                }
                stop = stopForReload;
                stopForReload = null;
            }
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.quitting -= StopOnQuit;
            try { stop?.Invoke(); }
            catch (Exception error) { Fail(error); }
        }

        static void AfterReload()
        {
            lock (Gate)
            {
                if (!reloading || failed) return;
            }
            try
            {
                var hasLease = HasLiveLease(configuration.Rendezvous + ".leases");
                lock (Gate)
                {
                    reloading = false;
                    if (hasLease || resumeRequested)
                    {
                        resumeRequested = false;
                        WriteStage(Starting);
                        QueueStart();
                    }
                    else WriteStage(Inactive);
                }
            }
            catch (Exception error) { Fail(error); }
        }

        static void StopOnQuit()
        {
            Action stop;
            lock (Gate)
            {
                stop = stopForReload;
                stopForReload = null;
                failed = true;
            }
            try { stop?.Invoke(); }
            catch (Exception error) { WriteError(configuration, error); }
        }

        static bool HasLiveLease(string path)
        {
            if (!File.Exists(path)) return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            foreach (var lease in document.RootElement.EnumerateObject())
            {
                var value = lease.Value;
                if (!value.TryGetProperty("Pid", out var pid) || !pid.TryGetInt32(out var id)
                    || !value.TryGetProperty("StartUtc", out var start) || !start.TryGetDateTime(out var started)) continue;
                try
                {
                    using var process = Process.GetProcessById(id);
                    if (!process.HasExited && process.StartTime.ToUniversalTime() == started.ToUniversalTime()) return true;
                }
                catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is System.ComponentModel.Win32Exception) { }
            }
            return false;
        }

        static void WriteStage(int stage)
        {
            var path = configuration.Rendezvous + ".lifecycle";
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new { observer = true, epoch, stage }));
            File.Move(temporary, path, overwrite: true);
        }

        static void WriteError(Configuration current, Exception error)
        {
            try
            {
                File.WriteAllText(current.Rendezvous + ".error",
                    (error is TargetInvocationException && error.InnerException != null ? error.InnerException : error).ToString());
            }
            catch (Exception writeError) when (writeError is IOException || writeError is UnauthorizedAccessException || writeError is ArgumentException) { }
        }

        static void Fail(Exception error)
        {
            lock (Gate) failed = true;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.quitting -= StopOnQuit;
            WriteError(configuration, error);
            try { WriteStage(Failed); }
            catch (Exception writeError) when (writeError is IOException || writeError is UnauthorizedAccessException) { }
        }

        sealed class Configuration
        {
            public readonly string Bridge, Newtonsoft, Rendezvous;

            Configuration(string[] paths)
            {
                Bridge = paths[0];
                Newtonsoft = paths[1];
                Rendezvous = paths[2];
            }

            public static Configuration Parse(string value)
            {
                var paths = value?.Split('\n');
                if (paths == null || paths.Length != 3 || paths.Any(path => !Path.IsPathFullyQualified(path)))
                    throw new ArgumentException("Invalid CoreCLR Attach bootstrap paths.");
                return new Configuration(paths);
            }

            public bool Matches(Configuration other) =>
                string.Equals(Bridge, other.Bridge, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Newtonsoft, other.Newtonsoft, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Rendezvous, other.Rendezvous, StringComparison.OrdinalIgnoreCase);
        }
    }
}
