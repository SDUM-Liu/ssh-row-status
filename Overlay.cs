// Build with the .NET Framework C# compiler. No network, file, or input hooks.
// Only reads accessible tree coordinates from the VS Code process identified by the extension.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;
using Rect = System.Windows.Rect;

public class Entry {
    public string alias { get; set; }
    public string state { get; set; }
}
public class Snapshot {
    public int pid { get; set; }
    public bool focused { get; set; }
    public Entry[] rows { get; set; }
}
internal class Dot {
    internal int X, Y, Radius;
    internal string State;
}
internal class Frame {
    internal IntPtr Window;
    internal Snapshot Input;
    internal DateTime Time = DateTime.UtcNow;
    internal readonly List<Dot> Dots = new List<Dot>();
    internal string Result;
}

internal static class Reader {
    static readonly Condition Tree = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tree);
    static readonly Condition Item = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem);
    static readonly Condition Label = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);

    internal static Entry Match(string text, Dictionary<string, Entry> entries) {
        string name = (text ?? "").Trim();
        Entry entry;
        if (entries.TryGetValue(name, out entry)) return entry;
        int index = name.IndexOfAny(new char[] { ',', '，', ' ', '\t', '\n', '（', '(' });
        return index > 0 && entries.TryGetValue(name.Substring(0, index), out entry) ? entry : null;
    }

    internal static Dot Position(Rect area, Rect row, Rect label, string state) {
        if (area.IsEmpty || row.IsEmpty || row.Height < 8 || row.Height > 150) return null;
        double y = row.Top + row.Height / 2;
        int r = Math.Max(3, Math.Min(12, (int)Math.Round(row.Height * 0.19)));
        if (y - r < area.Top || y + r > area.Bottom || area.Width < 10 * r) return null;
        double right = area.Right - 3.3 * r;
        double x = right;
        if (!label.IsEmpty && Math.Abs(label.Top + label.Height / 2 - y) < row.Height / 2
            && label.Right + 3 * r <= right && label.Right >= area.Left) x = label.Right + 2.6 * r;
        else if (row.Width < area.Width * 0.74 && row.Right + 3 * r < right)
            x = row.Right + 2.6 * r;
        else {
            // If Chromium exposes only a full row, leave room for its two connection actions on hover.
            Point mouse = Cursor.Position;
            if (area.Contains(mouse.X, mouse.Y) && Math.Abs(mouse.Y - y) <= row.Height / 2)
                x -= row.Height * 2.1;
        }
        if (x < area.Left + 2 * r) return null;
        return new Dot { X = (int)Math.Round(x), Y = (int)Math.Round(y), Radius = r, State = state };
    }

    internal static Frame Read(IntPtr hwnd, Snapshot data) {
        Frame f = new Frame { Window = hwnd, Input = data, Result = "noTree" };
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (Entry entry in data.rows) if (!String.IsNullOrEmpty(entry.alias)) entries[entry.alias] = entry;
        var root = AutomationElement.FromHandle(hwnd);
        if (root == null || root.Current.ProcessId != data.pid) { f.Result = "window"; return f; }
        // Search for Tree controls, never read document contents or enumerate the desktop.
        var trees = root.FindAll(TreeScope.Descendants, Tree);
        foreach (AutomationElement tree in trees) {
            string title = tree.Current.Name ?? "";
            if (title.IndexOf("SSH", StringComparison.OrdinalIgnoreCase) < 0
                && title.IndexOf("Remotes", StringComparison.OrdinalIgnoreCase) < 0
                && title.IndexOf("远程", StringComparison.Ordinal) < 0
                && title.IndexOf("遠端", StringComparison.Ordinal) < 0
                && tree.Current.AutomationId != "remoteTargets") continue;
            Rect area = tree.Current.BoundingRectangle;
            if (area.IsEmpty || tree.Current.IsOffscreen) continue;
            f.Result = "noMatch";
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            AutomationElementCollection rows;
            using (cache.Activate()) rows = tree.FindAll(TreeScope.Descendants, Item);
            foreach (AutomationElement row in rows) {
                Rect bounds = row.Cached.BoundingRectangle;
                if (row.Cached.IsOffscreen || bounds.IsEmpty || !area.IntersectsWith(bounds)) continue;
                Entry entry = Match(row.Cached.Name, entries);
                Rect label = Rect.Empty;
                // A tooltip can replace a row's accessible name. Only accept exact visible aliases.
                if (entry == null || bounds.Width > area.Width * 0.74) {
                    AutomationElementCollection labels;
                    using (cache.Activate()) labels = row.FindAll(TreeScope.Descendants, Label);
                    foreach (AutomationElement text in labels) {
                        Rect box = text.Cached.BoundingRectangle;
                        if (box.IsEmpty || Math.Abs(box.Top + box.Height / 2 - bounds.Top - bounds.Height / 2) > bounds.Height * 0.48) continue;
                        Entry other;
                        if (entries.TryGetValue((text.Cached.Name ?? "").Trim(), out other)
                            && (entry == null || other == entry)) {
                            label = box;
                            entry = other;
                            break;
                        }
                    }
                }
                if (entry == null) continue;
                Dot dot = Position(area, bounds, label, entry.state);
                if (dot != null) f.Dots.Add(dot);
            }
            if (f.Dots.Count != 0) { f.Result = "visible"; break; }
        }
        f.Time = DateTime.UtcNow;
        return f;
    }
}

internal sealed class Layer : Form {
    internal const int Flags = 0x08000000 | 0x00080000 | 0x00000080 | 0x00000020;
    // WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get { var cp = base.CreateParams; cp.ExStyle |= Flags; return cp; }
    }
    Frame current;
    internal Layer() {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = TransparencyKey = Color.Magenta;
        DoubleBuffered = true;
    }
    internal void Render(Frame frame) {
        if (frame == null || frame.Dots.Count == 0) {
            if (Visible) Hide();
            current = null;
            return;
        }
        if (current == frame) return;
        Rectangle rect = Rectangle.Empty;
        foreach (Dot d in frame.Dots) {
            var box = new Rectangle(d.X-d.Radius-2, d.Y-d.Radius-2, d.Radius*2+5, d.Radius*2+5);
            rect = rect.IsEmpty ? box : Rectangle.Union(rect, box);
        }
        current = frame;
        Bounds = rect;
        if (!Visible) Show();
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e) {
        base.OnPaint(e);
        if (current == null) return;
        foreach (Dot d in current.Dots) {
            int x = d.X - Left, y = d.Y - Top, r = d.Radius;
            Color color = d.State == "online" ? Color.FromArgb(29,193,117) :
                d.State == "offline" ? Color.FromArgb(245,84,83) : Color.FromArgb(150,158,171);
            using (var b = new SolidBrush(color))
            using (var p = new Pen(Color.FromArgb(55,65,78), 1)) {
                e.Graphics.FillEllipse(b, x-r, y-r, 2*r, 2*r);
                e.Graphics.DrawEllipse(p, x-r, y-r, 2*r, 2*r);
            }
            if (d.State == "offline") e.Graphics.DrawLine(Pens.White, x-r/2, y, x+r/2, y);
            if (d.State == "unknown") e.Graphics.FillEllipse(Brushes.White, x-1, y-1, 2, 2);
        }
    }
}

internal static class Program {
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    static volatile Snapshot data;
    static volatile Frame last;
    static volatile bool exit;
    static readonly AutoResetEvent Signal = new AutoResetEvent(false);

    static IntPtr Target(Snapshot s) {
        if (s == null || !s.focused || s.pid <= 0) return IntPtr.Zero;
        IntPtr h = GetForegroundWindow();
        uint id;
        GetWindowThreadProcessId(h, out id);
        return id == s.pid ? h : IntPtr.Zero;
    }
    static void Listen() {
        try {
            var decoder = new JavaScriptSerializer();
            string line;
            while ((line = Console.ReadLine()) != null) {
                data = decoder.Deserialize<Snapshot>(line);
                Signal.Set();
            }
        } catch { }
        finally { exit = true; Signal.Set(); }
    }
    static void Poll() {
        string previous = "";
        while (!exit) {
            Snapshot active = data;
            IntPtr hwnd = Target(active);
            Frame f = null;
            if (hwnd != IntPtr.Zero && active.rows != null && active.rows.Length != 0) {
                try { f = Reader.Read(hwnd, active); }
                catch { f = new Frame { Result="uiaError", Window=hwnd, Input=active }; }
            }
            last = f;
            string message = f == null ? "inactive 0" : f.Result + " " + f.Dots.Count;
            if (previous != message) {
                try { Console.WriteLine(message); Console.Out.Flush(); } catch { exit=true; }
                previous = message;
            }
            Signal.WaitOne(f == null || f.Result == "noTree" ? 1150 : 390);
        }
    }
    [STAThread]
    static void Main() {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
        catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
        Console.InputEncoding = new System.Text.UTF8Encoding(false);
        new Thread(Listen) { IsBackground=true }.Start();
        new Thread(Poll) { IsBackground=true }.Start();
        using (var layer = new Layer())
        using (var tick = new System.Windows.Forms.Timer { Interval=70 }) {
            tick.Tick += delegate {
                if (exit) { tick.Stop(); layer.Hide(); Application.ExitThread(); return; }
                var frame = last;
                if (frame == null || frame.Input != data || Target(data) != frame.Window
                    || (DateTime.UtcNow - frame.Time).TotalSeconds > 1.8) frame = null;
                layer.Render(frame);
            };
            tick.Start();
            Application.Run();
        }
    }
}
