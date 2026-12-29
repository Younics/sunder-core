using System.Security.Cryptography;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;

namespace Sunder.App.ViewModels;

internal sealed partial class CompanionPackageIcon(string name, string id, string? version, bool marketplace = false)
    : ObservableObject
{
    public string Glyph => name.EnumerateRunes().First().ToString().ToUpperInvariant();
    [ObservableProperty] private IImage? _image;

    internal void Clear()
    {
        var previous = Image;
        Image = null;
        (previous as IDisposable)?.Dispose();
    }

    internal sealed record Artwork(string Digest, byte[] Bytes);

    internal async Task<Artwork?> LoadAsync(IRemoteSession session, Guid instance, CancellationToken token,
        Artwork? previous = null)
    {
        if (version is null) return null;
        byte[]? bytes = null;
        string? hash = null;
        for (var page = 0; ; page++)
        {
            var request = new RuntimeCompanionManagementRequest(instance, marketplace ? "package-icon" : "installed-icon",
                id, version, Page: page);
            var result = await session.ManageAsync(request, token);
            token.ThrowIfCancellationRequested();
            if (!CompanionManagementRules.Matches(request, result)) throw new InvalidDataException();
            if (result.Icon is not { } icon) return null;
            // Related packages often use the same artwork. Require the Host's
            // first chunk for each package and verify the full image on reuse.
            if (page == 0 && previous is not null && previous.Digest == icon.Sha256)
            {
                if (previous.Bytes.Length != icon.Size || !previous.Bytes.AsSpan().StartsWith(icon.Bytes.Span))
                    throw new InvalidDataException();
                Image = Decode(previous.Bytes, previous.Digest);
                return previous;
            }
            bytes ??= new byte[icon.Size];
            if (icon.Size != bytes.Length || (hash ??= icon.Sha256) != icon.Sha256) throw new InvalidDataException();
            var offset = page * RuntimeBrowserChunk.MaxBytes;
            icon.Bytes.Span.CopyTo(bytes.AsSpan(offset));
            if (offset + icon.Bytes.Length == bytes.Length) break;
        }
        Image = Decode(bytes, hash);
        return new(hash, bytes);
    }

    internal static IImage? Decode(byte[] data, string? hash)
        => TryDecodeCached(data, hash, out var image) ? image : throw new InvalidDataException();

    // Only a digest mismatch warrants fetching another copy. Unsupported
    // artwork with the declared digest must keep the glyph fallback.
    internal static bool TryDecodeCached(byte[] data, string? hash, out IImage? image)
    {
        image = null;
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != hash) return false;
        if (!RemoteImageDecoder.TryReadRasterMetadata(data, out var metadata)
            || metadata.Width > 8192 || metadata.Height > 8192) throw new InvalidDataException();
        image = RemoteImageDecoder.Decode(data, metadata, new(112, 112));
        return true;
    }
}
