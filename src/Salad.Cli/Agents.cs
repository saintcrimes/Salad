using System.Text.Json;
using System.Text.Json.Serialization;
using Salad.Core;

namespace Salad.Cli;

public sealed record AgentRequest(WorkItem Task, Context Context, string[] Prerequisites);
public sealed record Proposal(Dictionary<string, string> Files);
public sealed record AgentHealth(AgentProfile Profile, bool Available,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);
public interface IAgentAdapter
{
    string Name { get; }
    AgentProfile Profile { get; }
    Task<string> Version(CancellationToken token);
    Task CheckCapabilities(CancellationToken token) => Task.CompletedTask;
    Task<Proposal> Execute(AgentRequest request, Action<string, string> emit, CancellationToken token);
}

public sealed class FakeAgent : IAgentAdapter
{
    public string Name => "fake";
    public AgentProfile Profile => new(Name, 2, "Deterministic local text proposals");
    public Task<string> Version(CancellationToken token) => Task.FromResult("builtin/1");
    public Task<Proposal> Execute(AgentRequest r, Action<string, string> emit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string prerequisites = r.Prerequisites.Length == 0 ? "none" : string.Join(", ", r.Prerequisites);
        var content = $"# {r.Task.Title}\n\n{r.Task.Objective}\n\nPrerequisites: {prerequisites}\n";
        return Task.FromResult(new Proposal(r.Task.Deliverables.ToDictionary(p => p, _ => content)));
    }
}

public sealed class CliAgent(string name, ProcessRunner? runner = null) : IAgentAdapter
{
    public string Name => name;
    public AgentProfile Profile => new(Name, 1, "Restricted noninteractive text proposals");
    private static readonly string[] Disabled = ["shell_tool", "plugins", "apps", "hooks", "multi_agent", "multi_agent_v2",
        "computer_use", "view_image", "image_generation", "browser_use", "browser_use_external", "in_app_browser",
        "code_mode", "code_mode_host", "remote_plugin", "request_permissions_tool"];
    private static readonly string[] ToolRestrictions = Disabled.SelectMany(f => new[] { "--disable", f }).ToArray();

    public static string[] Arguments(string provider) => provider switch
    {
        "codex" => ["-a", "never", "exec", "--json", "--ephemeral", "--ignore-user-config",
            "--skip-git-repo-check", "--sandbox", "read-only", .. ToolRestrictions,
            "-c", "mcp_servers={}", "-c", "project_doc_max_bytes=0", "-c", "shell_environment_policy.inherit=\"none\"",
            "-c", "web_search=\"disabled\"", "-"],
        "claude" => ["-p", "--restricted", "--safe-mode", "--strict-mcp-config", "--disable-slash-commands", "--tools", "",
            "--permission-mode", "dontAsk", "--no-session-persistence", "--output-format", "stream-json", "--verbose"],
        _ => throw new InvalidDataException("Unsupported CLI.")
    };

    private readonly ProcessRunner invoke = runner ?? Launch;

    private static Task<Output> Launch(string name, IEnumerable<string> arguments, string cwd, CancellationToken token,
        string? input, int limit, Action<string>? stdoutLine) =>
        Processes.Execute(Processes.FindExecutable(name), arguments, cwd, token, input, limit, stdoutLine);

    public async Task<string> Version(CancellationToken token)
    {
        var output = await invoke(name, ["--version"], Path.GetTempPath(), token, limit: 4096);
        if (output.Code != 0) throw new IOException($"{name} version check failed.");
        return Diagnostics.Safe(output.Stdout.Trim());
    }

    public async Task CheckCapabilities(CancellationToken token)
    {
        var cwd = Path.GetTempPath();
        var help = await invoke(name, name == "codex" ? ["exec", "--help"] : ["--help"], cwd, token);
        string[] required = name == "codex" ? ["--ignore-user-config", "--sandbox", "--ephemeral", "--json"]
            : ["--restricted", "--safe-mode", "--strict-mcp-config", "--tools", "--permission-mode", "--no-session-persistence",
                "--disable-slash-commands", "--output-format", "--verbose"];
        var advertised = help.Stdout.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.TrimEnd(',')).ToHashSet(StringComparer.Ordinal);
        if (help.Code != 0 || required.Any(flag => !advertised.Contains(flag)))
            throw new InvalidDataException($"{name} lacks required restricted-mode flags. Check agents doctor.");
        if (name == "codex")
        {
            var flags = await invoke(name, ["features", "list", .. ToolRestrictions], cwd, token);
            var off = flags.Stdout.Split('\n').Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length >= 3 && parts[^1] == "false").Select(parts => parts[0]).ToHashSet(StringComparer.Ordinal);
            if (flags.Code != 0 || Disabled.Any(f => !off.Contains(f)))
                throw new InvalidDataException("Codex could not confirm the required tools are disabled. Check the CLI version and managed policy.");
        }
    }

    public async Task<string> Generate(string prompt, Action<string, string> emit, CancellationToken token)
    {
        await CheckCapabilities(token);
        var cwd = Directory.CreateTempSubdirectory("salad-agent-");
        try
        {
            var stream = new ProviderStream(name, emit);
            var output = await invoke(name, Arguments(name), cwd.FullName, token, prompt, stdoutLine: stream.Accept);
            if (output.Code != 0)
            {
                throw new InvalidDataException($"{name} exited {output.Code} ({FailureReason(output.Stderr)}).");
            }
            return stream.Finish();
        }
        finally { if (!cwd.EnumerateFileSystemInfos().Any()) cwd.Delete(); }
    }

    internal static string FailureReason(string diagnostic)
    {
        string detail = diagnostic.ToLowerInvariant();
        if (detail.Contains("rate limit") || detail.Contains("rate_limit") || detail.Contains("429") || detail.Contains("quota"))
            return "provider rate or usage limit";
        if (detail.Contains("auth") || detail.Contains("not logged in") || detail.Contains("401") || detail.Contains("403"))
            return "provider authentication or access denied";
        return "check provider health, account and CLI flags";
    }

    public async Task<Proposal> Execute(AgentRequest request, Action<string, string> emit, CancellationToken token) =>
        JsonSerializer.Deserialize<Proposal>(await Generate(request.Context.Prompt, emit, token), Plan.Json)
            ?? throw new InvalidDataException("Missing file proposal.");
}

public sealed class ProviderStream(string name, Action<string, string> emit)
{
    private string? response;
    private bool completed;
    private int progressCount;
    private int events;

    public void Accept(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (++events > 2048) throw new InvalidDataException("Provider event count exceeded the limit.");
        try { ReadEvent(line); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw new InvalidDataException("Malformed structured provider event.", e); }
    }

    private void ReadEvent(string line)
    {
        using var document = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var e = document.RootElement;
        var type = e.GetProperty("type").GetString();
        if (string.IsNullOrWhiteSpace(type)) throw new InvalidDataException("Missing provider event type.");
        if (completed && type is "turn.started" or "turn.completed" or "item.started" or "item.completed" or "assistant" or "result")
            throw new InvalidDataException("Ambiguous provider output after completion.");
        if (type is "error" or "turn.failed" || (e.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True))
            throw new InvalidDataException($"Provider reported an error ({CliAgent.FailureReason(line)}).");
        if (type is "turn.started" or "assistant" && ++progressCount <= 32) emit("Progress", "Provider is processing the request.");
        if (name == "claude" && type == "result")
        {
            if (e.GetProperty("subtype").GetString() != "success") throw new InvalidDataException("Claude task failed.");
            response = e.GetProperty("result").GetString();
            completed = true;
            emit("Output", "Received provider response.");
        }
        if (name == "claude" && type == "assistant" && e.TryGetProperty("message", out var chat)
            && chat.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array
            && blocks.EnumerateArray().Any(b => b.TryGetProperty("type", out var k) && k.GetString() == "tool_use"))
            throw new InvalidDataException("Provider requested tools during a restricted proposal.");
        if (name == "codex" && type is "item.started" or "item.completed")
        {
            var item = e.GetProperty("item");
            string? itemType = item.GetProperty("type").GetString();
            if (itemType is "command_execution" or "file_change" or "mcp_tool_call" or "web_search")
                throw new InvalidDataException("Provider requested tools during a restricted proposal.");
            if (type == "item.completed" && itemType == "agent_message")
            {
                response = item.GetProperty("text").GetString();
                emit("Output", "Received provider response.");
            }
        }
        if (name == "codex" && type == "turn.completed")
        {
            if (response == null) throw new InvalidDataException("Codex completed without a proposal.");
            completed = true;
        }
        if (completed && e.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var counts = usage.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number &&
                p.Value.TryGetInt64(out var n) && n >= 0 &&
                p.Name is "input_tokens" or "output_tokens" or "cached_input_tokens" or "cache_read_input_tokens" or "cache_creation_input_tokens")
                .ToDictionary(p => p.Name, p => p.Value);
            if (counts.Count != 0) emit("Usage", JsonSerializer.Serialize(counts));
        }
    }

    public string Finish() => completed && response != null ? response : throw new InvalidDataException("Incomplete structured provider response.");
}
