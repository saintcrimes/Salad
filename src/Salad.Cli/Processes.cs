using System.Diagnostics;
using System.Text;

namespace Salad.Cli;

public sealed record Output(int Code, string Stdout, string Stderr);
public sealed class ProcessOutputLimitException() : IOException("Process output limit exceeded.");

public delegate Task<Output> ProcessRunner(string executable, IEnumerable<string> arguments, string cwd, CancellationToken token,
    string? input = null, int limit = 512 * 1024, Action<string>? stdoutLine = null);

public static class Processes
{
    public static string FindExecutable(string name)
    {
        var filename = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            if (Path.IsPathFullyQualified(dir) && File.Exists(Path.Combine(dir, filename))) return Path.Combine(dir, filename);
        throw new FileNotFoundException($"Install an executable named {filename} on PATH. Windows needs a native executable.");
    }

    public static async Task<Output> Execute(string exe, IEnumerable<string> args, string cwd,
        CancellationToken token, string? input = null, int limit = 512 * 1024, Action<string>? stdoutLine = null)
    {
        var start = new ProcessStartInfo(exe == "git" ? FindExecutable("git") : exe)
        {
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardError = true,
            RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        if (exe == "git")
        {
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            start.Environment["GIT_ALLOW_PROTOCOL"] = "";
            start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        }
        token.ThrowIfCancellationRequested();
        using var p = Process.Start(start) ?? throw new IOException($"Cannot launch {exe}");
        void Stop() { try { if (!p.HasExited) p.Kill(true); } catch (InvalidOperationException) { } }
        using var registration = token.Register(Stop);
        async Task<string> Drain(StreamReader reader, Action<string>? onLine = null)
        {
            var result = new StringBuilder();
            char[] block = new char[2048];
            int count, chars = 0;
            try
            {
                while ((count = await reader.ReadAsync(block.AsMemory(), token)) > 0)
                {
                    chars += count;
                    if (chars > limit) throw new ProcessOutputLimitException();
                    if (onLine == null) result.Append(block, 0, count);
                    else
                    {
                        for (int i = 0; i < count; i++)
                        {
                            if (block[i] != '\n') result.Append(block[i]);
                            else
                            {
                                onLine(result.ToString().TrimEnd('\r'));
                                result.Clear();
                            }
                        }
                    }
                }
                if (onLine != null && result.Length != 0) onLine(result.ToString());
                return onLine == null ? result.ToString() : "";
            }
            catch
            {
                Stop();
                throw;
            }
        }
        async Task Feed()
        {
            try { if (input != null) await p.StandardInput.WriteAsync(input.AsMemory(), token); }
            catch (IOException) { /* The process may reject arguments before reading stdin. */ }
            finally { p.StandardInput.Close(); }
        }
        var stdout = Drain(p.StandardOutput, stdoutLine);
        var stderr = Drain(p.StandardError);
        try
        {
            await Task.WhenAll(stdout, stderr, Feed(), p.WaitForExitAsync(token));
            token.ThrowIfCancellationRequested();
            return new(p.ExitCode, await stdout, await stderr);
        }
        finally { Stop(); }
    }

    public static Task<Output> GitRaw(string cwd, CancellationToken token, params string[] args) =>
        Execute("git", new[] { "-c", "core.hooksPath=" + typeof(Processes).Assembly.Location,
            "-c", "commit.gpgSign=false", "-c", "merge.gpgSign=false", "-c", "user.name=Salad",
            "-c", "user.email=salad@localhost", "-c", "core.fsmonitor=false", "-c", "rerere.enabled=false", "-c", "submodule.recurse=false" }.Concat(args), cwd, token);

    public static async Task<string> Git(string cwd, CancellationToken token, params string[] args)
    {
        var r = await GitRaw(cwd, token, args);
        if (r.Code != 0) throw new IOException($"Git {args[0]} failed ({r.Code}). Inspect the preserved worktree.");
        return r.Stdout.TrimEnd('\n', '\r');
    }
}
