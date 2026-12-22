// Temperature des cartes graphiques AMD, lue via la bibliotheque ADL installee avec le pilote
// (atiadlxx.dll). Fonctionne sans droits administrateur.

using System;
using System.Runtime.InteropServices;

class AmdGpu
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr AllocCb(int size);
    [DllImport("atiadlxx.dll")] static extern int ADL2_Main_Control_Create(AllocCb cb, int connectedOnly, out IntPtr ctx);
    [DllImport("atiadlxx.dll")] static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, out int n);
    [DllImport("atiadlxx.dll")] static extern int ADL2_Adapter_Active_Get(IntPtr ctx, int idx, out int active);
    [DllImport("atiadlxx.dll")] static extern int ADL2_New_QueryPMLogData_Get(IntPtr ctx, int idx, IntPtr output);

    // ADLPMLogDataOutput : int taille + 256 capteurs { int supporte; int valeur; }
    const int SensorCount = 256, Size = 4 + SensorCount * 8;
    const int TempEdge = 8, TempHotspot = 27; // ADL_PMLOG_TEMPERATURE_EDGE / _HOTSPOT

    static readonly AllocCb alloc = delegate(int size) { return Marshal.AllocHGlobal(size); }; // garde en vie : appele par le pilote
    IntPtr ctx, buf;
    int adapter = -1;

    public static AmdGpu TryCreate()
    {
        try
        {
            var g = new AmdGpu();
            if (ADL2_Main_Control_Create(alloc, 1, out g.ctx) != 0) return null;
            g.buf = Marshal.AllocHGlobal(Size);
            int n;
            ADL2_Adapter_NumberOfAdapters_Get(g.ctx, out n);
            // Plusieurs index par carte (une par sortie) : on garde le premier actif qui donne la temperature
            for (int i = 0; i < n && g.adapter < 0; i++)
            {
                int active;
                if (ADL2_Adapter_Active_Get(g.ctx, i, out active) != 0 || active == 0) continue;
                g.adapter = i;
                if (float.IsNaN(g.Read(TempEdge))) g.adapter = -1;
            }
            return g.adapter >= 0 ? g : null;
        }
        catch { return null; } // pas de pilote AMD
    }

    float Read(int sensor)
    {
        for (int k = 0; k < Size; k += 4) Marshal.WriteInt32(buf, k, 0);
        Marshal.WriteInt32(buf, 0, Size);
        if (ADL2_New_QueryPMLogData_Get(ctx, adapter, buf) != 0) return float.NaN;
        if (Marshal.ReadInt32(buf, 4 + sensor * 8) == 0) return float.NaN;
        return Marshal.ReadInt32(buf, 8 + sensor * 8);
    }

    // Temperature "GPU" (bord de la puce), celle qu'affichent Adrenalin et la plupart des overlays
    public float Temperature() { return Read(TempEdge); }
    public float Hotspot() { return Read(TempHotspot); }
}
