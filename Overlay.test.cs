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
                    a.Left, a.Top + a.Height/2, b.Left, b.Top + b.Height/2);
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

    static void VerifyDot(Dot dot, string state, int labelLeft, int y) {
        Check(dot.State == state, "Wrong host status");
        Check(Math.Abs(dot.Y - y) <= 1, "Dot is not centered on the expected row");
        Check(dot.X + dot.Radius < labelLeft && dot.X >= labelLeft - 4 * dot.Radius,
            "Dot is not before the visible host label");
    }

    static void Verify(Process child) {
        string line = child.StandardOutput.ReadLine();
        Check(line != null, "Synthetic window failed to start");
        var values = line.Split(' ');
        var hwnd = new IntPtr(long.Parse(values[0]));
        var snapshot = new Snapshot { pid = child.Id, focused = true, rows = new[] {
            new Entry { alias = "sample-red-lab", state = "offline", reasonCode="timeout" },
            new Entry { alias = "sample-green-lab", state = "online", ms=23 },
            new Entry { alias = "absent-host", state = "unknown" }
        }};
        var f = Reader.Read(hwnd, snapshot);
        Check(f.Result == "visible" && f.Dots.Count == 2, "Expected two exact aliases, got " + f.Result + " " + f.Dots.Count);
        f.Dots.Sort((a,b) => a.Y.CompareTo(b.Y));
        VerifyDot(f.Dots[0], "online", int.Parse(values[1]), int.Parse(values[2]));
        VerifyDot(f.Dots[1], "offline", int.Parse(values[3]), int.Parse(values[4]));
        using (var layer = new Layer())
        using (var popup = new Layer()) {
            Check(layer.Render(f), "Drawing layered window failed");
            Check(popup.RenderHint(f.Dots[0],false), "Drawing hover window failed");
            Application.DoEvents();
            Check(layer.Visible && GetForegroundWindow()!=layer.Handle, "Overlay must not become the foreground window");
            Check(popup.Visible && GetForegroundWindow()!=popup.Handle, "Popup stole keyboard focus");
            Check((GetWindowLong(popup.Handle,-20)&0x08080020)==0x08080020,"Popup is not click-through");
            Check((GetWindowLong(layer.Handle,-20)&0x08080020)==0x08080020, "Missing native layer styles");
            Rectangle bounds=Art.BoundsOf(f);
            using (var image=Layer.Surface(bounds.Size,g=>Art.Dots(g,f,bounds.Location))) {
                Color a=image.GetPixel(f.Dots[0].X-bounds.Left,f.Dots[0].Y-bounds.Top);
                Color b=image.GetPixel(f.Dots[1].X-bounds.Left,f.Dots[1].Y-bounds.Top-2);
                Check(a.G>a.R && b.R>b.G, "Dot colors");
                bool partial=false;
                for (int i=0;i<image.Width;i++) for (int j=0;j<image.Height;j++) {
                    int alpha=image.GetPixel(i,j).A;
                    if (alpha>0 && alpha<255) partial=true;
                }
                Check(partial && image.GetPixel(0,0).A==0,"Bad antialiasing or opaque background");
            }
            Check(popup.RenderHint(f.Dots[1],true),"Light popup update failed");
            popup.RenderHint(null,false);
            layer.Render(null);
            Check(!layer.Visible && !popup.Visible, "Stale overlay");
        }
        snapshot.rows = new[] { new Entry { alias = "sample-red-lab", state = "unknown" } };
        f = Reader.Read(hwnd, snapshot);
        Check(f.Dots.Count == 1 && f.Dots[0].State == "unknown", "Unknown state or removed host not handled");
        snapshot.rows = new Entry[0];
        Check(Reader.Read(hwnd, snapshot).Dots.Count == 0, "Empty snapshot must clear all dots");
        snapshot.pid = -1;
        Check(Reader.Read(hwnd, snapshot).Result == "window", "PID mismatch was not rejected");
    }

    static void Interactions() {
        var entry = new Entry {alias="lab-01",state="online",ms=23};
        var next = new Entry {alias="lab-02",state="offline",ms=91,reasonCode="refused"};
        var area = new Rect(0,0,400,120);
        var row = new Rect(0,30,400,22);
        var d = Reader.Position(area,row,new Rect(60,32,84,18),entry,8,0);
        var d2 = Reader.Position(area,new Rect(0,52,400,22),new Rect(60,54,195,18),next,8,0);
        Check(d.X==d2.X && d.X+d.Radius<60 && d.X>45,"Markers must align to the left of both aliases");
        Check(!d.Hit.Contains(28,41) && !d.Hit.Contains(366,41) && d.Hit.Contains(40,41),"Arrow or action leaked into hit box");
        Check(d.Hint.Contains("23 ms") && !d2.Hint.Contains("91") && d2.Hint.Contains("拒绝"),"Wrong status text");
        Check(Reader.Position(area,row,Rect.Empty,entry,8,0).X==d.X,"Missing-text fallback");
        Check(Reader.Position(area,row,Rect.Empty,entry,20,60).X==d.X,"Measured peer column ignored");
        Check(Reader.Position(area,row,Rect.Empty,entry,20,0).X==d.X+12,"Tree indentation ignored");
        Check(Reader.Position(area,new Rect(0,130,100,20),Rect.Empty,entry,8,0)==null,"Off-screen row accepted");
        var frame = new Frame {Window=new IntPtr(1),Input=new Snapshot()};
        frame.Dots.Add(d); frame.Dots.Add(d2);
        var hover = new Hover();
        var icon = new Point(d.X,d.Y);
        var name = new Point(91,41);
        Check(hover.At(frame,icon,0)==null && hover.At(frame,icon,170)==null,"Tooltip opened before dwell");
        var newer = new Entry {alias=entry.alias,state="online",ms=37};
        frame.Dots[0]=Reader.Position(area,row,new Rect(60,32,84,18),newer,8,0);
        Check(hover.At(frame,icon,245).Hint.Contains("37 ms"),"Poll reset hover or retained stale latency");
        Check(hover.At(frame,name,270)!=null && hover.At(frame,new Point(390,41),300)==null,"Name/action hit test failed");
        Check(hover.At(frame,name,320)==null && hover.At(frame,name,590)!=null,"Hover over alias failed");
        Check(hover.At(frame,new Point(91,63),620)==null,"Stale tooltip after switching rows");
        Check(hover.At(frame,new Point(91,63),910)==d2 && hover.At(null,name,950)==null,"Lost focus failed");
        var both=new Rectangle(-420,-75,420,180);
        var top=Reader.Position(new Rect(-420,-75,420,180),new Rect(-420,-75,420,44),
            new Rect(-300,-71,150,32),entry,8,0);
        Check(top.X+top.Radius<-300 && top.Radius>=7,"200% DPI positioning failed");
        var box=Hover.Box(top,Art.HintSize(top),both);
        Check(both.Contains(box) && box.Top>=top.Hit.Bottom,"Tooltip leaves screen or covers target");
        var size=Art.HintSize(d);
        var beside=Hover.Box(d,size,new Rectangle(0,0,400,300));
        Check(beside.Left>d.Hit.Right && beside.Right<=350 && beside.Contains(beside.Left,41),
            "Roomy sidebar must show the hint between the name and native buttons");
        var longName=Reader.Position(area,row,new Rect(60,32,267,18),entry,8,0);
        var above=Hover.Box(longName,size,new Rectangle(0,0,400,300));
        Check(above.Bottom<=longName.Hit.Top || above.Top>=longName.Hit.Bottom,
            "Narrow sidebar popup overlaps active row");
        var cn=Reader.Position(area,row,Rect.Empty,new Entry{alias="计算节点一号",state="online"},8,0);
        Check(cn.Hit.Contains(136,41) && Hover.Box(cn,size,new Rectangle(0,0,400,300)).Left>138,
            "Estimated wide text cut short");
        var payload=new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Snapshot>(
            @"{""light"":true,""indent"":10,""rows"":[{""alias"":""节点"",""state"":""online"",""ms"":0},{""state"":""unknown"",""ms"":null,""reasonCode"":""proxy""}]}");
        Check(payload.light && payload.indent==10 && new Dot{ Data=payload.rows[0] }.Hint.Contains("< 1 ms"),"Zero latency lost");
        Check(new Dot{ Data=payload.rows[1] }.Hint.Contains("跳板机"),"Skip reason missing");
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
            Interactions();
            using (var layer = new Layer()) {
                const int expected = 0x080800A0;
                Check((GetWindowLong(layer.Handle, -20) & expected) == expected, "Missing passive overlay flags");
                layer.Render(null);
                Check(!layer.Visible, "Empty overlay must stay hidden");
            }
            Console.WriteLine("PASS: cross-process synthetic tree, leading markers, hover latency, status changes, DPI, alpha, passive windows and shutdown");
            return 0;
        } catch (Exception ex) {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
