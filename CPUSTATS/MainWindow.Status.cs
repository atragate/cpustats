using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CPUSTATS.Services;
using CPUSTATS.Services.Phones;

namespace CPUSTATS;

public sealed partial class MainWindow
{
    private (LinkHealth Level, string Text) _sensorLight = (LinkHealth.Waiting, "Checking");
    private bool _sensorProbeRunning;
    private DispatcherTimer? _lightTimer;

    private void StartServiceLights()
    {
        if (!OperatingSystem.IsWindows())
        {
            SensorDot.IsVisible = SensorState.IsVisible = CompactSensorDot.IsVisible = false;
        }
        _lightTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _lightTimer.Tick += (_, _) => ProbeSensors();
        _lightTimer.Start();
        Closed += (_, _) => _lightTimer.Stop();
        ProbeSensors();
        UpdateServiceLights();
    }

    private async void ProbeSensors()
    {
        if (!OperatingSystem.IsWindows() || _sensorProbeRunning || _closed) return;
        _sensorProbeRunning = true;
#if WINDOWS
        try { _sensorLight = await Task.Run(WindowsSensorService.Probe); }
        finally { _sensorProbeRunning = false; }
#else
        await Task.CompletedTask;
        _sensorProbeRunning = false;
#endif
        UpdateServiceLights();
    }

    private void UpdateServiceLights()
    {
        if (_closed) return;
        SetLight(SensorDot, CompactSensorDot, SensorState, "Sensors", _sensorLight.Level, _sensorLight.Text);
        var hub = _phones;
        var adbLevel = hub?.Health ?? LinkHealth.Waiting;
        var adbText = adbLevel switch
        {
            LinkHealth.Ok => "Connected",
            LinkHealth.Waiting => hub?.Status.Contains("Allow USB", StringComparison.Ordinal) == true ? "Allow on phone" : "No phone",
            _ => "Not working",
        };
        SetLight(AdbDot, CompactAdbDot, AdbState, "Phones (adb)", adbLevel, adbText);
        if (hub is not null) ToolTip.SetTip(AdbDot, hub.Status);
    }

    private static void SetLight(Border dot, Border compact, TextBlock state, string name, LinkHealth level, string text)
    {
        var color = level switch
        {
            LinkHealth.Ok => Color.Parse("#3DDC97"),
            LinkHealth.Waiting => Color.Parse("#FFB547"),
            _ => Color.Parse("#FF5C6C"),
        };
        var glow = BoxShadows.Parse($"0 0 9 2 #{(byte)0x99:X2}{color.R:X2}{color.G:X2}{color.B:X2}");
        foreach (var target in new[] { dot, compact })
        {
            target.Background = new SolidColorBrush(color);
            target.BoxShadow = glow;
            ToolTip.SetTip(target, $"{name}: {text}");
        }
        state.Text = text;
    }
}
