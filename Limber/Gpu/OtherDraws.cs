using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Hooking;

namespace Limber.Gpu;

/// <summary>
/// Research for world scale: the game's draws that Limber doesn't normally watch (Draw, DrawInstanced and the two
/// "indirect" ones), for one frame: how many of each, and for the first few of each kind, what the vertex shader is
/// given. Looking for how the grass is drawn. Research console: "drawscan".
/// </summary>
public static unsafe class OtherDraws
{
    private delegate void DrawDelegate(nint ctx, uint count, uint start);
    private delegate void DrawInstancedDelegate(nint ctx, uint count, uint instances, uint start, uint startInstance);
    private delegate void IndirectDelegate(nint ctx, nint args, uint offset);

    private static Hook<DrawDelegate>? _draw;
    private static Hook<DrawInstancedDelegate>? _drawInstanced;
    private static Hook<IndirectDelegate>? _indexedIndirect, _instancedIndirect;
    private static bool _tried;

    public static volatile bool Active, Ready;
    public static volatile string Result = "";
    private static volatile bool _watching;
    private static int _frames;
    private static readonly int[] Counts = new int[6];
    private static readonly int[] Dumped = new int[6];
    private static readonly Dictionary<string, int> Kinds = new();
    private static readonly StringBuilder Dumps = new();
    private static readonly string[] Names = ["Draw", "DrawInstanced", "DrawIndexedInstancedIndirect", "DrawInstancedIndirect", "DrawIndexed", "DrawIndexedInstanced"];

    private static nint V(nint obj, int index) => ((nint*)*(nint*)obj)[index];

    private static void Release(nint obj)
    {
        if(obj != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(obj, 2))(obj);
    }

    public static void Start()
    {
        Ready = false;
        Result = "";
        _frames = 0;
        _watching = false;
        lock(Kinds)
        {
            Array.Clear(Counts);
            Array.Clear(Dumped);
            Kinds.Clear();
            Dumps.Clear();
        }
        if(!_tried)
        {
            _tried = true;
            try
            {
                var d = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
                nint c = d == null ? 0 : (nint)d->D3D11DeviceContext;
                if(c != 0)
                {
                    _draw = Plugin.GameInterop.HookFromAddress<DrawDelegate>(V(c, 13), DrawDetour);
                    _drawInstanced = Plugin.GameInterop.HookFromAddress<DrawInstancedDelegate>(V(c, 21), DrawInstancedDetour);
                    _indexedIndirect = Plugin.GameInterop.HookFromAddress<IndirectDelegate>(V(c, 39), IndexedIndirectDetour);
                    _instancedIndirect = Plugin.GameInterop.HookFromAddress<IndirectDelegate>(V(c, 40), InstancedIndirectDetour);
                }
            }
            catch(Exception e)
            {
                Result = "  couldn't watch those draws: " + e.Message;
            }
        }
        _draw?.Enable();
        _drawInstanced?.Enable();
        _indexedIndirect?.Enable();
        _instancedIndirect?.Enable();
        EffectRenderer.WatchDraws(true);
        Active = true;
    }

    private static void Disable()
    {
        try
        {
            _draw?.Disable();
            _drawInstanced?.Disable();
            _indexedIndirect?.Disable();
            _instancedIndirect?.Disable();
        }
        catch
        {
        }
    }

    public static void Dispose()
    {
        Active = false;
        Disable();
        _draw?.Dispose();
        _drawInstanced?.Dispose();
        _indexedIndirect?.Dispose();
        _instancedIndirect?.Dispose();
        _draw = null;
        _drawInstanced = null;
        _indexedIndirect = _instancedIndirect = null;
    }

    /// <summary>Once a frame (the console's): one whole frame watched, then the report.</summary>
    public static void Frame()
    {
        if(!Active)
            return;
        if(++_frames == 1)
        {
            _watching = true;
            return;
        }
        _watching = false;
        Active = false;
        Disable();
        EffectRenderer.WatchDraws(false);
        var sb = new StringBuilder(Result);
        lock(Kinds)
        {
            for(int i = 0; i < 6; i++)
                sb.Append($"  {Counts[i]} x {Names[i]}\n");
            foreach(var (k, n) in Kinds)
                sb.Append($"    {n} x {k}\n");
            sb.Append(Dumps);
        }
        Result = sb.ToString();
        Ready = true;
    }

    private static void DrawDetour(nint ctx, uint count, uint start)
    {
        Note(ctx, 0, $"{count} vertices");
        _draw!.Original(ctx, count, start);
    }

    private static void DrawInstancedDetour(nint ctx, uint count, uint instances, uint start, uint startInstance)
    {
        Note(ctx, 1, $"{count} vertices x {instances}");
        _drawInstanced!.Original(ctx, count, instances, start, startInstance);
    }

    private static void IndexedIndirectDetour(nint ctx, nint args, uint offset)
    {
        Note(ctx, 2, $"arguments at {offset}");
        _indexedIndirect!.Original(ctx, args, offset);
    }

    private static void InstancedIndirectDetour(nint ctx, nint args, uint offset)
    {
        Note(ctx, 3, $"arguments at {offset}");
        _instancedIndirect!.Original(ctx, args, offset);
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

    /// <summary>From Limber's own draw hooks (DrawIndexed: 4, DrawIndexedInstanced: 5), before the draw.</summary>
    public static void NoteIndexed(nint ctx, bool instanced, uint count, uint instances)
    {
        if(Active && _watching)
            Note(ctx, instanced ? 5 : 4, instanced ? $"{count} indices x {instances}" : $"{count} indices");
    }

    private static void Note(nint ctx, int which, string what)
    {
        if(!Active || !_watching)
            return;
        try
        {
            // which pass, and what's bound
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
            nint* vbs = stackalloc nint[4];
            uint* strides = stackalloc uint[4];
            uint* offsets = stackalloc uint[4];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 0, 4, vbs, strides, offsets);
            string shape = "";
            for(int i = 0; i < 4; i++)
                if(vbs[i] != 0)
                {
                    shape += $" vb{i} stride {strides[i]};";
                    Release(vbs[i]);
                }
            nint* cbs = stackalloc nint[14];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 0, 14, cbs);
            string buffers = "";
            bool dump;
            string kind;
            for(int i = 0; i < 14; i++)
                if(cbs[i] != 0)
                {
                    BufferDesc d;
                    ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(cbs[i], 10))(cbs[i], &d);
                    buffers += $" cb{i} {d.ByteWidth};";
                }
            // (the two Limber already watches: only the world's own pictures, or the list is endless)
            if(which >= 4 && (targets < 4 || dsv == 0))
            {
                for(int i = 0; i < 14; i++)
                    Release(cbs[i]);
                return;
            }
            kind = $"{Names[which]}, {targets} targets{(dsv != 0 ? " + depth" : "")};{shape}{buffers}";
            lock(Kinds)
            {
                Counts[which]++;
                bool seen = Kinds.TryGetValue(kind, out int had);
                Kinds[kind] = had + 1;
                // the first of each kind drawn into several targets with depth (the world's pictures), a few in all
                dump = !seen && targets >= (which >= 4 ? 4 : 2) && dsv != 0 && Dumped[which]++ < (which >= 4 ? 40 : 6);
            }
            if(dump)
            {
                var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
                nint device = (nint)kernel->D3D11Forwarder;
                var sb = new StringBuilder($"  {kind}: {what}\n");
                for(int i = 0; i < 14; i++)
                {
                    if(cbs[i] == 0)
                        continue;
                    var f = Read(device, ctx, cbs[i], 16384, out var d);
                    if(f == null || i == 0)
                        continue;
                    sb.Append($"    vs cb {i} ({d.ByteWidth} bytes):");
                    for(int k = 0; k < Math.Min(f.Length, 32); k++)
                    {
                        if(k % 16 == 0)
                            sb.Append("\n      ");
                        sb.Append(f[k].ToString("0.###", CultureInfo.InvariantCulture)).Append(' ');
                    }
                    sb.Append('\n');
                }
                lock(Kinds)
                    Dumps.Append(sb);
            }
            for(int i = 0; i < 14; i++)
                Release(cbs[i]);
        }
        catch
        {
        }
    }
}
