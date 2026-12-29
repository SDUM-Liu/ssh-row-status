// Local, click-through Windows overlay. The extension supplies aliases and TCP results.
// UI Automation is confined to trees in the active VS Code process. No input hooks.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;
using Rect = System.Windows.Rect;

public class Entry {
    public string alias { get; set; }
    public string state { get; set; }
    public int? ms { get; set; }
    public string reasonCode { get; set; }
}
public class Snapshot {
    public int pid { get; set; }
    public bool focused { get; set; }
    public bool light { get; set; }
    public int indent { get; set; }
    public Entry[] rows { get; set; }
}
internal sealed class Dot {
    internal int X, Y, Radius;
    internal double Scale;
    internal Entry Data;
    internal Rect Hit;
    internal double NameEnd, ActionsStart;
    internal string State { get { return Data.state; } }
    internal bool SamePlace(Dot other) {
        return other != null && X == other.X && Y == other.Y && Radius == other.Radius
            && Data.alias == other.Data.alias;
    }
    internal string Hint {
        get {
            if (State == "online") {
                if (!Data.ms.HasValue || Data.ms.Value < 0) return "TCP 端口可达";
                return "TCP 延迟   " + (Data.ms.Value == 0 ? "< 1" : Data.ms.Value.ToString()) + " ms";
            }
            if (State == "pending") return "正在检测 TCP 端口";
            switch (Data.reasonCode) {
                case "timeout": return "TCP 连接超时";
                case "dns": return "域名解析失败";
                case "refused": return "连接被拒绝";
                case "excluded": return "已排除，未检测";
                case "proxy": return "经跳板机或代理，未检测";
                case "network": return "网络不可达";
                default: return State == "offline" ? "TCP 端口不可达" : "未检测";
            }
        }
    }
}
internal sealed class Frame {
    internal IntPtr Window;
    internal Snapshot Input;
    internal long Time = Program.Elapsed;
    internal readonly List<Dot> Dots = new List<Dot>();
    internal string Result;
    internal bool SameDrawing(Frame other) {
        if (other == null || Input.light != other.Input.light || Dots.Count != other.Dots.Count) return false;
        for (int i=0; i<Dots.Count; ++i)
            if (!Dots[i].SamePlace(other.Dots[i]) || Dots[i].State != other.Dots[i].State) return false;
        return true;
    }
}

internal static class Reader {
    static readonly Condition Tree = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tree);
    static readonly Condition VisibleParts = new OrCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
    internal static Entry Match(string text, Dictionary<string, Entry> entries) {
        string name = (text ?? "").Trim();
        Entry entry;
        if (entries.TryGetValue(name, out entry)) return entry;
        int i = name.IndexOfAny(new char[] { ',', '，', ' ', '\t', '\n', '（', '(' });
        return i > 0 && entries.TryGetValue(name.Substring(0,i), out entry) ? entry : null;
    }

    // Estimate conservatively when only the full-width accessible row exists.
    static double LabelWidth(string alias) {
        double width=0;
        foreach (char c in alias) {
            width+=c>=0x2e80 ? 14 : "WMwm@%".IndexOf(c)>=0 ? 12.5 : 8.2;
        }
        return Math.Max(28,width);
    }

    internal static Dot Position(Rect area, Rect row, Rect label, Entry entry, int indent, double column) {
        if (area.IsEmpty || row.IsEmpty || row.Height < 8 || row.Height > 150 || !area.IntersectsWith(row)) return null;
        double mid = row.Top + row.Height / 2;
        double s = Math.Max(0.65, Math.Min(4.5, row.Height / 22));
        int radius = Math.Max(3, (int)Math.Round(3.8*s));
        bool exact = !label.IsEmpty && label.Width > 0
            && Math.Abs(label.Top + label.Height/2 - mid) < row.Height * 0.48
            && label.Left > area.Left + 11*s && label.Left < area.Right;
        bool narrow = row.Left >= area.Left + 12*s && row.Width < area.Width * 0.80;
        // A full-width Electron row can expose no Text node. Prefer the measured
        // column of its peers, then the two-level tree's indent, twistie and icon.
        double offset = 8 + (indent >= 4 && indent <= 40 ? indent : 8) + 22 + 22;
        double start = exact ? label.Left : narrow ? row.Left :
            column > area.Left ? column : area.Left + offset*s;
        int x = (int)Math.Round(start - Math.Max(6.8*s, radius+2.4));
        int y = (int)Math.Round(mid + (narrow && !exact ? 0 : 4*s));
        if (x-radius-1 < area.Left || x+radius+1 > area.Right || y-radius-1 < area.Top ||
            y+radius+1 > area.Bottom || y+radius > row.Bottom+1) return null;
        double left = Math.Max(area.Left, start - 22*s);
        double nameEnd = exact ? label.Right : narrow ? row.Right : start + LabelWidth(entry.alias)*s;
        double end = Math.Min(area.Right - 44*s, nameEnd + 3*s);
        end = Math.Min(area.Right, Math.Max(x + radius + 2, end));
        var hit = new Rect(left, Math.Max(row.Top,area.Top), Math.Max(0,end-left),
            Math.Min(row.Bottom,area.Bottom) - Math.Max(row.Top,area.Top));
        return new Dot { X=x, Y=y, Radius=radius, Scale=s, Data=entry, Hit=hit,
            NameEnd=nameEnd, ActionsStart=area.Right-50*s };
    }
    sealed class Part {
        internal Entry Entry;
        internal Rect Bounds;
        internal Rect Label = Rect.Empty;
    }
    internal static Frame Read(IntPtr hwnd, Snapshot data) {
        var f = new Frame {Window=hwnd, Input=data, Result="noTree"};
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (Entry e in data.rows) if (!String.IsNullOrEmpty(e.alias)) entries[e.alias]=e;
        var root = AutomationElement.FromHandle(hwnd);
        if (root == null || root.Current.ProcessId != data.pid) { f.Result="window"; return f; }
        var trees = root.FindAll(TreeScope.Descendants, Tree);
        foreach (AutomationElement tree in trees) {
            string title = tree.Current.Name ?? "";
            if (title.IndexOf("SSH",StringComparison.OrdinalIgnoreCase)<0 &&
                title.IndexOf("Remotes",StringComparison.OrdinalIgnoreCase)<0 &&
                !title.Contains("远程") && !title.Contains("遠端") &&
                tree.Current.AutomationId != "remoteTargets") continue;
            Rect area=tree.Current.BoundingRectangle;
            if (area.IsEmpty || tree.Current.IsOffscreen) continue;
            f.Result="noMatch";
            // A single cached read for all rows and their labels. Pair them by
            // screen Y, so neither expanded child nodes nor command labels leak in.
            var cache=new CacheRequest();
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            AutomationElementCollection nodes;
            using (cache.Activate()) nodes=tree.FindAll(TreeScope.Descendants,VisibleParts);
            var rows=new List<Part>();
            var labels=new List<Part>();
            foreach (AutomationElement node in nodes) {
                var info=node.Cached;
                Rect box=info.BoundingRectangle;
                if (info.IsOffscreen || box.IsEmpty || box.Width<=0 || !area.IntersectsWith(box)) continue;
                if (info.ControlType == ControlType.TreeItem) {
                    rows.Add(new Part { Entry=Match(info.Name,entries), Bounds=box });
                } else {
                    Entry entry;
                    if (entries.TryGetValue((info.Name??"").Trim(),out entry))
                        labels.Add(new Part {Entry=entry, Bounds=box});
                }
            }
            var positions=new List<double>();
            foreach (Part row in rows) {
                Rect b=row.Bounds;
                foreach (Part word in labels) {
                    Rect t=word.Bounds;
                    if ((row.Entry!=null && row.Entry!=word.Entry) || t.Left<area.Left+11 ||
                        Math.Abs(t.Top+t.Height/2-b.Top-b.Height/2)>b.Height*0.46) continue;
                    row.Entry=word.Entry;
                    row.Label=t;
                    positions.Add(t.Left);
                    break;
                }
            }
            positions.Sort();
            double column=positions.Count>0 ? positions[positions.Count/2] : Double.NegativeInfinity;
            foreach (Part row in rows) {
                if (row.Entry==null) continue;
                var dot=Position(area,row.Bounds,row.Label,row.Entry,data.indent,column);
                if (dot!=null) f.Dots.Add(dot);
            }
            if (f.Dots.Count>0) { f.Result="visible"; break; }
        }
        f.Time=Program.Elapsed;
        return f;
    }
}

internal sealed class Hover {
    const int DelayMs = 220;
    Dot candidate;
    long since;
    IntPtr window;
    internal Dot At(Frame frame, Point pointer, long now) {
        Dot match=null;
        if (frame!=null) foreach(Dot d in frame.Dots) {
            if (d.Hit.Contains(pointer.X,pointer.Y)) { match=d; break; }
        }
        if (match==null) {candidate=null;return null;}
        if (frame.Window!=window || !match.SamePlace(candidate)) {
            since=now;
            window=frame.Window;
        }
        candidate=match;
        return now-since>=DelayMs ? match : null;
    }

    internal static Rectangle Box(Dot d, Size size, Rectangle screen) {
        int gap=(int)Math.Ceiling(5*d.Scale);
        // Use the empty space after the name when possible. Leave room for
        // the native row buttons and never cover the host being inspected.
        int after=(int)Math.Ceiling(d.NameEnd)+2*gap;
        int center=(int)Math.Round(d.Hit.Top+(d.Hit.Height-size.Height)/2);
        var beside=new Rectangle(after,center,size.Width,size.Height);
        if (beside.Right<=d.ActionsStart && screen.Contains(beside)) return beside;
        int x=(int)Math.Max(d.Hit.Left,Math.Min(after,d.ActionsStart+8*gap-size.Width));
        int y=(int)Math.Floor(d.Hit.Top)-gap-size.Height;
        if (y<screen.Top+gap) y=(int)Math.Ceiling(d.Hit.Bottom)+gap;
        x=Math.Max(screen.Left+gap,Math.Min(x,screen.Right-gap-size.Width));
        y=Math.Max(screen.Top+gap,Math.Min(y,screen.Bottom-gap-size.Height));
        return new Rectangle(x,y,size.Width,size.Height);
    }
}

// Per-pixel premultiplied alpha keeps the edges smooth on any sidebar colour.
internal static class Art {
    internal static Color Accent(string state, bool light) {
        if (state=="online") return light ? Color.FromArgb(4,148,99) : Color.FromArgb(54,211,148);
        if (state=="offline") return light ? Color.FromArgb(211,57,62) : Color.FromArgb(255,108,114);
        return light ? Color.FromArgb(106,114,128) : Color.FromArgb(163,173,188);
    }
    internal static void Badge(Graphics g, float x, float y, float r, string state, bool light) {
        g.SmoothingMode=SmoothingMode.AntiAlias;
        float edge=Math.Max(1,r*0.34f);
        float outside=r+edge;
        Color shell=light ? Color.FromArgb(251,252,253) : Color.FromArgb(29,31,35);
        Color fill=Accent(state,light);
        using (var outer=new SolidBrush(shell))
        using (var inner=new SolidBrush(fill)) {
            g.FillEllipse(outer,x-outside,y-outside,2*outside,2*outside);
            g.FillEllipse(inner,x-r,y-r,2*r,2*r);
            if (state=="offline") {
                using (var dash=new Pen(light ? Color.White : shell,Math.Max(1.2f,r*0.37f))) {
                    dash.StartCap=dash.EndCap=LineCap.Round;
                    g.DrawLine(dash,x-r*0.45f,y,x+r*0.45f,y);
                }
            } else if (state!="online") {
                float hole=r*0.53f;
                g.FillEllipse(outer,x-hole,y-hole,2*hole,2*hole);
            }
        }
    }
    internal static Rectangle BoundsOf(Frame f) {
        var bounds=Rectangle.Empty;
        foreach (Dot d in f.Dots) {
            int b=(int)Math.Ceiling(d.Radius*1.38)+2;
            var part=new Rectangle(d.X-b,d.Y-b,2*b+1,2*b+1);
            bounds=bounds.IsEmpty ? part : Rectangle.Union(bounds,part);
        }
        return bounds;
    }
    internal static void Dots(Graphics g, Frame f, Point origin) {
        foreach (Dot d in f.Dots) Badge(g,d.X-origin.X,d.Y-origin.Y,d.Radius,d.State,f.Input.light);
    }
    static GraphicsPath Round(float x,float y,float w,float h,float r) {
        var path=new GraphicsPath();
        float side=2*r;
        path.AddArc(x,y,side,side,180,90);
        path.AddArc(x+w-side,y,side,side,270,90);
        path.AddArc(x+w-side,y+h-side,side,side,0,90);
        path.AddArc(x,y+h-side,side,side,90,90);
        path.CloseFigure();
        return path;
    }
    internal static float Factor(Dot d) { return (float)Math.Max(0.88,Math.Min(3.5,d.Scale)); }
    static Font HintFont(float s) {
        return new Font("Microsoft YaHei UI",12f*s,FontStyle.Regular,GraphicsUnit.Pixel);
    }
    internal static Size HintSize(Dot d) {
        float s=Factor(d);
        using (var font=HintFont(s))
        using (var bitmap=new Bitmap(1,1))
        using (var g=Graphics.FromImage(bitmap)) {
            float width=g.MeasureString(d.Hint,font,1000,StringFormat.GenericTypographic).Width;
            return new Size((int)Math.Ceiling(width+26*s),(int)Math.Ceiling(26*s));
        }
    }
    internal static void Hint(Graphics g, Dot d, Size size, bool light) {
        float s=Factor(d);
        float mid=size.Height/2f-s;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        using (var shadowPath=Round(s,3*s,size.Width-2*s,size.Height-4*s,5*s))
        using (var shadow=new SolidBrush(Color.FromArgb(40,0,0,0)))
        using (var face=Round(2*s,2*s,size.Width-4*s,size.Height-6*s,4*s))
        using (var bg=new SolidBrush(light?Color.FromArgb(255,255,255):Color.FromArgb(39,42,48)))
        using (var outline=new Pen(light?Color.FromArgb(206,210,216):Color.FromArgb(76,81,91),Math.Max(1,s)))
        using (var fg=new SolidBrush(light?Color.FromArgb(32,36,42):Color.FromArgb(240,242,245)))
        using (var font=HintFont(s))
        using (var format=new StringFormat(StringFormat.GenericTypographic)) {
            g.FillPath(shadow,shadowPath);
            g.FillPath(bg,face);
            g.DrawPath(outline,face);
            format.LineAlignment=StringAlignment.Center;
            format.FormatFlags|=StringFormatFlags.NoWrap;
            g.DrawString(d.Hint,font,fg,new PointF(13*s,mid),format);
        }
    }
}

internal sealed class Layer : Form {
    internal const int Flags=0x08000000 | 0x00080000 | 0x00000080 | 0x00000020;
    // No activation, per-pixel alpha, no taskbar entry, pointer events pass through.
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams {
        get { var cp=base.CreateParams; cp.ExStyle|=Flags; return cp; }
    }
    [StructLayout(LayoutKind.Sequential,Pack=1)]
    struct Blend { internal byte Op, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo {
        internal int Size,Width,Height;
        internal short Planes,BitCount;
        internal int Compression,SizeImage,X,Y,Used,Important;
    }
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr screen);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc,ref BitmapInfo info,uint mode,out IntPtr bits,IntPtr section,uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr value);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll",SetLastError=true)] static extern bool UpdateLayeredWindow(
        IntPtr hwnd,IntPtr dest,ref Point dst,ref Size size,IntPtr from,ref Point source,uint color,ref Blend blend,uint flags);
    Frame current;
    Dot tip;
    bool tipLight;
    internal Layer() {
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.None;
        ShowInTaskbar=false;
        TopMost=true;
    }
    internal static Bitmap Surface(Size size, Action<Graphics> draw) {
        var bitmap=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb);
        try {
            using (var graphics=Graphics.FromImage(bitmap)) {
                graphics.Clear(Color.Transparent);
                draw(graphics);
            }
            return bitmap;
        } catch { bitmap.Dispose(); throw; }
    }
    bool Put(Rectangle rect, Action<Graphics> draw) {
        if (rect.Width<1 || rect.Height<1 || (long)rect.Width*rect.Height>12000000) return false;
        var info=new BitmapInfo { Size=40, Width=rect.Width,Height=-rect.Height,Planes=1,BitCount=32 };
        IntPtr dc=CreateCompatibleDC(IntPtr.Zero);
        if (dc==IntPtr.Zero) return false;
        IntPtr mem=IntPtr.Zero, old=IntPtr.Zero, bits;
        try {
            mem=CreateDIBSection(dc,ref info,0,out bits,IntPtr.Zero,0);
            if (mem==IntPtr.Zero || bits==IntPtr.Zero) return false;
            old=SelectObject(dc,mem);
            if (old==IntPtr.Zero) return false;
            using (var bitmap=new Bitmap(rect.Width,rect.Height,rect.Width*4,PixelFormat.Format32bppPArgb,bits))
            using (var g=Graphics.FromImage(bitmap)) {
                g.Clear(Color.Transparent);
                draw(g);
            }
            if (!Visible) Bounds=rect;
            Point dest=rect.Location, src=Point.Empty;
            Size size=rect.Size;
            var blend=new Blend {Alpha=255,Format=1};
            if (!UpdateLayeredWindow(Handle,IntPtr.Zero,ref dest,ref size,dc,ref src,0,ref blend,2)) return false;
            if (!Visible) Show();
            return true;
        } finally {
            if (old!=IntPtr.Zero) SelectObject(dc,old);
            if (mem!=IntPtr.Zero) DeleteObject(mem);
            DeleteDC(dc);
        }
    }
    internal void ClearLayer() {
        if (Visible) Hide();
        current=null;
        tip=null;
    }
    internal bool Render(Frame frame) {
        if (frame==null || frame.Dots.Count==0) {ClearLayer();return true;}
        if (frame.SameDrawing(current)) return true;
        var bounds=Art.BoundsOf(frame);
        if (!Put(bounds,g=>Art.Dots(g,frame,bounds.Location))) {ClearLayer();return false;}
        current=frame;
        return true;
    }
    internal bool RenderHint(Dot d, bool light) {
        if (d==null) {ClearLayer();return true;}
        if (d.SamePlace(tip) && tip.State==d.State && d.Hint==tip.Hint && tipLight==light &&
            d.NameEnd==tip.NameEnd && d.ActionsStart==tip.ActionsStart && d.Hit==tip.Hit) return true;
        var screen=Screen.FromPoint(new Point(d.X,d.Y)).WorkingArea;
        var rect=Hover.Box(d,Art.HintSize(d),screen);
        if (!Put(rect,g=>Art.Hint(g,d,rect.Size,light))) {ClearLayer();return false;}
        tip=d;
        tipLight=light;
        return true;
    }
}

internal static class Program {
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool GetPhysicalCursorPos(out Point position);
    static volatile Snapshot data;
    static volatile Frame last;
    static volatile bool exit;
    static readonly AutoResetEvent Signal=new AutoResetEvent(false);
    static readonly Stopwatch clock=Stopwatch.StartNew();
    internal static long Elapsed { get { return clock.ElapsedMilliseconds; } }

    static IntPtr Target(Snapshot s) {
        if (s==null || !s.focused || s.pid<=0) return IntPtr.Zero;
        IntPtr h=GetForegroundWindow();
        uint id;
        GetWindowThreadProcessId(h,out id);
        return id==s.pid ? h : IntPtr.Zero;
    }
    static void Listen() {
        try {
            var decoder=new JavaScriptSerializer();
            string line;
            while ((line=Console.ReadLine())!=null) {
                data=decoder.Deserialize<Snapshot>(line);
                Signal.Set();
            }
        } catch { }
        finally { exit=true; Signal.Set(); }
    }
    static void Poll() {
        string previous="";
        while (!exit) {
            Snapshot active=data;
            IntPtr hwnd=Target(active);
            Frame f=null;
            if (hwnd!=IntPtr.Zero && active.rows!=null && active.rows.Length!=0) {
                try { f=Reader.Read(hwnd,active); }
                catch { f=new Frame {Result="uiaError",Window=hwnd,Input=active}; }
            }
            if (active!=data) continue;
            last=f;
            string msg=f==null ? "inactive 0" : f.Result+" "+f.Dots.Count;
            if (previous!=msg) {
                try {Console.WriteLine(msg);Console.Out.Flush();} catch {exit=true;}
                previous=msg;
            }
            Signal.WaitOne(f==null || f.Result=="noTree" ? 950 : 245);
        }
    }
    [STAThread]
    static void Main() {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
        catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
        Console.InputEncoding=new System.Text.UTF8Encoding(false);
        new Thread(Listen) {IsBackground=true}.Start();
        new Thread(Poll) {IsBackground=true}.Start();
        using (var layer=new Layer())
        using (var hint=new Layer())
        using (var timer=new System.Windows.Forms.Timer {Interval=40}) {
            var hover=new Hover();
            timer.Tick+=delegate {
                if (exit) {timer.Stop();hint.Hide();layer.Hide();Application.ExitThread();return;}
                var frame=last;
                var active=data;
                long now=Elapsed;
                if (frame==null || active==null || active.rows==null || active.rows.Length==0 ||
                    Target(active)!=frame.Window || now-frame.Time>1400 ||
                    (active!=frame.Input && now-frame.Time>550)) frame=null;
                if (!layer.Render(frame)) {exit=true;return;}
                Point pointer=Point.Empty;
                bool canHover=frame!=null && frame.Dots.Count>0 && GetPhysicalCursorPos(out pointer);
                Dot dot=hover.At(canHover?frame:null,pointer,now);
                if (!hint.RenderHint(dot,frame!=null && frame.Input.light)) exit=true;
                timer.Interval=frame==null || frame.Dots.Count==0 ? 115 : 40;
            };
            timer.Start();
            Application.Run();
        }
    }
}
