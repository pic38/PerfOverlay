// PerfOverlay - overlay de performances discret, toujours au premier plan, "click-through".
// Compilation : build.bat (utilise le compilateur C# fourni avec Windows / .NET Framework 4).
//
// Sources de donnees :
//   CPU % / frequence, GPU % / VRAM : compteurs de performance Windows (PDH, noms anglais -> OK sur Windows FR)
//   RAM                             : GlobalMemoryStatusEx
//   Temperature GPU AMD             : pilote AMD (ADL), voir AmdGpu.cs
//   Temperatures (optionnel)        : LibreHardwareMonitor (si lance, WMI active)
//   FPS / graphique                 : evenements DirectX de Windows, voir FpsSource.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("PerfOverlay")]
[assembly: System.Reflection.AssemblyProduct("PerfOverlay")]
[assembly: System.Reflection.AssemblyDescription("Overlay de performances discret pour Windows")]
[assembly: System.Reflection.AssemblyVersion(Program.Version)]
[assembly: System.Reflection.AssemblyFileVersion(Program.Version)]

static class Program
{
    public const string Version = "1.0.0";

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] static extern int NetLocalGroupAddMembers(string server, string group, int level, ref IntPtr members, int count);

    // --grant-fps <SID> (lance en administrateur par le menu) : ajoute le compte au groupe
    // "Performance Log Users" (S-1-5-32-559), dont le nom depend de la langue de Windows
    static int GrantFps(string sid)
    {
        try
        {
            var group = new System.Security.Principal.SecurityIdentifier("S-1-5-32-559");
            string name = ((System.Security.Principal.NTAccount)group.Translate(typeof(System.Security.Principal.NTAccount))).Value;
            name = name.Substring(name.IndexOf('\\') + 1);
            var user = new System.Security.Principal.SecurityIdentifier(sid);
            var bytes = new byte[user.BinaryLength];
            user.GetBinaryForm(bytes, 0);
            IntPtr p = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, p, bytes.Length);
                int r = NetLocalGroupAddMembers(null, name, 0, ref p, 1); // LOCALGROUP_MEMBERS_INFO_0 = un PSID
                return r == 1378 ? 0 : r; // 1378 : deja membre
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        catch { return -1; }
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--grant-fps") return GrantFps(args[1]);
        if (args.Length >= 2 && args[0] == "--snapshot")
        {
            // Mode diagnostic : --snapshot <image.png> [pid suivi au lieu de la fenetre active] [duree ms, 3000 par defaut]
            // Laisse tourner les capteurs, enregistre une image du rendu puis quitte
            OverlayForm.SnapshotPath = args[1];
            if (args.Length >= 3) OverlayForm.DiagPid = int.Parse(args[2]);
            int ms = args.Length >= 4 ? int.Parse(args[3]) : 3000;
            OverlayForm.SnapshotTick = ms / 250;
            SetProcessDPIAware();
            var f = new OverlayForm();
            var t = new System.Windows.Forms.Timer { Interval = ms + 500 };
            t.Tick += delegate { f.Close(); };
            t.Start();
            Application.Run(f);
            return 0;
        }
        bool created;
        using (var m = new Mutex(true, "PerfOverlay_SingleInstance", out created))
        {
            if (!created) return 0;
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.Run(new OverlayForm());
        }
        return 0;
    }
}

// ---------------------------------------------------------------------------------------------
// PDH (Performance Data Helper) : compteurs Windows avec noms anglais, independants de la langue
// ---------------------------------------------------------------------------------------------
static class Pdh
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhOpenQuery(string src, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] public static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint fmt, ref uint bufSize, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")] public static extern uint PdhCloseQuery(IntPtr query);

    public const uint FMT_DOUBLE = 0x200, FMT_LARGE = 0x400, FMT_NOCAP100 = 0x8000;
    const uint MORE_DATA = 0x800007D2;

    // Retourne (nom d'instance -> valeur). Structure PDH_FMT_COUNTERVALUE_ITEM : ptr nom @0, statut @8, valeur @16, taille 24.
    public static Dictionary<string, double> ReadArray(IntPtr counter, uint fmt)
    {
        var res = new Dictionary<string, double>();
        if (counter == IntPtr.Zero) return res;
        uint size = 0, count;
        uint st = PdhGetFormattedCounterArray(counter, fmt, ref size, out count, IntPtr.Zero);
        if (st != MORE_DATA || size == 0) return res;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            st = PdhGetFormattedCounterArray(counter, fmt, ref size, out count, buf);
            if (st != 0) return res;
            for (int i = 0; i < count; i++)
            {
                IntPtr item = new IntPtr(buf.ToInt64() + i * 24);
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                int status = Marshal.ReadInt32(item, 8);
                if (status != 0 && status != 1) continue; // PDH_CSTATUS_VALID_DATA / NEW_DATA
                double v = (fmt & FMT_LARGE) != 0
                    ? (double)Marshal.ReadInt64(item, 16)
                    : BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                if (name != null) res[name] = v;
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
        return res;
    }
}

// ---------------------------------------------------------------------------------------------
// Capteurs (thread d'arriere-plan, 1 mesure / seconde)
// ---------------------------------------------------------------------------------------------
class Sensors
{
    [StructLayout(LayoutKind.Sequential)]
    class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX m);

    public volatile float Cpu = -1, CpuGhz = -1, Gpu = -1, VramUsed = -1, VramTotal = -1, RamUsed = -1, RamTotal = -1;
    public volatile float CpuTemp = float.NaN, GpuTemp = float.NaN;

    IntPtr query, cCpuUtil, cCpuPerf, cGpuEng, cGpuMem;
    float baseMhz;
    int tempTick;
    AmdGpu amd; // null sans carte / pilote AMD
    string wmiNs; // namespace LibreHardwareMonitor detecte

    public void Start()
    {
        var t = new Thread(Loop) { IsBackground = true, Name = "Sensors", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    void Init()
    {
        Pdh.PdhOpenQuery(null, IntPtr.Zero, out query);
        Pdh.PdhAddEnglishCounter(query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out cCpuUtil);
        Pdh.PdhAddEnglishCounter(query, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out cCpuPerf);
        Pdh.PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out cGpuEng);
        Pdh.PdhAddEnglishCounter(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out cGpuMem);

        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                if (k != null) baseMhz = Convert.ToSingle(k.GetValue("~MHz", 0));
        }
        catch { }

        VramTotal = ReadVramTotalGB();
        amd = AmdGpu.TryCreate();
    }

    static float ReadVramTotalGB()
    {
        double best = -1;
        try
        {
            using (var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (cls == null) return -1;
                foreach (var sub in cls.GetSubKeyNames())
                {
                    try
                    {
                        using (var k = cls.OpenSubKey(sub))
                        {
                            if (k == null) continue;
                            object v = k.GetValue("HardwareInformation.qwMemorySize") ?? k.GetValue("HardwareInformation.MemorySize");
                            double bytes = -1;
                            if (v is long) bytes = (long)v;
                            else if (v is int) bytes = (uint)(int)v;
                            else if (v is byte[])
                            {
                                var b = (byte[])v;
                                bytes = b.Length >= 8 ? (double)BitConverter.ToInt64(b, 0) : b.Length >= 4 ? (double)BitConverter.ToUInt32(b, 0) : -1.0;
                            }
                            if (bytes > best) best = bytes;
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        return best > 0 ? (float)(best / 1073741824.0) : -1;
    }

    void Loop()
    {
        try { Init(); } catch { }
        while (true)
        {
            try { Sample(); } catch { }
            Thread.Sleep(1000);
        }
    }

    void Sample()
    {
        Pdh.PdhCollectQueryData(query);

        var cu = Pdh.ReadArray(cCpuUtil, Pdh.FMT_DOUBLE | Pdh.FMT_NOCAP100);
        foreach (var v in cu.Values) Cpu = (float)Math.Min(100, Math.Max(0, v));
        var cp = Pdh.ReadArray(cCpuPerf, Pdh.FMT_DOUBLE | Pdh.FMT_NOCAP100);
        foreach (var v in cp.Values) if (baseMhz > 0) CpuGhz = (float)(baseMhz * v / 100.0 / 1000.0);

        // GPU : somme des processus par moteur, puis maximum des moteurs (comme le Gestionnaire des taches)
        var eng = Pdh.ReadArray(cGpuEng, Pdh.FMT_DOUBLE);
        if (eng.Count > 0)
        {
            var perEngine = new Dictionary<string, double>();
            foreach (var kv in eng)
            {
                int i = kv.Key.IndexOf("luid_", StringComparison.Ordinal);
                int j = kv.Key.IndexOf("_engtype", StringComparison.Ordinal);
                if (i < 0) continue;
                string key = j > i ? kv.Key.Substring(i, j - i) : kv.Key.Substring(i);
                double cur; perEngine.TryGetValue(key, out cur);
                perEngine[key] = cur + kv.Value;
            }
            double max = 0;
            foreach (var v in perEngine.Values) if (v > max) max = v;
            Gpu = (float)Math.Min(100, max);
        }

        var mem = Pdh.ReadArray(cGpuMem, Pdh.FMT_LARGE);
        if (mem.Count > 0)
        {
            double max = 0;
            foreach (var v in mem.Values) if (v > max) max = v;
            VramUsed = (float)(max / 1073741824.0);
        }

        var ms = new MEMORYSTATUSEX();
        if (GlobalMemoryStatusEx(ms))
        {
            RamTotal = (float)(ms.ullTotalPhys / 1073741824.0);
            RamUsed = (float)((ms.ullTotalPhys - ms.ullAvailPhys) / 1073741824.0);
        }

        // Temperatures via LibreHardwareMonitor (toutes les 2 s ; nouvelle detection toutes les 15 s si absent)
        tempTick++;
        if ((wmiNs != null && tempTick % 2 == 0) || (wmiNs == null && tempTick % 15 == 1)) ReadTemps();

        // GPU AMD : directement via le pilote, chaque seconde (prioritaire sur LibreHardwareMonitor)
        if (amd != null)
        {
            float t = amd.Temperature();
            if (!float.IsNaN(t)) GpuTemp = t;
        }
    }

    void ReadTemps()
    {
        string[] candidates = wmiNs != null ? new[] { wmiNs } : new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" };
        foreach (var ns in candidates)
        {
            try
            {
                float cpu = float.NaN, gpu = float.NaN; int cpuPrio = -1, gpuPrio = -1;
                using (var s = new ManagementObjectSearcher(ns, "SELECT Name, Identifier, Value FROM Sensor WHERE SensorType='Temperature'"))
                using (var col = s.Get())
                {
                    foreach (ManagementObject o in col)
                    {
                        string name = Convert.ToString(o["Name"]) ?? "";
                        string id = (Convert.ToString(o["Identifier"]) ?? "").ToLowerInvariant();
                        float val = Convert.ToSingle(o["Value"]);
                        if (id.Contains("cpu"))
                        {
                            int p = name.Contains("Tctl") || name.Contains("Package") ? 3 : name.Contains("Tdie") ? 2 : name.Contains("Core") ? 1 : 0;
                            if (p > cpuPrio) { cpuPrio = p; cpu = val; }
                        }
                        else if (id.Contains("gpu"))
                        {
                            int p = name == "GPU Core" ? 3 : name.Contains("Core") ? 2 : name.Contains("Hot Spot") ? 0 : 1;
                            if (p > gpuPrio) { gpuPrio = p; gpu = val; }
                        }
                    }
                }
                wmiNs = ns; CpuTemp = cpu; GpuTemp = gpu;
                return;
            }
            catch { }
        }
        wmiNs = null; CpuTemp = float.NaN; GpuTemp = float.NaN;
    }
}

// ---------------------------------------------------------------------------------------------
// Fenetre overlay : couche transparente par pixel, toujours au premier plan, ignore la souris
// ---------------------------------------------------------------------------------------------
class OverlayForm : Form
{
    #region Win32
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    #endregion

    const string RegPath = @"Software\PerfOverlay";
    const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    readonly Sensors sensors = new Sensors();
    readonly FpsSource fps = new FpsSource(SnapshotPath != null ? "PerfOverlaySnapshot" : "PerfOverlay");
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly NotifyIcon tray = new NotifyIcon();
    // Graphique : une barre par seconde sur les 30 dernieres secondes (NaN = aucune image)
    const int HistLen = 30;
    readonly List<float> fpsHist = new List<float>();
    readonly List<bool> dropHist = new List<bool>();
    readonly Stopwatch sampleClock = new Stopwatch();
    float shownFps = float.NaN, graphTop = 60;
    string histProgram;
    bool graphBars; // false = courbe (par defaut), true = barres
    public static string SnapshotPath; // --snapshot <fichier.png> : enregistre un rendu (diagnostic)
    public static int SnapshotTick = 12, DiagPid = -1;

    struct Place { public string Name; public float X, Y; public bool AboveTaskbar; }
    static Place P(string n, float x, float y, bool above) { return new Place { Name = n, X = x, Y = y, AboveTaskbar = above }; }
    // L'index est enregistre dans les reglages : ajouter les nouvelles positions a la fin
    static readonly Place[] Places =
    {
        P("En haut \u00e0 droite", 1, 0, false), P("En haut \u00e0 gauche", 0, 0, false),
        P("En bas \u00e0 droite", 1, 1, false), P("En bas \u00e0 gauche", 0, 1, false),
        P("En haut au centre", 0.5f, 0, false), P("En bas au centre", 0.5f, 1, false),
        P("Au milieu \u00e0 gauche", 0, 0.5f, false), P("Au milieu \u00e0 droite", 1, 0.5f, false),
        P("Au centre de l'\u00e9cran", 0.5f, 0.5f, false),
        P("Au-dessus de la barre des t\u00e2ches, \u00e0 gauche", 0, 1, true),
        P("Au-dessus de la barre des t\u00e2ches, au centre", 0.5f, 1, true),
        P("Au-dessus de la barre des t\u00e2ches, \u00e0 droite", 1, 1, true),
    };
    static readonly int[] MenuOrder = { 1, 4, 0, -1, 6, 8, 7, -1, 9, 10, 11, -1, 3, 5, 2 };
    const int Free = 100;

    int corner;                 // index dans Places, ou Free
    float freeX = 1, freeY = 0; // position libre, en fraction de l'ecran disponible
    bool moving;                // l'overlay peut etre attrape a la souris
    float[] slots = new float[0]; float slotScale;
    float scale = 1f;    // taille utilisateur
    bool hidden;
    int tick;
    Font fLabel, fValue, fUnit;
    float fontScale = -1;

    static readonly Color CBack = Color.FromArgb(140, 12, 14, 18);
    static readonly Color CSep = Color.FromArgb(70, 255, 255, 255);
    static readonly Color CVal = Color.FromArgb(235, 238, 240, 242);
    static readonly Color CUnit = Color.FromArgb(200, 150, 156, 164);
    static readonly Color CWarn = Color.FromArgb(255, 255, 170, 70);
    static readonly Color CHot = Color.FromArgb(255, 255, 95, 85);
    static readonly Color CFps = Color.FromArgb(255, 255, 200, 80); // jaune : le rouge est reserve aux chutes
    static readonly Color CGood = Color.FromArgb(230, 95, 215, 110);
    static readonly Color CDrop = Color.FromArgb(255, 255, 70, 60);
    static readonly Color CCpu = Color.FromArgb(255, 120, 220, 100);
    static readonly Color CGpu = Color.FromArgb(255, 80, 210, 200);
    static readonly Color CRam = Color.FromArgb(255, 240, 125, 200);

    public OverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Text = "PerfOverlay";
        Size = new Size(1, 1);

        LoadSettings();
        BuildTray();

        sensors.Start();
        fps.Start();

        timer.Interval = 250;
        timer.Tick += delegate { OnTick(); };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // LAYERED | TRANSPARENT (click-through) | TOOLWINDOW (pas d'Alt+Tab) | TOPMOST | NOACTIVATE
            cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x08000000;
            return cp;
        }
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotKey(Handle, 1, 0x0002 | 0x0004 | 0x4000, (uint)Keys.F12); // Ctrl+Maj+F12 : afficher / masquer
        RegisterHotKey(Handle, 2, 0x0002 | 0x0004 | 0x4000, (uint)Keys.F11); // Ctrl+Maj+F11 : deplacer
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        OnTick();
        timer.Start();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam.ToInt32() == 1) { ToggleHidden(); return; } // WM_HOTKEY
        if (m.Msg == 0x0312 && m.WParam.ToInt32() == 2) { SetMoving(!moving); return; }
        if (moving && m.Msg == 0x0084) { m.Result = new IntPtr(2); return; } // WM_NCHITTEST -> HTCAPTION : glisser la fenetre
        base.WndProc(ref m);
        if (moving && m.Msg == 0x0232) // WM_EXITSIZEMOVE : position choisie
        {
            Rectangle scr = Screen.PrimaryScreen.Bounds;
            freeX = Fraction(Left - scr.Left, scr.Width - Width);
            freeY = Fraction(Top - scr.Top, scr.Height - Height);
            corner = Free;
            SaveSettings();
            SetMoving(false);
        }
    }

    static float Fraction(int v, int range) { return range <= 0 ? 0 : Math.Max(0f, Math.Min(1f, v / (float)range)); }

    void SetMoving(bool on)
    {
        if (on && hidden) ToggleHidden();
        moving = on;
        int ex = GetWindowLong(Handle, -20);
        SetWindowLong(Handle, -20, on ? ex & ~0x20 : ex | 0x20); // WS_EX_TRANSPARENT : la souris traverse
        OnTick();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        UnregisterHotKey(Handle, 1);
        UnregisterHotKey(Handle, 2);
        fps.Stop();
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    // ---------------- Menu de la zone de notification ----------------
    void BuildTray()
    {
        tray.Icon = MakeIcon();
        tray.Text = "PerfOverlay " + Program.Version + " (Ctrl+Maj+F12)";
        var menu = new ContextMenuStrip();

        menu.Items.Add(new ToolStripMenuItem("PerfOverlay " + Program.Version) { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        var toggle = new ToolStripMenuItem("Afficher / masquer\tCtrl+Maj+F12", null, delegate { ToggleHidden(); });
        menu.Items.Add(toggle);

        var pos = new ToolStripMenuItem("Position");
        var free = new ToolStripMenuItem("D\u00e9placer \u00e0 la souris\tCtrl+Maj+F11", null, delegate { SetMoving(!moving); });
        pos.DropDownItems.Add(free);
        pos.DropDownItems.Add(new ToolStripSeparator());
        foreach (int i in MenuOrder)
        {
            if (i < 0) { pos.DropDownItems.Add(new ToolStripSeparator()); continue; }
            int idx = i;
            pos.DropDownItems.Add(new ToolStripMenuItem(Places[i].Name, null, delegate { corner = idx; SaveSettings(); SetMoving(false); }) { Tag = idx });
        }
        pos.DropDownOpening += delegate
        {
            foreach (ToolStripItem it in pos.DropDownItems)
                if (it.Tag is int) ((ToolStripMenuItem)it).Checked = (int)it.Tag == corner;
            free.Checked = moving || corner == Free;
        };
        menu.Items.Add(pos);

        var graph = new ToolStripMenuItem("Graphique FPS");
        var gCurve = new ToolStripMenuItem("Courbe", null, delegate { graphBars = false; SaveSettings(); OnTick(); });
        var gBars = new ToolStripMenuItem("Barres", null, delegate { graphBars = true; SaveSettings(); OnTick(); });
        graph.DropDownItems.Add(gCurve);
        graph.DropDownItems.Add(gBars);
        graph.DropDownOpening += delegate { gCurve.Checked = !graphBars; gBars.Checked = graphBars; };
        menu.Items.Add(graph);

        var size = new ToolStripMenuItem("Taille");
        float[] scales = { 0.85f, 1f, 1.2f, 1.45f };
        string[] snames = { "Petite", "Normale", "Grande", "Tr\u00e8s grande" };
        for (int i = 0; i < scales.Length; i++)
        {
            float s = scales[i];
            size.DropDownItems.Add(new ToolStripMenuItem(snames[i], null, delegate { scale = s; SaveSettings(); OnTick(); }));
        }
        size.DropDownOpening += delegate { for (int i = 0; i < scales.Length; i++) ((ToolStripMenuItem)size.DropDownItems[i]).Checked = Math.Abs(scales[i] - scale) < 0.01f; };
        menu.Items.Add(size);

        var autostart = new ToolStripMenuItem("Lancer au d\u00e9marrage de Windows");
        autostart.Click += delegate { SetAutostart(!IsAutostart()); };
        menu.Opening += delegate { autostart.Checked = IsAutostart(); };
        menu.Items.Add(autostart);

        menu.Items.Add(new ToolStripSeparator());
        var info = new ToolStripMenuItem("FPS") { Enabled = false };
        menu.Opening += delegate { info.Text = "FPS : " + fps.Status; };
        menu.Items.Add(info);
        // Sans le droit de lire les evenements DirectX, propose de l'accorder une fois pour toutes
        var grant = new ToolStripMenuItem("Activer les FPS\u2026", null, delegate { GrantFps(); });
        menu.Opening += delegate { grant.Visible = fps.AccessDenied; };
        menu.Items.Add(grant);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Quitter", null, delegate { Close(); }));

        tray.ContextMenuStrip = menu;
        tray.DoubleClick += delegate { ToggleHidden(); };
        tray.Visible = true;
    }

    // Ajoute le compte au groupe "Utilisateurs du journal de performances" (accord administrateur demande
    // une seule fois). Le droit est pris en compte a la prochaine ouverture de session.
    void GrantFps()
    {
        const string title = "PerfOverlay \u2013 activer les FPS";
        var ok = MessageBox.Show(
            "Pour compter les FPS des jeux, Windows demande que ton compte fasse partie du groupe " +
            "\u00ab Utilisateurs du journal de performances \u00bb.\n\n" +
            "PerfOverlay va t'y ajouter. Windows te demandera une autorisation administrateur.\n\n" +
            "Continuer ?", title, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (ok != DialogResult.Yes) return;

        string sid = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
        int code;
        try
        {
            var psi = new ProcessStartInfo(Application.ExecutablePath, "--grant-fps " + sid) { UseShellExecute = true, Verb = "runas" };
            using (var p = Process.Start(psi)) { p.WaitForExit(); code = p.ExitCode; }
        }
        catch (System.ComponentModel.Win32Exception) { return; } // autorisation refusee
        if (code == 0)
            MessageBox.Show("C'est fait. D\u00e9connecte-toi de Windows puis reconnecte-toi (ou red\u00e9marre) : " +
                "les FPS s'afficheront ensuite.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        else
            MessageBox.Show("\u00c9chec de l'ajout au groupe (code " + code + ").\n\n" +
                "Tu peux aussi lancer PerfOverlay en administrateur.", title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    static Icon MakeIcon()
    {
        using (var b = new Bitmap(16, 16))
        {
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var br = new SolidBrush(Color.FromArgb(30, 34, 40))) g.FillRectangle(br, 0, 0, 16, 16);
                using (var p = new Pen(CCpu, 2f)) g.DrawLines(p, new[] { new PointF(1, 12), new PointF(5, 8), new PointF(8, 10), new PointF(14, 3) });
            }
            return Icon.FromHandle(b.GetHicon());
        }
    }

    void ToggleHidden()
    {
        hidden = !hidden;
        if (hidden) Hide(); else { Show(); OnTick(); }
    }

    void LoadSettings()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath))
            {
                if (k == null) return;
                corner = Convert.ToInt32(k.GetValue("Corner", 0));
                graphBars = Convert.ToInt32(k.GetValue("GraphBars", 0)) == 1;
                freeX = Math.Max(0f, Math.Min(1f, Convert.ToSingle(k.GetValue("FreeX", "1"), CultureInfo.InvariantCulture)));
                freeY = Math.Max(0f, Math.Min(1f, Convert.ToSingle(k.GetValue("FreeY", "0"), CultureInfo.InvariantCulture)));
                if (corner != Free && (corner < 0 || corner >= Places.Length)) corner = 0;
                scale = Convert.ToSingle(k.GetValue("Scale", "1"), CultureInfo.InvariantCulture);
            }
        }
        catch { }
    }

    void SaveSettings()
    {
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RegPath))
            {
                k.SetValue("Corner", corner);
                k.SetValue("GraphBars", graphBars ? 1 : 0);
                k.SetValue("FreeX", freeX.ToString(CultureInfo.InvariantCulture));
                k.SetValue("FreeY", freeY.ToString(CultureInfo.InvariantCulture));
                k.SetValue("Scale", scale.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch { }
    }

    static bool IsAutostart()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunPath)) return k != null && k.GetValue("PerfOverlay") != null;
    }

    static void SetAutostart(bool on)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunPath))
        {
            if (on) k.SetValue("PerfOverlay", "\"" + Application.ExecutablePath + "\"");
            else k.DeleteValue("PerfOverlay", false);
        }
    }

    // ---------------- Rendu ----------------
    struct Seg { public string Text; public Font Font; public Color Color; public float Pad; public bool Graph; }

    void EnsureFonts(float s)
    {
        if (Math.Abs(s - fontScale) < 0.001f) return;
        fontScale = s;
        if (fLabel != null) { fLabel.Dispose(); fValue.Dispose(); fUnit.Dispose(); }
        fLabel = new Font("Segoe UI", 8.5f * s, FontStyle.Bold, GraphicsUnit.Point);
        fValue = new Font("Segoe UI Semibold", 8.5f * s, FontStyle.Regular, GraphicsUnit.Point);
        fUnit = new Font("Segoe UI", 7.5f * s, FontStyle.Regular, GraphicsUnit.Point);
    }

    static string F1(float v) { return v.ToString("0.0", CultureInfo.GetCultureInfo("fr-FR")); }
    static string F2(float v) { return v.ToString("0.00", CultureInfo.GetCultureInfo("fr-FR")); }

    void OnTick()
    {
        tick++;
        if (hidden) return;

        // Re-affirmer le premier plan regulierement (certains jeux/fenetres passent devant)
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200);

        int dpi = 96;
        try { dpi = GetDpiForWindow(Handle); } catch { }
        if (dpi <= 0) dpi = 96;
        float s = scale * dpi / 96f;
        // Les polices sont en points : le DPI est deja pris en compte par GDI+ via le Graphics du bitmap (96 dpi) -> on applique s.
        EnsureFonts(s);

        var segs = new List<Seg>();
        float gap = 9 * s, small = 3 * s;

        // FPS de l'application au premier plan ("-" si elle n'affiche aucune image DirectX)
        fps.Flush();
        if (!sampleClock.IsRunning || sampleClock.ElapsedMilliseconds >= 1000) { sampleClock.Restart(); SampleFps(); }
        bool lastDrop = dropHist.Count > 0 && dropHist[dropHist.Count - 1];
        Add(segs, "FPS", fLabel, CFps, small);
        Add(segs, float.IsNaN(shownFps) ? "\u2013" : ((int)Math.Round(shownFps)).ToString(), fValue, lastDrop ? CDrop : CVal, small);
        segs.Add(new Seg { Graph = true, Pad = gap });

        // CPU
        Add(segs, "CPU", fLabel, CCpu, small);
        Add(segs, sensors.Cpu >= 0 ? ((int)Math.Round(sensors.Cpu)) + "%" : "–", fValue, LoadColor(sensors.Cpu), small);
        if (!float.IsNaN(sensors.CpuTemp)) Add(segs, ((int)Math.Round(sensors.CpuTemp)) + "°C", fValue, TempColor(sensors.CpuTemp), small);
        Add(segs, sensors.CpuGhz > 0 ? F2(sensors.CpuGhz) + " GHz" : "", fUnit, CUnit, gap);

        // GPU
        Add(segs, "GPU", fLabel, CGpu, small);
        Add(segs, sensors.Gpu >= 0 ? ((int)Math.Round(sensors.Gpu)) + "%" : "–", fValue, LoadColor(sensors.Gpu), small);
        if (!float.IsNaN(sensors.GpuTemp)) Add(segs, ((int)Math.Round(sensors.GpuTemp)) + "°C", fValue, TempColor(sensors.GpuTemp), small);
        if (sensors.VramUsed >= 0)
            Add(segs, F1(sensors.VramUsed) + (sensors.VramTotal > 0 ? "/" + F1(sensors.VramTotal) : "") + " Go", fUnit, CUnit, gap);

        // RAM
        Add(segs, "RAM", fLabel, CRam, small);
        Add(segs, sensors.RamUsed >= 0 ? F1(sensors.RamUsed) : "–", fValue, CVal, 0);
        Add(segs, sensors.RamTotal > 0 ? "/" + F1(sensors.RamTotal) + " Go" : "", fUnit, CUnit, 0);

        Draw(segs, s);
    }

    static void Add(List<Seg> l, string t, Font f, Color c, float pad)
    {
        if (string.IsNullOrEmpty(t)) return;
        l.Add(new Seg { Text = t, Font = f, Color = c, Pad = pad });
    }

    static Color LoadColor(float v) { return v >= 95 ? CWarn : CVal; }
    static Color TempColor(float v) { return v >= 90 ? CHot : v >= 80 ? CWarn : CVal; }

    void Draw(List<Seg> segs, float s)
    {
        var fmt = StringFormat.GenericTypographic;
        fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
        float padX = 7 * s, h = (float)Math.Ceiling(fValue.GetHeight(96) + 5 * s);
        float graphW = 60 * s;

        // Mesure
        if (slots.Length != segs.Count || slotScale != s) { slots = new float[segs.Count]; slotScale = s; }
        var widths = new float[segs.Count];
        float total = padX * 2;
        using (var mb = new Bitmap(1, 1))
        using (var mg = Graphics.FromImage(mb))
        {
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < segs.Count; i++)
            {
                // Chaque valeur garde sa plus grande largeur, sinon la barre tremble quand les chiffres changent
                widths[i] = segs[i].Graph ? graphW : Math.Max(slots[i], mg.MeasureString(segs[i].Text, segs[i].Font, 10000, fmt).Width);
                slots[i] = widths[i];
                total += widths[i] + (i < segs.Count - 1 ? segs[i].Pad : 0);
            }
        }

        int w = (int)Math.Ceiling(total), hh = (int)h;
        Rectangle scr = Screen.PrimaryScreen.Bounds;
        int px, py;
        if (moving) { px = Left; py = Top; } // l'utilisateur tient la fenetre
        else
        {
            bool isFree = corner == Free;
            int bottom = !isFree && Places[corner].AboveTaskbar ? Screen.PrimaryScreen.WorkingArea.Bottom : scr.Bottom;
            px = scr.Left + (int)Math.Round((scr.Width - w) * (isFree ? freeX : Places[corner].X));
            py = scr.Top + (int)Math.Round((bottom - scr.Top - hh) * (isFree ? freeY : Places[corner].Y));
        }
        // Coins arrondis, sauf contre un bord de l'ecran
        bool left = px <= scr.Left, right = px + w >= scr.Right, up = py <= scr.Top, down = py + hh >= scr.Bottom;
        using (var bmp = new Bitmap(w, hh, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                // fond legerement arrondi du cote interieur de l'ecran
                using (var br = new SolidBrush(CBack))
                using (var path = RoundRect(new RectangleF(0, 0, w, hh), 5 * s, !left && !up, !right && !up, !right && !down, !left && !down))
                {
                    g.FillPath(br, path);
                    if (moving) using (var p = new Pen(CWarn, 2f)) g.DrawPath(p, path); // deplacement en cours
                }

                float x = padX;
                for (int i = 0; i < segs.Count; i++)
                {
                    var sg = segs[i];
                    if (sg.Graph) DrawGraph(g, new RectangleF(x, 3 * s, graphW, hh - 6 * s), s);
                    else
                    {
                        float th = sg.Font.GetHeight(96);
                        float y = (hh - th) / 2f + (sg.Font == fUnit ? 0.6f * s : 0);
                        using (var br = new SolidBrush(sg.Color)) g.DrawString(sg.Text, sg.Font, br, x, y, fmt);
                    }
                    x += widths[i];
                    // petit separateur vertical avant chaque nouveau bloc (CPU / GPU / RAM)
                    if (i < segs.Count - 1 && sg.Pad >= 8 * s)
                    {
                        using (var p = new Pen(CSep, 1f))
                            g.DrawLine(p, x + sg.Pad / 2f, hh * 0.28f, x + sg.Pad / 2f, hh * 0.72f);
                    }
                    if (i < segs.Count - 1) x += sg.Pad;
                }
            }

            if (SnapshotPath != null && tick >= SnapshotTick) { bmp.Save(SnapshotPath, ImageFormat.Png); SnapshotPath = null; }
            SetBitmap(bmp, px, py);
        }
    }

    // Un releve par seconde : FPS moyens de la seconde, et chute si nettement sous le niveau habituel
    // ou si une image a mis bien plus longtemps que les autres (saccade)
    void SampleFps()
    {
        int pid; float v, worst;
        GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        if (DiagPid > 0) pid = DiagPid;
        if (!fps.Get(pid, out v, out worst)) v = float.NaN;

        // Nouveau programme au premier plan : son historique repart de zero, sinon ses FPS seraient
        // compares a ceux du programme precedent (tout rouge pendant 15 s)
        string program = ProgramName(pid);
        if (program != histProgram) { fpsHist.Clear(); dropHist.Clear(); histProgram = program; }

        var prev = new List<float>();
        foreach (var x in fpsHist) if (!float.IsNaN(x)) prev.Add(x);
        bool drop = false;
        if (!float.IsNaN(v) && prev.Count >= 3)
        {
            prev.Sort();
            float usual = prev[prev.Count / 2], usualFrame = 1000f / usual;
            // Sous 20 FPS habituels, le programme n'anime presque rien (fenetre au repos) : pas d'alerte
            if (usual >= 20)
                drop = v < usual * 0.8f || (worst > usualFrame * 3f && worst > usualFrame + 15);
        }
        shownFps = v;
        fpsHist.Add(v); dropHist.Add(drop);
        if (fpsHist.Count > HistLen) { fpsHist.RemoveAt(0); dropHist.RemoveAt(0); }

        // Echelle : maximum des 30 dernieres secondes arrondi a 30 au-dessus.
        // Elle ne baisse que lorsque le pic sort du graphique, donc une chute reste bien visible.
        float max = 0;
        foreach (var x in fpsHist) if (!float.IsNaN(x) && x > max) max = x;
        graphTop = Math.Max(30, (float)Math.Ceiling(max * 1.05f / 30) * 30);
    }

    int namePid = -1; string nameOfPid = "";
    string ProgramName(int pid)
    {
        if (pid != namePid)
        {
            namePid = pid; nameOfPid = "";
            try { using (var p = Process.GetProcessById(pid)) nameOfPid = p.ProcessName; } catch { }
        }
        return nameOfPid;
    }

    void DrawGraph(Graphics g, RectangleF r, float s)
    {
        using (var bg = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillRectangle(bg, r);
        if (!graphBars) { DrawCurve(g, r, s); return; }
        float bw = r.Width / HistLen;
        using (var ok = new SolidBrush(CGood))
        using (var bad = new SolidBrush(CDrop))
            for (int i = 0; i < fpsHist.Count; i++)
            {
                float v = fpsHist[i];
                if (float.IsNaN(v)) continue;
                float bh = Math.Max(1f, r.Height * Math.Min(1f, v / graphTop));
                float x = r.Right - (fpsHist.Count - i) * bw; // la plus recente a droite
                g.FillRectangle(dropHist[i] ? bad : ok, x, r.Bottom - bh, Math.Max(1f, bw - 0.4f * s), bh);
            }
    }

    // Courbe : un point par seconde relie au suivant, aire legerement remplie dessous.
    // Un segment est rouge si l'une de ses deux secondes est une chute.
    void DrawCurve(Graphics g, RectangleF r, float s)
    {
        int n = fpsHist.Count;
        if (n < 2) return;
        float step = r.Width / (HistLen - 1), lw = Math.Max(1.2f, 1.3f * s);
        var pts = new PointF[n];
        for (int i = 0; i < n; i++)
        {
            float v = float.IsNaN(fpsHist[i]) ? 0 : fpsHist[i];
            float y = r.Bottom - (r.Height - lw) * Math.Min(1f, v / graphTop) - lw / 2; // le trait reste dans le cadre
            pts[i] = new PointF(r.Right - (n - 1 - i) * step, y);
        }
        using (var okFill = new SolidBrush(Color.FromArgb(45, CGood)))
        using (var badFill = new SolidBrush(Color.FromArgb(60, CDrop)))
        using (var ok = new Pen(CGood, lw) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var bad = new Pen(CDrop, lw) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            for (int pass = 0; pass < 2; pass++) // rouge dessine en dernier, par-dessus le vert
                for (int i = 1; i < n; i++)
                {
                    if (float.IsNaN(fpsHist[i]) || float.IsNaN(fpsHist[i - 1])) continue;
                    bool red = dropHist[i] || dropHist[i - 1];
                    if (red != (pass == 1)) continue;
                    var a = pts[i - 1]; var b = pts[i];
                    g.FillPolygon(red ? badFill : okFill, new[] { a, b, new PointF(b.X, r.Bottom), new PointF(a.X, r.Bottom) });
                    g.DrawLine(red ? bad : ok, a, b);
                }
    }

    static GraphicsPath RoundRect(RectangleF r, float rad, bool tl, bool tr, bool br, bool bl)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        if (tl) p.AddArc(r.Left, r.Top, d, d, 180, 90); else p.AddLine(r.Left, r.Top, r.Left, r.Top);
        if (tr) p.AddArc(r.Right - d, r.Top, d, d, 270, 90); else p.AddLine(r.Right, r.Top, r.Right, r.Top);
        if (br) p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); else p.AddLine(r.Right, r.Bottom, r.Right, r.Bottom);
        if (bl) p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90); else p.AddLine(r.Left, r.Bottom, r.Left, r.Bottom);
        p.CloseFigure();
        return p;
    }

    void SetBitmap(Bitmap bmp, int x, int y)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hBmp = bmp.GetHbitmap(Color.FromArgb(0));
            old = SelectObject(memDc, hBmp);
            var size = new SIZE(bmp.Width, bmp.Height);
            var src = new POINT(0, 0);
            var dst = new POINT(x, y);
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
            if (hBmp != IntPtr.Zero) { SelectObject(memDc, old); DeleteObject(hBmp); }
            DeleteDC(memDc);
        }
    }
}
