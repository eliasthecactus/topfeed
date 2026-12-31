namespace TopFeed.Web;

/// <summary>The program whose pages these are: TopFeed, or an integration proxy.</summary>
/// <param name="Container">The usual name of its container, for the hint how to restart it.</param>
public sealed record Product(string Name, string Container)
{
    public static readonly Product TopFeed = new("TopFeed", "topfeed");
}
