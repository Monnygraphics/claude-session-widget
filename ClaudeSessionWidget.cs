// Claude Session Widget - native Windows app (WinForms, .NET Framework 4, built with the csc.exe that ships with Windows).
// Read-only with respect to Claude: it only reads ~/.claude/sessions and the session transcripts.
//
// Command line:
//   (none)               open the widget (or bring up the one already running)
//   --background         start in the tray only (used at Windows login)
//   --install            install for the current user and start it
//   --uninstall          remove it
//   --probe <file>       write the session list to a text file and exit
//   --snapshot <file> [settings]   save a PNG of the widget (or its settings page) and exit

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
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]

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
                    using (var f = new WidgetForm()) f.SaveSnapshot(args[1], new SessionReader().Read(), args.Length > 2 && args[2] == "settings");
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
                sb.AppendLine(string.Format("{0}\t{1}\t{2}\t{3}\t{4}", s.State, s.Title, s.Cwd, s.Pid, s.Id) + "\t" + s.Terminal);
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
        public bool Desktop;              // runs inside the Claude desktop app
        public IntPtr Terminal;           // the window of a session running in a terminal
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
        readonly Dictionary<string, long> titleStamps = new Dictionary<string, long>();
        readonly HashSet<int> claudePids = new HashSet<int>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();

        public SessionReader()
        {
            string claude = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            sessionsDir = Path.Combine(claude, "sessions");
            projectsDir = Path.Combine(claude, "projects");
            json.MaxJsonLength = int.MaxValue;
        }

        const int StaleHours = 72;

        public List<Session> Read()
        {
            var list = new List<Session>();
            if (!Directory.Exists(sessionsDir)) return list;
            claudePids.Clear();
            foreach (var p in Process.GetProcesses())
                using (p)
                    if (p.ProcessName.StartsWith("claude", StringComparison.OrdinalIgnoreCase)) claudePids.Add(p.Id);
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
            if (sid.Length == 0 || !claudePids.Contains(pid)) return null;

            var s = new Session { Pid = pid, Id = sid, Cwd = Text(o, "cwd") };
            s.Desktop = Text(o, "entrypoint") == "claude-desktop";
            if (Text(o, "entrypoint") == "cli") s.Terminal = ClaudeWindow.Terminal(pid);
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

            if (!s.Busy && age > StaleHours * 3600) return null;   // left idle for days: not worth a row

            s.State = s.Awaiting ? "Needs you" : s.Busy ? "Working" : "Idle, " + Ago(age);
            return s;
        }

        static string Text(Dictionary<string, object> o, string key)
        {
            object v;
            return o.TryGetValue(key, out v) && v != null ? v.ToString() : "";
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
            long stamp = File.GetLastWriteTimeUtc(path).Ticks, seen;
            string cached;
            if (titleStamps.TryGetValue(sid, out seen) && seen == stamp && titles.TryGetValue(sid, out cached)) return cached;
            titleStamps[sid] = stamp;
            var m = TitleRx.Matches(ReadTail(path, TitleTail));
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
        [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] public static extern bool FreeConsole();
        [DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, int flags);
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

        static readonly Dictionary<int, IntPtr> terminals = new Dictionary<int, IntPtr>();

        // The terminal window a session runs in: ask its console first, then walk up the parent processes.
        public static IntPtr Terminal(int pid)
        {
            lock (terminals)
            {
                IntPtr h;
                if (terminals.TryGetValue(pid, out h) && Native.IsWindow(h)) return h;
                h = IntPtr.Zero;
                if (Native.AttachConsole(pid))
                {
                    IntPtr console = Native.GetConsoleWindow();
                    Native.FreeConsole();
                    if (console != IntPtr.Zero) h = Native.GetAncestor(console, 3);   // Windows Terminal owns the console's window
                }
                if (h == IntPtr.Zero || !Native.IsWindowVisible(h)) h = Ancestor(pid);
                if (h != IntPtr.Zero) terminals[pid] = h;
                return h;
            }
        }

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

        // Walk up from the session's process to the first ancestor with a window (Claude desktop, VS Code,
        // Windows Terminal...). Stop at Explorer, which owns the taskbar.
        static IntPtr Ancestor(int pid)
        {
            int id = pid;
            for (int depth = 0; depth < 12 && id > 0; depth++)
            {
                try
                {
                    using (var p = Process.GetProcessById(id))
                    {
                        if (p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) break;
                        if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
                        id = Native.ParentPid(p);
                    }
                }
                catch (ArgumentException) { break; }
                catch (InvalidOperationException) { break; }
                catch (System.ComponentModel.Win32Exception) { break; }
            }
            return IntPtr.Zero;
        }

        public static void FocusSession(Session s)
        {
            IntPtr h = s.Terminal != IntPtr.Zero && Native.IsWindow(s.Terminal) ? s.Terminal : Ancestor(s.Pid);
            if (h == IntPtr.Zero) h = Find();
            if (h != IntPtr.Zero) Bring(h);
            if (s.Desktop) OpenInDesktop(s.Id);
        }

        // The desktop app keeps one local_*.json per conversation; its link format opens that conversation.
        static void OpenInDesktop(string sid)
        {
            string local = DesktopId(sid);
            if (local == null) return;
            try { Process.Start("claude://code/continue?session=" + local); }
            catch (System.ComponentModel.Win32Exception) { }   // no app registered for the link: the window is already in front
        }

        static string DesktopId(string sid)
        {
            var roots = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) };
            string packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
            if (Directory.Exists(packages))          // the Store build keeps its data inside its package folder
                foreach (var p in Directory.GetDirectories(packages, "Claude_*")) roots.Add(Path.Combine(p, @"LocalCache\Roaming"));
            string needle = "\"cliSessionId\":\"" + sid + "\"";
            foreach (var root in roots)
            {
                string dir = Path.Combine(root, @"Claude\claude-code-sessions");
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in Directory.GetFiles(dir, "local_*.json", SearchOption.AllDirectories))
                        if (File.ReadAllText(file).Contains(needle)) return Path.GetFileNameWithoutExtension(file);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return null;
        }

        static void Bring(IntPtr h)
        {
            if (Native.IsIconic(h)) Native.ShowWindow(h, 9); // restore
            Native.SetForegroundWindow(h);
        }
    }

    // ------------------------------------------------------------------ look (matches MiNotch)

    class Look
    {
        const string Key = @"Software\ClaudeSessionWidget";

        public static readonly string[] Themes = { "Glass", "Black", "Graphite", "Midnight" };
        public static readonly string[] Motions = { "Still", "Calm", "Lively", "Wild" };
        public static readonly Color[] Accents =
        {
            Color.FromArgb(0xD4, 0xAF, 0x37), Color.FromArgb(0xF2, 0xA9, 0x3A), Color.FromArgb(0x35, 0xC7, 0xB5),
            Color.FromArgb(0x7A, 0xA2, 0xFF), Color.FromArgb(0xE5, 0x70, 0x7A)
        };
        // A vibe sets theme, accent and motion in one tap.
        public static readonly string[] Vibes = { "Olympus", "Tide", "Mint", "Ember", "Rose" };
        static readonly int[][] VibeParts = { new[] { 0, 0, 2 }, new[] { 3, 3, 2 }, new[] { 2, 2, 1 }, new[] { 1, 1, 3 }, new[] { 0, 4, 3 } };

        public int Theme, Accent, Motion = 2, Corners = 18, Size = 100, Solid = 90;

        public void SetVibe(int i) { Theme = VibeParts[i][0]; Accent = VibeParts[i][1]; Motion = VibeParts[i][2]; }
        public bool IsVibe(int i) { return Theme == VibeParts[i][0] && Accent == VibeParts[i][1] && Motion == VibeParts[i][2]; }

        public Color Surface
        {
            get
            {
                if (Theme == 1) return Color.Black;
                if (Theme == 2) return Color.FromArgb(0x1D, 0x1D, 0x1F);
                if (Theme == 3) return Color.FromArgb(0x0C, 0x13, 0x22);
                return Color.FromArgb(0x0E, 0x0D, 0x0C);
            }
        }
        public Color Tint { get { return Accents[Accent]; } }
        public int Alpha { get { return Theme == 0 ? Solid * 255 / 100 : 255; } }

        static int Get(RegistryKey k, string name, int fallback, int min, int max)
        {
            object v = k.GetValue(name);
            return v is int ? Math.Max(min, Math.Min(max, (int)v)) : fallback;
        }

        public static Look Load()
        {
            var l = new Look();
            using (var k = Registry.CurrentUser.OpenSubKey(Key))
            {
                if (k == null) return l;
                l.Theme = Get(k, "Theme", l.Theme, 0, Themes.Length - 1);
                l.Accent = Get(k, "Accent", l.Accent, 0, Accents.Length - 1);
                l.Motion = Get(k, "Motion", l.Motion, 0, Motions.Length - 1);
                l.Corners = Get(k, "Corners", l.Corners, 0, 32);
                l.Size = Get(k, "Size", l.Size, 80, 150);
                l.Solid = Get(k, "Solid", l.Solid, 55, 100);
            }
            return l;
        }

        public void Save()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Key))
            {
                k.SetValue("Theme", Theme); k.SetValue("Accent", Accent); k.SetValue("Motion", Motion);
                k.SetValue("Corners", Corners); k.SetValue("Size", Size); k.SetValue("Solid", Solid);
            }
        }
    }

    // A 32-bit memory picture that both GDI+ and GDI can draw on, with direct access to its pixels.
    class Canvas : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public int Size, Width, Height; public short Planes, Bits;
            public int Compression, ImageSize, XPels, YPels, Used, Important;
        }
        [StructLayout(LayoutKind.Sequential)] struct Pt { public int X, Y; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct Blend { public byte Op, Flags, Alpha, Format; }

        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref Header info, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr screen, IntPtr position, ref Pt size,
            IntPtr source, ref Pt origin, int key, ref Blend blend, int flags);

        public readonly int Width, Height;
        public readonly IntPtr Dc;
        readonly IntPtr bitmap, previous, bits;
        readonly int[] pixels;

        public Canvas(int width, int height)
        {
            Width = width; Height = height;
            var info = new Header { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            Dc = CreateCompatibleDC(IntPtr.Zero);
            bitmap = CreateDIBSection(Dc, ref info, 0, out bits, IntPtr.Zero, 0);
            previous = Native.SelectObject(Dc, bitmap);
            pixels = new int[width * height];
        }

        // Gives every pixel its transparency: rounded corners with smooth edges, premultiplied for Windows.
        public void Round(int radius)
        {
            GdiFlush();
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            radius = Math.Max(0, Math.Min(radius, Math.Min(Width, Height) / 2));
            for (int y = 0; y < Height; y++)
            {
                float dy = y < radius ? radius - y - 0.5f : y >= Height - radius ? y + 0.5f - (Height - radius) : 0;
                for (int x = 0; x < Width; x++)
                {
                    float dx = x < radius ? radius - x - 0.5f : x >= Width - radius ? x + 0.5f - (Width - radius) : 0;
                    int a = 255;
                    if (dx > 0 && dy > 0)
                    {
                        float cover = radius + 0.5f - (float)Math.Sqrt(dx * dx + dy * dy);
                        a = cover >= 1 ? 255 : cover <= 0 ? 0 : (int)(255 * cover);
                    }
                    int i = y * Width + x, c = pixels[i];
                    if (a >= 255) { pixels[i] = c | unchecked((int)0xFF000000); continue; }
                    int r = ((c >> 16) & 255) * a / 255, g = ((c >> 8) & 255) * a / 255, b = (c & 255) * a / 255;
                    pixels[i] = (a << 24) | (r << 16) | (g << 8) | b;
                }
            }
            Marshal.Copy(pixels, 0, bits, pixels.Length);
        }

        public void Present(IntPtr window, int alpha)
        {
            var size = new Pt { X = Width, Y = Height };
            var origin = new Pt();
            var blend = new Blend { Alpha = (byte)alpha, Format = 1 };
            UpdateLayeredWindow(window, IntPtr.Zero, IntPtr.Zero, ref size, Dc, ref origin, 0, ref blend, 2);
        }

        public Bitmap ToBitmap()
        {
            using (var view = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits)) return new Bitmap(view);
        }

        public void Dispose()
        {
            Native.SelectObject(Dc, previous);
            Native.DeleteObject(bitmap);
            DeleteDC(Dc);
        }
    }

    // ------------------------------------------------------------------ widget window

    class WidgetForm : Form
    {
        const int LogicalW = 300, HeaderH = 34, RowH = 48, MaxRows = 8, SettingsH = 372;

        static readonly Color Fg = Color.FromArgb(0xF6, 0xF1, 0xE3);
        static readonly Color Dim = Color.FromArgb(0xA5, 0x9F, 0x8E);
        static readonly Color Red = Color.FromArgb(0xE5, 0x48, 0x4D);
        static readonly Color Grey = Color.FromArgb(0x6E, 0x6A, 0x60);

        const uint LeftText = 0x8824;    // single line, vertically centred, end ellipsis, no & prefix
        const uint CentreText = 0x825;   // single line, centred both ways, no & prefix

        struct Label { public string Text; public IntPtr Font; public Color Color; public Rectangle Area; public uint Format; }
        struct Zone { public Rectangle Area; public string Id; public int Value; }

        readonly float dpi;
        float scale, drawnHeight, opened = 1;
        IntPtr titleFont, subFont, headFont, buttonFont, smallFont, iconFont;
        readonly List<Label> labels = new List<Label>();
        readonly List<Zone> zones = new List<Zone>();
        readonly float[] swell = new float[MaxRows];
        readonly string positionFile;
        readonly System.Windows.Forms.Timer animate = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Look look = Look.Load();
        Canvas canvas;

        List<Session> sessions = new List<Session>();
        Zone hover;
        string slider;                    // the settings slider being dragged
        int pendingSize;
        bool settings, dragging, moved, placed;
        Point dragCursor, dragOrigin;

        public WidgetForm()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;
            positionFile = Path.Combine(Installer.DataDir, "position.txt");
            pendingSize = look.Size;
            MakeFonts();
            Text = Program.AppName;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = true;
            drawnHeight = TargetHeight();
            ResizeToContent();
            animate.Interval = 50;
            animate.Tick += delegate { Frame(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= 0x00020000;      // WS_MINIMIZEBOX: taskbar button can minimize and restore it
                cp.ExStyle |= 0x00080008;    // WS_EX_LAYERED | WS_EX_TOPMOST
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        public void SetSessions(List<Session> list)
        {
            sessions = list;
            Refit();
        }

        public void ShowWidget()
        {
            bool fresh = !Visible || WindowState != FormWindowState.Normal;
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            if (!placed) Place();
            if (fresh) { opened = look.Motion == 0 ? 1 : 0; drawnHeight = TargetHeight(); ResizeToContent(); Render(); }
            Show();
            KeepOnScreen();
            Render();
        }

        public void ShowSettings()
        {
            settings = true;
            ShowWidget();
            Refit();
            Activate();
        }

        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); RunTimer(); }
        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (animate == null) return;
            RunTimer();
            if (Visible && WindowState == FormWindowState.Normal) Render();
        }
        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        // Nothing animates while the widget is hidden or minimized.
        void RunTimer()
        {
            animate.Enabled = Visible && WindowState == FormWindowState.Normal && look.Motion > 0;
        }

        void Frame()
        {
            opened = Math.Min(1, opened + 0.13f);
            float target = TargetHeight();
            drawnHeight = Math.Abs(target - drawnHeight) < 1 ? target : drawnHeight + (target - drawnHeight) * 0.4f;
            for (int i = 0; i < MaxRows; i++)
                swell[i] += ((hover.Id == "row" && hover.Value == i ? 1 : 0) - swell[i]) * 0.4f;
            ResizeToContent();
            Render();
        }

        void Refit()
        {
            if (look.Motion == 0 || !Visible) drawnHeight = TargetHeight();
            ResizeToContent();
            RunTimer();
            Render();
        }

        int Px(float logical) { return (int)Math.Round(logical * scale); }

        float TargetHeight()
        {
            if (settings) return SettingsH;
            if (sessions.Count == 0) return HeaderH + 52;
            int h = HeaderH + Math.Min(sessions.Count, MaxRows) * RowH + 6;
            if (sessions.Count > MaxRows) h += 20;
            return h;
        }

        // Grows upwards when it sits in the lower half of the screen, so it stays anchored to its corner.
        void ResizeToContent()
        {
            var size = new Size(Px(LogicalW), Px(drawnHeight));
            if (ClientSize == size) return;
            bool low = Visible && placed && Top + Height / 2 > Screen.FromControl(this).WorkingArea.Height / 2;
            int bottom = Bottom;
            ClientSize = size;
            if (low && !dragging) Top = bottom - Height;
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

        void Render()
        {
            if (!IsHandleCreated || WindowState != FormWindowState.Normal) return;
            int w = ClientSize.Width, h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;
            if (canvas == null || canvas.Width != w || canvas.Height != h)
            {
                if (canvas != null) canvas.Dispose();
                canvas = new Canvas(w, h);
            }
            labels.Clear();
            zones.Clear();
            float t = look.Motion == 0 ? 0 : (float)clock.Elapsed.TotalSeconds;
            int logicalH = (int)Math.Ceiling(h / scale);

            using (Graphics g = Graphics.FromHdc(canvas.Dc))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(look.Surface);
                g.ScaleTransform(scale, scale);
                Backdrop(g, t, logicalH);
                Header(g, t);
                if (settings) Settings(g); else Rows(g, t);
                Border(g, t, logicalH);
            }
            DrawLabels(canvas.Dc);
            canvas.Round(Px(look.Corners));
            canvas.Present(Handle, (int)(look.Alpha * Ease(opened)));
        }

        static float Ease(float x) { return 1 - (1 - x) * (1 - x) * (1 - x); }
        static float Wave(float x) { return (float)(0.5 + 0.5 * Math.Sin(x)); }

        void Backdrop(Graphics g, float t, int h)
        {
            // soft light from the top, in the accent colour
            using (var shine = new LinearGradientBrush(new Rectangle(0, 0, LogicalW, 90), Color.FromArgb(34, look.Tint), Color.FromArgb(0, look.Tint), 90f))
                g.FillRectangle(shine, 0, 0, LogicalW, 89);
            if (look.Motion < 3) return;
            for (int i = 0; i < 3; i++)      // slow drifting glows
            {
                float x = LogicalW * Wave(t * 0.31f + i * 2.1f), y = h * Wave(t * 0.23f + i * 4.2f);
                using (var path = new GraphicsPath())
                {
                    path.AddEllipse(x - 70, y - 70, 140, 140);
                    using (var glow = new PathGradientBrush(path))
                    {
                        glow.CenterColor = Color.FromArgb(38, look.Tint);
                        glow.SurroundColors = new[] { Color.FromArgb(0, look.Tint) };
                        g.FillPath(glow, path);
                    }
                }
            }
        }

        void Header(Graphics g, float t)
        {
            bool needs = false, busy = false;
            foreach (var s in sessions) { needs |= s.Awaiting; busy |= s.Busy; }
            Color light = needs ? Red : look.Tint;
            float breath = Wave(t * (needs ? 6f : busy ? 3.5f : 1.25f));
            Halo(g, light, 17, 17, 6 + breath * 5, (int)(30 + breath * 60));
            Dot(g, light, 12.5f, 12.5f, 9);
            Write(settings ? "Look and feel" : "Claude sessions (" + sessions.Count + ")", headFont, Fg, 30, 7, 160, 20, LeftText);

            Button("gear", "\uE713", LogicalW - 85, settings);
            Button("min", "–", LogicalW - 58, false);
            Button("close", "×", LogicalW - 31, false);
            foreach (var z in zones)
                if (z.Id == hover.Id && z.Id != null && z.Area.Y == 5)
                    Fill(g, z.Id == "close" ? Color.FromArgb(160, Red) : Color.FromArgb(34, Color.White), z.Area, 7);

            if (look.Motion < 2) return;
            // the MiNotch thread: a line of light that runs under the title
            float run = (t * (busy ? 110 : 45)) % (LogicalW + 120) - 60;
            using (var thread = new LinearGradientBrush(new RectangleF(run - 61, 0, 122, 2), Color.Transparent, Color.Transparent, 0f))
            {
                var blend = new ColorBlend(3);
                blend.Colors = new[] { Color.FromArgb(0, light), Color.FromArgb(200, light), Color.FromArgb(0, light) };
                blend.Positions = new[] { 0f, 0.5f, 1f };
                thread.InterpolationColors = blend;
                g.FillRectangle(thread, run - 60, HeaderH - 3, 120, 1.5f);
            }
        }

        void Button(string id, string glyph, int x, bool on)
        {
            zones.Add(new Zone { Area = new Rectangle(x, 5, 24, 24), Id = id });
            Write(glyph, id == "gear" ? iconFont : buttonFont, on ? look.Tint : hover.Id == id ? Fg : Dim, x, id == "gear" ? 5 : 4, 24, 24, CentreText);
        }

        void Rows(Graphics g, float t)
        {
            if (sessions.Count == 0)
                Write("No live Claude sessions right now.", subFont, Dim, 16, HeaderH + 14, LogicalW - 32, 20, LeftText);

            int shown = Math.Min(sessions.Count, MaxRows);
            for (int i = 0; i < shown; i++)
            {
                Session s = sessions[i];
                int y = HeaderH + i * RowH;
                // rows slide in one after another when the widget opens
                float enter = look.Motion >= 2 ? Ease(Math.Max(0, Math.Min(1, opened * 2f - i * 0.12f))) : 1;
                int slide = (int)((1 - enter) * 60);
                float lift = look.Motion == 0 ? (hover.Id == "row" && hover.Value == i ? 1 : 0) : swell[i];
                var card = new Rectangle(8 + slide - (int)Math.Round(lift * 3), y, LogicalW - 16 + (int)Math.Round(lift * 6), RowH - 6);
                int radius = Math.Max(2, look.Corners * 2 / 3);
                Fill(g, Color.FromArgb(16 + (int)(lift * 20), Color.White), card, radius);
                if (s.Awaiting) Stroke(g, Color.FromArgb(70 + (int)(150 * Wave(t * 5f)), Red), card, radius, 1.4f);
                else if (lift > 0.05f) Stroke(g, Color.FromArgb((int)(120 * lift), look.Tint), card, radius, 1f);

                float cx = 22 + slide, cy = y + 16;
                if (s.Awaiting)
                {
                    float ring = look.Motion >= 2 ? (t * 0.9f) % 1 : 0;
                    if (look.Motion >= 2)
                        using (var pen = new Pen(Color.FromArgb((int)(200 * (1 - ring)), Red), 1.5f))
                            g.DrawEllipse(pen, cx - 4 - ring * 8, cy - 4 - ring * 8, 8 + ring * 16, 8 + ring * 16);
                    Dot(g, Red, cx - 4.5f, cy - 4.5f, 9);
                }
                else if (s.Busy && look.Motion >= 2)      // dancing bars while Claude works
                    for (int b = 0; b < 3; b++)
                    {
                        float tall = 4 + 9 * Wave(t * (6.5f + b * 1.7f) + b * 2 + i);
                        using (var brush = new SolidBrush(look.Tint)) g.FillRectangle(brush, cx - 5 + b * 4, cy + 6 - tall, 2.6f, tall);
                    }
                else if (s.Busy)
                {
                    Halo(g, look.Tint, cx, cy, 8, 40 + (int)(60 * Wave(t * 3.5f)));
                    Dot(g, look.Tint, cx - 4.5f, cy - 4.5f, 9);
                }
                else Dot(g, Grey, cx - 4, cy - 4, 8);

                Write(s.Title, titleFont, Fg, 36 + slide, y + 3, LogicalW - 54 - slide, 20, LeftText);
                Write(s.Folder + "  ·  " + s.State, subFont, s.Awaiting ? Red : s.Busy ? look.Tint : Dim, 36 + slide, y + 22, LogicalW - 54 - slide, 17, LeftText);
                zones.Add(new Zone { Area = new Rectangle(8, y, LogicalW - 16, RowH - 6), Id = "row", Value = i });
            }
            if (sessions.Count > shown)
                Write("+ " + (sessions.Count - shown) + " more", subFont, Dim, 16, HeaderH + shown * RowH, 200, 18, LeftText);
        }

        void Settings(Graphics g)
        {
            Heading("VIBE", 40);
            Chips(g, "vibe", Look.Vibes, 58, -1);
            Heading("THEME", 90);
            Chips(g, "theme", Look.Themes, 108, look.Theme);
            Heading("ACCENT", 140);
            for (int i = 0; i < Look.Accents.Length; i++)
            {
                int x = 16 + i * 34;
                Dot(g, Look.Accents[i], x + 3, 161, 18);
                if (i == look.Accent) using (var pen = new Pen(Fg, 1.6f)) g.DrawEllipse(pen, x, 158, 24, 24);
                zones.Add(new Zone { Area = new Rectangle(x, 158, 24, 24), Id = "accent", Value = i });
            }
            Heading("MOTION", 190);
            Chips(g, "motion", Look.Motions, 208, look.Motion);
            Slider(g, "corners", "Rounded corners", look.Corners, 0, 32, look.Corners.ToString(), 242);
            Slider(g, "size", "Size", pendingSize, 80, 150, pendingSize + "%", 284);
            Slider(g, "solid", look.Theme == 0 ? "Glass strength" : "Glass strength (Glass theme)", look.Solid, 55, 100, look.Solid + "%", 326);
        }

        void Heading(string text, int y) { Write(text, smallFont, Dim, 16, y, 200, 16, LeftText); }

        void Chips(Graphics g, string id, string[] names, int y, int selected)
        {
            int gap = 5, width = (LogicalW - 32 - gap * (names.Length - 1)) / names.Length;
            for (int i = 0; i < names.Length; i++)
            {
                var r = new Rectangle(16 + i * (width + gap), y, width, 26);
                bool on = id == "vibe" ? look.IsVibe(i) : i == selected;
                bool over = hover.Id == id && hover.Value == i;
                int radius = Math.Min(13, Math.Max(2, look.Corners * 2 / 3));
                Fill(g, on ? Color.FromArgb(60, look.Tint) : Color.FromArgb(over ? 34 : 16, Color.White), r, radius);
                if (on) Stroke(g, look.Tint, r, radius, 1.2f);
                Write(names[i], subFont, on || over ? Fg : Dim, r.X, r.Y, r.Width, r.Height, CentreText);
                zones.Add(new Zone { Area = r, Id = id, Value = i });
            }
        }

        void Slider(Graphics g, string id, string name, int value, int min, int max, string shown, int y)
        {
            Write(name, subFont, Dim, 16, y, 200, 16, LeftText);
            Write(shown, subFont, Fg, LogicalW - 66, y, 50, 16, 0x8826);    // right aligned
            float x = 20 + (LogicalW - 40) * (value - min) / (float)(max - min);
            Fill(g, Color.FromArgb(40, Color.White), new Rectangle(16, y + 25, LogicalW - 32, 4), 2);
            using (var brush = new SolidBrush(look.Tint)) g.FillRectangle(brush, 18, y + 25, Math.Max(0, x - 18), 4);
            Dot(g, Fg, x - 7, y + 20, 14);
            zones.Add(new Zone { Area = new Rectangle(8, y + 17, LogicalW - 16, 20), Id = id });
        }

        void Border(Graphics g, float t, int h)
        {
            var edge = new Rectangle(0, 0, LogicalW - 1, h - 1);
            Stroke(g, Color.FromArgb(look.Theme == 1 ? 40 : 75, look.Theme == 1 ? Color.White : look.Tint), edge, look.Corners, 1.2f);
            if (look.Motion < 3) return;
            float angle = (t * 80) % 360;         // a light that travels round the edge
            using (var sweep = new LinearGradientBrush(new Rectangle(-2, -2, LogicalW + 4, h + 4), Color.Transparent, Color.Transparent, angle, true))
            {
                var blend = new ColorBlend(4);
                blend.Colors = new[] { Color.FromArgb(0, look.Tint), Color.FromArgb(0, look.Tint), Color.FromArgb(235, look.Tint), Color.FromArgb(0, look.Tint) };
                blend.Positions = new[] { 0f, 0.55f, 0.8f, 1f };
                sweep.InterpolationColors = blend;
                using (var pen = new Pen(sweep, 2f))
                using (var path = Rounded(edge, look.Corners)) g.DrawPath(pen, path);
            }
        }

        void MakeFonts()
        {
            scale = dpi * look.Size / 100f;
            FreeFonts();
            titleFont = NewFont("Segoe UI Semibold", 13);
            subFont = NewFont("Segoe UI", 11);
            headFont = NewFont("Segoe UI Semibold", 12.5f);
            buttonFont = NewFont("Segoe UI", 16);
            smallFont = NewFont("Segoe UI Semibold", 9.5f);
            iconFont = NewFont("Segoe MDL2 Assets", 13);
        }

        IntPtr NewFont(string face, float logicalPixels)
        {
            int weight = face.EndsWith("Semibold") ? 600 : 400;
            // grayscale smoothing (4): ClearType leaves colour fringes on a see-through window
            return Native.CreateFont(-Px(logicalPixels), 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 4, 0, face);
        }

        void FreeFonts()
        {
            foreach (var font in new[] { titleFont, subFont, headFont, buttonFont, smallFont, iconFont })
                if (font != IntPtr.Zero) Native.DeleteObject(font);
        }

        void Write(string text, IntPtr font, Color color, int x, int y, int w, int h, uint format)
        {
            labels.Add(new Label { Text = text, Font = font, Color = color, Area = new Rectangle(Px(x), Px(y), Px(w), Px(h)), Format = format });
        }

        // Text goes on last, in one pass, in real pixels.
        void DrawLabels(IntPtr hdc)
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

        protected override void Dispose(bool disposing)
        {
            animate.Dispose();
            FreeFonts();
            if (canvas != null) { canvas.Dispose(); canvas = null; }
            base.Dispose(disposing);
        }

        static void Dot(Graphics g, Color color, float x, float y, float d)
        {
            using (var brush = new SolidBrush(color)) g.FillEllipse(brush, x, y, d, d);
        }

        static void Halo(Graphics g, Color color, float cx, float cy, float r, int alpha)
        {
            using (var brush = new SolidBrush(Color.FromArgb(alpha, color))) g.FillEllipse(brush, cx - r, cy - r, r * 2, r * 2);
        }

        static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d < 1) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        static void Fill(Graphics g, Color color, Rectangle r, int radius)
        {
            using (var path = Rounded(r, radius))
            using (var brush = new SolidBrush(color)) g.FillPath(brush, path);
        }

        static void Stroke(Graphics g, Color color, Rectangle r, int radius, float width)
        {
            using (var path = Rounded(r, radius))
            using (var pen = new Pen(color, width)) g.DrawPath(pen, path);
        }

        // ---------- mouse

        Zone HitTest(Point p)
        {
            var at = new Point((int)(p.X / scale), (int)(p.Y / scale));
            foreach (var z in zones) if (z.Area.Contains(at)) return z;
            return new Zone();
        }

        void Slide(int x)
        {
            float f = Math.Max(0, Math.Min(1, (x / scale - 20) / (LogicalW - 40)));
            if (slider == "corners") look.Corners = (int)Math.Round(f * 32);
            else if (slider == "size") pendingSize = 80 + (int)Math.Round(f * 14) * 5;
            else look.Solid = 55 + (int)Math.Round(f * 45);
            Render();
        }

        void Choose(Zone z)
        {
            if (z.Id == "vibe") look.SetVibe(z.Value);
            else if (z.Id == "theme") look.Theme = z.Value;
            else if (z.Id == "accent") look.Accent = z.Value;
            else if (z.Id == "motion") look.Motion = z.Value;
            else return;
            look.Save();
            opened = 1;
            Refit();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Zone z = HitTest(e.Location);
            if (z.Id == "corners" || z.Id == "size" || z.Id == "solid") { slider = z.Id; Slide(e.X); return; }
            dragging = true; moved = false;
            dragCursor = Cursor.Position; dragOrigin = Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (slider != null) { Slide(e.X); return; }
            if (dragging)
            {
                Point c = Cursor.Position;
                int dx = c.X - dragCursor.X, dy = c.Y - dragCursor.Y;
                if (Math.Abs(dx) > Px(4) || Math.Abs(dy) > Px(4)) moved = true;
                if (moved) Location = new Point(dragOrigin.X + dx, dragOrigin.Y + dy);
                return;
            }
            Zone z = HitTest(e.Location);
            if (z.Id != hover.Id || z.Value != hover.Value) { hover = z; Render(); }
            Cursor = z.Id != null ? Cursors.Hand : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (slider != null)
            {
                slider = null;
                // size is applied on release, so the slider does not move away from the mouse while dragging
                if (pendingSize != look.Size) { look.Size = pendingSize; MakeFonts(); }
                look.Save();
                Refit();
                return;
            }
            if (!dragging) return;
            dragging = false;
            if (moved) { SavePosition(); return; }
            Zone z = HitTest(e.Location);
            if (z.Id == "close") { settings = false; Hide(); }
            else if (z.Id == "min") WindowState = FormWindowState.Minimized;
            else if (z.Id == "gear") { settings = !settings; hover = new Zone(); Refit(); }
            else if (z.Id == "row") ClaudeWindow.FocusSession(sessions[z.Value]);
            else Choose(z);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = new Zone();
            Render();
        }

        // Alt+F4 or closing from the taskbar only hides it; quit from the tray icon.
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            base.OnFormClosing(e);
        }

        public void SaveSnapshot(string file, List<Session> list, bool settingsPage)
        {
            settings = settingsPage;
            sessions = list;
            placed = true;
            drawnHeight = TargetHeight();
            ResizeToContent();
            Location = new Point(-4000, -4000);
            Show();
            animate.Stop();
            opened = 1;
            Render();
            using (var bmp = canvas.ToBitmap()) bmp.Save(file, ImageFormat.Png);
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
        bool autoFollow;
        List<Session> latest = new List<Session>();
        List<IntPtr> minimized = new List<IntPtr>();

        public WidgetContext(bool background, EventWaitHandle show, EventWaitHandle quit)
        {
            showEvent = show;
            quitEvent = quit;
            autoFollow = ReadAutoFollow();

            // Native Windows menu and GDI text: .NET's font classes load every installed font first,
            // which takes several seconds on a PC with thousands of fonts.
            var menu = new ContextMenu();
            menu.MenuItems.Add("Show / hide widget", delegate { Toggle(); });
            menu.MenuItems.Add("Settings", delegate { form.ShowSettings(); });
            menu.MenuItems.Add("-");
            var auto = new MenuItem("Show when Claude or its terminal is minimized") { Checked = autoFollow };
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

            var unused = form.Handle;          // so scan results can be posted back before it is first shown
            Show(reader.Read());
            // Opened by hand: show it now. Started at login: stay in the tray until Claude is minimized.
            if (!background) { minimized = Minimized(); form.ShowWidget(); }
            refresh.Start();
            watch.Start();
        }

        int scanning;

        void Reload()
        {
            if (Interlocked.Exchange(ref scanning, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var list = reader.Read();
                    if (form.IsHandleCreated) form.BeginInvoke((MethodInvoker)delegate { Show(list); });
                }
                catch (IOException) { }
                catch (InvalidOperationException) { }
                finally { Interlocked.Exchange(ref scanning, 0); }
            });
        }

        void Show(List<Session> list)
        {
            latest = list;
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

            // React only when a Claude window is newly minimized or brought back, so manual show/hide is respected.
            var now = Minimized();
            bool went = now.Exists(delegate(IntPtr h) { return !minimized.Contains(h); });
            bool back = minimized.Exists(delegate(IntPtr h) { return !now.Contains(h) && Native.IsWindow(h) && !Native.IsIconic(h); });
            minimized = now;
            if (!autoFollow) return;
            if (went) { Reload(); form.ShowWidget(); }
            else if (back) form.Hide();
        }

        // The Claude desktop window and any terminal running Claude, if minimized.
        List<IntPtr> Minimized()
        {
            var found = new List<IntPtr>();
            IntPtr desktop = ClaudeWindow.Find();
            if (desktop != IntPtr.Zero && Native.IsIconic(desktop)) found.Add(desktop);
            foreach (var s in latest)
                if (s.Terminal != IntPtr.Zero && Native.IsIconic(s.Terminal) && !found.Contains(s.Terminal)) found.Add(s.Terminal);
            return found;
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
                k.SetValue("DisplayVersion", "1.1.1");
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
