using Microsoft.Extensions.Configuration;
using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Infrastructure.Sync;

/// <summary>
/// An open review of automatic writes. The key names the setup the review belongs to (target, mapping, dry run
/// switches, empty sources); the figures are the size of the plan that was shown. An approval covers the next run
/// under the same key whose plan is not larger than these figures.
/// </summary>
public sealed record WriteReview(string? Key, string? Summary, DateTimeOffset? ApprovedUntil = null,
    int Serials = 0, int Creates = 0, long Removed = 0, string? Empty = null, int SoftwareRemovals = 0)
{
    /// <summary>The sources whose empty result this review covers.</summary>
    public IReadOnlyList<string> EmptySources() => (Empty ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

    public WriteReview() : this(null, null) { }
    public const string Setting = "write_review";
    internal static string Hash(string content) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
}

internal sealed record WriteSafety(int SerialPercent, int RemovalPercent, int Creates, int HistoryDays, int AbsentPercent, int SoftwareRemovals = 10)
{
    internal static WriteSafety From(IConfiguration? config)
    {
        int Limit(string key, int fallback, int max = int.MaxValue) =>
            int.TryParse(config?["Safety:" + key], out var value) && value >= 0 && value <= max ? value : fallback;
        return new(Limit("SerialPercent", 10, 100), Limit("RemovalPercent", 50, 100),
            Limit("Creates", 100), Limit("HistoryDays", 0, 36500), Limit("AbsentPercent", 20, 100), Limit("SoftwareRemovals", 10));
    }

    internal bool LargeRemoval(ActionDispatcher actions) =>
        actions.Removed > 0 && actions.Removed * 100L >= RemovalPercent * actions.Previous;

    /// <summary>True while every figure of the plan is below its threshold.</summary>
    internal bool Harmless(int serials, int creates, long removed, long previous, int fleet, int softwareRemovals = 0) =>
        serials * 100L <= SerialPercent * (long)fleet && (creates == 0 || creates < Creates) &&
        (softwareRemovals == 0 || softwareRemovals < SoftwareRemovals) &&
        !(removed > 0 && removed * 100L >= RemovalPercent * previous);

    // A held run updates local inventory counts. Keep the review open even if that makes
    // the same drop appear harmless on the next pass. The key names the setup, not every single write: the sources
    // are pulled again before the approved run, so its plan is never exactly the one that was shown. An approval
    // covers a plan that is not larger than the reviewed one.
    internal WriteReview Review(WriteReview prior, ActionDispatcher preview, int fleet, List<string> empty,
        DryRunSettings dry, IntegrationConfig target, string? softwareTemplateId, TopdeskMappingConfig mapping, DateTimeOffset now,
        IReadOnlyDictionary<string, (int Records, int Devices)>? emptyImpact = null)
    {
        if (prior.Key == null && empty.Count == 0 && Harmless(preview.Serials, preview.Creates, preview.Removed, preview.Previous, fleet, preview.Removals))
            return prior;

        var sources = empty.Order(StringComparer.Ordinal).ToList();
        var key = WriteReview.Hash(Json.Write(new
        {
            empty = sources,
            kinds = dry.Kinds.Order(),
            integrations = dry.Integrations.Order(StringComparer.Ordinal),
            target.Id, target.UseFake, url = target.Setting("baseUrl"), softwareTemplateId, mapping,
        }));
        var within = prior.Key == key && preview.Serials <= prior.Serials && preview.Creates <= prior.Creates &&
            preview.Removed <= prior.Removed && preview.Removals <= prior.SoftwareRemovals;
        if (within)
        {
            if (prior.ApprovedUntil > now) return new WriteReview();
            // Creates are counted anew in every run, so an open review shows how many there still are. It stays open, and
            // the other figures stay as reviewed: a held run already took them over locally.
            return prior.Creates != preview.Creates && prior is { Removed: 0, SoftwareRemovals: 0 } && sources.Count == 0
                ? prior with { ApprovedUntil = null, Creates = preview.Creates, Summary = Figures(prior.Serials, preview.Creates, 0, preview.Previous) }
                : prior with { ApprovedUntil = null };
        }
        var summary = Figures(preview.Serials, preview.Creates, preview.Removed, preview.Previous) +
            (preview.Removals > 0 ? $" {preview.Removals} software assets would be archived or deleted in TOPdesk." : "");
        // The figures above do not show what an empty source costs: its records are still there while its result is
        // refused, and after the approval they go two runs later (deletion guard), when no review is open any more.
        if (sources.Count > 0)
            summary += $" Empty sources include {string.Join(", ", sources.Select(Named))}: approving accepts their empty result" +
                (emptyImpact is null ? "." : " and removes these records, with what the devices have from them.");
        static string Figures(int serials, int creates, long removed, long previous) =>
            $"{serials} serial replacements, {creates} creates, {removed} fewer installations out of {previous}.";
        string Named(string id) => emptyImpact is null || !emptyImpact.TryGetValue(id, out var hit) ? id
            : $"{id} ({hit.Records} records, {hit.Devices} linked devices)";
        return new WriteReview(key, summary, null, preview.Serials, preview.Creates, preview.Removed, string.Join(',', sources), preview.Removals);
    }
}
