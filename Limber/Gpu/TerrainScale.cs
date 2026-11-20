using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Limber.Gpu;

/// <summary>
/// World scale for the terrain. The terrain's plates have no place or size of their own to change (only a square on
/// a grid), so this works where they're drawn: each plate's draw gets a "world x view" matrix (3 rows of 4, in a small
/// dynamic constant buffer on the vertex shader's slot 1 or 2), which is rewritten just before the draw as if the
/// plate had been scaled about the pivot.
///
/// A terrain draw is known by its matrix: the camera's own turn (a plate isn't turned or sized), and a place that
/// comes out on the terrain's grid at height 0 once the camera is taken back out. The buffer is mapped without
/// discarding (Direct3D 11.1), read, checked and rewritten in place; a draw that doesn't check out is left alone, and
/// once rewritten it no longer checks out, so nothing is scaled twice. The game writes it afresh for every frame.
/// Passes drawn from another camera (the shadow maps) don't match and stay as they are.
/// </summary>
public static unsafe class TerrainScale
{
    /// <summary>The scale (1: off) and the point it's about; set by WorldScale.</summary>
    public static volatile float K = 1f;
    public static Vector3 Pivot;
    private static volatile bool _on;
    private static float _tile = 128f;

    // The main camera's last few view matrices (the draws can run a frame or more behind the game).
    private static readonly Matrix4x4[] Views = new Matrix4x4[8];
    private static int _viewAt, _viewCount;
    private static readonly object ViewLock = new();

    // This frame so far / last frame: draws looked at, buffers mapped, maps refused, terrain draws rewritten.
    private static int _looked, _mapped, _refused, _patched;
    public static int LastLooked, LastMapped, LastRefused, LastPatched;
    public static string Error = "";

    public static bool On => _on;

    /// <summary>Framework thread: on with this scale about this point (and the plates' tile width), or off.</summary>
    public static void Set(float k, Vector3 pivot, float tile)
    {
        bool on = MathF.Abs(k - 1f) > 1e-3f && tile > 1f;
        Pivot = pivot;
        K = k;
        if(tile > 1f)
            _tile = tile;
        if(on == _on)
            return;
        _on = on;
        if(on)
            ViewExperiment.EnsureRenderHook();
        EffectRenderer.RefreshHooks();
        if(!on)
            LastLooked = LastMapped = LastRefused = LastPatched = 0;
    }

    /// <summary>The game's render function, before it draws: this frame's camera.</summary>
    public static void OnRender()
    {
        if(!_on)
            return;
        var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(cm == null || cm->CurrentCamera == null || cm->CurrentCamera->RenderCamera == null)
            return;
        var view = *(Matrix4x4*)((nint)cm->CurrentCamera->RenderCamera + 0x10);
        lock(ViewLock)
        {
            Views[_viewAt] = view;
            _viewAt = (_viewAt + 1) % Views.Length;
            if(_viewCount < Views.Length)
                _viewCount++;
        }
        LastLooked = _looked;
        LastMapped = _mapped;
        LastRefused = _refused;
        LastPatched = _patched;
        LastFoliage = _foliage;
        LastOrigin = _origin;
        LastGrass = _grass;
        LastForced = _forced;
        _forced = 0;
        _looked = _mapped = _refused = _patched = _foliage = _origin = _grass = 0;
    }

    public static string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"  terrain scale {(_on ? "on" : "off")} {K:0.###}x about ({Pivot.X:0.#} {Pivot.Y:0.#} {Pivot.Z:0.#}), tile {_tile:0}; last frame: {LastLooked} draws looked at, {LastMapped} buffers read, {LastRefused} couldn't be, {LastPatched} terrain draws rewritten ({LastOrigin} of them drawn in world coordinates), {LastFoliage} foliage batches, {LastGrass} grass patches, {LastForced} plates put on the draw list ({_plateSlots.Length} known); {Error}");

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
        float m = (MathF.Abs(t) - _tile * 0.5f) / _tile;
        return MathF.Abs(m - MathF.Round(m)) < 0.0008f;
    }

    /// <summary>From the draw hooks, before the game's draw.</summary>
    public static void OnDraw(nint ctx)
    {
        if(!_on)
            return;
        _looked++;
        try
        {
            nint* cbs = stackalloc nint[3];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 0, 3, cbs);
            try
            {
                // the pass's camera: the 1024-byte buffer on slot 0 (or 1, in the passes that keep it there)
                nint camera = 0;
                for(int i = 0; i < 2 && camera == 0; i++)
                    if(cbs[i] != 0)
                    {
                        BufferDesc d;
                        ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(cbs[i], 10))(cbs[i], &d);
                        if(d.ByteWidth == 1024 && d.Usage == 2 && (d.CpuAccessFlags & 0x10000) != 0)
                            camera = cbs[i];
                    }
                if(camera == 0)
                    return;
                _haveCamera = false;
                for(int i = 1; i < 3; i++)
                    if(cbs[i] != 0 && cbs[i] != camera)
                        Patch(ctx, cbs[i], camera);
            }
            finally
            {
                for(int i = 0; i < 3; i++)
                    Release(cbs[i]);
            }
        }
        catch(Exception e)
        {
            Error = e.Message;
        }
    }

    // ---- Foliage (grass, flowers, bushes)
    //
    // The game draws these many at a time. Such a draw has a 64-byte settings buffer on the vertex shader's slot 1, a
    // third vertex buffer with one number per plant (which plant it is), and on slot 4 a 4096-byte list with 80 bytes
    // for each plant: its world matrix (3 rows of 4, the place in the fourth column) and 8 more numbers. The matrices
    // are in the world, so they're scaled about the pivot as they are. The list is shared by the draws of one batch
    // (a plant's several meshes): a note in its last 16 bytes (past the 51st plant, unused) says it's been done, with
    // the first plant's place as it was left, so a list the game has written afresh is done again.

    private const uint Done = 0x4C4D4257; // "WBML"
    public static int LastFoliage, LastOrigin;
    private static int _foliage, _origin;

    /// <summary>From the instanced draw hook, before the game's draw.</summary>
    public static void OnInstancedDraw(nint ctx, uint instances)
    {
        // (a plant drawn by itself comes through the plain draw as one "instance", with a 128-byte list)
        if(!_on || instances == 0 || instances > 51)
            return;
        try
        {
            nint vb = 0;
            uint stride = 0, offset = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 2, 1, &vb, &stride, &offset);
            if(vb == 0)
                return;
            Release(vb);
            if(stride != 4)
                return;
            nint* cbs = stackalloc nint[4];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 1, 4, cbs);
            try
            {
                if(cbs[0] == 0 || cbs[3] == 0)
                    return;
                BufferDesc d;
                ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(cbs[0], 10))(cbs[0], &d);
                if(d.ByteWidth != 64)
                    return;
                ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(cbs[3], 10))(cbs[3], &d);
                if((d.ByteWidth != 4096 && d.ByteWidth != 128) || d.Usage != 2 || (d.CpuAccessFlags & 0x10000) == 0)
                    return;
                if(instances * 80 + 16 > d.ByteWidth)
                    return;
                int noteAt = (int)d.ByteWidth / 4 - 4;
                Mapped m;
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, cbs[3], 0, 5, 0, &m);
                if(hr < 0 || m.Data == null)
                {
                    _refused++;
                    return;
                }
                try
                {
                    float* f = (float*)m.Data;
                    uint* note = (uint*)m.Data + noteAt;
                    if(note[0] == Done && note[1] == BitConverter.SingleToUInt32Bits(f[3]) && note[2] == BitConverter.SingleToUInt32Bits(f[11])
                        && note[3] == BitConverter.SingleToUInt32Bits(K))
                        return;
                    float k = K;
                    var pivot = Pivot;
                    for(int i = 0; i < instances; i++)
                    {
                        float* p = f + i * 20;
                        if(!float.IsFinite(p[3]) || !float.IsFinite(p[7]) || !float.IsFinite(p[11]))
                            continue;
                        for(int row = 0; row < 3; row++)
                            for(int col = 0; col < 3; col++)
                                p[row * 4 + col] *= k;
                        p[3] = pivot.X + (p[3] - pivot.X) * k;
                        p[7] = pivot.Y + (p[7] - pivot.Y) * k;
                        p[11] = pivot.Z + (p[11] - pivot.Z) * k;
                    }
                    note[0] = Done;
                    note[1] = BitConverter.SingleToUInt32Bits(f[3]);
                    note[2] = BitConverter.SingleToUInt32Bits(f[11]);
                    note[3] = BitConverter.SingleToUInt32Bits(k);
                    _foliage++;
                }
                finally
                {
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, cbs[3], 0);
                }
            }
            finally
            {
                for(int i = 0; i < 4; i++)
                    Release(cbs[i]);
            }
        }
        catch(Exception e)
        {
            Error = e.Message;
        }
    }

    // ---- Which plates the game draws
    //
    // The game draws only the plates it finds in view, from where they really are: in a shrunken world most of what
    // should be on screen is "out of view" (whole cliffs missing). Its culling leaves, for each view, lists of the
    // object slots found visible, and jobs (CullingManager.ExecuteRenderCallbackJob) then run each listed object's own
    // "draw me". The terrain's plates are on the list of the job of type 0 for the main picture's view (30); each
    // plate's visibility word for that view has bits 24-25 set when it's in the main picture (the low bits are the
    // shadow maps it's in). Here every plate that's missing from that list is added to it, marked as in the picture,
    // for the length of the job: then it's drawn, and scaled like the rest where it is.

    private unsafe delegate long CullJobDelegate(FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager* manager,
        FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager.RenderCallbackJobItem* item);

    private static Dalamud.Hooking.Hook<CullJobDelegate>? _cullHook;
    private static bool _cullTried;
    // The plates' (and water plates') slots in the culling manager's object list.
    private static volatile ushort[] _plateSlots = [];
    private static volatile nint[] _plateOwners = [];
    public static int LastForced;
    private static int _forced;

    /// <summary>Framework thread, while on: the terrain's slots (they change with the zone).</summary>
    public static void SetTerrain(nint terrain)
    {
        var slots = new System.Collections.Generic.List<ushort>();
        var owners = new System.Collections.Generic.List<nint>();
        try
        {
            var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager.Instance();
            if(cm != null && terrain != 0 && cm->Objects != null)
            {
                // (+0xA4 / +0xA8: how many plates / water plates; +0xC8 / +0xD0: their culling handles, each a pointer to
                // its 16-byte slot in the manager's list)
                for(int kind = 0; kind < 2; kind++)
                {
                    uint count = *(uint*)(terrain + (kind == 0 ? 0xA4 : 0xA8));
                    nint* handles = *(nint**)(terrain + (kind == 0 ? 0xC8 : 0xD0));
                    for(int i = 0; handles != null && i < Math.Min(count, 256u); i++)
                    {
                        long slot = (handles[i] - (nint)cm->Objects) / 16;
                        if(handles[i] != 0 && slot >= 0 && slot < 40960)
                        {
                            slots.Add((ushort)slot);
                            owners.Add(*(nint*)(handles[i] + 8));
                        }
                    }
                }
            }
        }
        catch
        {
        }
        _plateOwners = owners.ToArray();
        _plateSlots = slots.ToArray();
        if(_on && !_cullTried)
        {
            _cullTried = true;
            try
            {
                nint at = (nint)FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager.Addresses.ExecuteRenderCallbackJob.Value;
                if(at != 0)
                    _cullHook = Plugin.GameInterop.HookFromAddress<CullJobDelegate>(at, CullJobDetour);
            }
            catch(Exception e)
            {
                Error = "couldn't watch the game's draw lists: " + e.Message;
            }
        }
        try
        {
            if(_on && _cullHook is { IsEnabled: false })
                _cullHook.Enable();
            else if(!_on && _cullHook is { IsEnabled: true })
                _cullHook.Disable();
        }
        catch
        {
        }
    }

    private static long CullJobDetour(FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager* manager,
        FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager.RenderCallbackJobItem* item)
    {
        var plates = _plateSlots;
        // (the main picture's own-callback job; a sane list only)
        if(!_on || plates.Length == 0 || item == null || item->Type != 0 || item->ViewIndex != 30 || item->ViewSlot is < 0 or > 3
            || item->ObjectSlots == null || item->Count > 8192 || manager->Visibility == null)
            return _cullHook!.Original(manager, item);
        ushort* wasSlots = item->ObjectSlots;
        uint wasStart = item->Start, wasCount = item->Count;
        var owners = _plateOwners;
        try
        {
            int count = (int)item->Count;
            ushort* list = stackalloc ushort[count + plates.Length];
            Buffer.MemoryCopy(item->ObjectSlots + item->Start, list, count * 2, count * 2);
            int n = count;
            uint* visibility = manager->Visibility;
            ulong* objects = (ulong*)manager->Objects;
            for(int p = 0; p < plates.Length && p < owners.Length; p++)
            {
                ushort slot = plates[p];
                // (still the same plate's slot? never one the game has given to something else)
                if(objects == null || objects[slot * 2 + 1] != (ulong)owners[p])
                    continue;
                bool listed = false;
                for(int i = 0; i < count && !listed; i++)
                    listed = list[i] == slot;
                if(!listed)
                {
                    list[n++] = slot;
                    _forced++;
                }
                // in the main picture (whatever shadow maps it was found in stay)
                visibility[slot * 4 + item->ViewSlot] |= 0x03000000;
            }
            item->ObjectSlots = list;
            item->Start = 0;
            item->Count = (uint)n;
            return _cullHook!.Original(manager, item);
        }
        finally
        {
            item->ObjectSlots = wasSlots;
            item->Start = wasStart;
            item->Count = wasCount;
        }
    }

    // ---- Grass (the wispy tufts)
    //
    // Drawn a patch at a time, not instanced: blades laid out about the patch's own place (a 16-byte buffer on slot 4),
    // with no matrix of its own at all, straight through the camera's buffer (slot 0, 1024 bytes: view at 0, its
    // inverse at 0x30, view x projection at 0x60, its inverse at 0xA0, all as rows). So for these draws the camera's
    // buffer is swapped for a copy whose matrices have the world's scaling folded in (camera x scale), and put back
    // after. Known by what it's given: vertex buffers of 20 and 8 bytes a vertex, and vertex shader buffers of
    // 1024, 64, 16, 16, 16 and 128 bytes on slots 0 to 5.

    private static nint _grassCb;
    private static nint _grassWas;
    public static int LastGrass;
    private static int _grass;

    /// <summary>From the plain draw hook, before the game's draw. True: call <see cref="EndGrass"/> after it.</summary>
    public static bool BeginGrass(nint ctx)
    {
        if(!_on)
            return false;
        try
        {
            nint* vbs = stackalloc nint[2];
            uint* strides = stackalloc uint[2];
            uint* offsets = stackalloc uint[2];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 0, 2, vbs, strides, offsets);
            Release(vbs[0]);
            Release(vbs[1]);
            if(vbs[0] == 0 || vbs[1] == 0 || strides[0] != 20 || strides[1] != 8)
                return false;
            nint* cbs = stackalloc nint[6];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 72))(ctx, 0, 6, cbs);
            bool ok = true;
            uint* want = stackalloc uint[6] { 1024, 64, 16, 16, 16, 128 };
            for(int i = 0; i < 6 && ok; i++)
            {
                if(cbs[i] == 0)
                {
                    ok = false;
                    break;
                }
                BufferDesc d;
                ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(cbs[i], 10))(cbs[i], &d);
                ok = d.ByteWidth == want[i] && (i != 0 || (d.Usage == 2 && (d.CpuAccessFlags & 0x10000) != 0));
            }
            for(int i = 1; i < 6; i++)
                Release(cbs[i]);
            if(!ok)
            {
                Release(cbs[0]);
                return false;
            }
            // the camera's buffer as it is (read in place), with the scaling folded in, into Limber's own
            float* c = stackalloc float[256];
            Mapped m;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, cbs[0], 0, 5, 0, &m);
            if(hr < 0 || m.Data == null)
            {
                _refused++;
                Release(cbs[0]);
                return false;
            }
            Buffer.MemoryCopy(m.Data, c, 1024, 1024);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, cbs[0], 0);
            float k = K;
            var p = Pivot;
            var shift = p * (1f - k);          // scale about the pivot: x -> k x + shift
            var back = p * (1f - 1f / k);      // and back: x -> x / k + back
            // view (3 rows of 4) at 0 and again at 0x1A0: rows times the scaling
            for(int which = 0; which < 2; which++)
                for(int row = 0; row < 3; row++)
                {
                    float* r = c + (which == 0 ? 0 : 0x1A0 / 4) + row * 4;
                    r[3] += r[0] * shift.X + r[1] * shift.Y + r[2] * shift.Z;
                    r[0] *= k;
                    r[1] *= k;
                    r[2] *= k;
                }
            // view x projection (4 rows of 4) at 0x60
            for(int row = 0; row < 4; row++)
            {
                float* r = c + 0x60 / 4 + row * 4;
                r[3] += r[0] * shift.X + r[1] * shift.Y + r[2] * shift.Z;
                r[0] *= k;
                r[1] *= k;
                r[2] *= k;
            }
            // the view's inverse (3 rows of 4) at 0x30: the scaling's inverse times the rows
            for(int row = 0; row < 3; row++)
            {
                float* r = c + 0x30 / 4 + row * 4;
                float b = row == 0 ? back.X : row == 1 ? back.Y : back.Z;
                r[0] /= k;
                r[1] /= k;
                r[2] /= k;
                r[3] = r[3] / k + b;
            }
            // the inverse of view x projection (4 rows of 4) at 0xA0: rows 0-2 = row / k + back * row 3
            float* last = c + 0xA0 / 4 + 12;
            for(int row = 0; row < 3; row++)
            {
                float* r = c + 0xA0 / 4 + row * 4;
                float b = row == 0 ? back.X : row == 1 ? back.Y : back.Z;
                for(int col = 0; col < 4; col++)
                    r[col] = r[col] / k + b * last[col];
            }
            if(_grassCb == 0)
            {
                var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
                nint device = (nint)kernel->D3D11Forwarder;
                var bd = new BufferDesc { ByteWidth = 1024, Usage = 2, BindFlags = 4, CpuAccessFlags = 0x10000 };
                nint made = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &bd, null, &made);
                if(hr < 0 || made == 0)
                {
                    Error = $"couldn't make the grass's camera buffer ({hr:X8})";
                    Release(cbs[0]);
                    return false;
                }
                _grassCb = made;
            }
            // 4: write, discarding what was there
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, _grassCb, 0, 4, 0, &m);
            if(hr < 0 || m.Data == null)
            {
                Release(cbs[0]);
                return false;
            }
            Buffer.MemoryCopy(c, m.Data, 1024, 1024);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, _grassCb, 0);
            nint ours = _grassCb;
            // VSSetConstantBuffers
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 7))(ctx, 0, 1, &ours);
            _grassWas = cbs[0]; // (kept until EndGrass puts it back)
            _grass++;
            return true;
        }
        catch(Exception e)
        {
            Error = e.Message;
            return false;
        }
    }

    /// <summary>After the game's draw: the camera's own buffer back.</summary>
    public static void EndGrass(nint ctx)
    {
        nint was = _grassWas;
        _grassWas = 0;
        if(was == 0)
            return;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 7))(ctx, 0, 1, &was);
        Release(was);
    }

    /// <summary>Limber's own buffer let go (plugin unload).</summary>
    public static void Dispose()
    {
        _on = false;
        try
        {
            _cullHook?.Disable();
            _cullHook?.Dispose();
        }
        catch
        {
        }
        _cullHook = null;
        Release(_grassCb);
        _grassCb = 0;
    }

    // The camera of the draw being looked at: its view matrix's rows, read from its buffer the first time it's needed.
    [ThreadStatic] private static bool _haveCamera;
    [ThreadStatic] private static float[]? _camera;

    private static bool Camera(nint ctx, nint camera, out float[] rows)
    {
        rows = _camera ??= new float[12];
        if(_haveCamera)
            return true;
        Mapped m;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, camera, 0, 5, 0, &m);
        if(hr < 0 || m.Data == null)
        {
            _refused++;
            return false;
        }
        Marshal.Copy((nint)m.Data, rows, 0, 12);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, camera, 0);
        _haveCamera = true;
        return true;
    }

    private static void Patch(nint ctx, nint buffer, nint camera)
    {
        BufferDesc d;
        ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(buffer, 10))(buffer, &d);
        // (the two kinds seen: 128 and 64 bytes, dynamic, written by the CPU)
        if(d.Usage != 2 || (d.ByteWidth != 128 && d.ByteWidth != 64) || (d.CpuAccessFlags & 0x10000) == 0)
            return;
        Mapped m;
        // 5: write, nothing discarded (what's there stays)
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(ctx, 14))(ctx, buffer, 0, 5, 0, &m);
        if(hr < 0 || m.Data == null)
        {
            _refused++;
            return;
        }
        try
        {
            _mapped++;
            float* f = (float*)m.Data;
            // rows (r00 r01 r02 tx)(r10 r11 r12 ty)(r20 r21 r22 tz): the turn of this pass's own camera (whichever
            // camera that is: the main picture's, or a shadow map's)? Then it's something not turned or sized itself.
            if(!Camera(ctx, camera, out var v))
                return;
            const float e = 2e-4f;
            for(int i = 0; i < 12; i++)
                if((i & 3) != 3 && MathF.Abs(f[i] - v[i]) > e)
                    return;
            // its place in the world: the camera taken back out
            float d0 = f[3] - v[3], d1 = f[7] - v[7], d2 = f[11] - v[11];
            var w = new Vector3(f[0] * d0 + f[4] * d1 + f[8] * d2, f[1] * d0 + f[5] * d1 + f[9] * d2, f[2] * d0 + f[6] * d1 + f[10] * d2);
            // a terrain plate: on the grid, at height 0
            if(MathF.Abs(w.Y) > 0.05f || !OnGrid(w.X) || !OnGrid(w.Z))
                return;
            float k = K;
            var moved = Pivot + (w - Pivot) * k;
            float t0 = f[0] * moved.X + f[1] * moved.Y + f[2] * moved.Z + v[3];
            float t1 = f[4] * moved.X + f[5] * moved.Y + f[6] * moved.Z + v[7];
            float t2 = f[8] * moved.X + f[9] * moved.Y + f[10] * moved.Z + v[11];
            for(int row = 0; row < 3; row++)
                for(int col = 0; col < 3; col++)
                    f[row * 4 + col] *= k;
            f[3] = t0;
            f[7] = t1;
            f[11] = t2;
            _patched++;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(ctx, 15))(ctx, buffer, 0);
        }
    }
}
