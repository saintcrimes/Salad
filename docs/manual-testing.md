# Manual testing

Start in a disposable repository. Record the OS, CPU architecture, Git version, SDK version, provider version and commit tested. Keep run IDs and sanitized evidence with your report.

## Set up

| Platform | Checks |
| --- | --- |
| Linux | Install the .NET 10 SDK and Git from your distribution or Microsoft. Verify `dotnet --list-sdks` includes a 10.0 SDK. Use a local filesystem supporting file locks. |
| macOS | Install an SDK matching your Apple Silicon or Intel architecture and Git. Run the same build and demo commands from Terminal or PowerShell. |
| Windows | Install the .NET 10 SDK and Git for Windows. Use PowerShell in a short, local path. Check `Get-Command git,dotnet`. For real providers check `Get-Command codex.exe` or `Get-Command claude.exe`. |

From the Salad source directory, run `dotnet restore`, `dotnet build -c Release --no-restore` and `dotnet test -c Release --no-build`. Pack and install to the local tool path as in the README. Initial installation needs the package source or a populated cache. After installation the fake workflow works offline. [Quickstart](../README.md)

## Offline acceptance scenarios

1. In the disposable checkout, save `git rev-parse HEAD`. Follow the three-task demo. Verify both roots succeed, the join has their files, the manifest reports context bytes, and the original HEAD and `git status --short` match the starting state.
2. Open a task's worktree. Read its diff, check the deliverables against the acceptance criteria and run the project's own tests there. A reported `git diff --check` result is only a patch check.
   To exercise reviewed handoffs, copy the example with a new plan ID and add `"reviewedDependencies": ["design"]` to the summary task. Expect exit 4 after its producers finish. Record the test command and outcome with `review RUN_ID --task design --decision approved --test-evidence "your observed result"`, then resume and inspect the join.
3. Save a copy of the example JSON outside the checkout and give it a fresh plan ID. Introduce a cycle, an unknown provider, a path containing `..` or overlapping independent scopes. Each import should exit 2 before a provider runs. [Example](../examples/offline-plan.json)
4. Give the design task a missing required `contracts` path. Import and run. Expect design to fail, checks to succeed and summary to block. Correct the plan under a new ID. An existing run always uses its original plan and commit.
5. Add and commit a small AGENTS.md, an optional input, a required contract and a `.saladignore` entry. Run with a tight context budget. Inspect the Context log for included and excluded paths. A required instruction that exceeds the budget fails the task. On a symlink-capable host, check a link to a harmless temporary file is rejected.
6. For a repeatable cancellation test, run `dotnet test --filter FullyQualifiedName~AnotherCliProcessCancelsActiveCoordinator`. The fixture holds an active adapter, invokes a second CLI process and checks every final state. On a longer manual run, issue `salad cancel RUN_ID` from another terminal or press Ctrl+C in the coordinator. Inspect status and explicitly name any retries.
7. For a deterministic lost-coordinator test, run `dotnet test --filter FullyQualifiedName~StaleRunningAttemptRequiresNamedRetry`. To rehearse it manually, stop only the disposable coordinator process while its status is Running. Open `salad status RUN_ID`, inspect retained files and check for leftover child processes. Resume without flags and verify the interrupted attempt count stays the same. After inspection, authorize a fresh attempt with `salad resume RUN_ID --retry TASK_ID`.
8. Run `dotnet test --filter FullyQualifiedName~AConflictingPrerequisite` for the isolated Git conflict fixture. Inspect cleanup on a successful run by adding an untracked reviewer note to a successful worktree. `salad cleanup RUN_ID` must preserve that tree and report the local change. Commit history remains available after successful cleanup.
9. Restart the CLI and read status, logs and review again. Try `--json` on success and invalid input. The run ID appears on stderr when execution begins. Machine-readable stdout contains a single JSON value.

## Opt-in provider sessions

Sign in using the provider's own supported flow. Use a repository containing only material you intend to share. Inspect `agents doctor --provider NAME` and the saved plan. Set one task to produce a small text file such as `Greeting.cs`, provide clear acceptance criteria and select one provider. Start with `--max-parallel 1`. A live run may incur usage. Verify a provider version event, context hash, completed structured result, task commit and human-reviewable diff. Usage fields can be absent.

Repeat for the other provider if available. For a concurrency check, assign the two independent tasks to separate providers with disjoint paths and keep the join dependent on both. Test a missing executable, expired authentication or unsupported version using a disposable configuration. The failed task should terminate with a diagnostic and preserve its attempt. [Provider details](agent-protocol.md)

## Verification to date

On December 11, 2026, a temporary clean clone of the source compiled on Linux x64 with Roslyn 5.9, C# 14, .NET runtime 10.0.16 and Git 2.53.0. A local reflection runner executed the repository's xUnit cases using the xUnit assertion sources. **68 passed, 0 failed.** The fallback used a source-built Microsoft.Data.Sqlite assembly and the editor's SQLitePCLRaw and native SQLite libraries.

A separate Linux CLI smoke test read back the saved plan, all three task commits, patch checks, diffs and the summary's prerequisite context manifest. The primary checkout remained clean at its starting commit. Local capability checks passed for Codex CLI 0.174.0 and Claude Code 2.1.345. Adapter fixtures exercised execution and error responses without billed model calls.

The installed .NET host returned exit 155 for `dotnet restore` because it could not find an SDK. Both the Microsoft download host and the distribution mirror failed DNS resolution. Standard SDK restore, Release build and NuGet tool installation, VSTest discovery, hosted CI, macOS, Windows and authenticated provider execution still require verification.

For an interrupted attempt that already created a commit, review reports the observed worktree HEAD and a diff from the recorded base. The attempt stays Interrupted until a human decides what to do.
