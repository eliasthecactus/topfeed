using TopFeed.Core.Model;
using TopFeed.Core.Software;

namespace TopFeed.Infrastructure.Sync;

/// <summary>The sources that list an installation, as they are stored: the one that is named, and the others separated by commas.</summary>
internal static class InstallSources
{
    public static (string Named, string Others) Store(IEnumerable<SourceKind> sources)
    {
        var all = EffectiveSoftwareCalculator.InOrder(sources);
        return (all.Count == 0 ? "" : all[0].ToString(), string.Join(',', all.Skip(1)));
    }

    public static IEnumerable<string> All(string named, string others) =>
        others.Split(',', StringSplitOptions.RemoveEmptyEntries).Prepend(named).Where(s => s.Length > 0);

    public static IEnumerable<SourceKind> Kinds(string named, string others) =>
        All(named, others).Where(s => Enum.TryParse<SourceKind>(s, out _)).Select(Enum.Parse<SourceKind>);
}
