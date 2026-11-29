using System.Globalization;

namespace DesktopAmbient;

internal sealed class NumberField : Panel
{
    private readonly TextBox input;
    private readonly string format;
    private readonly int decimalPlaces;
    private decimal value;

    internal decimal Minimum { get; }
    internal decimal Maximum { get; }
    internal event EventHandler? ValueChanged;

    internal decimal Value
    {
        get => value;
        set
        {
            var next = Math.Clamp(value, Minimum, Maximum);
            var changed = this.value != next;
            this.value = next;
            var text = FormatValue();
            if (input.Text != text) input.Text = text;
            if (changed) ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal NumberField(string label, decimal minimum, decimal maximum, int decimalPlaces = 0)
    {
        Minimum = minimum;
        Maximum = maximum;
        this.decimalPlaces = decimalPlaces;
        format = $"F{decimalPlaces}";
        TabStop = false;
        SetStyle(ControlStyles.ResizeRedraw, true);
        AmbientTheme.Field(this);
        input = new TextBox
        {
            AccessibleName = label,
            BorderStyle = BorderStyle.None,
            TextAlign = HorizontalAlignment.Right,
            MaxLength = 16
        };
        AmbientTheme.Field(input);
        Controls.Add(input);
        Value = 0;
        input.Leave += (_, _) => { Commit(); Invalidate(); };
        input.Enter += (_, _) => Invalidate();
        input.PreviewKeyDown += (_, e) =>
        {
            if (e.KeyCode is Keys.Up or Keys.Down) e.IsInputKey = true;
        };
        input.KeyDown += (_, e) =>
        {
            switch (e.KeyCode)
            {
                case Keys.Enter: Commit(); break;
                case Keys.Escape: input.Text = FormatValue(); break;
                case Keys.Up: Step(1); break;
                case Keys.Down: Step(-1); break;
                default: return;
            }
            e.SuppressKeyPress = true;
        };
    }

    private string FormatValue() => Value.ToString(format, CultureInfo.CurrentCulture);

    internal void ShowLayoutValue(float layoutValue) =>
        Value = float.IsNaN(layoutValue) ? Minimum : (decimal)Math.Clamp(layoutValue, (float)Minimum, (float)Maximum);

    private void Commit()
    {
        if (input.Text == FormatValue()) return;
        var next = decimal.TryParse(input.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var parsed)
            ? Math.Clamp(parsed, Minimum, Maximum) : Value;
        Value = decimal.Round(next, decimalPlaces);
    }

    private void Step(int direction)
    {
        Commit();
        Value += direction;
        input.SelectAll();
    }

    protected override void OnLayout(LayoutEventArgs args)
    {
        base.OnLayout(args);
        var inset = LogicalToDeviceUnits(8);
        var height = input.PreferredHeight;
        input.SetBounds(inset, Math.Max(0, (ClientSize.Height - height) / 2),
            Math.Max(0, ClientSize.Width - inset * 2), height);
    }

    protected override void OnPaint(PaintEventArgs args)
    {
        base.OnPaint(args);
        using var pen = new Pen(input.Focused ? AmbientTheme.Accent : AmbientTheme.Border);
        args.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    protected override void OnClick(EventArgs args)
    {
        base.OnClick(args);
        input.Focus();
    }
}
