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
        Content = new StackPanel { Children = { reply, draft, send, sent } };
        var lifetime = new CancellationTokenSource();
        Loaded += StartListening;
        Unloaded += (_, _) => lifetime.Cancel();
        send.Click += async (_, _) =>
        {
            try
            {
                var text = draft.Text ?? "";
                await greeting.SendAsync(text, lifetime.Token);
                sent.Text = text;
            }
            catch (Exception error) { sent.Text = reply.Text = error.ToString(); }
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
