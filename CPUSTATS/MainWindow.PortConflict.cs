using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using CPUSTATS.Services.Phones;

namespace CPUSTATS;

/// <summary>Asks what to do when the Rigbeat port is already taken by another program.</summary>
public sealed partial class MainWindow
{
    private bool _portPromptOpen;

    private void CheckPortBusy()
    {
        if (_phones is not { PortBusy: true } || _portPromptOpen) return;
        if (IsVisible) _ = PromptPortBusyAsync();
        else
        {
            void OnOpened(object? sender, EventArgs e)
            {
                Opened -= OnOpened;
                _ = PromptPortBusyAsync();
            }
            Opened += OnOpened;
        }
    }

    private async Task PromptPortBusyAsync()
    {
        _portPromptOpen = true;
        try
        {
            string? failure = null;
            while (_phones is { PortBusy: true } phones && !_closed)
            {
                var port = phones.Port;
                var other = await Task.Run(() => PortOwnerFinder.FindCpustats(port));
                var owner = await Task.Run(() => PortOwnerFinder.Find(port));
                var message = other is not null
                    ? $"{other} is already running and uses port {port} to reach your phones. Only one CPUSTATS can run at a time. Close it so this one can take over?"
                    : owner is not null
                        ? $"Port {port}, which Rigbeat uses to reach your phones, is taken by {owner.Name} (process {owner.Pid}). Close it so this one can take over?"
                        : $"Port {port}, which Rigbeat uses to reach your phones, is taken by another program that CPUSTATS can't identify. Close it, then choose Try again.";
                if (failure is not null) message += $"\n\n{failure}";
                var canClose = other is not null || owner is not null;
                var choice = await AskAsync("Rigbeat port is in use", message,
                    canClose ? ["Close it and continue", "Try again", "Not now"] : ["Try again", "Not now"]);
                if (choice is null or "Not now") return;

                failure = null;
                if (choice == "Close it and continue")
                {
                    var released = other is not null && await Task.Run(() => PortOwnerFinder.AskToQuit(port));
                    if (!released && owner is not null && PortOwnerFinder.Close(owner) is { } problem)
                        failure = $"Couldn't close {owner.Name}: {problem}";
                    else if (!released && owner is null)
                        failure = "It didn't close. It may be an older version, so close it yourself, then choose Try again.";
                    await Task.Delay(500);
                }
                phones.Start();
            }
        }
        finally { _portPromptOpen = false; }
    }

    private async Task<string?> AskAsync(string title, string message, string[] choices)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var choice in choices)
        {
            var button = new Button { Content = choice, Padding = new Thickness(14, 6) };
            button.Click += (_, _) => dialog.Close(choice);
            buttons.Children.Add(button);
        }
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 20,
            Children = { new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, buttons },
        };
        return await dialog.ShowDialog<string?>(this);
    }
}
