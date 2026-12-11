namespace Salad.Core;

// Version 1 value objects. A dependency is represented by its task ID in plan JSON.
public sealed record Project(int Version, string Root, string Planner = "fake");
public sealed record AgentProfile(string Name, int MaxParallel, string Capabilities, int Version = 1);
public sealed record TaskResult(string Summary, string[] ChangedPaths, string[] Contracts,
    string[] TestResults, string[] UnresolvedIssues, string[] NextSteps, int Version = 1);
public sealed record RunEvent(long Sequence, string TaskId, string Time, string Kind, string Message, int Version = 1);

public static class Scheduling
{
    public static bool Terminal(string state) => state is "Succeeded" or "Failed" or "Blocked" or "Cancelled" or "Interrupted";

    public static bool Blocked(WorkItem item, IReadOnlyDictionary<string, string> states) =>
        item.Dependencies.Any(id => Terminal(states[id]) && states[id] != "Succeeded");

    public static bool Ready(WorkItem item, IReadOnlyDictionary<string, string> states) =>
        item.Dependencies.All(id => states[id] == "Succeeded");
}
