namespace Yawble.Core.Teams;

/// <summary>
/// What the target's one call for a move that creates did (<c>BusEngine.ImportCreatingAsync</c>): the import, what the creation made, and the program
/// bindings it set or left open. <see cref="Links"/> and <see cref="Bindings"/> are null for a package without a <c>setup.json</c>, which is imported as today.
/// </summary>
public sealed record CreatingImportResult(ImportResult Import, LinkCreateResult? Links, TeamProgramBindings.BoundBindings? Bindings)
{
    /// <summary>What the cloud is told about the entries (<c>move.ready</c>); null when <see cref="Links"/> is.</summary>
    public MoveLinkLists? Lists { get; init; }
}
