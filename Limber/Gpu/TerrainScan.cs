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

    // Where each terrain plate sits (x, z), from the game's own list.
    private static (float X, float Z)[] _plates = [];
    private static readonly HashSet<nint> Seen = new();
    private static volatile bool _watching;

    // ---- Instanced draws (grass, bushes): what each one is given

    private static volatile bool _instances;
    private static uint _slot1Bytes;
    private static System.Numerics.Vector3 _player;
    private static System.Numerics.Matrix4x4 _view;
    private static readonly Dictionary<string, (int Count, string First)> InstanceKinds = new();

    /// <summary>Console "instscan": one frame's instanced draws, by what they're given.</summary>
    public static void StartInstances()
    {
        Start(128f);
        lock(Hits)
            InstanceKinds.Clear();
        var me = Limber.Core.ActorSkeleton.GetObject(0);
        if(me != null)
            _player = new System.Numerics.Vector3(me->Position.X, me->Position.Y, me->Position.Z);
        var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cm != null && cm->CurrentCamera != null && cm->CurrentCamera->RenderCamera != null)
            _view = *(System.Numerics.Matrix4x4*)((nint)cm->CurrentCamera->RenderCamera + 0x10);
        _instances = true;
    }

    private static float[]? Read(nint device, nint ctx, nint buffer, uint max, out BufferDesc d)
    {
        BufferDesc desc;
        ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(buffer, 10))(buffer, &desc);
        d = desc;
        if(desc.ByteWidth < 4 || desc.ByteWidth > max)
            return null;
        var sd = new BufferDesc { ByteWidth = desc.ByteWidth, Usage = 3, CpuAccessFlags = 0x20000 };
        nint copy = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &sd, null, &copy);
        if(hr < 0 || copy == 0)
            return null;
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(ctx, 47))(ctx, copy, buffer);
            Mapped m;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, copy, 0, 1, 0, &m);
            if(hr < 0)
                return null;
            var f = new float[desc.ByteWidth / 4];
            Marshal.Copy((nint)m.Data, f, 0, f.Length);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, copy, 0);
            return f;
        }
        finally
        {
            Release(copy);
        }
    }

    private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>From the instanced draw hook, before the game's draw.</summary>
    public static void OnInstancedDraw(nint ctx, uint count, uint instances, uint startInstance)
    {
        if(!Active || !_watching || !_instances || instances < 2)
            return;
        _draws++;
        try
        {
            var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            nint device = (nint)kernel->D3D11Forwarder;
            var sb = new StringBuilder();
            // the draw's own matrix (slot 1): where it puts things, if it's the camera's turn
            nint cb = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 1, 1, &cb);
            string matrix = "no slot 1";
            _slot1Bytes = 0;
            if(cb != 0)
            {
                var f = Read(device, ctx, cb, 4096, out var cd);
                _slot1Bytes = cd.ByteWidth;
                Release(cb);
                if(f != null && f.Length >= 12)
                {
                    var v = _view;
                    bool turn = MathF.Abs(f[0] - v.M11) < 1e-3f && MathF.Abs(f[1] - v.M21) < 1e-3f && MathF.Abs(f[2] - v.M31) < 1e-3f && MathF.Abs(f[5] - v.M22) < 1e-3f && MathF.Abs(f[10] - v.M33) < 1e-3f;
                    float d0 = f[3] - v.M41, d1 = f[7] - v.M42, d2 = f[11] - v.M43;
                    matrix = turn
                        ? $"slot 1 ({cd.ByteWidth}): the camera's turn, world place ({F(f[0] * d0 + f[4] * d1 + f[8] * d2)} {F(f[1] * d0 + f[5] * d1 + f[9] * d2)} {F(f[2] * d0 + f[6] * d1 + f[10] * d2)})"
                        : $"slot 1 ({cd.ByteWidth}): another matrix [{F(f[0])} {F(f[1])} {F(f[2])} {F(f[3])} | {F(f[4])} {F(f[5])} {F(f[6])} {F(f[7])} | {F(f[8])} {F(f[9])} {F(f[10])} {F(f[11])}]";
                }
                else
                    matrix = $"slot 1 ({cd.ByteWidth} bytes)";
            }
            nint* vbs = stackalloc nint[4];
            uint* strides = stackalloc uint[4];
            uint* offsets = stackalloc uint[4];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 0, 4, vbs, strides, offsets);
            string shape = "";
            string sample = "";
            for(int slot = 0; slot < 4; slot++)
            {
                if(vbs[slot] == 0)
                    continue;
                try
                {
                    BufferDesc d;
                    ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(vbs[slot], 10))(vbs[slot], &d);
                    shape += $" vb{slot}: stride {strides[slot]}, usage {d.Usage};";
                    if(slot == 0 || strides[slot] < 12 || sample.Length > 0)
                        continue;
                    var f = Read(device, ctx, vbs[slot], 8u << 20, out _);
                    if(f == null)
                        continue;
                    int stride = (int)strides[slot] / 4, first = (int)(offsets[slot] / 4) + (int)startInstance * stride;
                    int n = (int)Math.Min(instances, 300u);
                    // where in an instance is a place near the player?
                    int best = -1, bestCount = 0;
                    for(int o = 0; o + 3 <= stride; o++)
                    {
                        int near = 0;
                        for(int i = 0; i < n; i++)
                        {
                            int at = first + i * stride + o;
                            if(at + 2 >= f.Length)
                                break;
                            if(MathF.Abs(f[at] - _player.X) < 150f && MathF.Abs(f[at + 1] - _player.Y) < 25f && MathF.Abs(f[at + 2] - _player.Z) < 150f
                                && (MathF.Abs(f[at]) > 2f || MathF.Abs(f[at + 2]) > 2f))
                                near++;
                        }
                        if(near > bestCount)
                        {
                            bestCount = near;
                            best = o;
                        }
                    }
                    sample = $" vb{slot}: places near the player at float {best} in {bestCount} of {n};";
                    for(int i = 0; i < 2; i++)
                    {
                        sample += " [";
                        for(int k = 0; k < stride && first + i * stride + k < f.Length; k++)
                            sample += F(f[first + i * stride + k]) + " ";
                        sample += "]";
                    }
                }
                finally
                {
                    Release(vbs[slot]);
                }
            }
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
            string kind = $"{targets} targets;{shape}";
            // the grass-like ones (slot 1 isn't a matrix list, and a third vertex buffer of 4 bytes an instance):
            // everything the vertex shader is given, for the first few
            if(_slot1Bytes == 64 && vbs[2] != 0 && strides[2] == 4 && targets >= 4 && _dumped < 4)
            {
                _dumped++;
                var dump = new StringBuilder($"  grass-like draw: {count} indices x {instances} (first instance {startInstance}), {targets} targets\n");
                nint* all = stackalloc nint[14];
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 0, 14, all);
                for(int slot = 0; slot < 14; slot++)
                {
                    if(all[slot] == 0)
                        continue;
                    var f = Read(device, ctx, all[slot], 8192, out var cd);
                    Release(all[slot]);
                    dump.Append($"    vs cb {slot} ({cd.ByteWidth} bytes, usage {cd.Usage}):");
                    for(int i = 0; f != null && i < Math.Min(f.Length, 64); i++)
                    {
                        if(i % 16 == 0)
                            dump.Append("\n      ");
                        dump.Append(F(f[i])).Append(' ');
                    }
                    dump.Append('\n');
                }
                for(int slot = 1; slot < 3; slot++)
                {
                    nint again = 0;
                    uint st = 0, of = 0;
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, (uint)slot, 1, &again, &st, &of);
                    if(again == 0)
                        continue;
                    var f = Read(device, ctx, again, 16u << 20, out var vd);
                    Release(again);
                    dump.Append($"    vb{slot} ({vd.ByteWidth} bytes, stride {st}, offset {of}), from the first instance, as hex words:\n      ");
                    int first = (int)(of / 4) + (slot == 2 ? (int)startInstance : 0) * (int)(st / 4);
                    for(int i = 0; f != null && i < 40 && first + i < f.Length; i++)
                        dump.Append(BitConverter.SingleToUInt32Bits(f[first + i]).ToString("X8")).Append(' ');
                    dump.Append('\n');
                }
                lock(Hits)
                    Dumps.Append(dump);
            }
            lock(Hits)
            {
                InstanceKinds.TryGetValue(kind, out var had);
                InstanceKinds[kind] = (had.Count + 1, had.First ?? $"{count} indices x {instances}; {matrix};{sample}");
            }
        }
        catch
        {
        }
    }

    public static void Start(float tile)
    {
        _instances = false;
        _tile = tile > 1f ? tile : 128f;
        _draws = _read = _frames = _dumped = 0;
        Seen.Clear();
        _watching = false;
        var plates = new List<(float, float)>();
        try
        {
            nint terrain = WorldScale.FindTerrain();
            if(terrain != 0)
            {
                uint count = *(uint*)(terrain + 0xA4);
                nint* list = *(nint**)(terrain + 0xB0);
                for(int i = 0; list != null && i < Math.Min(count, 512u); i++)
                {
                    nint plate = list[i];
                    if(plate == 0)
                        continue;
                    short tx = *(short*)(plate + 0x18), tz = *(short*)(plate + 0x1A);
                    ushort width = *(ushort*)(plate + 0x38);
                    plates.Add((width * (tx + 0.5f), width * (tz + 0.5f)));
                }
            }
        }
        catch
        {
        }
        _plates = plates.ToArray();
        // The same places as the camera sees them (the world x view matrix's move), and after its lens (world x view
        // x projection): in case the game hands the shader those instead of the world place.
        var seen = new List<(string, float[])>();
        try
        {
            var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
            if(cm != null && cm->CurrentCamera != null && cm->CurrentCamera->RenderCamera != null)
            {
                nint rc = (nint)cm->CurrentCamera->RenderCamera;
                var view = *(System.Numerics.Matrix4x4*)(rc + 0x10);
                var proj = *(System.Numerics.Matrix4x4*)(rc + 0x1A0);
                var proj2 = *(System.Numerics.Matrix4x4*)(rc + 0x50);
                foreach(var (x, z) in _plates)
                {
                    var w = new System.Numerics.Vector4(x, 0f, z, 1f);
                    var v = System.Numerics.Vector4.Transform(w, view);
                    seen.Add(("view", [v.X, v.Y, v.Z]));
                    var origin = *(System.Numerics.Vector3*)(rc + 0x90);
                    seen.Add(("world - camera", [x - origin.X, -origin.Y, z - origin.Z]));
                    var c = System.Numerics.Vector4.Transform(v, proj);
                    seen.Add(("view x proj", [c.X, c.Y, c.Z, c.W]));
                    c = System.Numerics.Vector4.Transform(v, proj2);
                    seen.Add(("view x proj2", [c.X, c.Y, c.Z, c.W]));
                }
            }
        }
        catch
        {
        }
        _seen = seen.ToArray();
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
        // one whole frame: from this call to the next
        if(++_frames == 1)
        {
            _watching = true;
            return;
        }
        _watching = false;
        Active = false;
        EffectRenderer.WatchDraws(false);
        var sb = new StringBuilder();
        if(_instances)
        {
            lock(Hits)
            {
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"  {_draws} instanced draws in a frame; player at ({_player.X:0.#} {_player.Y:0.#} {_player.Z:0.#})\n"));
                foreach(var (k, v) in InstanceKinds)
                    sb.Append($"  {v.Count} x {k}\n      first: {v.First}\n");
                sb.Append(Dumps);
            }
            _instances = false;
            Result = sb.ToString();
            Ready = true;
            return;
        }
        lock(Hits)
        {
            sb.Append($"  {_seen.Length} camera-side places; {_plates.Length} terrain plates (first at {(_plates.Length > 0 ? _plates[0].ToString() : "-")}); {_draws} draws watched, {_read} buffers read, {Hits.Count} with a plate's place in them\n");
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

    // A plate's x followed (1, 2 or 8 floats on) by its z.
    private static int Find(ReadOnlySpan<float> f, out float tx, out float tz, out int gap)
    {
        var plates = _plates;
        for(int at = 0; at + 1 < f.Length; at++)
        {
            float v = f[at];
            if(v == 0f || MathF.Abs(v) < 32f)
                continue;
            foreach(var (px, pz) in plates)
            {
                if(v != px)
                    continue;
                foreach(int g in stackGaps)
                    if(at + g < f.Length && f[at + g] == pz)
                    {
                        tx = px;
                        tz = pz;
                        gap = g;
                        return at;
                    }
            }
        }
        tx = tz = 0f;
        gap = 0;
        return -1;
    }

    private static readonly int[] stackGaps = [2, 8, 1];
    private static (string Name, float[] V)[] _seen = [];

    private static bool Near(float a, float b) => MathF.Abs(a - b) <= 0.02f + 2e-3f * MathF.Abs(b);

    // A plate's place as the camera sees it: its numbers in a row, or one in each row of a matrix (4 floats apart).
    private static int FindSeen(ReadOnlySpan<float> f, out string name, out int gap)
    {
        var seen = _seen;
        for(int at = 0; at < f.Length; at++)
        {
            float v = f[at];
            if(!float.IsFinite(v) || MathF.Abs(v) < 1f)
                continue;
            foreach(var (n, want) in seen)
            {
                if(!Near(v, want[0]))
                    continue;
                foreach(int g in SeenGaps)
                {
                    bool all = at + g * (want.Length - 1) < f.Length;
                    for(int k = 1; all && k < want.Length; k++)
                        all = Near(f[at + g * k], want[k]);
                    if(all)
                    {
                        name = n;
                        gap = g;
                        return at;
                    }
                }
            }
        }
        name = "";
        gap = 0;
        return -1;
    }

    private static readonly int[] SeenGaps = [1, 4];

    /// <summary>From the draw hooks, before the game's draw.</summary>
    public static void OnDraw(nint ctx, uint count, bool instanced)
    {
        if(!Active || !_watching || _plates.Length == 0 || _instances)
            return;
        int draw = _draws++;
        try
        {
            var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
            nint device = (nint)kernel->D3D11Forwarder;
            // vertex shader constant buffers
            nint* cbs = stackalloc nint[14];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 0, 14, cbs);
            for(int slot = 0; slot < 14; slot++)
            {
                if(cbs[slot] == 0)
                    continue;
                try
                {
                    Look(device, ctx, cbs[slot], "vs cb", slot, draw, count, instanced, false);
                }
                finally
                {
                    Release(cbs[slot]);
                }
            }
            // vertex buffers past the first (per-instance data), each looked at once
            nint* vbs = stackalloc nint[4];
            uint* strides = stackalloc uint[4];
            uint* offsets = stackalloc uint[4];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 0, 4, vbs, strides, offsets);
            for(int slot = 0; slot < 4; slot++)
            {
                if(vbs[slot] == 0)
                    continue;
                try
                {
                    if(slot > 0)
                        Look(device, ctx, vbs[slot], $"vertex buffer (stride {strides[slot]})", slot, draw, count, instanced, true);
                }
                finally
                {
                    Release(vbs[slot]);
                }
            }
            // buffers the vertex shader reads as resources, each looked at once
            nint* srvs = stackalloc nint[8];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 84))(ctx, 0, 8, srvs);
            for(int slot = 0; slot < 8; slot++)
            {
                if(srvs[slot] == 0)
                    continue;
                try
                {
                    nint res = 0;
                    ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(srvs[slot], 7))(srvs[slot], &res);
                    if(res != 0)
                    {
                        int dim = 0;
                        ((delegate* unmanaged[Stdcall]<nint, int*, void>)V(res, 7))(res, &dim);
                        if(dim == 1)
                            Look(device, ctx, res, "vs resource buffer", slot, draw, count, instanced, true);
                        Release(res);
                    }
                }
                finally
                {
                    Release(srvs[slot]);
                }
            }
        }
        catch
        {
        }
    }

    private static void Look(nint device, nint ctx, nint buffer, string what, int slot, int draw, uint count, bool instanced, bool once)
    {
        if(once)
            lock(Seen)
                if(!Seen.Add(buffer))
                    return;
        BufferDesc d;
        ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(buffer, 10))(buffer, &d);
        if(d.ByteWidth < 12 || d.ByteWidth > (once ? 4u << 20 : 16384u))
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
                int at = Find(f, out float tx, out float tz, out int gap);
                if(at < 0 && !once)
                {
                    at = FindSeen(f, out var seenName, out gap);
                    if(at >= 0)
                        what += " [" + seenName + "]";
                }
                if(at < 0)
                    return;
                // which pass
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
                string kind = $"{what} slot {slot}, {d.ByteWidth} bytes (usage {d.Usage}, bind {d.BindFlags}), x at byte {at * 4} and z {gap} floats on, {targets} targets{(dsv != 0 ? " + depth" : "")}, {(instanced ? "instanced" : "plain")}";
                lock(Hits)
                {
                    Kinds[kind] = Kinds.TryGetValue(kind, out int had) ? had + 1 : 1;
                    if(Hits.Count < 400)
                        Hits.Add(string.Create(CultureInfo.InvariantCulture, $"draw {draw}: {what} slot {slot} byte {at * 4}, plate ({tx:0.#}, {tz:0.#}), {count} indices, buffer 0x{buffer:X}, {targets} targets"));
                    if(_dumped < 4)
                    {
                        _dumped++;
                        Dumps.Append($"  {what} of draw {draw}, slot {slot} ({d.ByteWidth} bytes), from 16 floats before the place:\n");
                        int from = Math.Max(0, (at - 16) & ~3);
                        for(int i = from; i < Math.Min(n, from + 96); i++)
                        {
                            if((i - from) % 8 == 0)
                                Dumps.Append(i == from ? "    " : "\n    ");
                            Dumps.Append(f[i].ToString("0.####", CultureInfo.InvariantCulture)).Append(' ');
                        }
                        Dumps.Append('\n');
                    }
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
