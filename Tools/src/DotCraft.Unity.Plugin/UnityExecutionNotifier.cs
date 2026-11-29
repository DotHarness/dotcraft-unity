using System.Text;
using DotCraft.Sessions;

namespace DotCraft.Unity;

internal sealed class UnityExecutionNotifier(
    UnityAttachService service,
    UnityBackgroundTaskKind taskKind,
    IBackgroundTaskNotifications notifications)
{
    private const int MaximumOutputChars = 4000;

    public async Task RunAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stopping))
        {
            if (!service.HasPendingNotices) continue;
            foreach (var notice in await service.CollectFinishedExecutions(stopping))
                await DeliverAsync(notice, taskKind, notifications, stopping);
        }
    }

    internal static async Task DeliverAsync(
        UnityExecutionNotice notice,
        UnityBackgroundTaskKind taskKind,
        IBackgroundTaskNotifications notifications,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!taskKind.TryClaimNotification(notice.ExecutionId, out var latch))
                return;
            await notifications.NotifyBackgroundTaskEndedAsync(CreateEnding(notice, latch), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { }
    }

    internal static BackgroundTaskEnding CreateEnding(UnityExecutionNotice notice, BackgroundTaskLatch? latch = null)
    {
        var state = notice.Result["state"]?.GetValue<string>() ?? "unknown";
        var status = UnityBackgroundTaskKind.MapStatus(state);
        var stoppedByUser = BackgroundTaskLatch.IsUserStop(status, latch);
        var label = string.IsNullOrWhiteSpace(notice.Label) ? "Unity execution" : notice.Label;
        var errorCode = notice.Result["errorCode"]?.GetValue<string>();

        return new BackgroundTaskEnding
        {
            TaskId = notice.ExecutionId,
            Kind = UnityBackgroundTaskKind.KindName,
            OwnerThreadId = notice.ThreadId,
            Label = label,
            Status = status,
            KindStatus = state,
            Summary = BuildSummary(label, state, stoppedByUser, errorCode),
            Result = BuildResult(notice),
            NotificationId = $"unity:{notice.ExecutionId}",
            StoppedByUser = stoppedByUser
        };
    }

    private static string BuildSummary(string label, string state, bool stoppedByUser, string? errorCode) => state switch
    {
        "completed" => $"Unity execution \"{label}\" completed.",
        "cancelled" when stoppedByUser => $"Unity execution stopped by the user: {label}.",
        "cancelled" => $"Unity execution \"{label}\" was cancelled.",
        "lost" => $"Unity execution \"{label}\" was lost (domain reload or editor disconnect).",
        "failed" when !string.IsNullOrWhiteSpace(errorCode) => $"Unity execution \"{label}\" failed ({errorCode}).",
        "failed" => $"Unity execution \"{label}\" failed.",
        _ => $"Unity execution \"{label}\" ended with state {state}."
    };

    private static string? BuildResult(UnityExecutionNotice notice)
    {
        var text = new StringBuilder();
        if (notice.Result["result"] is { } result)
            text.Append("Result: ").Append(Bound(result.ToJsonString())).Append('\n');
        if (notice.Result["errorCode"]?.GetValue<string>() is { } code)
            text.Append("Error code: ").Append(Bound(code)).Append('\n');
        if (notice.Result["error"]?.GetValue<string>() is { } error)
            text.Append("Error: ").Append(Bound(error)).Append('\n');
        return text.Length == 0 ? null : text.ToString().TrimEnd('\n');
    }

    private static string Bound(string value)
    {
        if (value.Length <= MaximumOutputChars) return value;
        var length = char.IsHighSurrogate(value[MaximumOutputChars - 1]) ? MaximumOutputChars - 1 : MaximumOutputChars;
        return value[..length] + "...";
    }
}
