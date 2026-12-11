using System.Text;
using Salad.Cli;
using Salad.Core;
using Xunit;

namespace Salad.Tests;

public class WorkspaceTests
{
    [Fact]
    public async Task ContextIncludesRequiredInstructionsAndRespectsIndependentExclusions()
    {
        await using var r = await Repository.Create();
        await r.SaveFile("AGENTS.md", "Root instructions");
        await r.SaveFile("demo/AGENTS.md", "Scoped instructions");
        await r.SaveFile("contract.txt", "Interface v1");
        await r.SaveFile(".gitignore", "omit.txt\n!scratch.txt\n");
        await r.SaveFile(".saladignore", "scratch*\n");
        await File.WriteAllTextAsync(Path.Combine(r.Root, "omit.txt"), "private output");
        await File.WriteAllTextAsync(Path.Combine(r.Root, "scratch.txt"), "private data");
        await File.WriteAllBytesAsync(Path.Combine(r.Root, "blob.dat"), [0, 255]);
        await File.WriteAllTextAsync(Path.Combine(r.Root, "large.txt"), new string('z', 66000));
        var t = Plan.Demo("Context").Tasks[0] with { Inputs = ["scratch.txt", "omit.txt", "blob.dat", "large.txt", "contract.txt", "missing.txt"] };
        var c = await Context.Build(r.Root, t, Array.Empty<string>(), default);
        Assert.Equal(["AGENTS.md", "contract.txt", "demo/AGENTS.md"], c.Included);
        Assert.Equal(5, c.Excluded.Length);
        Assert.DoesNotContain("private data", c.Prompt);
        Assert.Equal(Encoding.UTF8.GetByteCount(c.Prompt), c.Bytes);
        Assert.Equal(c.Hash, (await Context.Build(r.Root, t, Array.Empty<string>(), default)).Hash);
    }

    [Fact]
    public async Task EssentialContentIsNeverTruncated()
    {
        await using var r = await Repository.Create();
        await r.SaveFile("optional.txt", new string('x', 2500));
        var t = Plan.Demo("Budget").Tasks[0] with { ContextBytes = 1024, Inputs = ["optional.txt"] };
        var c = await Context.Build(r.Root, t, Array.Empty<string>(), default);
        Assert.Contains("optional.txt (context limit)", c.Excluded);
        await r.SaveFile("AGENTS.md", new string('x', 2500));
        await Assert.ThrowsAsync<InvalidDataException>(() => Context.Build(r.Root, t, Array.Empty<string>(), default));
    }

    [Fact]
    public async Task ExistingDestinationGetsBudgetBeforeOptionalInputs()
    {
        await using var r = await Repository.Create();
        await r.SaveFile("aaa.txt", new string('a', 1000));
        await r.SaveFile("demo/design.md", new string('z', 1000));
        var task = Plan.Demo("Edit one file").Tasks[0] with { Inputs = ["aaa.txt", "demo/design.md"] };
        var full = await Context.Build(r.Root, task, Array.Empty<string>(), default);
        var tight = task with { ContextBytes = full.Bytes - 500 };
        var context = await Context.Build(r.Root, tight, Array.Empty<string>(), default);
        Assert.Equal(["demo/design.md"], context.Included);
        Assert.Contains("aaa.txt (context limit)", context.Excluded);
        await Workspace.CheckDestinations(r.Root, tight, context, default);
    }

    [Fact]
    public async Task RefusesLinkedInputsBeforeOpeningThem()
    {
        await using var r = await Repository.Create();
        // Git index mode 120000 is testable on hosts without Windows symlink privileges.
        var hash = await Processes.Execute("git", ["hash-object", "-w", "--stdin"], r.Root, default, "../outside.txt");
        Assert.Equal(0, hash.Code);
        await r.Git("update-index", "--add", "--cacheinfo", $"120000,{hash.Stdout.Trim()},linked.txt");
        await r.Git("commit", "-m", "linked fixture");
        await Assert.ThrowsAsync<InvalidDataException>(() => Workspace.CheckGitType(r.Root, "linked.txt", default));
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(r.Root, "local-link"), "../outside.txt");
            try { Assert.Throws<InvalidDataException>(() => Paths.Resolve(r.Root, "local-link")); }
            finally { File.Delete(Path.Combine(r.Root, "local-link")); }
        }
    }

    [Fact]
    public async Task AConflictingPrerequisiteStopsBeforeAgentExecution()
    {
        await using var r = await Repository.Create();
        await r.SaveFile("api.txt", "base\n");
        var baseline = await r.Git("rev-parse", "HEAD");
        List<Attempt> prerequisites = [];
        foreach (string id in new[] { "left", "right" })
        {
            var (tree, branch) = r.Workspace.Location("r-conflict", id, 1);
            await r.Workspace.Prepare(tree, branch, baseline, [], default);
            await File.WriteAllTextAsync(Path.Combine(tree, "api.txt"), id + "\n");
            await Processes.Git(tree, default, "commit", "-am", id);
            prerequisites.Add(new(id, 1, "Succeeded", null, await Processes.Git(tree, default, "rev-parse", "HEAD"), baseline, tree, branch));
        }
        var join = r.Workspace.Location("r-conflict", "join", 1);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            r.Workspace.Prepare(join.Tree, join.Branch, baseline, prerequisites, default));
        Assert.Contains("api.txt", error.Message);
        Assert.Equal("api.txt", await Processes.Git(join.Tree, default, "diff", "--name-only", "--diff-filter=U"));
        Assert.Equal("base\n", await File.ReadAllTextAsync(Path.Combine(r.Root, "api.txt")));
    }

    [Fact]
    public async Task CleanupPreservesHumanChangesAndBranches()
    {
        await using var r = await Repository.Create();
        var plan = Plan.Demo("Cleanup");
        r.Store.Save(plan);
        var run = await r.Coordinator().Start(plan.Id, 2, _ => { }, default);
        var a = r.Store.Latest(run.Id)["checks"];
        await File.WriteAllTextAsync(Path.Combine(a.Workspace!, "notes.md"), "local work");
        await Assert.ThrowsAsync<InvalidDataException>(() => r.Workspace.Remove(run.Id, a, default));
        Assert.True(File.Exists(Path.Combine(a.Workspace!, "notes.md")));
        Assert.Equal(a.CommitId, await r.Git("rev-parse", a.Branch!));
    }
}
