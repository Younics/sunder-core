using Sunder.Companions;
using Sunder.Host.Contracts;

namespace Sunder.Host.Supervisor;

// One instance per launch and authenticated browser key. Hosted loopback,
// direct, Tunnel and package bridge messages never enter this handler.
internal sealed class DesktopConnection(RuntimeWorkerCoordinator? worker, DesktopPreferenceStore? preferences,
    Func<HostDesktopWindow, bool> show)
{
    private long _offered = -1;

    internal async Task ServeAsync(CompanionSession session, CancellationToken token)
    {
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token, session.Lifetime))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(30));
            var request = await session.ReadAsync(handshake.Token);
            if (request is [DesktopRuntime.Show, var window] && Enum.IsDefined((HostDesktopWindow)window))
            {
                session.EnsureActive();
                var accepted = show((HostDesktopWindow)window);
                await session.WriteAsync(new byte[] { DesktopRuntime.Show, accepted ? (byte)1 : (byte)0 }, handshake.Token);
                return;
            }
            if (request is [DesktopPreferences.Save, ..])
            {
                if (preferences is null) throw new InvalidDataException();
                var update = await DesktopPreferences.ReceiveAsync(DesktopPreferences.Save, request, session.ReadAsync, handshake.Token);
                var revision = preferences.Save(update, () =>
                {
                    handshake.Token.ThrowIfCancellationRequested();
                    session.EnsureActive();
                });
                var ack = new byte[17];
                ack[0] = DesktopPreferences.Save;
                revision.TryWriteBytes(ack.AsSpan(1), true, out _);
                await session.WriteAsync(ack, handshake.Token);
                return;
            }
            if (request is [DesktopPreferences.Load])
            {
                if (preferences?.Load() is { } layout)
                    await layout.SendAsync(DesktopPreferences.Load, session.WriteAsync, handshake.Token);
                else await session.WriteAsync(new byte[] { DesktopPreferences.Unavailable }, handshake.Token);
                request = await session.ReadAsync(handshake.Token);
            }
            var start = DesktopRuntime.ReadRequest(request);
            if (start is { } generation && worker is not null &&
                Interlocked.CompareExchange(ref _offered, -1, generation) == generation && Stopped(worker) == generation)
            {
                session.EnsureActive();
                try
                {
                    var accepted = await worker.SubmitStartAsync(new(Guid.NewGuid(), generation), handshake.Token);
                    await worker.WaitForOperationAsync(accepted.Operation.OperationId, handshake.Token);
                }
                catch (HostLifecycleConflictException) { /* Report the current state without replay. */ }
            }
            bool ready = worker?.GetWorkerConnection() is not null;
            var status = new DesktopRuntime(ready, ready || worker is null ? null : Stopped(worker));
            Interlocked.Exchange(ref _offered, status.StoppedAt ?? -1);
            await session.WriteAsync(status.Reply(), handshake.Token);
            if (!ready) return;
        }
        var first = await session.ReadAsync(session.Lifetime);
        await new CompanionApplicationServer(session, worker!, desktop: true).RunAsync(first);
    }

    private static long? Stopped(RuntimeWorkerCoordinator worker) => worker.GetStatus() is
        { State: HostRuntimeState.Stopped, ActiveOperationId: null, RuntimeInstanceId: null } status
        ? status.DeploymentGeneration : null;
}
