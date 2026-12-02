# CLI connection

Use `dotcraft-unity.exe mcp` to run the MCP server or `call` and `exec` to run a single operation.

## Install

Install the CLI when requested:

```powershell
irm https://github.com/DotHarness/dotcraft-unity/releases/latest/download/install.ps1 | iex
```

Use `Get-Command dotcraft-unity` to locate the executable.

## Attach

Supports Unity 2021 through Unity 7 Alpha on Windows x64. Pass `--pid` to select an Editor when multiple Editors match the project.

## Project and readiness

From the Unity project root:

```powershell
$projectRoot = (Get-Location).Path
dotcraft-unity status --project-root $projectRoot --json
dotcraft-unity status --pid 12345 --project-root $projectRoot --json
dotcraft-unity exec --code 'return Application.unityVersion;' --project-root $projectRoot --json
```

Pass the intended project explicitly when the agent is working outside that Unity project. Otherwise, CLI commands walk upward from the current directory to the nearest directory containing both `Assets` and `ProjectSettings`. MCP always requires `--project-root`.

`status` and `tools list` / `tools describe` never inject. `status` lists matching project/PID candidates
with `editorState`, the record each bridge last published: connection, play mode, compiling and
reloading flags, and the latest compilation's sequence and outcome. It is absent until the Editor
has been attached, and a `connection` other than `Ready` means it stopped at the last script
reload. Status does not establish Editor readiness. An `exec` version probe performs a real call and can attach.

## Execute C#

`exec` maps to `unity_execute_csharp`. Choose exactly one of `--code`, `--path`, or `--stdin`. Set `$skillRoot` to the installed dotcraft-unity skill directory:

```powershell
dotcraft-unity exec --path (Join-Path $skillRoot 'scripts/console-read.cs') --project-root $projectRoot --json
dotcraft-unity exec --path '.craft/scripts/inspect.cs' --args-file .\args.json --project-root $projectRoot --json

@'
var label = "A quoted value";
return new { label, unityVersion = Application.unityVersion };
'@ | dotcraft-unity exec --stdin --project-root $projectRoot --json
```

Resolve bundled script paths against the installed skill directory and pass their absolute paths directly. Do not copy them into the project. Relative `--path` values resolve against the selected project root, and the CLI reads the script before dispatch. In contrast, `--args-file` and `--arguments-file` are read by the CLI relative to the shell's current directory.

Use `--args <JSON object>` or `--args-file <file>` to populate the snippet's `Args` JObject. Use a UTF-8 file for JSON containing quotes, backslashes, or multiline content to avoid PowerShell native-argument quoting differences. `--args-file -` reads JSON from stdin, but cannot be combined with `--stdin` code. For Unicode pipelines in Windows PowerShell, set `$OutputEncoding = [System.Text.UTF8Encoding]::new($false)`; JSON files avoid this pipeline encoding dependency.

`--mode` defaults to `editor`; `playmode` requires the selected Editor already to be in Play Mode
and does not change it. Snippets get `Args`, `ctx`, and `cancellationToken`. Use
`await ctx.WaitFrame()` or a bounded `WaitUntil` for work across editor updates; MCP/CLI wait for
completion without detached jobs. Snippets import `DotCraft.Unity`, which provides `Dcu`.

## Discover and call tools

```powershell
dotcraft-unity tools list --project-root $projectRoot --json
dotcraft-unity tools describe unity_recompile --project-root $projectRoot --json
dotcraft-unity call unity_execute_csharp --arguments-file .\request.json --project-root $projectRoot --json
```

`tools` returns the two tool definitions. `call` accepts only those names and rejects others
without dispatching them.

`call` accepts `--arguments <JSON object>` or `--arguments-file <file|->`, with `{}` as the default. Only one input may consume stdin.

## Results, failures, and reloads

Use `--json` for agent workflows. Stdout contains one JSON object, and diagnostics go to stderr. `call` and `exec` use the common result envelope: `success`, `name`, `result`, `text`, `errorCode`, `errorMessage`, and `durationMs`. They do not flatten or parse the script's return value. Inspect domain-specific fields inside `result` as well as `success`.

Exit codes are `0` for success, `1` for tool/connection failure, `2` for invalid input, and `130` for Ctrl+C. In PowerShell, capture `$LASTEXITCODE` immediately after the native command; a nonzero native exit does not necessarily throw an exception.

Attach waits for its execution to complete using bounded transport waits.
Cancellation is cooperative, and stopping a caller's wait does not prove that Unity stopped.
`UnityUnavailable` reports an unavailable or ambiguous Attach target. Attach can report `UnityExecutionLost` or `UnityOutcomeUnknown` when a dispatched execution's result cannot
be recovered. Never automatically replay a dispatched request.

For compilation or script reload, follow [compilation-and-reload.md](compilation-and-reload.md) and
use `recompile`:

```powershell
dotcraft-unity recompile --pid 12345 --project-root $projectRoot --json
```

It sends one request, then waits up to `--wait-ms` (default 60000, at most 120000) for that
compilation and bridge recovery after any resulting script reload. Success reports whether a reload
happened. `CompilationFailed` carries the compiler errors in `result.errors`.
`RecompileStillRunning` means the wait ended first: do not run it again. Follow
[compilation-and-reload.md](compilation-and-reload.md) to wait for it. After success, make a new
read-only probe and inspect the Console.
