namespace TopFeed.Infrastructure.Sync;

/// <summary>A warning or error the push agent logged, as it sent it with a report.</summary>
/// <param name="Level">"warn" or "error".</param>
/// <param name="Count">How often the agent logged it since its report before (the same message, numbers aside).</param>
public sealed record AgentNote(string Level, string Message, DateTimeOffset? FirstAt, DateTimeOffset? LastAt, int Count)
{
    public bool IsError => Level == AgentNotes.Error;
}

public static class AgentNotes
{
    public const string Warn = "warn", Error = "error";
    public const int MaxNotes = 20, MaxMessageLength = 500;

    /// <summary>
    /// The notes of a payload as they are kept: at most <see cref="MaxNotes"/>, errors first, messages cut to
    /// <see cref="MaxMessageLength"/> characters, an unknown level read as a warning. Null when the agent sent none
    /// (agents before 1.8), an empty list when it had none.
    /// </summary>
    public static IReadOnlyList<AgentNote>? Clean(IEnumerable<PushNote?>? notes) =>
        notes?.OfType<PushNote>()
            .Where(n => !string.IsNullOrWhiteSpace(n.Message))
            .Select(n => new AgentNote(
                string.Equals(n.Level?.Trim(), Error, StringComparison.OrdinalIgnoreCase) ? Error : Warn,
                Clip(n.Message!.Trim()), n.FirstAt, n.LastAt, Math.Max(1, n.Count ?? 1)))
            .OrderByDescending(n => n.IsError).ThenByDescending(n => n.LastAt)
            .Take(MaxNotes).ToList();

    private static string Clip(string s) => s.Length <= MaxMessageLength ? s : s[..(MaxMessageLength - 3)] + "...";
}
