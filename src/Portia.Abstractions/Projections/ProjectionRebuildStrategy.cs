namespace Cntryl.Portia;

/// <summary>Determines whether a candidate build shares the serving model's storage.</summary>
public enum ProjectionRebuildStrategy
{
    /// <summary>Builds an isolated candidate while the current generation continues serving.</summary>
    SideBySide,

    /// <summary>Temporarily withdraws reads and rebuilds the exclusively owned model in place.</summary>
    InPlace
}
