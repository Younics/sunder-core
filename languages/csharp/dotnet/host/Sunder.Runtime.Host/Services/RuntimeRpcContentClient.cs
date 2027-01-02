using Sunder.Sdk.Rpc;
using Sunder.Sdk.Abstractions;

namespace Sunder.Runtime.Host.Services;

internal sealed class RuntimeRpcInvocationAuthority(
    RuntimeContentTransferStore store,
    PackageSessionState sessions,
    RuntimeRpcCatalog catalog,
    RuntimeTransportPolicyOptions policy,
    string callerPackageId,
    string providerPackageId,
    long sessionGeneration,
    RuntimeRpcContentEndpoint providerEndpoint,
    DateTimeOffset deadlineUtc,
    RuntimeRpcContentAuthority contentAuthority,
    bool ownsContentAuthority,
    CancellationToken invocationCancellation,
    RuntimeRpcPackageActivation providerActivation,
    TimeProvider? timeProvider = null,
    AppPolicyActivationAuthority? appAuthority = null,
    CancellationToken grantRevocation = default) : ISunderRpcInvocationAuthority
{
    private readonly CancellationTokenSource _revocation =
        CancellationTokenSource.CreateLinkedTokenSource(invocationCancellation);
    private readonly CancellationTokenRegistration _contentRetirement = ownsContentAuthority
        ? invocationCancellation.UnsafeRegister(
            static state =>
            {
                var (contentStore, authority) =
                    ((RuntimeContentTransferStore, RuntimeRpcContentAuthority))state!;
                contentStore.DiscardRpcContentAuthority(authority);
            },
            (store, contentAuthority))
        : default;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private int _revoked;

    public CancellationToken RevocationToken => _revocation.Token;

    public async ValueTask<SunderRpcContentReference> RegisterContentAsync(
        Stream source,
        SunderRpcContentRegistrationOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        using var operation = appAuthority?.Acquire();
        EnsureActive();
        ValidateActivation();
        ValidateOptions(options);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _revocation.Token,
            cancellationToken);
        var now = _timeProvider.GetUtcNow();
        var expiresAt = Min(
            options.ExpiresAtUtc ?? now + policy.ContentTransferLifetime,
            deadlineUtc,
            now + policy.ContentTransferLifetime);
        try
        {
            return await store.RegisterRpcContentAsync(
                source,
                options.Length,
                options.MediaType,
                options.FileName,
                providerPackageId,
                callerPackageId,
                sessionGeneration,
                providerEndpoint,
                expiresAt,
                options.Repeatability,
                options.MaximumUses,
                linked.Token,
                contentAuthority,
                grantRevocation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_revocation.IsCancellationRequested)
        {
            throw Revoked();
        }
    }

    public async ValueTask<SunderRpcContentReference> RegisterContentFileAsync(
        string filePath,
        SunderRpcContentRegistrationOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        using var operation = appAuthority?.Acquire();
        EnsureActive();
        await using var stream = new FileStream(
            Path.GetFullPath(filePath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await RegisterContentAsync(stream, options, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<Stream> OpenContentAsync(
        SunderRpcContentReference reference,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        cancellationToken.ThrowIfCancellationRequested();
        using var operation = appAuthority?.Acquire();
        EnsureActive();
        ValidateActivation();
        var lease = store.AcquireRpcContent(
            reference,
            callerPackageId,
            providerPackageId,
            sessionGeneration,
            providerEndpoint,
            contentAuthority)
            ?? throw SunderRpcException.Infrastructure(
                SunderRpcErrorKind.NotFound,
                "rpc.content.unavailable",
                "The RPC content reference is stale, exhausted, or unavailable to this invocation.");
        // A scope can upload for one action and pass that reference to a
        // different call on the same endpoint. Both grants must stay live.
        CancellationTokenSource? upload = null;
        IDisposable? lifetime = null;
        try
        {
            lifetime = appAuthority?.Acquire();
            if (lease.GrantRevocation.CanBeCanceled && lease.GrantRevocation != grantRevocation)
                upload = CancellationTokenSource.CreateLinkedTokenSource(_revocation.Token, lease.GrantRevocation);
            Stream stream = new RuntimeRpcContentReadStream(
                lease.Content,
                () =>
                {
                    try { store.ReleaseRpcContent(lease); }
                    catch (Exception error) { appAuthority?.RecordCleanupFailure(error); throw; }
                    finally
                    {
                        upload?.Dispose();
                        lifetime?.Dispose();
                    }
                },
                upload?.Token ?? _revocation.Token,
                () =>
                {
                    EnsureActive();
                    ValidateActivation();
                }, appAuthority is null ? null : appAuthority.Acquire,
                appAuthority is null ? null : appAuthority.RecordCleanupFailure);
            return ValueTask.FromResult(stream);
        }
        catch
        {
            upload?.Dispose();
            store.ReleaseRpcContent(lease);
            lifetime?.Dispose();
            throw;
        }
    }

    public void Revoke()
    {
        if (Interlocked.Exchange(ref _revoked, 1) != 0) return;
        _contentRetirement.Dispose();
        if (ownsContentAuthority)
        {
            store.DiscardRpcContentAuthority(contentAuthority);
        }
        var callbacks = RuntimeCancellation.Signal(_revocation);
        RuntimeCancellation.DisposeAfterCallbacks(_revocation, callbacks);
    }

    private void EnsureActive()
    {
        if (Volatile.Read(ref _revoked) != 0
            || invocationCancellation.IsCancellationRequested
            || _revocation.IsCancellationRequested)
        {
            throw Revoked();
        }
    }

    private void ValidateActivation()
    {
        using var lease = providerActivation.AcquireProviderSessionLease(sessions);
        if (!providerActivation.IsCurrent(lease)
            || sessions.GetLoadedPackage(lease, providerPackageId)?.RuntimeActivationId != providerEndpoint.ActivationId
            || !catalog.TryGetEndpoint(
                providerActivation,
                new SunderRpcEndpointReference(providerEndpoint.EndpointReference),
                out var provider,
                out _)
            || provider?.Snapshot.ActivationId != providerEndpoint.ActivationId
            || !string.Equals(
                provider.Snapshot.Endpoint.Value,
                providerEndpoint.EndpointReference,
                StringComparison.Ordinal))
        {
            throw SunderRpcException.Infrastructure(
                SunderRpcErrorKind.StaleEndpoint,
                "rpc.content.activation-stale",
                "The RPC content authority identifies a stale provider activation.");
        }
    }

    internal static void ValidateOptions(SunderRpcContentRegistrationOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.MediaType)
            || string.IsNullOrWhiteSpace(options.FileName)
            || options.Length is < 0
            || options.MaximumUses < 1
            || options.Repeatability == SunderRpcContentRepeatability.SingleUse
            && options.MaximumUses != 1)
        {
            throw new ArgumentException("The RPC content registration options are invalid.", nameof(options));
        }
    }

    internal static DateTimeOffset Min(params DateTimeOffset[] values)
        => values.Min();

    private static SunderRpcException Revoked()
        => SunderRpcException.Infrastructure(
            SunderRpcErrorKind.Unavailable,
            "rpc.content.authority-revoked",
            "The RPC invocation content authority has ended.");
}

internal sealed class RuntimeRpcContentReadStream : Stream
{
    private readonly Stream _inner;
    private readonly CancellationToken _revocationToken;
    private readonly Action? _validate;
    private readonly Func<IDisposable>? _acquireOperation;
    private readonly Action<Exception>? _cleanupFailed;
    private CancellationTokenRegistration _revocationRegistration;
    private Action? _release;
    private int _disposed;

    public RuntimeRpcContentReadStream(
        Stream inner,
        Action release,
        CancellationToken revocationToken = default,
        Action? validate = null,
        Func<IDisposable>? acquireOperation = null,
        Action<Exception>? cleanupFailed = null)
    {
        _inner = inner;
        _release = release;
        _revocationToken = revocationToken;
        _validate = validate;
        _acquireOperation = acquireOperation;
        _cleanupFailed = cleanupFailed;
        if (revocationToken.CanBeCanceled)
        {
            _revocationRegistration = revocationToken.UnsafeRegister(
                static state => ((RuntimeRpcContentReadStream)state!).Dispose(),
                this);
        }
    }

    internal CancellationToken RevocationToken => _revocationToken;
    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
    {
        using var operation = _acquireOperation?.Invoke();
        _revocationToken.ThrowIfCancellationRequested();
        _validate?.Invoke();
        var countRead = _inner.Read(buffer, offset, count);
        _revocationToken.ThrowIfCancellationRequested();
        return countRead;
    }

    public override int Read(Span<byte> buffer)
    {
        using var operation = _acquireOperation?.Invoke();
        _revocationToken.ThrowIfCancellationRequested();
        _validate?.Invoke();
        var countRead = _inner.Read(buffer);
        _revocationToken.ThrowIfCancellationRequested();
        return countRead;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        using var operation = _acquireOperation?.Invoke();
        _revocationToken.ThrowIfCancellationRequested();
        _validate?.Invoke();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _revocationToken,
            cancellationToken);
        var countRead = await _inner.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        return countRead;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        using var operation = _acquireOperation?.Invoke();
        _revocationToken.ThrowIfCancellationRequested();
        _validate?.Invoke();
        return _inner.Seek(offset, origin);
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeCore();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _revocationRegistration.Unregister();
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { _cleanupFailed?.Invoke(error); throw; }
            finally
            {
                Interlocked.Exchange(ref _release, null)?.Invoke();
            }
        }
        GC.SuppressFinalize(this);
    }

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _revocationRegistration.Unregister();
        try
        {
            _inner.Dispose();
        }
        catch (Exception error) { _cleanupFailed?.Invoke(error); throw; }
        finally
        {
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }
    }
}
