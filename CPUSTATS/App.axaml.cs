using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CPUSTATS.Services;
using CPUSTATS.Services.Phones;

namespace CPUSTATS;

public sealed class App : Application
{
    private MainWindow? _window;
    private Action<string>? _setTrayTip;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new MainWindow();
            window.Closing += HideWindowOnClose;
            _window = window;
            if (desktop.Args?.Contains("--tray") != true)
                desktop.MainWindow = window;
            var menu = CreateTrayMenu(window);
#if WINDOWS
            if (OperatingSystem.IsWindows() && WindowsTray.TryCreate(window, menu,
                () => ShowWindow(null, EventArgs.Empty)) is { } nativeTray)
            {
                _setTrayTip = tip =>
                {
                    if (OperatingSystem.IsWindows()) nativeTray.SetTip(tip);
                };
                desktop.Exit += (_, _) =>
                {
                    if (OperatingSystem.IsWindows()) nativeTray.Dispose();
                };
            }
            else
#endif
            {
                var tray = new TrayIcon { Menu = menu, Icon = window.Icon, ToolTipText = "CPUSTATS" };
                tray.Clicked += ShowWindow;
                _setTrayTip = tip => tray.ToolTipText = tip;
                TrayIcon.SetIcons(this, new TrayIcons { tray });
                window.PropertyChanged += (_, change) =>
                {
                    if (change.Property == Window.IconProperty)
                        tray.Icon = window.Icon;
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private NativeMenu CreateTrayMenu(MainWindow window)
    {
        var open = new NativeMenuItem("Open CPUSTATS");
        open.Click += ShowWindow;

        var modes = new NativeMenu();
        var modeItems = new Dictionary<CaseDisplayMode, NativeMenuItem>();
        foreach (var (mode, label) in new (CaseDisplayMode, string)[]
        {
            (CaseDisplayMode.Alternate, "Alternate temperature and usage"),
            (CaseDisplayMode.Celsius, "Temperature (°C)"),
            (CaseDisplayMode.Fahrenheit, "Temperature (°F)"),
            (CaseDisplayMode.Usage, "Usage (%)")
        })
        {
            var item = new NativeMenuItem(label) { ToggleType = NativeMenuItemToggleType.Radio };
            item.Click += (_, _) => window.SelectCaseDisplayMode(mode);
            modeItems.Add(mode, item);
            modes.Add(item);
        }

        var pause = new NativeMenuItem();
        pause.Click += async (_, _) => await window.TogglePanelUpdatesAsync();
        var reconnect = new NativeMenuItem("Reconnect case display");
        reconnect.Click += async (_, _) => await window.ReconnectAsync();
        var phonesShow = new NativeMenuItem("Show on all phones");
        phonesShow.Click += async (_, _) =>
        {
            if (window.Phones is { } phones) await phones.RelaunchAllAsync();
        };
        var phonesIdentify = new NativeMenuItem("Identify phones");
        phonesIdentify.Click += (_, _) => window.Phones?.IdentifyAll();
        var phonesSettings = new NativeMenuItem("Phone panel settings…");
        phonesSettings.Click += (_, _) =>
        {
            ShowWindow(null, EventArgs.Empty);
            window.ShowPhoneSettings();
        };
        var phoneStatus = new NativeMenuItem("No phone panels showing") { IsEnabled = false };
        var brightness = new NativeMenu();
        var brightnessItems = new List<(double? Level, NativeMenuItem Item)>();
        foreach (var (level, label) in new (double?, string)[] { (null, "Auto"), (1.0, "100%"), (0.75, "75%"), (0.5, "50%"), (0.25, "25%"), (0.1, "10%") })
        {
            var item = new NativeMenuItem(label) { ToggleType = NativeMenuItemToggleType.Radio };
            item.Click += (_, _) => window.Phones?.SetBrightnessAll(level);
            brightnessItems.Add((level, item));
            brightness.Add(item);
        }
        var brightnessMenu = new NativeMenuItem("Phone brightness") { Menu = brightness, IsVisible = false };
        var sections = new NativeMenu();
        var sectionItems = new List<(string Key, NativeMenuItem Item)>();
        foreach (var (key, label) in PanelFeatures.Sections)
        {
            var item = new NativeMenuItem(label) { ToggleType = NativeMenuItemToggleType.CheckBox };
            item.Click += (_, _) =>
            {
                if (window.Phones is { } phones) phones.SetFeature(key, !phones.Features.Enabled(key));
            };
            sectionItems.Add((key, item));
            sections.Add(item);
        }
        var sectionsMenu = new NativeMenuItem("Show on phone panels") { Menu = sections, IsVisible = false };

        var idlePause = new NativeMenuItem("Pause phones when PC is idle") { ToggleType = NativeMenuItemToggleType.CheckBox };
        idlePause.Click += (_, _) =>
        {
            if (window.Phones is { } phones) phones.SetIdlePause(!phones.IdlePauseEnabled, phones.IdleMinutes);
        };

        void UpdatePhones()
        {
            if (window.Phones is not { } phones) return;
            var streaming = phones.PhonesShowing > 0;
            phoneStatus.Header = phones.Paused ? "Phone panels paused (PC idle)" : window.PhoneSummary;
            idlePause.IsChecked = phones.IdlePauseEnabled;
            brightnessMenu.IsVisible = sectionsMenu.IsVisible = streaming;
            foreach (var (level, item) in brightnessItems)
                item.IsChecked = phones.DefaultBrightness is { } current ? level is { } l && Math.Abs(l - current) < 0.02 : level is null;
            foreach (var (key, item) in sectionItems) item.IsChecked = phones.Features.Enabled(key);
            _setTrayTip?.Invoke(phones.Paused ? "CPUSTATS · phone panels paused" : streaming ? $"CPUSTATS · {window.PhoneSummary}" : "CPUSTATS");
        }
        window.PhonesChanged += (_, _) => UpdatePhones();

        var quit = new NativeMenuItem("Quit CPUSTATS");
        quit.Click += Quit;

        void UpdateMenu()
        {
            foreach (var (mode, item) in modeItems)
                item.IsChecked = mode == window.SelectedCaseDisplayMode;
            pause.Header = window.PanelUpdatesPaused ? "Resume panel updates" : "Pause panel updates";
            reconnect.IsEnabled = !window.PanelUpdatesPaused;
        }

        window.PanelOptionsChanged += (_, _) => UpdateMenu();
        UpdateMenu();

        return new NativeMenu
        {
            open,
            new NativeMenuItemSeparator(),
            new NativeMenuItem("Case display mode") { Menu = modes },
            pause,
            reconnect,
            new NativeMenuItemSeparator(),
            new NativeMenuItem("Phone panels")
            {
                Menu = new NativeMenu
                {
                    phoneStatus, new NativeMenuItemSeparator(), brightnessMenu, sectionsMenu, idlePause,
                    new NativeMenuItemSeparator(), phonesShow, phonesIdentify, phonesSettings,
                },
            },
            new NativeMenuItemSeparator(),
            quit
        };
    }

    private void HideWindowOnClose(object? sender, WindowClosingEventArgs e)
    {
        if (e.CloseReason != WindowCloseReason.WindowClosing || sender is not Window window)
            return;

        e.Cancel = true;
#if WINDOWS
        window.Hide();
#else
        _ = HideOrQuitAsync(window);
#endif
    }

#if !WINDOWS
    // Without a tray host (GNOME without the AppIndicator extension, or a sandbox that can't reach it) a hidden
    // window could never be brought back, so closing quits instead.
    private async Task HideOrQuitAsync(Window window)
    {
        if (!OperatingSystem.IsLinux() || await TrayHostAvailableAsync()) window.Hide();
        else Quit(null, EventArgs.Empty);
    }

    private static async Task<bool> TrayHostAvailableAsync()
    {
        try
        {
            if (Tmds.DBus.Protocol.Address.Session is not { } address) return false;
            using var connection = new Tmds.DBus.Protocol.Connection(address);
            await connection.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            return await connection.CallMethodAsync(NameHasOwner(connection, "org.kde.StatusNotifierWatcher"),
                (message, _) => message.GetBodyReader().ReadBool(), (object?)null).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static Tmds.DBus.Protocol.MessageBuffer NameHasOwner(Tmds.DBus.Protocol.Connection connection, string name)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "NameHasOwner", "s");
        writer.WriteString(name);
        return writer.CreateMessage();
    }
#endif

    internal void ShowWindow(object? sender, EventArgs e)
    {
        if (_window is not { } window || ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;
        desktop.MainWindow = window;

        if (!window.IsVisible)
            window.Show();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }

    internal void Quit(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow ??= _window;
            desktop.Shutdown();
        }
    }
}
