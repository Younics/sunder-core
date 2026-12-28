using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Sunder.App.Services;

internal sealed class AppSingleInstanceCoordinator : IDisposable
{
    private static readonly TimeSpan DefaultForwardTimeout = TimeSpan.FromSeconds(5);
    private static readonly PipeOptions LaunchPipeOptions = OperatingSystem.IsWindows()
        ? PipeOptions.Asynchronous
        : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    internal const int MaxLaunchPayloadCharacters = 64 * 1024;
    private readonly object _gate = new();
    private readonly Queue<AppLaunchRequest> _pendingLaunchRequests = [];
    private readonly HashSet<Task> _dispatchTasks = [];
    private readonly Mutex? _instanceMarker;
    private CancellationTokenSource? _serverCancellation;
    private Task? _serverTask;
    private Func<AppLaunchRequest, CancellationToken, Task>? _launchRequestHandler;
    private bool _disposed;

    private AppSingleInstanceCoordinator(Mutex? instanceMarker, string pipeName)
    {
        _instanceMarker = instanceMarker;
        PipeName = pipeName;
    }

    public bool IsPrimary => _instanceMarker is not null;
    internal string PipeName { get; }

    public static AppSingleInstanceCoordinator CreateForCurrentUser()
        => Create(BuildCurrentUserScope(Environment.GetEnvironmentVariable(AppLocalState.StateRootEnvironmentVariable)));

    internal static AppSingleInstanceCoordinator Create(string scope, string? temporaryDirectory = null)
    {
        var instanceId = ComputeInstanceId(scope);
        var name = $"sunder-app-{instanceId}";
        if (!OperatingSystem.IsWindows())
        {
            name = UnixPipePath(name, temporaryDirectory ?? Path.GetTempPath());
        }

        // Creating the named object elects the primary atomically. Its handle can
        // be closed after an await on any thread. Only the primary keeps it alive.
        var marker = new Mutex(initiallyOwned: false, $"Sunder.App.{instanceId}", out var created);
        if (!created) marker.Dispose();
        return new AppSingleInstanceCoordinator(created ? marker : null, name);
    }

    private static string UnixPipePath(string name, string temporaryDirectory)
    {
        // The Unix mutex lives in the physical temp directory. Two spellings of
        // that directory must agree on both the length check and the fallback.
        // Resolve only the directory, never an existing socket entry.
        var directory = RuntimeOwnedFileSystem.GetCanonicalPhysicalPath(temporaryDirectory);
        var path = Path.Combine(directory, "CoreFxPipe_" + name);
        if (OperatingSystem.IsMacOS() &&
            (path.StartsWith("/private/var/", StringComparison.Ordinal) ||
             path.StartsWith("/private/tmp/", StringComparison.Ordinal)))
        {
            // Keep the shorter system spelling usable across an upgrade, even
            // when the physical spelling alone would exceed the socket limit.
            var alias = path["/private".Length..];
            if (RuntimeOwnedFileSystem.GetCanonicalPhysicalPath(Path.GetDirectoryName(alias)!) == directory)
                path = alias;
        }

        // Validate the whole address including the UTF-8 terminator.
        try
        {
            _ = new UnixDomainSocketEndPoint(path);
            return path;
        }
        catch (ArgumentOutOfRangeException)
        {
            // Distinct temp directories can elect independent primaries for one
            // profile. CurrentUserOnly authenticates both ends in shared /tmp.
            return Path.Combine("/tmp", $"CoreFxPipe_sunder-app-{ComputeInstanceId(path)}");
        }
    }

    public void StartListening()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsPrimary || _serverTask is not null)
        {
            return;
        }

        _serverCancellation = new CancellationTokenSource();
        _serverTask = Task.Run(() => ListenAsync(_serverCancellation.Token));
    }

    public void SetLaunchRequestHandler(Func<AppLaunchRequest, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        AppLaunchRequest[] pending;
        lock (_gate)
        {
            _launchRequestHandler = handler;
            pending = _pendingLaunchRequests.ToArray();
            _pendingLaunchRequests.Clear();
        }

        foreach (var request in pending)
        {
            DispatchLaunchRequest(request);
        }
    }

    public async Task<bool> TryForwardLaunchArgumentsAsync(
        IReadOnlyList<string> args,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsPrimary)
        {
            return false;
        }

        var deadline = DateTimeOffset.UtcNow + (timeout ?? DefaultForwardTimeout);
        var payload = JsonSerializer.Serialize(new LaunchArgumentsEnvelope([.. args]));
        if (payload.Length > MaxLaunchPayloadCharacters)
        {
            throw new ArgumentException("Forwarded launch arguments exceed the single-instance payload limit.", nameof(args));
        }
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var client = new NamedPipeClientStream(
                    ".",
                    PipeName,
                    PipeDirection.Out,
                    LaunchPipeOptions);

                var remaining = deadline - DateTimeOffset.UtcNow;
                var connectTimeoutMilliseconds = (int)Math.Clamp(remaining.TotalMilliseconds, 100, 500);
                await client.ConnectAsync(connectTimeoutMilliseconds, cancellationToken).ConfigureAwait(false);

                await using var writer = new StreamWriter(
                    client,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 1024,
                    leaveOpen: false);
                await writer.WriteAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            var retryDelay = DateTimeOffset.UtcNow.AddMilliseconds(100) < deadline
                ? TimeSpan.FromMilliseconds(100)
                : deadline - DateTimeOffset.UtcNow;
            if (retryDelay > TimeSpan.Zero)
            {
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        const int initialDelayMs = 250;
        var delayMs = initialDelayMs;
        while (!cancellationToken.IsCancellationRequested)
        {
            var opening = true;
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    LaunchPipeOptions);
                opening = false;
                delayMs = initialDelayMs;
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                using var reader = new StreamReader(
                    server,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 1024,
                    leaveOpen: false);
                var payload = await ReadBoundedPayloadAsync(reader, cancellationToken).ConfigureAwait(false);
                var envelope = JsonSerializer.Deserialize<LaunchArgumentsEnvelope>(payload);
                DispatchLaunchRequest(AppLaunchRequestParser.Parse(envelope?.Arguments ?? []));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // A malformed request affects one connection. An invalid listener
                // address cannot recover by retrying the same constructor.
                if (opening && ex is ArgumentException or NotSupportedException)
                {
                    AppSessionLog.WriteError("Sunder launch forwarding is unavailable for this session.", ex);
                    return;
                }
                if (delayMs == initialDelayMs)
                {
                    AppSessionLog.WriteError("Failed to receive forwarded Sunder launch request.", ex);
                }
                try
                {
                    await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                    if (opening) delayMs = Math.Min(delayMs * 2, 5000);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
            }
        }
    }

    private static async Task<string> ReadBoundedPayloadAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        var payload = new StringBuilder();
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return payload.ToString();
            }

            if (payload.Length + read > MaxLaunchPayloadCharacters)
            {
                throw new InvalidDataException("Forwarded launch arguments exceed the single-instance payload limit.");
            }

            payload.Append(buffer, 0, read);
        }
    }

    internal void DispatchLaunchRequest(AppLaunchRequest request)
    {
        Func<AppLaunchRequest, CancellationToken, Task>? handler;
        lock (_gate)
        {
            handler = _launchRequestHandler;
            if (handler is null)
            {
                _pendingLaunchRequests.Enqueue(request);
                return;
            }
        }

        var cancellationToken = _serverCancellation?.Token ?? CancellationToken.None;
        var task = Task.Run(async () =>
        {
            try
            {
                await handler(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                AppSessionLog.WriteError("Failed to handle forwarded Sunder launch request.", ex);
            }
        }, cancellationToken);
        lock (_gate)
        {
            _dispatchTasks.RemoveWhere(candidate => candidate.IsCompleted);
            _dispatchTasks.Add(task);
        }
    }

    internal static string BuildCurrentUserScope(string? configuredStateRoot)
    {
        var scope = string.Join(
            '\n',
            Environment.UserName,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            // Creating the configuration directory after startup must not
            // change which process owns the profile's launch requests.
            AppLocalState.ProfileDirectory(Environment.SpecialFolder.ApplicationData));
        if (string.IsNullOrWhiteSpace(configuredStateRoot)) return scope;

        // An explicitly isolated App profile must never forward into the user's
        // ordinary session (or a different isolated profile). Keep the default
        // scope unchanged for existing normal launches.
        var root = Path.TrimEndingDirectorySeparator(AppLocalState.ResolveRootPath(configuredStateRoot));
        var defaultRoot = Path.TrimEndingDirectorySeparator(AppLocalState.ResolveRootPath(null));
        if (string.Equals(root, defaultRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return scope;
        return scope + "\n" + (OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root);
    }

    private static string ComputeInstanceId(string scope)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(scope));
        return Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _serverCancellation?.Cancel();
        Task[] dispatchTasks;
        lock (_gate)
        {
            dispatchTasks = _dispatchTasks.ToArray();
            _dispatchTasks.Clear();
        }
        try
        {
            _serverTask?.Wait(TimeSpan.FromSeconds(1));
            Task.WaitAll(dispatchTasks, TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Shutdown should not be blocked by launch handoff cleanup.
        }

        _serverCancellation?.Dispose();
        _instanceMarker?.Dispose();
    }

    private sealed record LaunchArgumentsEnvelope(string[] Arguments);
}
