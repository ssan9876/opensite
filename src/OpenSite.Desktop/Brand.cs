using System.Runtime.InteropServices;

namespace OpenSite.Desktop;

/// <summary>The colours of the web console, for the parts that Windows draws.</summary>
static partial class Brand
{
    public static readonly Color Deep = Color.FromArgb(0x0a, 0x3f, 0x48), Teal = Color.FromArgb(0x0b, 0x6e, 0x6e);

    [LibraryImport("dwmapi.dll")] private static partial int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    /// <summary>Colours the title bar on Windows 11. Earlier versions ignore this. High contrast stays as the user chose it.</summary>
    public static void TitleBar(Form f)
    {
        if (SystemInformation.HighContrast) return;
        DwmSetWindowAttribute(f.Handle, 35, ColorTranslator.ToWin32(Deep), sizeof(int));
        DwmSetWindowAttribute(f.Handle, 36, ColorTranslator.ToWin32(Color.White), sizeof(int));
    }

    public static void Menu(MenuStrip menu)
    {
        if (SystemInformation.HighContrast) return;
        menu.Renderer = new Renderer();
        menu.BackColor = Deep;
    }

    sealed class Renderer() : ToolStripProfessionalRenderer(new Colors())
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item.Owner is MenuStrip) e.TextColor = Color.White;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            if (e.ToolStrip is not MenuStrip) { base.OnRenderToolStripBackground(e); return; }
            using var b = new SolidBrush(Deep);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { if (e.ToolStrip is not MenuStrip) base.OnRenderToolStripBorder(e); }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item.Owner is not MenuStrip) { base.OnRenderMenuItemBackground(e); return; }
            if (!e.Item.Selected && !e.Item.Pressed) return;
            using var b = new SolidBrush(Teal);
            e.Graphics.FillRectangle(b, new Rectangle(Point.Empty, e.Item.Size));
        }
    }
    sealed class Colors : ProfessionalColorTable { public Colors() => UseSystemColors = true; }

    /// <summary>A coloured strip with the logo and name, for the top of a dialog.</summary>
    public static Control Banner(Form f)
    {
        var strip = new TableLayoutPanel { BackColor = Deep, Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(f.LogicalToDeviceUnits(14)), Margin = Padding.Empty };
        var size = f.LogicalToDeviceUnits(40);
        using var icon = new Icon(typeof(Brand).Assembly.GetManifestResourceStream("icon.ico")!, 256, 256);
        strip.Controls.Add(new PictureBox { Image = icon.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(size, size), Margin = Padding.Empty });
        strip.Controls.Add(new Label { Text = "OpenSite Console", ForeColor = Color.White, AutoSize = true, Font = new Font("Segoe UI Semibold", 15), Anchor = AnchorStyles.Left, Margin = new Padding(f.LogicalToDeviceUnits(10), 0, 0, 0) });
        return strip;
    }
}

sealed class AboutDialog : Form
{
    public AboutDialog(Uri? server)
    {
        Text = "About OpenSite Console";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        string code;
        try { code = server is null ? "" : ConsoleKey.Code(server); }
        catch (System.Security.Cryptography.CryptographicException) { code = "Not available"; }
        var gap = LogicalToDeviceUnits(14);
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(gap), Dock = DockStyle.Top };
        void Row(string label, string value)
        {
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 6, gap, 3) });
            // A text box, so that the value can be selected and copied
            grid.Controls.Add(new TextBox { Text = value, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = BackColor, ForeColor = ForeColor, Width = LogicalToDeviceUnits(240), AccessibleName = label, Margin = new Padding(3, 6, 3, 3), TabStop = false });
        }
        Row("Version", typeof(AboutDialog).Assembly.GetName().Version!.ToString(3));
        Row("Connected to", server?.Authority ?? "Nothing");
        if (server is not null) Row("Code of this console", code);
        var ok = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK, Anchor = AnchorStyles.Right };
        grid.Controls.Add(ok);
        grid.SetColumnSpan(ok, 2);
        var stack = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
        stack.Controls.Add(Brand.Banner(this));
        stack.Controls.Add(grid);
        Controls.Add(stack);
        AcceptButton = CancelButton = ok;
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Brand.TitleBar(this); }
}
