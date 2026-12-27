namespace Sunder.Runtime.Contracts;

// A remembered selection never authorizes package activation. Clients must match
// both IDs against the authenticated package snapshot before opening a view.
public sealed record RuntimeShellView(string PackageId, string ViewId);

public sealed record RuntimeShellNavigation(
    RuntimeShellView? LeftTop = null,
    RuntimeShellView? Middle = null,
    RuntimeShellView? RightTop = null,
    RuntimeShellView? LeftBottom = null,
    RuntimeShellView? RightBottom = null,
    RuntimeShellView? ClosedMiddle = null,
    string? PrimaryViewId = null);

public sealed record RuntimeShellNavigationSnapshot(
    Guid RuntimeInstanceId,
    long SequenceId,
    long Revision,
    Guid? LastMutationId,
    RuntimeShellNavigation Navigation);

public sealed record RuntimeShellNavigationUpdate(
    Guid RuntimeInstanceId,
    long ExpectedRevision,
    Guid MutationId,
    RuntimeShellNavigation Navigation);

// On an exact retry the accepted revision may predate the current snapshot.
public sealed record RuntimeShellNavigationCommit(
    Guid MutationId,
    long AcceptedRevision,
    RuntimeShellNavigationSnapshot Current);
