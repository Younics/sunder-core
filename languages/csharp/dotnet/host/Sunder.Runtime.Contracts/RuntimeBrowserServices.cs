namespace Sunder.Runtime.Contracts;

// The Supervisor adds ConnectionId on authenticated IPC. It is never accepted
// from the wire or exposed to the presentation. Each surface gets a fresh ID.
public sealed record RuntimeBrowserServiceRequest(Guid ConnectionId, RuntimeBrowserServiceFrame Frame);

public sealed record RuntimeBrowserServiceFrame(
    Guid SurfaceId, string Kind, int Call, ReadOnlyMemory<byte> Data,
    RuntimeBrowserPageRequest? Presentation = null, string? ViewId = null)
{
    public const int MaxFragmentBytes = 20 * 1024;
    public const int MaxMessageBytes = 1024 * 1024;
}
