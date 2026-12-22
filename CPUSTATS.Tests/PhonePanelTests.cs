using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using CPUSTATS.Services;
using CPUSTATS.Services.Phones;
using Xunit;

namespace CPUSTATS.Tests;

public sealed class PhonePanelTests
{
    [Fact]
    public void ParsesUsbWirelessAndUnauthorizedDevices()
    {
        const string output = """
            * daemon not running; starting now at tcp:5037
            List of devices attached
            R58M123ABC             device usb:1-1 product:beyond1 model:SM_G973F device:beyond1 transport_id:1
            192.168.1.20:5555      device product:panther model:Pixel_7 device:panther transport_id:2
            adb-R58M-x._adb-tls-connect._tcp device product:p model:Pixel_8 transport_id:5
            XYZ987                 unauthorized usb:1-2 transport_id:4

            """;
        var devices = Adb.ParseDevices(output);
        Assert.Equal(4, devices.Count);
        Assert.Equal(new AdbDevice("R58M123ABC", "device", "SM G973F", false), devices[0]);
        Assert.True(devices[1].Wireless);
        Assert.True(devices[2].Wireless);
        Assert.False(devices[3].Ready);
        Assert.Equal("unauthorized", devices[3].State);
    }

    [Theory]
    [InlineData("192.168.1.20:5555", true)]
    [InlineData("phone.local:40123", true)]
    [InlineData("192.168.1.20", false)]
    [InlineData("a b:1", false)]
    [InlineData("1.2.3.4:5555; rm -rf", false)]
    public void ValidatesEndpoints(string endpoint, bool valid) => Assert.Equal(valid, Adb.IsEndpoint(endpoint));

    [Fact]
    public void ReadsWifiAddressAndVersionCode()
    {
        Assert.Equal("192.168.1.42", Adb.ParseWifiAddress("30: wlan0: <BROADCAST>\n    inet 192.168.1.42/24 brd 192.168.1.255 scope global wlan0"));
        Assert.Null(Adb.ParseWifiAddress("Device \"wlan0\" does not exist."));
        Assert.Equal(7, Adb.ParseVersionCode("    versionCode=7 minSdk=26 targetSdk=35"));
    }

    [Fact]
    public void ValuesUseGenericIdsAndBlankStaleReadings()
    {
        var sampled = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);
        var snapshot = new TelemetrySnapshot(48, 12, null, 3, 61) { SampledAt = sampled, CpuName = "Ryzen 7" };

        var fresh = JsonNode.Parse(PanelFeed.Values(snapshot, sampled.AddSeconds(1)))!;
        Assert.Equal("values", fresh["type"]!.GetValue<string>());
        Assert.Equal(48, fresh["v"]!["cpu.temp"]!.GetValue<int>());
        Assert.Null(fresh["v"]!["gpu.temp"]);
        Assert.Equal("Ryzen 7", fresh["s"]!["cpu.name"]!.GetValue<string>());

        var stale = JsonNode.Parse(PanelFeed.Values(snapshot, sampled.AddSeconds(30)))!;
        Assert.Null(stale["v"]!["cpu.temp"]);
    }

    [Fact]
    public void LayoutDrawsEveryValueAndStaysOnOneLine()
    {
        var line = PanelFeed.Layout("RIG", null, null, gaming: true);
        Assert.DoesNotContain('\n', line);
        var referenced = new HashSet<string>();
        void Collect(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, child) in obj)
                    {
                        if (key is "id" or "of" && child is JsonValue value) referenced.Add(value.GetValue<string>());
                        Collect(child);
                    }
                    break;
                case JsonArray array:
                    foreach (var child in array) Collect(child);
                    break;
            }
        }
        Collect(JsonNode.Parse(line));

        var values = JsonNode.Parse(PanelFeed.Values(new TelemetrySnapshot(1, 2, 3, 4, 5), DateTimeOffset.Now))!["v"]!.AsObject();
        Assert.Equal(PanelFeed.NumericIds.Order(), values.Select(pair => pair.Key).Order());
        // cpu.cores is only a count that sizes the core grid and net.ping is shown on the control screen; every other id is drawn somewhere.
        Assert.All(PanelFeed.NumericIds.Where(id => id is not ("cpu.cores" or "net.ping")), id => Assert.Contains(id, referenced));
        Assert.Equal("landscape", JsonNode.Parse(line)!["orientation"]!.GetValue<string>());
    }

    [Fact]
    public void CompactLayoutHasThreeGaugesInNeutralGreys()
    {
        var layout = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Compact: true)))!.AsObject();
        Assert.True(layout["compact"]!.GetValue<bool>());
        var tiles = layout["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()).Select(tile => tile!.AsObject()).ToList();
        Assert.Equal(["cpu.load", "ram.load", "gpu.load"], tiles.Select(tile => tile["id"]!.GetValue<string>()));
        Assert.All(tiles, tile => Assert.Equal("compact", tile["kind"]!.GetValue<string>()));
        Assert.Equal("#C8C8C8", layout["theme"]!["accent"]!.GetValue<string>());
        Assert.Null(layout["log"]);
        Assert.Null(layout["apps"]);

        var needed = PanelFeed.NeededIds(layout, "home");
        Assert.Contains("ram.cache", needed);
        Assert.Contains("cpu.power", needed);
        Assert.Contains("gpu.vram.total", needed);
    }

    [Fact]
    public void CompactLayoutUsesTheChosenAccentAndShowsFpsInGames()
    {
        var layout = JsonNode.Parse(PanelFeed.Layout("PC", gaming: true, options: new PanelOptions(Compact: true, Accent: "#FF7A1A")))!.AsObject();
        Assert.Equal("#FF7A1A", layout["theme"]!["accent"]!.GetValue<string>());
        var tiles = layout["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()).Select(tile => tile!["kind"]!.GetValue<string>());
        Assert.Contains("fps", tiles);
        // Anything that is not a plain #RRGGBB falls back to grey.
        var bad = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Compact: true, Accent: "red")))!;
        Assert.Equal("#C8C8C8", bad["theme"]!["accent"]!.GetValue<string>());
        Assert.Null(JsonNode.Parse(PanelFeed.Layout("PC"))!["compact"]);
    }

    [Theory]
    [InlineData("rings", "cpu.load,ram.load,gpu.load", "#1E1E1E")]
    [InlineData("rows", "cpu.load,gpu.load,ram.load", "#000000")]
    [InlineData("bold", "cpu.load,gpu.load,ram.load", "#111111")]
    [InlineData("nonsense", "cpu.load,ram.load,gpu.load", "#1E1E1E")]
    public void EachCompactDesignHasItsOwnOrderAndColours(string design, string order, string background)
    {
        var layout = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Compact: true, Design: design)))!.AsObject();
        var tiles = layout["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()).Select(tile => tile!["id"]!.GetValue<string>());
        Assert.Equal(order.Split(','), tiles);
        Assert.Equal(background, layout["theme"]!["background"]!.GetValue<string>());
        Assert.Equal(design is "rows" or "bold" ? design : "rings", layout["design"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, "#05070A", "#C8C8C8")]
    [InlineData(true, "#F4F6F8", "#3A3A3A")]
    public void OneThemeSwitchRestylesTheFullDashboard(bool light, string background, string accent)
    {
        var theme = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Light: light)))!["theme"]!;
        Assert.Equal(background, theme["background"]!.GetValue<string>());
        Assert.Equal(accent, theme["accent"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("rings", true, "#F2F2F2")]
    [InlineData("rows", true, "#FFFFFF")]
    [InlineData("bold", true, "#F6F2EA")]
    [InlineData("rows", false, "#000000")]
    public void EveryCompactDesignHasADarkAndALightTheme(string design, bool light, string background)
    {
        var layout = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Compact: true, Design: design, Light: light)))!;
        Assert.Equal(background, layout["theme"]!["background"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("#F2F2F2", true)]
    [InlineData("#101010", false)]
    public void AnAccentThatWouldVanishOnThePageIsAdjustedToStayVisible(string accent, bool light)
    {
        var shown = PanelFeed.AccentFor(accent, light);
        Assert.NotEqual(accent, shown);
        var theme = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Accent: accent, Light: light)))!["theme"]!;
        Assert.Equal(shown, theme["accent"]!.GetValue<string>());
        // A colour that already reads well is left alone.
        Assert.Equal("#FF7A1A", PanelFeed.AccentFor("#FF7A1A", false));
    }

    [Fact]
    public void WithTheAccentOffEverySectionKeepsItsOwnColours()
    {
        var compact = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Compact: true, Design: "bold", Accent: "#FF7A1A", Accented: false)))!;
        var colours = compact["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()).Select(tile => tile!["accent"]!.GetValue<string>()).ToList();
        Assert.Equal(3, colours.Distinct().Count());
        Assert.DoesNotContain("#FF7A1A", colours);

        var on = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Compact: true, Accent: "#FF7A1A")))!;
        Assert.All(on["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()), tile => Assert.Null(tile!["accent"]));

        // The full dashboard keeps the colours each of its cards has when the accent is off.
        var full = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Accent: "#FF7A1A", Accented: false)))!;
        Assert.True(full["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()).Select(tile => tile!["accent"]?.GetValue<string>()).Distinct().Count() > 1);
    }

    [Fact]
    public void TheAccentAlsoColoursTheFullDashboard()
    {
        var plain = JsonNode.Parse(PanelFeed.Layout("PC"))!.AsObject();
        var tinted = JsonNode.Parse(PanelFeed.Layout("PC", options: new PanelOptions(Accent: "#FF7A1A")))!.AsObject();
        Assert.Equal("#FF7A1A", tinted["theme"]!["accent"]!.GetValue<string>());
        Assert.Equal("#C8C8C8", plain["theme"]!["accent"]!.GetValue<string>());
        Assert.All(tinted["rows"]!.AsArray().SelectMany(row => row!["tiles"]!.AsArray()), tile => Assert.Equal("#FF7A1A", tile!["accent"]!.GetValue<string>()));
    }

    [Fact]
    public void ValuesCarryMetricsAndSystemReadings()
    {
        var sampled = DateTimeOffset.FromUnixTimeMilliseconds(5_000_000);
        var snapshot = new TelemetrySnapshot(50, 10, 40, 5, 60)
        {
            SampledAt = sampled,
            Metrics = new Dictionary<string, double> { ["cpu.clock"] = 5100, ["gpu.vram.used"] = 2.5 },
        };
        var system = new Dictionary<string, double> { ["net.rx"] = 1_000_000, ["sys.uptime"] = 90 };
        var message = JsonNode.Parse(PanelFeed.Values(snapshot, sampled.AddSeconds(1), system))!["v"]!;
        Assert.Equal(5100, message["cpu.clock"]!.GetValue<double>());
        Assert.Equal(2.5, message["gpu.vram.used"]!.GetValue<double>());
        Assert.Equal(1_000_000, message["net.rx"]!.GetValue<double>());
        Assert.Null(message["disk.read"]);
        Assert.Null(message["cpu.power"]);

        // Stale sensor readings go blank, but the PC's own counters still count.
        var stale = JsonNode.Parse(PanelFeed.Values(snapshot, sampled.AddSeconds(30), system))!["v"]!;
        Assert.Null(stale["cpu.clock"]);
        Assert.Equal(90, stale["sys.uptime"]!.GetValue<double>());
    }

    [Fact]
    public void AlertsRaiseOnceAndClearWithHysteresis()
    {
        var tracker = new AlertTracker();
        var now = DateTimeOffset.Now;
        TelemetrySnapshot At(int cpuTemp) => new(cpuTemp, 10, null, null, 40) { SampledAt = now };

        Assert.Empty(tracker.Evaluate(At(70), now));
        var raised = Assert.Single(tracker.Evaluate(At(88), now));
        Assert.Equal("WARN", raised.Level);
        Assert.Contains("CPU temperature 88°C", raised.Message);
        Assert.Empty(tracker.Evaluate(At(90), now));
        Assert.Empty(tracker.Evaluate(At(82), now));
        var cleared = Assert.Single(tracker.Evaluate(At(75), now));
        Assert.Equal("INFO", cleared.Level);
        Assert.Empty(tracker.Evaluate(At(40), now));
        Assert.Empty(tracker.Evaluate(new TelemetrySnapshot(99, 10, null, null, 40) { SampledAt = now.AddSeconds(-60) }, now));
    }

    [Fact]
    public async Task PanelsReceiveRecentLogLinesWhenTheyConnect()
    {
        using var server = new PanelServer(PanelFeed.Hello("RIG", "test"), PanelFeed.Layout("RIG"), port: 0);
        Assert.True(server.Start());
        server.PublishLog(PanelFeed.Log(new LogEntry(DateTimeOffset.FromUnixTimeMilliseconds(1000), "WARN", "cpu", "hot")));

        using var phone = new TcpClient();
        await phone.ConnectAsync("127.0.0.1", server.Port);
        var reader = new StreamReader(phone.GetStream(), Encoding.UTF8);
        Assert.Contains("\"hello\"", await ReadLine(reader));
        Assert.Contains("\"layout\"", await ReadLine(reader));
        var log = JsonNode.Parse(await ReadLine(reader))!;
        Assert.Equal("log", log["type"]!.GetValue<string>());
        Assert.Equal("hot", log["msg"]!.GetValue<string>());
        Assert.Equal(1000, log["t"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("1.5.14", true)]
    [InlineData("1.6.0", true)]
    [InlineData("1.5.13", false)]
    [InlineData("", false)]
    [InlineData("junk", false)]
    public void OnlyNewerAppsSupportTheCompactLayout(string app, bool expected) =>
        Assert.Equal(expected, new PanelClientInfo { Id = 1, App = app }.SupportsCompact);

    [Theory]
    [InlineData("1.5.14", "compact")]
    [InlineData("1.5.13", "full")]
    public async Task CompactLayoutGoesOnlyToPhonesThatCanDrawIt(string app, string expected)
    {
        var full = PanelFeed.Layout("RIG");
        var compact = PanelFeed.Layout("RIG", options: new PanelOptions(Compact: true));
        using var server = new PanelServer(PanelFeed.Hello("RIG", "test"), full, port: 0);
        server.SetLayouts(full, compact);
        Assert.True(server.Start());

        using var phone = new TcpClient();
        await phone.ConnectAsync("127.0.0.1", server.Port);
        var reader = new StreamReader(phone.GetStream(), Encoding.UTF8);
        var writer = new StreamWriter(phone.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
        Assert.Contains("\"hello\"", await ReadLine(reader));
        await writer.WriteLineAsync($$"""{"type":"hello","protocol":1,"serial":"abc","model":"x","manufacturer":"y","sdk":34,"app":"{{app}}","width":1,"height":1,"kiosk":"none"}""");
        var layout = JsonNode.Parse(await ReadLine(reader))!;
        Assert.Equal("layout", layout["type"]!.GetValue<string>());
        Assert.Equal(expected == "compact", layout["compact"]?.GetValue<bool>() == true);
    }

    [Fact]
    public void ReadsDiskCountersOfWholeDisksOnly()
    {
        const string text = """
               8       0 sda 100 0 2000 50 200 0 4000 60 0 90 110
               8       1 sda1 90 0 1800 40 150 0 3000 50 0 80 90
             259       0 nvme0n1 10 0 8 5 20 0 16 6 0 7 11
             259       1 nvme0n1p1 9 0 8 5 19 0 16 6 0 7 11
               7       0 loop0 5 0 10 1 0 0 0 0 0 1 1
            """;
        Assert.Equal((2008L * 512, 4016L * 512), SystemMetrics.ParseDiskStats(text));
        Assert.Null(SystemMetrics.ParseDiskStats("7 0 loop0 5 0 10 1 0 0 0 0 0 1 1"));
    }

    [Fact]
    public void DiskActiveTimeMeasuresBusyMillisecondsAndHandlesReset()
    {
        Assert.Equal(36.0, SystemMetrics.DiskActiveTime(10_000, 10_360, 1_000));
        Assert.Equal(100.0, SystemMetrics.DiskActiveTime(10_000, 11_050, 1_000));
        Assert.Equal(0.0, SystemMetrics.DiskActiveTime(10_000, 10_000, 1_000));
        Assert.Null(SystemMetrics.DiskActiveTime(10_000, 100, 1_000));
        Assert.Null(SystemMetrics.DiskActiveTime(10_000, 10_100, 0));
    }

    [Fact]
    public void DiskActivityStreamsOnHomeAndDiskDetail()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new TelemetrySnapshot(null, null, null, null, null);
        var disks = new PhysicalDiskSample(42, [new("0 C:", "Disk 0 (C:)", 37.5, 1234, null)]);
        var layout = SampleLayout();
        foreach (var view in new[] { "home", "detail:DISK" })
        {
            var message = System.Text.Json.Nodes.JsonNode.Parse(
                PanelFeed.Values(snapshot, now, only: PanelFeed.NeededIds(layout, view), disks: disks))!;
            Assert.Equal(42L, message["disks"]!["t"]!.GetValue<long>());
            var disk = message["disks"]!["items"]![0]!;
            Assert.Equal("0 C:", disk["id"]!.GetValue<string>());
            Assert.Equal(37.5, disk["active"]!.GetValue<double>());
            Assert.Equal(1234.0, disk["read"]!.GetValue<double>());
            Assert.Null(disk["write"]);
        }
        var cpu = PanelFeed.Values(snapshot, now, only: PanelFeed.NeededIds(layout, "detail:cpu.load"), disks: disks);
        Assert.Null(System.Text.Json.Nodes.JsonNode.Parse(cpu)!["disks"]);
    }

    [Fact]
    public void ClientInfoFollowsHelloAndStatus()
    {
        var info = new PanelClientInfo { Id = 1 }
            .Apply("""{"type":"hello","serial":"S1","model":"Pixel 7","manufacturer":"Google","kiosk":"none"}""")
            .Apply("""{"type":"status","battery":88,"charging":true,"batteryTemp":31.5,"kiosk":"device-owner"}""")
            .Apply("not json")
            .Apply("""{"type":"later"}""");
        Assert.Equal("S1", info.Serial);
        Assert.Equal("Pixel 7", info.Model);
        Assert.Equal(88, info.Battery);
        Assert.True(info.Charging);
        Assert.Equal(31.5, info.BatteryTemperature);
        Assert.Equal("device-owner", info.Kiosk);
    }

    [Fact]
    public async Task ServerStreamsToSeveralPanels()
    {
        using var server = new PanelServer(PanelFeed.Hello("RIG", "test"), PanelFeed.Layout("RIG"), port: 0);
        Assert.True(server.Start());

        using var first = new TcpClient();
        using var second = new TcpClient();
        await first.ConnectAsync("127.0.0.1", server.Port);
        await second.ConnectAsync("127.0.0.1", server.Port);
        var firstReader = new StreamReader(first.GetStream(), Encoding.UTF8);
        var secondReader = new StreamReader(second.GetStream(), Encoding.UTF8);

        Assert.Contains("\"hello\"", await ReadLine(firstReader));
        Assert.Contains("\"layout\"", await ReadLine(firstReader));
        Assert.Contains("\"hello\"", await ReadLine(secondReader));
        Assert.Contains("\"layout\"", await ReadLine(secondReader));

        var phone = new StreamWriter(first.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
        await phone.WriteLineAsync("""{"type":"hello","serial":"S1","model":"Pixel 7"}""");
        await WaitUntil(() => server.Clients.Any(client => client.Serial == "S1"));
        Assert.Equal(2, server.Clients.Count);

        server.PublishValues(PanelFeed.Values(new TelemetrySnapshot(50, 1, 2, 3, 4), DateTimeOffset.Now));
        Assert.Contains("\"cpu.temp\":50", await ReadLine(firstReader));
        Assert.Contains("\"cpu.temp\":50", await ReadLine(secondReader));

        Assert.Equal(1, server.SendTo(["S1"], PanelFeed.Command("identify")));
        Assert.Contains("identify", await ReadLine(firstReader));

        first.Close();
        await WaitUntil(() => server.Clients.Count == 1);
    }

    private static async Task<string> ReadLine(StreamReader reader)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await reader.ReadLineAsync(timeout.Token) ?? "";
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++) await Task.Delay(50);
        Assert.True(condition());
    }

    [Fact]
    public void LayoutOmitsSectionsTheUserSwitchedOff()
    {
        var features = PanelFeatures.All.With(PanelFeatures.Gpu, false).With(PanelFeatures.Log, false).With(PanelFeatures.Apps, false);
        var layout = System.Text.Json.Nodes.JsonNode.Parse(PanelFeed.Layout("PC", features))!.AsObject();
        var text = layout.ToJsonString();
        Assert.DoesNotContain("gpu.load", text);
        Assert.Contains("cpu.load", text);
        Assert.Null(layout["log"]);
        Assert.Null(layout["apps"]);
        Assert.Equal(3, System.Text.Json.Nodes.JsonNode.Parse(PanelFeed.Layout("PC"))!["apps"]!.GetValue<int>());
        Assert.DoesNotContain(PanelFeatures.Gpu, features.With(PanelFeatures.Gpu, true).Disabled);
    }

    [Fact]
    public void AppRankingCombinesProcessesBeforeApplyingTheLimit()
    {
        var apps = AppActivity.RankApps(
        [
            (100, "Other", 12, 20_000),
            (21, "Chrome", 8, 40_000),
            (44, "chrome", 5, 20_000),
            (45, "Chrome", null, null),
            (72, "Quiet", 0, 30_000),
            (73, "Quiet", 0, 15_000),
            (91, "Unknown", null, null),
        ], 4);
        Assert.Equal(["Chrome", "Other", "Quiet", "Unknown"], apps.Select(app => app.Name));
        Assert.Equal(new AppUsage("Chrome", 13, 60_000, 3, 21), apps[0]);
        Assert.Equal(new AppUsage("Quiet", 0, 45_000, 2, 72), apps[2]);
        Assert.Null(apps[3].Cpu);
        Assert.Null(apps[3].MemoryBytes);
    }

    [Fact]
    public void AppMessageCarriesCombinedMetricsAndQuietApps()
    {
        var apps = new (AppUsage App, string? Icon)[]
        {
            (new("Chrome", 12.34, 450_000_000, 5, 21), "AAAA"),
            (new("Quiet", 0, null, 2, 44), null),
        }.Concat(Enumerable.Range(50, 100).Select(pid => (new AppUsage($"Background {pid}", null, null, 1, pid), (string?)null)));
        var message = System.Text.Json.Nodes.JsonNode.Parse(PanelFeed.Apps(apps))!.AsObject();
        Assert.Equal("apps", message["type"]!.GetValue<string>());
        var items = message["items"]!.AsArray();
        Assert.Equal(64, items.Count);
        Assert.Equal("Chrome", items[0]!["name"]!.GetValue<string>());
        Assert.Equal(5, items[0]!["processCount"]!.GetValue<int>());
        Assert.Equal(2, items[1]!["processCount"]!.GetValue<int>());
        Assert.Equal(12.3, items[0]!["cpu"]!.GetValue<double>());
        Assert.Equal(0, items[1]!["cpu"]!.GetValue<double>());
        Assert.Null(items[2]!["cpu"]);
        Assert.Equal(450_000_000L, items[0]!["memoryBytes"]!.GetValue<long>());
        Assert.Equal("AAAA", items[0]!["icon"]!.GetValue<string>());
        Assert.Null(items[1]!["icon"]);
        Assert.Null(items[1]!["memoryBytes"]);
        Assert.Equal("Background 111", items[63]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void TopAppLogOnlyReportsANewActiveApp()
    {
        var now = DateTimeOffset.UtcNow;
        var chrome = new AppUsage("Chrome", 12.34, 450_000_000, 5, 21);
        Assert.Equal("Chrome 12.3% CPU · 450 MB · 5 proc", PanelFeed.TopAppLog(null, chrome, now)?.Message);
        Assert.Null(PanelFeed.TopAppLog("chrome", chrome with { Cpu = 50, IconPid = 44, ProcessCount = 4 }, now));
        Assert.Null(PanelFeed.TopAppLog(chrome.Name, null, now));
        Assert.Null(PanelFeed.TopAppLog(chrome.Name, new("Code", 0, null, 1, 44), now));
        Assert.Equal("Code 8.0% CPU · 1 proc", PanelFeed.TopAppLog(chrome.Name, new("Code", 8, null, 1, 44), now)?.Message);
    }

    [Fact]
    public void ExtraMetricsAreSentAsValues()
    {
        var snapshot = new TelemetrySnapshot(null, null, null, null, null);
        var line = PanelFeed.Values(snapshot, DateTimeOffset.UtcNow, new Dictionary<string, double> { ["cpu.clock"] = 4160, ["cpu.power"] = 16.2, ["gpu.power"] = 0.03 });
        var values = System.Text.Json.Nodes.JsonNode.Parse(line)!["v"]!;
        Assert.Equal(4160, values["cpu.clock"]!.GetValue<double>());
        Assert.Equal(16.2, values["cpu.power"]!.GetValue<double>());
        Assert.Equal(0.03, values["gpu.power"]!.GetValue<double>());
    }

    private static System.Text.Json.Nodes.JsonObject SampleLayout(bool gaming = false) =>
        System.Text.Json.Nodes.JsonNode.Parse(PanelFeed.Layout("PC", null, ["C:", "D:"], gaming))!.AsObject();

    [Fact]
    public void TopAppsDetailOnlyNeedsAppUpdates()
    {
        Assert.Equal(new[] { "@apps.detail" }, PanelFeed.NeededIds(SampleLayout(), "detail:@apps"));
        Assert.DoesNotContain("@apps.detail", PanelFeed.NeededIds(SampleLayout(gaming: true), "detail:@apps"));
    }

    [Fact]
    public async Task AppDetailGetsTheCachedFullRankingAndHomeGetsTheSummary()
    {
        var layout = SampleLayout();
        using var server = new PanelServer(PanelFeed.Hello("RIG", "test"), layout.ToJsonString(), port: 0)
        {
            NeededFor = view => PanelFeed.NeededIds(layout, view),
        };
        Assert.True(server.Start());
        var apps = Enumerable.Range(1, 30).Select(index => (new AppUsage($"App {index}", 0, null, 1, index), (string?)null));
        var summary = PanelFeed.Apps(apps.Take(5));
        var full = PanelFeed.Apps(apps);
        server.PublishApps(summary, full);

        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", server.Port);
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
        using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
        Assert.Contains("hello", await ReadLine(reader));
        Assert.Contains("layout", await ReadLine(reader));
        Assert.Equal(summary, await ReadLine(reader));

        await writer.WriteLineAsync("""{"type":"hello","serial":"S1"}""");
        await writer.WriteLineAsync("""{"type":"view","screen":"detail","tile":"@apps"}""");
        Assert.Equal(full, await ReadLine(reader));
        await writer.WriteLineAsync("""{"type":"view","screen":"home"}""");
        Assert.Equal(summary, await ReadLine(reader));
    }

    [Fact]
    public void HomeNeedsOnlyWhatTheHomeScreenDraws()
    {
        var home = PanelFeed.NeededIds(SampleLayout(), "home");
        Assert.Contains("cpu.load", home);
        Assert.Contains("net.rx", home);
        Assert.Contains("@log", home);
        Assert.Contains("@apps", home);
        // Details belong to the detail screens.
        Assert.DoesNotContain("cpu.core.0", home);
        Assert.DoesNotContain("drive.0.used", home);
        Assert.DoesNotContain("net.rx.total", home);
    }

    [Fact]
    public void GamingRemovesTheLogAndAppStrip()
    {
        var gaming = SampleLayout(gaming: true);
        Assert.Null(gaming["log"]);
        Assert.Null(gaming["apps"]);
        Assert.DoesNotContain("@log", PanelFeed.NeededIds(gaming, "home"));
        Assert.DoesNotContain("@apps", PanelFeed.NeededIds(gaming, "home"));
        Assert.NotNull(SampleLayout()["log"]);
    }

    [Fact]
    public void CpuDetailNeedsEveryCoreAndNothingFromTheRest()
    {
        var detail = PanelFeed.NeededIds(SampleLayout(), "detail:cpu.load");
        Assert.Contains("cpu.core.0", detail);
        Assert.Contains($"cpu.core.{Math.Clamp(Environment.ProcessorCount, 1, 64) - 1}", detail);
        Assert.Contains("cpu.load", detail);
        Assert.Contains("@apps", detail);
        Assert.DoesNotContain("@log", detail);
        Assert.DoesNotContain("gpu.load", detail);
        Assert.DoesNotContain("net.rx", detail);
        Assert.DoesNotContain("ram.load", detail);
    }

    [Fact]
    public void DiskDetailAddsDrivesAndTheFramePacingTileKnowsTheGame()
    {
        Assert.Contains("drive.1.total", PanelFeed.NeededIds(SampleLayout(), "detail:DISK"));
        var pacing = PanelFeed.NeededIds(SampleLayout(gaming: true), "detail:FRAME PACING");
        Assert.Contains("frametime", pacing);
        Assert.Contains("game.name", pacing);
        Assert.DoesNotContain("cpu.load", pacing);
    }

    [Fact]
    public void ValuesAreFilteredToTheScreensIds()
    {
        var snapshot = new TelemetrySnapshot(50, 1, 2, 3, 4) { CpuName = "CPU", GpuName = "GPU" };
        var only = new HashSet<string> { "cpu.temp" };
        var values = System.Text.Json.Nodes.JsonNode.Parse(PanelFeed.Values(snapshot, DateTimeOffset.Now, null, null, only))!.AsObject();
        Assert.Single(values["v"]!.AsObject());
        Assert.Equal(50, values["v"]!["cpu.temp"]!.GetValue<int>());
        Assert.Empty(values["s"]!.AsObject());
    }

    [Fact]
    public void ClientInfoFollowsTheScreenAndServerSendsPerScreenValues()
    {
        var info = new PanelClientInfo { Id = 1 };
        Assert.Equal("home", info.View);
        info = info.Apply("""{"type":"view","screen":"detail","tile":"cpu.load"}""");
        Assert.Equal("detail:cpu.load", info.View);
        Assert.Equal("home", info.Apply("""{"type":"view","screen":"home"}""").View);
    }

    [Fact]
    public async Task PanelsOnDifferentScreensGetDifferentValues()
    {
        using var server = new PanelServer(PanelFeed.Hello("PC", "t"), PanelFeed.Layout("PC"), port: 0)
        {
            NeededFor = view => view == "home" ? new HashSet<string> { "cpu.temp", "@log" } : new HashSet<string> { "gpu.temp" },
        };
        Assert.True(server.Start());
        using var home = new System.Net.Sockets.TcpClient("127.0.0.1", server.Port);
        using var detail = new System.Net.Sockets.TcpClient("127.0.0.1", server.Port);
        var homeReader = new StreamReader(home.GetStream(), Encoding.UTF8);
        var detailReader = new StreamReader(detail.GetStream(), Encoding.UTF8);
        await ReadLine(homeReader); await ReadLine(homeReader);
        await ReadLine(detailReader); await ReadLine(detailReader);
        var writer = new StreamWriter(detail.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
        await writer.WriteLineAsync("""{"type":"hello","serial":"S2"}""");
        await writer.WriteLineAsync("""{"type":"view","screen":"detail","tile":"gpu.load"}""");
        await WaitUntil(() => server.Clients.Any(client => client.View.StartsWith("detail", StringComparison.Ordinal)));

        var snapshot = new TelemetrySnapshot(50, 70, 2, 3, 4);
        server.PublishValues(view => PanelFeed.Values(snapshot, DateTimeOffset.Now, null, null, server.NeededFor(view)));
        var homeLine = await ReadLine(homeReader);
        var detailLine = await ReadLine(detailReader);
        Assert.Contains("cpu.temp", homeLine);
        Assert.DoesNotContain("gpu.temp", homeLine);
        Assert.Contains("gpu.temp", detailLine);
        Assert.DoesNotContain("cpu.temp", detailLine);

        // The log only goes to the screen that shows it.
        server.PublishLog(PanelFeed.Log(new LogEntry(DateTimeOffset.Now, "INFO", "x", "hello")));
        Assert.Contains("\"log\"", await ReadLine(homeReader));
    }

    [Theory]
    [InlineData(4, 5, true, false, true, false)]   // not idle long enough
    [InlineData(5, 5, true, false, true, true)]    // idle for the limit
    [InlineData(30, 5, false, false, true, false)] // feature off
    [InlineData(30, 5, true, true, true, false)]   // a game is running
    [InlineData(30, 5, true, false, false, false)] // no phone showing
    public void PausesOnlyWhenIdleLongEnough(int idleMinutes, int limit, bool enabled, bool gaming, bool showing, bool expected) =>
        Assert.Equal(expected, IdlePolicy.ShouldPause(TimeSpan.FromMinutes(idleMinutes), limit, enabled, gaming, showing));

    [Fact]
    public void ResumesOnInputOrWhenSwitchedOff()
    {
        Assert.True(IdlePolicy.ShouldResume(TimeSpan.FromSeconds(1), enabled: true));
        Assert.False(IdlePolicy.ShouldResume(TimeSpan.FromMinutes(9), enabled: true));
        Assert.True(IdlePolicy.ShouldResume(TimeSpan.FromMinutes(9), enabled: false));
    }

    [Fact]
    public void ActionsRespectThePolicy()
    {
        var pressed = new List<int[]>();
        var started = new List<string>();
        var actions = new PcActions((file, args) => started.Add($"{file} {args}"), keys => pressed.Add(keys));
        var shortcuts = new[] { new PcShortcut("Calc", "calc.exe") };

        Assert.False(actions.Execute("power.shutdown", new PcPolicy(true, false, shortcuts)).Ok);
        Assert.Empty(started);

        var shutdown = actions.Execute("power.shutdown", new PcPolicy(true, true, shortcuts));
        Assert.Equal("shutdown", shutdown.Countdown);
        Assert.Single(started);
        Assert.Contains(PcActions.Delay.ToString(), started[0]);

        Assert.False(actions.Execute("media.mute", new PcPolicy(false, true, shortcuts)).Ok);
        Assert.True(actions.Execute("shortcut.0", new PcPolicy(true, false, shortcuts)).Ok);
        Assert.False(actions.Execute("shortcut.5", new PcPolicy(true, false, shortcuts)).Ok);
        Assert.False(actions.Execute("nonsense", new PcPolicy(true, true, shortcuts)).Ok);
    }

    [Theory]
    [InlineData(0x7D67, "Xe-LPG · Arrow Lake")]
    [InlineData(0x7D55, "Xe-LPG · Meteor Lake")]
    [InlineData(0x56A0, "Xe-HPG · Arc Alchemist")]
    [InlineData(0xA780, "Xe-LP · Raptor Lake")]
    [InlineData(0x0001, null)]
    public void NamesIntelFamiliesFromTheDeviceId(int device, string? family) => Assert.Equal(family, GpuProbe.IntelFamily(device));

    [Fact]
    public void ReplacesAGenericIntelNameButKeepsASpecificOne()
    {
        var generic = new GpuAdapter("Intel(R) Graphics", 0x8086, 0x7D67, 128 << 20, 19L << 30, 1, null);
        Assert.Equal("Intel Graphics (Xe-LPG)", GpuProbe.BetterName(generic));
        Assert.True(generic.Integrated);
        var arc = new GpuAdapter("Intel(R) Arc(TM) A770 Graphics", 0x8086, 0x56A0, 16L << 30, 8L << 30, 2, null);
        Assert.Equal("Intel(R) Arc(TM) A770 Graphics", GpuProbe.BetterName(arc));
        Assert.False(arc.Integrated);
        Assert.Equal("NVIDIA GeForce RTX 4070", GpuProbe.BetterName(new GpuAdapter("NVIDIA GeForce RTX 4070", 0x10DE, 0x2786, 12L << 30, 0, 3, null)));
    }
}
