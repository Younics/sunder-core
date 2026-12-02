using Avalonia.Controls;
using Avalonia.Interactivity;
using Sunder.Generated.Packages.Example_Generated_Services;

namespace Example.Generated.App;

internal sealed class ReplyView : UserControl
{
    public ReplyView(IPackageApi api)
    {
        var greeting = api.Example_Generated_Greeting.Greeting;
        var reply = new TextBlock { Name = "Reply" };
        var send = new Button { Name = "Send", Content = "Send" };
        Content = new StackPanel { Children = { reply, send } };
        var lifetime = new CancellationTokenSource();
        Loaded += StartListening;
        Unloaded += (_, _) => lifetime.Cancel();
        send.Click += async (_, _) =>
        {
            try { await greeting.SendAsync("Delivered", lifetime.Token); }
            catch (Exception error) { reply.Text = error.ToString(); }
        };

        async void StartListening(object? sender, RoutedEventArgs args)
        {
            Loaded -= StartListening;
            try
            {
                await foreach (var message in greeting.WatchAsync(lifetime.Token))
                    reply.Text = message;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) { reply.Text = error.ToString(); }
        }
    }
}
