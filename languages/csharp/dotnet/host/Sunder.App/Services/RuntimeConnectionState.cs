using Sunder.Host.Client;
using Sunder.Runtime.Client;

namespace Sunder.App.Services;

public sealed class RuntimeConnectionState
{
    private readonly object _syncRoot = new();
    private readonly Func<Uri, RuntimeConnectionInfo?> _loadConnection;
    private HostSession _session;
    private RuntimeConnectionInfo? _connectionInfo;

    public RuntimeConnectionState(Uri runtimeUrl)
        : this(runtimeUrl, HostConnectionInfoStore.LoadPreferredFor)
    {
    }

    internal RuntimeConnectionState(
        Uri runtimeUrl,
        Func<Uri, RuntimeConnectionInfo?> loadConnection)
    {
        _loadConnection = loadConnection ?? throw new ArgumentNullException(nameof(loadConnection));
        _session = new HostSession(RuntimeUrlHelper.Normalize(runtimeUrl));
        _connectionInfo = LoadConnection(_session.RuntimeUrl);
    }

    // Keep selection identity independent of the address. Returning to an address
    // after switching away starts a new session, even if its credentials match.
    internal sealed class HostSession(Uri runtimeUrl)
    {
        public Uri RuntimeUrl { get; } = runtimeUrl;
        public bool CanManageLocalHost => RuntimeUrl.IsLoopback;
    }

    internal sealed class LocalHostOperation(
        RuntimeConnectionState state, HostSession session, RuntimeConnectionInfo connection)
    {
        public void EnsureCurrent()
        {
            if (state.GetConnectionInfo(session) != connection)
                throw new InvalidOperationException("The selected Sunder Host changed during the operation.");
        }

        public RuntimeConnectionInfo GetConnection()
        {
            EnsureCurrent();
            return connection;
        }

        internal HostManagementClient CreateOwnerClient(HttpMessageHandler? handler = null)
            => new(GetConnection, handler ?? RuntimeHttpHandler.CreateLocal());
    }

    internal HostSession CurrentSession
    {
        get
        {
            lock (_syncRoot)
            {
                return _session;
            }
        }
    }

    public Uri RuntimeUrl
    {
        get => CurrentSession.RuntimeUrl;
        set
        {
            var url = RuntimeUrlHelper.Normalize(value);
            lock (_syncRoot)
            {
                var connection = LoadConnection(url);
                Select(url, connection);
            }
        }
    }

    public RuntimeConnectionInfo? ConnectionInfo
    {
        get
        {
            lock (_syncRoot)
            {
                return _connectionInfo;
            }
        }
    }

    public RuntimeConnectionInfo? GetConnectionInfo() => GetConnectionInfo(CurrentSession);

    internal RuntimeConnectionInfo? GetConnectionInfo(HostSession session)
    {
        RuntimeConnectionInfo? current;
        lock (_syncRoot)
        {
            if (_session != session) return null;
            current = _connectionInfo;
        }

        var refreshed = LoadConnection(session.RuntimeUrl);
        lock (_syncRoot)
        {
            // Another discovery or an explicit publication can win the race too.
            if (_session != session) return null;
            if (ReferenceEquals(current, _connectionInfo) && refreshed is not null)
                _connectionInfo = refreshed;
            return _connectionInfo;
        }
    }

    internal void EnsureCurrent(HostSession session)
    {
        if (CurrentSession != session)
            throw new InvalidOperationException("The selected Sunder Host changed during the operation.");
    }

    internal HostSession SelectForStartup(HostSession requested, Uri url)
    {
        lock (_syncRoot)
        {
            EnsureCurrent(requested);
            if (requested.RuntimeUrl != url) Select(url, LoadConnection(url));
            return _session;
        }
    }

    internal void RefreshConnection(HostSession session, RuntimeConnectionInfo? published)
    {
        lock (_syncRoot)
        {
            EnsureCurrent(session);
            _connectionInfo = published?.Matches(session.RuntimeUrl) == true ? published : LoadConnection(session.RuntimeUrl);
        }
    }

    public void SetConnection(RuntimeConnectionInfo connectionInfo)
    {
        ArgumentNullException.ThrowIfNull(connectionInfo);
        lock (_syncRoot)
        {
            Select(RuntimeUrlHelper.Normalize(connectionInfo.RuntimeUrl), connectionInfo);
        }
    }

    // A lifecycle command can span handshake, status, submission and several polls.
    // A different session or a replacement Supervisor must start a fresh operation.
    internal LocalHostOperation? BindLocalOperation(Uri url)
    {
        var session = CurrentSession;
        if (!session.CanManageLocalHost || session.RuntimeUrl != RuntimeUrlHelper.Normalize(url))
            return null;
        var connection = GetConnectionInfo(session);
        if (connection is null || !connection.Matches(url))
            return null;

        return new LocalHostOperation(this, session, connection);
    }

    private void Select(Uri url, RuntimeConnectionInfo? connection)
    {
        if (_session.RuntimeUrl != url) _session = new HostSession(url);
        _connectionInfo = connection;
    }

    private RuntimeConnectionInfo? LoadConnection(Uri runtimeUrl)
    {
        var connection = _loadConnection(runtimeUrl);
        return connection?.Matches(runtimeUrl) == true ? connection : null;
    }
}
