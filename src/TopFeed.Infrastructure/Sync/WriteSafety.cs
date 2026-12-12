using Microsoft.Extensions.Configuration;
using TopFeed.Core.DryRun;
using TopFeed.Infrastructure.Integrations;

namespace TopFeed.Infrastructure.Sync;

public sealed record WriteReview(string? Key, string? Summary, DateTimeOffset? ApprovedUntil = null)
{
    public WriteReview() : this(null, null) { }
    public const string Setting = "write_review";
    internal static string Hash(string content) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)));
}

internal sealed record WriteSafety(int SerialPercent, int RemovalPercent, int Creates, int HistoryDays)
{
    internal static WriteSafety From(IConfiguration? config)
    {
        int Limit(string key, int fallback, int max = int.MaxValue) =>
            int.TryParse(config?["Safety:" + key], out var value) && value >= 0 && value <= max ? value : fallback;
        return new(Limit("SerialPercent", 10, 100), Limit("RemovalPercent", 50, 100),
            Limit("Creates", 100), Limit("HistoryDays", 0, 36500));
    }

    internal bool LargeRemoval(ActionDispatcher actions) =>
        actions.Removed > 0 && actions.Removed * 100L >= RemovalPercent * actions.Previous;

    // A held run updates local inventory counts. Keep the review open even if that makes
    // the same drop appear harmless on the next pass. Only an identical plan consumes approval.
    internal WriteReview Review(WriteReview prior, ActionDispatcher preview, int fleet, List<string> empty,
        DryRunSettings dry, IntegrationConfig target, string? softwareTemplateId, TopdeskMappingConfig mapping, DateTimeOffset now)
    {
        if (prior.Key == null && empty.Count == 0 && preview.Serials * 100L <= SerialPercent * (long)fleet &&
            (preview.Creates == 0 || preview.Creates < Creates) && !LargeRemoval(preview))
            return prior;

        var key = WriteReview.Hash(Json.Write(new
        {
            empty = empty.Order(StringComparer.Ordinal),
            kinds = dry.Kinds.Order(),
            integrations = dry.Integrations.Order(StringComparer.Ordinal),
            target.Id, target.UseFake, url = target.Setting("baseUrl"), softwareTemplateId, mapping,
            changes = preview.Evidence.Order(StringComparer.Ordinal),
        }));
        if (prior.Key == key)
        {
            if (prior.ApprovedUntil > now) return new WriteReview();
            return prior with { ApprovedUntil = null };
        }
        var summary = $"{preview.Serials} serial replacements, {preview.Creates} creates, " +
            $"{preview.Removed} fewer installations out of {preview.Previous}.";
        if (empty.Count > 0) summary += $" Empty sources include {string.Join(", ", empty)}.";
        return new WriteReview(key, summary);
    }
}
