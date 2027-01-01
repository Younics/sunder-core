using System.Security.Cryptography;
using Sunder.Companions;
using Sunder.Package.Hosting;
using Sunder.Registry.Contracts;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;
using static Sunder.Runtime.Host.Services.ExecutionRuntimeManagementSupport;
using Item = Sunder.Runtime.Contracts.RuntimeCompanionManagementItem;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.Runtime.Host.Services;

// Set by the Host launcher. Do not consult package provenance, invitation
// links, forwarded headers or the currently connected companion for this URL.
internal sealed class CompanionMarketplaceOrigin(string? configured)
{
    internal Uri Address => RegistryOrigin.Normalize(configured ?? throw new InvalidDataException("No Marketplace configured."));

    internal bool Matches(string? value)
    {
        if (configured is null || value is null) return false;
        try { return Address.AbsoluteUri == value; }
        catch (ArgumentException) { return false; }
    }
}

internal sealed class CompanionMarketplace(CompanionMarketplaceOrigin origin, IHttpClientFactory clients,
    RegistryHttpClient reader, InstalledPackageStore installed)
{
    internal async Task<Result> ReadAsync(Request request, CancellationToken token)
    {
        if (request.Operation is "installed-icon" or "package-icon")
            return new(request, "icon", "Package icon", "", [], Icon: await IconAsync(request, token));
        var skip = request.Page * PageSize;
        if (request.Operation is "installed" or "details")
        {
            var packages = await installed.ListAsync(token);
            if (request.Operation == "details") return Details(request, packages);
            var matches = packages.Where(p => string.IsNullOrEmpty(request.Query)
                || p.PackageId.Contains(request.Query, StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains(request.Query, StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.PackageId, StringComparer.Ordinal);
            return Page(request, "Installed", "", matches.Skip(skip).Take(PageSize + 1)
                .Select(p => new Item(p.IsEnabled ? "enabled" : "disabled", p.PackageId, Name(p.Name, p.PackageId),
                    $"{p.Version} · {(p.IsEnabled ? "Enabled" : "Disabled")} · {Source(p)}", p.Version)));
        }

        if (request.Operation == "package")
        {
            var package = await PackageAsync(request.Id!, token);
            var current = await installed.GetAsync(package.PackageId, token);
            var pinned = current?.Provenance.VersionPolicy == InstalledPackageVersionPolicy.ExplicitVersion;
            var versions = package.Versions.OrderByDescending(v => v.Version == package.DeviceCompatibility?.RecommendedVersion)
                .Skip(skip).Take(PageSize + 1);
            return Page(request, Name(package.Name, package.PackageId), $"{package.PackageId} · {Rid}\n{Text(package.Summary)}",
                versions.Select(v =>
                {
                    var compatible = CanInstall(package, v);
                    var latest = !pinned && package.DeviceCompatibility?.LatestTagVersion == v.Version;
                    var recommendation = package.DeviceCompatibility?.RecommendedVersion == v.Version ? " · Recommended" : "";
                    var action = current?.Version == v.Version ? "Reinstall" : "Install";
                    var detail = compatible ? latest ? $"{action} and follow latest" : $"{action} and pin this version"
                        : v.IsYanked ? "Withdrawn" : Text(v.DeviceCompatibility?.Reason ?? "Compatibility unavailable");
                    if (!string.IsNullOrEmpty(v.DeprecatedMessage)) detail += " · Deprecated: " + v.DeprecatedMessage;
                    return new Item(!compatible ? "incompatible" : latest ? "track" : "install", package.PackageId,
                        Name(v.Version + recommendation, v.Version), Text(detail), v.Version);
                }));
        }
        if (request.Operation == "stack")
        {
            var stack = await StackAsync(request.Id!, token);
            return Page(request, Name(stack.Name, stack.StackId),
                $"{Text(stack.Summary)}\n{stack.Fragments.Count} fragments · {stack.RequiredInputs.Count} inputs",
                stack.Packages.Skip(skip).Take(PageSize + 1).Select(p => new Item("requirement", p.PackageId,
                    Name(p.Name, p.PackageId), Text($"{(p.Required ? "Required" : "Optional")} · {p.InstallTag} {p.MinimumVersion}"))));
        }

        var sort = request.Sort switch
        {
            "updated" => RegistrySearchSort.Updated, "stars" => RegistrySearchSort.Stars, _ => RegistrySearchSort.Downloads,
        };
        var path = RegistryBrowse.Search(request.Query, skip, PageSize + 1, sort, request.Operation == "stacks" ? null : Rid);
        if (request.Operation == "stacks")
        {
            var stacks = await GetAsync<RegistryStackSummary[]>(path, token);
            return Page(request, "Stack Marketplace", "", stacks.Select(s =>
                new Item("stack", s.StackId, Name(s.Name, s.StackId), Text($"{s.PackageCount} packages · {s.Summary}"))));
        }
        var results = await GetAsync<RegistryPackageSummary[]>(path, token);
        return Page(request, "Marketplace", $"For this Host · {Rid}", results.Select(p =>
            new Item("package", p.PackageId, Name(p.Name, p.PackageId), Text(p.Summary),
                p.DeviceCompatibility?.RecommendedVersion ?? p.LatestVersion)));
    }

    private async Task<RuntimeCompanionIcon?> IconAsync(Request request, CancellationToken token)
    {
        const int maximum = RuntimeCompanionMenuPage.MaxIconBytes;
        var offset = request.Page * RuntimeBrowserChunk.MaxBytes;
        if (request.Operation == "installed-icon")
        {
            using var read = await installed.OpenReadAsync(token);
            var package = (await read.ListAsync(token)).SingleOrDefault(p => p.PackageId == request.Id
                && p.Version == request.Version);
            if (package?.Icon is not { Length: > 0 } icon) return null;
            var file = package.ContentInventory.Single(f => f.Path == "payload/shared/" + icon);
            var chunk = await CompanionPackageCatalog.ReadIconAsync(package.InstallPath, icon, file.Size, file.Sha256, offset, token);
            return new(file.Sha256, (int)file.Size, chunk);
        }

        // Derive this path from the fixed Registry API route. Never follow
        // a media URL supplied by search metadata or by a companion.
        var route = RegistryApiRoutes.PackageVersionIcon(request.Id!, request.Version!);
        var uri = new Uri(origin.Address, RegistryApiRoutes.ToHttpClientRelativePath(route) + "?thumbnail=true");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = clients.CreateClient("companion-marketplace");
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.RequestMessage?.RequestUri != uri) throw new InvalidDataException();
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var bytes = await RegistryHttpClient.ReadBoundedAsync(response.Content, maximum, timeout.Token);
        if (offset >= bytes.Length) throw new InvalidDataException();
        return new(Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length,
            bytes.AsMemory(offset, Math.Min(RuntimeBrowserChunk.MaxBytes, bytes.Length - offset)));
    }

    internal async Task<RegistryPackageDetails> PackageAsync(string id, CancellationToken token)
    {
        var package = await GetAsync<RegistryPackageDetails>(RegistryBrowse.Package(id, Rid), token);
        return package.PackageId == id ? package : throw new InvalidDataException();
    }

    internal async Task<RegistryStackDetails> StackAsync(string id, CancellationToken token)
    {
        var stack = await GetAsync<RegistryStackDetails>(RegistryApiRoutes.ToHttpClientRelativePath(RegistryApiRoutes.Stack(id)), token);
        return stack.StackId == id ? stack : throw new InvalidDataException();
    }

    internal async Task<ContentUploadDescriptor> DownloadStackAsync(RegistryStackRevisionIdentity identity, long bytes,
        RuntimeContentTransferStore transfers, long generation, CancellationToken token)
    {
        var route = RegistryApiRoutes.StackRevisionDownload(identity.StackId, identity.Revision);
        var url = new Uri(origin.Address, RegistryApiRoutes.ToHttpClientRelativePath(route));
        using var client = clients.CreateClient("companion-marketplace");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.RequestMessage?.RequestUri != url || response.StatusCode != System.Net.HttpStatusCode.OK
            || response.Content.Headers.ContentLength is { } length && length != bytes) throw new InvalidDataException();
        await using var source = await response.Content.ReadAsStreamAsync(token);
        var upload = await transfers.CreateUploadAsync(RuntimeUploadKind.Stack, source, bytes, identity.ArtifactSha256,
            null, "application/vnd.sunder.stack", generation, token);
        if (upload.Length == bytes) return upload;
        transfers.DiscardUpload(upload.UploadId);
        throw new InvalidDataException();
    }

    internal static bool CanInstall(RegistryPackageDetails package, RegistryPackageVersionSummary version)
        => package.DeviceCompatibility is not null && !version.IsYanked && version.DeviceCompatibility?.IsCompatible == true;

    private async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class
    {
        var url = new Uri(origin.Address, path);
        using var client = clients.CreateClient("companion-marketplace");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri != url) throw new InvalidDataException();
        return await reader.ReadJsonAsync<T>(response, token) ?? throw new InvalidDataException();
    }

    private Result Details(Request request, IReadOnlyList<InstalledPackageRecord> packages)
    {
        var p = packages.SingleOrDefault(p => p.PackageId == request.Id) ?? throw new InvalidDataException();
        var info = new List<string> { $"{p.PackageId} · {p.Version}", Source(p), Text(p.Summary) };
        info.AddRange(p.ExecutionRuntimeBindings.Select(b => $"{b.Runtime.RuntimeId} {b.Runtime.VendorVersion} · {b.Rid}"));
        info.AddRange(p.CapabilityGrants.Select(g => $"Allowed: {g.Capability}"));
        info.AddRange(p.DependsOn.Select(d => $"Requires {d.PackageId} {d.VersionRange}"));
        var rows = new List<Item>
        {
            new(p.IsEnabled ? "disable" : "enable", p.PackageId, p.IsEnabled ? "Disable" : "Enable", "", p.Version),
        };
        if (p.Provenance.VersionPolicy == InstalledPackageVersionPolicy.FollowTag)
            rows.Add(new("update", p.PackageId, "Check for updates", "Use the recorded Registry and update policy.", p.Version));
        if (p.Provenance.SourceKind == InstalledPackageSourceKind.Registry && origin.Matches(p.Provenance.RegistryOrigin))
            rows.Add(new("versions", p.PackageId, "Versions", "Review releases for this Host.", p.Version));
        if (p.Provenance.SourceKind is InstalledPackageSourceKind.LocalArchive or InstalledPackageSourceKind.Unknown)
            rows.Add(new("adopt", p.PackageId, "Adopt source & update", "Follow latest on this Host’s Marketplace.", p.Version));
        rows.Add(new("uninstall", p.PackageId, "Uninstall", "Review affected packages. Package data will be kept.", p.Version));
        return Page(request, Name(p.Name, p.PackageId), string.Join('\n', info), rows);
    }

    private static string Source(InstalledPackageRecord p) => p.Provenance.VersionPolicy switch
    {
        InstalledPackageVersionPolicy.FollowTag => "Follows " + Text(p.Provenance.RequestedTag, 64),
        InstalledPackageVersionPolicy.ExplicitVersion => "Pinned version",
        InstalledPackageVersionPolicy.TransitiveDependency => "Dependency",
        _ => p.Provenance.SourceKind == InstalledPackageSourceKind.LocalArchive ? "Local archive" : "Unmanaged",
    };

    internal static Result Page(Request request, string title, string description, IEnumerable<Item> items)
    {
        var rows = items.Take(PageSize + 1).ToArray();
        return new(request, "page", title, description, rows.Take(PageSize).ToArray(), rows.Length > PageSize);
    }

    internal static string Name(string? value, string id)
        => !string.IsNullOrWhiteSpace(value) && CompanionPackageRules.ValidLabel(value) ? value : Text(id, 128);

    internal static string Text(string? value, int limit = 384)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var text = new string(value.Take(limit).Select(c => char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f'
            or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069' ? ' ' : c).ToArray());
        return char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
    }
}
