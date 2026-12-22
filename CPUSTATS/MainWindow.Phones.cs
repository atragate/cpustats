using System.Globalization;
using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using CPUSTATS.Services.Phones;

namespace CPUSTATS;

/// <summary>Phone panels: the Settings section and the link between sensor readings and the phones.</summary>
public sealed partial class MainWindow
{
    private PhonePanelHub? _phones;
    private string? _phonesShown;
    private string? _confirmKiosk;
    private bool _phonesRenderQueued;
    private bool _sliderActive, _updatingControls;
    private readonly Dictionary<string, ToggleSwitch> _featureToggles = [];
    private long _lastBrightnessSend;

    /// <summary>Raised on the UI thread whenever phone state changes, so the tray menu can follow.</summary>
    internal event EventHandler? PhonesChanged;

    internal string PhoneSummary => _phones?.PhonesShowing is > 0 and var count
        ? $"Rigbeat showing on {count} phone{(count == 1 ? "" : "s")}"
        : "Rigbeat is not showing";

    internal PhonePanelHub? Phones => _phones;

    private void StartPhones()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
        _phones = new PhonePanelHub(Environment.MachineName, $"CPUSTATS {version}".Trim());
        _phones.Changed += (_, _) => QueuePhoneRender();
        _phones.ShowRequested += (_, _) => Dispatcher.UIThread.Post(() => (Avalonia.Application.Current as App)?.ShowWindow(null, EventArgs.Empty));
        _phones.HandoverRequested += (_, _) => Dispatcher.UIThread.Post(() => (Avalonia.Application.Current as App)?.Quit(null, EventArgs.Empty));
        BuildPhoneControls(_phones);
        BuildIdleControls(_phones);
        _phones.Start();
        CheckPortBusy();
        StartServiceLights();
        Closed += (_, _) => _phones.Dispose();
        RenderPhones();
    }

    internal void ShowPhoneSettings()
    {
        ShowPage("Phones");
        Dispatcher.UIThread.Post(() => PhoneStatus.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void QueuePhoneRender()
    {
        if (_phonesRenderQueued) return;
        _phonesRenderQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _phonesRenderQueued = false;
            RenderPhones();
        });
    }

    private void RenderPhones()
    {
        if (_phones is not { } hub || _closed) return;
        var panels = hub.Panels;
        PhoneStatus.Text = hub.Status;
        PhoneHealthDot.Fill = hub.Health switch
        {
            LinkHealth.Ok => ThemeBrush("GaugeCpu"),
            LinkHealth.Waiting => ThemeBrush("GaugeNotice"),
            _ => Avalonia.Media.Brush.Parse("#E5484D"),
        };
        PhoneEmpty.IsVisible = panels.Count == 0;
        UpdateServiceLights();
        PhonesShowButton.IsEnabled = panels.Any(panel => panel.Ready && panel.Enabled);
        UpdatePhoneControls(hub);
        PhonesChanged?.Invoke(this, EventArgs.Empty);
        if (_sliderActive) return;

        // Rebuild only when something visible changed, so buttons aren't replaced under the pointer.
        var shown = string.Join('\n', panels.Select(Describe).Append(string.Join(',', hub.WifiEndpoints)).Append(_confirmKiosk ?? ""));
        if (shown == _phonesShown) return;
        _phonesShown = shown;

        PhoneList.Children.Clear();
        foreach (var panel in panels)
        {
            if (PhoneList.Children.Count > 0) PhoneList.Children.Add(new Border { Height = 1, Background = ThemeBrush("GaugeLine"), Opacity = 0.6 });
            PhoneList.Children.Add(PhoneRow(hub, panel));
        }

        WifiSaved.Children.Clear();
        foreach (var endpoint in hub.WifiEndpoints)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(new TextBlock { Text = $"Saved: {endpoint}", VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } });
            var forget = Action("Forget", async () => await hub.ForgetWifiAsync(endpoint));
            Grid.SetColumn(forget, 1);
            row.Children.Add(forget);
            WifiSaved.Children.Add(row);
        }
    }

    /// <summary>A brush from the theme dictionaries; null when the current theme has none.</summary>
    private Avalonia.Media.IBrush? ThemeBrush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var resource) ? resource as Avalonia.Media.IBrush : null;

    private Control PhoneRow(PhonePanelHub hub, PhonePanel panel)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 14, Margin = new(0, 6) };
        row.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Avalonia.Media.Geometry.Parse("M6 1 L18 1 L18 23 L6 23 Z M10 20 L14 20"),
            Stroke = ThemeBrush("GaugeText"), StrokeThickness = 1.8, Width = 24, Height = 28,
            Stretch = Avalonia.Media.Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
        });
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = panel.Name, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = Details(panel), TextWrapping = Avalonia.Media.TextWrapping.Wrap, Classes = { "muted" } });
        if (panel.Note is { Length: > 0 } note)
            text.Children.Add(new TextBlock { Text = note, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = ThemeBrush("GaugeNotice") });
        if (panel.Enabled && panel.Showing) text.Children.Add(BrightnessRow(hub, panel));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, ItemSpacing = 8, LineSpacing = 8 };
        if (panel.Ready)
        {
            actions.Children.Add(Action(panel.Enabled ? "Disable" : "Enable", () => hub.SetPhoneEnabledAsync(panel, !panel.Enabled),
                panel.Enabled ? "Stop showing CPUSTATS on this phone until you enable it again" : "Start showing CPUSTATS on this phone"));
            if (panel.Kiosk)
                actions.Children.Add(Action("Release", () => hub.ReleaseKioskAsync(panel)));
            if (panel.Enabled)
            {
                if (panel.Showing) actions.Children.Add(Action("Identify", () => { hub.Identify(panel); return Task.CompletedTask; }));
                else actions.Children.Add(Action("Show", () => hub.RelaunchAsync(panel)));

                if (!panel.Kiosk)
                {
                    if (_confirmKiosk == panel.Identity)
                        actions.Children.Add(Action("Confirm lock", async () =>
                        {
                            _confirmKiosk = null;
                            await hub.LockKioskAsync(panel);
                        }));
                    else
                        actions.Children.Add(Action("Lock as panel", () =>
                        {
                            // Device owner takes over the phone; ask for a second click.
                            _confirmKiosk = panel.Identity;
                            _phonesShown = null;
                            RenderPhones();
                            DispatcherTimer.RunOnce(() =>
                            {
                                if (_confirmKiosk != panel.Identity) return;
                                _confirmKiosk = null;
                                _phonesShown = null;
                                RenderPhones();
                            }, TimeSpan.FromSeconds(6));
                            return Task.CompletedTask;
                        }, "Turns this phone into a dedicated panel: no status bar, notifications, Home or lock screen. The phone must have no accounts."));
                }
            }
            if (panel.Usb && !panel.Wifi)
                actions.Children.Add(Action("Use Wi-Fi", () => hub.UseWifiAsync(panel), "Keep this panel working after you unplug the USB cable"));
        }
        Grid.SetColumn(actions, 2);
        row.Children.Add(actions);
        return row;
    }

    private static string Details(PhonePanel panel)
    {
        var parts = new List<string>();
        parts.Add(panel.State switch
        {
            "device" => !panel.Enabled ? "Disabled" : panel.Showing ? "Showing the panel" : "Connected",
            "unauthorized" => "Allow USB debugging on the phone",
            "offline" => "Offline",
            var other => other,
        });
        parts.Add(panel is { Usb: true, Wifi: true } ? "USB and Wi-Fi" : panel.Wifi ? "Wi-Fi" : "USB");
        if (panel.Kiosk) parts.Add("Locked as panel");
        if (panel.Client is { Battery: { } battery } client)
        {
            var temperature = client.BatteryTemperature is { } celsius ? $" · {celsius.ToString("0", CultureInfo.CurrentCulture)}°C" : "";
            parts.Add($"Battery {battery}%{(client.Charging ? " charging" : "")}{temperature}");
            if (client.BatteryTemperature >= 42) parts.Add("Battery is hot");
        }
        return string.Join(" · ", parts);
    }

    private static string Describe(PhonePanel panel) =>
        $"{panel.Identity}|{panel.Name}|{panel.State}|{panel.Usb}|{panel.Wifi}|{panel.Showing}|{panel.Kiosk}|{panel.Enabled}|" +
        $"{panel.Client?.Battery}|{panel.Client?.Charging}|{panel.Client?.BatteryTemperature:0}|{panel.Note}|{panel.Brightness:0.00}|{panel.SystemBrightness:0.00}";

    private Button Action(string label, Func<Task> run, string? tip = null)
    {
        var button = new Button { Content = label, Classes = { "gauge" } };
        if (tip is not null) ToolTip.SetTip(button, tip);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await run(); }
            finally
            {
                button.IsEnabled = true;
                _phonesShown = null;
                RenderPhones();
            }
        };
        return button;
    }

    private async void PhonesShowButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_phones is null) return;
        PhonesShowButton.IsEnabled = false;
        try { await _phones.RelaunchAllAsync(); }
        finally { RenderPhones(); }
    }

    private async void WifiAddButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_phones is null) return;
        WifiAddButton.IsEnabled = false;
        WifiResult.Text = string.IsNullOrWhiteSpace(WifiCode.Text) ? "Connecting…" : "Pairing…";
        try
        {
            WifiResult.Text = await _phones.AddWifiAsync(WifiAddress.Text ?? "", WifiPairAddress.Text, WifiCode.Text);
            WifiCode.Text = "";
        }
        finally
        {
            WifiAddButton.IsEnabled = true;
            _phonesShown = null;
            RenderPhones();
        }
    }

    // ---- Panel controls -----------------------------------------------------------------------

    private static readonly int[] IdleChoices = [2, 5, 10, 15, 30, 60];

    private void BuildIdleControls(PhonePanelHub hub)
    {
        foreach (var minutes in IdleChoices) IdleMinutesBox.Items.Add($"{minutes} min");
        void Show()
        {
            _updatingControls = true;
            try
            {
                IdlePauseSwitch.IsChecked = hub.IdlePauseEnabled;
                var index = Array.IndexOf(IdleChoices, hub.IdleMinutes);
                IdleMinutesBox.SelectedIndex = index >= 0 ? index : 1;
                IdleMinutesBox.IsEnabled = hub.IdlePauseEnabled;
            }
            finally { _updatingControls = false; }
        }
        void Save()
        {
            if (_updatingControls) return;
            var minutes = IdleMinutesBox.SelectedIndex is >= 0 and var selected && selected < IdleChoices.Length ? IdleChoices[selected] : 5;
            hub.SetIdlePause(IdlePauseSwitch.IsChecked == true, minutes);
            IdleMinutesBox.IsEnabled = IdlePauseSwitch.IsChecked == true;
        }
        MediaSwitch.IsChecked = hub.AllowMedia;
        PowerSwitch.IsChecked = hub.AllowPower;
        void SavePolicy() => hub.SetControlPolicy(MediaSwitch.IsChecked == true, PowerSwitch.IsChecked == true);
        MediaSwitch.IsCheckedChanged += (_, _) => SavePolicy();
        PowerSwitch.IsCheckedChanged += (_, _) => SavePolicy();
        Show();
        IdlePauseSwitch.IsCheckedChanged += (_, _) => Save();
        IdleMinutesBox.SelectionChanged += (_, _) => Save();
    }

    private void BuildPhoneControls(PhonePanelHub hub)
    {
        AccentSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!_updatingControls) hub.SetAccentOn(AccentSwitch.IsChecked == true);
        };
        LightThemeSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!_updatingControls) hub.SetLight(LightThemeSwitch.IsChecked == true);
        };
        foreach (var (name, hex) in PanelFeed.Accents)
        {
            var swatch = new Button
            {
                Width = 32, Height = 32, CornerRadius = new(16), Padding = new(0), BorderThickness = new(2),
                Background = Avalonia.Media.Brush.Parse(hex), Tag = hex,
            };
            ToolTip.SetTip(swatch, name);
            AutomationProperties.SetName(swatch, $"Accent colour {name}");
            swatch.Click += (_, _) => hub.SetAccent(hex);
            CompactColors.Children.Add(swatch);
        }
        foreach (var (key, label) in PanelFeatures.Sections)
        {
            var toggle = new ToggleSwitch { Content = label, OnContent = null, OffContent = null, IsChecked = hub.Features.Enabled(key) };
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (!_updatingControls) hub.SetFeature(key, toggle.IsChecked == true);
            };
            _featureToggles[key] = toggle;
            FeatureList.Children.Add(toggle);
        }

        AllBrightness.PropertyChanged += (_, change) =>
        {
            if (change.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty || _updatingControls) return;
            AllBrightnessText.Text = $"{AllBrightness.Value:0}%";
            if (Throttled()) hub.SetBrightnessAll(AllBrightness.Value / 100);
        };
        HookSlider(AllBrightness, () => hub.SetBrightnessAll(AllBrightness.Value / 100));
    }

    private void UpdatePhoneControls(PhonePanelHub hub)
    {
        _updatingControls = true;
        try
        {
            foreach (var option in new[] { LayoutFullButton, LayoutRingsButton, LayoutRowsButton, LayoutBoldButton })
                option.IsChecked = (string?)option.Tag == hub.LayoutMode;
            CompactOldNote.IsVisible = hub.Compact;
            foreach (var swatch in CompactColors.Children.OfType<Button>())
                swatch.BorderBrush = ((string?)swatch.Tag == hub.Accent || ((string?)swatch.Tag == PanelFeed.RingsDefaultAccent && hub.Accent == PanelFeed.LightDefaultAccent)) ? ThemeBrush("GaugeText") : Avalonia.Media.Brushes.Transparent;
            LightThemeSwitch.IsChecked = hub.Light;
            AccentSwitch.IsChecked = hub.AccentOn;
            CompactColors.IsVisible = hub.AccentOn;
            foreach (var (key, toggle) in _featureToggles)
            {
                toggle.IsChecked = hub.Features.Enabled(key);
                // The compact layouts only draw CPU, GPU and memory, so the other sections are hidden there.
                toggle.IsVisible = !hub.Compact || key is PanelFeatures.Cpu or PanelFeatures.Gpu or PanelFeatures.Memory;
            }
            if (!_sliderActive)
            {
                AllBrightness.Value = (hub.DefaultBrightness ?? 1) * 100;
                AllBrightnessText.Text = hub.DefaultBrightness is { } level ? $"{level * 100:0}%" : "Auto";
            }
        }
        finally { _updatingControls = false; }
    }

    private Control BrightnessRow(PhonePanelHub hub, PhonePanel panel)
    {
        var slider = new Slider
        {
            Minimum = 5, Maximum = 100, Width = 170, Value = (panel.Brightness ?? panel.SystemBrightness ?? 1) * 100,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(slider, $"Brightness of {panel.Name}");
        var value = new TextBlock
        {
            Text = (panel.Brightness ?? panel.SystemBrightness) is { } level ? $"{level * 100:0}%" : "Auto", MinWidth = 40,
            VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" },
        };
        slider.PropertyChanged += (_, change) =>
        {
            if (change.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty || !slider.IsPointerOver && !_sliderActive) return;
            value.Text = $"{slider.Value:0}%";
            if (Throttled()) hub.SetBrightness(panel, slider.Value / 100);
        };
        HookSlider(slider, () => hub.SetBrightness(panel, slider.Value / 100));

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new(0, 4, 0, 0) };
        row.Children.Add(new TextBlock { Text = "Brightness", VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" } });
        row.Children.Add(slider);
        row.Children.Add(value);
        return row;
    }

    /// <summary>Holds off rebuilding the phone list while a slider is dragged, and sends the final value on release.</summary>
    private void HookSlider(Slider slider, Action send)
    {
        slider.AddHandler(PointerPressedEvent, (_, _) => _sliderActive = true, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        void Done(object? sender, EventArgs e)
        {
            if (!_sliderActive) return;
            _sliderActive = false;
            send();
            _phonesShown = null;
            RenderPhones();
        }
        slider.AddHandler(PointerReleasedEvent, Done, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        slider.PointerCaptureLost += (s, e) => Done(s, e);
    }

    /// <summary>At most one brightness command every 120 ms while a slider moves.</summary>
    private bool Throttled()
    {
        var now = Environment.TickCount64;
        if (now - _lastBrightnessSend < 120) return false;
        _lastBrightnessSend = now;
        return true;
    }

    private void LayoutMode_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string mode }) _phones?.SetLayoutMode(mode);
    }

    private void PhoneTab_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;
        foreach (var (button, panel, key) in new[]
        {
            (PhoneTabDevices, PhonePanelDevices, "Devices"), (PhoneTabLook, PhonePanelLook, "Look"),
            (PhoneTabControls, PhonePanelControls, "Controls"), (PhoneTabWifi, PhonePanelWifi, "Wifi"),
        })
        {
            button.Classes.Set("selected", tab == key);
            panel.IsVisible = tab == key;
        }
    }

    private void AllBrightnessAuto_Click(object? sender, RoutedEventArgs e) => _phones?.SetBrightnessAll(null);
}
