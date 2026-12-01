namespace Sunder.Runtime.Client;

internal sealed record RuntimeResetPolicyOptions
{
    public TimeSpan LeaseRetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);
}
