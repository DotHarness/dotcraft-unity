using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
#if !DOTCRAFT_CORECLR
using System.Runtime.InteropServices;
#endif
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using CompilationPipeline = UnityEditor.Compilation.CompilationPipeline;
using CompilerMessage = UnityEditor.Compilation.CompilerMessage;
using CompilerMessageType = UnityEditor.Compilation.CompilerMessageType;
using UnityEngine;

namespace DotCraft.Unity
{
    public static class Bridge
    {
#if DOTCRAFT_CORECLR
        public static Action StartCoreClr(string path, uint bootstrapThread, uint nativeMain, ulong epoch)
        {
            var generation = new BridgeGeneration(epoch);
            StartGeneration(generation, path, bootstrapThread, nativeMain);
            return generation.BeforeReload;
        }
#else
        static BridgeGeneration current;

        public static void Start(string path, uint bootstrapThread, uint nativeMain)
        {
            if (current?.IsActive == true) return;
            var generation = new BridgeGeneration();
            StartGeneration(generation, path, bootstrapThread, nativeMain);
            current = generation;
        }
#endif

        static void StartGeneration(BridgeGeneration generation, string path, uint bootstrapThread, uint nativeMain)
        {
            try { generation.Start(path, bootstrapThread, nativeMain); }
            catch { generation.Stop(); throw; }
        }
    }

    sealed partial class BridgeGeneration
    {
        sealed class Work
        {
            public JObject Request;
            public string State = "queued";
            public string Result;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim();
        }

        sealed class Execution
        {
            public string Id;
            public string AssemblyPath;
            public string EntryType;
            public JObject Args;
            public string State = "queued";
            public string Result;
            public string Error;
            public string ErrorCode;
            public Task<object> Task;
            public bool CancellationRequested;
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();
            public readonly ManualResetEventSlim Changed = new ManualResetEventSlim();
            public readonly DateTime StartedUtc = DateTime.UtcNow;
        }

        readonly object Sync = new object();
        readonly Queue<Work> Queue = new Queue<Work>();
        readonly Queue<Action> MainThreadActions = new Queue<Action>();
        readonly Dictionary<string, Work> Requests = new Dictionary<string, Work>();
        sealed class ClientLease { public int Pid; public DateTime StartUtc; }
        readonly Dictionary<string, ClientLease> Clients = new Dictionary<string, ClientLease>();
        string leasePath;
        double nextLeaseCheck;
#if DOTCRAFT_CORECLR
        readonly ulong epoch;

        public BridgeGeneration(ulong epoch) { this.epoch = epoch; }
        ulong GetDomainEpoch() => epoch;
#else
        [DllImport("DotCraft.Unity.Native.dll")] static extern void SetRecoveryEnabled(int enabled);
        [DllImport("DotCraft.Unity.Native.dll")] static extern ulong GetDomainEpoch();
        public bool IsActive => active;
#endif
        readonly Dictionary<string, Execution> Executions = new Dictionary<string, Execution>();
        readonly UnityContinuationScheduler Scheduler = new UnityContinuationScheduler(() => EditorApplication.timeSinceStartup);
        TcpListener listener;
        volatile bool active;
        string token, generation;
        int mainThread, activeExecutionCount;
        bool savedRunInBackground;
        string statePath, writtenState;
        JObject compile;
        bool compiling, reloading, statePending;
        readonly JsonSerializerSettings ResponseJson = new JsonSerializerSettings
        {
            Converters = { new UnityJsonConverter() }
        };

        public void Start(string path, uint bootstrapThread, uint nativeMain)
        {
            leasePath = path + ".leases";
            if (File.Exists(leasePath)) { try { foreach (var pair in JsonConvert.DeserializeObject<Dictionary<string, ClientLease>>(File.ReadAllText(leasePath))) Clients[pair.Key] = pair.Value; } catch { } }
            statePath = path + ".state";
            if (File.Exists(statePath)) { try { compile = JObject.Parse(File.ReadAllText(statePath))["compile"] as JObject; } catch { } }
            if (EditorApplication.isCompiling) BeginCompile();
            mainThread = Thread.CurrentThread.ManagedThreadId;
            token = Guid.NewGuid().ToString("N");
            generation = Guid.NewGuid().ToString("N");
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            active = true;
            EditorApplication.update += Pump;
#if !DOTCRAFT_CORECLR
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.quitting += Stop;
#endif
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorApplication.pauseStateChanged += OnPauseChanged;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyCompiled;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(new {
                protocol = AttachProtocol.Version, pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                startUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(),
                port = ((IPEndPoint)listener.LocalEndpoint).Port, token, generation,
                bridgeSession = generation, domainEpoch = GetDomainEpoch(), runtimeIdentity = RuntimeIdentity.Value, runtimeVersion = RuntimeIdentity.Version,
                project = Path.GetDirectoryName(Application.dataPath), version = Application.unityVersion,
                nativeMain, bootstrapThread, mainThread,
                context = SynchronizationContext.Current.GetType().FullName
            }));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporaryPath, path);
            PublishState();
            new Thread(Accept) { IsBackground = true }.Start();
        }

        string PlayMode()
        {
            return !EditorApplication.isPlaying ? "edit" : EditorApplication.isPaused ? "paused" : "playing";
        }

        int CompileSequence()
        {
            return compile == null ? 0 : (int?)compile["sequence"] ?? 0;
        }

        void BeginCompile()
        {
            compiling = true;
            compile = new JObject
            {
                ["sequence"] = CompileSequence() + 1,
                ["startedUtc"] = DateTime.UtcNow,
                ["finishedUtc"] = null,
                ["succeeded"] = null,
                ["errorCount"] = 0,
                ["warningCount"] = 0,
                ["errors"] = new JArray()
            };
        }

        void OnPlayModeChanged(PlayModeStateChange change) { PublishState(); }

        void OnPauseChanged(PauseState state) { PublishState(); }

        void OnCompilationStarted(object context)
        {
            BeginCompile();
            PublishState();
        }

        void OnAssemblyCompiled(string assembly, CompilerMessage[] messages)
        {
            if (!compiling) BeginCompile();
            var errors = (JArray)compile["errors"];
            foreach (var message in messages)
            {
                if (message.type == CompilerMessageType.Warning) compile["warningCount"] = (int)compile["warningCount"] + 1;
                if (message.type != CompilerMessageType.Error) continue;
                compile["errorCount"] = (int)compile["errorCount"] + 1;
                if (errors.Count < 20)
                    errors.Add(new JObject { ["file"] = message.file, ["line"] = message.line, ["column"] = message.column,
                        ["message"] = message.message != null && message.message.Length > 2000 ? message.message.Substring(0, 2000) : message.message });
            }
        }

        void OnCompilationFinished(object context)
        {
            if (!compiling) BeginCompile();
            compiling = false;
            compile["finishedUtc"] = DateTime.UtcNow;
            compile["succeeded"] = (int)compile["errorCount"] == 0;
            PublishState();
        }

        internal void BeforeReload()
        {
            if (!active) return;
            reloading = true;
            PublishState();
            Stop();
        }

        void PublishState()
        {
            if (!active) return;
            var state = JsonConvert.SerializeObject(new { generation, domainEpoch = GetDomainEpoch(), playMode = PlayMode(), compiling, reloading, compile });
            if (state == writtenState) { statePending = false; return; }
            try
            {
                var temporary = statePath + ".tmp";
                File.WriteAllText(temporary, state);
                if (File.Exists(statePath)) File.Replace(temporary, statePath, null);
                else File.Move(temporary, statePath);
                writtenState = state;
                statePending = false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { statePending = true; }
        }

        void Pump()
        {
            if (!active) return;
            if (statePending) PublishState();
            if (EditorApplication.timeSinceStartup >= nextLeaseCheck) { PruneClients(); nextLeaseCheck = EditorApplication.timeSinceStartup + 5; }
            Scheduler.Pump();

            Action[] actions;
            lock (Sync)
            {
                actions = MainThreadActions.ToArray();
                MainThreadActions.Clear();
            }
            foreach (var action in actions)
            {
                try { action(); }
                catch (Exception e) { Debug.LogException(e); }
            }
            PumpExecutionCompletions();

            Work work = null;
            lock (Sync)
            {
                if (Queue.Count > 0)
                {
                    work = Queue.Dequeue();
                    if (work.State == "queued") work.State = "running";
                }
            }
            if (work != null) CompleteWork(work);
            if (activeExecutionCount > 0) RequestPump();
        }

        void CompleteWork(Work work)
        {
            if (work.State != "running")
            {
                lock (Sync) Requests.Remove((string)work.Request["id"]);
                work.Done.Set();
                return;
            }
            try
            {
                if (Thread.CurrentThread.ManagedThreadId != mainThread) throw new InvalidOperationException("Main thread changed.");
                object result;
                switch ((string)work.Request["command"])
                {
                    case "metadata":
                        result = new { version = Application.unityVersion, project = Path.GetDirectoryName(Application.dataPath),
                            playing = EditorApplication.isPlaying, playMode = PlayMode(), compiling = EditorApplication.isCompiling,
                            updating = EditorApplication.isUpdating, debug = UnityEditor.Compilation.CompilationPipeline.codeOptimization.ToString(),
                            mainThread, generation, bridgeSession = generation, domainEpoch = GetDomainEpoch(), runtimeIdentity = RuntimeIdentity.Value, runtimeVersion = RuntimeIdentity.Version, asyncExecution = true,
                            bridge = TargetAssemblies.PathOf(typeof(Bridge).Assembly), references = TargetAssemblies.References() };
                        break;
                    case "lease": Clients[(string)work.Request["clientId"]] = new ClientLease { Pid = (int)work.Request["hostPid"], StartUtc = (DateTime)work.Request["hostStartUtc"] }; SaveClients(); result = new { attached = true }; break;
                    case "detach": Clients.Remove((string)work.Request["clientId"]); SaveClients(); result = new { detached = true }; break;
                    case "recompile":
                        result = new { sequence = CompileSequence(), domainEpoch = GetDomainEpoch() };
                        AssetDatabase.Refresh();
                        CompilationPipeline.RequestScriptCompilation();
                        break;
                    case "stop": result = "stopped"; Stop(); break;
                    default: throw new InvalidOperationException("Unknown command.");
                }
                work.Result = Serialize(new { state = "completed", generation, result });
            }
            catch (Exception e)
            {
                work.Result = Serialize(new { state = "failed", generation, error = (e.InnerException ?? e).ToString() });
            }
            finally { lock (Sync) { work.State = "completed"; work.Done.Set(); Requests.Remove((string)work.Request["id"]); } }
        }

        string Serialize(object value)
        {
            return JsonConvert.SerializeObject(value, ResponseJson);
        }

        void PruneClients()
        {
            foreach (var pair in Clients.ToArray())
            {
                try
                {
                    using (var process = System.Diagnostics.Process.GetProcessById(pair.Value.Pid))
                        if (!process.HasExited && process.StartTime.ToUniversalTime() == pair.Value.StartUtc) continue;
                }
                catch { }
                Clients.Remove(pair.Key);
            }
            SaveClients();
        }

        void SaveClients()
        {
#if DOTCRAFT_CORECLR
            var temporary = leasePath + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(Clients));
            if (File.Exists(leasePath)) File.Replace(temporary, leasePath, null);
            else File.Move(temporary, leasePath);
#else
            File.WriteAllText(leasePath, JsonConvert.SerializeObject(Clients));
            SetRecoveryEnabled(Clients.Count > 0 ? 1 : 0);
#endif
        }

        void RequestPump()
        {
            try { EditorApplication.QueuePlayerLoopUpdate(); }
            catch { }
        }

        public void Stop()
        {
            Execution[] pending;
            lock (Sync)
            {
                if (!active && listener == null) return;
                active = false;
                pending = Executions.Values.Where(execution => !IsTerminal(execution.State)).ToArray();
                foreach (var execution in pending)
                {
                    execution.State = "lost";
                    execution.CancellationRequested = true;
                    execution.Changed.Set();
                }
                foreach (var work in Queue) { work.State = "cancelled"; work.Done.Set(); }
                Requests.Clear();
                Executions.Clear();
                Queue.Clear();
                MainThreadActions.Clear();
            }
            EditorApplication.update -= Pump;
#if !DOTCRAFT_CORECLR
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.quitting -= Stop;
#endif
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            EditorApplication.pauseStateChanged -= OnPauseChanged;
            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished -= OnAssemblyCompiled;
            CompilationPipeline.compilationFinished -= OnCompilationFinished;
            StopTransport();
            foreach (var execution in pending)
            {
                try { execution.Cancellation.Cancel(); }
                catch (AggregateException error) { Debug.LogException(error); }
            }
            Scheduler.Invalidate();
            if (activeExecutionCount > 0)
            {
                activeExecutionCount = 0;
                Application.runInBackground = savedRunInBackground;
            }
        }
    }

}
