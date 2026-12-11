using System.Text.RegularExpressions;

namespace Salad.Cli;

public static class Diagnostics
{
    public static string Safe(string text)
    {
        string bounded = text[..Math.Min(text.Length, 2048)];
        bounded = Regex.Replace(bounded, @"(?i)(bearer\s+|(?:token|password|api[_-]?key|secret)\s*[=:]\s*)\S+", "$1[redacted]");
        bounded = Regex.Replace(bounded, @"\b(?:sk-[A-Za-z0-9_-]{8,}|gh[pousr]_[A-Za-z0-9_]{8,})", "[redacted]");
        return string.Concat(bounded.Select(c => char.IsControl(c) ? ' ' : c));
    }
}
