using Avalonia.Controls;
using Avalonia.Interactivity;
using Sunder.Generated.Packages.Example_Generated_Services;
using Sunder.Sdk.Rpc;

namespace Example.Generated.App;

internal sealed class ReplyView : UserControl
{
    public ReplyView(IPackageApi api)
    {
        var greeting = api.Example_Generated_Greeting.Greeting;
        var reply = new TextBlock { Name = "Reply" };
        var draft = new TextBox { Name = "Draft", Text = "Delivered" };
        var sent = new TextBlock { Name = "Sent" };
        var send = new Button { Name = "Send", Content = "Send" };
        var cancel = new Button { Name = "CancelSend", Content = "Cancel send" };
        var shortDeadline = new CheckBox { Name = "ShortDeadline", Content = "Use a short deadline" };
        Content = new StackPanel { Children = { reply, draft, send, cancel, shortDeadline, sent } };
        var lifetime = new CancellationTokenSource();
        CancellationTokenSource? pending = null;
        Loaded += StartListening;
        Unloaded += (_, _) => lifetime.Cancel();
        cancel.Click += (_, _) => pending?.Cancel();
        send.Click += async (_, _) =>
        {
            if (pending is not null) return;
            using var call = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var timed = shortDeadline.IsChecked == true;
            if (timed) call.CancelAfter(TimeSpan.FromMilliseconds(400));
            pending = call;
            sent.Text = null;
            try
            {
                var text = draft.Text ?? "";
                await greeting.SendAsync(text, call.Token);
                sent.Text = text;
            }
            catch (OperationCanceledException) when (call.IsCancellationRequested)
            {
                sent.Text = timed ? "Send timed out." : "Send cancelled.";
            }
            catch (Exception error) { sent.Text = error.Message; }
            finally { pending = null; }
        };

        async void StartListening(object? sender, RoutedEventArgs args)
        {
            Loaded -= StartListening;
            try
            {
                // This read-only observation can take a fresh subscription after
                // disconnect. Send above is a single user action.
                while (!lifetime.IsCancellationRequested)
                {
                    try
                    {
                        await foreach (var message in greeting.WatchAsync(lifetime.Token))
                        {
                            reply.Text = message;
                            if (message != "Listening") return;
                        }
                    }
                    catch (SunderRpcException error) when (error.Error.Kind is SunderRpcErrorKind.Unavailable
                        or SunderRpcErrorKind.StaleEndpoint or SunderRpcErrorKind.Cancelled or SunderRpcErrorKind.NotFound) { }
                    catch (OperationCanceledException) when (!lifetime.IsCancellationRequested) { }
                    await Task.Delay(250, lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) { reply.Text = error.ToString(); }
        }
    }
}
