using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
namespace TwitchLite;

/// Shared look. Everything here is drawn once and repainted only when it changes: no animation, no transparency.
public static class Look
{
    public static readonly Color Page = Color.FromArgb(20, 20, 23), Bar = Color.FromArgb(28, 28, 32), Field = Color.FromArgb(42, 42, 48), Hover = Color.FromArgb(56, 56, 64), Accent = Color.FromArgb(139, 92, 246), AccentHover = Color.FromArgb(158, 118, 250), Ink = Color.FromArgb(236, 236, 240), Dim = Color.FromArgb(160, 160, 170);
    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int size);
    static readonly Icon icon = LoadIcon();
    static Icon LoadIcon() { using var s = typeof(Look).Assembly.GetManifestResourceStream("app.ico"); return s == null ? null : new Icon(s, 256, 256); }
    public static void Title(Form f) { if (icon != null) f.Icon = icon; void Go() { int on = 1, c = ColorTranslator.ToWin32(Bar); DwmSetWindowAttribute(f.Handle, 20, ref on, 4); DwmSetWindowAttribute(f.Handle, 35, ref c, 4); } if (f.IsHandleCreated) Go(); f.HandleCreated += (_, _) => Go(); }
    public static GraphicsPath Round(Rectangle r, int d) { var p = new GraphicsPath(); p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p; }
}

public class Btn : Control
{
    static readonly ToolTip tips = new(); bool accent; string glyph; bool over, down; Font icons;
    const TextFormatFlags F = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
    public Btn(string glyph, string text, string tip, Action click, bool accent = false, int width = 0)
    {
        Fixed = width;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true); SetStyle(ControlStyles.Selectable | ControlStyles.StandardDoubleClick, false);
        this.glyph = glyph; this.accent = accent; Text = text; Margin = new Padding(S(3), 0, S(3), 0); Cursor = Cursors.Hand; AccessibleRole = AccessibleRole.PushButton; Tip = tip; Click += (_, _) => click(); Fit();
    }
    int S(int v) => v * DeviceDpi / 96;
    public string Glyph { set { if (glyph == value) return; glyph = value; Invalidate(); } }
    /// Purple while whatever it switches is on.
    public bool On { get => accent; set { if (accent == value) return; accent = value; Invalidate(); } }
    public string Tip { set { tips.SetToolTip(this, value); AccessibleName = value; } }
    readonly int Fixed; // a set width turns this into a dropdown button with an arrow on the right
    void Fit() { icons?.Dispose(); icons = new Font("Segoe Fluent Icons", 11f); int w = S(20); if (glyph != "") w += S(16); if (Text != "") w += TextRenderer.MeasureText(Text, Font, Size.Empty, F).Width + (glyph != "" ? S(7) : 0); Size = new Size(Fixed > 0 ? S(Fixed) : w, S(32)); Invalidate(); }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); if (glyph != null) Fit(); }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); if (glyph != null) Fit(); }
    protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { over = down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Parent?.BackColor ?? Look.Bar); g.SmoothingMode = SmoothingMode.AntiAlias;
        var c = accent ? (over && !down ? Look.AccentHover : Look.Accent) : over && !down ? Look.Hover : Look.Field;
        using (var p = Look.Round(new Rectangle(0, 0, Width - 1, Height - 1), S(12))) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        int x = S(10); if (glyph != "") { TextRenderer.DrawText(g, glyph, icons, new Rectangle(x, S(1), S(18), Height), Color.White, F); x += S(23); }
        if (Text != "") TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x - (Fixed > 0 ? S(28) : 0), Height - S(1)), Color.White, F | (Fixed > 0 ? TextFormatFlags.EndEllipsis : 0));
        if (Fixed > 0) TextRenderer.DrawText(g, "\uE70D", icons, new Rectangle(Width - S(26), S(1), S(18), Height), Look.Dim, F);
    }
    protected override void Dispose(bool d) { if (d) icons?.Dispose(); base.Dispose(d); }
}

public class Slider : Control
{
    int v; public event Action Changed;
    public Slider() { SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true); SetStyle(ControlStyles.Selectable, false); Cursor = Cursors.Hand; AccessibleName = "Volume"; AccessibleRole = AccessibleRole.Slider; }
    int S(int x) => x * DeviceDpi / 96;
    public int Value { get => v; set { value = Math.Clamp(value, 0, 100); if (v == value) return; v = value; Invalidate(); Changed?.Invoke(); } }
    void At(int x) => Value = (int)Math.Round(100.0 * (x - S(7)) / Math.Max(1, Width - S(14)));
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) At(e.X); base.OnMouseDown(e); }
    protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) At(e.X); base.OnMouseMove(e); }
    protected override void OnMouseWheel(MouseEventArgs e) { Value += Math.Sign(e.Delta) * 5; base.OnMouseWheel(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(Parent?.BackColor ?? Look.Bar); g.SmoothingMode = SmoothingMode.AntiAlias; int h = S(4), y = (Height - h) / 2, x = S(7) + (Width - S(14)) * v / 100;
        using var a = new SolidBrush(Look.Accent); using var b = new SolidBrush(Look.Hover);
        using (var p = Look.Round(new Rectangle(S(7), y, Width - S(14), h), h)) g.FillPath(b, p); if (x > S(12)) using (var p = Look.Round(new Rectangle(S(7), y, x - S(7), h), h)) g.FillPath(a, p);
        g.FillEllipse(Brushes.White, x - S(6), Height / 2 - S(6), S(12), S(12));
    }
}

/// Rounded frame around a plain Windows text field.
public class Field : Panel
{
    readonly Control inner; int S(int v) => v * DeviceDpi / 96;
    public Field(Control inner, int width) { this.inner = inner; SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true); Size = new Size(S(width), S(32)); Margin = new Padding(S(3), 0, S(3), 0); inner.BackColor = Look.Field; inner.ForeColor = Look.Ink; Controls.Add(inner); Click += (_, _) => inner.Focus(); }
    protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); if (inner != null) inner.SetBounds(S(10), (Height - inner.Height) / 2, Width - S(inner is ComboBox ? 14 : 20), inner.Height); }
    protected override void OnPaint(PaintEventArgs e) { var g = e.Graphics; g.Clear(Parent?.BackColor ?? Look.Bar); g.SmoothingMode = SmoothingMode.AntiAlias; using var p = Look.Round(new Rectangle(0, 0, Width - 1, Height - 1), S(12)); using var b = new SolidBrush(Look.Field); g.FillPath(b, p); }
}
