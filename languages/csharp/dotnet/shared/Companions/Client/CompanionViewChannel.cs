using System.Globalization;
using Sunder.App.Services;
using Sunder.App.ViewModels;

namespace Sunder.Companions;

// One gesture at the source, one delivery at the destination. Neither
// counter participates in the Host's ordered package-service protocol.
internal sealed class CompanionViewChannel(ICompanionSurface surface, Func<string, CancellationToken, Task<bool>> open)
{
    private int _request;
    private int _command;
    private CancellationTokenSource? _pending;
    private string? _phase;
    private TaskCompletionSource<bool>? _reply;
    private int _active;
    private TaskCompletionSource? _retiring;

    // Called on the dispatcher after the document cancels both ends of any
    // link. Keep the surface alive through the last reply or abort.
    internal Task RetireAsync()
    {
        _retiring ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_active == 0) _retiring.TrySetResult();
        return _retiring.Task;
    }

    private void Finished()
    {
        if (--_active == 0) _retiring?.TrySetResult();
    }

    internal void Receive(string message, CancellationToken token)
    {
        if (_retiring is not null || token.IsCancellationRequested) return;
        var parts = message.Split(':', 4);
        if (parts.Length != 4 || parts[0] != "view" || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id <= 0 || parts[3].Length > CompanionViewRequest.MaxLength) throw new InvalidDataException();
        if (parts[2] == "open" && id == checked(_request + 1) && _pending is null)
        {
            _request = id;
            _ = OpenAsync(id, parts[3], token);
        }
        else if (parts[2] == "cancel" && id <= _request && parts[3].Length == 0)
        {
            if (id == _request) _pending?.Cancel();
        }
        else if (parts[2] is "yes" or "no" && id <= _command && parts[3] is "prepare" or "present")
        {
            if (id == _command && parts[3] == _phase) _reply?.TrySetResult(parts[2] == "yes");
        }
        else throw new InvalidDataException();
    }

    private async Task OpenAsync(int id, string body, CancellationToken token)
    {
        _active++;
        try
        {
            using var stop = _pending = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(TimeSpan.FromSeconds(60));
            var accepted = false;
            try { accepted = await open(body, stop.Token) && !stop.IsCancellationRequested; }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
            finally { _pending = null; }
            if (_retiring is not null || token.IsCancellationRequested) return;
            try { await surface.ViewCommandAsync(id, accepted ? "opened" : "denied", "", token); }
            catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
        }
        finally { Finished(); }
    }

    internal async Task<bool> DeliverAsync(string parameters, Func<Task<bool>> select, CancellationToken token)
    {
        if (_retiring is not null || _reply is not null) return false;
        var id = checked(++_command);
        _active++;
        var done = false;
        try
        {
            if (!await SendAsync("prepare", parameters) || !await select()) return false;
            done = await SendAsync("present", "") && !token.IsCancellationRequested;
            return done;
        }
        finally
        {
            if (!done)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await surface.ViewCommandAsync(id, "abort", "", timeout.Token); }
                catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error)) { }
            }
            _phase = null;
            _reply = null;
            Finished();
        }

        async Task<bool> SendAsync(string action, string body)
        {
            token.ThrowIfCancellationRequested();
            _phase = action;
            var reply = _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await surface.ViewCommandAsync(id, action, body, token);
            return await reply.Task.WaitAsync(token);
        }
    }
}
