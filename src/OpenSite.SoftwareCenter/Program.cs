using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace OpenSite.SoftwareCenter
{
    public sealed class Item
    {
        public int Id { get; set; } public string Name { get; set; } public string Publisher { get; set; } public string Version { get; set; } public string Description { get; set; } public bool Required { get; set; }
        public bool Uninstall { get; set; } public bool Quiet { get; set; } public string State { get; set; } public string Message { get; set; } public string Deadline { get; set; } public bool CanInstall { get; set; } public bool CanUninstall { get; set; } public string Warning { get; set; }
        public DateTime? When => DateTimeOffset.TryParse(Deadline, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d.LocalDateTime : (DateTime?)null;
        public string Status
        {
            get
            {
                switch (State)
                {
                    case "Succeeded": return Uninstall ? "Removed" : "Installed";
                    case "Running": return Uninstall ? "Removing" : "Installing";
                    case "Available": return "Available";
                    case "Waiting": return Required && When > DateTime.Now ? $"{(Uninstall ? "Will be removed" : "Will be installed")} {When:g}" : "Waiting";
                    default: return State;
                }
            }
        }
    }
    public sealed class Answer { public string Site { get; set; } public Item[] Items { get; set; } public string Error { get; set; } }

    static class Agent
    {
        static string PipeName => Environment.GetEnvironmentVariable("OPENSITE_AGENT_PIPE") ?? "OpenSiteAgent";
        /// <summary>Null means that the agent is not running.</summary>
        public static Answer Ask(string command, int id = 0)
        {
            try
            {
                // The agent may see who is asking, but cannot act as this user
                using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification))
                {
                    p.Connect(2000);
                    var request = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new { command, id }) + "\n");
                    p.Write(request, 0, request.Length);
                    using (var r = new StreamReader(p, Encoding.UTF8)) return new JavaScriptSerializer { MaxJsonLength = 16 << 20 }.Deserialize<Answer>(r.ReadLine() ?? "null");
                }
            }
            catch (Exception e) when (e is IOException || e is TimeoutException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { return null; }
        }
    }

    static class Program
    {
        static string Shortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Software Center.lnk");

        [STAThread]
        static int Main(string[] args)
        {
            var command = args.FirstOrDefault();
            if (command == "/register") // run by the agent installer
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                var link = shell.CreateShortcut(Shortcut);
                link.TargetPath = Application.ExecutablePath;
                link.Description = "Install software that your organization offers";
                link.Save();
                return 0;
            }
            if (command == "/unregister") { File.Delete(Shortcut); return 0; }

            if (command == "/progress" && args.Length == 2) // started by the agent on the sign-in screen while a computer is being installed
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new SetupWindow(args[1]));
                return 0;
            }

            using (var one = new Mutex(true, @"Local\OpenSiteSoftwareCenter", out var first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OpenSiteSoftwareCenterShow"))
            {
                if (!first) { if (command != "/tray") show.Set(); return 0; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new Tray(show, command == "/tray"));
                GC.KeepAlive(one);
                return 0;
            }
        }
    }

    /// <summary>Stays beside the clock. Tells the user about new required software and restarts, and opens the window.</summary>
    sealed class Tray : ApplicationContext
    {
        readonly NotifyIcon _icon = new NotifyIcon { Text = "Software Center", Visible = true };
        readonly System.Windows.Forms.Timer _timer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly HashSet<string> _told = new HashSet<string>();
        readonly RegisteredWaitHandle _wait;
        Window _window;
        bool _first = true, _asking;

        public Tray(EventWaitHandle show, bool hidden)
        {
            _icon.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            _icon.ContextMenu = new ContextMenu(new[] { new MenuItem("Open Software Center", (s, e) => Open()) });
            _icon.DoubleClick += (s, e) => Open();
            _icon.BalloonTipClicked += (s, e) => Open();
            var ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui); // so that results come back on this thread, also before the first window exists
            _wait = ThreadPool.RegisterWaitForSingleObject(show, (s, t) => ui.Post(_ => Open(), null), null, -1, false);
            _timer.Tick += (s, e) => Check();
            _timer.Start();
            if (!hidden) Open();
            Check();
        }

        void Open()
        {
            if (_window == null || _window.IsDisposed) _window = new Window(_icon.Icon);
            _window.Show();
            if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
            _window.Activate();
        }

        async void Check()
        {
            if (_asking) return;
            _asking = true;
            try
            {
                var a = await Task.Run(() => Agent.Ask("list"));
                _timer.Interval = _window?.Visible == true ? 2000 : 30000;
                if (_window?.IsDisposed == false) _window.Display(a);
                if (a?.Items == null) return;
                foreach (var i in a.Items.Where(i => !i.Quiet))
                {
                    if (i.State == "Restart needed") Tell($"restart {i.Id}", "Restart needed", $"{i.Name} needs a restart to finish. Save your work and restart when it suits you.");
                    else if (i.Required && i.State == "Waiting" && !i.Uninstall) Tell($"new {i.Id}", "Software will be installed", $"{i.Name}: {i.Status}. Open Software Center to install it now.");
                    else if (!i.Required && i.State == "Available" && !_first) Tell($"offer {i.Id}", "New software is available", i.Name);
                    else if (i.State == "Available") _told.Add($"offer {i.Id}");
                }
                _first = false;
            }
            finally { _asking = false; }
        }

        void Tell(string key, string title, string text) { if (_told.Add(key)) _icon.ShowBalloonTip(10000, title, text, ToolTipIcon.Info); }
        protected override void Dispose(bool disposing) { if (disposing) { _wait.Unregister(null); _timer.Dispose(); _icon.Dispose(); } base.Dispose(disposing); }
    }

    sealed class Window : Form
    {
        static readonly Color Teal = Color.FromArgb(11, 110, 110);
        readonly ListView _list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, BorderStyle = BorderStyle.None, AccessibleName = "Software" };
        readonly Label _title = new Label { Dock = DockStyle.Top, AutoSize = false, Font = new Font("Segoe UI Semibold", 13), AutoEllipsis = true }, _text = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
        readonly Label _head = new Label { Dock = DockStyle.Top, BackColor = Teal, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 14), TextAlign = ContentAlignment.MiddleLeft, Text = "Software Center" };
        readonly Button _go = new Button { AutoSize = true, MinimumSize = new Size(110, 32), Enabled = false, Text = "&Install" };
        Item[] _items = new Item[0];
        string _note = "Loading…";

        public Window(Icon icon)
        {
            SuspendLayout();
            Icon = icon; Text = "Software Center"; Font = new Font("Segoe UI", 9.75f); BackColor = Color.White; StartPosition = FormStartPosition.CenterScreen;
            AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(820, 540); MinimumSize = new Size(560, 400);
            _head.Height = 52; _head.Padding = new Padding(16, 0, 0, 0); _title.Height = 32;
            _list.Columns.Add("Name", 290); _list.Columns.Add("Version", 90); _list.Columns.Add("Publisher", 160); _list.Columns.Add("Status", 250);
            _list.Groups.Add("required", "Required by your organization"); _list.Groups.Add("offered", "Available to install"); _list.Groups.Add("installed", "Installed from here");
            _list.SelectedIndexChanged += (s, e) => Details();
            _list.DoubleClick += (s, e) => { if (_go.Enabled) _go.PerformClick(); };
            _go.Click += async (s, e) =>
            {
                if (!(Selected is Item i)) return;
                if (i.CanUninstall && MessageBox.Show(this, $"Uninstall {i.Name}?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                if (!i.CanUninstall && i.Warning != null && MessageBox.Show(this, i.Warning, i.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
                _go.Enabled = false;
                var a = await Task.Run(() => Agent.Ask(i.CanUninstall ? "uninstall" : "install", i.Id));
                Display(a);
                if (a?.Error != null) MessageBox.Show(this, a.Error, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            var side = new FlowLayoutPanel { Dock = DockStyle.Right, FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(8, 4, 0, 0) };
            side.Controls.Add(_go);
            var details = new Panel { Dock = DockStyle.Bottom, Height = 140, Padding = new Padding(16, 10, 16, 10), BackColor = Color.FromArgb(240, 244, 244) };
            details.Controls.Add(_text); details.Controls.Add(_title); details.Controls.Add(side);
            Controls.Add(_list); Controls.Add(details); Controls.Add(_head);
            ResumeLayout(true);
            using (var g = CreateGraphics()) foreach (ColumnHeader c in _list.Columns) c.Width = (int)(c.Width * g.DpiX / 96); // these are not scaled by themselves
            Details();
        }

        Item Selected => _list.SelectedItems.Count > 0 ? _items.FirstOrDefault(i => i.Id == (int)_list.SelectedItems[0].Tag) : null;

        public void Display(Answer a)
        {
            _items = a?.Items ?? new Item[0];
            _note = a == null ? "The OpenSite agent is not running on this computer. Try again later, or ask your IT support." : _items.Length == 0 ? "Your organization has not offered any software for this computer yet." : "Select an item.";
            _head.Text = a == null ? "Software Center" : "Software Center   " + a.Site;
            _list.BeginUpdate();
            foreach (ListViewItem old in _list.Items) if (_items.All(i => i.Id != (int)old.Tag)) old.Remove();
            foreach (var i in _items)
            {
                var row = _list.Items.Cast<ListViewItem>().FirstOrDefault(r => (int)r.Tag == i.Id);
                if (row == null) { row = new ListViewItem(new[] { "", "", "", "" }) { Tag = i.Id }; _list.Items.Add(row); }
                var cells = new[] { i.Name, i.Version, i.Publisher, i.State == "Downloading" && i.Message != null ? "Downloading " + i.Message : i.Status };
                for (var n = 0; n < 4; n++) if (row.SubItems[n].Text != cells[n]) row.SubItems[n].Text = cells[n];
                var group = _list.Groups[i.Required ? "required" : i.State == "Succeeded" ? "installed" : "offered"];
                if (row.Group != group) row.Group = group;
            }
            _list.EndUpdate();
            Details();
        }

        void Details()
        {
            var i = Selected;
            var title = i == null ? _note : i.Name;
            var text = i == null ? "" : string.Join(Environment.NewLine, new[] { i.Status + (string.IsNullOrEmpty(i.Message) || i.State == "Succeeded" ? "" : ". " + i.Message), i.Description }.Where(x => !string.IsNullOrEmpty(x)));
            if (_title.Text != title) _title.Text = title;
            if (_text.Text != text) _text.Text = text;
            _go.Visible = i != null;
            _go.Text = i?.CanUninstall == true ? "&Uninstall" : i?.State == "Failed" ? "&Try again" : i?.Uninstall == true ? "&Remove now" : i?.Required == true ? "&Install now" : "&Install";
            _go.Enabled = i != null && (i.CanInstall || i.CanUninstall);
        }
    }
}
