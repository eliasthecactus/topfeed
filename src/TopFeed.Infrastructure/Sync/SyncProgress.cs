namespace TopFeed.Infrastructure.Sync;

/// <summary>How far the running sync is.</summary>
/// <param name="Step">What it does now, as text ("Reading Intune (source 3 of 7)").</param>
/// <param name="Done">Items of this step that are done; shown with <paramref name="Total"/>.</param>
/// <param name="Total">Items of this step, or null when it has none to count.</param>
/// <param name="Approximate">The total is the one of the last run, not a count of this one.</param>
/// <param name="Fraction">Share of the whole sync, 0 to 1, estimated from how long the steps of earlier runs took.</param>
public sealed record SyncProgressState(string Trigger, DateTimeOffset StartedAt, string Step, DateTimeOffset StepStartedAt,
    int Done, int? Total, bool Approximate, double Fraction);

/// <summary>
/// Where the sync of this process is right now, for the dashboard and the Sync runs page. Kept in memory only: the run
/// writes to it, the pages read it every second. The share of the whole comes from how long each step took before, so it
/// is an estimate; it never goes back.
/// </summary>
public sealed class SyncProgress
{
    public const string TopdeskStep = "topdesk", AgentsStep = "agents", MatchingStep = "matching", ListsStep = "lists",
        PreviewStep = "preview", DevicesStep = "devices", SoftwareStep = "software", AlertsStep = "alerts", WarrantyStep = "warranty";
    public static string SourceStep(string integrationId) => "source:" + integrationId;

    /// <summary>Seconds assumed for a step that never ran here. The preview runs only when needed, so it counts for nothing until it did.</summary>
    private static double Assumed(string step) => step switch
    {
        AgentsStep or ListsStep or AlertsStep or WarrantyStep => 2, MatchingStep => 3, PreviewStep => 0, _ => 10,
    };

    private readonly Lock _lock = new();
    /// <summary>The times of earlier runs, which the bar goes by; those of this run are kept apart, so that the bar does not shift.</summary>
    private Dictionary<string, double> _seconds = [];
    private readonly Dictionary<string, double> _taken = [];
    private List<string> _plan = [];
    private bool _running, _approximate;
    private string _trigger = "", _key = "", _text = "";
    private DateTimeOffset _startedAt, _stepStartedAt;
    private int _done;
    private int? _total;
    private double _shown;

    /// <summary>A run begins.</summary>
    /// <param name="seconds">How long the steps took last time, by key.</param>
    /// <param name="steps">The steps this run is expected to take, in their order.</param>
    internal void Start(string trigger, DateTimeOffset now, IReadOnlyDictionary<string, double>? seconds, IEnumerable<string> steps)
    {
        lock (_lock)
        {
            _seconds = seconds is null ? [] : new(seconds);
            _plan = steps.ToList();
            _taken.Clear();
            (_running, _trigger, _startedAt, _key, _text, _stepStartedAt, _done, _total, _approximate, _shown) = (true, trigger, now, "", "Starting", now, 0, null, false, 0);
        }
    }

    /// <summary>Only these sources are read in this run; the others leave the plan.</summary>
    internal void OnlySources(IEnumerable<string> integrationIds)
    {
        var keep = integrationIds.Select(SourceStep).ToHashSet();
        lock (_lock) _plan.RemoveAll(k => k.StartsWith("source:", StringComparison.Ordinal) && !keep.Contains(k));
    }

    /// <summary>The next step begins; the one before is over.</summary>
    internal void Step(string key, string text)
    {
        lock (_lock)
        {
            Finish(DateTimeOffset.UtcNow);
            (_key, _text, _stepStartedAt, _done, _total, _approximate) = (key, text, DateTimeOffset.UtcNow, 0, null, false);
        }
    }

    /// <summary>The current step has so many items to work through.</summary>
    internal void Expect(int total, bool approximate = false)
    {
        lock (_lock) (_done, _total, _approximate) = (0, total > 0 ? total : null, approximate);
    }

    /// <summary>One more item of the current step.</summary>
    internal void Advance()
    {
        lock (_lock) _done++;
    }

    /// <summary>The last step is over.</summary>
    /// <returns>How long each step took, this run's times in place of earlier ones.</returns>
    internal IReadOnlyDictionary<string, double> Complete()
    {
        lock (_lock)
        {
            Finish(DateTimeOffset.UtcNow);
            _key = "";
            foreach (var (key, seconds) in _taken) _seconds[key] = seconds;
            return new Dictionary<string, double>(_seconds);
        }
    }

    /// <summary>The run is over, however it ended.</summary>
    internal void Stop() { lock (_lock) _running = false; }

    /// <summary>The state at this moment, or null when no sync runs in this process.</summary>
    public SyncProgressState? Current(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_running) return null;
            var at = _plan.IndexOf(_key);
            var whole = _plan.Sum(Seconds);
            if (at >= 0 && whole > 0)
            {
                var expected = Seconds(_key);
                var part = _total is { } t ? Math.Min(1, (double)_done / t) : expected > 0 ? Math.Min(.95, (now - _stepStartedAt).TotalSeconds / expected) : 0;
                _shown = Math.Max(_shown, Math.Min(.99, (_plan.Take(at).Sum(Seconds) + expected * part) / whole));
            }
            // More than expected (new assets since the last run): the count alone is right.
            var total = _approximate && _done > _total ? null : _total;
            return new SyncProgressState(_trigger, _startedAt, _text, _stepStartedAt, _done, total, _approximate, _shown);
        }
    }

    private double Seconds(string key) => _seconds.TryGetValue(key, out var s) ? s : Assumed(key);

    private void Finish(DateTimeOffset now)
    {
        if (_key.Length > 0) _taken[_key] = Math.Round(Math.Max(.01, (now - _stepStartedAt).TotalSeconds), 2);
    }
}
