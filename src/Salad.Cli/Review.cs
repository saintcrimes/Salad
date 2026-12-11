using static Salad.Cli.Processes;

namespace Salad.Cli;

public sealed record HumanReview(string TaskId, int Attempt, string CommitId, string? Decision, string? TestEvidence, DateTimeOffset Time);
public sealed record ReviewEntry(Attempt Attempt, string Diff, string Acceptance, HumanReview[] Evidence, string? ObservedHead, string[] Conflicts);

public static class Review
{
    public static bool Approved(string task, Attempt attempt, IEnumerable<HumanReview> reviews) =>
        reviews.LastOrDefault(r => r.TaskId == task && r.Attempt == attempt.Number && r.CommitId == attempt.CommitId && r.Decision != null)?.Decision == "approved";

    public static async Task<List<ReviewEntry>> Read(Workspace w, RunInfo run, CancellationToken token)
    {
        List<ReviewEntry> report = [];
        var reviews = w.Store.Reviews(run.Id);
        foreach (var a in w.Store.Attempts(run.Id))
        {
            string diff = "";
            string? head = null;
            string[] conflicts = [];
            try
            {
                if (a.BaseId != null && a.CommitId != null)
                    diff = await Git(w.Root, token, "diff", "--no-ext-diff", "--no-textconv", "--no-color", a.BaseId, a.CommitId, "--");
                else if (a.Workspace != null && Directory.Exists(a.Workspace))
                {
                    var tree = w.Location(run.Id, a.TaskId, a.Number).Tree;
                    if (!Workspace.SamePath(tree, a.Workspace)) throw new InvalidDataException("Unexpected worktree location.");
                    if (File.Exists(Path.Combine(tree, ".git")) && Workspace.SamePath(tree, await Git(tree, token, "rev-parse", "--show-toplevel")))
                    {
                        head = await Git(tree, token, "rev-parse", "HEAD");
                        conflicts = (await Git(tree, token, "diff", "--name-only", "--diff-filter=U", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                        diff = await Git(tree, token, "diff", "--no-ext-diff", "--no-textconv", "--no-color", a.BaseId ?? "HEAD", "--");
                        var status = await Git(tree, token, "status", "--short", "--untracked-files=all");
                        if (status.Length != 0) diff += "\n" + status;
                    }
                }
            }
            catch (ProcessOutputLimitException)
            {
                diff = "Diff exceeds the preview limit. Inspect the recorded commits or the preserved worktree with Git.";
            }
            var evidence = reviews.Where(r => r.TaskId == a.TaskId && r.Attempt == a.Number && r.CommitId == a.CommitId).ToArray();
            report.Add(new(a, diff, evidence.LastOrDefault(r => r.Decision != null)?.Decision ?? "Awaiting human review", evidence, head, conflicts));
        }
        return report;
    }
}
