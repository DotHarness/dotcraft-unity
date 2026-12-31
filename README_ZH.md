<div align="center">

![intro](https://github.com/DotHarness/resources/raw/master/dotcraft-unity/banner.png)

[English](./README.md) · [DotCraft](https://github.com/DotHarness/dotcraft) · [License](./LICENSE)

面向 Unity Editor 的统一 Agent 集成与自动化。

</div>

## 它能做什么

Agent 可以在运行中的 Unity Editor 里执行 C#，编译脚本并读取错误，随时掌握 Play Mode 和脚本重载状态，而且不需要往项目里安装任何东西。如需在 Editor 内聊天，请安装 [Unity ACP](https://github.com/DotHarness/unity-acp)。

支持 Windows x64 上的 Unity 2021 至 Unity 7 Alpha。

## 安装

### DotCraft

打开 **Plugins**，安装 **Unity**，然后点击 **Try in chat**。

![DotCraft 中的 Unity 原生插件](https://github.com/DotHarness/resources/raw/master/dotcraft-unity/dotcraft-unity-plugin.png)

### Codex

在 **Plugins** 中选择 **Add a marketplace**，输入 `DotHarness/dotcraft-unity`，然后安装 **DotCraft Unity**。

![Codex 中的 DotCraft Unity 插件](https://github.com/DotHarness/resources/raw/master/dotcraft-unity/codex-dotcraft-unity-plugin.png)

### 其他 Agent

将 [`Plugins/dotcraft-unity/skills/dotcraft-unity`](./Plugins/dotcraft-unity/skills/dotcraft-unity) 复制到 Agent 的 Skills 目录，然后安装 CLI：

```powershell
irm https://github.com/DotHarness/dotcraft-unity/releases/latest/download/install.ps1 | iex
```

## 开始使用

在 Unity 中打开项目，然后告诉 Agent 你想做什么，例如：

> 检查当前场景，列出所有根 GameObject，并找出缺失脚本的对象。

![C# 自动化如何与 Unity Editor 协作](./Documentations/csharp-automation-how-it-works.svg)

## 本地存储

在 Windows 上，CLI、MCP 服务器和插件默认共用 `%LOCALAPPDATA%\dotcraft-unity`。启动前设置 `DOTCRAFT_UNITY_HOME` 可更改目录。例如，在 GitHub Actions 的 PowerShell 步骤中使用当前任务的临时目录：

```powershell
$env:DOTCRAFT_UNITY_HOME = Join-Path $env:RUNNER_TEMP 'dcu'
```

使用 Mono 时，请选择较短的本地私有路径。连接同一个 Editor 的所有客户端都要使用相同的路径，独立的 CI 任务则应使用各自的路径。

工具将编译后的代码片段存放在 `cache`，共享组件存放在 `runtime`，连接文件存放在 `sessions`。Editor 已退出且相关文件连续 24 小时没有更新时，后续连接会尝试清理该 Editor 的代码片段缓存和会话文件。

## License

[Apache License 2.0](./LICENSE)
