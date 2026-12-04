// Claude Session Widget - native Windows app (WinForms, .NET Framework 4, built with the csc.exe that ships with Windows).
// Read-only with respect to Claude: it only reads ~/.claude/sessions and the session transcripts.
//
// Command line:
//   (none)               open the widget (or bring up the one already running)
//   --background         start in the tray only (used at Windows login)
//   --install            install for the current user and start it
//   --uninstall          remove it
//   --probe <file>       write the session list to a text file and exit
//   --snapshot <file>    save a PNG of the widget and exit

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Claude Session Widget")]
[assembly: AssemblyProduct("Claude Session Widget")]
[assembly: AssemblyDescription("Shows your running Claude Code sessions")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ClaudeSessionWidget
{
    static class Program
    {
        public const string AppName = "Claude Session Widget";
        public const string MutexName = @"Local\ClaudeSessionWidget.App";
        public const string ShowEventName = @"Local\ClaudeSessionWidget.Show";
        public const string QuitEventName = @"Local\ClaudeSessionWidget.Quit";

        [STAThread]
        static int Main(string[] args)
        {
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
            try
            {
                if (mode == "--install") { Installer.Install(); return 0; }
                if (mode == "--uninstall") { Installer.Uninstall(args.Length > 1 && args[1] == "--quiet"); return 0; }
                if (mode == "--probe" && args.Length > 1) { Probe(args[1]); return 0; }
                if (mode == "--snapshot" && args.Length > 1)
                {
                    using (var f = new WidgetForm()) f.SaveSnapshot(args[1], new SessionReader().Read());
                    return 0;
                }

                bool background = mode == "--background";
                bool created;
                using (var mutex = new Mutex(true, MutexName, out created))
                {
                    if (!created)
                    {
                        if (!background) Signal(ShowEventName);
                        return 0;
                    }
                    // The events exist from the first moment, so launches during startup are queued, not lost.
                    using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
                    using (var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName))
                        Application.Run(new WidgetContext(background, show, quit));
                    GC.KeepAlive(mutex);
                }
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        public static void Signal(string eventName)
        {
            try { using (var e = EventWaitHandle.OpenExisting(eventName)) e.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }

        static void Probe(string file)
        {
            var sb = new StringBuilder();
            foreach (var s in new SessionReader().Read())
                sb.AppendLine(string.Format("{0}\t{1}\t{2}\t{3}\t{4}", s.State, s.Title, s.Cwd, s.Pid, s.Id));
            File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
        }
    }

    // ------------------------------------------------------------------ session data

    class Session
    {
        public int Pid;
        public string Id, Title, Folder, Cwd, State;
        public bool Busy, Awaiting;
        public long StartedAt;
    }

    class SessionReader
    {
        const int TitleTail = 256 * 1024;
        const int StateTail = 1024 * 1024;
        static readonly Regex TitleRx = new Regex("\"customTitle\":\"((?:[^\"\\\\]|\\\\.)*)\"");

        readonly string sessionsDir, projectsDir;
        readonly Dictionary<string, string> transcripts = new Dictionary<string, string>();
        readonly Dictionary<string, string> titles = new Dictionary<string, string>();
        readonly Dictionary<string, KeyValuePair<long, bool>> awaitingCache = new Dictionary<string, KeyValuePair<long, bool>>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();

        public SessionReader()
        {
            string claude = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            sessionsDir = Path.Combine(claude, "sessions");
            projectsDir = Path.Combine(claude, "projects");
            json.MaxJsonLength = int.MaxValue;
        }

        public List<Session> Read()
        {
            var list = new List<Session>();
            if (!Directory.Exists(sessionsDir)) return list;
            foreach (var file in Directory.GetFiles(sessionsDir, "*.json"))
            {
                // A file can be half-written or disappear mid-read; the next refresh picks it up.
                try { var s = ReadOne(file); if (s != null) list.Add(s); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (FormatException) { }
            }
            // Stable order (newest session first, "Needs you" on top) so rows do not jump under the mouse.
            list.Sort(delegate(Session a, Session b)
            {
                if (a.Awaiting != b.Awaiting) return a.Awaiting ? -1 : 1;
                return b.StartedAt.CompareTo(a.StartedAt);
            });
            return list;
        }

        Session ReadOne(string file)
        {
            var o = json.DeserializeObject(ReadTail(file, 1024 * 1024)) as Dictionary<string, object>;
            if (o == null || !o.ContainsKey("pid") || !o.ContainsKey("sessionId")) return null;
            int pid = Convert.ToInt32(o["pid"]);
            string sid = Text(o, "sessionId");
            if (sid.Length == 0 || !IsClaudeProcess(pid)) return null;

            var s = new Session { Pid = pid, Id = sid, Cwd = Text(o, "cwd") };
            if (o.ContainsKey("startedAt")) s.StartedAt = Convert.ToInt64(o["startedAt"]);
            s.Folder = Path.GetFileName(s.Cwd.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(s.Folder)) s.Folder = s.Cwd;

            string transcript = FindTranscript(sid);
            DateTime updated = File.GetLastWriteTimeUtc(transcript ?? file);
            double age = Math.Max(0, (DateTime.UtcNow - updated).TotalSeconds);

            s.Title = Text(o, "name");
            if (s.Title.Length == 0 && transcript != null) s.Title = TranscriptTitle(sid, transcript);
            if (s.Title.Length == 0) s.Title = s.Folder;

            string status = Text(o, "status");
            s.Busy = status == "busy" || (status.Length == 0 && age < 12);

            // Best guess: an idle session whose last transcript record is a tool call with no result yet.
            if (transcript != null && !s.Busy && age > 5) s.Awaiting = IsAwaiting(sid, transcript, updated.Ticks);

            s.State = s.Awaiting ? "Needs you" : s.Busy ? "Working" : "Idle, " + Ago(age);
            return s;
        }

        static string Text(Dictionary<string, object> o, string key)
        {
            object v;
            return o.TryGetValue(key, out v) && v != null ? v.ToString() : "";
        }

        static bool IsClaudeProcess(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return p.ProcessName.StartsWith("claude", StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        string FindTranscript(string sid)
        {
            string path;
            if (transcripts.TryGetValue(sid, out path) && File.Exists(path)) return path;
            if (!Directory.Exists(projectsDir)) return null;
            foreach (var dir in Directory.GetDirectories(projectsDir))
            {
                path = Path.Combine(dir, sid + ".jsonl");
                if (File.Exists(path)) { transcripts[sid] = path; return path; }
            }
            return null;
        }

        string TranscriptTitle(string sid, string path)
        {
            var m = TitleRx.Matches(ReadTail(path, TitleTail));
            string cached;
            if (m.Count == 0 && titles.TryGetValue(sid, out cached)) return cached;
            if (m.Count == 0) m = TitleRx.Matches(ReadTail(path, int.MaxValue));
            string title = "";
            if (m.Count > 0)
            {
                string raw = m[m.Count - 1].Groups[1].Value;
                title = json.Deserialize<string>("\"" + raw + "\"");
            }
            titles[sid] = title;
            return title;
        }

        bool IsAwaiting(string sid, string path, long stamp)
        {
            KeyValuePair<long, bool> hit;
            if (awaitingCache.TryGetValue(sid, out hit) && hit.Key == stamp) return hit.Value;
            bool result = LastRecordIsToolCall(ReadTail(path, StateTail));
            awaitingCache[sid] = new KeyValuePair<long, bool>(stamp, result);
            return result;
        }

        bool LastRecordIsToolCall(string tail)
        {
            string[] lines = tail.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i];
                if (line.IndexOf("\"type\":\"assistant\"", StringComparison.Ordinal) < 0 &&
                    line.IndexOf("\"type\":\"user\"", StringComparison.Ordinal) < 0) continue;
                Dictionary<string, object> rec;
                try { rec = json.DeserializeObject(line) as Dictionary<string, object>; }
                catch (ArgumentException) { continue; }          // the first line of the tail may be cut
                catch (InvalidOperationException) { continue; }
                if (rec == null) continue;
                string type = Text(rec, "type");
                if (type == "user") return false;                // a tool result or a new prompt came after
                if (type != "assistant") continue;
                object msg, content;
                var m = rec.TryGetValue("message", out msg) ? msg as Dictionary<string, object> : null;
                if (m == null || !m.TryGetValue("content", out content)) return false;
                var blocks = content as object[];
                if (blocks == null) return false;
                foreach (var b in blocks)
                {
                    var block = b as Dictionary<string, object>;
                    if (block != null && Text(block, "type") == "tool_use") return true;
                }
                return false;
            }
            return false;
        }

        static string ReadTail(string path, int bytes)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, fs.Length - bytes);
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[fs.Length - start];
                int read = 0, n;
                while (read < buf.Length && (n = fs.Read(buf, read, buf.Length - read)) > 0) read += n;
                return Encoding.UTF8.GetString(buf, 0, read);
            }
        }

        static string Ago(double sec)
        {
            if (sec < 60) return "just now";
            if (sec < 3600) return (int)(sec / 60) + "m ago";
            if (sec < 86400) return (int)(sec / 3600) + "h ago";
            return (int)(sec / 86400) + "d ago";
        }
    }

    // ------------------------------------------------------------------ Windows helpers

    static class Native
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic,
            uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitch, string face);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern int SetBkMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] public static extern int SetTextColor(IntPtr hdc, int color);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int DrawText(IntPtr hdc, string text, int count, ref Rect area, uint format);

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessBasicInformation
        {
            public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, ParentProcessId;
        }

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

        public static int ParentPid(Process p)
        {
            var info = new ProcessBasicInformation();
            int returned;
            int status = NtQueryInformationProcess(p.Handle, 0, ref info, Marshal.SizeOf(info), out returned);
            return status == 0 ? info.ParentProcessId.ToInt32() : 0;
        }
    }

    static class ClaudeWindow
    {
        static IntPtr cached;

        public static IntPtr Find()
        {
            if (cached != IntPtr.Zero && Native.IsWindow(cached) && Native.IsWindowVisible(cached)) return cached;
            cached = IntPtr.Zero;
            foreach (var p in Process.GetProcessesByName("claude"))
            {
                using (p)
                {
                    if (cached == IntPtr.Zero) cached = p.MainWindowHandle;
                }
            }
            return cached;
        }

        public static bool IsMinimized()
        {
            var h = Find();
            return h != IntPtr.Zero && Native.IsIconic(h);
        }

        // Walk up from the session's process to the first ancestor with a window (Claude desktop, VS Code,
        // Windows Terminal...). Stop at Explorer, which owns the taskbar.
        public static void FocusSession(int pid)
        {
            int id = pid;
            for (int depth = 0; depth < 12 && id > 0; depth++)
            {
                try
                {
                    using (var p = Process.GetProcessById(id))
                    {
                        if (p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) break;
                        if (p.MainWindowHandle != IntPtr.Zero) { Bring(p.MainWindowHandle); return; }
                        id = Native.ParentPid(p);
                    }
                }
                catch (ArgumentException) { break; }
                catch (InvalidOperationException) { break; }
                catch (System.ComponentModel.Win32Exception) { break; }
            }
            var h = Find();
            if (h != IntPtr.Zero) Bring(h);
        }

        static void Bring(IntPtr h)
        {
            if (Native.IsIconic(h)) Native.ShowWindow(h, 9); // restore
            Native.SetForegroundWindow(h);
        }
    }

    // ------------------------------------------------------------------ widget window

    class WidgetForm : Form
    {
        const int LogicalW = 300, HeaderH = 34, RowH = 48, MaxRows = 8;

        static readonly Color Bg = Color.FromArgb(27, 27, 31);
        static readonly Color RowBg = Color.FromArgb(40, 40, 46);
        static readonly Color RowHover = Color.FromArgb(55, 55, 64);
        static readonly Color Fg = Color.FromArgb(236, 236, 240);
        static readonly Color Dim = Color.FromArgb(150, 150, 160);
        static readonly Color Green = Color.FromArgb(61, 220, 132);
        static readonly Color Grey = Color.FromArgb(110, 110, 122);
        static readonly Color Orange = Color.FromArgb(217, 119, 87);
        static readonly Color Amber = Color.FromArgb(245, 180, 60);

        const uint LeftText = 0x8824;    // single line, vertically centred, end ellipsis, no & prefix
        const uint CentreText = 0x825;   // single line, centred both ways, no & prefix

        struct Label { public string Text; public IntPtr Font; public Color Color; public Rectangle Area; public uint Format; }

        readonly IntPtr titleFont, subFont, headFont, buttonFont;
        readonly List<Label> labels = new List<Label>();
        readonly float scale;
        readonly string positionFile;

        List<Session> sessions = new List<Session>();
        int hoverRow = -1, hoverButton = 0;   // button: 1 minimize, 2 close
        bool dragging, moved, placed;
        Point dragCursor, dragOrigin;

        public WidgetForm()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            positionFile = Path.Combine(Installer.DataDir, "position.txt");
            titleFont = NewFont("Segoe UI Semibold", 13);
            subFont = NewFont("Segoe UI", 11);
            headFont = NewFont("Segoe UI Semibold", 12.5f);
            buttonFont = NewFont("Segoe UI", 16);
            Text = Program.AppName;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = Bg;
            DoubleBuffered = true;
            ShowInTaskbar = true;
            ResizeToContent();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= 0x00020000;      // WS_MINIMIZEBOX: taskbar button can minimize and restore it
                cp.ExStyle |= 0x00000008;    // WS_EX_TOPMOST
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2; // rounded corners on Windows 11; ignored on older Windows
            Native.DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        }

        public void SetSessions(List<Session> list)
        {
            sessions = list;
            ResizeToContent();
            Invalidate();
        }

        public void ShowWidget()
        {
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            if (!placed) Place();
            Show();
            KeepOnScreen();
        }

        int Px(float logical) { return (int)Math.Round(logical * scale); }

        int LogicalHeight()
        {
            if (sessions.Count == 0) return HeaderH + 48;
            int h = HeaderH + Math.Min(sessions.Count, MaxRows) * RowH + 6;
            if (sessions.Count > MaxRows) h += 20;
            return h;
        }

        void ResizeToContent()
        {
            var size = new Size(Px(LogicalW), Px(LogicalHeight()));
            if (ClientSize != size) ClientSize = size;
            if (Visible) KeepOnScreen();
        }

        void KeepOnScreen()
        {
            if (WindowState != FormWindowState.Normal || dragging) return;
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int x = Math.Max(wa.Left, Math.Min(Left, wa.Right - Width));
            int y = Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height));
            if (x != Left || y != Top) Location = new Point(x, y);
        }

        void Place()
        {
            placed = true;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - Px(16), wa.Bottom - Height - Px(16));
            try
            {
                if (!File.Exists(positionFile)) return;
                string[] parts = File.ReadAllText(positionFile).Split(',');
                var p = new Point(int.Parse(parts[0]), int.Parse(parts[1]));
                foreach (var screen in Screen.AllScreens)
                    if (screen.WorkingArea.Contains(p.X + 40, p.Y + 10)) { Location = p; return; }
            }
            catch (IOException) { }
            catch (FormatException) { }
            catch (IndexOutOfRangeException) { }
        }

        void SavePosition()
        {
            try
            {
                Directory.CreateDirectory(Installer.DataDir);
                File.WriteAllText(positionFile, Left + "," + Top);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // ---------- painting

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Bg);
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            labels.Clear();

            Dot(g, Orange, 12, 12, 10);
            Write("Claude sessions (" + sessions.Count + ")", headFont, Fg, 28, 7, 200, 20, LeftText);
            if (hoverButton == 1) Fill(g, RowHover, new Rectangle(LogicalW - 58, 5, 24, 24), 5);
            if (hoverButton == 2) Fill(g, Color.FromArgb(196, 60, 60), new Rectangle(LogicalW - 31, 5, 24, 24), 5);
            Write("–", buttonFont, hoverButton == 1 ? Fg : Dim, LogicalW - 58, 4, 24, 24, CentreText);
            Write("×", buttonFont, hoverButton == 2 ? Fg : Dim, LogicalW - 31, 4, 24, 24, CentreText);

            if (sessions.Count == 0)
                Write("No live Claude sessions right now.", subFont, Dim, 14, HeaderH + 12, LogicalW - 28, 20, LeftText);

            int shown = Math.Min(sessions.Count, MaxRows);
            for (int i = 0; i < shown; i++)
            {
                Session s = sessions[i];
                int y = HeaderH + i * RowH;
                Fill(g, i == hoverRow ? RowHover : RowBg, new Rectangle(8, y, LogicalW - 16, RowH - 6), 7);
                Dot(g, s.Awaiting ? Amber : s.Busy ? Green : Grey, 18, y + 12, 9);
                Write(s.Title, titleFont, Fg, 34, y + 3, LogicalW - 52, 20, LeftText);
                Write(s.Folder + "  |  " + s.State, subFont, s.Awaiting ? Amber : Dim, 34, y + 22, LogicalW - 52, 17, LeftText);
            }
            if (sessions.Count > shown)
                Write("+ " + (sessions.Count - shown) + " more", subFont, Dim, 14, HeaderH + shown * RowH, 200, 18, LeftText);

            DrawLabels(g);
        }

        IntPtr NewFont(string face, float logicalPixels)
        {
            int weight = face.EndsWith("Semibold") ? 600 : 400;
            return Native.CreateFont(-Px(logicalPixels), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, face);
        }

        void Write(string text, IntPtr font, Color color, int x, int y, int w, int h, uint format)
        {
            labels.Add(new Label { Text = text, Font = font, Color = color, Area = new Rectangle(Px(x), Px(y), Px(w), Px(h)), Format = format });
        }

        // Text goes on last, in one pass, in real pixels.
        void DrawLabels(Graphics g)
        {
            IntPtr hdc = g.GetHdc();
            try
            {
                Native.SetBkMode(hdc, 1); // transparent
                foreach (var label in labels)
                {
                    IntPtr old = Native.SelectObject(hdc, label.Font);
                    Native.SetTextColor(hdc, ColorTranslator.ToWin32(label.Color));
                    var area = new Native.Rect { Left = label.Area.Left, Top = label.Area.Top, Right = label.Area.Right, Bottom = label.Area.Bottom };
                    Native.DrawText(hdc, label.Text, label.Text.Length, ref area, label.Format);
                    Native.SelectObject(hdc, old);
                }
            }
            finally { g.ReleaseHdc(hdc); }
        }

        protected override void Dispose(bool disposing)
        {
            foreach (var font in new[] { titleFont, subFont, headFont, buttonFont }) Native.DeleteObject(font);
            base.Dispose(disposing);
        }

        static void Dot(Graphics g, Color color, int x, int y, int d)
        {
            using (var brush = new SolidBrush(color)) g.FillEllipse(brush, x, y, d, d);
        }

        static void Fill(Graphics g, Color color, Rectangle r, int radius)
        {
            int d = radius * 2;
            using (var path = new GraphicsPath())
            using (var brush = new SolidBrush(color))
            {
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
            }
        }

        // ---------- mouse

        void HitTest(Point p, out int row, out int button)
        {
            float x = p.X / scale, y = p.Y / scale;
            row = -1; button = 0;
            if (y < HeaderH)
            {
                if (x >= LogicalW - 31) button = 2;
                else if (x >= LogicalW - 58) button = 1;
                return;
            }
            int i = (int)((y - HeaderH) / RowH);
            if (i >= 0 && i < Math.Min(sessions.Count, MaxRows)) row = i;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            dragging = true; moved = false;
            dragCursor = Cursor.Position; dragOrigin = Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Point c = Cursor.Position;
                int dx = c.X - dragCursor.X, dy = c.Y - dragCursor.Y;
                if (Math.Abs(dx) > Px(4) || Math.Abs(dy) > Px(4)) moved = true;
                if (moved) Location = new Point(dragOrigin.X + dx, dragOrigin.Y + dy);
                return;
            }
            int row, button;
            HitTest(e.Location, out row, out button);
            if (row != hoverRow || button != hoverButton) { hoverRow = row; hoverButton = button; Invalidate(); }
            Cursor = row >= 0 || button > 0 ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !dragging) return;
            dragging = false;
            if (moved) { SavePosition(); return; }
            int row, button;
            HitTest(e.Location, out row, out button);
            if (button == 2) Hide();
            else if (button == 1) WindowState = FormWindowState.Minimized;
            else if (row >= 0) ClaudeWindow.FocusSession(sessions[row].Pid);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverRow = -1; hoverButton = 0;
            Invalidate();
        }

        // Alt+F4 or closing from the taskbar only hides it; quit from the tray icon.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
        }

        public void SaveSnapshot(string file, List<Session> list)
        {
            SetSessions(list);
            placed = true;
            Location = new Point(-4000, -4000);
            Show();
            Application.DoEvents();
            using (var bmp = new Bitmap(Width, Height))
            {
                DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
                bmp.Save(file, ImageFormat.Png);
            }
        }
    }

    // ------------------------------------------------------------------ tray icon + behaviour

    class WidgetContext : ApplicationContext
    {
        const string SettingsKey = @"Software\ClaudeSessionWidget";

        readonly SessionReader reader = new SessionReader();
        readonly WidgetForm form = new WidgetForm();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer();
        readonly EventWaitHandle showEvent, quitEvent;
        bool autoFollow, claudeWasMinimized;

        public WidgetContext(bool background, EventWaitHandle show, EventWaitHandle quit)
        {
            showEvent = show;
            quitEvent = quit;
            autoFollow = ReadAutoFollow();

            // Native Windows menu and GDI text: .NET's font classes load every installed font first,
            // which takes several seconds on a PC with thousands of fonts.
            var menu = new ContextMenu();
            menu.MenuItems.Add("Show / hide widget", delegate { Toggle(); });
            menu.MenuItems.Add("-");
            var auto = new MenuItem("Show when Claude is minimized") { Checked = autoFollow };
            auto.Click += delegate { autoFollow = !autoFollow; auto.Checked = autoFollow; WriteAutoFollow(autoFollow); };
            var start = new MenuItem("Start with Windows");
            start.Click += delegate { Installer.SetStartup(!Installer.StartupEnabled()); };
            menu.Popup += delegate { start.Checked = Installer.StartupEnabled(); };
            menu.MenuItems.Add(auto);
            menu.MenuItems.Add(start);
            menu.MenuItems.Add("-");
            menu.MenuItems.Add("Quit", delegate { Quit(); });

            form.ContextMenu = menu;
            tray.Icon = form.Icon;
            tray.Text = Program.AppName;
            tray.ContextMenu = menu;
            tray.Visible = true;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Toggle(); };

            refresh.Interval = 2000;
            refresh.Tick += delegate { Reload(); };
            watch.Interval = 500;
            watch.Tick += delegate { Watch(); };

            Reload();
            // Opened by hand: show it now. Started at login: stay in the tray until Claude is minimized.
            if (!background) { claudeWasMinimized = ClaudeWindow.IsMinimized(); form.ShowWidget(); }
            refresh.Start();
            watch.Start();
        }

        void Reload()
        {
            var list = reader.Read();
            form.SetSessions(list);
            int busy = 0, waiting = 0;
            foreach (var s in list) { if (s.Busy) busy++; if (s.Awaiting) waiting++; }
            string tip = "Claude: " + list.Count + " sessions, " + busy + " working";
            if (waiting > 0) tip += ", " + waiting + " need you";
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        void Watch()
        {
            if (quitEvent.WaitOne(0)) { Quit(); return; }
            if (showEvent.WaitOne(0)) { form.ShowWidget(); form.Activate(); }

            // React only when Claude changes between minimized and open, so manual show/hide is respected.
            bool minimized = ClaudeWindow.IsMinimized();
            if (minimized == claudeWasMinimized) return;
            claudeWasMinimized = minimized;
            if (!autoFollow) return;
            if (minimized) { Reload(); form.ShowWidget(); }
            else form.Hide();
        }

        void Toggle()
        {
            if (form.Visible && form.WindowState == FormWindowState.Normal) form.Hide();
            else { form.ShowWidget(); form.Activate(); }
        }

        void Quit()
        {
            refresh.Stop();
            watch.Stop();
            tray.Visible = false;
            tray.Dispose();
            form.Dispose();
            ExitThread();
        }

        static bool ReadAutoFollow()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey))
                return k == null || Convert.ToInt32(k.GetValue("AutoFollow", 1)) != 0;
        }

        static void WriteAutoFollow(bool value)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
                k.SetValue("AutoFollow", value ? 1 : 0, RegistryValueKind.DWord);
        }
    }

    // ------------------------------------------------------------------ per-user install / uninstall

    static class Installer
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "ClaudeSessionWidget";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeSessionWidget";

        public static readonly string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\ClaudeSessionWidget");
        public static readonly string InstalledExe = Path.Combine(InstallDir, "ClaudeSessionWidget.exe");
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeSessionWidget");

        static string MenuLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName + ".lnk"); } }
        static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Program.AppName + ".lnk"); } }

        public static bool StartupEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunName) != null;
        }

        public static void SetStartup(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on)
                {
                    string exe = File.Exists(InstalledExe) ? InstalledExe : Application.ExecutablePath;
                    k.SetValue(RunName, "\"" + exe + "\" --background");
                }
                else k.DeleteValue(RunName, false);
            }
        }

        public static void Install()
        {
            StopRunning();
            Directory.CreateDirectory(InstallDir);
            if (!string.Equals(Application.ExecutablePath, InstalledExe, StringComparison.OrdinalIgnoreCase))
                File.Copy(Application.ExecutablePath, InstalledExe, true);

            Shortcut(MenuLink);
            Shortcut(DesktopLink);
            SetStartup(true);

            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", Program.AppName);
                k.SetValue("DisplayVersion", "1.0.0");
                k.SetValue("Publisher", "Bethwel Monny");
                k.SetValue("DisplayIcon", InstalledExe);
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", "\"" + InstalledExe + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + InstalledExe + "\" --uninstall --quiet");
                k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            // Open it through Explorer so it runs on its own, not as a child of whatever ran the installer.
            Process.Start("explorer.exe", "\"" + MenuLink + "\"");
        }

        public static void Uninstall(bool quiet)
        {
            if (!quiet && MessageBox.Show("Remove " + Program.AppName + "?", Program.AppName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            StopRunning();
            File.Delete(MenuLink);
            File.Delete(DesktopLink);
            SetStartup(false);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\ClaudeSessionWidget", false);
            string position = Path.Combine(DataDir, "position.txt");
            if (File.Exists(position)) File.Delete(position);
            if (Directory.Exists(DataDir) && Directory.GetFileSystemEntries(DataDir).Length == 0) Directory.Delete(DataDir);

            // A running exe cannot delete itself, so a hidden command removes it a moment after we exit.
            if (File.Exists(InstalledExe))
            {
                var psi = new ProcessStartInfo("cmd.exe",
                    "/c ping -n 3 127.0.0.1 >nul & del /q \"" + InstalledExe + "\" & rmdir \"" + InstallDir + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WorkingDirectory = Environment.SystemDirectory;
                Process.Start(psi);
            }
        }

        static void StopRunning()
        {
            Program.Signal(Program.QuitEventName);
            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("ClaudeSessionWidget"))
            {
                using (p)
                {
                    if (p.Id == self) continue;
                    if (!p.WaitForExit(3000)) { p.Kill(); p.WaitForExit(3000); }
                }
            }
        }

        static void Shortcut(string path)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(shellType);
            dynamic link = shell.CreateShortcut(path);
            link.TargetPath = InstalledExe;
            link.WorkingDirectory = InstallDir;
            link.IconLocation = InstalledExe + ",0";
            link.Description = "Shows your running Claude Code sessions";
            link.Save();
        }
    }
}
