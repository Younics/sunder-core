using System.Threading.Channels;
using Sunder.App.Features.Shell.State;
using Sunder.Runtime.Client;
using Sunder.Runtime.Contracts;

namespace Sunder.App.Services;

// A session belongs to one authenticated catalog. UI state is confined to the
// dispatcher. Only the wake-up channel is shared with the Runtime event reader.
internal sealed class ShellNavigationSession(
    RuntimeConnectionState connections,
    RuntimeConnectionState.HostSession host,
    Guid runtimeId,
    IRuntimeApiClientFactory clients,
    IUiDispatcher dispatcher,
    bool shareSelection = true) : IDisposable
{
    private readonly OwnedTaskObserver _tasks = new(nameof(ShellNavigationSession));
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { SingleReader = true });
    private RuntimeShellNavigationSnapshot? _known;
    private RuntimeConnectionInfo? _verifiedConnection;
    private RuntimeShellNavigation? _desired;
    private RuntimeShellNavigation _local = new();
    private bool _writeRequested;
    private bool _reconcile;
    private volatile bool _retired;
    private int _refresh;

    public bool IsCurrent => !_retired && connections.CurrentSession == host && !_tasks.Token.IsCancellationRequested;
    public bool Matches(Guid instance) => IsCurrent && runtimeId == instance;
    public RuntimeShellNavigation? Selection => !shareSelection || !IsCurrent ? null
        : !_reconcile ? _desired
        : _known is { Revision: > 0 } ? _known.Navigation : null;

    private RuntimeConnectionInfo ExpectedConnection() => IsCurrent && connections.GetConnectionInfo(host) is { } current
        ? current : throw new InvalidOperationException("The shell no longer has its authenticated Host connection.");

    private RuntimeConnectionInfo RequireConnection(RuntimeConnectionInfo connection)
        => ExpectedConnection() == connection ? connection
            : throw new InvalidOperationException("The shell's Host connection was replaced.");

    // Startup reads the selection before any saved package view is attached.
    // An older Host does not support this optional part of the protocol.
    public async Task ReadInitialAsync(CancellationToken token)
    {
        try
        {
            using var client = clients.CreateClient<IRuntimeShellNavigationClient>();
            var connection = ExpectedConnection();
            var initial = await client.ReadAsync(() => RequireConnection(connection), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireConnection(connection);
            if (!Matches(initial.RuntimeInstanceId)) _retired = true;
            else
            {
                _verifiedConnection = connection;
                _known = initial;
                _desired = initial.Revision == 0 ? null : initial.Navigation;
            }
        }
        catch (RuntimeProtocolException) { }
        catch (Exception error) when (!token.IsCancellationRequested && AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            AppSessionLog.WriteInfo("Shell selection will be refreshed on connection.");
        }
        token.ThrowIfCancellationRequested();
        if (!IsCurrent)
            throw new InvalidOperationException("The Host or Runtime changed while loading the shell selection.");
    }

    public void Start(Func<RuntimeShellNavigation> capture, Action<RuntimeShellNavigation> apply)
    {
        _local = capture();
        _tasks.Run(token => RunAsync(capture, apply, token), "synchronizing shell selection");
        Invalidate();
    }

    public void Invalidate()
    {
        Interlocked.Exchange(ref _refresh, 1);
        _wake.Writer.TryWrite(true);
    }

    public void CatalogChanged(RuntimeShellNavigation local)
    {
        _local = local;
        Invalidate();
    }

    public void LocalSelectionChanged(RuntimeShellNavigation local, string? focus = null)
    {
        if (!shareSelection || !IsCurrent || local == _local && focus is null) return;
        var before = _local;
        _local = local;
        if (_known is null || _reconcile) return;
        var edited = ShellNavigationProjection.Edit(_desired ?? before, before, local, focus);
        if (edited == _desired) return;
        _desired = edited;
        _writeRequested = true;
        _wake.Writer.TryWrite(true);
    }

    private (RuntimeShellNavigationUpdate? Update, RuntimeConnectionInfo? Connection) TakeUpdate()
    {
        if (!IsCurrent || !_writeRequested || _reconcile || _known is null || _desired is null) return default;
        _writeRequested = false;
        return _desired == _known.Navigation && _known.Revision != 0 ? default
            : (new(runtimeId, _known.Revision, Guid.NewGuid(), _desired), _verifiedConnection);
    }

    private async Task RunAsync(Func<RuntimeShellNavigation> capture, Action<RuntimeShellNavigation> apply, CancellationToken token)
    {
        var failures = 0;
        await foreach (var _ in _wake.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (!IsCurrent) return;
            var refresh = Interlocked.Exchange(ref _refresh, 0) != 0;
            var (update, verified) = await dispatcher.InvokeAsync(TakeUpdate, token).ConfigureAwait(false);
            if (!refresh && update is null) continue;
            try
            {
                using var client = clients.CreateClient<IRuntimeShellNavigationClient>();
                var connection = verified ?? ExpectedConnection();
                RuntimeConnectionInfo CheckConnection() => RequireConnection(connection);
                RuntimeShellNavigationSnapshot current;
                if (update is null)
                {
                    current = await client.ReadAsync(CheckConnection, token).ConfigureAwait(false);
                }
                else
                {
                    CheckConnection();
                    var receipt = await client.UpdateAsync(update, CheckConnection, token).ConfigureAwait(false);
                    current = receipt.Current;
                    if (receipt.MutationId != update.MutationId || receipt.AcceptedRevision != update.ExpectedRevision + 1
                        || current.Revision < receipt.AcceptedRevision
                        || current.Revision == receipt.AcceptedRevision &&
                            (current.LastMutationId != update.MutationId || current.Navigation != update.Navigation))
                        throw new InvalidDataException("The Host returned an inconsistent navigation receipt.");
                }
                if (!IsCurrent) return;
                CheckConnection();
                await dispatcher.InvokeAsync(() =>
                {
                    if (!IsCurrent) return;
                    if (connections.ConnectionInfo != connection)
                        throw new InvalidOperationException("The shell's Host connection was replaced.");
                    if (current.RuntimeInstanceId != runtimeId)
                    {
                        _retired = true;
                        return;
                    }
                    if (current.Revision < _known?.Revision)
                        throw new InvalidDataException("The Host returned an older navigation revision.");
                    _verifiedConnection = connection;
                    // A newer click may already be waiting behind our own write.
                    // Advance its base only when the Host confirms our exact edit.
                    if (update is not null && current.Revision == update.ExpectedRevision + 1)
                    {
                        _known = current;
                        return;
                    }
                    if (!_reconcile && _known?.Revision == current.Revision) return;
                    var selection = current.Revision == 0 ? null : current.Navigation;
                    // The native management window still checks the connection
                    // and Runtime instance, but never mirrors browser views.
                    if (shareSelection && selection is not null) apply(selection);
                    _known = current;
                    _desired = selection;
                    _writeRequested = false;
                    _reconcile = false;
                    _local = capture();
                }, token).ConfigureAwait(false);
                failures = 0;
            }
            catch (RuntimeProtocolException)
            {
                // Stay local until a reconnect negotiates the feature.
                await dispatcher.InvokeAsync(() =>
                {
                    _known = null;
                    _verifiedConnection = null;
                    _writeRequested = false;
                    _desired = null;
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested && AppPackageUiFaultPolicy.IsRecoverable(error))
            {
                if (!IsCurrent) return;
                if (update is not null)
                {
                    // A conflict and a lost response both require a fresh read.
                    // Do not replay a mutation, even if the read also fails.
                    await dispatcher.InvokeAsync(() =>
                    {
                        _reconcile = true;
                        _writeRequested = false;
                    }, token).ConfigureAwait(false);
                }
                else
                {
                    if (failures == 0) AppSessionLog.WriteInfo("Waiting to refresh the Host's shell selection.");
                    await Task.Delay(RuntimeReconnectBackoff.GetDelay(failures++), token).ConfigureAwait(false);
                }
                Invalidate();
            }
        }
    }

    public void Dispose()
    {
        _tasks.Dispose();
        _wake.Writer.TryComplete();
    }
}
