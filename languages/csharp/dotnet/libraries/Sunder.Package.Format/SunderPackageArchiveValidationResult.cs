namespace Sunder.Package.Format;

public sealed record SunderPackageArchiveValidationResult(
    SunderPackageManifest? Manifest,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors)
{
    public SunderPackageContentIndex? ContentIndex { get; init; }

    /// <summary>Full-source identity of a successfully inspected development folder or archive.</summary>
    public string? SourceContentIdentity { get; init; }

    /// <summary>SHA-256 of the exact compressed bytes inspected by InspectArchiveAsync.</summary>
    public string? ArchiveSha256 { get; init; }

    public bool Success => Manifest is not null && ContentIndex is not null && Errors.Count == 0;
}
