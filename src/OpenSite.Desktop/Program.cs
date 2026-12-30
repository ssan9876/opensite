using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace OpenSite.Desktop;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetColorMode(SystemColorMode.System);
        Application.Run(new ConsoleWindow(args.FirstOrDefault()));
    }
}

sealed class ConsoleWindow : Form
{
    readonly Settings _settings = Settings.Load();
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly string? _startAddress;
    readonly MenuStrip _menu = new();
    Uri? _server;
    bool _asking;

    public ConsoleWindow(string? address)
    {
        _startAddress = address;
        Text = "OpenSite Console";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? Icon;
        MinimumSize = new Size(LogicalToDeviceUnits(520), LogicalToDeviceUnits(420));
        Place();

        var menu = _menu;
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add(new ToolStripMenuItem("&Connect to Site...", null, (_, _) => Connect(null), Keys.Control | Keys.O));
        file.DropDownItems.Add("Change &Password...", null, (_, _) => Send("password"));
        file.DropDownItems.Add("&Sign Out", null, (_, _) => Send("signout"));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (_, _) => Close(), Keys.Alt | Keys.F4));
        var view = new ToolStripMenuItem("&View");
        view.DropDownItems.Add(new ToolStripMenuItem("&Refresh", null, (_, _) => Send("refresh")) { ShortcutKeyDisplayString = "F5" });
        view.DropDownItems.Add(new ToolStripSeparator());
        view.DropDownItems.Add("Zoom &In", null, (_, _) => Zoom(_web.ZoomFactor + 0.1));
        view.DropDownItems.Add("Zoom &Out", null, (_, _) => Zoom(_web.ZoomFactor - 0.1));
        view.DropDownItems.Add("&Actual Size", null, (_, _) => Zoom(1));
        var help = new ToolStripMenuItem("&Help");
        help.DropDownItems.Add("&About OpenSite Console", null, (_, _) => About());
        menu.Items.AddRange([file, view, help]);
        MainMenuStrip = menu;
        Brand.Menu(menu);
        Controls.Add(_web);
        Controls.Add(menu);
    }

    void About() { using var d = new AboutDialog(_server); d.ShowDialog(this); }

    void Zoom(double factor) { _web.ZoomFactor = _settings.Zoom = Math.Round(Math.Clamp(factor, 0.5, 3), 1); _settings.Save(); }

    /// <summary>Opens where it was closed. The first time, or if that screen is gone, it takes most of the main screen and never more than fits above the taskbar.</summary>
    void Place()
    {
        StartPosition = FormStartPosition.Manual;
        if (_settings.Window is [var x, var y, var w, var h] && Screen.AllScreens.Any(s => Rectangle.Intersect(s.WorkingArea, new(x, y, w, 40)) is { Width: > 100, Height: > 20 })) Bounds = new(x, y, w, h);
        else
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            var size = new Size(Math.Min(area.Width, Math.Max(LogicalToDeviceUnits(1280), area.Width * 85 / 100)), Math.Min(area.Height, Math.Max(LogicalToDeviceUnits(760), area.Height * 88 / 100)));
            Bounds = new(new Point(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2), size);
            if (size.Width > area.Width * 94 / 100) WindowState = FormWindowState.Maximized;
        }
        if (_settings.Maximized) WindowState = FormWindowState.Maximized;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _settings.Window = [b.X, b.Y, b.Width, b.Height];
        if (WindowState != FormWindowState.Minimized) _settings.Maximized = WindowState == FormWindowState.Maximized;
        try { _settings.Save(); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* only the position is lost */ }
    }

    void Send(string command) { if (_server is not null) _web.CoreWebView2?.PostWebMessageAsString(command); }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Brand.TitleBar(this); }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            await _web.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, Settings.BrowserData));
        }
        catch (Exception x) when (x is WebView2RuntimeNotFoundException or System.Runtime.InteropServices.COMException)
        {
            MessageBox.Show(this, "The Microsoft Edge WebView2 Runtime could not be started. It is part of Windows 11; on other versions, install it from Microsoft.\n\n" + x.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }
        var core = _web.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        // Tells the console page that it may show this app's menu itself
        core.Settings.UserAgent += " OpenSiteConsole/" + typeof(ConsoleWindow).Assembly.GetName().Version!.ToString(3);
        _web.ZoomFactor = Math.Clamp(_settings.Zoom, 0.5, 3);
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.ServerCertificateErrorDetected += OnCertificate;
        core.NavigationStarting += (_, n) => { if (!SameServer(n.Uri)) n.Cancel = true; };
        core.WebMessageReceived += OnMessage;
        // Without the page, for example when the server is off, the menu is the only way to another site
        core.NavigationCompleted += (_, n) => { if (!n.IsSuccess) _menu.Visible = true; };
        core.NewWindowRequested += (_, n) =>
        {
            n.Handled = true;
            if (Uri.TryCreate(n.Uri, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps) Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
        };
        core.DocumentTitleChanged += (_, _) => Text = _server is null ? "OpenSite Console" : $"OpenSite Console - {_server.Host}";
        Connect(_startAddress ?? (_settings.LastServer.Length > 0 ? _settings.LastServer : null));
    }

    /// <summary>The sign-in page asks this app to prove which console it is.</summary>
    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!SameServer(e.Source)) return;
        try
        {
            using var m = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            if (m.RootElement is not { ValueKind: System.Text.Json.JsonValueKind.Object } o || !o.TryGetProperty("type", out var t)) return;
            if (t.ToString() == "command" && o.TryGetProperty("name", out var name)) { var n = name.ToString(); BeginInvoke(() => Run(n)); return; }
            if (t.ToString() != "sign" || !o.TryGetProperty("challenge", out var c)) return;
            if (ConsoleKey.Prove(_server!, c.ToString()) is { } proof) _web.CoreWebView2.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(proof));
        }
        catch (CryptographicException x)
        {
            MessageBox.Show(this, "Windows could not use the key of this console, so the site cannot recognise it.\n\n" + x.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>What the page's own menu can ask for. None of it changes anything on this computer without a dialog, apart from the zoom.</summary>
    void Run(string command)
    {
        switch (command)
        {
            case "menu": _menu.Visible = false; break;
            case "connect": Connect(null); break;
            case "zoom-in": Zoom(_web.ZoomFactor + 0.1); break;
            case "zoom-out": Zoom(_web.ZoomFactor - 0.1); break;
            case "zoom-reset": Zoom(1); break;
            case "about": About(); break;
        }
    }

    bool SameServer(string uri) => _server is not null && Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == _server.Scheme && u.Authority == _server.Authority;

    void Connect(string? address)
    {
        var target = address is null ? null : Settings.Parse(address);
        if (target is null)
        {
            using var d = new ConnectDialog(_settings.LastServer);
            if (d.ShowDialog(this) != DialogResult.OK) return;
            target = d.Server!;
        }
        _server = target;
        _settings.LastServer = target.Authority;
        _settings.Save();
        _web.CoreWebView2.Navigate(target.AbsoluteUri);
    }

    /// <summary>
    /// The site issues its own certificate, so Windows does not know it. The first connection asks the user to compare the
    /// fingerprint; after that only the same certificate, or one the user approves again, is accepted.
    /// </summary>
    void OnCertificate(object? sender, CoreWebView2ServerCertificateErrorDetectedEventArgs e)
    {
        e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
        if (!SameServer(e.RequestUri)) return;
        var cert = e.ServerCertificate.ToX509Certificate2();
        var print = cert.GetCertHashString(HashAlgorithmName.SHA256);
        var known = _settings.TrustedCertificates.GetValueOrDefault(_server!.Authority);
        if (known == print) { e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow; return; }
        if (_asking) return;
        var deferral = e.GetDeferral();
        // Asking inside the event would block the browser, so finish it from the message loop
        BeginInvoke(() =>
        {
            _asking = true;
            try
            {
                var lines = string.Join("\n", print.Chunk(16).Select(c => string.Join(":", new string(c).Chunk(2).Select(p => new string(p)))));
                var text = known is null
                    ? $"This is the first connection to {_server!.Authority}, which uses a certificate that Windows does not know.\n\nCompare this SHA-256 fingerprint with the one shown by the command \"opensite-server fingerprint\" on the server:\n\n{lines}\n\nTrust this server?"
                    : $"WARNING: the certificate of {_server!.Authority} has changed.\n\nThis happens when the server renews its certificate, but it can also mean that someone is intercepting the connection. Check with the server's administrator.\n\nNew SHA-256 fingerprint:\n\n{lines}\n\nTrust the new certificate?";
                if (MessageBox.Show(this, text, "OpenSite Console", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                _settings.TrustedCertificates[_server.Authority] = print;
                _settings.Save();
                e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            }
            finally { _asking = false; deferral.Complete(); }
        });
    }
}

sealed class ConnectDialog : Form
{
    readonly TextBox _address = new() { Dock = DockStyle.Fill, AccessibleName = "Site server" };
    public Uri? Server { get; private set; }

    public ConnectDialog(string last)
    {
        Text = "Connect to Site";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _address.Text = last;
        var ok = new Button { Text = "Connect", AutoSize = true };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) =>
        {
            Server = Settings.Parse(_address.Text);
            if (Server is null) MessageBox.Show(this, "Enter a server name, for example site01 or site01.lab.local:8643.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            else DialogResult = DialogResult.OK;
        };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, ok]);
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(LogicalToDeviceUnits(14)) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, LogicalToDeviceUnits(360)));
        grid.Controls.Add(new Label { Text = "Site server name or address:", AutoSize = true });
        grid.Controls.Add(_address);
        grid.Controls.Add(buttons);
        var stack = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Margin = Padding.Empty };
        stack.Controls.Add(Brand.Banner(this));
        stack.Controls.Add(grid);
        Controls.Add(stack);
        AcceptButton = ok;
        CancelButton = cancel;
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Brand.TitleBar(this); }
}
