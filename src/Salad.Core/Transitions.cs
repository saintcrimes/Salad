namespace Salad.Core;

public static class Transitions
{
    public static bool Allows(string from, string to) => (from, to) switch
    {
        ("Pending", "Ready" or "Cancelled" or "Blocked") => true,
        ("Blocked", "Ready" or "Pending") => true,
        ("Ready", "Running" or "Cancelled") => true,
        ("Running", "Succeeded" or "Failed" or "Interrupted" or "Cancelled") => true,
        _ => false
    };
}
