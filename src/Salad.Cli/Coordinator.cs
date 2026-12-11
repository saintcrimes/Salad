using System.Text.Json;
using Salad.Core;

namespace Salad.Cli;

public sealed class Coordinator(Workspace workspace, IReadOnlyDictionary<string, IAgentAdapter> agents)
{
    private readonly Store store = workspace.Store;

    public async Task<RunInfo> Start(string planId, int parallel, Action<string> started, CancellationToken token)
    {
        var plan = store.Load(planId);
        plan.Validate(agents.Keys.ToHashSet());
        if (parallel is < 1 or > 8) throw new InvalidDataException("max-parallel must be between 1 and 8.");
        using var lease = workspace.Lock();
        store.Reconcile();
        var run = new RunInfo("r-" + Guid.NewGuid().ToString("N"), plan.Id, await workspace.Baseline(token), parallel, false);
        store.Create(run, plan);
        started(run.Id);
        await Dispatch(run, plan, token);
        return store.Run(run.Id);
    }

    public async Task<RunInfo> Resume(string id, string[] retry, CancellationToken token)
    {
        using var lease = workspace.Lock();
        store.Reconcile();
        var run = store.Run(id);
        var plan = store.Load(run.PlanId);
        plan.Validate(agents.Keys.ToHashSet());
        store.PrepareResume(id, retry);
        await Dispatch(run, plan, token);
        return store.Run(id);
    }

    private async Task Dispatch(RunInfo run, Plan plan, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var active = new Dictionary<string, Task>();
        var byId = plan.Tasks.ToDictionary(t => t.Id);
        var reviews = store.Reviews(run.Id);
        bool signalled = false;
        try
        {
            while (true)
            {
                if (token.IsCancellationRequested && !signalled)
                {
                    store.RequestCancel(run.Id);
                    signalled = true;
                }
                if (store.Run(run.Id).Cancelled) stop.Cancel();
                foreach (string id in active.Where(p => p.Value.IsCompleted).Select(p => p.Key).ToArray())
                {
                    await active[id];
                    active.Remove(id);
                }
                var latest = store.Latest(run.Id);
                var states = latest.ToDictionary(p => p.Key, p => p.Value.State);
                bool changed = false;
                foreach (var item in plan.Tasks)
                {
                    var attempt = latest[item.Id];
                    if (active.ContainsKey(item.Id) || attempt.State is not ("Pending" or "Ready" or "Blocked")) continue;
                    if (stop.IsCancellationRequested)
                    {
                        if (attempt.State != "Blocked") store.Move(run.Id, attempt, "Cancelled", "Cancelled before launch.");
                        continue;
                    }
                    if (attempt.State == "Pending" && Scheduling.Blocked(item, states))
                    {
                        store.Move(run.Id, attempt, "Blocked", "A prerequisite did not succeed.");
                        changed = true;
                        continue;
                    }
                    if (!Scheduling.Ready(item, states)) continue;
                    if ((item.ReviewedDependencies ?? []).Any(d => !Review.Approved(d, latest[d], reviews)))
                    {
                        if (attempt.State == "Blocked")
                        {
                            store.Move(run.Id, attempt, "Pending", "Waiting for prerequisite review.");
                            changed = true;
                        }
                        continue;
                    }
                    if (attempt.State != "Ready")
                    {
                        store.Move(run.Id, attempt, "Ready");
                        attempt = attempt with { State = "Ready" };
                    }
                    if (active.Count >= run.Parallelism || active.Keys.Count(k => byId[k].Provider == item.Provider)
                        >= agents[item.Provider].Profile.MaxParallel) continue;
                    store.Move(run.Id, attempt, "Running");
                    active.Add(item.Id, Execute(run, item, attempt with { State = "Running" },
                        item.Dependencies.Select(d => latest[d]).ToArray(), reviews, stop.Token));
                }
                if (active.Count == 0)
                {
                    if (!changed) break;
                    continue;
                }
                // Poll the durable flag even when all running providers are silent.
                await Task.WhenAny(active.Values.Append(Task.Delay(150)));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(active.Values);
        }
    }

    private async Task Execute(RunInfo run, WorkItem item, Attempt attempt, Attempt[] prerequisites, List<HumanReview> reviews, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(item.TimeoutSeconds));
        var token = deadline.Token;
        string id = run.Id;
        void Log(string kind, string message) => store.Event(id, item.Id, kind,
            kind is "Output" or "Progress" or "Error" or "Warning" ? Diagnostics.Safe(message) : message);
        try
        {
            var (tree, branch) = workspace.Location(id, item.Id, attempt.Number);
            store.Workspace(id, attempt, tree, branch, run.Baseline);
            string baseId = await workspace.Prepare(tree, branch, run.Baseline, prerequisites, token);
            store.Workspace(id, attempt, tree, branch, baseId);
            var handoffs = prerequisites.OrderBy(p => p.TaskId, StringComparer.Ordinal).Select(p => new
            {
                p.TaskId, p.CommitId, p.Result,
                review = reviews.LastOrDefault(r => r.TaskId == p.TaskId && r.CommitId == p.CommitId && r.Decision != null)?.Decision,
                testEvidence = reviews.LastOrDefault(r => r.TaskId == p.TaskId && r.CommitId == p.CommitId && r.TestEvidence != null)?.TestEvidence
            }).ToArray();
            var context = await Context.Build(tree, item, handoffs, token);
            Log("Context", JsonSerializer.Serialize(new { version = 1, context.Hash, context.Bytes, context.Included, context.Excluded }));
            await Workspace.CheckDestinations(tree, item, context, token);
            var adapter = agents[item.Provider];
            Log("Started", $"{adapter.Name} {await adapter.Version(token)}");
            int providerEvents = 0;
            void AgentEvent(string kind, string message)
            {
                if (kind is not ("Started" or "Output" or "Progress" or "Usage" or "Artifact" or "Warning" or "Error" or "Completed"))
                    throw new InvalidDataException("Unsupported provider event kind.");
                if (Interlocked.Increment(ref providerEvents) > 2048) throw new InvalidDataException("Provider event limit exceeded.");
                store.Event(id, item.Id, kind, Diagnostics.Safe(message));
            }
            var proposal = await adapter.Execute(new(item, context, item.Dependencies), AgentEvent, token);
            var (commit, changed) = await Workspace.Apply(tree, item, context, proposal, token);
            var patchCheck = await Processes.GitRaw(tree, token, "diff", "--check", baseId, commit, "--");
            string evidence = $"git diff --check exited {patchCheck.Code}.";
            var result = new TaskResult($"Produced {string.Join(", ", item.Deliverables)}.", changed, item.Contracts ?? [],
                [evidence], ["Acceptance criteria need human verification."], ["Inspect the diff and run the project tests."]);
            Log("Artifact", JsonSerializer.Serialize(new { commit, changed }));
            Log("Completed", "Provider finished. Deliverables validated.");
            store.Move(id, attempt, "Succeeded", sha: commit, result: result);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // The process may exit with a pipe error when killed. Check the cancellation sources first.
            string detail = stop.IsCancellationRequested ? "Cancellation requested." :
                deadline.IsCancellationRequested ? "Task timeout expired." : Diagnostics.Safe(ex.Message);
            Log("Error", detail);
            store.Move(id, attempt, stop.IsCancellationRequested ? "Cancelled" : "Failed", detail);
        }
    }
}
