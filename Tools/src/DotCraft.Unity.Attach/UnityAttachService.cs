using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DotCraft.Unity;

public sealed class UnityAttachService(string cacheRoot, string nativeBootstrapPath) : IAsyncDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(60);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<TargetIdentity, SnippetReferenceCache> owned = new();
    private readonly ConcurrentDictionary<string, TargetIdentity> selected = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ExecutionHandle> executions = new(StringComparer.Ordinal);
    private readonly EditorStateFiles stateFiles = new();
    private readonly string clientId = Guid.NewGuid().ToString("N");
    private bool disposed;
    private readonly Dictionary<AttachRuntime, string> runtimeIdentities = new();
    private string? extractedNative;
    private string CacheRoot => resolvedCacheRoot ?? cacheRoot;
    private string? resolvedCacheRoot;
    private DateTime nextCleanupUtc;
    private string NativeBootstrapPath => extractedNative ??=
        string.IsNullOrEmpty(nativeBootstrapPath) ? AttachStorage.ExtractNative(CacheRoot) : nativeBootstrapPath;
    private string RuntimeIdentity(AttachRuntime runtime)
    {
        if (!runtimeIdentities.TryGetValue(runtime, out var identity))
            runtimeIdentities.Add(runtime, identity = AttachStorage.RuntimeIdentity(NativeBootstrapPath, runtime));
        return identity;
    }

    /// <summary>Creates an Attach client using the shared per-user rendezvous.</summary>
    public static UnityAttachService CreateDefault() => new(AttachStorage.DefaultRoot, "");

    /// <summary>Lists running local Unity Editors without attaching.</summary>
    public object List()
    {
        var targets = new List<object>();
        foreach (var process in Process.GetProcessesByName("Unity"))
        {
            using (process)
            {
                try
                {
                    targets.Add(new { pid = process.Id, startedUtc = process.StartTime.ToUniversalTime(),
                        editor = process.MainModule?.FileName,
                        project = AttachStorage.Project(Connection(process.Id)) ?? EditorDiscovery.Inspect(process).Project });
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) { }
            }
        }
        return targets;
    }

    private string Connection(int pid) => AttachStorage.Connection(CacheRoot, pid);

    /// <summary>Attaches or restores the bridge without replaying an execution.</summary>
    public async Task<JsonObject> Connect(string threadId, int? requestedPid, CancellationToken cancellationToken = default) =>
        (await ConnectTarget(threadId, requestedPid, cancellationToken)).Metadata;

    private async Task<(JsonObject Metadata, AttachRuntime Runtime, string EditorDirectory)> ConnectTarget(
        string threadId, int? requestedPid, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        AttachAttempt? attempt = null;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            TargetIdentity? bound = requestedPid is null ? RequireTarget(threadId) : null;
            var pid = requestedPid ?? bound!.Value.Pid;
            using var target = GetUnityProcess(pid);
            var identity = new TargetIdentity(pid, target.StartTime.ToUniversalTime());
            if (bound is { } selection && selection != identity)
                throw new UnityTargetException("UnityTargetUnavailable", "The selected Unity Editor process changed.");
            attempt = new AttachAttempt(pid);
            attempt.Step("target-runtime");
            var discovery = EditorDiscovery.Inspect(target);
            if (discovery.IsImportWorker)
                throw new UnityTargetException("UnityTargetUnavailable", "The selected process is a Unity asset import worker, not the Editor.");
            var runtime = EditorRuntime.Detect(target);
            var editorDirectory = Path.GetDirectoryName(target.MainModule!.FileName)!;
            attempt.Step("resolve-paths", new { runtime = runtime.ToString() });
            resolvedCacheRoot ??= AttachStorage.ResolveRoot(cacheRoot, attempt);
            var path = AttachStorage.Connection(CacheRoot, pid, identity.StartedUtc);
            if (runtime == AttachRuntime.Mono)
            {
                AttachStorage.ValidateMonoPath(path, "session and temporary state", ".bootstrap".Length + 33);
                var snippets = AttachStorage.SnippetDirectory(CacheRoot, path);
                AttachStorage.ValidateMonoPath(Path.Combine(snippets, "Snippet_" + new string('0', 64) + ".dll"), "compiled assembly");
            }
            var logicalConnection = AttachStorage.Connection(cacheRoot, pid, identity.StartedUtc);
            AttachStorage.CheckStateAliases(logicalConnection, path, attempt);
            var now = DateTime.UtcNow;
            if (now >= nextCleanupUtc)
            {
                nextCleanupUtc = now.AddHours(1);
                AttachCleanup.Collect(CacheRoot, now);
            }
            using var processLock = await AttachStorage.Lock(path, cancellationToken);
            var journal = path + ".bootstrap";
            attempt.SetJournal(journal);
            attempt.Step("connect");
            var runtimeIdentity = RuntimeIdentity(runtime);
            var lifecyclePath = path + ".lifecycle";

            async Task<(JsonObject, AttachRuntime, string)> WaitForConnection() =>
                (await WaitForHandshake(threadId, identity, target, path, journal, runtimeIdentity,
                    discovery.Project, runtime, cancellationToken), runtime, editorDirectory);

            if (File.Exists(path))
            {
                ValidateRendezvous(path, identity, runtimeIdentity);
                var probe = await BridgeClient.ProbeMetadata(path, cancellationToken);
                if (probe.State == BridgeState.Ready)
                {
                    var current = probe.Metadata!;
                    ValidateBridge(current, runtimeIdentity, discovery.Project);
                    if (await TryRecordSelection(threadId, identity, path, current, cancellationToken))
                    {
                        if (File.Exists(journal)) File.Delete(journal);
                        return (current, runtime, editorDirectory);
                    }
                    attempt.Step("recovery-handshake");
                    return await WaitForConnection();
                }
                if (probe.State == BridgeState.Busy)
                {
                    attempt.Step("busy-handshake");
                    try { return await WaitForConnection(); }
                    catch (UnityTargetException e) when (e.Code == "UnityAttachHandshakeTimeout")
                    {
                        throw new UnityTargetException("UnityEditorBusy", "The Unity bridge is running, but the Editor main thread stayed busy for 60 seconds. No bootstrap was sent; retry when the Editor is idle.");
                    }
                }
            }
            if (File.Exists(lifecyclePath) && ReadState(identity).Lifecycle?.Stage != 200)
            {
                attempt.Step("recovery-handshake");
                return await WaitForConnection();
            }
            if (File.Exists(journal))
            {
                if (AttachAttempt.CanRetry(JsonNode.Parse(File.ReadAllText(journal)))) File.Delete(journal);
                else if (runtime == AttachRuntime.CoreClr)
                {
                    attempt.Step("prior-bootstrap-handshake");
                    try { return await WaitForConnection(); }
                    catch (UnityTargetException e) when (e.Code == "UnityAttachHandshakeTimeout")
                    {
                        throw new UnityTargetException("UnityAttachOutcomeUnknown", "The prior CoreCLR bootstrap did not complete its handshake. No new bootstrap was sent.");
                    }
                }
                else throw new UnityTargetException("UnityAttachOutcomeUnknown", "Bootstrap outcome is unknown. No new bootstrap was sent; wait for its handshake or restart the isolated test session.");
            }

            attempt.Step("prepare-payload");
            var payload = AttachPayloadBuilder.Prepare(editorDirectory, runtime, runtimeIdentity, CacheRoot);
            CoreClrBootstrapPaths? coreClr = runtime == AttachRuntime.CoreClr
                ? new(payload.CoreClrEntryPath!, payload.NewtonsoftPath!) : null;
            cancellationToken.ThrowIfCancellationRequested();
            NativeInjector.Inject(pid, NativeBootstrapPath, payload.BridgePath, path, attempt, identity.StartedUtc, coreClr);
            attempt.Step("handshake");
            var connected = await WaitForConnection();
            attempt.Step("connected");
            return connected;
        }
        catch (Exception error)
        {
            attempt?.Failed(error);
            if (attempt != null && error is not OperationCanceledException)
                throw attempt.DescribeFailure(error);
            throw;
        }
        finally { gate.Release(); }
    }

    /// <summary>Reads live connection metadata without reconnecting.</summary>
    public Task<JsonObject> Status(string threadId)
    {
        var target = RequireTarget(threadId);
        return BridgeClient.Call(AttachStorage.Connection(CacheRoot, target.Pid, target.StartedUtc), "metadata");
    }

    /// <summary>Reads the selected Editor's published state from local files without contacting it.</summary>
    public UnityEditorState? GetEditorState(string threadId) =>
        selected.TryGetValue(threadId, out var target) ? ReadState(target) : null;

    /// <summary>Reads an Editor's published state from local files without selecting or contacting it.</summary>
    public UnityEditorState? PeekState(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var startedUtc = process.StartTime.ToUniversalTime();
            return stateFiles.Read(AttachStorage.Connection(CacheRoot, pid, startedUtc), pid, startedUtc, !process.HasExited);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Imports changed assets and requests one script compilation, then waits for its outcome without replaying it.</summary>
    public async Task<JsonObject> Recompile(string threadId, int yieldTimeMs, CancellationToken cancellationToken = default)
    {
        var target = RequireTarget(threadId);
        await Connect(threadId, null, cancellationToken);
        var connection = AttachStorage.Connection(CacheRoot, target.Pid, target.StartedUtc);
        var before = ReadState(target).Bridge;
        JsonObject response;
        try { response = await BridgeClient.Call(connection, "recompile", cancellationToken: cancellationToken); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or TimeoutException)
        {
            return new JsonObject { ["state"] = "unknown" };
        }

        int sequence;
        ulong domainEpoch;
        switch (response["state"]?.GetValue<string>())
        {
            case "completed":
                sequence = response["result"]!["sequence"]!.GetValue<int>();
                domainEpoch = response["result"]!["domainEpoch"]!.GetValue<ulong>();
                break;
            case "unknown":
                sequence = before?.Compile?.Sequence ?? 0;
                domainEpoch = before?.DomainEpoch ?? 0;
                break;
            default:
                return response;
        }
        var wait = new RecompileWait(
            () => ReadState(target),
            async token => (await BridgeClient.ProbeMetadata(connection, token)).State == BridgeState.Ready,
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromSeconds(2));
        return await wait.WaitAsync(sequence, domainEpoch,
            TimeSpan.FromMilliseconds(Math.Clamp(yieldTimeMs, 0, 120_000)), cancellationToken);
    }

    /// <summary>Compiles for the target and starts one execution; failures are never replayed.</summary>
    public async Task<JsonObject> Execute(
        string threadId,
        string code,
        JsonObject? args,
        bool runInBackground,
        int yieldTimeMs,
        CancellationToken cancellationToken = default,
        string? label = null,
        string? turnId = null,
        string? callId = null)
    {
        var target = RequireTarget(threadId);
        var (_, runtime, editorDirectory) = await ConnectTarget(threadId, null, cancellationToken);
        var connection = AttachStorage.Connection(CacheRoot, target.Pid, target.StartedUtc);
        if (!owned.TryGetValue(target, out var compiler))
            throw new UnityTargetException("UnityTargetUnavailable", "The selected Unity Editor was disconnected.");
        var prepared = await BridgeClient.Prepare(connection, code, CacheRoot, editorDirectory, runtime,
            compiler, new AttachAttempt(target.Pid), cancellationToken);
        var handle = new ExecutionHandle(
            prepared.ExecutionId,
            threadId,
            target,
            prepared.Generation,
            connection,
            turnId,
            callId,
            FormatExecutionLabel(label, code),
            DateTimeOffset.UtcNow);
        PruneExecutions();
        if (executions.Count >= 4096) throw new UnityTargetException("UnityExecutionCapacity", "This client has too many unresolved executions.");
        executions[prepared.ExecutionId] = handle;
        try
        {
            var started = await BridgeClient.Start(connection, prepared, args, cancellationToken);
            if (IsTerminal(started)) return RecordResult(prepared.ExecutionId, started);
            if (runInBackground)
            {
                JsonObject initial;
                try
                {
                    initial = await BridgeClient.Wait(connection, prepared.ExecutionId, prepared.Generation,
                        NormalizeWait(yieldTimeMs), terminate: false, cancellationToken: CancellationToken.None);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Net.Sockets.SocketException or TimeoutException)
                {
                    initial = ExecutionTransportOutcome(handle);
                }
                if (!IsTerminal(initial))
                {
                    handle.MarkBackground();
                    handle.AwaitNotice();
                    BackgroundExecutionsChanged?.Invoke(threadId);
                }
                return RecordResult(prepared.ExecutionId, initial);
            }

            while (true)
            {
                var result = await BridgeClient.Wait(connection, prepared.ExecutionId, prepared.Generation,
                    1000, terminate: false, cancellationToken: cancellationToken);
                if (IsTerminal(result)) return RecordResult(prepared.ExecutionId, result);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try { await BridgeClient.Wait(connection, prepared.ExecutionId, prepared.Generation, 0, terminate: true, cancellationToken: CancellationToken.None); }
            catch { }
            throw;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Net.Sockets.SocketException or TimeoutException)
        {
            return RecordResult(prepared.ExecutionId, ExecutionTransportOutcome(handle));
        }
    }

    /// <summary>Waits for or cooperatively cancels an execution created by this task.</summary>
    public async Task<JsonObject> Wait(
        string threadId,
        string executionId,
        int yieldTimeMs,
        bool terminate,
        CancellationToken cancellationToken = default)
    {
        PruneExecutions();
        if (!executions.TryGetValue(executionId, out var handle)) return Lost(executionId, "");
        if (!string.Equals(handle.ThreadId, threadId, StringComparison.Ordinal))
            throw new UnityTargetException("UnityExecutionUnavailable", "The Unity execution does not belong to this task or is no longer available.");

        var result = await Observe(executionId, handle, NormalizeWait(yieldTimeMs), terminate, cancellationToken);
        if (IsTerminal(result)) handle.ClaimNotice();
        return result;
    }

    public event Action<string>? BackgroundExecutionsChanged;

    public bool HasPendingNotices => executions.Values.Any(handle => handle.AwaitingNotice);

    public IReadOnlyList<string> RunningBackgroundOwnerThreadIds() =>
        executions.Values
            .Where(static handle => handle.IsBackground && handle.EndedAt is null)
            .Select(static handle => handle.ThreadId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public IReadOnlyList<UnityExecutionRecord> ListBackgroundExecutions(string threadId)
    {
        PruneExecutions();
        return executions.Values
            .Where(handle => handle.IsBackground && string.Equals(handle.ThreadId, threadId, StringComparison.Ordinal))
            .Select(ToRecord)
            .ToArray();
    }

    public async Task<UnityExecutionRecord?> GetBackgroundExecutionAsync(
        string threadId,
        string executionId,
        CancellationToken cancellationToken = default)
    {
        PruneExecutions();
        if (!executions.TryGetValue(executionId, out var handle)
            || !handle.IsBackground
            || !string.Equals(handle.ThreadId, threadId, StringComparison.Ordinal))
            return null;
        if (handle.EndedAt is null)
            await Observe(executionId, handle, waitMs: 0, terminate: false, cancellationToken);
        return ToRecord(handle);
    }

    public async Task<UnityExecutionRecord?> StopBackgroundExecutionAsync(
        string threadId,
        string executionId,
        CancellationToken cancellationToken = default)
    {
        PruneExecutions();
        if (!executions.TryGetValue(executionId, out var handle)
            || !handle.IsBackground
            || !string.Equals(handle.ThreadId, threadId, StringComparison.Ordinal))
            return null;
        if (handle.EndedAt is null)
            await Observe(executionId, handle, waitMs: 1000, terminate: true, cancellationToken);
        return ToRecord(handle);
    }

    /// <summary>Returns, once each, background executions that finished without their task observing it.</summary>
    public async Task<IReadOnlyList<UnityExecutionNotice>> CollectFinishedExecutions(CancellationToken cancellationToken = default)
    {
        var finished = new List<UnityExecutionNotice>();
        foreach (var (executionId, handle) in executions)
        {
            if (!handle.AwaitingNotice) continue;
            JsonObject result;
            try { result = await Observe(executionId, handle, 0, terminate: false, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException) { continue; }
            if (IsTerminal(result) && handle.ClaimNotice())
                finished.Add(new UnityExecutionNotice(handle.ThreadId, executionId, result, handle.Label));
        }
        return finished;
    }

    private async Task<JsonObject> Observe(
        string executionId,
        ExecutionHandle handle,
        int waitMs,
        bool terminate,
        CancellationToken cancellationToken)
    {
        try
        {
            using var process = GetUnityProcess(handle.Target.Pid);
            if (process.StartTime.ToUniversalTime() != handle.Target.StartedUtc)
                return RecordResult(executionId, Lost(executionId, handle.Generation));
            if (!File.Exists(handle.ConnectionPath)
                || !string.Equals(BridgeClient.ReadGeneration(handle.ConnectionPath), handle.Generation, StringComparison.Ordinal))
                return RecordResult(executionId, Lost(executionId, handle.Generation));
            return RecordResult(executionId, await BridgeClient.Wait(handle.ConnectionPath, executionId, handle.Generation,
                waitMs, terminate, cancellationToken));
        }
        catch (UnityTargetException) { return RecordResult(executionId, Lost(executionId, handle.Generation)); }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or InvalidDataException or TimeoutException)
        {
            return RecordResult(executionId, ExecutionTransportOutcome(handle));
        }
    }

    private JsonObject ExecutionTransportOutcome(ExecutionHandle handle)
    {
        var state = ReadState(handle.Target);
        var lost = !state.Running
            || state.ConnectionGeneration is { } generation && generation != handle.Generation
            || state.Bridge is { Reloading: true } bridge && bridge.Generation == handle.Generation;
        return lost ? Lost(handle.ExecutionId, handle.Generation) : Unknown(handle.ExecutionId, handle.Generation);
    }

    /// <summary>Releases this task selection without stopping other clients.</summary>
    public async Task<JsonObject> Disconnect(string threadId)
    {
        await gate.WaitAsync();
        try
        {
            var target = RequireTarget(threadId);
            selected.TryRemove(threadId, out _);
            if (selected.Values.Contains(target))
                return new JsonObject { ["state"] = "completed", ["result"] = "detached" };
            if (owned.TryGetValue(target, out var compiler)) compiler.Clear();
            var result = await BridgeClient.Call(AttachStorage.Connection(CacheRoot, target.Pid, target.StartedUtc), "detach", clientId: clientId);
            if (result["state"]?.GetValue<string>() == "completed" && owned.TryRemove(target, out var removed))
                removed.Dispose();
            return result;
        }
        finally { gate.Release(); }
    }

    private static Process GetUnityProcess(int pid)
    {
        Process target;
        try { target = Process.GetProcessById(pid); }
        catch (ArgumentException) { throw new UnityTargetException("UnityTargetUnavailable", "The selected Unity Editor is no longer running. Call unity.list, then unity.connect with a PID."); }
        try
        {
            if (target.HasExited || !target.ProcessName.Equals("Unity", StringComparison.OrdinalIgnoreCase))
                throw new UnityTargetException("UnityTargetUnavailable", "The selected process is not a Unity Editor. Call unity.list, then unity.connect with a PID.");
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private TargetIdentity RequireTarget(string threadId)
    {
        if (!selected.TryGetValue(threadId, out var selection))
            throw new UnityTargetException("UnityTargetRequired", "No Unity Editor is connected for this task. Call unity.list, then unity.connect with a PID.");
        try
        {
            using var process = GetUnityProcess(selection.Pid);
            if (process.StartTime.ToUniversalTime() == selection.StartedUtc) return selection;
        }
        catch (UnityTargetException) { }
        RemoveSelections(selection);
        throw new UnityTargetException("UnityTargetUnavailable", "The selected Unity Editor is no longer running. Call unity.list, then unity.connect with a PID.");
    }

    private async Task<bool> TryRecordSelection(string threadId, TargetIdentity identity, string path, JsonObject response,
        CancellationToken cancellationToken)
    {
        try
        {
            var generation = response["generation"]!.GetValue<string>();
            var lease = await BridgeClient.Call(path, "lease", expectedGeneration: generation, clientId: clientId,
                cancellationToken: cancellationToken);
            if (lease["state"]?.GetValue<string>() != "completed") return false;
            var switching = selected.TryGetValue(threadId, out var previous) && previous != identity;
            owned.GetOrAdd(identity, static _ => new SnippetReferenceCache()).SelectGeneration(generation);
            selected[threadId] = identity;
            if (switching && !selected.Values.Contains(previous) && owned.TryGetValue(previous, out var compiler))
                compiler.Clear();
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Net.Sockets.SocketException or TimeoutException)
        {
            return false;
        }
    }

    private async Task<JsonObject> WaitForHandshake(
        string threadId,
        TargetIdentity identity,
        Process target,
        string path,
        string journal,
        string runtimeIdentity,
        string? project,
        AttachRuntime runtime,
        CancellationToken cancellationToken)
    {
        var response = await AttachHandshake.WaitAsync(async token =>
        {
            target.Refresh();
            if (target.HasExited)
                throw new UnityTargetException("UnityTargetUnavailable", "The selected Unity Editor exited before completing its main-thread handshake.");
            if (runtime == AttachRuntime.CoreClr && ReadState(identity).Lifecycle is { Stage: >= 101 and not 200 } failure)
                throw CoreClrActivationFailure(path, failure.Stage);

            if (!File.Exists(path)) throw new IOException("Unity has not published its bridge metadata.");
            ValidateRendezvous(path, identity, runtimeIdentity);
            var result = await BridgeClient.Call(path, "metadata", cancellationToken: token);
            if (result["state"]?.GetValue<string>() != "completed")
                throw new IOException("Unity has not completed its main-thread handshake.");
            ValidateBridge(result, runtimeIdentity, project);
            if (!await TryRecordSelection(threadId, identity, path, result, token))
                throw new IOException("Unity has not accepted the client lease for the current generation.");
            return result;
        }, HandshakeTimeout, cancellationToken);
        if (File.Exists(journal)) File.Delete(journal);
        return response;
    }

    private static UnityTargetException CoreClrActivationFailure(string path, int stage)
    {
        var message = $"The CoreCLR bridge did not activate on the Unity main thread (stage {stage}).";
        try
        {
            using var reader = File.OpenText(path + ".error");
            var detail = new char[3000];
            var count = reader.ReadBlock(detail, 0, detail.Length);
            if (count > 0) message += " " + new string(detail, 0, count).Trim();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new UnityTargetException("UnityAttachBootstrapFailed", message);
    }

    private static void ValidateRendezvous(string path, TargetIdentity target, string runtimeIdentity)
    {
        var record = JsonNode.Parse(File.ReadAllText(path));
        if (record?["pid"]?.GetValue<int>() != target.Pid || record?["startUtc"]?.GetValue<DateTime>() != target.StartedUtc)
            throw new UnityTargetException("UnityTargetUnavailable", "The Attach rendezvous does not match the selected Unity process.");
        if (record?["runtimeIdentity"]?.GetValue<string>() != runtimeIdentity)
            throw new UnityTargetException("UnityRuntimeVersionMismatch", "The selected Editor has a different Attach runtime. Restart the Editor to upgrade; no injection or shutdown was sent.");
    }

    private static void ValidateBridge(JsonObject response, string runtimeIdentity, string? expectedProject)
    {
        var metadata = response["result"];
        if (metadata?["runtimeIdentity"]?.GetValue<string>() != runtimeIdentity || metadata?["asyncExecution"]?.GetValue<bool>() != true)
            throw new UnityTargetException("UnityRuntimeVersionMismatch", "The running Unity bridge belongs to a different runtime build. Restart the Editor to upgrade; no injection or shutdown was sent.");
        if (expectedProject is not null && (metadata["project"]?.GetValue<string>() is not { } project
            || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedProject)), StringComparison.OrdinalIgnoreCase)))
            throw new UnityTargetException("UnityTargetUnavailable", "The Unity bridge is running in a different project than the selected Editor.");
    }

    private void RemoveSelections(TargetIdentity identity)
    {
        foreach (var pair in selected.Where(pair => pair.Value == identity))
            selected.TryRemove(pair);
        if (owned.TryRemove(identity, out var compiler)) compiler.Dispose();
    }

    /// <summary>Releases this client from its connected bridges without reconnecting during cleanup.</summary>
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            await Task.WhenAll(owned.Keys.Select(async target =>
            {
                try { await BridgeClient.Call(AttachStorage.Connection(CacheRoot, target.Pid, target.StartedUtc), "detach", clientId: clientId); }
                catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException
                    or ArgumentException or TimeoutException or System.Net.Sockets.SocketException) { }
            }));
            foreach (var compiler in owned.Values) compiler.Dispose();
            owned.Clear();
            var activeBackgroundOwners = RunningBackgroundOwnerThreadIds();
            selected.Clear();
            executions.Clear();
            foreach (var ownerThreadId in activeBackgroundOwners)
                BackgroundExecutionsChanged?.Invoke(ownerThreadId);
        }
        finally { gate.Release(); }
    }

    private readonly record struct TargetIdentity(int Pid, DateTime StartedUtc);
    private sealed record ExecutionHandle(
        string ExecutionId,
        string ThreadId,
        TargetIdentity Target,
        string Generation,
        string ConnectionPath,
        string? TurnId,
        string? CallId,
        string Label,
        DateTimeOffset StartedAt)
    {
        private int awaitingNotice;
        private int isBackground;
        private string state = "queued";
        private DateTimeOffset? endedAt;
        public DateTime? TerminalUtc { get; set; }
        public DateTimeOffset? EndedAt => endedAt;
        public string State => Volatile.Read(ref state);
        public bool IsBackground => Volatile.Read(ref isBackground) == 1;
        public bool AwaitingNotice => Volatile.Read(ref awaitingNotice) == 1;
        public void MarkBackground() => Volatile.Write(ref isBackground, 1);
        public void AwaitNotice() => Volatile.Write(ref awaitingNotice, 1);
        public bool ClaimNotice() => Interlocked.Exchange(ref awaitingNotice, 0) == 1;
        public bool UpdateState(string newState, bool terminal)
        {
            Volatile.Write(ref state, newState);
            if (!terminal || endedAt is not null) return false;
            endedAt = DateTimeOffset.UtcNow;
            TerminalUtc ??= endedAt.Value.UtcDateTime;
            return true;
        }
    }

    private UnityEditorState ReadState(TargetIdentity target) => stateFiles.Read(
        AttachStorage.Connection(CacheRoot, target.Pid, target.StartedUtc), target.Pid, target.StartedUtc, IsRunning(target));

    private static bool IsRunning(TargetIdentity target)
    {
        try
        {
            using var process = Process.GetProcessById(target.Pid);
            return !process.HasExited && process.StartTime.ToUniversalTime() == target.StartedUtc;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private JsonObject RecordResult(string executionId, JsonObject result)
    {
        if (executions.TryGetValue(executionId, out var handle))
        {
            var state = result["state"]?.GetValue<string>() ?? "unknown";
            var becameTerminal = handle.UpdateState(state, IsTerminal(result));
            if (becameTerminal && handle.IsBackground)
                BackgroundExecutionsChanged?.Invoke(handle.ThreadId);
        }
        PruneExecutions();
        return result;
    }

    private static UnityExecutionRecord ToRecord(ExecutionHandle handle) => new(
        handle.ExecutionId,
        handle.ThreadId,
        handle.TurnId,
        handle.CallId,
        handle.Label,
        handle.State,
        handle.StartedAt,
        handle.EndedAt);

    internal static string FormatExecutionLabel(string? explicitLabel, string code)
    {
        const int maxChars = 80;
        var candidate = explicitLabel?.Trim();
        if (string.IsNullOrEmpty(candidate))
        {
            foreach (var rawLine in code.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawLine.StartsWith("//", StringComparison.Ordinal) || rawLine.StartsWith("using ", StringComparison.Ordinal))
                    continue;
                candidate = rawLine;
                break;
            }
        }
        if (string.IsNullOrEmpty(candidate))
            return "Unity execution";
        var singleLine = string.Join(' ', candidate.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length <= maxChars ? singleLine : singleLine[..(maxChars - 3)] + "...";
    }

    private void PruneExecutions()
    {
        var terminal = executions.Where(p => p.Value.TerminalUtc != null).OrderBy(p => p.Value.TerminalUtc).ToArray();
        foreach (var item in terminal.Take(Math.Max(0, terminal.Length - 1024)).Concat(terminal.Where(p => p.Value.TerminalUtc < DateTime.UtcNow.AddMinutes(-10))))
            executions.TryRemove(item.Key, out _);
    }

    private static int NormalizeWait(int waitTimeMs) => Math.Clamp(waitTimeMs, 0, 30_000);

    private static bool IsTerminal(JsonObject result) => result["state"]?.GetValue<string>() is "completed" or "failed" or "cancelled" or "lost";

    private static JsonObject Lost(string executionId, string generation) => new()
    {
        ["state"] = "lost",
        ["executionId"] = executionId,
        ["generation"] = generation
    };

    private static JsonObject Unknown(string executionId, string generation) => new()
    {
        ["state"] = "unknown",
        ["executionId"] = executionId,
        ["generation"] = generation
    };
}

public sealed record UnityExecutionRecord(
    string ExecutionId,
    string ThreadId,
    string? TurnId,
    string? CallId,
    string Label,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

public sealed record UnityExecutionNotice(
    string ThreadId,
    string ExecutionId,
    JsonObject Result,
    string Label = "");

/// <summary>A stable target or execution selection error.</summary>
public sealed class UnityTargetException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>The stable machine-readable error code.</summary>
    public string Code { get; } = code;
}
