# Provider protocol

Salad exchanges prompts and bounded file proposals with trusted, separately installed CLIs. The child runs in a fresh temporary directory outside the checkout. The provider receives a request on stdin. Salad validates each returned file, then writes it into that task's worktree. External clients may send the prompt to their model service.

| Adapter | Local probes | Execution policy |
| --- | --- | --- |
| fake | Built in | Deterministic local output. No network or external process. |
| codex | Version, exec help, effective feature values | Noninteractive JSONL, read-only sandbox, approval policy never and an ephemeral session. The launch requires the shell tool, browser tools, computer use, code mode and its host, local image viewing, image generation, plugins, apps, hooks, multi-agent tools and permission requests to be disabled. Project-document loading, shell environment inheritance and web search are off. The launch supplies an empty MCP configuration. |
| claude | Version and help | Print mode, verbose stream JSON, restricted mode, safe mode, empty tool list, strict MCP, disabled skills, dontAsk permissions and session persistence disabled. |

Linux help was checked for Codex CLI 0.174.0 and Claude Code 2.1.345. Use official authentication with the account authorized for the project. Salad never automates login or reads token files. Doctor checks executable capabilities. Use `codex login status` or `claude auth status` privately to check authentication. Managed provider restrictions still apply. The read-only Codex sandbox governs writes. Host read isolation and tool enforcement depend on the installed client and OS. A trusted provider necessarily has access to its own credentials. Native Windows executables are required. Salad never evaluates .cmd, .bat or shell strings. OS-specific enforcement and authenticated requests still need opt-in verification. [Codex noninteractive reference](https://developers.openai.com/codex/noninteractive/) · [Claude CLI reference](https://code.claude.com/docs/en/cli-reference)

Salad checks the effective Codex feature values with the same per-invocation overrides before passing any task data. Missing or active required controls fail the call. The shell-tool control disables model command tools. Current Codex versions can keep the unified-exec implementation enabled independently of that control. The provider and administrator-managed settings are part of the trust boundary. [Codex configuration reference](https://learn.chatgpt.com/docs/config-file/config-reference)

## Wire format

The task response is one JSON object containing a `files` map. The exact keys must equal the task's declared deliverables. Each value is complete text. The aggregate file content limit is 256 KiB. A provider may propose code, but Salad does not execute its proposal. Existing files must be selected as context for replacement. An example response follows.

```json
{"files":{"src/Greeting.cs":"public static class Greeting { public const string Text = \"Hello\"; }\n"}}
```

Codex needs a completed agent message and a successful turn completion. Claude needs a successful result envelope. A successful exit with a missing result, malformed JSON or invalid proposal fails the attempt. Stdout and stderr drain concurrently. Each pipe is bounded to 524,288 UTF-16 code units. The event parser caps event count and emits normalized progress and usage. Raw provider transcripts and stderr are omitted from the event store. Diagnostic redaction is best effort. Review diffs and provider-managed files can contain sensitive content.

## Adding an adapter

Implement `IAgentAdapter` in Salad.Cli. Supply a stable name, bounded positive `AgentProfile.MaxParallel`, capabilities, a safe version probe and an asynchronous `Execute` that honors cancellation. Consume the typed context and emit normalized events without logging the prompt. Return a `Proposal` containing text for exact deliverable paths.

Implement `CheckCapabilities` when the adapter needs runtime restrictions. Built-in external adapters also preflight at execution. Adapter event kinds are limited to Started, Output, Progress, Usage, Artifact, Warning, Error and Completed. The coordinator caps and redacts provider events. Human decisions and coordinator state transitions have separate write paths.

Register the adapter in the CLI composition root. The scheduler and plan validator take provider names from the registered set. Add fixture tests for every supported success/failure envelope, restriction, timeout and output limit. Real model calls are optional manual checks. There is no runtime plugin discovery.
