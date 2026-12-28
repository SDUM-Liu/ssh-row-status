// Build alongside Overlay.cs with /main:SmokeTest. The only UI Automation
// target is this executable's own temporary child process.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Rect = System.Windows.Rect;

internal static class SmokeTest {
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);

    sealed class Fixture : Form {
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams {
            get { var p = base.CreateParams; p.ExStyle |= 0x080000A0; return p; }
        }
    }

    static void Check(bool ok, string message) {
        if (!ok) throw new InvalidOperationException(message);
    }

    static int Child() {
        Application.EnableVisualStyles();
        using (var f = new Fixture { ShowInTaskbar = false, Opacity = 0.005,
            StartPosition = FormStartPosition.Manual, Location = new Point(30, 40),
            FormBorderStyle = FormBorderStyle.None, ClientSize = new Size(570, 265) })
        using (var timer = new Timer { Interval = 10000 }) {
            var tree = new TreeView { Dock = DockStyle.Fill,
                AccessibleName = "Remotes (Tunnels/SSH)" };
            f.Controls.Add(tree);
            var group = tree.Nodes.Add("SSH");
            var green = group.Nodes.Add("sample-green-lab");
            group.Nodes.Add("sample-green-lab-extra");
            var red = group.Nodes.Add("sample-red-lab");
            group.Expand();
            timer.Tick += delegate { f.Close(); };
            f.Shown += delegate {
                timer.Start();
                var a = tree.RectangleToScreen(green.Bounds);
                var b = tree.RectangleToScreen(red.Bounds);
                Console.WriteLine("{0} {1} {2} {3} {4}", f.Handle.ToInt64(),
                    a.Right, a.Top + a.Height/2, b.Right, b.Top + b.Height/2);
                Console.Out.Flush();
                var stop = new System.Threading.Thread(new System.Threading.ThreadStart(delegate {
                    Console.ReadLine();
                    try { f.BeginInvoke(new Action(f.Close)); }
                    catch (InvalidOperationException) { }
                }));
                stop.IsBackground = true;
                stop.Start();
            };
            Application.Run(f);
        }
        return 0;
    }

    static void VerifyDot(Dot dot, string state, int labelRight, int y) {
        Check(dot.State == state, "Wrong host status");
        Check(Math.Abs(dot.Y - y) <= 1, "Dot is not centered on the expected row");
        Check(dot.X > labelRight && dot.X <= labelRight + 4 * dot.Radius,
            "Dot does not follow the visible host label");
    }

    static void Verify(Process child) {
        string line = child.StandardOutput.ReadLine();
        Check(line != null, "Synthetic window failed to start");
        var values = line.Split(' ');
        var hwnd = new IntPtr(long.Parse(values[0]));
        var snapshot = new Snapshot { pid = child.Id, focused = true, rows = new[] {
            new Entry { alias = "sample-red-lab", state = "offline" },
            new Entry { alias = "sample-green-lab", state = "online" },
            new Entry { alias = "absent-host", state = "unknown" }
        }};
        var f = Reader.Read(hwnd, snapshot);
        Check(f.Result == "visible" && f.Dots.Count == 2, "Expected two exact aliases, got " + f.Result + " " + f.Dots.Count);
        f.Dots.Sort((a,b) => a.Y.CompareTo(b.Y));
        VerifyDot(f.Dots[0], "online", int.Parse(values[1]), int.Parse(values[2]));
        VerifyDot(f.Dots[1], "offline", int.Parse(values[3]), int.Parse(values[4]));
        using (var layer = new Layer()) {
            layer.Render(f);
            Application.DoEvents();
            Console.WriteLine("visible={0} containsFocus={1} foreground={2} styles={3:X} bounds={4}", layer.Visible,layer.ContainsFocus,GetForegroundWindow()==layer.Handle,GetWindowLong(layer.Handle,-20),layer.Bounds);
            Check(layer.Visible && GetForegroundWindow()!=layer.Handle, "Overlay must not become the foreground window");
            Check((GetWindowLong(layer.Handle,-20)&0x08080020)==0x08080020, "Missing native layer styles");
            using (var image=new Bitmap(layer.Width,layer.Height)) {
                layer.DrawToBitmap(image,layer.ClientRectangle);
                Color a=image.GetPixel(f.Dots[0].X-layer.Left,f.Dots[0].Y-layer.Top);
                Color b=image.GetPixel(f.Dots[1].X-layer.Left,f.Dots[1].Y-layer.Top-2);
                Check(a.G>a.R && b.R>b.G, "Dot colors");
            }
            layer.Render(null);
            Check(!layer.Visible, "Stale overlay");
        }
        snapshot.rows = new[] { new Entry { alias = "sample-red-lab", state = "unknown" } };
        f = Reader.Read(hwnd, snapshot);
        Check(f.Dots.Count == 1 && f.Dots[0].State == "unknown", "Unknown state or removed host not handled");
        snapshot.rows = new Entry[0];
        Check(Reader.Read(hwnd, snapshot).Dots.Count == 0, "Empty snapshot must clear all dots");
        snapshot.pid = -1;
        Check(Reader.Read(hwnd, snapshot).Result == "window", "PID mismatch was not rejected");
    }

    [STAThread]
    static int Main(string[] args) {
        SetProcessDPIAware();
        if (args.Length == 1 && args[0] == "--fixture") return Child();
        try {
            var start = new ProcessStartInfo(Application.ExecutablePath, "--fixture") {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            using (var child = Process.Start(start)) {
                try { Verify(child); }
                finally {
                    child.StandardInput.Close();
                    Check(child.WaitForExit(12000) && child.ExitCode == 0, "Fixture did not close cleanly");
                }
            }
            var area = new Rect(0, 0, 400, 100);
            var pos = Reader.Position(area, new Rect(0, 10, 400, 24), new Rect(40, 12, 80, 20), "online");
            Check(pos != null && pos.Y == 22 && pos.X > 120 && pos.X < 145, "Full-width label positioning failed");
            Check(Reader.Position(area, new Rect(0, 110, 100, 20), Rect.Empty, "online") == null, "Off-screen row accepted");
            using (var layer = new Layer()) {
                const int expected = 0x080800A0;
                Check((GetWindowLong(layer.Handle, -20) & expected) == expected, "Missing passive overlay flags");
                layer.Render(null);
                Check(!layer.Visible, "Empty overlay must stay hidden");
            }
            Console.WriteLine("PASS: synthetic cross-process SSH tree, aliases, positions, states, PID guard, passive layer and shutdown");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
