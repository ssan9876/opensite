using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace OpenSite.SoftwareCenter
{
    public sealed class SetupState { public string Title { get; set; } public int Step { get; set; } public int Steps { get; set; } public string Text { get; set; } public int? Percent { get; set; } }

    /// <summary>
    /// Shows the progress of an installation on the sign-in screen. It runs with the rights of the system there, so it only ever displays text:
    /// it has no buttons or menus, never takes the keyboard, and ignores the mouse.
    /// </summary>
    sealed class SetupWindow : Form
    {
        static readonly Color Teal = Color.FromArgb(11, 110, 110), Line = Color.FromArgb(214, 226, 226);
        readonly string _file;
        readonly Timer _timer = new Timer { Interval = 1000 };
        SetupState _state = new SetupState { Title = "", Text = "Starting" };
        int _missing, _tick;

        public SetupWindow(string file)
        {
            _file = file;
            AutoScaleMode = AutoScaleMode.None; // everything is painted, and OnHandleCreated sets the size
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true; DoubleBuffered = true; BackColor = Color.White; Font = new Font("Segoe UI", 10);
            Text = "Setting up this computer"; StartPosition = FormStartPosition.Manual;
            _timer.Tick += (s, e) => Check();
            _timer.Start();
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80 | 0x20 | 0x8; return p; } } // no activation, no task switcher, mouse goes through, on top

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); using (var g = CreateGraphics()) ClientSize = new Size((int)(560 * g.DpiX / 96), (int)(230 * g.DpiX / 96)); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); Check(); }

        void Check()
        {
            try
            {
                string text;
                using (var f = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var r = new StreamReader(f, Encoding.UTF8)) text = r.ReadToEnd();
                // Only now, because this can take seconds the first time, and the agent cannot replace the file while it is open
                _state = new JavaScriptSerializer().Deserialize<SetupState>(text) ?? _state;
                _missing = 0;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException)
            {
                if (++_missing > 10) { Close(); return; } // the installation has ended
            }
            _tick++;
            var screen = Screen.PrimaryScreen.Bounds; // the size of the screen changes when its driver is installed
            var at = new Point(screen.Left + (screen.Width - Width) / 2, screen.Top + (int)(screen.Height * 0.62) - Height / 4);
            if (at.Y + Height > screen.Bottom) at.Y = screen.Bottom - Height - 8;
            if (Location != at) Location = at;
            TopMost = false; TopMost = true; // the sign-in screen may have come in front
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; var k = g.DpiX / 96f; int S(float x) => (int)(x * k);
            const TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            using (var teal = new SolidBrush(Teal)) using (var pale = new SolidBrush(Line)) using (var big = new Font("Segoe UI Semibold", 15)) using (var bold = new Font("Segoe UI Semibold", 10.5f)) using (var edge = new Pen(Teal))
            {
                g.FillRectangle(teal, 0, 0, Width, S(62));
                TextRenderer.DrawText(g, "Setting up this computer", big, new Rectangle(S(24), 0, Width - S(48), S(62)), Color.White, one);
                TextRenderer.DrawText(g, _state.Title ?? "", bold, new Rectangle(S(24), S(76), Width - S(48), S(24)), Color.FromArgb(25, 40, 40), one);
                TextRenderer.DrawText(g, _state.Text ?? "", Font, new Rectangle(S(24), S(102), Width - S(48), S(24)), Color.FromArgb(60, 75, 75), one);
                var bar = new Rectangle(S(24), S(140), Width - S(48), S(10));
                g.FillRectangle(pale, bar);
                // Finished steps, plus the part of the current one if it is known
                var done = _state.Steps == 0 ? 0 : (Math.Max(0, _state.Step - 1) + (_state.Percent ?? 0) / 100f) / _state.Steps;
                g.FillRectangle(teal, bar.X, bar.Y, (int)(bar.Width * Math.Min(1f, done)), bar.Height);
                TextRenderer.DrawText(g, _state.Steps == 0 ? "" : $"Step {_state.Step} of {_state.Steps}", Font, new Rectangle(S(24), S(158), S(200), S(24)), Color.FromArgb(60, 75, 75), one);
                for (var i = 0; i < 3; i++) g.FillEllipse(i == _tick % 3 ? teal : pale, Width - S(24 + 14 * (3 - i)), S(166), S(7), S(7)); // shows that it is alive
                TextRenderer.DrawText(g, "Please do not turn off or sign in to this computer yet.", Font, new Rectangle(S(24), S(190), Width - S(48), S(24)), Color.FromArgb(60, 75, 75), one);
                g.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
            }
        }
    }
}
