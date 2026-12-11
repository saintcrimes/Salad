using System.Text.Json;
using Microsoft.Data.Sqlite;
using Salad.Cli;
using Salad.Core;
using Xunit;

namespace Salad.Tests;

public class BoundaryTests
{
    [Fact]
    public async Task ExistingV1StoreMigratesOnceAndPreservesPlans()
    {
        await using var r = await Repository.Create();
        r.Store.Save(Plan.Demo("Migrate") with { Id = "keep" });
        using (var db = new SqliteConnection($"Data Source={Path.Combine(r.Workspace.State, "state.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE attempts DROP COLUMN result;
                ALTER TABLE attempts DROP COLUMN branch;
                ALTER TABLE projects DROP COLUMN planner;
                DROP INDEX events_run;
                PRAGMA user_version=1;
                """;
            cmd.ExecuteNonQuery();
        }
        r.Store.Init();
        r.Store.Init();
        Assert.Equal("keep", r.Store.Load("keep").Id);
        Assert.Equal("fake", r.Store.Planner());
        var run = await r.Coordinator().Start("keep", 1, _ => { }, default);
        Assert.All(r.Store.Latest(run.Id).Values, a => Assert.NotNull(a.Result));
    }

    [Fact]
    public async Task ImportsManualPlanIdempotentlyButKeepsSavedPlanImmutable()
    {
        await using var r = await Repository.Create();
        var p = Plan.Demo("Manual");
        var file = Path.Combine(r.Root, "plan.json");
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(p, Plan.Json));
        Assert.Equal(0, (await r.Invoke("plan", "--file", "plan.json")).Code);
        Assert.Equal(0, (await r.Invoke("plan", "--file", "plan.json")).Code);
        p.Tasks[0] = p.Tasks[0] with { Provider = "claude" };
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(p, Plan.Json));
        Assert.Equal(2, (await r.Invoke("plan", "--file", "plan.json")).Code);
        Assert.Equal("fake", r.Store.Load(p.Id).Tasks[0].Provider);
    }

    [Fact]
    public async Task ConfiguredProjectPlannerCanDraftAndRedisplayWithoutExecuting()
    {
        await using var r = await Repository.Create();
        Assert.Equal(2, (await r.Invoke("init", "--planner", "unknown")).Code);
        Assert.Equal(0, (await r.Invoke("init", "--planner", "claude")).Code);
        Assert.Equal(0, (await r.Invoke("init")).Code);
        Assert.Equal("claude", r.Store.Planner());
        var spec = Plan.Demo("Add a greeting");
        spec = spec with { Tasks = [spec.Tasks[0] with { Provider = "claude" }] };
        var versionedPlan = JsonSerializer.Serialize(spec, Plan.Json);
        int requests = 0;
        var planner = new CliAgent("claude", (_, args, _, _, input, _, line) =>
        {
            if (args.Contains("--help")) return Task.FromResult(new Output(0, string.Join(" ", CliAgent.Arguments("claude")), ""));
            Assert.Contains("Add a greeting", input);
            requests++;
            line!(JsonSerializer.Serialize(new { type = "result", subtype = "success", result = versionedPlan }));
            return Task.FromResult(new Output(0, "", ""));
        });
        var stdout = new StringWriter();
        Assert.Equal(0, await Application.Invoke(["plan", "Add a greeting", "--json"], r.Root, stdout,
            TextWriter.Null, default, [new FakeAgent(), planner]));
        var saved = JsonSerializer.Deserialize<Plan>(stdout.ToString(), Plan.Json)!;
        Assert.Equal("claude", saved.Tasks.Single().Provider);
        var show = await r.Invoke("plan", "--show", saved.Id);
        Assert.Equal(0, show.Code);
        Assert.Contains("Accept when", show.Text);
        Assert.Contains("demo/design.md", show.Text);
        Assert.Contains("32768 context bytes", show.Text);
        Assert.Equal(stdout.ToString().Trim(), (await r.Invoke("plan", "--show", saved.Id, "--json")).Text.Trim());
        Assert.Equal(1, requests);
        Assert.False(Directory.Exists(Path.Combine(r.Workspace.State, "trees")));
        Assert.Equal(0, (await r.Invoke("plan", "--demo")).Code);
    }

    [Fact]
    public async Task RequiredContractsAndExistingOutputAreCheckedBeforeProvider()
    {
        await using var r = await Repository.Create();
        var p = Plan.Demo("Contract");
        await r.SaveFile("demo/design.md", "original");
        p.Tasks[0] = p.Tasks[0] with { Contracts = ["missing.txt"] };
        int launched = 0;
        var probe = new ControlledAgent((request, token) =>
        {
            Interlocked.Increment(ref launched);
            return ControlledAgent.Success(request, token);
        });
        p = p with { Tasks = [p.Tasks[0]] };
        r.Store.Save(p);
        var run = await r.Coordinator(probe).Start(p.Id, 1, _ => { }, default);
        Assert.Equal("Failed", r.Store.Latest(run.Id)["design"].State);
        await r.SaveFile("missing.txt", "contract");
        p = p with { Id = "existing" };
        r.Store.Save(p);
        run = await r.Coordinator(probe).Start(p.Id, 1, _ => { }, default);
        Assert.Contains("Include existing destination", r.Store.Latest(run.Id)["design"].Detail);
        Assert.Equal(0, launched);
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(r.Root, "demo/design.md")));
    }

    [Fact]
    public async Task RequiredHumanReviewBindsToPrerequisiteCommitAndFlowsToConsumer()
    {
        await using var repo = await Repository.Create();
        var p = Plan.Demo("Reviewed contract");
        p.Tasks[2] = p.Tasks[2] with { ReviewedDependencies = ["design"] };
        repo.Store.Save(p);
        var run = await repo.Invoke("run", p.Id, "--json");
        Assert.Equal(4, run.Code);
        var doc = JsonDocument.Parse(run.Text).RootElement;
        Assert.Equal("AwaitingReview", doc.GetProperty("outcome").GetString());
        var id = doc.GetProperty("run").GetProperty("id").GetString()!;
        Assert.Null(repo.Store.Latest(id)["summary"].Workspace);
        Assert.Equal(0, (await repo.Invoke("review", id, "--task", "design", "--decision", "changes-requested")).Code);
        Assert.Equal(4, (await repo.Invoke("resume", id)).Code);
        Assert.Equal(0, (await repo.Invoke("review", id, "--task", "design", "--decision", "approved",
            "--test-evidence", "Reviewer ran contract checks: 3 passed.")).Code);
        var consumer = new ControlledAgent((request, ct) =>
        {
            Assert.Equal("summary", request.Task.Id);
            Assert.Contains("Reviewer ran contract checks", request.Context.Prompt);
            return ControlledAgent.Success(request, ct);
        });
        await repo.Coordinator(consumer).Resume(id, [], default);
        Assert.All(repo.Store.Latest(id).Values, a => Assert.Equal("Succeeded", a.State));
        var entry = (await Review.Read(repo.Workspace, repo.Store.Run(id), default)).Single(e => e.Attempt.TaskId == "design");
        Assert.Equal("approved", entry.Acceptance);
        Assert.All(entry.Evidence, e => Assert.Equal(entry.Attempt.CommitId, e.CommitId));
        Assert.Equal(3, repo.Store.Attempts(id).Count);
    }

    [Fact]
    public async Task CancelsAnIdleRunWaitingForReview()
    {
        await using var repo = await Repository.Create();
        var p = Plan.Demo("Stop");
        p.Tasks[2] = p.Tasks[2] with { ReviewedDependencies = ["checks"] };
        repo.Store.Save(p);
        var run = await repo.Coordinator().Start(p.Id, 2, _ => { }, default);
        Assert.Equal(0, (await repo.Invoke("cancel", run.Id)).Code);
        Assert.Equal("Cancelled", repo.Store.Latest(run.Id)["summary"].State);
        Assert.Equal("Succeeded", repo.Store.Latest(run.Id)["checks"].State);
    }

    [Fact]
    public async Task RecoveredPrerequisiteMakesReviewWaitCancellable()
    {
        await using var r = await Repository.Create();
        var p = Plan.Demo("Repair the prerequisite");
        p.Tasks[2] = p.Tasks[2] with { ReviewedDependencies = ["design"] };
        r.Store.Save(p);
        var fail = new ControlledAgent((request, ct) => request.Task.Id == "design"
            ? throw new InvalidDataException("Fixture failure.") : ControlledAgent.Success(request, ct));
        var run = await r.Coordinator(fail).Start(p.Id, 2, _ => { }, default);
        Assert.Equal("Blocked", r.Store.Latest(run.Id)["summary"].State);
        await r.Coordinator().Resume(run.Id, ["design"], default);
        Assert.Equal("Pending", r.Store.Latest(run.Id)["summary"].State);
        Assert.Equal(0, (await r.Invoke("cancel", run.Id)).Code);
        Assert.Equal("Cancelled", r.Store.Latest(run.Id)["summary"].State);
    }

    [Fact]
    public async Task ReviewRecoversCommittedDiffWithoutMarkingAmbiguousAttemptSuccessful()
    {
        await using var repo = await Repository.Create();
        var p = Plan.Demo("Crash after commit");
        repo.Store.Save(p);
        var run = new RunInfo("r-uncertain", p.Id, await repo.Git("rev-parse", "HEAD"), 1, false);
        repo.Store.Create(run, p);
        var a = repo.Store.Latest(run.Id)["design"];
        repo.Store.Move(run.Id, a, "Ready");
        repo.Store.Move(run.Id, a with { State = "Ready" }, "Running");
        var (tree, branch) = repo.Workspace.Location(run.Id, a.TaskId, a.Number);
        await repo.Workspace.Prepare(tree, branch, run.Baseline, [], default);
        repo.Store.Workspace(run.Id, a, tree, branch, run.Baseline);
        await File.WriteAllTextAsync(Path.Combine(tree, "partial.txt"), "inspect me");
        await Processes.Git(tree, default, "add", "partial.txt");
        await Processes.Git(tree, default, "commit", "-m", "fixture");
        var output = await repo.Invoke("review", run.Id, "--task", a.TaskId, "--json");
        var entry = JsonDocument.Parse(output.Text).RootElement[0];
        Assert.Equal("Interrupted", entry.GetProperty("attempt").GetProperty("state").GetString());
        Assert.Equal(await Processes.Git(tree, default, "rev-parse", "HEAD"), entry.GetProperty("observedHead").GetString());
        Assert.Contains("inspect me", entry.GetProperty("diff").GetString());
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task AdapterConsumesControlledStdinAndStructuredStream(string name)
    {
        var t = Plan.Demo("proposal").Tasks[0];
        var context = new Context("Task context", "hash", 12, [], []);
        string payload = JsonSerializer.Serialize(new Proposal(new() { ["demo/design.md"] = "proposal" }), Plan.Json);
        var adapter = new CliAgent(name, (executable, arguments, cwd, ct, stdin, limit, line) =>
        {
            Assert.Equal(name, executable);
            if (arguments.Contains("--help"))
                return Task.FromResult(new Output(0, string.Join(" ", CliAgent.Arguments(name)), ""));
            if (arguments.Contains("features"))
            {
                var requested = arguments.ToArray();
                var featureRows = requested.Select((arg, i) => arg == "--disable" ? $"{requested[i + 1]} stable false" : null);
                return Task.FromResult(new Output(0, string.Join("\n", featureRows), ""));
            }
            Assert.Equal(context.Prompt, stdin);
            Assert.Equal(CliAgent.Arguments(name), arguments.ToArray());
            Assert.Empty(Directory.EnumerateFileSystemEntries(cwd));
            if (name == "claude") line!(JsonSerializer.Serialize(new { type = "result", subtype = "success", result = payload }));
            else
            {
                line!(JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = payload } }));
                line("""{"type":"turn.completed"}""");
            }
            return Task.FromResult(new Output(0, "", ""));
        });
        var result = await adapter.Execute(new(t, context, []), (_, _) => { }, default);
        Assert.Equal("proposal", result.Files["demo/design.md"]);
    }

    [Fact]
    public async Task IncompatibleProviderFailsBeforePromptIsSent()
    {
        var adapter = new CliAgent("claude", (_, _, _, _, stdin, _, _) =>
        {
            Assert.Null(stdin);
            return Task.FromResult(new Output(0, "old help", ""));
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => adapter.Generate("private context", (_, _) => { }, default));
    }

    [Fact]
    public async Task RealProcessPipeIsBoundedAndStdinIsLiteral()
    {
        await using var r = await Repository.Create();
        await Assert.ThrowsAsync<ProcessOutputLimitException>(() => Processes.Execute("git", ["--version"], r.Root, default, limit: 2));
        string literal = "space ' quote $ literal";
        var hash = await Processes.Execute("git", ["hash-object", "--stdin"], r.Root, default, literal);
        Assert.Equal(0, hash.Code);
        string file = Path.Combine(r.Root, "literal");
        await File.WriteAllTextAsync(file, literal);
        Assert.Equal(hash.Stdout.Trim(), await r.Git("hash-object", "literal"));
    }
}
