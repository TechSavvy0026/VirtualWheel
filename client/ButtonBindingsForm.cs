using System.Drawing;
using System.Windows.Forms;

namespace VirtualWheelClient;

/// <summary>
/// Dialog for binding any of the 19 Logitech G920 buttons to an iBus channel
/// (CH1..CH9) with an optional active-low inversion and press threshold.
/// </summary>
internal sealed class ButtonBindingsForm : Form
{
    private const int RowHeight = 31;

    private static readonly Color PressedColor = Color.FromArgb(0, 118, 0);

    private readonly ButtonBindingRow[] _rows = new ButtonBindingRow[WheelProtocol.ButtonCount];
    private readonly System.Windows.Forms.Timer _liveTimer = new() { Interval = 100 };
    private readonly ToolTip _rowToolTip = new();
    private readonly Func<int> _liveButtons;

    /// <summary>Bindings produced by pressing OK (sorted by button number).</summary>
    public List<ButtonBinding> Result { get; } = new();

    public ButtonBindingsForm(IReadOnlyList<ButtonBinding> current, Func<int> liveButtons)
    {
        _liveButtons = liveButtons;

        Text = "G920 Button Bindings";
        Font = new Font("Segoe UI", 9.5f);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(660, 580);
        BackColor = SystemColors.Control;

        var info = new Label
        {
            Location = new Point(12, 8),
            Size = new Size(636, 58),
            Text = "Bind any G920 button to any iBus channel CH1..CH9. Rows use the original Logitech G920 " +
                "button names; the number in brackets is the G920/DirectInput button number (DirectInput reports N-1). " +
                "The D-pad is a hat, not a button. Several buttons may share a channel; unbound buttons stay released. " +
                "Changes apply immediately when you press OK."
        };

        var buttonHeader = new Label
        {
            Text = "G920 button",
            Location = new Point(22, 70),
            AutoSize = true
        };

        var channelHeader = new Label
        {
            Text = "iBus input",
            Location = new Point(212, 70),
            AutoSize = true
        };

        var invertHeader = new Label
        {
            Text = "Active low",
            Location = new Point(352, 70),
            AutoSize = true
        };

        var thresholdHeader = new Label
        {
            Text = "Threshold",
            Location = new Point(464, 70),
            AutoSize = true
        };

        var liveHeader = new Label
        {
            Text = "Live",
            Location = new Point(556, 70),
            AutoSize = true
        };

        var panel = new Panel
        {
            Location = new Point(12, 92),
            Size = new Size(636, 426),
            AutoScroll = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = SystemColors.Window
        };

        for (int button = 1; button <= WheelProtocol.ButtonCount; button++)
        {
            int y = (button - 1) * RowHeight + 4;

            var label = new Label
            {
                Text = ButtonLabel(button),
                Location = new Point(8, y + 3),
                Size = new Size(186, 22),
                TextAlign = ContentAlignment.MiddleLeft
            };
            string tip = ButtonToolTip(button);
            if (tip.Length != 0)
            {
                _rowToolTip.SetToolTip(label, tip);
            }

            var channel = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(198, y),
                Size = new Size(126, 25)
            };
            channel.Items.Add("(not bound)");
            for (int ch = 0; ch < WheelProtocol.ChannelCount; ch++)
            {
                channel.Items.Add($"CH{ch + 1}");
            }

            var invert = new CheckBox
            {
                Text = "Active low",
                Location = new Point(334, y + 1),
                Size = new Size(100, 24)
            };

            var threshold = new NumericUpDown
            {
                Location = new Point(438, y),
                Size = new Size(84, 25),
                Minimum = 1,
                Maximum = 65535,
                Value = WheelProtocol.DefaultButtonThreshold,
                TextAlign = HorizontalAlignment.Right
            };

            var live = new Label
            {
                Text = "unbound",
                Location = new Point(532, y + 3),
                Size = new Size(80, 22),
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = SystemColors.GrayText
            };

            var row = new ButtonBindingRow(button, channel, invert, threshold, live);
            channel.SelectedIndexChanged += (_, _) =>
            {
                UpdateRowEnabled(row);
                UpdateRowLive(row);
            };

            panel.Controls.Add(label);
            panel.Controls.Add(channel);
            panel.Controls.Add(invert);
            panel.Controls.Add(threshold);
            panel.Controls.Add(live);
            _rows[button - 1] = row;
        }

        var resetButton = new Button
        {
            Text = "Reset defaults",
            Location = new Point(12, 532),
            Size = new Size(128, 30)
        };
        resetButton.Click += (_, _) => ApplyBindings(ButtonBinding.CreateDefaults());

        var clearButton = new Button
        {
            Text = "Clear all",
            Location = new Point(148, 532),
            Size = new Size(96, 30)
        };
        clearButton.Click += (_, _) => ApplyBindings(Array.Empty<ButtonBinding>());

        var okButton = new Button
        {
            Text = "OK",
            Location = new Point(450, 532),
            Size = new Size(96, 30)
        };
        okButton.Click += (_, _) => Accept();

        var cancelButton = new Button
        {
            Text = "Cancel",
            Location = new Point(552, 532),
            Size = new Size(96, 30),
            DialogResult = DialogResult.Cancel
        };

        CancelButton = cancelButton;

        Controls.Add(info);
        Controls.Add(buttonHeader);
        Controls.Add(channelHeader);
        Controls.Add(invertHeader);
        Controls.Add(thresholdHeader);
        Controls.Add(liveHeader);
        Controls.Add(panel);
        Controls.Add(resetButton);
        Controls.Add(clearButton);
        Controls.Add(okButton);
        Controls.Add(cancelButton);

        ApplyBindings(current);

        _liveTimer.Tick += (_, _) =>
        {
            foreach (ButtonBindingRow row in _rows)
            {
                UpdateRowLive(row);
            }
        };
        _liveTimer.Start();
    }

    /// <summary>
    /// Original Logitech G920 button name for each DirectInput button number,
    /// with the G920/DirectInput number kept in brackets so bindings stay easy
    /// to match against in-game button readouts. The G920 D-pad is a hat, not
    /// one of these buttons.
    /// </summary>
    private static string ButtonLabel(int button)
    {
        return button switch
        {
            1 => "A (1)",
            2 => "B (2)",
            3 => "X (3)",
            4 => "Y (4)",
            WheelProtocol.UpshiftButtonNumber => "RB - right paddle (5)",
            WheelProtocol.DownshiftButtonNumber => "LB - left paddle (6)",
            7 => "Menu (7)",
            8 => "View (8)",
            9 => "RSB - right stick (9)",
            10 => "LSB - left stick (10)",
            11 => "Xbox (11)",
            12 => "Reverse - shifter (12)",
            13 => "Gear 1 (13)",
            14 => "Gear 2 (14)",
            15 => "Gear 3 (15)",
            16 => "Gear 4 (16)",
            17 => "Gear 5 (17)",
            18 => "Gear 6 (18)",
            19 => "Reverse alt. / unused (19)",
            _ => $"Button {button}"
        };
    }

    private static string ButtonToolTip(int button)
    {
        return button switch
        {
            12 => "Button 12 is the Driving Force Shifter's Reverse gear on G920 hardware, " +
                "and is where most games expect G920 reverse.",
            19 => "Button 19 is a spare bit in the G920 report: current G920 hardware does not " +
                "use it (Reverse is button 12). Logitech's older shifter table lists Reverse as " +
                "button 19, so bind it here only if a game expects reverse there.",
            _ => string.Empty
        };
    }

    private void ApplyBindings(IEnumerable<ButtonBinding> bindings)
    {
        var map = new Dictionary<int, ButtonBinding>();
        foreach (ButtonBinding binding in bindings)
        {
            if (binding != null)
            {
                map[binding.Button] = binding;
            }
        }

        foreach (ButtonBindingRow row in _rows)
        {
            if (map.TryGetValue(row.Button, out ButtonBinding? binding))
            {
                row.Channel.SelectedIndex = Math.Clamp(binding.Channel + 1, 1, WheelProtocol.ChannelCount);
                row.Invert.Checked = binding.Invert;
                row.Threshold.Value = Math.Clamp(binding.Threshold, 1, 65535);
            }
            else
            {
                row.Channel.SelectedIndex = 0;
                row.Invert.Checked = false;
                row.Threshold.Value = WheelProtocol.DefaultButtonThreshold;
            }

            UpdateRowEnabled(row);
            UpdateRowLive(row);
        }
    }

    private static void UpdateRowEnabled(ButtonBindingRow row)
    {
        bool bound = row.Channel.SelectedIndex > 0;
        row.Invert.Enabled = bound;
        row.Threshold.Enabled = bound;
    }

    private void UpdateRowLive(ButtonBindingRow row)
    {
        if (row.Channel.SelectedIndex <= 0)
        {
            row.Live.Text = "unbound";
            row.Live.ForeColor = SystemColors.GrayText;
            return;
        }

        int mask = _liveButtons();
        bool pressed = (mask & (1 << (row.Button - 1))) != 0;
        row.Live.Text = pressed ? "pressed" : "released";
        row.Live.ForeColor = pressed ? PressedColor : SystemColors.GrayText;
    }

    private void Accept()
    {
        Result.Clear();
        foreach (ButtonBindingRow row in _rows)
        {
            if (row.Channel.SelectedIndex <= 0)
            {
                continue;
            }

            Result.Add(new ButtonBinding
            {
                Button = row.Button,
                Channel = row.Channel.SelectedIndex - 1,
                Invert = row.Invert.Checked,
                Threshold = (int)row.Threshold.Value
            });
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _liveTimer.Stop();
        _liveTimer.Dispose();
        _rowToolTip.Dispose();
        base.OnFormClosed(e);
    }

    private sealed class ButtonBindingRow
    {
        public ButtonBindingRow(
            int button,
            ComboBox channel,
            CheckBox invert,
            NumericUpDown threshold,
            Label live)
        {
            Button = button;
            Channel = channel;
            Invert = invert;
            Threshold = threshold;
            Live = live;
        }

        public int Button { get; }
        public ComboBox Channel { get; }
        public CheckBox Invert { get; }
        public NumericUpDown Threshold { get; }
        public Label Live { get; }
    }
}
