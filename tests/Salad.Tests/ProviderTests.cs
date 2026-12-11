using System.Text.Json;
using Salad.Cli;
using Salad.Core;
using Xunit;

namespace Salad.Tests;

public class ProviderTests
{
    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void RequiresStructuredCompletionAndPreservesUsage(string provider)
    {
        string response = """{"files":{"example.md":"ok"}}""";
        var events = new List<(string Kind, string Data)>();
        var parser = new ProviderStream(provider, (k, d) => events.Add((k, d)));
        if (provider == "codex")
        {
            parser.Accept(JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = response } }));
            Assert.Throws<InvalidDataException>(parser.Finish);
            parser.Accept("""{"type":"turn.completed","usage":{"input_tokens":31,"output_tokens":4}}""");
        }
        else parser.Accept(JsonSerializer.Serialize(new { type = "result", subtype = "success", result = response, usage = new { input_tokens = 31 } }));
        Assert.Equal("ok", JsonSerializer.Deserialize<Proposal>(parser.Finish(), Plan.Json)!.Files["example.md"]);
        Assert.Contains(events, e => e.Kind == "Usage" && e.Data.Contains("31"));
    }

    [Fact]
    public void RejectsMalformedFailureAndIncompleteStreams()
    {
        var p = new ProviderStream("claude", (_, _) => { });
        Assert.Throws<InvalidDataException>(() => p.Accept("..."));
        Assert.Throws<InvalidDataException>(() => p.Accept("""{"type":"result","subtype":"error","is_error":true}"""));
        Assert.Throws<InvalidDataException>(p.Finish);
    }

    [Fact]
    public void RestrictiveArgumentsUseStdinAndFixedValues()
    {
        string[] codex = CliAgent.Arguments("codex"), claude = CliAgent.Arguments("claude");
        Assert.Equal("-", codex.Last());
        Assert.Equal("read-only", codex[Array.IndexOf(codex, "--sandbox") + 1]);
        Assert.Equal("never", codex[Array.IndexOf(codex, "-a") + 1]);
        Assert.Contains("--restricted", claude);
        Assert.Contains("--strict-mcp-config", claude);
        Assert.Equal("", claude[Array.IndexOf(claude, "--tools") + 1]);
        Assert.Equal("dontAsk", claude[Array.IndexOf(claude, "--permission-mode") + 1]);
        Assert.Throws<InvalidDataException>(() => CliAgent.Arguments("cmd"));
    }

    [Fact]
    public void RedactsDiagnostics() => Assert.DoesNotContain("test-value", Diagnostics.Safe("password=test-value"));

    [Fact]
    public void RejectsAmbiguousCompletionAndOmitsUnknownUsage()
    {
        var parser = new ProviderStream("codex", (_, _) => { });
        Assert.Throws<InvalidDataException>(() => parser.Accept("""{"type":"turn.completed"}"""));
        var events = new List<string>();
        var claude = new ProviderStream("claude", (kind, _) => events.Add(kind));
        const string final = """{"type":"result","subtype":"success","result":"{}","usage":{"input_tokens":-1,"unknown":12}}""";
        claude.Accept(final);
        Assert.DoesNotContain("Usage", events);
        Assert.Throws<InvalidDataException>(() => claude.Accept(final));
    }

    [Fact]
    public async Task EnabledOrMissingRequiredControlRefusesTheCallBeforeSendingContext()
    {
        var adapter = new CliAgent("codex", (_, args, _, _, input, _, _) =>
        {
            Assert.Null(input);
            if (args.Contains("--help")) return Task.FromResult(new Output(0, string.Join(" ", CliAgent.Arguments("codex")), ""));
            string[] flags = args.ToArray();
            var output = flags.Select((arg, i) => arg == "--disable" ?
                flags[i + 1] + (flags[i + 1] == "shell_tool" ? " stable true" : " stable false") : null);
            return Task.FromResult(new Output(0, string.Join("\n", output), ""));
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => adapter.Generate("task data", (_, _) => { }, default));
    }

    [Theory]
    [InlineData("HTTP 429", "usage limit")]
    [InlineData("not logged in", "authentication")]
    public async Task NonzeroExitClassifiesFailureWithoutLoggingRawStderr(string diagnostic, string expected)
    {
        var adapter = new CliAgent("claude", (_, args, _, _, _, _, _) => Task.FromResult(args.Contains("--help")
            ? new Output(0, string.Join(" ", CliAgent.Arguments("claude")), "")
            : new Output(1, "", diagnostic + " private fixture detail")));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => adapter.Generate("request", (_, _) => { }, default));
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("private fixture detail", error.Message);
    }
}
