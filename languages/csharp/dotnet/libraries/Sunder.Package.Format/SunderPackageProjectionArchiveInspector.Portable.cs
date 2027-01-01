using System.Security.Cryptography;

namespace Sunder.Package.Format;

public static partial class SunderPackageProjectionArchiveInspector
{
    private static async Task<SunderPackageProjectionArchiveValidationResult> InspectPortableAsync(
        string root, Dictionary<string, MetadataFile> files, CancellationToken token)
    {
        var descriptor = StrictJsonSerializer.Deserialize(files[SunderPackageProjectionFormat.DescriptorPath].Json,
            JsonContext.SunderPackageProjectionDescriptor);
        var errors = new List<string>();
        var key = ValidateDescriptor(descriptor, errors, SunderPackageProjectionFormat.PortableProjectionFormatVersion);
        var manifest = files[SunderPackageProjectionFormat.ManifestPath].Bytes;
        var index = files[SunderPackageProjectionFormat.ContentIndexPath].Bytes;
        ValidateManifestHash(descriptor, manifest, errors);
        ValidateProjectionIdentity(descriptor, index, errors);
        if (descriptor is null || key is null || errors.Count > 0) return new(null, null, null, [], errors);

        var layer = await SunderPortableArchive.InspectLayerAsync(root, key.Value, token);
        if (descriptor.PackageId != layer.Id || descriptor.PackageVersion != layer.Version
            || layer.ContentIdentity != SunderPackageInspectionFiles.ContentIdentity(SHA256.HashData(manifest), SHA256.HashData(index)))
            throw new InvalidDataException("Portable projection metadata differs from the declared release.");

        // Only verified files in this layer can be handed to the composer.
        // Rows for other layers in the full index are evidence, not payload.
        var paths = layer.Index.Files!.Select(entry => ArchiveRelativePath.Parse(entry!.Path!))
            .Where(path => SunderPackageProjectionFormat.IncludesPortableFile(key.Value, path)).ToArray();
        return new(descriptor, layer.Package, layer.Index, [], [])
        {
            ExtractedProjection = new(Path.GetFullPath(root), key.Value, paths),
            SourceContentIdentity = layer.ContentIdentity,
        };
    }
}
