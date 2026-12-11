using System.Globalization;
using Salad.Core;

namespace Salad.Cli;

internal static class Terminal
{
    // Plan text also comes from models and imported JSON. Keep each value on its
    // own terminal line and prevent escape sequences from changing what is shown.
    internal static string Line(string text) => string.Concat(text.Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c));

    public static void Plan(TextWriter writer, Plan plan)
    {
        writer.WriteLine($"Plan {plan.Id}   ·   {plan.Tasks.Length} tasks");
        foreach (var task in plan.Tasks)
        {
            writer.WriteLine();
            writer.WriteLine($"{task.Id}   {Line(task.Title)}");
            writer.WriteLine($"  Objective       {Line(task.Objective)}");
            foreach (var criterion in task.Acceptance)
                writer.WriteLine($"  Accept when     {Line(criterion)}");
            writer.WriteLine($"  Provider        {task.Provider}");
            writer.WriteLine($"  Depends on      {Names(task.Dependencies)}");
            if (task.ReviewedDependencies is { Length: > 0 }) writer.WriteLine($"  Review first    {Names(task.ReviewedDependencies)}");
            writer.WriteLine($"  Allowed paths   {Names(task.Scope)}");
            writer.WriteLine($"  Deliverables    {Names(task.Deliverables)}");
            writer.WriteLine($"  Inputs          {Names(task.Inputs)}");
            if (task.Contracts is { Length: > 0 }) writer.WriteLine($"  Contracts       {Names(task.Contracts)}");
            writer.WriteLine($"  Limits          {task.ContextBytes} context bytes, {task.TimeoutSeconds}s per attempt");
        }
        writer.WriteLine();
        writer.WriteLine($"Start this plan with salad run {plan.Id}");
    }

    private static string Names(string[] values) => values.Length == 0 ? "none" : string.Join(", ", values);

    public static void Run(TextWriter writer, RunInfo run, string outcome, List<Attempt> history, string[] awaitingReview)
    {
        writer.WriteLine($"Run {run.Id}   {outcome}");
        writer.WriteLine($"Plan {run.PlanId}   ·   Baseline {run.Baseline}   ·   Up to {run.Parallelism} parallel");
        foreach (var attempt in history)
        {
            var detail = attempt.Detail ?? attempt.CommitId ?? "";
            writer.WriteLine($"  {attempt.TaskId,-16}  #{attempt.Number}  {attempt.State,-12}  {Line(detail)}");
        }
        if (awaitingReview.Length != 0) writer.WriteLine($"Review required for {Names(awaitingReview)}");
        writer.WriteLine($"Inspect changes with salad review {run.Id}");
    }
}
