using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("TopFeed.Sources.Tests")]
// The Lenovo client and the sync runs use the same HTTP helpers as the sources.
[assembly: InternalsVisibleTo("TopFeed.Infrastructure")]
