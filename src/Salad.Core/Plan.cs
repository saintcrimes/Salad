using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Salad.Core;

public sealed record WorkItem(string Id, string Title, string Objective, string[] Acceptance,
    string[] Dependencies, string Provider, string[] Scope, string[] Inputs, string[] Deliverables,
    int ContextBytes = 32768, int TimeoutSeconds = 120, string[]? Contracts = null, string[]? ReviewedDependencies = null);

public sealed record Plan(int Version, string Id, WorkItem[] Tasks)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Plan Demo(string objective)
    {
        WorkItem Item(string id, params string[] dependencies)
        {
            string path = $"demo/{id}.md";
            return new(id, id, objective, [$"Create {path} with a task summary"], dependencies,
                "fake", [path], dependencies.Select(d => $"demo/{d}.md").ToArray(), [path]);
        }
        return new(1, "p-" + Guid.NewGuid().ToString("N"), [Item("design"), Item("checks"), Item("summary", "design", "checks")]);
    }

    public void Validate(IReadOnlySet<string>? providers = null)
    {
        providers ??= new HashSet<string> { "fake", "codex", "claude" };
        if (Version != 1 || !SafeId(Id) || Tasks is not { Length: > 0 and <= 64 })
            throw new InvalidDataException("Expected a version 1 plan with a valid ID and 1–64 tasks.");
        var completed = new HashSet<string>();
        var ids = new HashSet<string>();
        foreach (var t in Tasks)
        {
            if (t is null || !SafeId(t.Id) || !ids.Add(t.Id))
                throw new InvalidDataException($"Invalid or duplicate task ID: {t?.Id}");
            if (string.IsNullOrWhiteSpace(t.Title) || t.Title.Length > 160 ||
                string.IsNullOrWhiteSpace(t.Objective) || t.Objective.Length > 16384)
                throw new InvalidDataException($"Task {t.Id} needs a title and an objective within the text limits.");
            if (t.Acceptance is not { Length: > 0 and <= 32 } || t.Acceptance.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 4096))
                throw new InvalidDataException($"Task {t.Id} needs 1–32 nonempty acceptance criteria.");
            if (!providers.Contains(t.Provider)) throw new InvalidDataException($"Unsupported provider for {t.Id}.");
            if (t.ContextBytes is < 1024 or > 262144 || t.TimeoutSeconds is < 1 or > 1800)
                throw new InvalidDataException($"Task {t.Id} exceeds context or timeout limits.");
            if (t.Scope is not { Length: > 0 and <= 32 } || t.Deliverables is not { Length: > 0 and <= 32 } ||
                t.Inputs is not { Length: <= 64 } || t.Contracts is { Length: > 32 })
                throw new InvalidDataException($"Invalid scope, deliverables, inputs or contracts for {t.Id}.");
            if (t.Dependencies is not { Length: <= 63 } || t.Dependencies.Distinct().Count() != t.Dependencies.Length)
                throw new InvalidDataException($"Invalid or duplicate dependencies for {t.Id}.");
            if (t.ReviewedDependencies is { } reviewed && (reviewed.Except(t.Dependencies).Any() || reviewed.Distinct().Count() != reviewed.Length))
                throw new InvalidDataException($"Reviewed dependencies must be unique prerequisites of {t.Id}.");
            foreach (var path in t.Scope.Concat(t.Inputs).Concat(t.Deliverables).Concat(t.Contracts ?? [])) Paths.Validate(path);
            for (int i = 0; i < t.Scope.Length; i++)
                if (t.Scope.Skip(i + 1).Any(p => Paths.Overlap(t.Scope[i], p)))
                    throw new InvalidDataException($"Conflicting output paths for {t.Id}.");
            if (t.Deliverables.Distinct(StringComparer.OrdinalIgnoreCase).Count() != t.Deliverables.Length)
                throw new InvalidDataException($"Duplicate deliverables for {t.Id}.");
            if (t.Deliverables.Except(t.Scope, StringComparer.Ordinal).Any())
                throw new InvalidDataException($"Deliverables outside scope for {t.Id}.");
        }
        var ancestors = new Dictionary<string, HashSet<string>>();
        while (completed.Count < Tasks.Length)
        {
            var t = Tasks.FirstOrDefault(x => !completed.Contains(x.Id) && x.Dependencies.All(completed.Contains))
                ?? throw new InvalidDataException("Dependency cycle or missing prerequisite.");
            ancestors[t.Id] = t.Dependencies.SelectMany(d => ancestors[d].Append(d)).ToHashSet();
            foreach (var other in Tasks.Where(x => completed.Contains(x.Id) && !ancestors[t.Id].Contains(x.Id)))
                if (t.Scope.Any(p => other.Scope.Any(q => Paths.Overlap(p, q))))
                    throw new InvalidDataException($"Parallel scopes overlap for {t.Id} and {other.Id}.");
            completed.Add(t.Id);
        }
    }

    public static bool SafeId(string? id) => id is not null && Regex.IsMatch(id, @"\A[a-z][a-z0-9-]{0,47}\z");
}

public static class Paths
{
    public static bool Overlap(string p, string q) => p.Equals(q, StringComparison.OrdinalIgnoreCase)
        || p.StartsWith(q + "/", StringComparison.OrdinalIgnoreCase) || q.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase);

    public static void Validate(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 220) throw new InvalidDataException("Invalid path length.");
        foreach (var raw in path.Split('/'))
        {
            string s = raw.ToLowerInvariant();
            if (!Regex.IsMatch(raw, @"\A[A-Za-z0-9_.-]+\z") || s.StartsWith('.') || s.EndsWith('.') || s.EndsWith(".lock")
                || s is "bin" or "obj" or "node_modules" or "target" or "dist" or "credentials" or "secrets" or "kubeconfig" or "auth.json" or "token.json" or "tokens.json" or "netrc" or "passwd"
                || s.Contains("credential") || s.Contains("secret") || s.Contains("password") || s == "service-account.json" || s.StartsWith("id_")
                || Regex.IsMatch(s, @"\.(pem|key|pfx|p12|p8|kdbx|env|jks|keytab|keystore)$|^(con|prn|aux|nul|com[0-9]|lpt[0-9])(\.|$)"))
                throw new InvalidDataException($"Excluded or nonportable path: {path}");
        }
    }

    public static string Resolve(string root, string relative)
    {
        Validate(relative);
        var current = root;
        foreach (var part in relative.Split('/'))
        {
            current = Path.Combine(current, part);
            if (new FileInfo(current).LinkTarget != null || new DirectoryInfo(current).LinkTarget != null
                || ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)))
                throw new InvalidDataException($"Linked path: {relative}");
        }
        return current;
    }
}
