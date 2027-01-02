using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sunder.Package.Build.Tasks;
using Sunder.Package.Format;
using Sunder.Sdk.Rpc;

namespace Sunder.Native.Package;

internal sealed record Definition(int SchemaVersion, string Id, string Name, string Summary, string Version,
    string ToolVersion, string Worker, Panel? Ui = null)
{
    internal void Validate()
    {
        if (SchemaVersion != SunderPortableManifest.Version || ToolVersion != Tool.Version)
            throw new InvalidDataException($"Use manifest V3 and the project's exact sunder-native version ({ToolVersion}).");
        Tool.Extension(Worker);
        if (Ui is not null) Tool.Extension(Ui.Language);
        var errors = new List<string>();
        SunderPackageManifestValidator.ValidateIdentity(new()
        {
            ArchiveFormatVersion = SunderPackageFormat.CurrentArchiveFormatVersion,
            Id = Id, Name = Name, Version = Version, Summary = Summary,
        }, "sunder.package.json", errors);
        if (Name != Name.Trim() || Name.Any(char.IsControl) || Ui is not null && Name.Length > SunderPackageFormat.MaxWebViewDisplayNameLength)
            errors.Add("Use a trimmed display name without control characters (at most 128 characters with a view).");
        if (errors.Count != 0) throw new InvalidDataException(string.Join(" ", errors));
        // Leave space for the ownership marker and a transaction backup token
        // within the filesystem's 255-byte component limit.
        ArchiveRelativePath.Parse($"{Id}.{Version}.sunderpkg",
            255 - GeneratedOutputTransaction.DevelopmentMarker.Length - ".backup-".Length - 36);
    }

    internal bool UsesRust => Worker == "rust" || Ui?.Language == "rust";
}

internal sealed record Panel(string Language, string[] RpcMethods);
internal sealed record Declaration(string Service, Dictionary<string, Signature> Methods);
internal sealed record Signature(string Idempotency, Dictionary<string, Scalar> Request, Scalar Result);

// Only these scalar shapes can cross the freestanding view ABI. The full RPC
// descriptor parser remains authoritative for schema and identifier validation.
internal sealed record Scalar(string Type, int? MinLength = null, int? MaxLength = null,
    long? Minimum = null, long? Maximum = null)
{
    internal const long SafeInteger = 9_007_199_254_740_991;
    internal long Lower => Minimum ?? -SafeInteger;
    internal long Upper => Maximum ?? SafeInteger;

    internal object Schema() => this switch
    {
        { Type: "string", MinLength: >= 0, MaxLength: >= 1 and <= 8192, Minimum: null, Maximum: null }
            when MinLength <= MaxLength => new { Type, MinLength, MaxLength },
        { Type: "integer", MinLength: null, MaxLength: null }
            when Lower >= -SafeInteger && Upper <= SafeInteger && Lower <= Upper =>
            new { Type, minimum = Lower, maximum = Upper },
        { Type: "boolean", MinLength: null, MaxLength: null, Minimum: null, Maximum: null } => new { Type },
        { Type: "number", MinLength: null, MaxLength: null, Minimum: null, Maximum: null } => new { Type, format = "float64" },
        _ => throw new InvalidDataException("Expected a bounded string (minLength and maxLength up to 8192), safe integer, boolean or number."),
    };
}

internal sealed record Method(string Name, Signature Signature)
{
    internal string Title => char.ToUpperInvariant(Name[0]) + Name[1..];
    internal string RequestName => Title + "Request";
    internal string CodeName => Identifier.Snake(Name);
    internal bool BorrowsText => Signature.Request.Values.Any(item => item.Type == "string");
    internal Dictionary<string, object> Fields() => Signature.Request.ToDictionary(p => p.Key, p => p.Value.Schema());
}

internal sealed record Service(string Name, Method[] Methods, SunderRpcContractDescriptor Descriptor)
{
    internal string Provider => Descriptor.ContractId + ".provider";
    internal string Permission(Method method) => $"{Descriptor.ContractId}:{Name}:{method.Name}";
    internal object Registration => new
    {
        providerId = Provider, contractId = Descriptor.ContractId, contractVersion = Descriptor.Version,
        descriptorSha256 = Descriptor.Sha256, abiSha256 = Descriptor.AbiSha256,
    };

    internal static Service Create(Definition package, Declaration source, HashSet<string> functions)
    {
        var service = Identifier.Require(source.Service, lower: true);
        ArchiveRelativePath.Parse(service + ".sunder.json");
        var contract = package.Id + "." + service;
        if (!SunderPackageNames.IsCanonicalId(contract + ".provider"))
            throw new InvalidDataException($"Package ID is too long. Leave room for '.{service}.provider' within 128 characters.");
        if (source.Methods.Count is < 1 or > 64)
            throw new InvalidDataException($"Expected 1–64 methods in {service}.");
        var methods = new List<Method>();
        var schemas = new Dictionary<string, object>();
        var operations = new Dictionary<string, object>();
        foreach (var (name, signature) in source.Methods.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var method = new Method(Identifier.Require(name, lower: true, function: true), signature);
            if (!functions.Add(method.CodeName))
                throw new InvalidDataException($"Duplicate native function '{name}'. Use distinct method names across services.");
            if (signature.Request.Count is < 1 or > 32)
                throw new InvalidDataException($"Expected 1–32 required fields in {name}.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in signature.Request.Keys)
                if (!seen.Add(Identifier.Require(field))) throw new InvalidDataException($"Ambiguous field '{field}'.");
            var response = char.ToUpperInvariant(service[0]) + service[1..] + method.Title + "Result";
            schemas.Add(method.RequestName, new
            {
                type = "object", properties = method.Fields(), required = signature.Request.Keys.Order(StringComparer.Ordinal).ToArray(),
                additionalProperties = false,
            });
            schemas.Add(response, signature.Result.Schema());
            operations.Add(name, new
            {
                kind = "unary", signature.Idempotency, errors = Array.Empty<string>(),
                requestSchema = Reference(method.RequestName), responseSchema = Reference(response),
            });
            methods.Add(method);
        }
        var descriptor = SunderRpcContractDescriptor.Parse(Json.Bytes(new Dictionary<string, object>
        {
            ["descriptorVersion"] = SunderRpcProtocol.DescriptorVersion,
            ["schemaProfile"] = SunderRpcProtocol.ValueSchemaProfile,
            ["contractId"] = contract, ["version"] = package.Version, ["errors"] = new { },
            ["services"] = new Dictionary<string, object> { [service] = new { methods = operations } },
            ["$defs"] = schemas,
        }));
        return new(service, [.. methods], descriptor);

        static Dictionary<string, string> Reference(string schema) => new() { ["$ref"] = "#/$defs/" + schema };
    }
}

internal sealed record Binding(Service Service, Method Method, int Index);

internal sealed record NativeProject(string Root, Definition Package, Service[] Services, Binding[] Bindings)
{
    internal const string FileName = "sunder.package.json";
    internal string File(string relative) => Path.GetFullPath(relative, Root);
    internal string Generated => File("build/generated");
    internal string Distribution => File("dist");
    internal string WorkerEntry => "worker." + Tool.Extension(Package.Worker);
    internal string ViewEntry => "view." + Tool.Extension(Package.Ui!.Language);
    internal byte[] Registration => Json.Bytes(new
    {
        packageId = Package.Id, packageVersion = Package.Version,
        providers = Services.Select(s => s.Registration),
        methods = Services.SelectMany(s => s.Methods.Select(m => new
        {
            providerId = s.Provider, serviceId = s.Name, methodId = m.Name, kind = "unary",
        })),
    });

    internal byte[] ViewMetadata()
    {
        var methods = Bindings.Select(binding => new
        {
            identity = new
            {
                packageId = Package.Id, contractId = binding.Service.Descriptor.ContractId, contractVersion = Package.Version,
                descriptorSha256 = binding.Service.Descriptor.Sha256, abiSha256 = binding.Service.Descriptor.AbiSha256,
            },
            service = binding.Service.Name, binding.Method.Name, request = binding.Method.Fields(),
            result = binding.Method.Signature.Result.Schema(),
        }).ToArray();
        return Json.Bytes(new { Package.Id, Package.Name, generation = Json.Hash(Json.Bytes(methods)), methods });
    }

    internal static NativeProject Load(string root)
    {
        GeneratedOutputPathSafety.EnsureRegularDirectory(root, "project");
        var package = Json.Read<Definition>(Path.Combine(root, FileName));
        package.Validate();
        var directory = Path.Combine(root, "src/services");
        GeneratedOutputPathSafety.EnsureRegularDirectory(directory, "service sources");
        var declarations = Directory.EnumerateFiles(directory, "*.sunder.json").Take(33).Order(StringComparer.Ordinal).ToArray();
        if (declarations.Length is < 1 or > 32) throw new InvalidDataException("Expected 1–32 service declarations in src/services.");
        var functions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var services = declarations.Select(path =>
        {
            var declaration = Json.Read<Declaration>(path);
            var service = Service.Create(package, declaration, functions);
            if (Path.GetFileName(path) != service.Name + ".sunder.json")
                throw new InvalidDataException($"Name the declaration '{service.Name}.sunder.json'.");
            return service;
        }).ToArray();
        var allowed = services.SelectMany(s => s.Methods.Select(m => (s, m))).ToDictionary(t => t.s.Permission(t.m));
        var bindings = new List<Binding>();
        if (package.Ui is { } view)
        {
            if (view.RpcMethods.Length is < 1 or > 64) throw new InvalidDataException("A panel needs 1–64 explicit method grants.");
            foreach (var permission in view.RpcMethods.Order(StringComparer.Ordinal))
            {
                if (!allowed.Remove(permission, out var item))
                    throw new InvalidDataException($"Unknown or repeated view grant '{permission}'.");
                bindings.Add(new(item.s, item.m, bindings.Count));
            }
        }
        return new(root, package, services, [.. bindings]);
    }
}

internal static class Json
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 24,
    };
    private static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
    internal static byte[] Bytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);
    internal static string Pretty<T>(T value) => JsonSerializer.Serialize(value, Indented).ReplaceLineEndings("\n") + "\n";
    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static T Read<T>(string file)
    {
        var bytes = SunderRpcDescriptorFileReader.ReadStableBytes(file, 256 * 1024, "project definition");
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = Options.MaxDepth });
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.Null) throw new InvalidDataException($"Omit optional fields instead of using null in '{file}'.");
        return JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException($"Empty '{file}'.");
    }
}

internal static class Identifier
{
    // Keep source generation portable across all three compilers. Wire method
    // names are lowercase. Request members may use lower camel case.
    private static readonly HashSet<string> Reserved = new(
        """
        abstract alignas alignof and asm async auto await become bitand bitor bool box break case catch char class compl concept const consteval
        constexpr constinit continue crate default delete do double dyn else enum explicit export extern false final float fn
        for friend gen goto if impl import in inline int let long loop macro main match mod move mut mutable namespace new noexcept
        not nullptr operator or override priv protected pub public ref register reinterpret requires restrict return self
        short signed sizeof static std struct super sunder switch template this thread throw trait true try type typedef
        typename typeof union unsafe unsigned unsized use using virtual void volatile where while xor yield
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
    private static readonly HashSet<string> FunctionNames = new(
        """
        label submit bindings panel worker dispatch callback same registration show buffer ui
        call reply source input output client request answer fields
        printf puts abort exit malloc free memcpy strlen memcmp memset memmove strcpy strcmp strcat strchr
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    internal static string Require(string name, bool lower = false, bool function = false)
    {
        if (name.Length is < 1 or > 48 || !char.IsAsciiLetterLower(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) || lower && char.IsAsciiLetterUpper(c)) ||
            Reserved.Contains(name) || function && FunctionNames.Contains(name) || name.StartsWith("sunder", StringComparison.Ordinal))
            throw new InvalidDataException($"'{name}' is not a portable native identifier.");
        return name;
    }

    internal static string Snake(string value) =>
        string.Concat(value.Select(c => char.IsAsciiLetterUpper(c) ? "_" + char.ToLowerInvariant(c) : c.ToString()));
}
