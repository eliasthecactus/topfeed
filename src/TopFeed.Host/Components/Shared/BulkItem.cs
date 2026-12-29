using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Components.Shared;

/// <summary>One entry of a bulk action, as <c>BulkPanel</c> lists it before and after the work.</summary>
/// <param name="Id">The row of the list it stands for.</param>
/// <param name="Title">What it is, for example the hostname.</param>
/// <param name="Subtitle">A second line, for example the serial number.</param>
/// <param name="Plan">What happens to it.</param>
/// <param name="Detail">Why, or what to look at before confirming.</param>
/// <param name="LeftOut">Why the action leaves it alone, whatever is ticked.</param>
/// <param name="Doubt">Why it takes part only when it is ticked in the panel. Entries with the same doubt are listed together.</param>
/// <param name="DoubtHint">What the doubt can also mean.</param>
public sealed record BulkItem(Guid Id, string Title, string? Subtitle, string? Plan, string? Detail = null, string? LeftOut = null, string? Doubt = null, string? DoubtHint = null)
{
    /// <summary>Ticked in spite of its <see cref="Doubt"/>.</summary>
    public bool Ticked { get; set; }

    public bool TakesPart => LeftOut is null && (Doubt is null || Ticked);

    /// <summary>What it came to; null until it was its turn.</summary>
    public ResolutionResult? Result { get; set; }
}
