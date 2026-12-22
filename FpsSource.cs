// FPS des applications DirectX, lus dans les evenements de presentation de Windows (ETW).
// Aucune injection dans les jeux. Demande d'etre membre du groupe "Utilisateurs du journal de
// performances" ou de lancer l'overlay en administrateur.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

class FpsSource
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint StartTraceW(out ulong handle, string name, IntPtr props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint ControlTraceW(ulong handle, string name, IntPtr props, uint code);
    [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr param);
    [DllImport("advapi32.dll", SetLastError = true)] static extern ulong OpenTraceW(IntPtr logfile);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void EventCallback(IntPtr record);

    const uint STOP = 1, FLUSH = 3;
    const int PROPS_SIZE = 120, NAME_BYTES = 512;          // EVENT_TRACE_PROPERTIES (x64) + nom de session
    static readonly Guid Dxgi = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    static readonly Guid D3d9 = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");

    struct Frame { public long T; public int Pid; public long Chain; }

    readonly string session;
    readonly object lk = new object();
    readonly Queue<Frame> frames = new Queue<Frame>();
    EventCallback callback;                                // reference conservee : appele par du code natif
    ulong hSession, hTrace;
    long latest; // horodatage de l'image la plus recente recue
    int cachedPid = -1; long cachedAt; HashSet<int> cachedSet = new HashSet<int>();

    public volatile bool Running;
    public volatile string Status = "d\u00e9marrage";
    public volatile bool AccessDenied; // compte hors du groupe "Utilisateurs du journal de performances"

    public FpsSource(string sessionName) { session = sessionName; }

    static IntPtr NewProps()
    {
        int size = PROPS_SIZE + NAME_BYTES;
        IntPtr p = Marshal.AllocHGlobal(size);
        for (int i = 0; i < size; i += 4) Marshal.WriteInt32(p, i, 0);
        Marshal.WriteInt32(p, 0, size);
        Marshal.WriteInt32(p, 40, 1);          // horodatage QPC
        Marshal.WriteInt32(p, 44, 0x20000);    // WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);         // tampons de 64 Ko
        Marshal.WriteInt32(p, 64, 0x100);      // temps reel, aucun fichier
        Marshal.WriteInt32(p, 68, 1);          // vidage au moins chaque seconde
        Marshal.WriteInt32(p, 116, PROPS_SIZE);
        return p;
    }

    uint Control(uint code)
    {
        IntPtr p = NewProps();
        try { return ControlTraceW(0, session, p, code); }
        finally { Marshal.FreeHGlobal(p); }
    }

    public void Start()
    {
        Control(STOP); // session restee ouverte apres un arret brutal
        IntPtr p = NewProps();
        uint err;
        try { err = StartTraceW(out hSession, session, p); }
        finally { Marshal.FreeHGlobal(p); }
        if (err != 0)
        {
            AccessDenied = err == 5;
            Status = AccessDenied ? "non autoris\u00e9" : "erreur " + err;
            return;
        }

        foreach (var g in new[] { Dxgi, D3d9 })
        {
            Guid id = g;
            err = EnableTraceEx2(hSession, ref id, 1, 4, 0x8000000000000002UL, 0, 0, IntPtr.Zero);
            if (err != 0) { Status = "erreur " + err; Control(STOP); return; }
        }

        callback = OnEvent;
        IntPtr log = Marshal.AllocHGlobal(448), name = Marshal.StringToHGlobalUni(session); // EVENT_TRACE_LOGFILEW (x64)
        try
        {
            for (int i = 0; i < 448; i += 4) Marshal.WriteInt32(log, i, 0);
            Marshal.WriteIntPtr(log, 8, name);
            Marshal.WriteInt32(log, 28, 0x10001100);   // temps reel | EVENT_RECORD | horodatage brut
            Marshal.WriteIntPtr(log, 424, Marshal.GetFunctionPointerForDelegate(callback));
            hTrace = OpenTraceW(log);
        }
        finally { Marshal.FreeHGlobal(log); Marshal.FreeHGlobal(name); }
        if (hTrace == ulong.MaxValue) { Status = "erreur " + Marshal.GetLastWin32Error(); Control(STOP); return; }

        Running = true; Status = "actifs";
        new Thread(delegate()
        {
            uint r = ProcessTrace(new[] { hTrace }, 1, IntPtr.Zero, IntPtr.Zero);
            Running = false; Status = "arr\u00eat\u00e9 (" + r + ")";
        }) { IsBackground = true, Name = "FPS" }.Start();
    }

    public void Stop()
    {
        if (!Running) return;
        Control(STOP);
        CloseTrace(hTrace);
    }

    // Les evenements arrivent par tampons : on demande leur envoi avant chaque affichage
    public void Flush() { if (Running) Control(FLUSH); }

    void OnEvent(IntPtr r)
    {
        // Une exception ne doit jamais remonter dans le code natif
        try
        {
            int id = (ushort)Marshal.ReadInt16(r, 40);
            int first = Marshal.ReadInt32(r, 24);
            bool dxgi = first == unchecked((int)0xCA11C036) && (id == 42 || id == 55);
            bool d3d9 = first == 0x783ACA0A && id == 1;
            if (!dxgi && !d3d9) return;

            int len = (ushort)Marshal.ReadInt16(r, 86);
            IntPtr data = Marshal.ReadIntPtr(r, 96);
            long chain = len >= 8 ? Marshal.ReadInt64(data) : 0;
            if (dxgi && len >= 12 && (Marshal.ReadInt32(data, 8) & 1) != 0) return; // DXGI_PRESENT_TEST : pas une image

            var f = new Frame { T = Marshal.ReadInt64(r, 16), Pid = Marshal.ReadInt32(r, 12), Chain = chain };
            lock (lk)
            {
                if (f.T > latest) latest = f.T;
                frames.Enqueue(f);
                while (frames.Count > 0 && (f.T - frames.Peek().T > 4 * Stopwatch.Frequency || frames.Count > 50000)) frames.Dequeue();
            }
        }
        catch { }
    }

    // Les navigateurs et certains lanceurs affichent depuis un autre processus du meme nom
    HashSet<int> SameProgram(int pid)
    {
        long now = Stopwatch.GetTimestamp();
        if (pid == cachedPid && now - cachedAt < 3 * Stopwatch.Frequency) return cachedSet;
        var set = new HashSet<int> { pid };
        try
        {
            string name;
            using (var p = Process.GetProcessById(pid)) name = p.ProcessName;
            foreach (var q in Process.GetProcessesByName(name)) using (q) set.Add(q.Id);
        }
        catch { }
        cachedPid = pid; cachedAt = now; cachedSet = set;
        return set;
    }

    // FPS sur la derniere seconde et pire temps d'image (ms) de cette seconde
    public bool Get(int pid, out float fps, out float worstMs)
    {
        fps = 0; worstMs = 0;
        if (!Running) return false;
        var pids = SameProgram(pid);
        long now, freq = Stopwatch.Frequency;

        var chains = new Dictionary<string, List<long>>();
        lock (lk)
        {
            // Windows livre les evenements avec 1 a 2 s de retard : la fenetre de mesure se termine
            // a la derniere image recue, pas a l'instant present
            now = latest;
            if (Stopwatch.GetTimestamp() - now > 4 * freq) return false; // plus aucune image nulle part
            foreach (var f in frames)
            {
                if (!pids.Contains(f.Pid)) continue;
                string key = f.Pid + ":" + f.Chain;
                List<long> l;
                if (!chains.TryGetValue(key, out l)) chains[key] = l = new List<long>();
                l.Add(f.T);
            }
        }

        // Surface la plus active sur la derniere seconde
        List<long> best = null; int bestN = 0;
        foreach (var l in chains.Values)
        {
            l.Sort(); // les tampons de plusieurs coeurs peuvent arriver dans le desordre
            int n = 0;
            for (int i = l.Count - 1; i >= 0 && now - l[i] <= freq; i--) n++;
            if (n > bestN) { bestN = n; best = l; }
        }
        if (best == null) return false;

        int last = best.Count - 1, start = best.Count - bestN;
        fps = bestN >= 10 ? (float)((last - start) * (double)freq / Math.Max(1, best[last] - best[start])) : bestN;

        for (int i = Math.Max(1, start); i <= last; i++)
            worstMs = Math.Max(worstMs, (float)((best[i] - best[i - 1]) * 1000.0 / freq));
        return true;
    }
}
