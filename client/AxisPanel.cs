using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace VirtualWheelClient;

/// <summary>
/// Colored bar meters for the four virtual G920 wheel axes (X steering,
/// Y accelerator, Z brake, Rz clutch). Steering is drawn around a centre
/// marker; pedals fill from the left (0 = released, 65535 = fully pressed).
/// </summary>
internal sealed class AxisPanel : Control
{
    private static readonly string[] Labels =
    {
        "X steering",
        "Y accelerator",
        "Z brake",
        "Rz clutch"
    };

    private static readonly bool[] Centered = { true, false, false, false };

    private static readonly Color[] Colors =
    {
        Color.FromArgb(0, 120, 170),    // X   blue
        Color.FromArgb(46, 158, 68),    // Y   green
        Color.FromArgb(214, 69, 69),    // Z   red
        Color.FromArgb(224, 138, 0)     // Rz  amber
    };

    private readonly int[] _values =
    {
        WheelProtocol.SteeringCentre, 0, 0, 0
    };

    public AxisPanel()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.UserPaint |
            ControlStyles.ResizeRedraw,
            true);
        TabStop = false;
    }

    [DefaultValue(false)]
    public bool ShowValues { get; set; } = true;

    public void SetValues(
        int steering,
        int throttle,
        int brake,
        int clutch)
    {
        int[] next =
        {
            Math.Clamp(steering, 0, 65535),
            Math.Clamp(throttle, 0, 65535),
            Math.Clamp(brake, 0, 65535),
            Math.Clamp(clutch, 0, 65535)
        };

        bool changed = false;
        for (int i = 0; i < next.Length; i++)
        {
            if (next[i] != _values[i])
            {
                _values[i] = next[i];
                changed = true;
            }
        }

        if (changed)
        {
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle area = ClientRectangle;
        if (area.Width <= 0 || area.Height <= 0)
        {
            return;
        }

        using (var background = new SolidBrush(Color.FromArgb(245, 246, 248)))
        {
            g.FillRectangle(background, area);
        }

        using (var border = new Pen(Color.FromArgb(190, 195, 202)))
        {
            g.DrawRectangle(border, 0, 0, area.Width - 1, area.Height - 1);
        }

        int columns = Labels.Length;
        int padding = 4;
        int usableWidth = area.Width - (padding * 2);
        if (usableWidth < columns * 80)
        {
            return;
        }

        float columnWidth = usableWidth / (float)columns;
        int trackHeight = 14;
        int trackTop = 24;

        using var labelFont = new Font("Segoe UI", 8f);
        using var valueFont = new Font("Segoe UI", 7.5f);
        using var textBrush = new SolidBrush(Color.FromArgb(70, 78, 90));
        using var centreFormat = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Near
        };

        for (int i = 0; i < columns; i++)
        {
            float colLeft = padding + (i * columnWidth);
            RectangleF colRect = new(colLeft, 2, columnWidth, 16);

            g.DrawString(Labels[i], labelFont, textBrush, colRect, centreFormat);

            int trackLeft = (int)Math.Round(colLeft + 7);
            int trackWidth = (int)Math.Round(columnWidth - 14);
            if (trackWidth < 24)
            {
                continue;
            }

            var track = new Rectangle(trackLeft, trackTop, trackWidth, trackHeight);

            using (var trackBrush = new SolidBrush(Color.FromArgb(222, 226, 232)))
            {
                g.FillRectangle(trackBrush, track);
            }

            using (var trackPen = new Pen(Color.FromArgb(160, 168, 178)))
            {
                g.DrawRectangle(trackPen, track.X, track.Y, track.Width - 1, track.Height - 1);
            }

            int value = _values[i];
            float fraction = value / 65535f;

            int midX = trackLeft + (trackWidth / 2);
            int knobX;
            int fillLeft;
            int fillWidth;

            if (Centered[i])
            {
                knobX = trackLeft + (int)Math.Round(fraction * (trackWidth - 1));
                knobX = Math.Clamp(knobX, trackLeft + 2, trackLeft + trackWidth - 3);

                using (var midPen = new Pen(Color.FromArgb(110, 118, 130), 1f))
                {
                    g.DrawLine(midPen, midX, trackTop - 3, midX, trackTop + trackHeight + 3);
                }

                fillLeft = Math.Min(midX, knobX);
                fillWidth = Math.Abs(knobX - midX);
            }
            else
            {
                knobX = trackLeft + (int)Math.Round(fraction * (trackWidth - 1));
                knobX = Math.Clamp(knobX, trackLeft + 2, trackLeft + trackWidth - 3);
                fillLeft = trackLeft;
                fillWidth = knobX - trackLeft;
            }

            using (var fillBrush = new SolidBrush(Colors[i]))
            {
                if (fillWidth > 0)
                {
                    g.FillRectangle(fillBrush, fillLeft, trackTop + 1, fillWidth, trackHeight - 1);
                }
            }

            using (var knobBrush = new SolidBrush(Colors[i]))
            {
                g.FillRectangle(knobBrush, knobX - 2, trackTop - 3, 5, trackHeight + 6);
            }

            if (ShowValues)
            {
                RectangleF valueRect = new(colLeft, trackTop + trackHeight + 4, columnWidth, 16);
                g.DrawString(value.ToString(), valueFont, textBrush, valueRect, centreFormat);
            }
        }
    }
}
