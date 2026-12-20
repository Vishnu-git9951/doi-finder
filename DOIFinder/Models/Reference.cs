namespace DOIFinder.Models;

public enum MatchStatus { Found, NotFound, Failed }

public sealed class Reference
{
    public int    Index       { get; init; }
    public string Text        { get; init; } = string.Empty;
    public string? Doi        { get; set; }
    public MatchStatus MatchStatus { get; set; } = MatchStatus.NotFound;
}
