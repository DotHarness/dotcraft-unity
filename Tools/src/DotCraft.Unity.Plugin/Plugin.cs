using System.Runtime.Loader;
using DotCraft.Context.WorldState;
using DotCraft.Plugins;
using DotCraft.Sessions;
using DotCraft.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace DotCraft.Unity;

public sealed class Plugin : IDotCraftPlugin
{
    /// <inheritdoc />
    public ValueTask ActivateAsync(IPluginActivationContext context, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Unity attach requires Windows x64.");
        // The host may carry the same NuGet compiler; pin these private assemblies to this bundle.
        var loadContext = AssemblyLoadContext.GetLoadContext(typeof(Plugin).Assembly)!;
        foreach (var name in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" })
            loadContext.LoadFromAssemblyPath(Path.Combine(context.ContentRoot, "lib", name));
        var service = UnityAttachService.CreateDefault();
        context.Lifetime.OwnAsync(service);
        context.Contributions.Add<IToolSource>(new UnityToolSource(service, context.WorkspaceRoot));
        // A host without sessions, such as a lent computer, accepts only tools.
        if (context.Services.GetService(typeof(IServiceProviderIsService)) is not IServiceProviderIsService registered
            || !registered.IsService(typeof(ISessionService)))
            return ValueTask.CompletedTask;

        var taskKind = new UnityBackgroundTaskKind(service);
        context.Contributions.Add<IWorldStateSection>(new UnityEditorSection(service.GetEditorState));
        context.Contributions.Add<IBackgroundTaskKind>(taskKind);

        void PublishBackgroundWorkChanged(string ownerThreadId)
        {
            try
            {
                if (context.Services.GetService(typeof(ISessionService)) is ISessionService sessions)
                    sessions.PublishBackgroundWorkChanged(ownerThreadId);
            }
            catch (InvalidOperationException)
            {
            }
        }

        service.BackgroundExecutionsChanged += PublishBackgroundWorkChanged;
        context.Lifetime.Own(new UnsubscribeAction(() => service.BackgroundExecutionsChanged -= PublishBackgroundWorkChanged));

        if (context.Services.GetService(typeof(IBackgroundTaskNotifications)) is IBackgroundTaskNotifications notifications)
            context.Lifetime.Run(new UnityExecutionNotifier(service, taskKind, notifications).RunAsync);
        return ValueTask.CompletedTask;
    }

    private sealed class UnsubscribeAction(Action unsubscribe) : IDisposable
    {
        public void Dispose() => unsubscribe();
    }
}
