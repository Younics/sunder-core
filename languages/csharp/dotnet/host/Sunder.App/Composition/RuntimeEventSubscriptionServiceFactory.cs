using Sunder.App.Services;

namespace Sunder.App.Composition;

public sealed class RuntimeEventSubscriptionServiceFactory(
    IRuntimeApiClientFactory runtimeApiClientFactory,
    DeveloperLogService developerLog,
    RuntimePackageRecoveryNotificationService? recoveryNotifications = null)
{
    internal AppProcessPolicySupervisor? ProcessPolicy { get; init; }
    public RuntimeEventSubscriptionService Create()
        => new(runtimeApiClientFactory, developerLog, recoveryNotifications) { ProcessPolicy = ProcessPolicy };
}
