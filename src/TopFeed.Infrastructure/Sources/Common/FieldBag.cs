using TopFeed.Core.Model;

namespace TopFeed.Infrastructure.Sources.Common;

/// <summary>Collects field values of one record, skipping unknown (null/empty) values.</summary>
internal sealed class FieldBag
{
    private readonly Dictionary<string, FieldValue> _fields = new(StringComparer.Ordinal);
    private readonly DateTimeOffset? _at;

    public FieldBag(DateTimeOffset? at = null) => _at = at;

    public FieldBag Set(string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) _fields[key] = FieldValue.Of(value.Trim(), _at);
        return this;
    }

    /// <summary>
    /// Free text as one line. TOPdesk may store line breaks in another form than they were sent, which would look like a
    /// change made by hand at every run; a single-line field refuses them.
    /// </summary>
    public FieldBag SetText(string key, string? value) =>
        Set(key, value is null ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

    public FieldBag Set(string key, long? value)
    {
        if (value is not null) _fields[key] = FieldValue.Of(value, _at);
        return this;
    }

    public FieldBag Set(string key, bool? value)
    {
        if (value is not null) _fields[key] = FieldValue.Of(value, _at);
        return this;
    }

    public IReadOnlyDictionary<string, FieldValue> Build() => _fields;
}
