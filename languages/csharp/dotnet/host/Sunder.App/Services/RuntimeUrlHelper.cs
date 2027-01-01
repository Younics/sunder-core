namespace Sunder.App.Services;

public static class RuntimeUrlHelper
{
    internal static bool ContainsInvitation(string? value)
        => value is not null && (value.Contains("#pair-v1.", StringComparison.OrdinalIgnoreCase)
            || value.Contains("#pair-v2.", StringComparison.OrdinalIgnoreCase)
            || value.Contains("#local-v1.", StringComparison.OrdinalIgnoreCase)
            || value.Contains("#desktop-v1.", StringComparison.OrdinalIgnoreCase)
            || value.Contains("#hub-v1.", StringComparison.OrdinalIgnoreCase));

    public static bool TryParse(string? value, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) || ContainsInvitation(value))
        {
            return false;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsedUri)
            || (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        uri = Normalize(parsedUri);
        return true;
    }

    public static Uri Normalize(Uri uri)
    {
        if (uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal))
        {
            return uri;
        }

        return new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
    }
}
