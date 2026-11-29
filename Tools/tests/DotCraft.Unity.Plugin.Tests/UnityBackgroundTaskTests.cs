extern alias unity;

using System.Text.Json.Nodes;
using DotCraft.Contributions;
using DotCraft.Sessions;
using DotCraft.Unity;
using UnityBackgroundTaskKind = unity::DotCraft.Unity.UnityBackgroundTaskKind;
using UnityExecutionNotifier = unity::DotCraft.Unity.UnityExecutionNotifier;
using Xunit;

namespace DotCraft.Unity.Plugin.Tests;

public sealed class UnityBackgroundTaskTests
{
    [Fact]
    public async Task TaskKind_SupportsFindListStopAndSuppressesDuplicateNotificationWhenSettled()
    {
        var state = "running";
        var startedAt = DateTimeOffset.UtcNow;
        DateTimeOffset? endedAt = null;
        var stopCalls = 0;

        UnityExecutionRecord Current() => new(
            "unity_abc123",
            "thread-1",
            "turn-1",
            "call-1",
            "bake-navmesh.cs",
            state,
            startedAt,
            endedAt);

        var kind = new UnityBackgroundTaskKind(
            findExecution: (threadId, executionId, _) => Task.FromResult<UnityExecutionRecord?>(
                threadId == "thread-1" && executionId == "unity_abc123" ? Current() : null),
            listExecutions: threadId => threadId == "thread-1" ? [Current()] : [],
            stopExecution: (threadId, executionId, _) =>
            {
                if (threadId != "thread-1" || executionId != "unity_abc123")
                    return Task.FromResult<UnityExecutionRecord?>(null);
                stopCalls++;
                state = "cancelled";
                endedAt = DateTimeOffset.UtcNow;
                return Task.FromResult<UnityExecutionRecord?>(Current());
            },
            runningOwnerThreadIds: () => endedAt is null ? ["thread-1"] : []);

        var contributions = new ContributionRegistry();
        using var handle = contributions.Add<IBackgroundTaskKind>(kind);
        var registry = new BackgroundTaskRegistry([], contributions);
        var caller = new BackgroundTaskCaller(new SessionThread { Id = "thread-1" }, "thread-1");

        Assert.Equal("unity", registry.ResolveKind("unity_abc123"));
        Assert.Equal(["thread-1"], registry.RunningOwnerThreadIds());
        var listed = Assert.Single(await registry.ListAsync(caller));
        Assert.Equal("bake-navmesh.cs", listed.Label);
        Assert.Equal(BackgroundTaskStatus.Running, listed.Status);

        var stopped = await registry.StopAsync(caller, "unity_abc123");
        Assert.Equal(1, stopCalls);
        Assert.Equal("unity", stopped.Kind);
        Assert.Equal(BackgroundTaskStatus.Stopped, stopped.Status);
        Assert.Empty(registry.RunningOwnerThreadIds());

        var sink = new RecordingNotifications();
        await UnityExecutionNotifier.DeliverAsync(
            new UnityExecutionNotice("thread-1", "unity_abc123", new JsonObject { ["state"] = "cancelled" }, "bake-navmesh.cs"),
            kind,
            sink,
            CancellationToken.None);
        Assert.Empty(sink.Delivered);
    }

    [Fact]
    public async Task Notifier_DeliversCanonicalBackgroundTaskEndingWithIdempotentId()
    {
        var kind = new UnityBackgroundTaskKind(
            (_, _, _) => Task.FromResult<UnityExecutionRecord?>(null),
            _ => [],
            (_, _, _) => Task.FromResult<UnityExecutionRecord?>(null),
            () => []);
        var sink = new RecordingNotifications();

        await UnityExecutionNotifier.DeliverAsync(
            new UnityExecutionNotice(
                "thread-1",
                "unity_def456",
                new JsonObject
                {
                    ["state"] = "completed",
                    ["result"] = new JsonObject { ["ok"] = true }
                },
                "RunTests.cs"),
            kind,
            sink,
            CancellationToken.None);

        var ending = Assert.Single(sink.Delivered);
        Assert.Equal("unity_def456", ending.TaskId);
        Assert.Equal("unity", ending.Kind);
        Assert.Equal("thread-1", ending.OwnerThreadId);
        Assert.Equal("RunTests.cs", ending.Label);
        Assert.Equal(BackgroundTaskStatus.Completed, ending.Status);
        Assert.Equal("completed", ending.KindStatus);
        Assert.Equal("unity:unity_def456", ending.NotificationId);
        Assert.Contains("{\"ok\":true}", ending.Result);
        Assert.False(ending.StoppedByUser);
    }

    private sealed class RecordingNotifications : IBackgroundTaskNotifications
    {
        public List<BackgroundTaskEnding> Delivered { get; } = [];

        public Task<string?> NotifyBackgroundTaskEndedAsync(BackgroundTaskEnding ending, CancellationToken ct = default)
        {
            Delivered.Add(ending);
            return Task.FromResult<string?>("queued-1");
        }
    }
}
