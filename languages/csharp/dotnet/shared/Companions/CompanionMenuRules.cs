using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Contracts.RuntimeCompanionMenuPage;

namespace Sunder.Companions;

internal static class CompanionMenuRules
{
    internal const int MaxItems = 4096;

    internal static bool Valid(RuntimeCompanionMenuRequest? request)
        => request is { RuntimeInstanceId: var id, SessionGeneration: >= 0, Page: >= 0 and < int.MaxValue / PageSize }
           && id != Guid.Empty && (request.IconSha256 is null ? request.Offset == 0
               : !request.IncludeSettingsGroups && CompanionBrowserRules.Hash(request.IconSha256)
                 && request.Offset is >= 0 and < MaxIconBytes);

    internal static bool IsSettings(RuntimeCompanionMenuItem item)
        => item.View is { ShowInHotbar: false } view && view.ViewId == item.Package.PackageId + ".settings";

    internal static bool Matches(RuntimeCompanionMenuRequest request, RuntimeCompanionMenuPage page)
    {
        if (page.Request != request || page.TotalItems < 0) return false;
        if (request.IconSha256 is not null)
            return page.Items.Count == 0 && page.Icon.Length is > 0 and <= RuntimeBrowserChunk.MaxBytes
                && page.Icon.Length <= MaxIconBytes - request.Offset;
        var start = request.Page * PageSize;
        if (!page.Icon.IsEmpty || start >= Math.Max(1, page.TotalItems)
            || page.Items.Count != Math.Min(page.TotalItems - start, PageSize)) return false;
        foreach (var item in page.Items)
        {
            if (!CompanionPackageRules.ValidPackage(item.Package)
                || item.View is null && !item.StackContributor
                || item.View is { } view && (!item.Package.HasBrowserPresentation
                    || item.Package.Readiness != PackageReadinessState.Ready
                    || !CompanionBrowserRules.ValidView(item.Package.PackageId, view))
                || item.SettingsParentId is { } parent && (!request.IncludeSettingsGroups || !IsSettings(item)
                    || !CompanionPackageRules.Token(parent, RuntimeCompanionPackagePage.MaxIdLength)
                    || parent.Equals(item.Package.PackageId, StringComparison.OrdinalIgnoreCase))
                || (item.IconSha256 is null ? item.IconBytes != 0
                    : item.View?.ShowInHotbar != true || !CompanionBrowserRules.Hash(item.IconSha256)
                      || item.IconBytes is <= 0 or > MaxIconBytes)) return false;
        }
        return true;
    }
}
