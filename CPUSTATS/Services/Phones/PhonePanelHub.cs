using System.Collections.Concurrent;
using System.Text.Json;

namespace CPUSTATS.Services.Phones;

/// <summary>A phone as the user sees it: one physical device, reachable over USB, Wi-Fi or both.</summary>
internal sealed record PhonePanel(
    string Identity,
    string Name,
    IReadOnlyList<string> Serials,
    bool Usb,
    bool Wifi,
    string State,
    PanelClientInfo? Client,
    string? Note,
    double? Brightness = null,
    bool Enabled = true,
    double? SystemBrightness = null)
{
    public bool Ready => State == "device";
    public bool Showing => Client is not null;
    public bool Kiosk => Client?.Kiosk == "device-owner";
}

/// <summary>
/// The phone side of CPUSTATS. Watches adb for phones on USB and Wi-Fi, installs and starts the
/// Rigbeat panel on each, forwards the stream port and keeps the panel in front, then streams
/// readings to every connected panel.
/// </summary>
internal sealed class PhonePanelHub : IDisposable
{
    public const string Package = "com.rigbeat.panel";
    private const string Activity = Package + "/.PanelActivity";
    private const string AdminReceiver = Package + "/.KioskAdminReceiver";
    private const string ControlReceiver = Package + "/.ControlReceiver";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ServerRestartInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WifiRetryInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RelaunchAfter = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RelaunchInterval = TimeSpan.FromSeconds(30);

    private readonly Adb _adb;
    private readonly PanelServer _server;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<string, DeviceTrack> _tracks = new();
    private readonly ConcurrentDictionary<string, string> _notes = new();
    private readonly SemaphoreSlim _adbGate = new(4);
    private PhonePreferences _preferences = PhonePreferences.Load();
    private IReadOnlyList<AdbDevice> _devices = [];
    private DateTimeOffset _lastWifiAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastServerRestart = DateTimeOffset.MinValue;
    private readonly SystemMetrics _system = new();
    private readonly AlertTracker _alerts = new();
    private sealed record SystemSample(IReadOnlyDictionary<string, double> Readings, PhysicalDiskSample? Disks);
    private SystemSample? _systemSample;
    private HashSet<string> _seenPhones = [];
    private Task? _loop, _metricsLoop, _idleLoop;

    private readonly string _host;
    private readonly HashSet<int> _brightnessSent = [];
    private PanelFeatures _features;
    private IReadOnlyList<string> _drives = [];
    private readonly GameDetector _gameDetector = new();

    /// <summary>Replaces the foreground-window check. Tests and demos use it to pretend a game is running.</summary>
    internal Func<GameInfo?>? GameProbe { get; set; }
    private bool _gaming;
    private int _gameSeen, _gameMissed;
    private string? _gameName;

    public PhonePanelHub(string host, string app, Adb? adb = null)
    {
        _adb = adb ?? new Adb();
        _host = host;
        _features = new PanelFeatures(_preferences.DisabledFeatures);
        _drives = SystemMetrics.DriveNames();
        var layoutLine = BuildLayout(false);
        _layout = ParseLayout(layoutLine);
        var compactLine = _preferences.Compact ? BuildLayout(false, true) : null;
        _compactLayout = compactLine is null ? null : ParseLayout(compactLine);
        _server = new PanelServer(PanelFeed.Hello(host, app), layoutLine) { NeededFor = NeededForView };
        _server.SetLayouts(layoutLine, compactLine);
        _server.ViewChanged += OnViewChanged;
        _server.Received += OnPhoneMessage;
        _server.ClientsChanged += (_, _) =>
        {
            ApplyBrightness();
            RaiseChanged();
        };
    }

    // ---- What phones may do to this PC ---------------------------------------------------------

    private PcActions _actions = PcActions.Create();

    /// <summary>Replaces the real key presses and processes. Tests use it to watch what would happen.</summary>
    internal void UseActions(PcActions actions) => _actions = actions;

    private IReadOnlyList<PcShortcut> Shortcuts => _preferences.Shortcuts ?? PhonePreferences.DefaultShortcuts();

    private PcPolicy Policy => new(_preferences.AllowMedia, _preferences.AllowPower, Shortcuts);

    private string BuildLayout(bool gaming, bool compact = false) => PanelFeed.Layout(_host, _features, _drives, gaming,
        new PanelOptions(_preferences.AllowPower, _preferences.AllowMedia, Shortcuts.Select(shortcut => shortcut.Label).ToArray(), compact, _preferences.Accent, _preferences.CompactDesign, _preferences.Light, _preferences.AccentOn));

    /// <summary>Which layout the phones show: <c>full</c>, or a compact design (<c>rings</c>, <c>rows</c>, <c>bold</c>). Chosen here on the PC, never from a phone.</summary>
    public string LayoutMode => _preferences.Compact ? _preferences.CompactDesign : "full";

    public bool Compact => _preferences.Compact;

    public void SetLayoutMode(string mode)
    {
        var compact = mode != "full" && PanelFeed.Designs.Contains(mode);
        var design = compact ? mode : _preferences.CompactDesign;
        if (compact == _preferences.Compact && design == _preferences.CompactDesign) return;
        _preferences = _preferences with { Compact = compact, CompactDesign = design };
        _preferences.Save();
        SetLayout(_gaming);
        RaiseChanged();
    }

    /// <summary>The accent colour as #RRGGBB for the full dashboard and every compact design, or null for each layout's own colours.</summary>
    public string Accent => _preferences.Accent ?? PanelFeed.RingsDefaultAccent;

    /// <summary>The light theme for every layout; dark is the default.</summary>
    public bool Light => _preferences.Light;

    public void SetLight(bool light)
    {
        if (light == _preferences.Light) return;
        _preferences = _preferences with { Light = light };
        _preferences.Save();
        SetLayout(_gaming);
        RaiseChanged();
    }

    /// <summary>True: one accent colour styles every layout. False: each section keeps its own colours.</summary>
    public bool AccentOn => _preferences.AccentOn;

    public void SetAccentOn(bool on)
    {
        if (on == _preferences.AccentOn) return;
        _preferences = _preferences with { AccentOn = on };
        _preferences.Save();
        SetLayout(_gaming);
        RaiseChanged();
    }

    public void SetAccent(string? hex)
    {
        if (hex is null || !PanelFeed.Accents.Any(accent => accent.Hex == hex) || hex == Accent) return;
        _preferences = _preferences with { Accent = hex };
        _preferences.Save();
        SetLayout(_gaming);
        RaiseChanged();
    }

    public bool AllowMedia => _preferences.AllowMedia;
    public bool AllowPower => _preferences.AllowPower;

    public void SetControlPolicy(bool allowMedia, bool allowPower)
    {
        _preferences = _preferences with { AllowMedia = allowMedia, AllowPower = allowPower };
        _preferences.Save();
        SetLayout(_gaming);
        RaiseChanged();
    }

    /// <summary>Where the user edits the list of shortcuts phones can start.</summary>
    public string PreferencesFile => PhonePreferences.Location;

    /// <summary>Makes sure the settings file exists with the default shortcuts, so there is something to edit.</summary>
    public void EnsurePreferencesFile()
    {
        if (_preferences.Shortcuts is null) _preferences = _preferences with { Shortcuts = PhonePreferences.DefaultShortcuts() };
        _preferences.Save();
    }

    /// <summary>A panel sent something for the host to act on.</summary>
    internal void OnPhoneMessage(int client, System.Text.Json.Nodes.JsonObject message)
    {
        switch (message["type"]?.GetValue<string>())
        {
            case "brightness" when message["value"]?.GetValue<double>() is { } level:
                if (ClientPanel(client) is { } panel) SetBrightness(panel, level < 0 ? null : level);
                break;
            case "feature" when message["key"]?.GetValue<string>() is { } key && message["on"]?.GetValue<bool>() is { } on:
                SetFeature(key, on);
                break;
            case "action" when message["id"]?.GetValue<string>() is { } id:
                RunAction(client, id);
                break;
            case "show" when ClientPanel(client) is null:
                ShowRequested?.Invoke(this, EventArgs.Empty);
                break;
            case "handover" when ClientPanel(client) is null:
                // A newer CPUSTATS, started by the user who agreed to replace this one, asks it to quit.
                HandoverRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    private PhonePanel? ClientPanel(int client)
    {
        var serial = _server.Clients.FirstOrDefault(info => info.Id == client)?.Serial;
        return serial is { Length: > 0 } ? Panels.FirstOrDefault(panel => panel.Serials.Contains(serial)) : null;
    }

    private void RunAction(int client, string id)
    {
        ActionResult result;
        try { result = _actions.Execute(id, Policy); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            result = new("That did not work", false);
        }
        _server.SendToClient(client, PanelFeed.Notice(result.Message));
        if (id.StartsWith("power.", StringComparison.Ordinal) && result.Ok)
        {
            Log(result.Countdown == "cancel" ? "INFO" : "WARN", "power", result.Message);
            if (result.Countdown is { } action)
                _server.Broadcast(PanelFeed.Command("power", action == "cancel" ? null : result.Seconds, action));
        }
    }

    // ---- Pause while the PC is idle -------------------------------------------------------------

    private readonly IdleMonitor _idleMonitor = new();
    private volatile bool _paused;
    private int _pausing;

    /// <summary>True while the phones are asleep because the PC is idle.</summary>
    public bool Paused => _paused;

    public bool IdlePauseEnabled => _preferences.IdlePause;
    public int IdleMinutes => _preferences.IdleMinutes;

    public void SetIdlePause(bool enabled, int minutes)
    {
        _preferences = _preferences with { IdlePause = enabled, IdleMinutes = Math.Clamp(minutes, 1, 240) };
        _preferences.Save();
        RaiseChanged();
    }

    /// <summary>Once a second: pause the phones when the PC has been idle long enough, bring them back on input.</summary>
    private async Task IdleLoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                if (_idleMonitor.IdleFor() is { } idle)
                {
                    if (!_paused && IdlePolicy.ShouldPause(idle, _preferences.IdleMinutes, _preferences.IdlePause, _gaming, PhonesShowing > 0))
                        await PauseAsync(cancellation);
                    else if (_paused && IdlePolicy.ShouldResume(idle, _preferences.IdlePause))
                        await ResumeAsync(cancellation);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException) { }
            try { await Task.Delay(1000, cancellation); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PauseAsync(CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref _pausing, 1) == 1) return;
        try
        {
            _paused = true;
            Log("INFO", "power", "PC idle, pausing phone panels");
            _server.Broadcast(PanelFeed.Command("pause"));
            await Task.Delay(400, cancellation); // let the phone stop holding its screen on first
            await ForEachReady(Panels, async (device, _, token) =>
                await _adb.RunAsync(device.Serial, token, "shell", "input", "keyevent", "KEYCODE_SLEEP"));
            RaiseChanged();
        }
        finally { Interlocked.Exchange(ref _pausing, 0); }
    }

    private async Task ResumeAsync(CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref _pausing, 1) == 1) return;
        try
        {
            _paused = false;
            await RelaunchAllAsync(); // wakes the screen and brings the panel back to the front
            Log("INFO", "power", "Welcome back, phone panels resumed");
            RaiseChanged();
        }
        finally { Interlocked.Exchange(ref _pausing, 0); }
    }

    // ---- What each screen needs ---------------------------------------------------------------

    private System.Text.Json.Nodes.JsonObject? _layout, _compactLayout;
    private readonly Dictionary<string, HashSet<string>> _needs = [];
    private TelemetrySnapshot? _lastSnapshot;
    private DateTimeOffset _lastPublish;

    private static System.Text.Json.Nodes.JsonObject? ParseLayout(string line) =>
        System.Text.Json.Nodes.JsonNode.Parse(line) as System.Text.Json.Nodes.JsonObject;

    /// <summary>Builds the full layout and, when the compact panel is on, the compact one, and sends each phone the one it can draw.</summary>
    private void SetLayout(bool gaming)
    {
        var line = BuildLayout(gaming);
        var compactLine = _preferences.Compact ? BuildLayout(gaming, true) : null;
        lock (_needs)
        {
            _layout = ParseLayout(line);
            _compactLayout = compactLine is null ? null : ParseLayout(compactLine);
            _needs.Clear();
        }
        _server.SetLayouts(line, compactLine);
    }

    /// <summary>The ids a screen needs, or null (everything) before a layout exists.</summary>
    private IReadOnlySet<string>? NeededForView(string view)
    {
        lock (_needs)
        {
            if (_layout is null) return null;
            if (!_needs.TryGetValue(view, out var needed))
            {
                // Phones on an older app keep the full layout, so while compact is on both layouts' readings are sent.
                needed = PanelFeed.NeededIds(_layout, view);
                if (_compactLayout is not null) needed.UnionWith(PanelFeed.NeededIds(_compactLayout, view));
                _needs[view] = needed;
            }
            return needed;
        }
    }

    /// <summary>True when any screen in use needs a reading whose id starts with <paramref name="prefix"/>.</summary>
    private bool AnyScreenNeeds(string prefix) =>
        _server.Views.Any(view => NeededForView(view) is not { } needed || needed.Any(id => id.StartsWith(prefix, StringComparison.Ordinal)));

    /// <summary>A panel changed screen: send it the readings of that screen straight away, not at the next sample.</summary>
    private void OnViewChanged(int client, string view)
    {
        if (_lastSnapshot is not { } snapshot) return;
        var system = _systemSample;
        var readings = system is null ? new Dictionary<string, double>() : new Dictionary<string, double>(system.Readings);
        if (_gaming) AddGameReadings(snapshot, readings);
        _server.SendToClient(client, PanelFeed.Values(snapshot, _lastPublish, readings, TextFor(), NeededForView(view), system?.Disks));
    }

    // ---- Panel controls: which sections show, and how bright the phones are -----------------------

    public PanelFeatures Features => _features;

    /// <summary>Phones that are showing the panel right now. Controls only matter while there are some.</summary>
    public int PhonesShowing => _server.Clients.Count(client => client.Serial.Length > 0);

    /// <summary>The brightness every phone starts with unless it has its own, or null for the phone's own setting.</summary>
    public double? DefaultBrightness => _preferences.DefaultBrightness;

    public void SetFeature(string key, bool enabled)
    {
        _features = _features.With(key, enabled);
        _preferences = _preferences with { DisabledFeatures = [.. _features.Disabled] };
        _preferences.Save();
        SetLayout(_gaming);
        RaiseChanged();
    }

    /// <summary>Sets one phone's brightness from 0.05 to 1, or null to follow the phone's own setting.</summary>
    public void SetBrightness(PhonePanel panel, double? level)
    {
        level = Clamp(level);
        var map = new Dictionary<string, double>(_preferences.Brightness);
        if (level is { } value) map[panel.Identity] = value;
        else map.Remove(panel.Identity);
        _preferences = _preferences with { Brightness = map };
        _preferences.Save();
        _server.SendTo(panel.Serials, PanelFeed.Command("brightness", level ?? -1));
        RaiseChanged();
    }

    /// <summary>Sets the brightness of every phone, now and for phones that connect later.</summary>
    public void SetBrightnessAll(double? level)
    {
        level = Clamp(level);
        var map = new Dictionary<string, double>();
        if (level is { } value)
            foreach (var panel in Panels) map[panel.Identity] = value;
        _preferences = _preferences with { DefaultBrightness = level, Brightness = map };
        _preferences.Save();
        _server.Broadcast(PanelFeed.Command("brightness", level ?? -1));
        RaiseChanged();
    }

    private static double? Clamp(double? level) => level is { } value ? Math.Clamp(value, 0.05, 1.0) : null;

    private double? BrightnessFor(string identity) =>
        _preferences.Brightness.TryGetValue(identity, out var level) ? level : null;

    /// <summary>
    /// A phone that just connected keeps its own brightness: the panel is told to follow the phone's setting, and
    /// the slider takes the phone's current value. A level chosen earlier is dropped, so it never overrides the phone.
    /// </summary>
    private void ApplyBrightness()
    {
        var clients = _server.Clients;
        var cleared = false;
        lock (_brightnessSent)
        {
            _brightnessSent.RemoveWhere(id => clients.All(client => client.Id != id));
            foreach (var client in clients)
            {
                if (client.Serial.Length == 0 || !_brightnessSent.Add(client.Id)) continue;
                var identity = _tracks.TryGetValue(client.Serial, out var track) && track.Identity is { } id ? id : client.Serial;
                if (_preferences.Brightness.ContainsKey(identity))
                {
                    var map = new Dictionary<string, double>(_preferences.Brightness);
                    map.Remove(identity);
                    _preferences = _preferences with { Brightness = map };
                    cleared = true;
                }
                _server.SendTo([client.Serial], PanelFeed.Command("brightness", -1));
                if (track is not null) track.BrightnessAt = DateTimeOffset.MinValue;
            }
        }
        if (cleared) _preferences.Save();
    }

    /// <summary>Raised on a background thread whenever the phone list or a phone's state changes.</summary>
    public event EventHandler? Changed;

    public string Status { get; private set; } = "Starting…";
    /// <summary>Another CPUSTATS was started and asked this one to show its window instead.</summary>
    public event EventHandler? ShowRequested;

    /// <summary>Another CPUSTATS asked this one to quit so it can take over the phone link.</summary>
    public event EventHandler? HandoverRequested;

    /// <summary>Whether the panel port is taken by another program.</summary>
    public bool PortBusy => _loop is null && _server.PortInUse;
    public int Port => _server.Port;
    /// <summary>Whether adb and the phone link are working, for the status light.</summary>
    public LinkHealth Health { get; private set; } = LinkHealth.Waiting;
    public IReadOnlyList<string> WifiEndpoints => _preferences.WifiEndpoints;

    public IReadOnlyList<PhonePanel> Panels
    {
        get
        {
            var clients = _server.Clients;
            return _devices
                .GroupBy(device => _tracks.TryGetValue(device.Serial, out var track) && track.Identity is { } identity ? identity : device.Serial)
                .Select(group =>
                {
                    var serials = group.Select(device => device.Serial).ToArray();
                    var best = group.FirstOrDefault(device => device.Ready) ?? group.First();
                    var client = clients.FirstOrDefault(info => serials.Contains(info.Serial));
                    var name = client is { Model.Length: > 0 } ? $"{client.Manufacturer} {client.Model}".Trim()
                        : best.Model ?? best.Serial;
                    _notes.TryGetValue(group.Key, out var note);
                    return new PhonePanel(group.Key, name, serials, group.Any(device => !device.Wireless),
                        group.Any(device => device.Wireless), best.State, client, note, BrightnessFor(group.Key),
                        !_preferences.DisabledPhones.Contains(group.Key),
                        serials.Select(serial => _tracks.TryGetValue(serial, out var found) ? found.SystemBrightness : null).FirstOrDefault(level => level.HasValue));
                })
                .OrderBy(panel => panel.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
    }

    public void Start()
    {
        if (_loop is not null) return;
        if (!_server.Start())
        {
            Status = $"Rigbeat is off: {_server.StartError}";
            Health = LinkHealth.Off;
            RaiseChanged();
            return;
        }
        Log("INFO", "rigbeat", $"Phone panels ready on port {_server.Port}");
        _metricsLoop = Task.Run(() => SampleSystemAsync(_shutdown.Token));
        _idleLoop = Task.Run(() => IdleLoopAsync(_shutdown.Token));
        _loop = Task.Run(() => RunAsync(_shutdown.Token));
    }

    public void Publish(TelemetrySnapshot snapshot)
    {
        var now = DateTimeOffset.Now;
        _lastSnapshot = snapshot;
        _lastPublish = now;
        var system = _systemSample;
        var readings = system is null ? new Dictionary<string, double>() : new Dictionary<string, double>(system.Readings);
        UpdateGame(snapshot, readings);
        var text = TextFor();
        if (_server.Views.Count > 0)
            _server.PublishValues(view => PanelFeed.Values(snapshot, now, readings, text, NeededForView(view), system?.Disks));
        foreach (var alert in _alerts.Evaluate(snapshot, now))
            _server.PublishLog(PanelFeed.Log(alert));
    }

    private Dictionary<string, string> TextFor()
    {
        var text = new Dictionary<string, string>(_system.Text);
        if (_gaming && _gameName is not null) text["game.name"] = _gameName;
        return text;
    }

    /// <summary>
    /// Decides whether a game is running: a fullscreen program in front that the sensor service sees presenting frames.
    /// The layout gains an FPS row after three seconds of that, and loses it five seconds after the game goes.
    /// </summary>
    private void UpdateGame(TelemetrySnapshot snapshot, Dictionary<string, double> readings)
    {
        GameInfo? game = null;
        if (PhonesShowing > 0 && snapshot.Metrics is { } available && (GameProbe is { } probe ? probe() : _gameDetector.Detect()) is { } candidate && available.ContainsKey($"fps.{candidate.Pid}"))
            game = candidate;

        if (game is { } current)
        {
            _gameMissed = 0;
            _gameName = current.Name;
            _gamePid = current.Pid;
            _gamePath = current.Path;
            _gameWindow = current.Window;
            AddGameReadings(snapshot, readings);
            if (!_gaming && ++_gameSeen >= 3) SetGaming(true);
        }
        else
        {
            _gameSeen = 0;
            if (_gaming && ++_gameMissed >= 5) SetGaming(false);
        }
    }

    private int _gamePid;
    private string? _gamePath;
    private nint _gameWindow;

    private void AddGameReadings(TelemetrySnapshot snapshot, Dictionary<string, double> readings)
    {
        if (snapshot.Metrics is not { } metrics || !metrics.TryGetValue($"fps.{_gamePid}", out var fps)) return;
        readings["fps"] = fps;
        readings["frametime"] = fps > 0 ? 1000.0 / fps : 0;
        if (metrics.TryGetValue($"fps.low.{_gamePid}", out var low)) readings["fps.low"] = low;
        if (metrics.TryGetValue($"fps.avg.{_gamePid}", out var average)) readings["fps.avg"] = average;
    }

    private void SetGaming(bool gaming)
    {
        _gaming = gaming;
        SetLayout(gaming);
        _server.PublishGame(gaming
            ? PanelFeed.Game(_gameName, _apps.Icon(_gamePath, 96, _gameWindow))
            : PanelFeed.Game(null, null));
        _server.PublishLog(PanelFeed.Log(new LogEntry(DateTimeOffset.Now, "INFO", "game", gaming ? $"{_gameName} detected, showing FPS" : "Game closed")));
    }

    private void Log(string level, string source, string message) =>
        _server.PublishLog(PanelFeed.Log(new LogEntry(DateTimeOffset.Now, level, source, message)));

    private readonly AppActivity _apps = new();
    private int _appTick;
    private string? _topApp;

    private void PublishApps()
    {
        try
        {
            var top = _apps.Sample(PanelFeed.AppsLimit);
            var leader = top.FirstOrDefault();
            if (leader is not null && PanelFeed.TopAppLog(_topApp, leader, DateTimeOffset.Now) is { } entry)
            {
                _server.PublishLog(PanelFeed.Log(entry));
                _topApp = leader.Name;
            }
            // Keep the ranking payload small. Apps below the first twelve use initials.
            var withIcons = top.Select((app, index) => (app, index < 12 ? _apps.ProcessIcon(app.IconPid) : null)).ToArray();
            _server.PublishApps(PanelFeed.Apps(withIcons.Take(5)), PanelFeed.Apps(withIcons));
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Samples system and app activity off the UI thread.</summary>
    private async Task SampleSystemAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            // Only measure what the screens in use show: nothing at all while no phone is showing the panel.
            if (_server.Views.Count > 0)
            {
                try
                {
                    var readings = _system.Sample(cores: AnyScreenNeeds("cpu.core"), drives: AnyScreenNeeds("drive."),
                        extras: AnyScreenNeeds("net.ping"), gpuMemory: AnyScreenNeeds("gpu.vram") || AnyScreenNeeds("gpu.mem"),
                        gpuEngines: AnyScreenNeeds("gpu.eng"));
                    _systemSample = new SystemSample(readings, _system.PhysicalDisks);
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
                if (_features.Enabled(PanelFeatures.Apps) && _server.Views.Any(view => NeededForView(view) is not { } needed || needed.Contains("@apps") || needed.Contains(PanelFeed.AppsDetails) || needed.Contains("@log")) && ++_appTick % 2 == 0)
                    PublishApps();
            }
            try { await Task.Delay(1000, cancellation); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunAsync(CancellationToken cancellation)
    {
        if (!_adb.Available)
        {
            Status = "Install Android platform-tools (adb) to use Rigbeat.";
            Health = LinkHealth.Off;
            RaiseChanged();
            return;
        }
        if (!await _adb.StartServerAsync(cancellation))
        {
            Status = "adb could not start. Close other Android tools and restart CPUSTATS.";
            Health = LinkHealth.Off;
            RaiseChanged();
        }

        while (!cancellation.IsCancellationRequested)
        {
            try { await PollAsync(cancellation); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
            catch (Exception error) { Status = $"Rigbeat: {error.Message}"; RaiseChanged(); }
            try { await Task.Delay(PollInterval, cancellation); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task PollAsync(CancellationToken cancellation)
    {
        var listing = await _adb.RunAsync(null, cancellation, "devices", "-l");
        if (!listing.Ok)
        {
            Status = $"adb: {listing.Message}";
            Health = LinkHealth.Off;
            RaiseChanged();
            return;
        }

        var devices = Adb.ParseDevices(listing.Output);
        // Windows can see a phone on USB while a long-running adb server lists nothing, for example after an
        // update or a driver change. Restart the server, but not more than once every two minutes.
        if (devices.All(device => device.Wireless) && DateTimeOffset.Now - _lastServerRestart >= ServerRestartInterval
            && await Adb.UsbAdbInterfacePresentAsync(cancellation))
        {
            _lastServerRestart = DateTimeOffset.Now;
            if (await _adb.RestartServerAsync(cancellation))
            {
                listing = await _adb.RunAsync(null, cancellation, "devices", "-l");
                if (listing.Ok) devices = Adb.ParseDevices(listing.Output);
            }
        }
        _devices = devices;
        foreach (var gone in _tracks.Keys.Where(serial => devices.All(device => device.Serial != serial || !device.Ready)))
            _tracks.TryRemove(gone, out _);

        // Learn which physical phone each transport belongs to, so a phone on USB and Wi-Fi is one panel.
        var ready = devices.Where(device => device.Ready).ToArray();
        await Task.WhenAll(ready
            .Select(device => (device, track: _tracks.GetOrAdd(device.Serial, _ => new DeviceTrack())))
            .Where(item => item.track.Identity is null && !item.track.Busy)
            .Select(item => Guarded(item.track, () => IdentifyAsync(item.device, item.track, cancellation))));

        // Drive each phone through one transport, USB first. The other takes over if USB is unplugged.
        var work = new List<Task>();
        foreach (var group in ready.GroupBy(device => _tracks[device.Serial].Identity ?? device.Serial))
        {
            var primary = group.OrderBy(device => device.Wireless).First();
            foreach (var other in group.Where(device => device != primary))
                _tracks[other.Serial].Provisioned = false;
            var track = _tracks[primary.Serial];
            if (!track.Busy && DateTimeOffset.Now - track.BrightnessAt >= TimeSpan.FromSeconds(10) && BrightnessFor(group.Key) is null)
                work.Add(ReadSystemBrightnessAsync(primary.Serial, track, cancellation));
            if (track.Busy || _paused || _preferences.DisabledPhones.Contains(group.Key)) continue;
            if (!track.Provisioned)
                work.Add(Guarded(track, () => ProvisionAsync(primary, track, cancellation)));
            else if (NeedsRelaunch(primary.Serial, track))
                work.Add(Guarded(track, () => LaunchAsync(primary, track, cancellation)));
        }

        if (DateTimeOffset.Now - _lastWifiAttempt >= WifiRetryInterval)
        {
            _lastWifiAttempt = DateTimeOffset.Now;
            foreach (var endpoint in _preferences.WifiEndpoints.Where(endpoint => devices.All(device => device.Serial != endpoint)))
                work.Add(_adb.RunAsync(null, new[] { "connect", endpoint }, TimeSpan.FromSeconds(6), cancellation));
        }

        if (work.Count > 0) await Task.WhenAll(work);
        var waiting = devices.Count(device => device.State == "unauthorized");
        var panels = Panels;
        var showing = panels.Count(panel => panel.Enabled && panel.Showing);
        var enabled = panels.Count(panel => panel.Enabled);
        Status = (panels.Count, waiting) switch
        {
            (0, _) => "No phones connected. Connect a phone with USB debugging on, or add one over Wi-Fi.",
            (_, > 0) => "Allow USB debugging on the phone screen to continue.",
            _ when _paused => "Phones paused while the PC is idle. They wake when you use the PC.",
            _ => $"{showing} of {enabled} enabled phone{(enabled == 1 ? "" : "s")} showing the panel.",
        };
        Health = panels.Count == 0 || waiting > 0 ? LinkHealth.Waiting : LinkHealth.Ok;
        AnnouncePhones(panels);
        // Listeners compare what they show, so raising on every poll is cheap and never misses a change.
        RaiseChanged();
    }

    private void AnnouncePhones(IReadOnlyList<PhonePanel> panels)
    {
        var present = panels.Where(panel => panel.Ready).ToDictionary(panel => panel.Identity);
        foreach (var (identity, panel) in present.Where(pair => !_seenPhones.Contains(pair.Key)))
            Log("INFO", "adb", $"{panel.Name} connected ({(panel.Wifi && !panel.Usb ? "Wi-Fi" : "USB")})");
        foreach (var identity in _seenPhones.Where(identity => !present.ContainsKey(identity)))
            Log("WARN", "adb", "A phone disconnected");
        _seenPhones = [.. present.Keys];
    }

    private async Task IdentifyAsync(AdbDevice device, DeviceTrack track, CancellationToken cancellation)
    {
        var result = await _adb.RunAsync(device.Serial, cancellation, "shell", "getprop", "ro.serialno");
        track.Identity = result.Ok && result.Output.Trim() is { Length: > 0 } id ? id : device.Serial;
        await ReadSystemBrightnessAsync(device.Serial, track, cancellation);
    }

    /// <summary>Reads the phone's current screen brightness, so the slider starts where the phone is.</summary>
    private async Task ReadSystemBrightnessAsync(string serial, DeviceTrack track, CancellationToken cancellation)
    {
        track.BrightnessAt = DateTimeOffset.Now;
        double? level = null;
        var modern = await _adb.RunAsync(serial, cancellation, "shell", "settings", "get", "system", "screen_brightness_float");
        if (modern.Ok && double.TryParse(modern.Output.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var fraction) && fraction is >= 0 and <= 1)
            level = fraction;
        else
        {
            var legacy = await _adb.RunAsync(serial, cancellation, "shell", "settings", "get", "system", "screen_brightness");
            if (legacy.Ok && int.TryParse(legacy.Output.Trim(), out var raw) && raw >= 0) level = raw / 255.0;
        }
        if (level is not { } found) return;
        found = Math.Clamp(found, 0.05, 1.0);
        if (track.SystemBrightness is { } before && Math.Abs(before - found) < 0.005) return;
        track.SystemBrightnessBox = found;
        RaiseChanged();
    }

    private bool NeedsRelaunch(string serial, DeviceTrack track)
    {
        // A panel that stopped (closed, crashed or replaced by another app) is brought back to the front.
        var identity = track.Identity ?? serial;
        var showing = _server.Clients.Any(client => client.Serial == serial ||
            (_tracks.TryGetValue(client.Serial, out var other) && other.Identity == identity));
        if (showing)
        {
            track.LastSeenShowing = DateTimeOffset.Now;
            return false;
        }
        var now = DateTimeOffset.Now;
        return now - track.LastSeenShowing >= RelaunchAfter && now - track.LastLaunch >= RelaunchInterval;
    }

    private async Task Guarded(DeviceTrack track, Func<Task> action)
    {
        await track.OperationGate.WaitAsync();
        track.Busy = true;
        try
        {
            await _adbGate.WaitAsync();
            try { await action(); }
            catch (OperationCanceledException) { }
            finally { _adbGate.Release(); }
        }
        finally
        {
            track.Busy = false;
            track.OperationGate.Release();
        }
    }

    private async Task ProvisionAsync(AdbDevice device, DeviceTrack track, CancellationToken cancellation)
    {
        // An earlier build forced the screen on while plugged in; the panel now manages that itself.
        await _adb.RunAsync(device.Serial, cancellation, "shell", "svc", "power", "stayon", "false");
        var serial = device.Serial;
        var installed = await InstalledVersionAsync(serial, cancellation);
        var bundled = BundledApk();
        if (bundled is not null && (installed is null || bundled.Value.Version is { } version && version > installed))
        {
            Note(track, "Installing the panel app…");
            var install = await _adb.RunAsync(serial, new[] { "install", "-r", bundled.Value.Path }, TimeSpan.FromMinutes(2), cancellation);
            if (!install.Ok || !install.Output.Contains("Success", StringComparison.Ordinal))
            {
                Note(track, $"Couldn't install the panel app: {install.Message}");
                track.Provisioned = true; // Don't retry every poll; reconnecting the phone retries.
                return;
            }
        }
        else if (installed is null)
        {
            Note(track, "Install the Rigbeat panel app on this phone.");
            track.Provisioned = true;
            return;
        }

        await LaunchAsync(device, track, cancellation);
        track.Provisioned = true;
    }

    private async Task LaunchAsync(AdbDevice device, DeviceTrack track, CancellationToken cancellation)
    {
        if (_preferences.DisabledPhones.Contains(track.Identity ?? device.Serial)) return;
        var serial = device.Serial;
        track.LastLaunch = DateTimeOffset.Now;
        var port = _server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var reverse = await _adb.RunAsync(serial, cancellation, "reverse", $"tcp:{port}", $"tcp:{port}");
        if (!reverse.Ok)
        {
            Note(track, $"Couldn't open the stream to the phone: {reverse.Message}");
            return;
        }
        if (_preferences.DisabledPhones.Contains(track.Identity ?? serial)) return;
        await _adb.RunAsync(serial, cancellation, "shell", "input", "keyevent", "KEYCODE_WAKEUP");
        var start = await _adb.RunAsync(serial, cancellation, "shell", "am", "start", "-n", Activity,
            "--es", "rigbeat.serial", serial, "--ei", "rigbeat.port", port);
        Note(track, start.Ok && !start.Output.Contains("Error", StringComparison.Ordinal) ? null : $"Couldn't open the panel: {start.Message}");
    }

    private async Task<int?> InstalledVersionAsync(string serial, CancellationToken cancellation)
    {
        var path = await _adb.RunAsync(serial, cancellation, "shell", "pm", "path", Package);
        if (!path.Output.Contains("package:", StringComparison.Ordinal)) return null;
        var dump = await _adb.RunAsync(serial, cancellation, "shell", "dumpsys", "package", Package);
        return Adb.ParseVersionCode(dump.Output) ?? 0;
    }

    /// <summary>The panel APK shipped with CPUSTATS, and its versionCode from the sidecar file.</summary>
    private static (string Path, int? Version)? BundledApk()
    {
        foreach (var directory in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "phone"),
            // <prefix>/share beside <prefix>/bin: Flatpak (/app), AppImage and packages.
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "share", "cpustats", "phone")),
            "/usr/share/cpustats/phone",
        })
        {
            var apk = Path.Combine(directory, "rigbeat-panel.apk");
            if (!File.Exists(apk)) continue;
            int? version = null;
            try
            {
                if (int.TryParse(File.ReadAllText(apk + ".version").Trim(), out var code)) version = code;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return (apk, version);
        }
        return null;
    }

    // ---- Actions from the window and tray ---------------------------------------------------

    public Task RelaunchAllAsync() => ForEachReady(Panels.Where(panel => panel.Enabled), (device, track, token) => LaunchAsync(device, track, token));

    public Task RelaunchAsync(PhonePanel panel) => panel.Enabled
        ? ForEachReady([panel], (device, track, token) => LaunchAsync(device, track, token))
        : Task.CompletedTask;

    public async Task SetPhoneEnabledAsync(PhonePanel panel, bool enabled)
    {
        if (panel.Enabled == enabled) return;
        _notes.TryRemove(panel.Identity, out _);
        _preferences = _preferences with
        {
            DisabledPhones = enabled
                ? _preferences.DisabledPhones.Where(id => id != panel.Identity).ToArray()
                : [.. _preferences.DisabledPhones.Append(panel.Identity).Distinct()],
        };
        if (!_preferences.Save()) SetNote(panel, "The phone setting could not be saved. It may reset when CPUSTATS restarts.");
        RaiseChanged();

        if (enabled)
        {
            await ForEachReady([panel], async (device, track, token) =>
            {
                track.Provisioned = false;
                await ProvisionAsync(device, track, token);
            });
        }
        else
        {
            await ForEachReady([panel], async (device, _, token) =>
            {
                var result = await _adb.RunAsync(device.Serial, token, "shell", "am", "force-stop", Package);
                if (!result.Ok) SetNote(panel, $"Couldn't close the panel: {result.Message}");
            });
        }
    }

    public void Identify(PhonePanel panel) => _server.SendTo(panel.Serials, PanelFeed.Command("identify"));

    public void IdentifyAll() => _server.Broadcast(PanelFeed.Command("identify"));

    /// <summary>Makes the panel device owner and locks the phone into it. Needs a phone without accounts.</summary>
    public async Task<string> LockKioskAsync(PhonePanel panel)
    {
        var serial = ReadySerial(panel);
        if (serial is null) return "The phone isn't ready.";
        var token = _shutdown.Token;
        if (!panel.Kiosk)
        {
            var owner = await _adb.RunAsync(serial, token, "shell", "dpm", "set-device-owner", AdminReceiver);
            var text = (owner.Output + owner.Error).Trim();
            if (!text.Contains("Success", StringComparison.OrdinalIgnoreCase) && !text.Contains("already", StringComparison.OrdinalIgnoreCase))
                return SetNote(panel, KioskError(text));
        }
        await _adb.RunAsync(serial, token, "shell", "am", "broadcast", "-a", "com.rigbeat.panel.action.KIOSK", "-n", ControlReceiver);
        await RelaunchAsync(panel);
        return SetNote(panel, "Locked as a sensor panel.");
    }

    /// <summary>Leaves kiosk mode and gives up device owner, returning the phone to normal use.</summary>
    public async Task<string> ReleaseKioskAsync(PhonePanel panel)
    {
        var serial = ReadySerial(panel);
        if (serial is null) return "The phone isn't ready.";
        var result = await _adb.RunAsync(serial, _shutdown.Token, "shell", "am", "broadcast", "-a", "com.rigbeat.panel.action.RELEASE", "-n", ControlReceiver);
        return SetNote(panel, result.Ok ? "Released. The phone works normally again." : $"Couldn't release: {result.Message}");
    }

    /// <summary>Switches a USB phone to Wi-Fi debugging and remembers it, so it keeps working unplugged.</summary>
    public async Task<string> UseWifiAsync(PhonePanel panel)
    {
        var serial = panel.Serials.FirstOrDefault(serial => !Adb.IsWireless(serial) && _devices.Any(device => device.Serial == serial && device.Ready));
        if (serial is null) return SetNote(panel, "Connect the phone with USB first.");
        var token = _shutdown.Token;
        var address = Adb.ParseWifiAddress((await _adb.RunAsync(serial, token, "shell", "ip", "-f", "inet", "addr", "show", "wlan0")).Output);
        if (address is null) return SetNote(panel, "Connect the phone to Wi-Fi first.");
        var tcpip = await _adb.RunAsync(serial, token, "tcpip", "5555");
        if (!tcpip.Ok) return SetNote(panel, $"Couldn't turn on Wi-Fi debugging: {tcpip.Message}");
        await Task.Delay(TimeSpan.FromSeconds(2), token);
        var endpoint = $"{address}:5555";
        Remember(endpoint);
        var connect = await _adb.RunAsync(null, new[] { "connect", endpoint }, TimeSpan.FromSeconds(8), token);
        return SetNote(panel, connect.Output.Contains("connected", StringComparison.Ordinal)
            ? $"Also on Wi-Fi at {endpoint}. It stays connected after you unplug it, until the phone restarts."
            : $"Wi-Fi debugging is on at {endpoint}; CPUSTATS will keep trying to connect.");
    }

    /// <summary>Pairs (Android 11+ wireless debugging) if a code is given, then connects and remembers the phone.</summary>
    public async Task<string> AddWifiAsync(string endpoint, string? pairingEndpoint, string? code)
    {
        endpoint = endpoint.Trim();
        if (!Adb.IsEndpoint(endpoint)) return "Enter the address as IP:port, for example 192.168.1.20:5555.";
        var token = _shutdown.Token;
        if (!string.IsNullOrWhiteSpace(code))
        {
            var pairAt = string.IsNullOrWhiteSpace(pairingEndpoint) ? endpoint : pairingEndpoint.Trim();
            if (!Adb.IsEndpoint(pairAt)) return "Enter the pairing address as IP:port.";
            var pair = await _adb.RunAsync(null, new[] { "pair", pairAt, code.Trim() }, TimeSpan.FromSeconds(20), token);
            if (!pair.Output.Contains("Successfully paired", StringComparison.Ordinal))
                return $"Pairing failed: {pair.Message}";
        }
        Remember(endpoint);
        var connect = await _adb.RunAsync(null, new[] { "connect", endpoint }, TimeSpan.FromSeconds(8), token);
        RaiseChanged();
        return connect.Output.Contains("connected", StringComparison.Ordinal)
            ? $"Connected to {endpoint}."
            : $"Saved {endpoint}. CPUSTATS will keep trying: {connect.Message}";
    }

    public async Task ForgetWifiAsync(string endpoint)
    {
        _preferences = _preferences with { WifiEndpoints = _preferences.WifiEndpoints.Where(item => item != endpoint).ToArray() };
        _preferences.Save();
        await _adb.RunAsync(null, _shutdown.Token, "disconnect", endpoint);
        RaiseChanged();
    }

    private void Remember(string endpoint)
    {
        if (_preferences.WifiEndpoints.Contains(endpoint)) return;
        _preferences = _preferences with { WifiEndpoints = [.. _preferences.WifiEndpoints, endpoint] };
        _preferences.Save();
    }

    private static string KioskError(string text) => text switch
    {
        _ when text.Contains("accounts", StringComparison.OrdinalIgnoreCase) =>
            "Remove every account from the phone (Settings → Accounts), or factory reset it, then try again.",
        _ when text.Contains("already", StringComparison.OrdinalIgnoreCase) || text.Contains("device owner", StringComparison.OrdinalIgnoreCase)
            && text.Contains("exists", StringComparison.OrdinalIgnoreCase) => "Another app already manages this phone.",
        _ when text.Contains("several users", StringComparison.OrdinalIgnoreCase) || text.Contains("multiple users", StringComparison.OrdinalIgnoreCase) =>
            "Remove extra users and guest profiles from the phone, then try again.",
        _ => $"Couldn't lock the phone: {text}",
    };

    private async Task ForEachReady(IEnumerable<PhonePanel> panels, Func<AdbDevice, DeviceTrack, CancellationToken, Task> action)
    {
        var token = _shutdown.Token;
        foreach (var panel in panels)
        {
            var device = _devices.Where(device => device.Ready && panel.Serials.Contains(device.Serial))
                .OrderBy(device => device.Wireless).FirstOrDefault();
            if (device is null || !_tracks.TryGetValue(device.Serial, out var track)) continue;
            await Guarded(track, () => action(device, track, token));
        }
        RaiseChanged();
    }

    private string? ReadySerial(PhonePanel panel) =>
        _devices.Where(device => device.Ready && panel.Serials.Contains(device.Serial))
            .OrderBy(device => device.Wireless).Select(device => device.Serial).FirstOrDefault();

    private string SetNote(PhonePanel panel, string note)
    {
        _notes[panel.Identity] = note;
        RaiseChanged();
        return note;
    }

    private void Note(DeviceTrack track, string? note)
    {
        var key = track.Identity ?? "";
        if (note is null) _notes.TryRemove(key, out _);
        else _notes[key] = note;
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _shutdown.Cancel();
        try { Task.WaitAll([_loop ?? Task.CompletedTask, _metricsLoop ?? Task.CompletedTask, _idleLoop ?? Task.CompletedTask], TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { }
        _system.Dispose();
        _server.Dispose();
        _shutdown.Dispose();
    }

    private sealed class DeviceTrack
    {
        public readonly SemaphoreSlim OperationGate = new(1, 1);
        public volatile string? Identity;
        public volatile bool Provisioned, Busy;
        public DateTimeOffset LastLaunch = DateTimeOffset.MinValue;
        public DateTimeOffset LastSeenShowing = DateTimeOffset.Now;
        /// <summary>The phone's own screen brightness (0.05–1), read over adb, and when.</summary>
        public volatile object? SystemBrightnessBox;
        public double? SystemBrightness => SystemBrightnessBox as double?;
        public DateTimeOffset BrightnessAt = DateTimeOffset.MinValue;
    }
}

/// <summary>Phone settings kept beside the other CPUSTATS settings: Wi-Fi phones, hidden sections and brightness.</summary>
internal sealed record PhonePreferences
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CPUSTATS", "phones.json");

    public static string Location => FilePath;

    public string[] WifiEndpoints { get; init; } = [];
    public string[] DisabledPhones { get; init; } = [];
    public string[] DisabledFeatures { get; init; } = [];
    /// <summary>Brightness (0.05–1) by phone identity.</summary>
    public Dictionary<string, double> Brightness { get; init; } = [];
    public double? DefaultBrightness { get; init; }
    /// <summary>Pause the phones (screen off) while the PC is idle.</summary>
    public bool IdlePause { get; init; } = true;
    public int IdleMinutes { get; init; } = 5;
    /// <summary>Phones may send media keys, capture shortcuts and run the shortcuts below.</summary>
    public bool AllowMedia { get; init; } = true;
    /// <summary>Show the compact CPU, RAM and GPU panel instead of the full dashboard.</summary>
    public bool Compact { get; init; }
    /// <summary>Which compact design to show: <c>rings</c>, <c>rows</c> or <c>bold</c>.</summary>
    public string CompactDesign { get; init; } = PanelFeed.DesignRings;
    /// <summary>Use the light theme on the phones.</summary>
    public bool Light { get; init; }
    /// <summary>Style the layouts with the single accent colour; off keeps each section's own colours.</summary>
    public bool AccentOn { get; init; } = true;
    /// <summary>Accent colour for the whole panel (#RRGGBB); null keeps each layout's own colours.</summary>
    public string? Accent { get; init; }
    /// <summary>Only read from older files: the accent used to be a compact-only setting.</summary>
    public string? CompactAccent { get; init; }
    /// <summary>Phones may lock, restart and shut down this PC. Off until the user turns it on.</summary>
    public bool AllowPower { get; init; }
    /// <summary>Programs phones can start. Edited by hand in this file; null means the defaults.</summary>
    public List<PcShortcut>? Shortcuts { get; init; }

    public static List<PcShortcut> DefaultShortcuts() => OperatingSystem.IsWindows()
        ? [new("Task Manager", "taskmgr.exe"), new("File Explorer", "explorer.exe"), new("Calculator", "calc.exe"), new("Settings", "ms-settings:")]
        : [];

    public static PhonePreferences Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<PhonePreferences>(File.ReadAllText(FilePath)) is { } saved)
                return new()
                {
                    WifiEndpoints = saved.WifiEndpoints?.Where(Adb.IsEndpoint).Distinct().ToArray() ?? [],
                    DisabledPhones = saved.DisabledPhones?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray() ?? [],
                    DisabledFeatures = saved.DisabledFeatures?.Distinct().ToArray() ?? [],
                    Brightness = saved.Brightness?.Where(pair => pair.Value is >= 0.05 and <= 1).ToDictionary(pair => pair.Key, pair => pair.Value) ?? [],
                    DefaultBrightness = saved.DefaultBrightness is >= 0.05 and <= 1 ? saved.DefaultBrightness : null,
                    IdlePause = saved.IdlePause,
                    IdleMinutes = saved.IdleMinutes is >= 1 and <= 240 ? saved.IdleMinutes : 5,
                    AllowMedia = saved.AllowMedia,
                    Compact = saved.Compact,
                    Light = saved.Light,
                    AccentOn = saved.AccentOn,
                    CompactDesign = PanelFeed.Designs.Contains(saved.CompactDesign) ? saved.CompactDesign : PanelFeed.DesignRings,
                    Accent = PanelFeed.Accents.Any(accent => accent.Hex is not null && accent.Hex == (saved.Accent ?? saved.CompactAccent)) ? saved.Accent ?? saved.CompactAccent : null,
                    AllowPower = saved.AllowPower,
                    Shortcuts = saved.Shortcuts?.Where(item => !string.IsNullOrWhiteSpace(item.Label) && !string.IsNullOrWhiteSpace(item.File)).Take(12).ToList(),
                };
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new();
    }

    public bool Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this));
            File.Move(FilePath + ".tmp", FilePath, overwrite: true);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

/// <summary>State of adb and the phone link: <c>Off</c> adb is missing or failed, <c>Waiting</c> adb runs but no phone is ready, <c>Ok</c> phones are connected.</summary>
public enum LinkHealth { Off, Waiting, Ok }
