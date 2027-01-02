using System.Globalization;
using System.Text;
using Sunder.App.ViewModels;
using Sunder.Runtime.Contracts;
using static Sunder.Runtime.Contracts.RuntimeBrowserServiceFrame;

namespace Sunder.Companions;

internal sealed class CompanionServiceClient(IRemoteSession session, ICompanionSurface surface, CompanionViewChannel? views = null)
{
    private readonly Guid _id = Guid.NewGuid();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal async Task RunAsync(RuntimeBrowserPage inventory, RuntimeBrowserView view, CancellationToken token)
    {
        // A purely visual view needs no RPC authority. The child cannot choose
        // the surface identifier, package, enrollment, projection or view.
        var first = await NextServiceAsync(token);
        if (first.Length == 0) throw new EndOfStreamException();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            await session.ExchangeAsync(new(_id, "open", 0, default,
                new(inventory.Key, inventory.ProjectionIdentity, 0), view.ViewId), token);
            var receive = ReceiveAsync(!view.ShowInHotbar && view.ViewId == inventory.Key.PackageId + ".settings", stop.Token);
            var send = SendAsync(first, stop.Token);
            await Task.WhenAny(receive, send);
            stop.Cancel();
            await Task.WhenAll(receive, send);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await session.ExchangeAsync(new(_id, "close", 0, default), deadline.Token);
        }
    }

    private async Task SendAsync(string message, CancellationToken token)
    {
        int last = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var parts = message.Split(':', 3);
            if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var call)
                || call <= 0 || parts[2].Length > MaxMessageBytes) throw new InvalidDataException();
            if (parts[1] == "submit")
            {
                if (call != checked(++last) || parts[2].Length == 0) throw new InvalidDataException();
                ReadOnlyMemory<byte> bytes = Utf8.GetBytes(parts[2]);
                if (bytes.Length > MaxMessageBytes) throw new InvalidDataException();
                while (bytes.Length > MaxFragmentBytes)
                {
                    await session.ExchangeAsync(new(_id, "part", call, bytes[..MaxFragmentBytes]), token);
                    bytes = bytes[MaxFragmentBytes..];
                }
                await session.ExchangeAsync(new(_id, "submit", call, bytes), token);
            }
            else if (parts[1] is "advance" or "cancel" && call <= last && parts[2].Length == 0)
                await session.ExchangeAsync(new(_id, parts[1], call, default), token);
            else if (parts[1] == "supply" && call <= last && parts[2].Length <= (MaxFragmentBytes + 2) / 3 * 4)
            {
                var data = Convert.FromBase64String(parts[2]);
                if (data.Length > MaxFragmentBytes || Convert.ToBase64String(data) != parts[2]) throw new InvalidDataException();
                await session.ExchangeAsync(new(_id, "supply", call, data), token);
            }
            else throw new InvalidDataException();
            message = await NextServiceAsync(token);
        }
    }

    // A local view request can precede the first service call. Its target
    // may need services to prepare, so never wait for it on this read loop.
    private async Task<string> NextServiceAsync(CancellationToken token)
    {
        while (true)
        {
            var message = await surface.NextAsync(token);
            if (views is null || !message.StartsWith("view:", StringComparison.Ordinal)) return message;
            views.Receive(message, token);
        }
    }

    private async Task ReceiveAsync(bool settings, CancellationToken token)
    {
        var take = new RuntimeBrowserServiceFrame(_id, "take", 0, default);
        using var buffer = new MemoryStream();
        int partial = 0;
        while (true)
        {
            var reply = await session.ExchangeAsync(take, token);
            token.ThrowIfCancellationRequested();
            if (!CompanionBrowserRules.Matches(take, reply)) throw new InvalidDataException();
            if (reply.Kind == "launch" && (!settings || !session.Host.Workspace || partial != 0)) throw new InvalidDataException();
            if (reply.Kind == "idle") continue;
            if (partial != 0 && (partial != reply.Call || reply.Data.IsEmpty)
                || buffer.Length + reply.Data.Length > MaxMessageBytes)
                throw new InvalidDataException();
            buffer.Write(reply.Data.Span);
            if (reply.Kind == "part")
            {
                partial = reply.Call;
                continue;
            }
            var body = Utf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            await surface.ReplyAsync(reply.Call, reply.Kind, body, token);
            buffer.SetLength(0);
            partial = 0;
        }
    }
}
