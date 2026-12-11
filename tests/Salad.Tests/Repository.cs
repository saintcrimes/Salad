using Salad.Cli;
using Salad.Core;
using Xunit;

namespace Salad.Tests;

internal sealed class Repository : IAsyncDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("salad-test-").FullName;
    public Workspace Workspace => new(Root);
    public Store Store => Workspace.Store;

    public static async Task<Repository> Create()
    {
        var repo = new Repository();
        await repo.Git("init", "-b", "main");
        await repo.Git("commit", "--allow-empty", "-m", "baseline");
        await repo.Workspace.Open(true, default);
        return repo;
    }

    public async Task SaveFile(string path, string contents)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, contents);
        await Git("add", "--", path);
        await Git("commit", "-m", "test input");
    }

    public Task<string> Git(params string[] args) => Processes.Git(Root, default, args);
    public Coordinator Coordinator(IAgentAdapter? agent = null) =>
        new(Workspace, new Dictionary<string, IAgentAdapter> { ["fake"] = agent ?? new FakeAgent() });

    public async Task<(int Code, string Text)> Invoke(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int code = await Application.Invoke(args, Root, output, error, default);
        return (code, output.ToString());
    }

    public ValueTask DisposeAsync()
    {
        // Git marks object files read-only on Windows.
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Root, true);
        return ValueTask.CompletedTask;
    }
}

internal sealed class ControlledAgent(Func<AgentRequest, CancellationToken, Task<Proposal>> execute, int parallel = 2) : IAgentAdapter
{
    public string Name => "fake";
    public AgentProfile Profile => new(Name, parallel, "Test fixture");
    public Task<string> Version(CancellationToken token) => Task.FromResult("fixture/1");
    public Task<Proposal> Execute(AgentRequest r, Action<string, string> emit, CancellationToken token) => execute(r, token);
    public static Task<Proposal> Success(AgentRequest r, CancellationToken token) => new FakeAgent().Execute(r, (_, _) => { }, token);
}
