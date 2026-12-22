using System.Text.Json;
using System.Text.Json.Nodes;

namespace CPUSTATS.Services.Phones;

/// <summary>Which sections the panel shows. Everything is on unless the user switches it off.</summary>
internal sealed class PanelFeatures
{
    public const string Cpu = "cpu", Gpu = "gpu", Memory = "memory", Disk = "disk", Network = "network", Uptime = "uptime", Log = "log", Apps = "apps";

    public static readonly IReadOnlyList<(string Key, string Label)> Sections =
    [
        (Cpu, "CPU"), (Gpu, "GPU"), (Memory, "Memory"), (Disk, "Disk"), (Network, "Network"), (Uptime, "Uptime"), (Apps, "Top apps"), (Log, "Event log"),
    ];

    public static readonly PanelFeatures All = new([]);

    private readonly HashSet<string> _off;

    public PanelFeatures(IEnumerable<string> disabled) => _off = new(disabled, StringComparer.Ordinal);

    public bool Enabled(string key) => !_off.Contains(key);
    public IReadOnlyCollection<string> Disabled => _off;

    public PanelFeatures With(string key, bool enabled)
    {
        var next = new HashSet<string>(_off, StringComparer.Ordinal);
        if (enabled) next.Remove(key);
        else if (Sections.Any(section => section.Key == key)) next.Add(key);
        return new PanelFeatures(next);
    }
}

/// <summary>What the control screen offers, besides brightness: set from the user's policy.</summary>
internal sealed record PanelOptions(bool Power = false, bool Media = false, IReadOnlyList<string>? ShortcutLabels = null, bool Compact = false, string? Accent = null, string Design = "rings", bool Light = false, bool Accented = true)
{
    public IReadOnlyList<string> Shortcuts => ShortcutLabels ?? [];
}

/// <summary>One line in the panel's event log.</summary>
internal sealed record LogEntry(DateTimeOffset At, string Level, string Source, string Message);

/// <summary>
/// Builds the JSON lines sent to phone panels (see docs/PROTOCOL.md in Rigbeat). The phone only
/// draws what the layout describes and fills it from values by id, so every sensor is described
/// here and nothing is hard-coded on the phone.
/// </summary>
internal static class PanelFeed
{
    public const int ProtocolVersion = 1;
    public const int AppsLimit = 64;
    public const string AppsView = "detail:@apps";
    public const string AppsDetails = "@apps.detail";
    public const string DiskDetails = "@disks";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The compact panel's default accent, a neutral light grey.</summary>
    /// <summary>The first Rigbeat app version that can draw the compact layouts and their designs.</summary>
    public static readonly Version CompactMinApp = new(1, 5, 14);

    public const string DesignRings = "rings", DesignRows = "rows", DesignBold = "bold";
    public static readonly string[] Designs = [DesignRings, DesignRows, DesignBold];

    /// <summary>The rings design's default accent, a neutral light grey.</summary>
    public const string RingsDefaultAccent = "#C8C8C8";

    /// <summary>
    /// Accent colours the user can pick for the whole panel, the full dashboard and every compact design. Grey, like the Adobe
    /// apps, is the default.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Hex)> Accents =
    [
        ("Grey", RingsDefaultAccent), ("White", "#F2F2F2"), ("Orange", "#FF7A1A"), ("Amber", "#FFB547"),
        ("Green", "#5CF06C"), ("Cyan", "#4DD6FF"), ("Blue", "#4D8DFF"), ("Violet", "#C79BFF"), ("Pink", "#FF6FB5"), ("Red", "#FF5C5C"),
    ];

    /// <summary>The accent as #RRGGBB, or null when it is not a plain hex colour.</summary>
    public static string? ValidAccent(string? accent) =>
        accent is { Length: 7 } && accent[0] == '#' && accent.Skip(1).All(Uri.IsHexDigit) ? accent : null;

    private const string Green = "#5CF06C", Cyan = "#4DD6FF", Violet = "#C79BFF", Amber = "#FFB547";

    // The colours each section keeps when the accent is off. None is amber, orange or red, so the warning and
    // critical colours always stand out: blue for the processor, green for graphics, violet for memory, teal for
    // storage, sky for the network, slate for uptime and soft indigo for frame rate.
    private const string CpuColor = "#4D8DFF", GpuColor = "#3DDC84", RamColor = "#A78BFA", DiskColor = "#2DD4BF",
        NetColor = "#67E8F9", UptimeColor = "#94A3B8", FpsColor = "#C7D2FE";

    /// <summary>Every numeric id in <c>values</c>. Missing readings are sent as null so the phone shows a dash.</summary>
    public static readonly string[] NumericIds =
    [
        "cpu.load", "cpu.temp", "cpu.clock", "cpu.power", "cpu.threads",
        "gpu.load", "gpu.temp", "gpu.clock", "gpu.power", "gpu.vram.used", "gpu.vram.total",
        "gpu.mem.dedicated", "gpu.mem.shared", "gpu.mem.shared.limit",
        "gpu.eng.3d", "gpu.eng.compute", "gpu.eng.copy", "gpu.eng.decode", "gpu.eng.video",
        "ram.load", "ram.used", "ram.total", "ram.free", "ram.cache",
        "disk.read", "disk.write",
        "net.rx", "net.tx", "net.rx.total", "net.tx.total",
        "sys.uptime", "sys.boot", "sys.procs", "cpu.cores",
        "fps", "frametime", "fps.low", "fps.avg", "net.ping",
    ];

    /// <summary>Readings whose ids depend on the machine: one per core and per drive.</summary>
    private static readonly string[] DynamicPrefixes = ["cpu.core.", "cpu.coreclock.", "drive."];

    public static string Hello(string host, string app) =>
        Line(new JsonObject { ["type"] = "hello", ["protocol"] = ProtocolVersion, ["host"] = host, ["app"] = app });

    /// <summary>Ranked applications with combined process readings.</summary>
    public static string Apps(IEnumerable<(AppUsage App, string? Icon)> apps) => Line(new JsonObject
    {
        ["type"] = "apps",
        ["items"] = new JsonArray(apps.Take(AppsLimit).Select(entry =>
        {
            var (app, icon) = entry;
            var item = new JsonObject { ["name"] = app.Name, ["processCount"] = app.ProcessCount };
            if (app.Cpu is { } cpu) item["cpu"] = Math.Round(cpu, 1);
            if (app.MemoryBytes is { } memory) item["memoryBytes"] = memory;
            if (icon is not null) item["icon"] = icon;
            return (JsonNode)item;
        }).ToArray()),
    });

    /// <summary>One event when a different application takes the CPU lead.</summary>
    public static LogEntry? TopAppLog(string? previous, AppUsage? leader, DateTimeOffset now)
    {
        if (leader?.Cpu is not > 0 || string.Equals(previous, leader.Name, StringComparison.OrdinalIgnoreCase)) return null;
        var memory = leader.MemoryBytes switch
        {
            long bytes when bytes >= 1_000_000_000 => FormattableString.Invariant($" · {bytes / 1e9:0.#} GB"),
            { } bytes => FormattableString.Invariant($" · {bytes / 1e6:0.#} MB"),
            _ => "",
        };
        var message = FormattableString.Invariant($"{leader.Name} {leader.Cpu:0.0}% CPU{memory} · {leader.ProcessCount} proc");
        return new LogEntry(now, "INFO", "apps", message);
    }

    /// <summary>The game now running with its icon (base64 PNG); no name means no game.</summary>
    public static string Game(string? name, string? icon)
    {
        var message = new JsonObject { ["type"] = "game" };
        if (name is not null) message["name"] = name;
        if (icon is not null) message["icon"] = icon;
        return Line(message);
    }

    /// <summary>
    /// The ids a screen needs, so the host only samples and sends those. <paramref name="view"/> is <c>home</c> or
    /// <c>detail:KEY</c>. The set can also hold the event log and application stream keys.
    /// </summary>
    public static HashSet<string> NeededIds(JsonObject layout, string view)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        // The control screen only shows these live facts; everything else can wait until the panel is back on a data screen.
        if (view == "detail:@control") return ["net.ping", "sys.uptime", "cpu.load", "ram.load", "gpu.load"];
        if (view == AppsView && layout["apps"]?.GetValue<int>() > 0) return [AppsDetails];
        void Add(JsonNode? node) { if (node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0) ids.Add(text); }
        void AddStat(JsonNode? node)
        {
            if (node is not JsonObject stat) return;
            Add(stat["id"]);
            Add(stat["of"]);
        }
        void AddStats(JsonNode? node) { if (node is JsonArray array) foreach (var item in array) AddStat(item); }
        void AddTile(JsonObject tile, bool detail)
        {
            Add(tile["id"]);
            Add(tile["caption"]);
            AddStat(tile["detail"]);
            AddStats(tile["stats"]);
            AddStats(tile["rows"]);
            if (tile["diskDetails"]?.GetValue<bool>() == true) ids.Add(DiskDetails);
            if (!detail) return;
            AddStats(tile["more"]);
            if (tile["parts"] is not JsonArray parts) return;
            foreach (var part in parts.OfType<JsonObject>())
            {
                AddStats(part["items"]);
                switch (part["type"]?.GetValue<string>())
                {
                    case "apps": ids.Add("@apps"); break;
                    case "bars":
                        var count = part["count"]?.GetValue<int>() ?? 0;
                        for (var index = 0; index < count; index++)
                        {
                            if (part["prefix"]?.GetValue<string>() is { Length: > 0 } prefix) ids.Add(prefix + index);
                            if (part["clockPrefix"]?.GetValue<string>() is { Length: > 0 } clock) ids.Add(clock + index);
                        }
                        break;
                }
            }
        }

        var tiles = (layout["rows"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(row => (row["tiles"] as JsonArray ?? []).OfType<JsonObject>()).ToList();
        static string KeyOf(JsonObject tile) => tile["id"]?.GetValue<string>() is { Length: > 0 } id ? id : tile["label"]?.GetValue<string>() ?? "";
        if (view.StartsWith("detail:", StringComparison.Ordinal) && tiles.FirstOrDefault(tile => KeyOf(tile) == view[7..]) is { } open)
        {
            AddTile(open, true);
            return ids;
        }

        foreach (var tile in tiles) AddTile(tile, false);
        if (layout["log"] is not null) ids.Add("@log");
        if (layout["apps"]?.GetValue<int>() > 0) ids.Add("@apps");
        return ids;
    }

    /// <summary>The full panel layout. Sections the user switched off in <paramref name="features"/> are left out.</summary>
    public static string Layout(string title, PanelFeatures? features = null, IReadOnlyList<string>? drives = null, bool gaming = false, PanelOptions? options = null)
    {
        options ??= new PanelOptions();
        features ??= PanelFeatures.All;
        drives ??= [];
        if (options.Compact) return CompactLayout(title, features, gaming, options);
        var cores = Math.Clamp(Environment.ProcessorCount, 1, 64);
        var top = new List<JsonObject>();
        if (features.Enabled(PanelFeatures.Cpu))
            top.Add(Card("cpu.load", "CPU", "cpu", "cpu.name", CpuColor,
                [Stat("TEMP", "cpu.temp", "°C", "temp", warn: 80, critical: 90),
                 Stat("CLOCK", "cpu.clock", "GHz", "pulse", scale: 0.001, decimals: 2),
                 Stat("POWER", "cpu.power", "W", "bolt")],
                [Stat("THREADS", "cpu.threads", "", "cpu"),
                 Stat("PROCESSES", "sys.procs", "", "pulse")],
                [Bars("CORES", "cpu.core.", cores, "cpu.coreclock."), Apps("TOP APPS"),
                 Info("PROCESSOR", Text("MODEL", "cpu.name"), Text("CORES", "cpu.cores.text"), Text("SYSTEM", "os.name"))]));
        if (features.Enabled(PanelFeatures.Gpu))
            top.Add(Card("gpu.load", "GPU", "gpu", "gpu.name", GpuColor,
                [Stat("TEMP", "gpu.temp", "°C", "temp", warn: 80, critical: 90),
                 Stat("POWER", "gpu.power", "W", "bolt", decimals: 1),
                 Stat("", "gpu.vram.used", "GB", null, of: "gpu.vram.total", decimals: 1)],
                [Stat("CLOCK", "gpu.clock", "GHz", "pulse", scale: 0.001, decimals: 2),
                 Stat("TOTAL", "gpu.vram.total", "GB", "ram", decimals: 1),
                 Stat("SHARED", "gpu.mem.shared", "GB", "ram", decimals: 1),
                 Stat("DEDICATED", "gpu.mem.dedicated", "GB", "ram", decimals: 2)],
                [Meters("ENGINES",
                    Stat("3D", "gpu.eng.3d", "%", "gpu"), Stat("VIDEO DECODE", "gpu.eng.decode", "%", "clip"),
                    Stat("VIDEO PROCESSING", "gpu.eng.video", "%", "clip"), Stat("COPY", "gpu.eng.copy", "%", "disk"),
                    Stat("COMPUTE", "gpu.eng.compute", "%", "cpu")),
                 Meters("MEMORY",
                    Stat("IN USE", "gpu.vram.used", "GB", "ram", of: "gpu.vram.total", decimals: 1),
                    Stat("SHARED RAM", "gpu.mem.shared", "GB", "ram", of: "gpu.mem.shared.limit", decimals: 1)),
                 Info("ADAPTER", Text("MODEL", "gpu.name"), Text("ARCHITECTURE", "gpu.arch"), Text("DRIVER", "gpu.driver"), Text("DEVICE ID", "gpu.device"))]));

        var middle = new List<JsonObject>();
        if (features.Enabled(PanelFeatures.Memory))
            middle.Add(new JsonObject
            {
                ["kind"] = "meter", ["id"] = "ram.load", ["label"] = "RAM", ["icon"] = "ram", ["unit"] = "%", ["accent"] = RamColor,
                ["span"] = 1.0, ["warn"] = 85, ["critical"] = 95,
                ["detail"] = Stat("", "ram.used", "GB", null, of: "ram.total", decimals: 1),
                ["more"] = new JsonArray(
                    Stat("USED", "ram.used", "GB", "ram", decimals: 1),
                    Stat("FREE", "ram.free", "GB", "ram", decimals: 1),
                    Stat("CACHE", "ram.cache", "GB", "ram", decimals: 1),
                    Stat("TOTAL", "ram.total", "GB", "ram", decimals: 1)),
                ["parts"] = new JsonArray(
                    Meters("MEMORY",
                        Stat("USED", "ram.used", "GB", "ram", of: "ram.total", decimals: 1),
                        Stat("FREE", "ram.free", "GB", "ram", of: "ram.total", decimals: 1)),
                    Info("SYSTEM", Text("OS", "os.name"), Text("USER", "host.user"))),
            });
        if (features.Enabled(PanelFeatures.Disk))
        {
            var disk = Io("DISK", "disk", DiskColor, 1.45,
                [Stat("READ", "disk.read", "", "down", format: "bytes-rate"),
                 Stat("WRITE", "disk.write", "", "up", format: "bytes-rate")],
                [], drives.Count == 0 ? [] : [Meters("DRIVES", drives.Select((name, index) =>
                    Stat(name, $"drive.{index}.used", "GB", "disk", of: $"drive.{index}.total", decimals: 0)).ToArray())]);
            disk["diskDetails"] = true;
            middle.Add(disk);
        }
        if (features.Enabled(PanelFeatures.Network))
            middle.Add(Io("NETWORK", "net", NetColor, 1.45,
                [Stat("RX", "net.rx", "", "down", format: "bits-rate"),
                 Stat("TX", "net.tx", "", "up", format: "bits-rate")],
                [Stat("DOWNLOADED", "net.rx.total", "", "down", format: "bytes"),
                 Stat("UPLOADED", "net.tx.total", "", "up", format: "bytes")],
                [Info("ADAPTER", Text("NAME", "net.name"), Text("TYPE", "net.type"), Text("ADDRESS", "net.ip"), Text("LINK SPEED", "net.speed"))]));
        if (features.Enabled(PanelFeatures.Uptime))
            middle.Add(new JsonObject
            {
                ["kind"] = "text", ["id"] = "sys.uptime", ["label"] = "UPTIME", ["icon"] = "clock", ["format"] = "duration",
                ["accent"] = UptimeColor, ["span"] = 0.95,
                ["more"] = new JsonArray(Stat("BOOTED", "sys.boot", "", "clock", format: "datetime")),
                ["parts"] = new JsonArray(Info("SYSTEM", Text("OS", "os.name"), Text("USER", "host.user"), Text("PROCESSOR", "cpu.name"))),
            });

        var rows = new JsonArray();
        if (gaming)
            rows.Add(Row(1.7,
                new JsonObject
                {
                    ["kind"] = "card", ["id"] = "fps", ["label"] = "FPS", ["icon"] = "gpu", ["caption"] = "game.name", ["unit"] = "",
                    ["subLabel"] = "FRAMES / SEC", ["accent"] = FpsColor, ["chart"] = true, ["max"] = 165, ["span"] = 1.8,
                    ["stats"] = new JsonArray(
                        Stat("FRAME TIME", "frametime", "ms", "pulse", decimals: 1),
                        Stat("1% LOW", "fps.low", "fps", "down"),
                        Stat("AVERAGE", "fps.avg", "fps", "clock")),
                    ["parts"] = new JsonArray(Info("GAME", Text("NAME", "game.name"), Text("GPU", "gpu.name"))),
                },
                Io("FRAME PACING", "pulse", FpsColor, 1.2,
                    [Stat("FRAME", "frametime", "ms", "pulse", decimals: 1), Stat("1% LOW", "fps.low", "fps", "down")], [],
                    [Info("GAME", Text("NAME", "game.name"), Text("GPU", "gpu.name"))])));
        if (top.Count > 0) rows.Add(Row(2.5, top.ToArray()));
        if (middle.Count > 0) rows.Add(Row(1.2, middle.ToArray()));
        // With the accent on, one colour styles every tile; with it off each section keeps its own colours.
        if (options.Accented)
        {
            var accent = AccentFor(options.Accent, options.Light);
            foreach (var row in rows.OfType<JsonObject>())
                foreach (var tile in row["tiles"]!.AsArray().OfType<JsonObject>()) tile["accent"] = accent;
        }
        else if (options.Light)
        {
            // Pale section colours would fade on a light page, so they are darkened until they read.
            foreach (var row in rows.OfType<JsonObject>())
                foreach (var tile in row["tiles"]!.AsArray().OfType<JsonObject>())
                    if (tile["accent"]?.GetValue<string>() is { } own && ValidAccent(own) is { } valid) tile["accent"] = Readable(valid, true);
        }
        var layout = LayoutEnvelope(title, features, options, rows);
        // While a game is on, the whole bottom strip (log and app icons) gives its space to the FPS section.
        if (!gaming && features.Enabled(PanelFeatures.Log)) layout["log"] = new JsonObject { ["lines"] = 4 };
        if (!gaming && features.Enabled(PanelFeatures.Apps)) layout["apps"] = 3;
        return Line(layout);
    }

    private static JsonObject LayoutEnvelope(string title, PanelFeatures features, PanelOptions options, JsonArray rows)
    {
        var layout = new JsonObject
        {
            ["type"] = "layout",
            ["controls"] = true,
            ["power"] = options.Power,
            ["media"] = options.Media,
            ["shortcuts"] = new JsonArray(options.Shortcuts.Select((label, index) => (JsonNode)new JsonObject { ["id"] = $"shortcut.{index}", ["label"] = label }).ToArray()),
            ["sections"] = new JsonArray(PanelFeatures.Sections.Select(section => (JsonNode)new JsonObject
            {
                ["key"] = section.Key, ["label"] = section.Label, ["on"] = features.Enabled(section.Key),
            }).ToArray()),
            ["title"] = title,
            ["orientation"] = "landscape",
            ["header"] = new JsonObject { ["icon"] = "terminal", ["clock"] = true, ["status"] = true },
            ["theme"] = options.Compact ? CompactTheme(options.Design, options.Accented ? options.Accent : null, options.Light) : FullTheme(options.Accented ? options.Accent : null, options.Light, options.Accented),
            ["rows"] = rows,
        };
        if (options.Compact)
        {
            layout["compact"] = true;
            layout["design"] = Designs.Contains(options.Design) ? options.Design : DesignRings;
        }
        return layout;
    }

    /// <summary>The user's accent, or the neutral grey of the theme: light grey on dark pages, dark grey on light ones.</summary>
    public static string AccentFor(string? accent, bool light) =>
        ValidAccent(accent) is { } picked && !picked.Equals(RingsDefaultAccent, StringComparison.OrdinalIgnoreCase) ? Readable(picked, light) : light ? LightDefaultAccent : RingsDefaultAccent;

    /// <summary>
    /// Keeps a chosen colour visible on the page: white on the light theme or near-black on the dark theme would
    /// vanish, so the colour is blended toward black (light) or white (dark) until it has a contrast of 2.5:1.
    /// </summary>
    private static string Readable(string hex, bool light)
    {
        var channels = new[] { 1, 3, 5 }.Select(index => Convert.ToInt32(hex.Substring(index, 2), 16)).ToArray();
        double Luminance(double[] c)
        {
            static double Linear(double v) { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
            return 0.2126 * Linear(c[0]) + 0.7152 * Linear(c[1]) + 0.0722 * Linear(c[2]);
        }
        // The lightest light page and the darkest-but-not-black dark page the themes use.
        var page = light ? 0.85 : 0.025;
        double Contrast(double[] c) { var l = Luminance(c); return (Math.Max(l, page) + 0.05) / (Math.Min(l, page) + 0.05); }
        var current = channels.Select(c => (double)c).ToArray();
        var target = light ? 0.0 : 255.0;
        for (var step = 0; step < 20 && Contrast(current) < 2.5; step++)
            current = current.Select(c => c + (target - c) * 0.12).ToArray();
        return "#" + string.Concat(current.Select(c => ((int)Math.Round(c)).ToString("X2")));
    }

    public const string LightDefaultAccent = "#3A3A3A";

    private static JsonObject Theme(string background, string surface, string border, string text, string muted, string accent, bool light, string? accent2 = null) => new()
    {
        ["background"] = background, ["surface"] = surface, ["border"] = border, ["text"] = text, ["muted"] = muted,
        ["accent"] = accent, ["accent2"] = accent2 ?? accent, ["warn"] = light ? "#E07B00" : Amber, ["critical"] = light ? "#D6293E" : "#FF5C5C",
    };

    private static JsonObject FullTheme(string? accent, bool light, bool accented)
    {
        var color = AccentFor(accent, light);
        var second = color;
        return light
            ? Theme("#F4F6F8", "#FFFFFF", "#D5DAE0", "#11151A", "#5B6672", color, true, second)
            : Theme("#05070A", "#0B0F14", "#242B34", "#F2F5F8", "#8A96A3", color, false, second);
    }

    /// <summary>
    /// The compact panel: CPU, RAM and GPU in one of three designs (<c>rings</c>, <c>rows</c> or <c>bold</c>), with an
    /// FPS banner while a game runs. The phone draws it from <c>compact</c> tiles and has no detail screens in this mode.
    /// </summary>
    private static string CompactLayout(string title, PanelFeatures features, bool gaming, PanelOptions options)
    {
        var design = Designs.Contains(options.Design) ? options.Design : DesignRings;
        // With the accent off, CPU, RAM and GPU each keep their own colour (green, violet, pink).
        string? Own(string colour) => options.Accented ? null : Readable(colour, options.Light);
        var cpu = features.Enabled(PanelFeatures.Cpu)
            ? CompactTile("cpu.load", "CPU", "cpu", Own(CpuColor),
                [Stat("", "cpu.temp", "°C", "temp", warn: 80, critical: 90)],
                [Stat("Clock", "cpu.clock", "GHz", "pulse", scale: 0.001, decimals: 1), Stat("Power", "cpu.power", "W", "bolt")]) : null;
        var ram = features.Enabled(PanelFeatures.Memory)
            ? CompactTile("ram.load", "RAM", "ram", Own(RamColor),
                [Stat("", "ram.used", "GB", null, of: "ram.total", decimals: 1)],
                [Stat("Avail.", "ram.free", "GB", "ram", decimals: 1), Stat("Cache", "ram.cache", "GB", "layers", decimals: 1)]) : null;
        var gpu = features.Enabled(PanelFeatures.Gpu)
            ? CompactTile("gpu.load", "GPU", "gpu", Own(GpuColor),
                [Stat("", "gpu.temp", "°C", "temp", warn: 80, critical: 90), Stat("", "gpu.vram.used", "GB", null, of: "gpu.vram.total", decimals: 1)],
                [Stat("Clock", "gpu.clock", "GHz", "pulse", scale: 0.001, decimals: 2), Stat("Power", "gpu.power", "W", "bolt")]) : null;

        var tiles = new List<JsonObject>();
        if (gaming)
            tiles.Add(new JsonObject { ["kind"] = "fps", ["id"] = "fps", ["label"] = "FPS", ["caption"] = "game.name", ["max"] = 165 });
        // Rings read left to right as CPU, RAM, GPU; the other designs stack CPU, GPU, RAM.
        foreach (var tile in design == DesignRings ? new[] { cpu, ram, gpu } : [cpu, gpu, ram])
            if (tile is not null) tiles.Add(tile);
        var rows = new JsonArray();
        if (tiles.Count > 0) rows.Add(Row(1, tiles.ToArray()));
        return Line(LayoutEnvelope(title, features, options, rows));
    }

    /// <summary>
    /// The colours of each compact design in the dark or light theme: neutral greys for rings, pure black or white for
    /// rows, and near-black or warm cream for bold. The user's accent, when set, replaces the neutral grey.
    /// </summary>
    private static JsonObject CompactTheme(string design, string? accent, bool light)
    {
        var color = AccentFor(accent, light);
        return (design, light) switch
        {
            (DesignRows, false) => Theme("#000000", "#101010", "#2A2A2A", "#FFFFFF", "#9A9A9A", color, false),
            (DesignRows, true) => Theme("#FFFFFF", "#F2F2F2", "#DADADA", "#0A0A0A", "#666666", color, true),
            (DesignBold, false) => Theme("#111111", "#1E1E1E", "#333333", "#F6F2EA", "#A29D92", color, false),
            (DesignBold, true) => Theme("#F6F2EA", "#EAE4D8", "#CFC8BA", "#0A0A0A", "#5E5A52", color, true),
            (_, false) => Theme("#1E1E1E", "#2B2B2B", "#3C3C3C", "#EBEBEB", "#8E8E8E", color, false),
            _ => Theme("#F2F2F2", "#E2E2E2", "#CFCFCF", "#1A1A1A", "#6B6B6B", color, true),
        };
    }

    private static JsonObject CompactTile(string id, string label, string icon, string? accent, JsonObject[] lines, JsonObject[] pills)
    {
        var tile = new JsonObject
        {
            ["kind"] = "compact", ["id"] = id, ["label"] = label, ["icon"] = icon, ["unit"] = "%", ["chart"] = true,
            ["warn"] = 85, ["critical"] = 95,
            ["rows"] = new JsonArray(lines.Select(line => (JsonNode)line).ToArray()),
            ["stats"] = new JsonArray(pills.Select(pill => (JsonNode)pill).ToArray()),
        };
        if (accent is not null) tile["accent"] = accent;
        return tile;
    }

    public static string Values(TelemetrySnapshot snapshot, DateTimeOffset now, IReadOnlyDictionary<string, double>? system = null,
        IReadOnlyDictionary<string, string>? text = null, IReadOnlySet<string>? only = null, PhysicalDiskSample? disks = null)
    {
        var fresh = now - snapshot.SampledAt <= StaleAfter;
        double? Reading(string id) => id switch
        {
            "cpu.load" => fresh ? snapshot.CpuUsage : null,
            "cpu.temp" => fresh ? snapshot.CpuTemperature : null,
            "gpu.load" => fresh ? snapshot.GpuUsage : null,
            "gpu.temp" => fresh ? snapshot.GpuTemperature : null,
            "ram.load" => fresh ? snapshot.RamUsage : null,
            _ when system is not null && system.TryGetValue(id, out var local) => local,
            _ => fresh && snapshot.Metrics is { } metrics && metrics.TryGetValue(id, out var value) ? value : null,
        };

        var numbers = new JsonObject();
        var dynamicIds = (system?.Keys ?? []).Concat(snapshot.Metrics?.Keys ?? [])
            .Where(key => DynamicPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal))).Distinct();
        foreach (var id in NumericIds.Concat(dynamicIds))
            if (only is null || only.Contains(id))
                numbers[id] = Reading(id) is { } reading && double.IsFinite(reading) ? JsonValue.Create(Math.Round(reading, 3)) : null;
        var strings = new JsonObject();
        if (only is null || only.Contains("cpu.name")) strings["cpu.name"] = snapshot.CpuName;
        if (only is null || only.Contains("gpu.name")) strings["gpu.name"] = snapshot.GpuName;
        if (text is not null)
            foreach (var (key, value) in text)
                if (only is null || only.Contains(key)) strings[key] = value;
        var message = new JsonObject
        {
            ["type"] = "values",
            ["t"] = snapshot.SampledAt.ToUnixTimeMilliseconds(),
            ["v"] = numbers,
            ["s"] = strings,
        };
        if (disks is not null && (only is null || only.Contains(DiskDetails)))
        {
            message["disks"] = new JsonObject
            {
                ["t"] = disks.Time,
                ["items"] = new JsonArray(disks.Items.Select(disk => (JsonNode)new JsonObject
                {
                    ["id"] = disk.Id, ["name"] = disk.Name, ["active"] = disk.Active, ["read"] = disk.Read, ["write"] = disk.Write,
                }).ToArray()),
            };
        }
        return Line(message);
    }

    public static string Log(LogEntry entry) => Line(new JsonObject
    {
        ["type"] = "log",
        ["t"] = entry.At.ToUnixTimeMilliseconds(),
        ["level"] = entry.Level,
        ["src"] = entry.Source,
        ["msg"] = entry.Message,
    });

    public static string Command(string name, double? value = null, string? action = null)
    {
        var command = new JsonObject { ["type"] = "command", ["name"] = name };
        if (value is not null) command["value"] = value;
        if (action is not null) command["action"] = action;
        return Line(command);
    }

    /// <summary>A short message the control screen shows for a few seconds, such as "Opened Task Manager".</summary>
    public static string Notice(string text) => Line(new JsonObject { ["type"] = "command", ["name"] = "notice", ["text"] = text });

    private static JsonObject Row(double weight, params JsonObject[] tiles) =>
        new() { ["weight"] = weight, ["tiles"] = new JsonArray(tiles.Select(tile => (JsonNode)tile).ToArray()) };

    private static JsonObject Part(string type, string label) => new() { ["type"] = type, ["label"] = label };

    private static JsonObject Bars(string label, string prefix, int count, string clockPrefix)
    {
        var part = Part("bars", label);
        part["prefix"] = prefix; part["count"] = count; part["clockPrefix"] = clockPrefix; part["unit"] = "%";
        return part;
    }

    private static JsonObject Apps(string label) => Part("apps", label);

    private static JsonObject Meters(string label, params JsonObject[] items)
    {
        var part = Part("meters", label);
        part["items"] = new JsonArray(items.Select(item => (JsonNode)item).ToArray());
        return part;
    }

    private static JsonObject Info(string label, params JsonObject[] items)
    {
        var part = Part("info", label);
        part["items"] = new JsonArray(items.Select(item => (JsonNode)item).ToArray());
        return part;
    }

    /// <summary>A text fact, read from <c>values.s[key]</c>.</summary>
    private static JsonObject Text(string label, string key) => new() { ["label"] = label, ["id"] = key };

    private static JsonObject Card(string id, string label, string icon, string caption, string accent, JsonObject[] stats, JsonObject[] more, JsonObject[]? parts = null) => new()
    {
        ["kind"] = "card", ["id"] = id, ["label"] = label, ["icon"] = icon, ["caption"] = caption, ["unit"] = "%",
        ["subLabel"] = "UTILIZATION", ["accent"] = accent, ["chart"] = true, ["warn"] = 85, ["critical"] = 95,
        ["stats"] = new JsonArray(stats.Select(stat => (JsonNode)stat).ToArray()),
        ["more"] = new JsonArray(more.Select(stat => (JsonNode)stat).ToArray()),
        ["parts"] = new JsonArray((parts ?? []).Select(part => (JsonNode)part).ToArray()),
    };

    private static JsonObject Io(string label, string icon, string accent, double span, JsonObject[] rows, JsonObject[] more, JsonObject[]? parts = null) => new()
    {
        ["kind"] = "io", ["label"] = label, ["icon"] = icon, ["accent"] = accent, ["span"] = span,
        ["rows"] = new JsonArray(rows.Select(row => (JsonNode)row).ToArray()),
        ["more"] = new JsonArray(more.Select(stat => (JsonNode)stat).ToArray()),
        ["parts"] = new JsonArray((parts ?? []).Select(part => (JsonNode)part).ToArray()),
    };

    private static JsonObject Stat(string label, string id, string unit, string? icon, string? of = null, double scale = 1,
        int decimals = 0, string? format = null, double? warn = null, double? critical = null)
    {
        var stat = new JsonObject { ["label"] = label, ["id"] = id, ["unit"] = unit };
        if (icon is not null) stat["icon"] = icon;
        if (of is not null) stat["of"] = of;
        if (scale != 1) stat["scale"] = scale;
        if (decimals != 0) stat["decimals"] = decimals;
        if (format is not null) stat["format"] = format;
        if (warn is not null) stat["warn"] = warn;
        if (critical is not null) stat["critical"] = critical;
        return stat;
    }

    private static string Line(JsonNode node) => node.ToJsonString(Options);
}

/// <summary>
/// Turns threshold crossings into log lines, with hysteresis so a reading hovering at a limit
/// doesn't spam the log.
/// </summary>
internal sealed class AlertTracker
{
    private sealed record Rule(string Key, string Source, string Label, string Unit, double Raise, double Clear, Func<TelemetrySnapshot, double?> Read);

    private static readonly Rule[] Rules =
    [
        new("cpu.temp", "cpu", "CPU temperature", "°C", 85, 78, s => s.CpuTemperature),
        new("gpu.temp", "gpu", "GPU temperature", "°C", 85, 78, s => s.GpuTemperature),
        new("cpu.load", "cpu", "CPU load", "%", 95, 85, s => s.CpuUsage),
        new("gpu.load", "gpu", "GPU load", "%", 95, 85, s => s.GpuUsage),
        new("ram.load", "memory", "Memory use", "%", 92, 85, s => s.RamUsage),
    ];

    private readonly HashSet<string> _raised = [];

    public IReadOnlyList<LogEntry> Evaluate(TelemetrySnapshot snapshot, DateTimeOffset now)
    {
        var entries = new List<LogEntry>();
        if (now - snapshot.SampledAt > PanelFeed.StaleAfter) return entries;
        foreach (var rule in Rules)
        {
            if (rule.Read(snapshot) is not { } value) continue;
            if (_raised.Contains(rule.Key))
            {
                if (value > rule.Clear) continue;
                _raised.Remove(rule.Key);
                entries.Add(new(now, "INFO", rule.Source, $"{rule.Label} back to normal ({value:0}{rule.Unit})"));
            }
            else if (value >= rule.Raise)
            {
                _raised.Add(rule.Key);
                entries.Add(new(now, "WARN", rule.Source, $"{rule.Label} {value:0}{rule.Unit} (limit {rule.Raise:0})"));
            }
        }
        return entries;
    }
}

/// <summary>What a connected phone said about itself in its hello and status messages.</summary>
internal sealed record PanelClientInfo
{
    public required int Id { get; init; }
    public string Serial { get; init; } = "";
    public string Model { get; init; } = "";
    public string Manufacturer { get; init; } = "";
    /// <summary>The panel app's version name from its hello, such as "1.5.12"; empty before the hello arrives.</summary>
    public string App { get; init; } = "";
    public string Kiosk { get; init; } = "none";
    public int? Battery { get; init; }
    public bool Charging { get; init; }
    public double? BatteryTemperature { get; init; }
    public DateTimeOffset ConnectedAt { get; init; } = DateTimeOffset.Now;

    /// <summary>True when the panel app is new enough to draw the compact layout; older apps are given the full one.</summary>
    public bool SupportsCompact => Version.TryParse(App.Split('-', '+')[0], out var version) && version >= PanelFeed.CompactMinApp;

    /// <summary>What the panel is showing: <c>home</c> or <c>detail:KEY</c>. The host only sends what that screen needs.</summary>
    public string View { get; init; } = "home";

    /// <summary>Applies one phone → host line. Unknown or malformed lines leave the info unchanged.</summary>
    public PanelClientInfo Apply(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject message) return this;
            var type = message["type"]?.GetValue<string>();
            string? Text(string key) => message[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            int? Int(string key) => message[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
            double? Double(string key) => message[key] is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
            bool? Bool(string key) => message[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
            return type switch
            {
                "hello" => this with
                {
                    Serial = Text("serial") ?? Serial,
                    Model = Text("model") ?? Model,
                    Manufacturer = Text("manufacturer") ?? Manufacturer,
                    App = Text("app") ?? App,
                    Kiosk = Text("kiosk") ?? Kiosk,
                },
                "view" => this with { View = Text("screen") == "detail" && Text("tile") is { Length: > 0 } tile ? "detail:" + tile : "home" },
                "status" => this with
                {
                    Battery = Int("battery") ?? Battery,
                    Charging = Bool("charging") ?? Charging,
                    BatteryTemperature = Double("batteryTemp") ?? BatteryTemperature,
                    Kiosk = Text("kiosk") ?? Kiosk,
                },
                _ => this,
            };
        }
        catch (JsonException) { return this; }
        catch (InvalidOperationException) { return this; }
    }
}
