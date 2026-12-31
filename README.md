<div align="center">

![intro](https://github.com/DotHarness/resources/raw/master/dotcraft-unity/banner.png)

[中文](./README_ZH.md) · [DotCraft](https://github.com/DotHarness/dotcraft) · [License](./LICENSE)

Unified AI agent integration and automation for Unity Editor.

</div>

## What it does

Your agent can run C# in a running Unity Editor, compile scripts and read the errors, and keep track of play mode and reloads, all without installing anything into your project. For chat inside the Editor, install [Unity ACP](https://github.com/DotHarness/unity-acp).

Supports Unity 2021 through Unity 7 Alpha on Windows x64.

## Install

### DotCraft

Open **Plugins**, install **Unity**, then select **Try in chat**.

![Native Unity plugin in DotCraft](https://github.com/DotHarness/resources/raw/master/dotcraft-unity/dotcraft-unity-plugin.png)

### Codex

In **Plugins**, choose **Add a marketplace**, enter `DotHarness/dotcraft-unity`, then install **DotCraft Unity**.

![DotCraft Unity plugin in Codex](https://github.com/DotHarness/resources/raw/master/dotcraft-unity/codex-dotcraft-unity-plugin.png)

### Other agents

Copy [`Plugins/dotcraft-unity/skills/dotcraft-unity`](./Plugins/dotcraft-unity/skills/dotcraft-unity) into your agent's Skills directory, then install the CLI:

```powershell
irm https://github.com/DotHarness/dotcraft-unity/releases/latest/download/install.ps1 | iex
```

## Use it

Open your project in Unity, then tell your agent what you want, for example:

> Inspect the current scene, list every root GameObject, and find any objects with missing scripts.

![How C# automation works with Unity Editor](./Documentations/csharp-automation-how-it-works.svg)

## Local storage

On Windows the CLI, MCP server and plugin share `%LOCALAPPDATA%\dotcraft-unity`. Set `DOTCRAFT_UNITY_HOME` before startup to override it. For example, in a GitHub Actions PowerShell step:

```powershell
$env:DOTCRAFT_UNITY_HOME = Join-Path $env:RUNNER_TEMP 'dcu'
```

Use a short, private local path for Mono. Use the same path for every client connecting to the same Editor, and separate paths for independent CI jobs.

The tool keeps compiled snippets in `cache`, shared components in `runtime` and connection files in `sessions`. Once an Editor has exited and its files have been idle for 24 hours, a later connection can remove its cached snippets and session files.

## License

[Apache License 2.0](./LICENSE)
