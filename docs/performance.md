# Measuring local runs

Use the same baseline commit, SDK, Git, filesystem and machine for comparisons. Record power mode, CPU count, available RAM and whether caches are warm. Keep first-run measurements separate from repeated runs. The fake agent does no model work and reports no token usage.

## Reproducible workload

In the disposable README repository, import `examples/offline-plan.json` from the source checkout. The saved plan ID is `example`. Run it repeatedly against the same primary commit. Each run creates fresh task branches.

```sh
salad run example --max-parallel 1
salad run example --max-parallel 2
salad logs RUN_ID --json
salad review RUN_ID --json
```

Do one warmup, then collect at least five runs per setting. Record individual observations, median and range. The two producer tasks plus the dependent consumer exercise startup, Git integration, context hashing, SQLite event writes and scheduling. A three-task run includes real Git/process and storage costs.

| Metric | Measurement |
| --- | --- |
| Coordinator overhead | Compare recorded Ready → Running and Completed → next eligible Running times. For scheduler-only profiling, use the barrier-controlled adapter in the concurrency tests and instrument the dispatch loop separately. |
| Process streaming | Feed a controlled provider fixture a fixed-size JSONL transcript. Measure elapsed time from first input to parsed completion. Vary record size and include malformed/oversized cases. Record bytes, event count and pipe limits. |
| Context | Read per-task Context events for UTF-8 bytes, hash and skipped files. Repeat with committed text inputs of fixed sizes and budgets. |
| Wall time | Use a monotonic timer around the CLI. PowerShell provides `Measure-Command`; POSIX shells provide `time`. Include the exit code. |
| Peak memory | Sample the coordinator and Git/provider child processes separately with OS process tools. On Linux, GNU `/usr/bin/time -v` also reports maximum resident set size. Report the sampling interval and whether children are included. |
| Provider usage | For an opt-in real run, retain only counters the provider emitted. Keep missing metrics unknown. Compare like-for-like models and versions. |

For scaling, extend the example with 4, 8 and 16 disjoint producer tasks and one join under new IDs. Compare global concurrency 1 and 2 first. Independently vary context bytes and task count to distinguish assembly time from Git and SQLite costs. Record worktree disk usage before explicitly cleaning successful worktrees. No performance improvement or throughput target has been established.

## Linux preview observation

On December 11, 2026 the runtime-built Linux x64 preview ran `examples/offline-plan.json` against an empty committed repository on tmpfs. The host used .NET runtime 10.0.16, Git 2.53.0, the performance CPU governor and a process affinity of 13 logical CPUs. About 3.1 GiB of RAM was available just after the experiment. Each observation timed a new CLI process with a monotonic clock. The two settings used the same baseline, one warmup each, then five measured runs each in alternating order.

| Global concurrency | Observed wall times (seconds) | Median (seconds) |
| --- | --- | --- |
| 1 | 0.421, 0.414, 0.412, 0.417, 0.442 | 0.417 |
| 2 | 0.492, 0.500, 0.493, 0.495, 0.548 | 0.495 |

All twelve runs completed their three tasks and left the original checkout clean. These times include process startup, Git and SQLite on a memory-backed filesystem. The fake provider returned immediately. Repeating the workload from the SDK Release package on disk would establish a baseline for investigating scheduler and storage costs.
