# Unity integration

| Field | Value |
| --- | --- |
| Version | 0.2.0 |
| Status | Living |
| Date | 2026-12-31 |

This specification defines the architecture and runtime invariants shared by the
DotCraft Unity integrations. It covers connection, execution, cancellation and
recovery.

## Components and responsibilities

Attach is the host-side connection for a local Windows x64 Editor with a supported
scripting runtime. It has no dependency on DotCraft Core, MCP or UnityEngine. It
loads a small target-compiled payload into the Editor without installing a package,
adding files to the Unity project, or restarting the Editor. Mono and verified Unity
CoreCLR builds expose the same Attach operations, including recompilation and
recovery. An Editor build is supported only when its activation and reload behavior
have been verified.

The standalone CLI and MCP server provide the external tool interface through
Attach. They expose `unity_execute_csharp` and `unity_recompile`, which has the same
request-once semantics as the native `unity.recompile` described below. Status lists
candidate Editors and, without injecting, reports the Editor state record each
candidate's bridge last published.

The native DotCraft plugin has the stable source ID `DotCraft.Unity`. It exposes
`unity.list`, `unity.connect`, `unity.status`, `unity.execute`, `unity.recompile`,
`unity.wait` and `unity.disconnect` through Attach, contributes the Editor
world-state section described below, and registers the `unity` background task kind
(`IBackgroundTaskKind`, prefix `unity_`). Activation only registers these contributions
and must not attach to an Editor. A host without sessions, such as a computer lent to
run another host's tools, accepts only tools, so there activation registers the tools
without the section, background task kind or execution notifications. List and status declare `ReadOnly: true` and remain available in Plan mode. Connect,
execute, recompile, wait and disconnect are non-read-only (`ReadOnly: false`), with
connect, execute, recompile and disconnect requiring approval. The Host enforces
Plan mode at execution time from `ToolPolicyHints.ReadOnly`, and the plugin does
not inspect operational mode.

The native plugin implements these tools as generated, strongly typed methods behind
an `AIFunctionToolSource`. Model arguments are bound from the generated schema, while
`ToolInvocationContext` and `CancellationToken` are injected by the Host and never
appear in that schema. Live task, Turn and call identity always comes from the
invocation context. Tool methods return
`ToolExecutionResult` when they need to preserve Unity error codes, structured state
or an uncertain execution outcome.

The Agent plugin supplies instructions, reference material and reusable scripts
for agents using the CLI, MCP or `unity_execute_csharp`. It does not implement a
transport, inject into Unity or register native DotCraft tools.

## Connection

Attach requires exactly one Editor matching the project unless the caller supplies a
PID. Discovery, tool listing and Attach target listing must not inject or connect.
Attach binds a selection to process ID, process start time and project identity so
PID reuse cannot silently change the target. It selects the connection from the
runtime actually loaded by that process, not from the Editor version. If there is
no verified activation path for that runtime and build, it fails before trying to
start a bridge. Attach does not initialize another runtime or fall back to a different
one. An unknown or ambiguous runtime is unsupported. A recognized runtime whose
Editor assemblies have not yet loaded is not ready for activation.

CoreCLR starts a small persistent initializer in Unity's existing default assembly
load context. A Unity main-thread update activates the bridge in the current project
assembly load context. The bridge and compiled snippets use the target Editor's
references and the same dependency identities, so execution can use current project
types. Discovery and startup do not load a second copy of an already compatible
dependency into that context.

## Local storage

The standalone CLI, MCP server and native plugin use the same Attach home.
On Windows it defaults to `%LOCALAPPDATA%\dotcraft-unity`. A nonblank
`DOTCRAFT_UNITY_HOME` replaces the whole root, resolved once when the client is
created. Use one short, private local path for all clients of an Editor. Resolve
physical paths before dispatch and keep Mono paths below 260 characters,
including temporary session suffixes. Discovery and status never create or
collect files.

- `runtime` holds the shared native bootstrap, dependencies, payload sources and
  compiled bridge and initializer. These are not subject to automatic cleanup.
- `sessions/<pid>-<startUtcTicks>.json` and its sidecars belong to one Editor
  process. The exclusive attach lock also identifies that process's storage.
- `cache/<pid>-<startUtcTicks>` holds compiled snippets and transient source.
  The bridge generation remains part of the content key. Temporary source names
  must not prevent reuse within a generation.

On a writable connection attempt, at most hourly per client, Attach may reclaim
a session and its compiled snippets after 24 hours of inactivity. It requires
positive evidence that the PID is absent or has a different start time and
exclusive, nonblocking acquisition of the existing session lock. Age, disconnect,
reload and a missing handshake alone never establish expiry. Skip uncertain,
busy or redirected entries. Delete only known session files and generated
snippet DLLs in the matching directory, never recursively. Leave unrelated files
alone. Cleanup is best effort and must not prevent connection.

## Execution and result semantics

Unity owns execution dispatch. Unity API work starts on the Editor main thread,
and continuation helpers resume on that thread across frames, elapsed time or a
bounded predicate wait. Callers must not block the main thread while awaiting a
continuation.

Attach treats `EditorApplication.isCompiling` and `EditorApplication.isUpdating`
as diagnostic state, not admission conditions for C# execution. A pending script
compilation can wait for Play Mode to end, so queries and snippets that exit Play
Mode must remain executable through the main-thread queue. Individual Unity APIs
may still reject an operation; execution returns their actual errors.

Cancellation is cooperative. A terminate request asks the target execution to
cancel and does not imply that arbitrary Unity work can be rolled back. Cancelling
an MCP or CLI await, losing a socket, or reaching a client timeout only stops the
wait; it does not prove whether dispatched work ran. Such an outcome is unknown
and must not be replayed automatically.

Attach execution progresses through `queued` and `running` to `completed`,
`failed` or `cancelled`. `lost` means the execution record can no longer be
identified in the selected process and domain. `unknown` means the client cannot
determine the outcome after dispatch. `unity.wait` may observe these states and
may request cooperative termination. Terminal records have bounded retention;
an expired execution ID returns `lost` and never starts the work again.

The Attach host compiles each snippet with a fully qualified entry type and sends
that type with the assembly path. The payload loads exactly that type and invokes
its public static `Run` method. It must not scan the assembly or fall back to a
hard-coded type name. Unity 6.7 and later report `entityId` as a decimal string to
preserve its full precision on Mono as well as CoreCLR. Earlier Mono Editors retain
the numeric `instanceId` contract.

Snippet compilation reuses fingerprints and Roslyn metadata for unchanged
references within one Editor process and bridge generation. The cache must not
lock files or change the content-based output identity. Release metadata when
references change or disappear, after one idle minute, on generation change or
when the last task leaves the Editor, without forcing garbage collection.

Mono uses the Editor's managed JSON library when available. Otherwise Attach provides
its own offline dependency for compilation and startup, without requiring a project
package or an Editor installation change.

The CLI and MCP server await normal calls rather than creating an independent job
broker. The native DotCraft plugin may return an execution ID and use
`unity.wait` for bounded background waiting, but ownership remains with the same
DotCraft task and selected Editor.

## Attach lifecycle and recovery

Attach uses a stable per-user rendezvous keyed by Unity process ID and process
start time. Its metadata identifies the project, bridge protocol, runtime identity,
domain epoch, bridge session and generation. Requests must match the rendezvous
token and generation; protocol, runtime, process, project or generation mismatches
are rejected before new work is dispatched.

Bootstrap dispatch is serialized across clients and recorded in a dispatch journal
before injection. If dispatch has no proven outcome, clients observe the existing
journal and wait for a valid handshake for up to 60 seconds; cancellation and
target exit end that wait earlier. A timeout leaves the journal intact, and no
wait path injects again. A successful Mono bootstrap queues an idempotent main-thread
bridge start and permits later dispatch within the domain. A successful CoreCLR
bootstrap queues a main-thread start that the host observes until it establishes a
bridge or reports failure. A timeout does not permit a second CoreCLR dispatch.

A bridge that answers from the current generation without completing metadata has
a busy Editor main thread. Clients wait up to 60 seconds for its handshake and then
report the Editor as busy; they never dispatch a bootstrap to a live bridge.

Each execution also carries an ID and domain generation. Duplicate starts return
the existing record, while missing or expired records return `lost` rather than
replaying work.

Each Attach service instance owns an independent client lease. Connecting adds or
refreshes that lease; disconnecting or disposing releases only that client after
its own task selections no longer need the bridge. Other live clients keep the
bridge eligible for lifecycle recovery.

Mono Domain Reload invalidates the old managed bridge, generation and execution
contexts. A native lifecycle observer survives the managed domain and coordinates
at most one bootstrap dispatch per observed domain epoch, after the replacement
domain completes a Unity Editor update. Assembly loading alone is not sufficient
evidence that bridge startup is safe. Native callbacks only capture lifecycle
evidence. Managed and Unity calls occur outside those callbacks.

A CoreCLR Code Reload invalidates the target's active Attach generation and its
execution handles. A snippet can discover project types at runtime, so Attach cannot
keep an old execution alive based on a compile-time dependency list. Before reload,
the bridge stops accepting work, detaches its callbacks and releases its previous
assembly-context references. After Unity reports reload completion, the persistent
initializer activates a new bridge at most once for the new generation if a client
lease is still valid. The new bridge uses the current project context. Compilation
or a Play Mode transition without an actual reload does not change the generation.

Recovery is complete only after a fresh main-thread handshake for the affected
generation returns matching metadata. A disconnect, log silence or fixed delay is
not evidence of a reload, and a compilation failure without reload is not a
recovery event. Recovery never replays user operations.

## Editor state and notifications

The Attach bridge publishes the Editor state the agent needs between calls in a
state record next to its rendezvous: bridge generation, domain epoch, play mode
(edit, playing or paused), whether scripts are compiling, whether an assembly reload
has begun, and the latest script compilation. The bridge rewrites the record from
the Editor main thread when one of those values changes, and only while it is
active, so the record never claims more than the bridge observed. A record whose
connection is not ready describes the Editor as of its last reload, not its current
state. A compilation
carries a sequence number, its outcome and a bounded list of compiler errors. A
fresh bridge carries the previous compilation forward, because the compilation
that triggered a reload finished in the domain that reload discarded.

The native plugin turns that record into one world-state section for each task
that has selected an Editor. The section names the project, Editor version and
PID, the connection (ready, reloading scripts, or no longer running), play mode,
compilation state and the errors of a failed compilation. It is read from the
record and never contacts the Editor, so it is cheap at every sampling boundary
and silent while nothing changes. When a task disconnects or its Editor exits,
the section says so once and then stays silent.

`unity.recompile` and the standalone `unity_recompile` import changed assets and
request one script compilation, then wait for that request's compilation, identified
by its sequence number, rather than one that was already running. A failed
compilation returns its errors. A successful one waits for the resulting Domain
Reload or Code Reload to finish recovery, or for the Editor to settle without a reload. The request
is sent once; a wait that ends before the outcome returns the current state and the
baseline sequence, and leaves the outcome to the world-state section or, for the
standalone tool, to status. A compilation publishes its sequence when it starts, so only
a newer finished record is an outcome.

A background execution that continues running after its initial wait is tracked as a
DotCraft background task (`kind = "unity"`, task id `unity_<hex>`). While running, it
counts toward the owner thread's background work, appears in `/tasks`, and can be
cooperatively stopped through `TaskStop` or `/tasks stop` in addition to `unity.wait`.
When it finishes without already being observed through `unity.wait` or settled by
`TaskStop`/`/tasks stop`, the plugin delivers one `<task_notification>`
(`triggerKind = "task:unity"`) through `IBackgroundTaskNotifications` with idempotent
notification identity `unity:<executionId>`. Session Core owns guidance admission,
queued delivery and wake policy. Notifications report outcomes only; they never replay
or resume work.

## Compatibility and safety invariants

- The bridge protocol is explicitly versioned. Unsupported protocol versions fail
  closed rather than attempting a best-effort call.
- Compatibility is decided by protocol version, never by matching product release
  versions.
- Attach runtime identity covers the host runtime, target runtime profile, injected
  payload, private dependencies and native bootstrap. A different identity requires
  a fresh Editor process. The client must not replace a live bridge in place.
- Domain generation and bridge session identity prevent handles from crossing a
  reload or attaching to a replacement bridge.
- The native DotCraft plugin uses DotCraft contracts supplied by its host. It must
  not bundle or shadow host runtime assemblies; private implementation dependencies
  remain isolated from those host identities.
- Unsupported platform or native lifecycle capabilities return an explicit error.
  They must not degrade into an unverified injection or recovery path.
- No transport failure, timeout, cancellation, reload or recovery condition
  authorizes automatic replay of a user operation.
