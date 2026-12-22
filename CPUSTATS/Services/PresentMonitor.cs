#if WINDOWS
using System.Runtime.Versioning;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace CPUSTATS.Services;

/// <summary>
/// Counts frames per process by listening for DXGI present events through ETW, the same source PresentMon uses.
/// It needs administrator rights, which the sensor service has. Results are keys in the telemetry metrics:
/// <c>fps.PID</c>, <c>fps.low.PID</c> (average of the slowest 1% of frames) and <c>fps.avg.PID</c> (since first seen).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PresentMonitor : IDisposable
{
    private const int PresentStart = 42;
    private const double WindowMs = 10_000;
    private static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");

    private readonly object _gate = new();
    private readonly Dictionary<int, Track> _tracks = [];
    private TraceEventSession? _session;
    private Thread? _thread;
    private DateTime _started;

    private sealed class Track
    {
        public readonly Queue<double> Times = new();
        public double First;
        public long Count;
    }

    public bool Running => _session is not null;

    /// <summary>Starts listening. Returns false without administrator rights or when tracing is unavailable.</summary>
    public bool Start()
    {
        if (_session is not null) return true;
        try
        {
            if (TraceEventSession.IsElevated() != true) return false;
            var session = new TraceEventSession("CPUSTATS-Present") { StopOnDispose = true };
            session.EnableProvider(Dxgi, TraceEventLevel.Informational, ulong.MaxValue);
            session.Source.AllEvents += OnEvent;
            _session = session;
            _started = DateTime.UtcNow;
            _thread = new Thread(() =>
            {
                try { session.Source.Process(); }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
            }) { IsBackground = true, Name = "CPUSTATS present events" };
            _thread.Start();
            return true;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void OnEvent(TraceEvent data)
    {
        if (data.ProviderGuid != Dxgi || (int)data.ID != PresentStart) return;
        var time = data.TimeStampRelativeMSec;
        lock (_gate)
        {
            if (!_tracks.TryGetValue(data.ProcessID, out var track))
                _tracks[data.ProcessID] = track = new Track { First = time };
            track.Count++;
            track.Times.Enqueue(time);
            while (track.Times.Count > 0 && time - track.Times.Peek() > WindowMs) track.Times.Dequeue();
        }
    }

    /// <summary>The busiest few processes as metric keys. Processes quiet for three seconds are dropped.</summary>
    public Dictionary<string, double> Snapshot()
    {
        var metrics = new Dictionary<string, double>();
        lock (_gate)
        {
            if (_tracks.Count == 0) return metrics;
            var newest = _tracks.Values.Where(track => track.Times.Count > 0).Select(track => track.Times.Last()).DefaultIfEmpty(0).Max();
            var results = new List<(int Pid, double Fps, double Low, double Average)>();
            foreach (var (pid, track) in _tracks.ToArray())
            {
                if (track.Times.Count < 3 || newest - track.Times.Last() > 3000)
                {
                    if (newest - (track.Times.Count > 0 ? track.Times.Last() : 0) > 15_000) _tracks.Remove(pid);
                    continue;
                }
                var times = track.Times.ToArray();
                var recent = times.Where(time => time >= times[^1] - 2000).ToArray();
                if (recent.Length < 3) continue;
                var fps = (recent.Length - 1) * 1000.0 / (recent[^1] - recent[0]);
                var deltas = new List<double>(times.Length - 1);
                for (var index = 1; index < times.Length; index++) deltas.Add(times[index] - times[index - 1]);
                deltas.Sort();
                var worst = deltas.Skip(Math.Max(0, deltas.Count - Math.Max(1, deltas.Count / 100))).Average();
                var span = times[^1] - track.First;
                results.Add((pid, fps, worst > 0 ? 1000.0 / worst : fps, span > 0 ? track.Count * 1000.0 / span : fps));
            }
            foreach (var item in results.Where(item => item.Fps >= 5).OrderByDescending(item => item.Fps).Take(4))
            {
                metrics[$"fps.{item.Pid}"] = Math.Round(item.Fps, 1);
                metrics[$"fps.low.{item.Pid}"] = Math.Round(item.Low, 1);
                metrics[$"fps.avg.{item.Pid}"] = Math.Round(item.Average, 1);
            }
        }
        return metrics;
    }

    public void Dispose()
    {
        try { _session?.Dispose(); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ObjectDisposedException) { }
        _session = null;
    }
}
#endif
