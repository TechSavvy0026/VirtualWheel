using System.Drawing;
using System.IO.Ports;
using System.Windows.Forms;

namespace VirtualWheelClient;

internal sealed class MainForm : Form
{
    private static readonly Color OkColor = Color.FromArgb(0, 118, 0);
    private static readonly Color ErrorColor = Color.FromArgb(182, 32, 32);
    private static readonly Color WarnColor = Color.FromArgb(176, 98, 0);
    private static readonly Color IdleColor = SystemColors.GrayText;

    private readonly AppSettings _settings;
    private readonly WheelBridge _bridge;
    private readonly bool _startMinimized;
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 100 };
    private readonly ToolTip _toolTip = new();

    private readonly Label _hidValue = new();
    private readonly Label _serialValue = new();
    private readonly Label _failsafeLabel = new();
    private readonly ComboBox _portCombo = new();
    private readonly Button _refreshButton = new();
    private readonly Button _connectButton = new();
    private readonly CheckBox _invertCheck = new();
    private readonly CheckBox _startupCheck = new();
    private readonly Button _buttonsButton = new();
    private readonly AxisPanel _axesPanel = new();
    private readonly Label _valuesLabel = new();
    private readonly Label _statsLabel = new();
    private readonly TextBox _logBox = new();

    private NotifyIcon? _trayIcon;
    private ContextMenuStrip? _trayMenu;
    private bool _balloonShown;
    private bool _updatingStartupCheck;
    private int _logLineCount;

    public MainForm(bool startMinimized = false)
    {
        _startMinimized = startMinimized;
        _settings = AppSettings.Load();
        _settings.Normalize();
        _bridge = new WheelBridge(_settings);

        BuildUi();
        PopulatePorts(_settings.ComPort);
        _invertCheck.Checked = _settings.InvertSteering;
        _startupCheck.Checked = AutoStart.IsEnabled;
        _startupCheck.CheckedChanged += (_, _) => OnStartupCheckChanged();
        UpdateAxesToolTip();

        _trayIcon = CreateTrayIcon();

        if (_startMinimized)
        {
            // Sign-in launch: start minimized. With MinimizeToTray enabled, the
            // normal OnResize path hides the window in the notification area
            // without showing the "still running" balloon.
            if (_settings.MinimizeToTray)
            {
                ShowInTaskbar = false;
            }

            WindowState = FormWindowState.Minimized;
            _balloonShown = true;
        }

        _bridge.Start();
        if (_settings.AutoConnect)
        {
            _bridge.SetPort(_settings.ComPort);
            _bridge.SetSerialDesired(true);
        }

        _uiTimer.Tick += (_, _) => UpdateUi();
        _uiTimer.Start();
        UpdateUi();
    }

    private void BuildUi()
    {
        Text = "G920 Virtual Racing Wheel";
        Icon = SystemIcons.Application;
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(800, 570);
        MinimumSize = new Size(760, 520);
        BackColor = SystemColors.Control;

        // ------------------------------------------------------------------
        // Status group
        // ------------------------------------------------------------------
        var statusGroup = new GroupBox
        {
            Text = "Status",
            Location = new Point(12, 10),
            Size = new Size(776, 118),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };

        var hidCaption = new Label
        {
            Text = "Virtual wheel HID:",
            Location = new Point(14, 24),
            AutoSize = true
        };

        ConfigureValueLabel(_hidValue, new Point(140, 24));

        var serialCaption = new Label
        {
            Text = "Arduino serial:",
            Location = new Point(14, 52),
            AutoSize = true
        };

        ConfigureValueLabel(_serialValue, new Point(140, 52));

        _failsafeLabel.Location = new Point(140, 80);
        _failsafeLabel.Size = new Size(620, 20);
        _failsafeLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _failsafeLabel.AutoSize = false;
        _failsafeLabel.AutoEllipsis = true;
        _failsafeLabel.TextAlign = ContentAlignment.MiddleLeft;
        _failsafeLabel.ForeColor = WarnColor;
        _failsafeLabel.Text = string.Empty;
        _failsafeLabel.Visible = false;

        statusGroup.Controls.Add(hidCaption);
        statusGroup.Controls.Add(_hidValue);
        statusGroup.Controls.Add(serialCaption);
        statusGroup.Controls.Add(_serialValue);
        statusGroup.Controls.Add(_failsafeLabel);

        // ------------------------------------------------------------------
        // Controls row
        // ------------------------------------------------------------------
        var portLabel = new Label
        {
            Text = "COM port:",
            Location = new Point(14, 142),
            AutoSize = true
        };

        _portCombo.Location = new Point(84, 138);
        _portCombo.Size = new Size(96, 25);
        _portCombo.DropDownStyle = ComboBoxStyle.DropDown;
        _portCombo.MaxDropDownItems = 12;
        _portCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left;

        _refreshButton.Text = "Refresh";
        _refreshButton.Location = new Point(186, 137);
        _refreshButton.Size = new Size(68, 27);
        _refreshButton.Click += (_, _) => PopulatePorts(_settings.ComPort);

        _connectButton.Text = "Connect";
        _connectButton.Location = new Point(260, 137);
        _connectButton.Size = new Size(100, 27);
        _connectButton.Click += (_, _) => ToggleConnect();

        _invertCheck.Text = "Invert steering direction";
        _invertCheck.Location = new Point(380, 141);
        _invertCheck.AutoSize = true;
        _invertCheck.CheckedChanged += (_, _) =>
        {
            _bridge.SetInvert(_invertCheck.Checked);
            _settings.InvertSteering = _invertCheck.Checked;
        };

        _startupCheck.Text = "Start with Windows";
        _startupCheck.Location = new Point(558, 141);
        _startupCheck.AutoSize = true;

        _buttonsButton.Text = "Buttons...";
        _buttonsButton.Location = new Point(700, 137);
        _buttonsButton.Size = new Size(88, 27);
        _buttonsButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _buttonsButton.Click += (_, _) => EditButtonBindings();

        // ------------------------------------------------------------------
        // Colored G920 axis meters (X steering, Y accelerator, Z brake, Rz clutch)
        // ------------------------------------------------------------------
        _axesPanel.Location = new Point(14, 174);
        _axesPanel.Size = new Size(772, 64);
        _axesPanel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _valuesLabel.Location = new Point(14, 242);
        _valuesLabel.AutoSize = false;
        _valuesLabel.Size = new Size(772, 42);
        _valuesLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _valuesLabel.Text = "Raw CH1: 32767   ->   Wheel X: 32767";

        _statsLabel.Location = new Point(400, 244);
        _statsLabel.Size = new Size(386, 20);
        _statsLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _statsLabel.TextAlign = ContentAlignment.MiddleRight;
        _statsLabel.Text = "Frames: 0   Bad bytes: 0   Rate: 0.0 Hz";

        // ------------------------------------------------------------------
        // Activity log
        // ------------------------------------------------------------------
        var logLabel = new Label
        {
            Text = "Activity",
            Location = new Point(14, 284),
            AutoSize = true
        };

        _logBox.Location = new Point(14, 304);
        _logBox.Size = new Size(772, 252);
        _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.BackColor = SystemColors.Window;
        _logBox.Font = new Font("Consolas", 9f);
        _logBox.TabStop = false;

        Controls.Add(statusGroup);
        Controls.Add(portLabel);
        Controls.Add(_portCombo);
        Controls.Add(_refreshButton);
        Controls.Add(_connectButton);
        Controls.Add(_invertCheck);
        Controls.Add(_startupCheck);
        Controls.Add(_buttonsButton);
        Controls.Add(_axesPanel);
        Controls.Add(_valuesLabel);
        Controls.Add(_statsLabel);
        Controls.Add(logLabel);
        Controls.Add(_logBox);
    }

    private static void ConfigureValueLabel(Label label, Point location)
    {
        label.Location = location;
        label.Size = new Size(580, 20);
        label.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        label.AutoSize = false;
        label.AutoEllipsis = true;
        label.TextAlign = ContentAlignment.MiddleLeft;
        label.Text = "...";
    }

    private NotifyIcon CreateTrayIcon()
    {
        _trayMenu = new ContextMenuStrip();
        _trayMenu.Items.Add("Open Virtual Wheel", null, (_, _) => RestoreFromTray());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("Exit", null, (_, _) => Close());

        var icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "G920 Virtual Racing Wheel",
            ContextMenuStrip = _trayMenu,
            Visible = true
        };

        icon.DoubleClick += (_, _) => RestoreFromTray();
        return icon;
    }

    private void PopulatePorts(string preferred)
    {
        string current = _portCombo.Text.Trim();
        if (current.Length == 0)
        {
            current = preferred;
        }

        string[] ports;
        try
        {
            ports = SerialPort.GetPortNames()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            ports = Array.Empty<string>();
        }

        _portCombo.BeginUpdate();
        try
        {
            _portCombo.Items.Clear();
            foreach (string port in ports)
            {
                _portCombo.Items.Add(port);
            }

            if (preferred.Length > 0 &&
                !ports.Contains(preferred, StringComparer.OrdinalIgnoreCase))
            {
                _portCombo.Items.Add(preferred);
            }

            if (current.Length > 0)
            {
                _portCombo.Text = current;
            }
            else if (_portCombo.Items.Count > 0)
            {
                _portCombo.SelectedIndex = 0;
            }
        }
        finally
        {
            _portCombo.EndUpdate();
        }
    }

    private void ToggleConnect()
    {
        BridgeSnapshot snapshot = _bridge.GetSnapshot();

        if (snapshot.SerialDesired)
        {
            _bridge.SetSerialDesired(false);
            return;
        }

        string port = _portCombo.Text.Trim();
        if (port.Length == 0)
        {
            MessageBox.Show(
                this,
                "Select or type a COM port (for example COM6).",
                "G920 Virtual Racing Wheel",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        _settings.ComPort = port;
        _bridge.SetPort(port);
        _bridge.SetSerialDesired(true);
    }

    private void UpdateAxesToolTip()
    {
        string clutchSource = _bridge.ClutchChannel >= 0
            ? $"Rz clutch=CH{_bridge.ClutchChannel + 1}"
            : "Rz clutch=disabled (released)";
        _toolTip.SetToolTip(
            _axesPanel,
            $"Axis sources: X steering=CH{_bridge.Channel + 1}, " +
            $"Y accelerator=CH{_bridge.ThrottleChannel + 1}, " +
            $"Z brake=CH{_bridge.BrakeChannel + 1}, {clutchSource}; " +
            DescribeButtonBindings() + ".");
        _toolTip.SetToolTip(
            _buttonsButton,
            "Choose which iBus channel drives each of the 19 Logitech G920 buttons");
    }

    private string DescribeButtonBindings()
    {
        List<ButtonBinding> bindings = _settings.ButtonBindings;
        if (bindings.Count == 0)
        {
            return "buttons: none bound";
        }

        var parts = new List<string>();
        foreach (ButtonBinding binding in bindings)
        {
            string text = $"CH{binding.Channel + 1}->button {binding.Button}";
            if (binding.Invert)
            {
                text += " (active low)";
            }

            if (binding.Threshold != WheelProtocol.DefaultButtonThreshold)
            {
                text += $" >= {binding.Threshold}";
            }

            parts.Add(text);
        }

        return "buttons: " + string.Join(", ", parts);
    }

    private void EditButtonBindings()
    {
        using var dialog = new ButtonBindingsForm(
            _settings.ButtonBindings,
            () => _bridge.GetSnapshot().OutputButtons);

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _settings.ButtonBindings = ButtonBinding.NormalizeList(dialog.Result);
        _bridge.SetButtonBindings(_settings.ButtonBindings);
        UpdateAxesToolTip();

        AppendLog(_settings.ButtonBindings.Count == 0
            ? "Button bindings updated: all 19 G920 buttons unbound"
            : $"Button bindings updated: {_settings.ButtonBindings.Count} of {WheelProtocol.ButtonCount} G920 buttons bound " +
              $"({DescribeButtonBindings()})");

        string port = _portCombo.Text.Trim();
        if (port.Length > 0)
        {
            _settings.ComPort = port;
        }

        _settings.InvertSteering = _invertCheck.Checked;

        try
        {
            _settings.Save();
        }
        catch
        {
            // The bindings are already active; failing to save must not break them.
        }
    }

    private void UpdateUi()
    {
        BridgeSnapshot snapshot = _bridge.GetSnapshot();

        _hidValue.Text = snapshot.HidMessage;
        _hidValue.ForeColor = snapshot.HidConnected
            ? OkColor
            : (snapshot.HidHidden ? IdleColor : ErrorColor);

        _serialValue.Text = snapshot.SerialMessage;
        _serialValue.ForeColor = snapshot.SerialConnected
            ? OkColor
            : (snapshot.SerialDesired ? WarnColor : IdleColor);

        _toolTip.SetToolTip(_hidValue, snapshot.HidMessage);
        _toolTip.SetToolTip(_serialValue, snapshot.SerialMessage);

        _failsafeLabel.Visible = snapshot.FailsafeActive;
        _failsafeLabel.Text = snapshot.FailsafeActive
            ? "No fresh serial data - all axes and buttons are held neutral (failsafe)."
            : string.Empty;

        _axesPanel.SetValues(
            snapshot.OutputSteering,
            snapshot.OutputThrottle,
            snapshot.OutputBrake,
            snapshot.OutputClutch);

        _valuesLabel.Text =
            $"Raw CH{_bridge.Channel + 1}: {snapshot.RawSteering}   ->   Wheel X: {snapshot.OutputSteering}" +
            Environment.NewLine +
            $"Y accel: {snapshot.OutputThrottle}   Z brake: {snapshot.OutputBrake}   " +
            $"Rz clutch: {snapshot.OutputClutch}   " +
            $"Buttons: 0x{snapshot.OutputButtons:X4}";
        _statsLabel.Text =
            $"Frames: {snapshot.ValidFrames:N0}   Bad bytes: {snapshot.BadBytes:N0}   Rate: {snapshot.FramesPerSecond:0.0} Hz";

        _connectButton.Text = snapshot.SerialDesired ? "Disconnect" : "Connect";
        _portCombo.Enabled = !snapshot.SerialDesired;
        _refreshButton.Enabled = !snapshot.SerialDesired;

        while (_bridge.TryDequeueLog(out string line))
        {
            AppendLog(line);
        }
    }

    private void AppendLog(string line)
    {
        if (_logLineCount >= 400)
        {
            _logBox.Clear();
            _logLineCount = 0;
        }

        _logBox.AppendText(line + Environment.NewLine);
        _logLineCount++;
    }

    private void OnStartupCheckChanged()
    {
        if (_updatingStartupCheck)
        {
            return;
        }

        bool enable = _startupCheck.Checked;
        bool ok = enable ? AutoStart.TryEnable(out string error) : AutoStart.TryDisable(out error);
        if (!ok)
        {
            _updatingStartupCheck = true;
            _startupCheck.Checked = !enable;
            _updatingStartupCheck = false;

            MessageBox.Show(
                this,
                "Could not update the Windows startup shortcut:\n\n" + error,
                "G920 Virtual Racing Wheel",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        AppendLog(enable
            ? "Start with Windows enabled - opens minimized to the tray at sign-in"
            : "Start with Windows disabled - startup shortcut removed");
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }

        Activate();
        BringToFront();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        if (_startMinimized && _settings.MinimizeToTray && _trayIcon != null)
        {
            Hide();
            ShowInTaskbar = false;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);

        if (WindowState == FormWindowState.Minimized && _settings.MinimizeToTray && _trayIcon != null && Visible)
        {
            Hide();
            ShowInTaskbar = false;

            if (!_balloonShown)
            {
                _balloonShown = true;
                _trayIcon.ShowBalloonTip(
                    2500,
                    "G920 Virtual Racing Wheel",
                    "Still running in the notification area. Steering stays active while minimized.",
                    ToolTipIcon.Info);
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel)
        {
            return;
        }

        _uiTimer.Stop();

        string port = _portCombo.Text.Trim();
        if (port.Length > 0)
        {
            _settings.ComPort = port;
        }

        _settings.InvertSteering = _invertCheck.Checked;

        try
        {
            _settings.Save();
        }
        catch
        {
            // Failing to save preferences must not prevent a clean shutdown.
        }

        _bridge.Dispose();

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _trayMenu?.Dispose();
        _trayMenu = null;

        _uiTimer.Dispose();
        _toolTip.Dispose();
    }
}
