# Tools

This directory contains the standalone CLI, Attach runtime, DotCraft plugin, and release scripts. Unity does not import it.

## Release build

Install the .NET 10 SDK and Visual Studio C++ x64 build tools, then run:

```powershell
pwsh -File Tools/scripts/build.ps1 -OutputDirectory .artifacts/release
```

## Test

```powershell
dotnet test Tools/tests/DotCraft.Unity.Cli.Tests/DotCraft.Unity.Cli.Tests.csproj -c Release
dotnet test Tools/tests/DotCraft.Unity.Attach.Tests/DotCraft.Unity.Attach.Tests.csproj -c Release
```

## Verify a running Editor

Use an isolated Windows x64 project for live acceptance. For CoreCLR, add this fixture to
`Assets/Editor/DotCraftAttachFixture.cs` before starting the a23 Editor:

```csharp
public static class DotCraftAttachFixture { public static int Value => 44; }
```

Run `Tools/scripts/run-editor-acceptance.ps1` with the Editor PID, project path, and an evidence
path outside the Unity project. `-Scenario CoreClrSmoke` checks that Attach leaves project
inputs unchanged. `-Scenario CoreClr` also edits the fixture to verify compilation errors and
two Code Reloads. `-Scenario Mono` runs the Mono acceptance suite. Either reload scenario
requires `-AllowProjectMutation`. Pass `-CandidateLibraryDirectory` to verify a built package
rather than the current source.
