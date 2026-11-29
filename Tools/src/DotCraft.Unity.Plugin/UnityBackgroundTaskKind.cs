using System.Collections.Concurrent;
using DotCraft.Sessions;

namespace DotCraft.Unity;

internal sealed class UnityBackgroundTaskKind(
    Func<string, string, CancellationToken, Task<UnityExecutionRecord?>> findExecution,
    Func<string, IReadOnlyList<UnityExecutionRecord>> listExecutions,
    Func<string, string, CancellationToken, Task<UnityExecutionRecord?>> stopExecution,
    Func<IReadOnlyList<string>> runningOwnerThreadIds) : IBackgroundTaskKind
{
    public const string KindName = "unity";

    private readonly ConcurrentDictionary<string, BackgroundTaskLatch> _latches = new(StringComparer.Ordinal);

    public UnityBackgroundTaskKind(UnityAttachService service)
        : this(
            service.GetBackgroundExecutionAsync,
            service.ListBackgroundExecutions,
            service.StopBackgroundExecutionAsync,
            service.RunningBackgroundOwnerThreadIds)
    {
    }

    public string Kind => KindName;

    public string DisplayName => "Unity execution";

    public string? TaskIdPrefix => "unity_";

    public string? PromptDescription => "Unity executions started with `unity.execute(runInBackground: true)`";

    public async Task<BackgroundTask?> FindAsync(BackgroundTaskCaller caller, string taskId, CancellationToken ct) =>
        await findExecution(caller.Thread.Id, taskId, ct).ConfigureAwait(false) is { } record
            ? ToTask(record)
            : null;

    public Task<IReadOnlyList<BackgroundTask>> ListAsync(BackgroundTaskCaller caller, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BackgroundTask>>(
            listExecutions(caller.Thread.Id).Select(ToTask).ToArray());

    public async Task StopAsync(BackgroundTask task, CancellationToken ct) =>
        await stopExecution(task.OwnerThreadId, task.TaskId, ct).ConfigureAwait(false);

    public IEnumerable<string> RunningOwnerThreadIds() => runningOwnerThreadIds();

    internal bool TryClaimNotification(string executionId, out BackgroundTaskLatch? latch)
    {
        if (!_latches.TryGetValue(executionId, out latch))
            return true;
        if (!latch.TryClaimNotification())
            return false;
        _latches.TryRemove(executionId, out _);
        return true;
    }

    internal static string MapStatus(string state) => state switch
    {
        "completed" => BackgroundTaskStatus.Completed,
        "cancelled" => BackgroundTaskStatus.Stopped,
        "failed" or "lost" => BackgroundTaskStatus.Failed,
        _ => BackgroundTaskStatus.Running
    };

    private BackgroundTask ToTask(UnityExecutionRecord record)
    {
        var status = MapStatus(record.State);
        var latch = status == BackgroundTaskStatus.Running
            ? _latches.GetOrAdd(record.ExecutionId, static _ => new BackgroundTaskLatch())
            : _latches.TryGetValue(record.ExecutionId, out var existing)
                ? existing
                : null;
        return new BackgroundTask
        {
            TaskId = record.ExecutionId,
            Kind = KindName,
            OwnerThreadId = record.ThreadId,
            TurnId = record.TurnId,
            CallId = record.CallId,
            Label = record.Label,
            Status = status,
            KindStatus = record.State,
            StartedAt = record.StartedAt,
            EndedAt = record.EndedAt,
            Latch = latch
        };
    }
}
