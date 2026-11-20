using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Limber.Gpu;

/// <summary>
/// Research for world scale: how the game draws the terrain. For one frame, every draw's vertex shader constant
/// buffers are read back and searched for a world matrix that puts something on the terrain's grid (no turn, no size,
/// moved by half a tile plus whole tiles across, nothing up): a terrain plate's. Reports which buffer slot and where
/// in it, in which passes, with which vertex buffer, and the whole buffer of the first few.
/// Research console: "terrainscan [tile]" (tile: the plate width, 128 by default).
/// </summary>
public static unsafe class TerrainScan
{
    public static volatile bool Active;
    public static volatile bool Ready;
    public static volatile string Result = "";
    private static float _tile = 128f;
    private static int _draws, _read, _frames;
    private static readonly List<string> Hits = new();
    private static readonly Dictionary<string, int> Kinds = new();
    private static int _dumped;
    private static readonly StringBuilder Dumps = new();

    public static void Start(float tile)
    {
        _tile = tile > 1f ? tile : 128f;
        _draws = _read = _frames = _dumped = 0;
        Hits.Clear();
        Kinds.Clear();
        Dumps.Clear();
        Ready = false;
        Result = "";
        EffectRenderer.WatchDraws(true);
        Active = true;
    }

    /// <summary>Once a frame (the console's): two frames watched, then the report.</summary>
    public static void Frame()
    {
        if(!Active)
            return;
        if(++_frames < 3)
            return;
        Active = false;
        EffectRenderer.WatchDraws(false);
        var sb = new StringBuilder();
        lock(Hits)
        {
            sb.Append($"  {_draws} draws watched, {_read} constant buffers read, {Hits.Count} terrain-like matrices\n");
            foreach(var (k, n) in Kinds)
                sb.Append($"  {n} x {k}\n");
            foreach(var h in Hits.Count > 40 ? Hits.GetRange(0, 40) : Hits)
                sb.Append("    ").Append(h).Append('\n');
            sb.Append(Dumps);
        }
        Result = sb.ToString();
        Ready = true;
    }

    private static nint V(nint obj, int index) => ((nint*)*(nint*)obj)[index];

    private static void Release(nint obj)
    {
        if(obj != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(obj, 2))(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDesc
    {
        public uint ByteWidth, Usage, BindFlags, CpuAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped
    {
        public void* Data;
        public uint RowPitch, DepthPitch;
    }

    private static bool OnGrid(float t)
    {
        if(!float.IsFinite(t) || MathF.Abs(t) > 20000f)
            return false;
        float m = (MathF.Abs(t) - _tile * 0.5f) / _tile;
        return MathF.Abs(m - MathF.Round(m)) < 1e-4f;
    }

    /// <summary>From the draw hooks, before the game's draw.</summary>
    public static void OnDraw(nint ctx, uint count, bool instanced)
    {
        if(!Active || _draws >= 12000)
            return;
        int draw = _draws++;
        try
        {
            var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            nint device = (nint)kernel->D3D11Forwarder;
            nint* cbs = stackalloc nint[14];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 0, 14, cbs);
            for(int slot = 0; slot < 14; slot++)
            {
                if(cbs[slot] == 0)
                    continue;
                try
                {
                    Look(device, ctx, cbs[slot], slot, draw, count, instanced);
                }
                finally
                {
                    Release(cbs[slot]);
                }
            }
        }
        catch
        {
        }
    }

    private static void Look(nint device, nint ctx, nint buffer, int slot, int draw, uint count, bool instanced)
    {
        BufferDesc d;
        ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(buffer, 10))(buffer, &d);
        if(d.ByteWidth < 48 || d.ByteWidth > 8192)
            return;
        var sd = new BufferDesc { ByteWidth = d.ByteWidth, Usage = 3, CpuAccessFlags = 0x20000 };
        nint copy = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &sd, null, &copy);
        if(hr < 0 || copy == 0)
            return;
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(ctx, 47))(ctx, copy, buffer);
            Mapped m;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, copy, 0, 1, 0, &m);
            if(hr < 0)
                return;
            try
            {
                _read++;
                int n = (int)d.ByteWidth / 4;
                var f = new ReadOnlySpan<float>(m.Data, n);
                for(int at = 0; at + 12 <= n; at += 4)
                {
                    // rows (1 0 0 tx)(0 1 0 ty)(0 0 1 tz): the move in the fourth column
                    bool rows = f[at] == 1f && f[at + 1] == 0f && f[at + 2] == 0f && f[at + 4] == 0f && f[at + 5] == 1f && f[at + 6] == 0f
                        && f[at + 8] == 0f && f[at + 9] == 0f && f[at + 10] == 1f && f[at + 7] == 0f && OnGrid(f[at + 3]) && OnGrid(f[at + 11]);
                    // rows (1 0 0 0)(0 1 0 0)(0 0 1 0)(tx ty tz 1): the move in the fourth row
                    bool cols = at + 16 <= n && f[at] == 1f && f[at + 1] == 0f && f[at + 2] == 0f && f[at + 3] == 0f && f[at + 4] == 0f && f[at + 5] == 1f
                        && f[at + 6] == 0f && f[at + 7] == 0f && f[at + 8] == 0f && f[at + 9] == 0f && f[at + 10] == 1f && f[at + 11] == 0f
                        && f[at + 13] == 0f && OnGrid(f[at + 12]) && OnGrid(f[at + 14]);
                    if(!rows && !cols)
                        continue;
                    float tx = rows ? f[at + 3] : f[at + 12], tz = rows ? f[at + 11] : f[at + 14];
                    // which pass, and which vertex buffer
                    nint* rtvs = stackalloc nint[8];
                    nint dsv = 0;
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)V(ctx, 89))(ctx, 8, rtvs, &dsv);
                    int targets = 0;
                    for(int i = 0; i < 8; i++)
                        if(rtvs[i] != 0)
                        {
                            targets++;
                            Release(rtvs[i]);
                        }
                    Release(dsv);
                    nint vb = 0;
                    uint stride = 0, offset = 0;
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 0, 1, &vb, &stride, &offset);
                    Release(vb);
                    string kind = $"slot {slot}, {d.ByteWidth} bytes (usage {d.Usage}), at byte {at * 4}, {(rows ? "3x4 rows" : "4x4, move in the last row")}, {targets} targets{(dsv != 0 ? " + depth" : "")}, {(instanced ? "instanced" : "plain")}";
                    lock(Hits)
                    {
                        Kinds[kind] = Kinds.TryGetValue(kind, out int had) ? had + 1 : 1;
                        if(Hits.Count < 400)
                            Hits.Add(string.Create(CultureInfo.InvariantCulture, $"draw {draw}: slot {slot} byte {at * 4}, move ({tx:0.#}, {tz:0.#}), {count} indices, vb 0x{vb:X} stride {stride}, buffer 0x{buffer:X}, {targets} targets"));
                    }
                    if(_dumped < 3)
                    {
                        _dumped++;
                        Dumps.Append($"  buffer of draw {draw}, slot {slot} ({d.ByteWidth} bytes):\n");
                        for(int i = 0; i < Math.Min(n, 128); i++)
                        {
                            if(i % 8 == 0)
                                Dumps.Append(i == 0 ? "    " : "\n    ");
                            Dumps.Append(f[i].ToString("0.####", CultureInfo.InvariantCulture)).Append(' ');
                        }
                        Dumps.Append('\n');
                    }
                    return;
                }
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, copy, 0);
            }
        }
        finally
        {
            Release(copy);
        }
    }
}
