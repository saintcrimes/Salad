using System.Text.Json;
using Microsoft.Data.Sqlite;
using Salad.Cli;
using Salad.Core;
using Xunit;

namespace Salad.Tests;

public class WorkflowTests
{
    [Fact]
    public async Task CliDemoPersistsRealCommitsReviewAndLogs()
    {
        await using var repo = await Repository.Create();
        var baseline = await repo.Git("rev-parse", "HEAD");
        Assert.Equal(0, (await repo.Invoke("init")).Code);
        var plan = await repo.Invoke("plan", "--demo", "--json");
        Assert.Equal(0, plan.Code);
        Assert.Equal("offline-demo", JsonDocument.Parse(plan.Text).RootElement.GetProperty("id").GetString());
        var output = await repo.Invoke("run", "offline-demo", "--max-parallel", "2", "--json");
        Assert.True(output.Code == 0, output.Text);
        var body = JsonDocument.Parse(output.Text).RootElement;
        string id = body.GetProperty("run").GetProperty("id").GetString()!;
        Assert.Equal("Succeeded", body.GetProperty("outcome").GetString());
        var latest = repo.Store.Latest(id);
        Assert.Equal(3, latest.Count);
        Assert.All(latest.Values, a => Assert.Contains("git diff --check exited 0.", a.Result!.TestResults));
        var join = latest["summary"];
        foreach (var task in new[] { "design", "checks", "summary" })
            Assert.True(File.Exists(Path.Combine(join.Workspace!, "demo", task + ".md")));
        Assert.Equal(3, latest.Values.Select(a => a.Workspace).Distinct().Count());
        Assert.Contains("design, checks", await File.ReadAllTextAsync(Path.Combine(join.Workspace!, "demo", "summary.md")));
        Assert.Equal(baseline, await repo.Git("rev-parse", "HEAD"));
        Assert.Equal("", await repo.Git("status", "--porcelain"));
        Assert.Equal(0, (await repo.Invoke("status", id)).Code);
        var logs = await repo.Invoke("logs", id, "--task", "summary", "--json");
        Assert.All(JsonDocument.Parse(logs.Text).RootElement.EnumerateArray(), e => Assert.Equal("summary", e.GetProperty("taskId").GetString()));
        Assert.Contains("Context", logs.Text);
        var review = await repo.Invoke("review", id, "--json");
        Assert.Contains("diff --git", review.Text);
        Assert.Contains("git diff --check", review.Text);
        Assert.Equal(0, (await repo.Invoke("resume", id)).Code);
        Assert.Equal(3, repo.Store.Attempts(id).Count);
        Assert.Equal(0, (await repo.Invoke("cleanup", id)).Code);
        Assert.False(Directory.Exists(join.Workspace));
        Assert.Contains("diff --git", (await repo.Invoke("review", id, "--json")).Text);
        Assert.Equal(2, (await repo.Invoke("resume", id, "--retry", "summary")).Code);
    }

    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(2, 1, 1)]
    [InlineData(2, 2, 2)]
    public async Task SchedulerEnforcesBothLimitsAndWaitsForPrerequisites(int global, int provider, int expected)
    {
        await using var repo = await Repository.Create();
        int current = 0, peak = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sync = new object();
        var plan = Plan.Demo("Concurrency");
        repo.Store.Save(plan);
        var agent = new ControlledAgent(async (r, ct) =>
        {
            lock (sync)
            {
                peak = Math.Max(peak, ++current);
                if (current == expected) gate.TrySetResult();
            }
            try
            {
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                if (r.Task.Id == "summary")
                {
                    Assert.Contains("demo/design.md", r.Context.Included);
                    Assert.Contains("demo/checks.md", r.Context.Included);
                    Assert.Contains("Produced demo/design.md", r.Context.Prompt);
                    Assert.Contains("Produced demo/checks.md", r.Context.Prompt);
                }
                return await ControlledAgent.Success(r, ct);
            }
            finally { lock (sync) current--; }
        }, provider);
        var run = await repo.Coordinator(agent).Start(plan.Id, global, _ => { }, default);
        Assert.Equal(expected, peak);
        Assert.All(repo.Store.Latest(run.Id).Values, a => Assert.Equal("Succeeded", a.State));
    }

    [Fact]
    public async Task IndependentBranchSurvivesFailureAndRetryReleasesBlockedJoin()
    {
        await using var repo = await Repository.Create();
        var plan = Plan.Demo("Failure");
        repo.Store.Save(plan);
        var broken = new ControlledAgent((r, ct) => r.Task.Id == "design"
            ? Task.FromResult(new Proposal(new() { ["surprise.txt"] = "" })) : ControlledAgent.Success(r, ct));
        var run = await repo.Coordinator(broken).Start(plan.Id, 2, _ => { }, default);
        var tasks = repo.Store.Latest(run.Id);
        Assert.Equal("Failed", tasks["design"].State);
        Assert.Equal("Blocked", tasks["summary"].State);
        Assert.Equal("Succeeded", tasks["checks"].State);
        Assert.False(File.Exists(Path.Combine(tasks["design"].Workspace!, "surprise.txt")));
        await repo.Coordinator().Resume(run.Id, [], default);
        Assert.Equal(3, repo.Store.Attempts(run.Id).Count);
        await repo.Coordinator().Resume(run.Id, ["design"], default);
        Assert.All(repo.Store.Latest(run.Id).Values, a => Assert.Equal("Succeeded", a.State));
        Assert.Equal(4, repo.Store.Attempts(run.Id).Count);
    }

    [Fact]
    public async Task StaleRunningAttemptRequiresNamedRetryAndPreservesAttemptCap()
    {
        await using var repo = await Repository.Create();
        var plan = Plan.Demo("Recovery");
        repo.Store.Save(plan);
        var run = new RunInfo("r-crash", plan.Id, await repo.Git("rev-parse", "HEAD"), 1, false);
        repo.Store.Create(run, plan);
        var first = repo.Store.Latest(run.Id)["design"];
        repo.Store.Move(run.Id, first, "Ready");
        repo.Store.Move(run.Id, first with { State = "Ready" }, "Running");
        Assert.Contains("Interrupted", (await repo.Invoke("status", run.Id)).Text);
        await repo.Coordinator().Resume(run.Id, [], default);
        Assert.Equal("Interrupted", repo.Store.Latest(run.Id)["design"].State);
        var fail = new ControlledAgent((_, _) => throw new InvalidDataException("Fixture failure."));
        await repo.Coordinator(fail).Resume(run.Id, ["design"], default);
        await repo.Coordinator(fail).Resume(run.Id, ["design"], default);
        await Assert.ThrowsAsync<InvalidDataException>(() => repo.Coordinator().Resume(run.Id, ["design"], default));
        Assert.Equal(3, repo.Store.Latest(run.Id)["design"].Number);
        Assert.Equal(1, repo.Store.Latest(run.Id)["checks"].Number);
    }

    [Fact]
    public async Task AnotherCliProcessCancelsActiveCoordinator()
    {
        await using var repo = await Repository.Create();
        var plan = Plan.Demo("Cancel");
        repo.Store.Save(plan);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new ControlledAgent(async (r, ct) =>
        {
            launched.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return await ControlledAgent.Success(r, ct);
        });
        string? id = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = repo.Coordinator(hold).Start(plan.Id, 1, rid => id = rid, timeout.Token);
        await launched.Task.WaitAsync(timeout.Token);
        try
        {
            Assert.Equal(3, (await repo.Invoke("run", plan.Id, "--json")).Code);
            var dir = AppContext.BaseDirectory;
            var cancel = await Processes.Execute(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                ["exec", "--runtimeconfig", Path.Combine(dir, "Salad.Tests.runtimeconfig.json"), "--depsfile", Path.Combine(dir, "Salad.Tests.deps.json"),
                typeof(Application).Assembly.Location, "cancel", id!, "--json"], repo.Root, timeout.Token);
            Assert.True(cancel.Code == 0, cancel.Stderr + cancel.Stdout);
            Assert.True(JsonDocument.Parse(cancel.Stdout).RootElement.GetProperty("cancellationRequested").GetBoolean());
        }
        finally { if (!repo.Store.Run(id!).Cancelled) await timeout.CancelAsync(); await running; }
        Assert.All(repo.Store.Latest(id!).Values, a => Assert.Equal("Cancelled", a.State));
    }

    [Fact]
    public async Task DeadlineFailsAttempt()
    {
        await using var repo = await Repository.Create();
        var plan = Plan.Demo("Timeout");
        plan = plan with { Tasks = [plan.Tasks[0] with { TimeoutSeconds = 1 }] };
        repo.Store.Save(plan);
        var wait = new ControlledAgent(async (r, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return await ControlledAgent.Success(r, ct);
        });
        var run = await repo.Coordinator(wait).Start(plan.Id, 1, _ => { }, default);
        Assert.Contains("timeout", repo.Store.Latest(run.Id)["design"].Detail);
    }

    [Fact]
    public async Task RecordedCancellationSurvivesCrashBeforeDispatchObservesIt()
    {
        await using var repo = await Repository.Create();
        var p = Plan.Demo("Crash during cancellation");
        repo.Store.Save(p);
        var run = new RunInfo("r-stop", p.Id, await repo.Git("rev-parse", "HEAD"), 1, false);
        repo.Store.Create(run, p);
        var initial = repo.Store.Latest(run.Id);
        repo.Store.Move(run.Id, initial["design"], "Ready");
        repo.Store.Move(run.Id, initial["design"] with { State = "Ready" }, "Running");
        repo.Store.Move(run.Id, initial["checks"], "Ready");
        Assert.True(repo.Store.RequestCancel(run.Id));
        // A replacement coordinator sees the durable flag before clearing it for the named retry.
        await repo.Coordinator().Resume(run.Id, ["design"], default);
        var attempts = repo.Store.Latest(run.Id);
        Assert.Equal("Succeeded", attempts["design"].State);
        Assert.Equal("Cancelled", attempts["checks"].State);
        Assert.Equal("Cancelled", attempts["summary"].State);
        Assert.Null(attempts["checks"].Workspace);
        Assert.Equal("Interrupted", repo.Store.Attempts(run.Id).Single(a => a.TaskId == "design" && a.Number == 1).State);
        Assert.Equal(4, repo.Store.Attempts(run.Id).Count);
    }

    [Fact]
    public async Task DirtyTreeAndInvalidCliInputsAreRejected()
    {
        await using var repo = await Repository.Create();
        Assert.Equal(2, (await repo.Invoke("status", "absent", "--json")).Code);
        Assert.Equal(2, (await repo.Invoke("plan", "--file", "missing", "extra")).Code);
        await repo.Invoke("plan", "--demo");
        Assert.Equal(2, (await repo.Invoke("run", "offline-demo", "--max-parallel", "0")).Code);
        await File.WriteAllTextAsync(Path.Combine(repo.Root, "pending.md"), "keep");
        Assert.Equal(2, (await repo.Invoke("run", "offline-demo")).Code);
        Assert.Equal("keep", await File.ReadAllTextAsync(Path.Combine(repo.Root, "pending.md")));
    }

    [Fact]
    public async Task StoreRefusesFutureSchema()
    {
        await using var repo = await Repository.Create();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(repo.Workspace.State, "state.db")};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version=99";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(repo.Store.Init);
    }

    [Fact]
    public async Task ProviderCannotRecordAHumanDecision()
    {
        await using var repo = await Repository.Create();
        var p = Plan.Demo("Check event ownership");
        p = p with { Tasks = [p.Tasks[0]] };
        repo.Store.Save(p);
        var run = await repo.Coordinator(new InvalidEventAgent()).Start(p.Id, 1, _ => { }, default);
        Assert.Empty(repo.Store.Reviews(run.Id));
        Assert.Equal("Failed", repo.Store.Latest(run.Id)["design"].State);
        Assert.Contains("provider event kind", repo.Store.Latest(run.Id)["design"].Detail);
    }

    private sealed class InvalidEventAgent : IAgentAdapter
    {
        public string Name => "fake";
        public AgentProfile Profile => new(Name, 1, "Fixture");
        public Task<string> Version(CancellationToken token) => Task.FromResult("fixture/1");
        public Task<Proposal> Execute(AgentRequest request, Action<string, string> emit, CancellationToken token)
        {
            emit("Review", """{"decision":"approved"}""");
            return ControlledAgent.Success(request, token);
        }
    }
}
