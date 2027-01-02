using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sunder.Package.Format;

// The V1/V2 reader continues to reject "ui". A V3 declaration must always
// pass this reader, including when restoring an installed metadata receipt.
internal sealed record SunderPortableManifest(SunderPackageManifest Package, SunderUiDeclaration? Ui)
{
    internal const int Version = 3;
    internal static readonly SunderPackageJsonContext Json = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
    });

    internal static bool IsPortable(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1
                && reader.ValueTextEquals("manifestVersion"))
                return reader.Read() && reader.TokenType == JsonTokenType.Number
                    && reader.TryGetInt32(out var value) && value == Version;
        return false;
    }

    internal static SunderPortableManifest Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > SunderArchiveExtractionOptions.Default.MaxMetadataJsonBytes)
            throw new InvalidDataException("Invalid portable package manifest size.");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("manifestVersion", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != Version)
            throw new InvalidDataException("Rebuild the package with manifestVersion 3 for portable UI support.");

        // In V3 optional fields are omitted. Reject explicit nulls, including in
        // import groups and arrays, before the common nullable DTOs erase them.
        var reader = new Utf8JsonReader(bytes.Span);
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.Null)
                throw new JsonException("Portable manifest fields cannot be null.");

        // Only the original byte sequence is used to establish release identity.
        var common = new ArrayBufferWriter<byte>();
        SunderUiDeclaration? ui = null;
        using (var writer = new Utf8JsonWriter(common))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("ui"))
                    ui = property.Value.Deserialize(Json.SunderUiDeclaration)
                        ?? throw new InvalidDataException("The portable UI declaration cannot be null.");
                else property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        var package = JsonSerializer.Deserialize(common.WrittenSpan, Json.SunderPackageManifest);
        if (package?.Targets is not { } targets || targets.Count > SunderPackageFormat.SupportedRuntimeIdentifiers.Count
            || targets.Count == 0 && ui is null)
            throw new InvalidDataException("A portable package requires targets and at least one Worker or UI.");
        var errors = new List<string>();
        foreach (var target in targets)
        {
            if (target is not { Role: SunderPackageFormat.RuntimeHostRole,
                    Views: null, BrowserAccess: null, AvaloniaVersion: null }
                || !SunderPackageFormat.IsRuntimeIdentifier(target.Rid))
                throw new InvalidDataException("Expected an exact-platform Worker.");
            if (target.Kind == SunderPackageFormat.NativeWorkerTargetKind)
                errors.AddRange(SunderPackageManifestValidator.ValidateTargetMetadata(target));
            else if (target.Kind != SunderPackageFormat.WorkerTargetKind || target.ExecutionRuntime is not { } runtime
                     || !Supported(target.TargetFramework, runtime))
                throw new InvalidDataException("Expected a supported exact-platform Worker and matching execution runtime ABI.");
        }

        if (targets.Any(target => target!.Kind == SunderPackageFormat.NativeWorkerTargetKind))
            PackageTargetValidator.ValidateWorkerAgreement(targets.Select(target => target!).ToArray(), errors);
        SunderPackageManifestValidator.ValidateIdentity(package, "portable", errors);
        PackageDependencyValidator.Validate(package.DependsOn, errors);
        ui?.Validate(package, errors);
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" | ", errors));
        package.Ui = ui;
        return new(package, ui);
    }

    private static bool Supported(string? framework, SunderPackageExecutionRuntimeManifest runtime)
    {
        if (runtime is { Id: SunderPackageFormat.DotNetExecutionRuntimeId, ModuleAbi: SunderPackageFormat.DotNetWorkerModuleAbi })
            return DotNetWorkerProfile.IsSupported(framework);
        if (runtime is not { Id: SunderPackageFormat.NodeExecutionRuntimeId, ModuleAbi: SunderPackageFormat.NodeWorkerModuleAbi,
                VersionRange: { } range }) return false;
        var major = PackageTargetValidator.RuntimeMajor(range);
        return SunderToolchainPolicy.NodeRuntimeMajors.Contains(major) && framework == $"node{major}";
    }
}
