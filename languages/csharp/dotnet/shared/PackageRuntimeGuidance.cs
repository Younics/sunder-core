using Sunder.Package.Format;
using Sunder.Runtime.Contracts;

namespace Sunder.Presentation;

internal static class PackageRuntimeGuidance
{
    // A vendor-supported runtime can outlive Sunder's support for its Worker target.
    public static bool IsRetiredDotNetWorker(PackageTargetExecutionRuntimeBinding binding)
        => binding.Role == SunderPackageFormat.RuntimeHostRole
            && binding.Requirement.RuntimeId == SunderPackageFormat.DotNetExecutionRuntimeId
            && binding.Requirement.ModuleAbi == SunderPackageFormat.DotNetWorkerModuleAbi
            && Version.TryParse(binding.Runtime.VendorVersion, out var version)
            && version.Major < SunderToolchainPolicy.DotNetRuntimeMajor
            && DotNetWorkerProfile.TryGetRuntimeRange($"net{version.Major}.0", out var range)
            && binding.Requirement.VersionRange == range;

    public static string RetiredWorkerAction
        => $"The runtime is healthy. Update this package to a release built for .NET {SunderToolchainPolicy.DotNetRuntimeMajor}.";
}
