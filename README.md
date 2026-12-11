# Salad

Different agents. One team.

Salad is a local-first CLI for splitting coding work across agents. Review a saved plan, run independent tasks concurrently and inspect each task's patch before integrating it. A task receives selected files, applicable instructions and structured prerequisite results. Its coordinator owns the writes to its Git worktree.

**Unreleased MVP.** The fake workflow has been exercised on Linux. The repository includes a three-OS CI matrix. The standard SDK build, tool package, Windows, macOS and paid provider sessions still need verification.

## Prerequisites and installation

Install Git with worktree support (2.35 or newer) and the .NET 10 SDK on Linux, macOS or Windows. Check `git --version` and `dotnet --list-sdks`. The initial restore needs NuGet access or a prepopulated package cache. The installed CLI needs the .NET 10 runtime and Git. The fake demo needs no accounts or API keys. [Microsoft .NET downloads](https://dotnet.microsoft.com/download/dotnet/10.0)

From the Salad source directory, build and install a tool in the ignored artifacts directory.

```sh
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
dotnet pack src/Salad.Cli -c Release --no-build -o artifacts
dotnet tool install Salad.Cli --version 0.1.0-alpha.1 --tool-path ./artifacts/tools --source ./artifacts
```

To exercise the CLI directly from source, use `dotnet run --project src/Salad.Cli -- --help`.

## Five-minute offline demo

Assuming the source directory is named `Salad`, create a disposable sibling Git repository. The commands work in a POSIX shell or PowerShell. On Windows the tool executable is `salad.exe`.

```sh
cd ..
mkdir salad-demo
cd salad-demo
git init -b main
git -c user.name=Demo -c user.email=demo@localhost -c commit.gpgSign=false commit --allow-empty -m "Initial demo"
../Salad/artifacts/tools/salad init
../Salad/artifacts/tools/salad plan --demo
../Salad/artifacts/tools/salad run offline-demo --max-parallel 2
```

The plan lists two independent tasks (`design` and `checks`) and a `summary` that depends on both. The run prints an ID such as `r-…` to stderr as soon as it is created. Substitute your ID for `RUN_ID`.

```sh
../Salad/artifacts/tools/salad status RUN_ID
../Salad/artifacts/tools/salad logs RUN_ID --task summary
../Salad/artifacts/tools/salad review RUN_ID
git status --short
```

The summary worktree contains all three files. Review displays each task's own diff, commit, patch check and pending human acceptance. Open a reported worktree to run the project's tests. You can attach the result to its commit using the review command below. Integrating a commit into your own branch is a separate human action.

## Commands

| Command | Result |
| --- | --- |
| `salad init [--planner fake\|codex\|claude]` | Initialize Git-ignored project state. An explicit planner becomes the default for future objectives in this checkout. |
| `salad agents list` | List providers, installed versions and concurrency limits. |
| `salad agents doctor [--provider NAME]` | Probe executables and required CLI flags without a model request. |
| `salad plan "objective"` | Draft a plan using the project's planner. Fresh projects default to the offline fake demonstration. |
| `salad plan --demo` | Save and display the three-task offline plan under the ID `offline-demo`. |
| `salad plan --show PLAN_ID [--json]` | Reopen or export the saved specification, including its constraints and required human reviews. |
| `salad plan "objective" --planner codex` | Ask Codex to propose tasks for the objective. Claude is also supported. This makes a provider call. |
| `salad plan --file path.json` | Validate and save a manually authored plan. Review its provider assignments, exact paths, dependencies and limits. |
| `salad run PLAN_ID [--max-parallel N]` | Start the selected saved plan from a clean committed baseline. |
| `salad status RUN_ID` | Show run metadata and all attempts. Reconcile interrupted work when the coordinator lock is free. |
| `salad logs RUN_ID [--task ID]` | Show ordered events, the context manifest and any reported usage. |
| `salad cancel RUN_ID` | Request cancellation from a second terminal. Ctrl+C also cancels a foreground run. |
| `salad resume RUN_ID [--retry ID[,ID...]]` | Continue eligible work. Name failed, cancelled or interrupted tasks to authorize fresh attempts. |
| `salad review RUN_ID` | Inspect task diffs, evidence, conflicts and worktree locations. |
| `salad review RUN_ID --task ID --decision approved --test-evidence "command and result"` | Attach a human decision and test evidence to the task commit. |
| `salad cleanup RUN_ID` | Remove clean worktrees for successful attempts. Branches and history remain available. |

Use `--json` for structured stdout and `--help` for usage. Exit codes are 0 for success, 1 for failed execution or unavailable capabilities, 2 for invalid input, 3 for a busy coordinator, 4 for a required prerequisite review and 130 for cancellation. Status and review succeed when inspection succeeds, including for failed runs.

## Real providers

Install the desired provider CLI and authenticate with its official tool. Use `codex login` or `claude auth login`, then `salad agents doctor --provider codex` or `--provider claude`. Windows needs a native executable on PATH. Unknown or incompatible restricted-mode flags stop the call. See the provider guide for the checked versions, invocation and limitations. [Agent protocol](docs/agent-protocol.md)

For a first editing run, copy the example plan outside the target checkout. Change its ID, replace its tasks with a small change, select the provider and explicitly list any existing destination files in `inputs`. Import it with `plan --file`, review the plan and use its ID with `run`. Generating a plan with a real provider sends the objective and schema example. Executing a real task sends its assembled context to that provider and may incur charges. [Manual plan](examples/offline-plan.json)

To use a real planner by default for this checkout, run `salad init --planner codex` or `salad init --planner claude`. Subsequent `salad plan "objective"` commands call that provider. Switch back with `salad init --planner fake`. The explicit `--demo` and `--file` modes always work offline.

## Architecture and limits

`Salad.Core` owns the plan format, file-scope checks, DAG rules and transitions. `Salad.Cli` composes the scheduler, SQLite store, process runner, context assembler, Git workspaces and adapters. They ship as one process. `tests/Salad.Tests` contains domain, adapter and temporary-repository integration cases.

The MVP supports exact-path UTF-8 text file creation and replacement. It takes file proposals from providers, validates them, writes the accepted files and commits on a task branch. Provider code execution, automatic functional tests, deletions, renames, desktop UI, distributed workers and deployment are outside this release. A successful attempt records validated deliverables. Functional acceptance belongs to the reviewer. [Architecture and recovery](docs/architecture.md)

Use trusted local repositories, provider installations and operating-system accounts. Worktrees coordinate files. Provider permissions constrain agent tools. The context collector rejects links and common credential paths, but ordinary source files can contain secrets. Review selected inputs before a real run. Keep local plans, worktrees and review output private. Salad sends no telemetry. [Security policy](SECURITY.md)

## Contributing and license

Build, test and submit changes using the contributor guide. The manual checks and reproducible fake workload cover the remaining platform and performance validation. [Contributing](CONTRIBUTING.md) · [Code of conduct](CODE_OF_CONDUCT.md) · [Manual testing](docs/manual-testing.md) · [Performance](docs/performance.md) · [Changelog](CHANGELOG.md)

Salad is licensed under Apache-2.0. External agent CLIs use their respective provider licenses and terms. [License](LICENSE) · [Third-party notices](docs/third-party.md)
