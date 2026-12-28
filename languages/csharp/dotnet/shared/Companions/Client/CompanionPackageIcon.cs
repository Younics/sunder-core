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

    internal async Task LoadAsync(IRemoteSession session, Guid instance, CancellationToken token)
    {
        if (version is null) return;
        byte[]? bytes = null;
        string? hash = null;
        for (var page = 0; ; page++)
        {
            var request = new RuntimeCompanionManagementRequest(instance, marketplace ? "package-icon" : "installed-icon",
                id, version, Page: page);
            var result = await session.ManageAsync(request, token);
            token.ThrowIfCancellationRequested();
            if (!CompanionManagementRules.Matches(request, result)) throw new InvalidDataException();
            if (result.Icon is not { } icon) return;
            bytes ??= new byte[icon.Size];
            if (icon.Size != bytes.Length || (hash ??= icon.Sha256) != icon.Sha256) throw new InvalidDataException();
            var offset = page * RuntimeBrowserChunk.MaxBytes;
            icon.Bytes.Span.CopyTo(bytes.AsSpan(offset));
            if (offset + icon.Bytes.Length == bytes.Length) break;
        }
        Image = Decode(bytes, hash);
    }

    internal static IImage? Decode(byte[] data, string? hash)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != hash
            || !RemoteImageDecoder.TryReadRasterMetadata(data, out var metadata)
            || metadata.Width > 8192 || metadata.Height > 8192) throw new InvalidDataException();
        return RemoteImageDecoder.Decode(data, metadata, new(112, 112));
    }
}
