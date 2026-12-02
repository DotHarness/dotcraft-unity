using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
#if DOTCRAFT_CORECLR
using UnityEngine.Assemblies;
#endif

namespace DotCraft.Unity
{
    sealed partial class BridgeGeneration
    {
        void BeginExecution(Execution execution)
        {
            lock (Sync)
            {
                if (execution.State != "queued") return;
                if (execution.CancellationRequested)
                {
                    CompleteExecution(execution, "cancelled", null, null);
                    return;
                }
                execution.State = "running";
                execution.Changed.Set();
            }

            BeginExecutionRuntime();
            try
            {
                if (Thread.CurrentThread.ManagedThreadId != mainThread) throw new InvalidOperationException("Main thread changed.");
#if DOTCRAFT_CORECLR
                var assembly = CurrentAssemblies.LoadFromPath(execution.AssemblyPath);
#else
                var assembly = Assembly.LoadFrom(execution.AssemblyPath);
#endif
                var type = assembly.GetType(execution.EntryType, false);
                if (type == null) throw new ExecutionEntryPointException("The compiled Unity entry type was not found.");
                var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static, null,
                    new[] { typeof(JObject), typeof(UnityExecutionContext), typeof(CancellationToken) }, null);
                if (method == null || method.ReturnType != typeof(Task<object>))
                    throw new ExecutionEntryPointException("The compiled Unity entry point has an invalid signature.");
                var context = new UnityExecutionContext(execution.Cancellation.Token, ScheduleContinuation);
                execution.Task = (Task<object>)method.Invoke(null, new object[] { execution.Args, context, execution.Cancellation.Token });
            }
            catch (ExecutionEntryPointException e)
            {
                CompleteExecution(execution, "failed", null, e.Message, "UnityExecutionEntryPointInvalid");
            }
            catch (Exception e)
            {
                CompleteExecution(execution, "failed", null, (e.InnerException ?? e).ToString());
            }
        }

        void FinishExecution(Execution execution, Task<object> task)
        {
            if (task.IsCanceled || execution.Cancellation.IsCancellationRequested)
                CompleteExecution(execution, "cancelled", null, null);
            else if (task.IsFaulted)
                CompleteExecution(execution, "failed", null, (task.Exception.InnerException ?? task.Exception).ToString());
            else
                CompleteExecution(execution, "completed", task.Result, null);
        }

        void PumpExecutionCompletions()
        {
            Execution[] completed;
            lock (Sync)
            {
                completed = Executions.Values
                    .Where(item => item.State == "running" && item.Task != null && item.Task.IsCompleted)
                    .ToArray();
            }
            foreach (var execution in completed) FinishExecution(execution, execution.Task);
        }

        void CompleteExecution(Execution execution, string state, object result, string error, string errorCode = null)
        {
            string serializedResult = null;
            if (state == "completed" && result != null)
            {
                try { serializedResult = JsonConvert.SerializeObject(UnityValueNormalizer.Normalize(result), ResponseJson); }
                catch (Exception e) { state = "failed"; error = e.ToString(); }
            }
            lock (Sync)
            {
                execution.State = state;
                execution.Result = serializedResult;
                execution.Error = error;
                execution.ErrorCode = errorCode;
                execution.Changed.Set();
            }
            EndExecutionRuntime();
        }

        void CancelExecution(Execution execution)
        {
            if (execution.CancellationRequested || IsTerminal(execution.State)) return;
            execution.CancellationRequested = true;
            MainThreadActions.Enqueue(() => execution.Cancellation.Cancel());
            if (execution.State == "queued") execution.State = "cancelled";
            execution.Changed.Set();
            RequestPump();
        }

        string Snapshot(Execution execution)
        {
            lock (Sync)
            {
                if (execution.State == "completed")
                {
                    var result = execution.Result == null ? null : JToken.Parse(execution.Result);
                    return Serialize(new { state = execution.State, generation, executionId = execution.Id,
                        elapsedMs = ElapsedMilliseconds(execution), result });
                }
                return Serialize(new { state = execution.State, generation, executionId = execution.Id,
                    elapsedMs = ElapsedMilliseconds(execution), cancellationRequested = execution.CancellationRequested,
                    errorCode = execution.ErrorCode, error = execution.Error });
            }
        }

        static long ElapsedMilliseconds(Execution execution)
        {
            return Math.Max(0, (long)(DateTime.UtcNow - execution.StartedUtc).TotalMilliseconds);
        }

        static bool IsTerminal(string state)
        {
            return state == "completed" || state == "failed" || state == "cancelled" || state == "lost";
        }

        sealed class ExecutionEntryPointException : Exception
        {
            public ExecutionEntryPointException(string message) : base(message) { }
        }

        void BeginExecutionRuntime()
        {
            if (activeExecutionCount++ != 0) return;
            savedRunInBackground = Application.runInBackground;
            Application.runInBackground = true;
        }

        void EndExecutionRuntime()
        {
            if (activeExecutionCount > 0) activeExecutionCount--;
            if (activeExecutionCount == 0) Application.runInBackground = savedRunInBackground;
        }

        void ScheduleContinuation(UnityExecutionContext context, Action continuation,
            int frames, double seconds, Func<bool> predicate)
        {
            if (Thread.CurrentThread.ManagedThreadId != mainThread) throw new InvalidOperationException("Unity continuation scheduling requires the Editor main thread.");
            if (!active) throw new OperationCanceledException("Unity execution generation is no longer available.");
            Scheduler.Schedule(context, continuation, frames, seconds, predicate);
            RequestPump();
        }
    }
}
