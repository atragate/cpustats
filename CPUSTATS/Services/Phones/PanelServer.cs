using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace CPUSTATS.Services.Phones;

/// <summary>
/// Listens on 127.0.0.1 for phone panels. adb reverse carries each phone's connection here, over
/// USB or Wi-Fi, so any number of phones share one listener and receive the same stream.
/// </summary>
internal sealed class PanelServer : IDisposable
{
    public const int DefaultPort = 47280;
    private const int QueueLength = 64;
    private const int LogHistory = 30;
    private static readonly TimeSpan HelloWait = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly Dictionary<int, Client> _clients = [];
    private readonly CancellationTokenSource _shutdown = new();
    private readonly string _hello;
    private TcpListener? _listener;
    private string _layout;
    private string? _compactLayout;
    private string? _lastApps;
    private string? _lastAppsDetail;
    private readonly Queue<string> _logs = new();
    private readonly Dictionary<string, string> _lastValues = [];
    private string? _lastGame;
    private int _nextId;

    public PanelServer(string hello, string layout, int port = DefaultPort)
    {
        _hello = hello;
        _layout = layout;
        Port = port;
    }

    public int Port { get; private set; }
    public string? StartError { get; private set; }
    public bool PortInUse { get; private set; }
    public event EventHandler? ClientsChanged;

    /// <summary>A panel sent a message the host acts on: its client id and the parsed message.</summary>
    public event Action<int, System.Text.Json.Nodes.JsonObject>? Received;

    /// <summary>Raised when a connected panel changes screen: its client id and the new view.</summary>
    public event Action<int, string>? ViewChanged;

    /// <summary>
    /// The value ids and stream keys a view needs. Null means everything. Set by the host once it
    /// knows its layout; panels are only sent what the screen they show uses.
    /// </summary>
    public Func<string, IReadOnlySet<string>?> NeededFor { get; set; } = _ => null;

    private bool Wants(string view, string key) => NeededFor(view) is not { } needed || needed.Contains(key);

    /// <summary>The distinct screens the connected panels are on.</summary>
    public IReadOnlyList<string> Views
    {
        get { lock (_gate) return _clients.Values.Where(client => client.Info.Serial.Length > 0).Select(client => client.Info.View).Distinct().ToArray(); }
    }

    public IReadOnlyList<PanelClientInfo> Clients
    {
        get { lock (_gate) return _clients.Values.Select(client => client.Info).ToArray(); }
    }

    public bool Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Start();
            PortInUse = false;
            StartError = null;
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync(_listener, _shutdown.Token);
            return true;
        }
        catch (SocketException error)
        {
            PortInUse = error.SocketErrorCode == SocketError.AddressAlreadyInUse;
            StartError = error.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"Port {Port} is used by another app."
                : error.Message;
            _listener = null;
            return false;
        }
    }

    public void SetLayout(string layout) => SetLayouts(layout, null);

    /// <summary>
    /// Sets the full layout and, when the compact panel is on, the compact one. A panel gets the compact layout only
    /// if its app says it can draw it; older apps keep the full layout.
    /// </summary>
    public void SetLayouts(string layout, string? compact)
    {
        lock (_gate)
        {
            _layout = layout;
            _compactLayout = compact;
            foreach (var client in _clients.Values)
            {
                if (client.LayoutSent) client.Enqueue(LayoutFor(client));
                else if (compact is null) SendLayout(client);
            }
        }
    }

    private string LayoutFor(Client client) => _compactLayout is not null && client.Info.SupportsCompact ? _compactLayout : _layout;

    private void SendLayout(Client client)
    {
        client.LayoutSent = true;
        client.Enqueue(LayoutFor(client));
    }

    /// <summary>Sends every panel the same values line.</summary>
    public void PublishValues(string values)
    {
        lock (_gate) _lastValues["*"] = values;
        Broadcast(values);
    }

    /// <summary>Builds one values line per screen in use and sends each panel the one for its screen.</summary>
    public void PublishValues(Func<string, string> build)
    {
        lock (_gate)
        {
            var lines = new Dictionary<string, string>();
            foreach (var client in _clients.Values)
            {
                var view = client.Info.View;
                if (!lines.TryGetValue(view, out var line)) lines[view] = line = build(view);
                client.Enqueue(line);
            }
            foreach (var (view, line) in lines) _lastValues[view] = line;
        }
    }

    /// <summary>Sends lines to one panel.</summary>
    public void SendToClient(int id, params string[] lines)
    {
        lock (_gate)
            if (_clients.TryGetValue(id, out var client))
                foreach (var line in lines) client.Enqueue(line);
    }

    /// <summary>The game now running (or none). Kept for panels that connect later.</summary>
    public void PublishGame(string line)
    {
        lock (_gate) _lastGame = line;
        Broadcast(line);
    }

    /// <summary>Sends a log line to every panel and keeps the latest ones for panels that connect later.</summary>
    public void PublishLog(string line)
    {
        lock (_gate)
        {
            _logs.Enqueue(line);
            while (_logs.Count > LogHistory) _logs.Dequeue();
        }
        BroadcastWhere(line, "@log");
    }

    /// <summary>Keeps the latest rankings and sends each panel the list sized for its screen.</summary>
    public void PublishApps(string summary, string detail)
    {
        lock (_gate)
        {
            _lastApps = summary;
            _lastAppsDetail = detail;
            foreach (var client in _clients.Values) SendAppRanking(client);
        }
    }

    private void SendAppRanking(Client client)
    {
        var view = client.Info.View;
        var ranking = view == PanelFeed.AppsView && Wants(view, PanelFeed.AppsDetails) ? _lastAppsDetail
            : Wants(view, "@apps") ? _lastApps : null;
        if (ranking is not null) client.Enqueue(ranking);
    }

    private void BroadcastWhere(string line, string key)
    {
        lock (_gate)
            foreach (var client in _clients.Values.Where(client => Wants(client.Info.View, key)))
                client.Enqueue(line);
    }

    public void Broadcast(string line)
    {
        lock (_gate)
            foreach (var client in _clients.Values)
                client.Enqueue(line);
    }

    /// <summary>Sends a line to the panels whose hello named one of these adb serials.</summary>
    public int SendTo(IReadOnlyCollection<string> serials, string line)
    {
        var sent = 0;
        lock (_gate)
            foreach (var client in _clients.Values.Where(client => serials.Contains(client.Info.Serial)))
            {
                client.Enqueue(line);
                sent++;
            }
        return sent;
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            TcpClient socket;
            try { socket = await listener.AcceptTcpClientAsync(cancellation); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            _ = ServeAsync(socket, cancellation);
        }
    }

    private async Task ServeAsync(TcpClient socket, CancellationToken cancellation)
    {
        socket.NoDelay = true;
        Client client;
        lock (_gate)
        {
            client = new Client(Interlocked.Increment(ref _nextId));
            client.Enqueue(_hello);
            // With the compact panel on, wait for the phone's hello to learn its app version (or a short while, for a
            // phone that never says), so an old app is never shown a layout it can't draw.
            if (_compactLayout is null) SendLayout(client);
            foreach (var log in _logs) client.Enqueue(log);
            if (_lastValues.TryGetValue("home", out var values) || _lastValues.TryGetValue("*", out values)) client.Enqueue(values);
            SendAppRanking(client);
            if (_lastGame is not null) client.Enqueue(_lastGame);
            _clients.Add(client.Id, client);
        }
        ClientsChanged?.Invoke(this, EventArgs.Empty);
        _ = Task.Delay(HelloWait, cancellation).ContinueWith(_ =>
        {
            lock (_gate) if (!client.LayoutSent) SendLayout(client);
        }, TaskScheduler.Default);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            using (socket)
            {
                var stream = socket.GetStream();
                var writer = WriteAsync(client, stream, stop.Token);
                var reader = ReadAsync(client, stream, stop.Token);
                await Task.WhenAny(writer, reader);
                stop.Cancel();
                await Task.WhenAll(writer.ContinueWith(_ => { }), reader.ContinueWith(_ => { }));
            }
        }
        finally
        {
            lock (_gate) _clients.Remove(client.Id);
            client.Complete();
            ClientsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static async Task WriteAsync(Client client, NetworkStream stream, CancellationToken cancellation)
    {
        try
        {
            await foreach (var line in client.Lines.ReadAllAsync(cancellation))
            {
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await stream.WriteAsync(bytes, cancellation);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task ReadAsync(Client client, NetworkStream stream, CancellationToken cancellation)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellation);
                if (line is null) return;
                // Cap the line length so a misbehaving peer can't grow memory.
                if (line.Length > 16_384) continue;
                if (line.Contains("\"type\":\"action\"", StringComparison.Ordinal) || line.Contains("\"type\":\"brightness\"", StringComparison.Ordinal) || line.Contains("\"type\":\"feature\"", StringComparison.Ordinal) || line.Contains("\"type\":\"handover\"", StringComparison.Ordinal) || line.Contains("\"type\":\"show\"", StringComparison.Ordinal))
                {
                    try { if (System.Text.Json.Nodes.JsonNode.Parse(line) is System.Text.Json.Nodes.JsonObject message) Received?.Invoke(client.Id, message); }
                    catch (System.Text.Json.JsonException) { }
                }
                var before = client.Info;
                client.Info = before.Apply(line);
                if (client.Info.App != before.App) lock (_gate) if (!client.LayoutSent) SendLayout(client);
                if (client.Info != before) ClientsChanged?.Invoke(this, EventArgs.Empty);
                if (client.Info.View != before.View) OnViewChanged(client);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>A panel moved to another screen: bring it the log and apps that screen shows, and let the host send its values.</summary>
    private void OnViewChanged(Client client)
    {
        var view = client.Info.View;
        lock (_gate)
        {
            if (Wants(view, "@log")) foreach (var log in _logs) client.Enqueue(log);
            SendAppRanking(client);
        }
        ViewChanged?.Invoke(client.Id, view);
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _listener?.Stop();
        lock (_gate)
            foreach (var client in _clients.Values)
                client.Complete();
        _shutdown.Dispose();
    }

    private sealed class Client(int id)
    {
        private readonly Channel<string> _lines = Channel.CreateBounded<string>(
            new BoundedChannelOptions(QueueLength) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public int Id { get; } = id;
        public bool LayoutSent { get; set; }
        public volatile PanelClientInfo Info = new() { Id = id };
        public ChannelReader<string> Lines => _lines.Reader;
        public void Enqueue(string line) => _lines.Writer.TryWrite(line);
        public void Complete() => _lines.Writer.TryComplete();
    }
}
