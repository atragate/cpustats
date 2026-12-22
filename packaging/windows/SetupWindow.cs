using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

internal sealed class SetupWindow : Form
{
    private static readonly string[] Conflicts =
        { "CPUSTATS", "CPUSTATS-v1.0.0-windows-x64", "L280Studio", "PC Monitor" };
    private readonly string _package;
    private readonly Label _title = new Label();
    private readonly Label _status = new Label();
    private readonly Label _percent = new Label();
    private readonly Label _hint = new Label();
    private readonly Label _support = new Label();
    private readonly RichTextBox _notice = new RichTextBox();
    private readonly CheckBox _acknowledge = new CheckBox();
    private readonly SetupProgress _progress = new SetupProgress();
    private readonly Button _details = new Button { Text = "⌄  Details", FlatStyle = FlatStyle.Flat };
    private readonly Panel _detailsCard = new Panel { Visible = false };
    private readonly SetupLog _log = new SetupLog();
    private readonly Button _primary = new Button();
    private readonly Button _secondary = new Button();
    private readonly Button _close = new Button { Text = "Close" };
    private readonly Panel _header = new Panel { Dock = DockStyle.Top, Height = 120 };
    private readonly Label _brand = new Label();
    private readonly Label _release = new Label();
    private readonly FlowLayoutPanel _buttons = new FlowLayoutPanel
    {
        Dock = DockStyle.Bottom, Height = 62, Padding = new Padding(20, 10, 25, 8),
        FlowDirection = FlowDirection.RightToLeft
    };
    private Action _primaryAction;
    private Action _secondaryAction;
    private bool _busy, _filesInUse, _finished, _detailsExpanded = true, _removing;
    private int _stage;
    private Color _cardBorder;
    private Color _headerEnd;
    private volatile bool _cancel;
    private int _total, _position, _increment, _direction = 1;
    public int ExitCode { get; private set; }

    public SetupWindow(string package, string version)
    {
        _package = package;
        ExitCode = 1602;
        Text = "CPUSTATS Setup";
        Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(700, 640);
        MinimumSize = new Size(590, 580);
        Font = new Font("Segoe UI", 10);
        var mark = new PictureBox { Location = new Point(26, 24), Size = new Size(68, 68), SizeMode = PictureBoxSizeMode.Zoom, Image = Icon.ToBitmap() };
        _brand.Text = "CPUSTATS Setup";
        _brand.Location = new Point(112, 26);
        _brand.AutoSize = true;
        _brand.Font = new Font("Segoe UI", 20, FontStyle.Bold);
        _brand.BackColor = Color.Transparent;
        _release.Text = "Version " + new Version(version).ToString(3);
        _release.Location = new Point(113, 68);
        _release.Padding = new Padding(9, 4, 9, 4);
        _release.AutoSize = true;
        _release.SizeChanged += delegate { SetRoundedRegion(_release, 14); };
        _header.Controls.AddRange(new Control[] { mark, _brand, _release });
        _header.Paint += delegate(object sender, PaintEventArgs e)
        {
            using (var wash = new LinearGradientBrush(_header.ClientRectangle, _header.BackColor, _headerEnd, 0f))
                e.Graphics.FillRectangle(wash, _header.ClientRectangle);
        };

        _title.Font = new Font("Segoe UI", 18, FontStyle.Bold);
        _status.Font = new Font("Segoe UI", 11);
        _percent.Font = new Font("Segoe UI", 11, FontStyle.Bold);
        _percent.TextAlign = ContentAlignment.MiddleRight;
        _percent.AccessibleName = "Installation percentage";
        _hint.Font = new Font("Segoe UI", 10);
        _support.Font = new Font("Segoe UI", 9);
        _support.Text = "Please keep Setup open while Windows applies changes.";
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("InstallNotice.txt"))
        using (var reader = new StreamReader(stream))
            _notice.Text = reader.ReadToEnd();
        _notice.ReadOnly = true;
        _notice.ScrollBars = RichTextBoxScrollBars.Vertical;
        _notice.BorderStyle = BorderStyle.FixedSingle;
        _notice.Font = new Font("Segoe UI", 9);
        _notice.AccessibleName = "License, privacy, and usage notice";
        _acknowledge.Text = "I have read the license, privacy, and usage notice.";
        _acknowledge.AutoSize = false;
        _acknowledge.AccessibleName = _acknowledge.Text;
        _acknowledge.CheckedChanged += delegate { if (_acknowledge.Visible) _primary.Enabled = _acknowledge.Checked; };
        _details.FlatAppearance.BorderSize = 0;
        _details.Font = new Font("Segoe UI", 11);
        _details.TextAlign = ContentAlignment.MiddleLeft;
        _details.Cursor = Cursors.Hand;
        _details.AccessibleName = "Toggle installation details";
        _details.Click += delegate { SetDetailsExpanded(!_detailsExpanded); };
        _detailsCard.Controls.AddRange(new Control[] { _details, _log });
        _detailsCard.Paint += delegate(object sender, PaintEventArgs e)
        {
            using (var outline = RoundedOutline(_detailsCard.ClientRectangle, 12))
            using (var pen = new Pen(_cardBorder))
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.DrawPath(pen, outline);
            }
        };
        _detailsCard.SizeChanged += delegate { SetRoundedRegion(_detailsCard, 12); };
        Resize += delegate { LayoutContent(); };

        foreach (Button button in new[] { _close, _primary, _secondary })
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(96, 36);
            button.FlatStyle = FlatStyle.Flat;
            _buttons.Controls.Add(button);
        }
        _primary.Click += delegate { if (_primaryAction != null) _primaryAction(); };
        _secondary.Click += delegate { if (_secondaryAction != null) _secondaryAction(); };
        _close.Click += delegate { Close(); };
        CancelButton = _close;
        Controls.AddRange(new Control[] { _header, _title, _status, _progress, _percent, _hint, _support,
            _notice, _acknowledge, _detailsCard, _buttons });
        LayoutContent();
        ApplyTheme();
        ShowWelcome();
    }

    private void LayoutContent()
    {
        int inset = 26;
        int contentWidth = Math.Max(100, ClientSize.Width - inset * 2);
        _title.SetBounds(inset, 145, contentWidth, 42);
        _status.SetBounds(inset, 193, contentWidth, 42);
        _progress.SetBounds(inset, 247, Math.Max(80, contentWidth - 62), 14);
        _percent.SetBounds(ClientSize.Width - inset - 56, 235, 56, 36);
        _hint.SetBounds(inset, 282, contentWidth, 28);
        _support.SetBounds(inset, 312, contentWidth, 22);
        _notice.SetBounds(inset, 250, contentWidth, Math.Max(120, ClientSize.Height - _buttons.Height - 333));
        _acknowledge.SetBounds(inset, ClientSize.Height - _buttons.Height - 53, contentWidth, 40);
        _detailsCard.SetBounds(inset, 337, contentWidth,
            _detailsExpanded ? Math.Max(66, ClientSize.Height - _buttons.Height - 357) : 54);
        _details.SetBounds(14, 10, Math.Max(60, contentWidth - 28), 32);
        _log.SetBounds(12, 52, Math.Max(60, contentWidth - 24), Math.Max(20, _detailsCard.Height - 64));
    }

    private void SetDetailsExpanded(bool expanded)
    {
        _detailsExpanded = expanded;
        _details.Text = expanded ? "⌄  Details" : "›  Details";
        _log.Visible = expanded;
        LayoutContent();
    }

    private static GraphicsPath RoundedOutline(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        var edge = new Rectangle(bounds.X, bounds.Y, Math.Max(1, bounds.Width - 1), Math.Max(1, bounds.Height - 1));
        path.AddArc(edge.Left, edge.Top, diameter, diameter, 180, 90);
        path.AddArc(edge.Right - diameter, edge.Top, diameter, diameter, 270, 90);
        path.AddArc(edge.Right - diameter, edge.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(edge.Left, edge.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void SetRoundedRegion(Control control, int radius)
    {
        if (control.Width <= 0 || control.Height <= 0) return;
        using (var path = RoundedOutline(control.ClientRectangle, radius))
        {
            Region old = control.Region;
            control.Region = new Region(path);
            if (old != null) old.Dispose();
        }
    }

    private void ApplyTheme()
    {
        var theme = new SetupTheme();
        BackColor = theme.Window;
        ForeColor = theme.Text;
        _header.BackColor = theme.Header;
        _brand.ForeColor = theme.HeaderText;
        _release.ForeColor = theme.HeaderAccent;
        _release.BackColor = theme.Badge;
        _headerEnd = theme.HeaderEnd;
        _header.Invalidate();
        _buttons.BackColor = theme.Panel;
        _status.ForeColor = _hint.ForeColor = theme.Thumb;
        _support.ForeColor = theme.Thumb;
        _notice.BackColor = theme.Panel;
        _notice.ForeColor = theme.Text;
        _acknowledge.ForeColor = theme.Text;
        _percent.ForeColor = theme.Text;
        _detailsCard.BackColor = theme.Panel;
        _details.BackColor = theme.Panel;
        _details.ForeColor = theme.Text;
        _cardBorder = theme.Track;
        _detailsCard.Invalidate();
        foreach (Button button in new[] { _close, _primary, _secondary })
        {
            bool primary = button == _primary;
            button.BackColor = primary ? theme.Accent : theme.Window;
            button.ForeColor = primary ? theme.OnAccent : theme.Text;
            button.FlatAppearance.BorderColor = primary ? theme.Accent : theme.Track;
        }
        _progress.ApplyTheme(theme);
        _log.ApplyTheme(theme);
        if (IsHandleCreated) theme.ApplyTitleBar(Handle);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
        base.OnHandleDestroyed(e);
    }

    private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (IsHandleCreated && !IsDisposed)
        {
            try { BeginInvoke((Action)ApplyTheme); }
            catch (InvalidOperationException) { }
        }
    }

    private void ShowWelcome()
    {
        _progress.Visible = _percent.Visible = _hint.Visible = _support.Visible = _detailsCard.Visible = false;
        bool installed = WindowsInstaller.Installed;
        bool upgrade = !installed && WindowsInstaller.HasRelatedProduct;
        _notice.Visible = true;
        _acknowledge.Visible = !installed;
        _acknowledge.Checked = false;
        _title.Text = installed ? "Maintain CPUSTATS" : upgrade ? "Update CPUSTATS" : "Install CPUSTATS";
        _status.Text = installed
            ? "Repair the installed app or remove it from this computer."
            : "Setup installs CPUSTATS and the sensor driver needed for supported hardware readings.";
        SetActions(installed ? "Repair" : upgrade ? "Update" : "Install",
            () => CheckApps(installed ? "REINSTALL=ALL REINSTALLMODE=vomus" : "", false),
            installed ? "Uninstall" : null, () => CheckApps("REMOVE=ALL", true));
        _primary.Enabled = installed;
    }

    private static IEnumerable<Process> RunningApps()
    {
        return Conflicts.SelectMany(Process.GetProcessesByName);
    }

    private void CheckApps(string operation, bool remove)
    {
        _notice.Visible = _acknowledge.Visible = false;
        var names = new List<string>();
        foreach (Process process in RunningApps())
            using (process) names.Add(process.ProcessName);

        if (names.Count == 0)
        {
            Run(operation, remove);
            return;
        }

        _title.Text = "Close running apps";
        _status.Text = string.Join(", ", names.Distinct()) + " must be closed before Setup can continue.";
        SetActions("Retry", () => CheckApps(operation, remove), "End listed apps", () =>
        {
            try
            {
                foreach (Process process in RunningApps())
                    using (process)
                    {
                        if (!names.Contains(process.ProcessName) || process.HasExited) continue;
                        process.Kill();
                        process.WaitForExit(2000);
                    }
                CheckApps(operation, remove);
            }
            catch (Exception error) { _status.Text = "Close the listed apps and retry. " + error.Message; }
        });
    }

    private async void Run(string operation, bool remove)
    {
        _notice.Visible = _acknowledge.Visible = false;
        _cancel = _filesInUse = false;
        _removing = remove;
        _stage = 0;
        _busy = true;
        _title.Text = remove ? "Removing CPUSTATS" : operation.Contains("REINSTALL") ? "Repairing CPUSTATS" :
            WindowsInstaller.HasRelatedProduct ? "Updating CPUSTATS" : "Installing CPUSTATS";
        _status.Text = "Preparing Windows Installer…";
        _hint.Text = "Preparing the installation";
        _percent.Text = "0%";
        _progress.Value = 0;
        _progress.Marquee = true;
        _progress.Visible = _percent.Visible = _hint.Visible = _support.Visible = _detailsCard.Visible = true;
        SetDetailsExpanded(true);
        _log.Clear();
        AppendLog("Starting Windows Installer.");
        _close.Text = "Cancel";
        SetActions(null, null, null, null);
        int result;
        try { result = await Task.Run(() => WindowsInstaller.Run(_package, operation, OnInstallerMessage)); }
        catch (Exception error) { AppendLog(error.ToString()); result = 1603; }
        _busy = false;
        _close.Enabled = true;
        _close.Text = "Close";
        _progress.Marquee = false;
        ExitCode = result;

        if (result == 0 || result == 3010)
        {
            _finished = true;
            _progress.Value = 100;
            _percent.Text = "100%";
            _title.Text = remove ? "CPUSTATS removed" : "Setup complete";
            _status.Text = result == 3010 ? "Restart Windows to finish applying the changes."
                : remove ? "CPUSTATS has been removed from this computer." : "CPUSTATS is ready to open.";
            _hint.Text = "All changes are complete.";
            AppendLog(_status.Text);
            SetActions(remove ? null : "Finish and start", () =>
            {
                try { WindowsInstaller.LaunchDesktop(); Close(); }
                catch (Exception error) { _status.Text = error.Message; }
            }, null, null);
        }
        else
        {
            _title.Text = _filesInUse ? "Files are still in use" : _cancel ? "Setup canceled" : "Setup could not finish";
            _status.Text = _filesInUse ? "Close the apps using CPUSTATS files, then select Retry."
                : _cancel ? "You can retry the operation or close Setup."
                : "Windows Installer returned code " + result + ". See the details below.";
            _hint.Text = "Installation stopped. Review the details below.";
            SetDetailsExpanded(true);
            SetActions("Retry", () => CheckApps(operation, remove), null, null);
        }
    }

    private int OnInstallerMessage(IntPtr context, uint messageType, string message)
    {
        uint kind = messageType >> 24;
        if (kind == 5 || kind == 25)
        {
            _filesInUse = true;
            BeginInvoke((Action)(() => AppendLog("Files in use: " + message)));
            return 2;
        }
        if (_cancel) return 2;
        if (kind == 10)
        {
            UpdateProgress(message);
            // Not "handled" (0), not IDOK: the service configuration action of the package treats an
            // explicit answer to its progress messages as a failure and aborts the install with 1603.
            return 0;
        }
        if ((kind <= 3 || kind == 8 || kind == 9) && !string.IsNullOrWhiteSpace(message))
        {
            if (kind == 9 && _increment != 0)
            {
                _position += _direction * _increment;
                ShowProgress();
            }
            string text = kind == 8 ? FormatAction(message) : message.Trim();
            if (text.Length == 0) return 1;
            BeginInvoke((Action)(() =>
            {
                AppendLog(text);
                if (kind == 8)
                {
                    int stage = _removing ? 0 : StageFor(text);
                    if (stage > _stage) _stage = stage;
                    _status.Text = text + (_stage > 0 ? "  (Step " + _stage + " of 7)" : "");
                    _hint.Text = "Applying changes • " + text;
                }
            }));
        }
        if (kind == 6 || kind == 7) return 2;
        return 1;
    }

    private void UpdateProgress(string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        var fields = Regex.Matches(message, @"\d+:\s*(-?\d+)").Cast<Match>()
            .Select(match => int.Parse(match.Groups[1].Value)).ToArray();
        if (fields.Length < 2) return;
        switch (fields[0])
        {
            case 0:
                _total = fields[1];
                _direction = fields.Length > 2 && fields[2] == 1 ? -1 : 1;
                _position = _direction == 1 ? 0 : _total;
                _increment = 0;
                break;
            case 1: _increment = fields.Length > 2 && fields[2] == 1 ? fields[1] : 0; break;
            case 2: _position += _direction * fields[1]; break;
            case 3: _total += fields[1]; break;
        }
        ShowProgress();
    }

    private void ShowProgress()
    {
        if (_total <= 0) return;
        int value = (int)Math.Max(0, Math.Min(100, 100L * _position / _total));
        BeginInvoke((Action)(() =>
        {
            _progress.Marquee = false;
            _progress.Value = value;
            _percent.Text = value + "%";
        }));
    }

    private void AppendLog(string text)
    {
        _log.AppendLine(DateTime.Now.ToString("HH:mm:ss") + "  " + text.Trim());
    }

    private static string FormatAction(string message)
    {
        var action = Regex.Match(message.Trim(), @"^Action\s+\d{1,2}:\d{2}:\d{2}:\s*(?<name>[^.]+)\.\s*(?<label>.*)$");
        if (!action.Success) return message.Trim();
        string name = action.Groups["name"].Value;
        string label = Regex.Replace(action.Groups["label"].Value, @"\s+\p{Lu}[\w ]*:\s*\[\d+\]", "").Trim();
        if (label.Length != 0) return label;
        if (name.StartsWith("Wix4", StringComparison.Ordinal)) return "";
        return Regex.Replace(name, @"(?<=[a-z])(?=[A-Z])", " ");
    }

    private static int StageFor(string action)
    {
        string text = action.ToLowerInvariant();
        if (text.Contains("stopping services")) return 1;
        if (text.Contains("copying new files")) return 2;
        if (text.Contains("preparing hardware sensor driver")) return 3;
        if (text.Contains("creating shortcuts")) return 4;
        if (text.Contains("writing system registry values")) return 5;
        if (text.Contains("installing new services")) return 6;
        if (text.Contains("starting services")) return 7;
        return 0;
    }

    private void SetActions(string primary, Action primaryAction, string secondary, Action secondaryAction)
    {
        _primaryAction = primaryAction;
        _secondaryAction = secondaryAction;
        _primary.Text = primary;
        _primary.Visible = primary != null;
        _secondary.Text = secondary;
        _secondary.Visible = secondary != null;
        AcceptButton = primary == null ? null : _primary;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            _cancel = true;
            _close.Enabled = false;
            _status.Text = "Canceling and rolling back changes…";
        }
        else if (!_finished && ExitCode == 0) ExitCode = 1602;
        base.OnFormClosing(e);
    }
}
