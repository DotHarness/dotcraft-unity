using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace DotCraft.Unity
{
    sealed partial class BridgeGeneration
    {
        readonly HashSet<TcpClient> connections = new HashSet<TcpClient>();

        void Accept()
        {
            var server = listener;
            while (active && server != null)
            {
                try
                {
                    var client = server.AcceptTcpClient();
                    lock (Sync)
                    {
                        if (!active)
                        {
                            client.Dispose();
                            break;
                        }
                        connections.Add(client);
                    }
                    ThreadPool.QueueUserWorkItem(_ => Handle(client));
                }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
            }
        }

        void StopTransport()
        {
            listener?.Stop();
            listener = null;
            TcpClient[] clients;
            lock (Sync)
            {
                clients = connections.ToArray();
                connections.Clear();
            }
            foreach (var client in clients) client.Dispose();
        }

        void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = client.SendTimeout = 35000;
                    var stream = client.GetStream();
                    var reader = new BinaryReader(stream, Encoding.UTF8, true);
                    var writer = new BinaryWriter(stream, Encoding.UTF8, true);
                    int length = reader.ReadInt32();
                    if (length < 1 || length > 4 * 1024 * 1024) return;
                    var bytes = reader.ReadBytes(length);
                    if (bytes.Length != length) return;
                    var request = JObject.Parse(Encoding.UTF8.GetString(bytes));
                    if ((int?)request["protocol"] != AttachProtocol.Version) return;
                    if (!active || (string)request["token"] != token || (string)request["generation"] != generation) return;
                    var id = (string)request["id"];
                    if (string.IsNullOrEmpty(id)) return;

                    string result;
                    switch ((string)request["command"])
                    {
                        case "execute_start": result = StartExecution(request); break;
                        case "execute_wait": result = WaitExecution(request); break;
                        default: result = RunWork(request); break;
                    }
                    var output = Encoding.UTF8.GetBytes(result);
                    writer.Write(output.Length);
                    writer.Write(output);
                    writer.Flush();
                }
                catch (Exception) { }
                finally { lock (Sync) connections.Remove(client); }
            }
        }

        string StartExecution(JObject request)
        {
            var executionId = (string)request["executionId"];
            var assemblyPath = (string)request["assembly"];
            var entryType = (string)request["entryType"];
            if (string.IsNullOrEmpty(executionId) || string.IsNullOrEmpty(assemblyPath) || string.IsNullOrEmpty(entryType))
                return Serialize(new { state = "failed", generation, executionId,
                    errorCode = "UnityExecutionEntryPointInvalid", error = "Invalid execution entry point." });

            Execution execution;
            lock (Sync)
            {
                if (!active) return Serialize(new { state = "lost", generation, executionId });
                if (Executions.TryGetValue(executionId, out execution)) return Snapshot(execution);
                foreach (var expired in Executions.Values.Where(e => IsTerminal(e.State) && (DateTime.UtcNow - e.StartedUtc).TotalMinutes > 10).Select(e => e.Id).ToArray())
                    Executions.Remove(expired);
                var terminal = Executions.Values.Where(e => IsTerminal(e.State)).OrderBy(e => e.StartedUtc).ToArray();
                foreach (var retired in terminal.Take(Math.Max(0, terminal.Length - 1023))) Executions.Remove(retired.Id);
                if (Executions.Values.Count(e => !IsTerminal(e.State)) >= 2048)
                    return Serialize(new { state = "failed", generation, executionId, error = "The execution queue is unavailable." });
                execution = new Execution
                {
                    Id = executionId,
                    AssemblyPath = assemblyPath,
                    EntryType = entryType,
                    Args = request["args"] as JObject ?? new JObject()
                };
                Executions.Add(executionId, execution);
                MainThreadActions.Enqueue(() => BeginExecution(execution));
            }
            RequestPump();
            return Snapshot(execution);
        }

        string WaitExecution(JObject request)
        {
            var executionId = (string)request["executionId"];
            Execution execution;
            lock (Sync)
            {
                if (!active || string.IsNullOrEmpty(executionId) || !Executions.TryGetValue(executionId, out execution))
                    return Serialize(new { state = "lost", generation, executionId });
                if ((bool?)request["terminate"] == true) CancelExecution(execution);
                execution.Changed.Reset();
            }

            var waitMs = Math.Max(0, Math.Min(30000, (int?)request["waitMs"] ?? 0));
            var deadline = Environment.TickCount + waitMs;
            while (!IsTerminal(execution.State) && waitMs > 0)
            {
                execution.Changed.Wait(waitMs);
                execution.Changed.Reset();
                waitMs = Math.Max(0, deadline - Environment.TickCount);
            }
            return Snapshot(execution);
        }

        string RunWork(JObject request)
        {
            var id = (string)request["id"];
            Work work;
            lock (Sync)
            {
                if (!Requests.TryGetValue(id, out work))
                {
                    if (!active || Queue.Count >= 2048)
                        return Serialize(new { state = "failed", generation, error = "The bridge queue is unavailable." });
                    work = new Work { Request = request };
                    Requests.Add(id, work);
                    Queue.Enqueue(work);
                }
            }
            RequestPump();
            work.Done.Wait(10000);
            lock (Sync)
            {
                if (work.State == "queued") work.State = "cancelled";
                return work.Result ?? Serialize(new { state = work.State == "running" ? "unknown" : work.State, generation });
            }
        }

    }
}
