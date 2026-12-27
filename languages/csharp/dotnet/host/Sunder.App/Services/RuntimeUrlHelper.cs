namespace Sunder.App.Services;

public static class RuntimeUrlHelper
{
    internal static bool ContainsInvitation(string? value)
        => value?.Contains("#pair-v1.", StringComparison.OrdinalIgnoreCase) == true;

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
