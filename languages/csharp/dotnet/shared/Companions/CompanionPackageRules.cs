using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Contracts.RuntimeCompanionPackagePage;

namespace Sunder.Companions;

internal static class CompanionPackageRules
{
    // Private Supervisor -> Runtime IPC only. Never accepted on a companion frame.
    internal const string DesktopHeader = "X-Sunder-Desktop-Workspace";

    internal static bool Token(string? value, int max)
        => value is { Length: > 0 } && value.Length <= max
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    internal static bool ValidLabel(string? value)
        => value is { Length: <= MaxNameLength } && !value.Any(c => char.IsControl(c)
            || c is '\u061c' or '\u200e' or '\u200f' or >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069');

    // A removal can shrink the last page between requests. No other page
    // substitution, partial range or repeated package is a valid response.
    internal static bool ValidPage(RuntimeCompanionPackagePage value, int requested)
    {
        if (value.RuntimeInstanceId == Guid.Empty || value.SessionGeneration < 0 || value.SequenceId < 0
            || !Enum.IsDefined(value.BootstrapState) || value.TotalPackages < 0 || requested < 0
            || value.Page != Math.Min(requested, Math.Max(0, value.TotalPackages - 1) / PageSize)
            || value.Packages.Count != Math.Min(PageSize, value.TotalPackages - value.Page * PageSize)) return false;
        string? previous = null;
        foreach (var row in value.Packages)
        {
            if (!ValidPackage(row) || string.CompareOrdinal(previous, row.PackageId) >= 0) return false;
            previous = row.PackageId;
        }
        return true;
    }

    internal static bool ValidPackage(RuntimeCompanionPackage row)
        => Token(row.PackageId, MaxIdLength) && ValidLabel(row.DisplayName) && Token(row.Version, MaxVersionLength)
           && (!row.HasBrowserPresentation || row.HasApp) && CompanionBrowserRules.Hash(row.SourceContentIdentity)
           && Enum.IsDefined(row.Readiness) && row.Readiness != PackageReadinessState.Disabled;
}
