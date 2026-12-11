# Architecture

A .NET 10 modular monolith keeps the domain in Salad.Core and the CLI, storage, providers, context and workspace services in Salad.Cli. The executable constructs its adapters explicitly. There is no service process to install. SQLite operations are short, synchronous transactions. Provider processes, pipe reads, context reads and Git operations use asynchronous I/O.

## Plans and state

The version 1 plan owns a list of work items. Each task names its incoming dependency edges by stable task ID. Work items and edges inherit the plan schema version. The project, run, attempt, result, agent profile and event outputs carry a version. The SQLite schema has a separate migration number.

IDs start with a lowercase letter and contain up to 48 lowercase letters, digits or hyphens. Version 1 accepts 1–64 tasks. Each task declares an objective, title, nonempty acceptance criteria, exact file scope, input files, deliverables, provider, context bytes and timeout. Optional `contracts` name required shared text inputs. A task can list a subset of its prerequisites in `reviewedDependencies` to require a human decision before consuming those commits. An existing destination must be included in the assembled context to be replaced. Files must have portable relative paths. Hidden names and reserved or credential-bearing names are excluded.

Planning validates the dependency graph, resource limits, provider assignments and declared write scopes. Unordered tasks cannot claim overlapping paths, including case-insensitive matches and directory/file collisions. A dependency chain may update a previously produced file. Import revised JSON under a new ID. Saving the same plan again is idempotent. Starting a run explicitly selects an immutable plan ID and records the baseline commit.

SQLite schema 3 stores the project, its default planner, immutable plans, runs, numbered attempts and ordered events in `.salad/state.db`. Older projects acquire the offline `fake` planner when migrated. Repeating `init` preserves the selection unless the caller names a planner. A one-off `--planner` on `plan` applies to that objective. Use `plan --show ID --json` to export the exact saved plan for editing under a new ID.

UTC events record creation and state changes. State updates and transition events share a transaction. Migrations run transactionally and reject newer schemas. SQLite WAL supports readers and a separate cancellation writer. Opening an up-to-date store for inspection skips the migration write transaction. The state directory has its own ignore file. Unix initialization requests owner-only directory permissions. Windows inherits the parent ACL.

## Scheduling and recovery

The coordinator holds an exclusive file handle on `.salad/coordinator.lock` for the run. Each graph pass considers only tasks whose prerequisites all succeeded. Up to eight tasks can run globally. The fake provider admits two concurrent tasks, each real provider admits one. Failed branches block their dependents. Other ready branches continue.

| Current state | Permitted next states |
| --- | --- |
| Pending | Ready, Blocked, Cancelled |
| Blocked | Ready after prerequisites succeed, or Pending while their human review is outstanding |
| Ready | Running, Cancelled |
| Running | Succeeded, Failed, Cancelled, Interrupted |

A retry inserts a new numbered Pending attempt. Three attempts per task is the limit. Each attempt has a new branch and worktree. Status and review reconcile stale Running records when they acquire the coordinator lock. Run and resume reconcile before scheduling. The filesystem releases the handle after coordinator death. A process that was killed can leave child processes or evidence in a worktree. Inspect these before authorizing a retry.

A second CLI can set the cancellation flag in SQLite. The coordinator checks it between dispatches and at roughly 150 ms intervals during active work. Cancellation stops new launches and requests termination of child process trees. A task already committed at the cancellation boundary may succeed. Pending and ready tasks are marked Cancelled. A timeout marks the running attempt Failed. Inspect interrupted and cancelled attempts before using `resume RUN --retry task-a,task-b`. Successful attempts retain their original results. Eligible pending tasks and newly unblocked dependents proceed on resume.

If the coordinator dies after a cancellation request, recovery marks previously running attempts Interrupted and unstarted attempts Cancelled. It does this before authorizing any named retries. Retrying one task leaves the other cancelled attempts available for individual inspection.

## Context and handoffs

Context is a UTF-8 prompt built in deterministic path order. It contains the typed task, relevant root and nested AGENTS.md files, required contracts, selected inputs and compact results from direct prerequisites. A result records a summary, changed paths, contracts, checks, issues and next steps. The manifest records path names, omission reasons, prompt byte count and SHA-256. SQLite stores the manifest and handoffs. The assembled prompt stays in memory.

When a task selects an existing file as both input and deliverable, its full original takes priority over optional inputs. A replacement that cannot fit in the budget fails before the agent is called.

Task context limits range from 1,024 to 262,144 bytes. Text files have a 64 KiB cap. Optional missing, ignored, binary and oversized files are omitted whole. Required instructions, contracts and task data must fit. Git ignore rules apply even to explicitly named tracked files. An optional root `.saladignore` adds independent exclusions. Use one filename or glob per line. A slash anchors a pattern at the repository root. A basename pattern matches any component. `*` and `?` are case-insensitive wildcards. A directory match excludes descendants. Blank lines and leading `#` comments are supported. Negation is unsupported. Symlinks, reparse points and Git symlink/submodule entries are rejected.

Salad's byte budget measures its own prompt. Provider system instructions, provider-side context and billing are independent. Usage events carry only fields the CLI reported. No usage event means unknown.

## Git integration and review

Runs start from a clean, committed primary checkout. Each attempt gets a branch named `salad/RUN/TASK-N` under `.salad/trees/RUN/TASK-N`. The coordinator merges the recorded commit of each successful direct prerequisite into that attempt in task-ID order. Git handles shared ancestry. A conflict stops the attempt and preserves its index and files. The task's diff base is the integrated commit. This keeps inherited changes out of its own review diff. Integration between scratch branches happens before downstream context assembly. For a declared reviewed dependency, the coordinator exits with code 4 and reports the task IDs awaiting approval. Inspect its commit and record the result with `salad review RUN --task ID --decision approved --test-evidence "command and result"`. A changes-requested decision keeps the dependent pending. Resume the run to consume the approved commit. The handoff includes the latest human decision and test evidence. Review writes need the coordinator lock. The maintainer separately reviews changes before applying them to a project branch.

Adapters return bounded full-file UTF-8 proposals. The coordinator checks every path and the complete proposal before writing, stages exact deliverables, checks actual changed paths, records a commit when needed and runs `git diff --check`. This last check detects patch whitespace errors. Project tests require a reviewer and have separate acceptance status.

Git subprocesses disable hooks, system/global configuration, fsmonitor, recursive submodules and remote transport. Repository-local external filter, merge and diff drivers are unsupported. Use a local filesystem and a trusted repository, Git binary, operating-system account and provider installation. Worktrees share Git metadata, and local users with write access can race filesystem checks. A Git worktree does not provide host security isolation.

Explicit `cleanup RUN` removes successful, clean worktrees after checking their location, branch, HEAD and ignored/untracked files. Branches and commits remain reviewable. Inspect failed attempts manually. To retire all data, first preserve needed results, remove owned worktrees with Git and archive or delete the local `.salad` directory with all coordinators stopped. Deleting the database removes plans, history, manifests and cancellation records. There is no automatic expiry.
