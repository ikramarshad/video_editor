namespace VideoEditor;

/// <summary>Dark look shared by every window.</summary>
public static class Theme
{
    public static readonly Color Bg = Color.FromArgb(15, 17, 23);
    public static readonly Color Panel = Color.FromArgb(23, 26, 35);
    public static readonly Color Panel2 = Color.FromArgb(31, 35, 48);
    public static readonly Color Line = Color.FromArgb(42, 47, 61);
    public static readonly Color Text = Color.FromArgb(230, 232, 239);
    public static readonly Color Muted = Color.FromArgb(138, 145, 165);
    public static readonly Color Accent = Color.FromArgb(139, 92, 246);
    public static readonly Color Good = Color.FromArgb(74, 222, 128);
    public static readonly Color Warn = Color.FromArgb(250, 204, 21);
    public static readonly Color Bad = Color.FromArgb(248, 113, 113);
    public static readonly Font UiFont = new("Segoe UI", 9.5f);
    public static readonly Font Bold = new("Segoe UI Semibold", 9.5f);
    public static readonly Font Title = new("Segoe UI Semibold", 12f);

    public static void Apply(Control root)
    {
        root.BackColor = root is TextBoxBase or ComboBox or NumericUpDown or ListView or DataGridView ? Panel2 : root.BackColor == SystemColors.Control || root is Form ? Bg : root.BackColor;
        root.ForeColor = Text;
        if (root is Form f) f.Font = UiFont;
        switch (root)
        {
            case Button b:
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderColor = Line;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(45, 50, 66);
                b.BackColor = b.Tag as string == "primary" ? Accent : Panel2;
                b.Cursor = Cursors.Hand;
                break;
            case TextBox t: t.BorderStyle = BorderStyle.FixedSingle; break;
            case ComboBox c: c.FlatStyle = FlatStyle.Flat; break;
            case DataGridView g: StyleGrid(g); break;
            case ListView l: l.BorderStyle = BorderStyle.None; break;
            case TabPage tp: tp.BackColor = Bg; break;
            case GroupBox gb: gb.ForeColor = Muted; break;
            case Label lb when lb.Tag as string == "muted": lb.ForeColor = Muted; break;
            case Label lb when lb.Tag as string == "title": lb.Font = Title; break;
        }
        foreach (Control c in root.Controls) Apply(c);
    }

    public static void StyleGrid(DataGridView g)
    {
        g.BackgroundColor = Panel;
        g.BorderStyle = BorderStyle.None;
        g.GridColor = Line;
        g.EnableHeadersVisualStyles = false;
        g.ColumnHeadersDefaultCellStyle.BackColor = Panel2;
        g.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
        g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Panel2;
        g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        g.DefaultCellStyle.BackColor = Panel;
        g.DefaultCellStyle.ForeColor = Text;
        g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(76, 52, 140);
        g.DefaultCellStyle.SelectionForeColor = Color.White;
        g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(27, 30, 41);
        g.RowHeadersVisible = false;
    }

    public static Button Btn(string text, EventHandler onClick, bool primary = false, int width = 0)
    {
        // always grows to fit its text (large fonts / 150% scaling); width is only a minimum
        var b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(width, 30), Height = 30,
            Padding = new Padding(8, 0, 8, 0), Tag = primary ? "primary" : null, Margin = new Padding(3) };
        b.Click += onClick;
        return b;
    }

    public static Label Lbl(string text, bool muted = false, bool title = false) =>
        new() { Text = text, AutoSize = true, Tag = title ? "title" : muted ? "muted" : null, Margin = new Padding(3, 7, 3, 3) };

    /// <summary>Dark menu and status bar colours.</summary>
    public sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.Enabled ? Text : Muted; base.OnRenderItemText(e); }
        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Text; base.OnRenderArrow(e); }
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin => Panel;
        public override Color MenuStripGradientEnd => Panel;
        public override Color ToolStripDropDownBackground => Panel;
        public override Color ImageMarginGradientBegin => Panel;
        public override Color ImageMarginGradientMiddle => Panel;
        public override Color ImageMarginGradientEnd => Panel;
        public override Color MenuItemSelected => Color.FromArgb(45, 50, 66);
        public override Color MenuItemSelectedGradientBegin => Color.FromArgb(45, 50, 66);
        public override Color MenuItemSelectedGradientEnd => Color.FromArgb(45, 50, 66);
        public override Color MenuItemPressedGradientBegin => Panel2;
        public override Color MenuItemPressedGradientEnd => Panel2;
        public override Color MenuItemBorder => Line;
        public override Color MenuBorder => Line;
        public override Color SeparatorDark => Line;
        public override Color SeparatorLight => Line;
        public override Color StatusStripGradientBegin => Panel;
        public override Color StatusStripGradientEnd => Panel;
        public override Color ToolStripBorder => Line;
    }
}
