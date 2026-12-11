using System.Text;
using Salad.Core;
using static Salad.Cli.Processes;

namespace Salad.Cli;

public sealed class Workspace(string root)
{
    public string Root { get; } = PhysicalDirectory(root);

    private static string PhysicalDirectory(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        var parts = new Stack<string>();
        for (; directory.Parent != null; directory = directory.Parent) parts.Push(directory.Name);
        string current = directory.FullName;
        foreach (var part in parts)
        {
            var next = new DirectoryInfo(Path.Combine(current, part));
            current = next.LinkTarget == null ? next.FullName : next.ResolveLinkTarget(true)!.FullName;
        }
        return current;
    }
    public string State => Path.Combine(Root, ".salad");
    public Store Store => new(State);

    public async Task Open(bool initialize, CancellationToken token)
    {
        var top = await GitRaw(Root, token, "rev-parse", "--show-toplevel");
        if (top.Code != 0 || !SamePath(Root, top.Stdout.TrimEnd('\r', '\n')) || !Directory.Exists(Path.Combine(Root, ".git")))
            throw new InvalidDataException("Run Salad at the root of a primary Git checkout. Use git init for a new project.");
        var drivers = await GitRaw(Root, token, "config", "--local", "--includes", "--name-only", "--get-regexp",
            @"^(filter\..*\.(clean|smudge|process)|merge\..*\.driver|diff\..*\.(command|textconv)|core\.alternaterefscommand)$");
        if (drivers.Code != 1) throw new InvalidDataException("Repository-local external Git drivers are unsupported for unattended worktrees.");
        if ((await Git(Root, token, "ls-files", "-z", "--", ".salad")).Length != 0)
            throw new InvalidDataException("The repository tracks .salad. Local state must be private.");
        RejectLinks(State);
        foreach (var file in new[] { ".gitignore", "state.db", "state.db-wal", "state.db-shm", "state.db-journal", "coordinator.lock", "trees" })
            RejectLinks(Path.Combine(State, file));
        if (!initialize && !File.Exists(Path.Combine(State, "state.db")))
            throw new InvalidDataException("Run salad init first.");
        if (initialize)
        {
            if (!Directory.Exists(State))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(State);
                else Directory.CreateDirectory(State, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            string ignore = Path.Combine(State, ".gitignore");
            if (!File.Exists(ignore))
            {
                using var f = new FileStream(ignore, FileMode.CreateNew, FileAccess.Write);
                f.Write("*\n"u8);
            }
        }
        if ((await GitRaw(Root, token, "check-ignore", "-q", "--", ".salad/state.db")).Code != 0)
            throw new InvalidDataException("Add /.salad/ to your Git exclusions before continuing.");
        Store.Init();
    }

    public static void RejectLinks(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget != null || new DirectoryInfo(path).LinkTarget != null ||
            ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException($"Linked Salad path: {Path.GetFileName(path)}");
    }

    public FileStream Lock()
    {
        try { return new FileStream(Path.Combine(State, "coordinator.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new CoordinatorBusyException("Another coordinator holds this project. Use status, logs or cancel.", ex); }
    }

    public async Task<string> Baseline(CancellationToken token)
    {
        if ((await Git(Root, token, "status", "--porcelain=v1", "-z", "--untracked-files=all")).Length != 0)
            throw new InvalidDataException("Commit or set aside existing working tree changes before starting a run.");
        var result = await GitRaw(Root, token, "rev-parse", "--verify", "HEAD^{commit}");
        if (result.Code != 0) throw new InvalidDataException("Create an initial Git commit before starting a run.");
        return result.Stdout.Trim();
    }

    public (string Tree, string Branch) Location(string run, string task, int number)
    {
        if (!Plan.SafeId(run) || !Plan.SafeId(task) || number is < 1 or > 3) throw new InvalidDataException("Invalid attempt identity.");
        var parent = Path.Combine(State, "trees", run);
        var tree = Path.Combine(parent, $"{task}-{number}");
        foreach (var path in new[] { State, Path.Combine(State, "trees"), parent, tree }) RejectLinks(path);
        return (tree, $"salad/{run}/{task}-{number}");
    }

    public async Task<string> Prepare(string tree, string branch, string baseline, IEnumerable<Attempt> prerequisites, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(tree)!);
        if (Directory.Exists(tree) || File.Exists(tree)) throw new IOException("Attempt directory already exists.");
        await Git(Root, token, "worktree", "add", "--no-track", "-b", branch, tree, baseline);
        foreach (var a in prerequisites.OrderBy(d => d.TaskId, StringComparer.Ordinal))
        {
            var merge = await GitRaw(tree, token, "merge", "--ff", "--no-edit", "--no-stat", "--no-autostash", "--no-verify", a.CommitId!);
            if (merge.Code != 0)
            {
                string conflicts = await Git(tree, token, "diff", "--name-only", "--diff-filter=U");
                throw new InvalidDataException($"Prerequisite integration failed for {a.TaskId}. Conflicts: {conflicts}");
            }
        }
        return await Git(tree, token, "rev-parse", "HEAD");
    }

    public static async Task CheckDestinations(string tree, WorkItem task, Context context, CancellationToken token)
    {
        foreach (string path in task.Deliverables)
        {
            string full = Paths.Resolve(tree, path);
            if (Directory.Exists(full) || await Context.Ignored(tree, path, token))
                throw new InvalidDataException($"Directory or ignored output: {path}");
            if (File.Exists(full) && !context.Included.Contains(path, StringComparer.Ordinal))
                throw new InvalidDataException($"Include existing destination in task inputs before replacing {path}.");
            await CheckGitType(tree, path, token);
        }
    }

    public static async Task<(string Commit, string[] Changed)> Apply(string tree, WorkItem task, Context context,
        Proposal proposal, CancellationToken token)
    {
        if (proposal.Files == null || !proposal.Files.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(task.Deliverables))
            throw new InvalidDataException("Provider proposal must contain exactly the reviewed deliverables.");
        await CheckDestinations(tree, task, context, token);
        int size = 0;
        foreach (string content in proposal.Files.Values)
        {
            if (content is null || content.Contains('\0') || (size += Encoding.UTF8.GetByteCount(content)) > 262144)
                throw new InvalidDataException("File proposal exceeds text or size limits.");
        }
        foreach (var (path, content) in proposal.Files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var full = Paths.Resolve(tree, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, new UTF8Encoding(false), token);
        }
        await Git(tree, token, ["add", "--", .. task.Deliverables]);
        string[] changed = (await Git(tree, token, "diff", "--cached", "--no-renames", "--name-only", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (changed.Except(task.Scope, StringComparer.Ordinal).Any() ||
            (await Git(tree, token, "diff", "--name-only", "-z")).Length != 0 ||
            (await Git(tree, token, "ls-files", "--others", "--exclude-standard", "-z")).Length != 0)
            throw new InvalidDataException("The worktree has changes outside the staged deliverables.");
        if (changed.Length != 0) await Git(tree, token, "commit", "-m", $"Salad task {task.Id}");
        return (await Git(tree, token, "rev-parse", "HEAD"), changed);
    }

    public static async Task CheckGitType(string tree, string path, CancellationToken token)
    {
        // On Windows Git may check out a symlink as an ordinary file. Check index modes as well.
        var parts = path.Split('/');
        for (int i = 1; i <= parts.Length; i++)
        {
            var candidate = string.Join("/", parts.Take(i));
            string modes = await Git(tree, token, "ls-tree", "-z", "HEAD", "--", candidate);
            foreach (var entry in modes.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = entry.IndexOf('\t');
                if (tab >= 0 && entry[(tab + 1)..].Equals(candidate, StringComparison.OrdinalIgnoreCase)
                    && (entry.StartsWith("120000 ") || entry.StartsWith("160000 ")))
                    throw new InvalidDataException($"Linked Git entry: {candidate}");
            }
        }
    }

    public async Task<bool> Remove(string run, Attempt a, CancellationToken token)
    {
        var (tree, branch) = Location(run, a.TaskId, a.Number);
        if (a.Workspace == null || !Directory.Exists(tree)) return false;
        if (a.State != "Succeeded" || !SamePath(tree, a.Workspace) || branch != a.Branch ||
            await Git(tree, token, "symbolic-ref", "--short", "HEAD") != branch ||
            await Git(tree, token, "rev-parse", "HEAD") != a.CommitId)
            throw new InvalidDataException($"Cannot clean modified or unsuccessful attempt {a.TaskId}.");
        if ((await Git(tree, token, "status", "--porcelain", "--ignored", "-z")).Length != 0)
            throw new InvalidDataException("Worktree contains local changes. Cleanup stopped.");
        await Git(Root, token, "worktree", "remove", tree);
        return true;
    }

    public static bool SamePath(string a, string b) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(a))
        .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

public sealed class CoordinatorBusyException(string message, Exception inner) : IOException(message, inner);
