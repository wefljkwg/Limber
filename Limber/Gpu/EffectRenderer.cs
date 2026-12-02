using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using Limber.BodyRig;
using Limber.Core;
using Limber.Rig;

namespace Limber.Gpu;

/// <summary>
/// The Shaders page's drawn effects (Limber's own, on any material, skin included): a glow over the surface, a rim
/// light round the edges, an outline, and seeing them through walls.
/// They're made from the game's own draws of the character, not a copy of it: while the game draws the chosen
/// characters' meshes (recognised by the bone matrices it skins them with, which are theirs alone), each of those draws
/// is made once more into a mask of Limber's own, with the very same vertices, skinning, shape keys and visible parts, in
/// the same frame, tested against the game's depth so only what shows is marked. When the frame is done, the mask is
/// turned into the effects over the picture: light and rim on the marked pixels (the surface's direction from the game's
/// depth), the outline round their edge, and the parts hidden behind something (marked with no depth test) for seeing
/// through walls. Direct3D 11 through the device's own tables; every piece of state it changes is put back. Everything
/// stays in this game client.
/// </summary>
public static unsafe partial class EffectRenderer
{
    // ---- Direct3D 11 (by vtable)

    private static nint V(nint obj, int index) => ((nint*)*(nint*)obj)[index];

    private static void Release(nint obj)
    {
        if(obj != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(obj, 2))(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDesc
    {
        public uint ByteWidth, Usage, BindFlags, CpuAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferSrvDesc
    {
        public uint Format, ViewDimension, FirstElement, NumElements, Pad0, Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped
    {
        public void* Data;
        public uint RowPitch, DepthPitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Viewport
    {
        public float X, Y, Width, Height, MinDepth, MaxDepth;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RtBlend
    {
        public int BlendEnable, Src, Dest, Op, SrcAlpha, DestAlpha, OpAlpha;
        public uint WriteMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendDesc
    {
        public int AlphaToCoverage, Independent;
        public RtBlend RT0, RT1, RT2, RT3, RT4, RT5, RT6, RT7;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StencilOp
    {
        public int Fail, DepthFail, Pass, Func;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DepthDesc
    {
        public int DepthEnable, WriteMask, Func, StencilEnable;
        public uint StencilMasks;
        public StencilOp Front, Back;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RasterDesc
    {
        public int Fill, Cull, FrontCcw, DepthBias;
        public float DepthBiasClamp, SlopeScaledDepthBias;
        public int DepthClip, Scissor, Multisample, AntialiasedLine;
    }

    private const uint FormatR32G32F = 16, FormatR8 = 61;
    private const uint BindSrv = 0x8, BindRt = 0x20, BindConstant = 0x4;
    private const uint UsageDefault = 0, UsageDynamic = 2, CpuWrite = 0x10000, MiscStructured = 0x40;

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompile(byte* src, nuint size, byte* name, void* defines, void* include, byte* entry, byte* target, uint flags1, uint flags2, nint* code, nint* errors);

    private static bool _failed;
    private static string _error = "";
    private static nint _vsFull, _psMask, _psXray, _psLight, _psOutline, _psPixel, _cb, _maskCb;
    private static nint _sceneCopy, _sceneCopySrv, _psMaterial, _fxBuf, _fxSrv;
    private static int _fxCap;
    private static uint _sceneW, _sceneH, _sceneFormat;
    private static nint _blendAdd, _blendSolid, _blendWrite, _depthOff, _depthEqual, _rasterNone;
    private static nint _looksBuf, _looksSrv;
    private static int _looksCap;
    private static nint _maskA, _maskARtv, _maskASrv, _maskB, _maskBRtv, _maskBSrv;
    private static nint _ownDepth, _ownDsv, _depthOwn, _depthOwnR, _blendNoColour, _psSlime, _blendAlpha;
    private static bool _reversed;
    private static volatile bool[] _hidden = [];
    private static uint _maskW, _maskH;
    private static nint _srvClass;

    /// <summary>Why it isn't drawing (empty when it's fine).</summary>
    public static string Error => _error;

    /// <summary>How many of the game's draws were marked last frame (for the page).</summary>
    public static int Drawn { get; private set; }

    /// <summary>How many of the game's views were found for the chosen characters' bone matrices (for the page).</summary>
    public static int Views { get; private set; }

    public static void Retry()
    {
        _failed = false;
        _error = "";
    }

    public static void Dispose()
    {
        _map = new();
        // (off first, then wait for the render thread to be out of them, and only then taken away)
        try
        {
            if(_drawIndexed is { IsEnabled: true })
                _drawIndexed.Disable();
            if(_drawIndexedInstanced is { IsEnabled: true })
                _drawIndexedInstanced.Disable();
            if(_setTargets is { IsEnabled: true })
                _setTargets.Disable();
            if(_setTargetsUav is { IsEnabled: true })
                _setTargetsUav.Disable();
        }
        catch
        {
        }
        var waited = System.Diagnostics.Stopwatch.StartNew();
        int quiet = 0;
        while(waited.ElapsedMilliseconds < 3000 && quiet < 3)
        {
            quiet = System.Threading.Volatile.Read(ref _inDetour) == 0 ? quiet + 1 : 0;
            System.Threading.Thread.Sleep(2);
        }
        _drawIndexed?.Dispose();
        _drawIndexedInstanced?.Dispose();
        _setTargets?.Dispose();
        _setTargetsUav?.Dispose();
        if(System.Threading.Volatile.Read(ref _inDetour) == 0)
        {
            _drawIndexed = null;
            _drawIndexedInstanced = null;
            _setTargets = null;
            _setTargetsUav = null;
        }
        VolDispose();
        Release(_psPixel);
        Release(_psMaterial);
        Release(_fxSrv);
        Release(_fxBuf);
        _psMaterial = _fxSrv = _fxBuf = 0;
        _fxCap = 0;
        Release(_sceneCopySrv);
        Release(_sceneCopy);
        _psPixel = _sceneCopySrv = _sceneCopy = 0;
        _sceneW = _sceneH = _sceneFormat = 0;
        Release(_ownDsv);
        Release(_ownDepth);
        Release(_depthOwn);
        Release(_depthOwnR);
        Release(_blendNoColour);
        Release(_psSlime);
        Release(_blendAlpha);
        _ownDsv = _ownDepth = _depthOwn = _depthOwnR = _blendNoColour = _psSlime = _blendAlpha = 0;
        foreach(var o in new[] { _vsFull, _psMask, _psXray, _psLight, _psOutline, _cb, _maskCb, _blendAdd, _blendSolid, _blendWrite, _depthOff, _depthEqual, _rasterNone,
                     _looksSrv, _looksBuf, _maskARtv, _maskASrv, _maskA, _maskBRtv, _maskBSrv, _maskB })
            Release(o);
        _vsFull = _psMask = _psXray = _psLight = _psOutline = _cb = _maskCb = 0;
        _blendAdd = _blendSolid = _blendWrite = _depthOff = _depthEqual = _rasterNone = 0;
        _looksSrv = _looksBuf = 0;
        _looksCap = 0;
        _maskA = _maskARtv = _maskASrv = _maskB = _maskBRtv = _maskBSrv = 0;
        _maskW = _maskH = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LookGpu
    {
        public Vector4 Light;    // rgb, strength
        public Vector4 Rim;      // rgb, strength
        public Vector4 Outline;  // rgb, width (pixels)
        public Vector4 Misc;     // rim tightness, pulse (per second), see through walls, 0
        public Vector4 Extra;    // pixelate (block size, pixels), Game Boy colours, first material effect, how many
        public Vector4 Origin;   // the character's position (patterns stay on them as they move); w: roundness (metres)
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FxGpu
    {
        public Vector4 Head;     // kind, strength, speed, 0
        public Vector4 A, B, P;  // colours (rgb, opacity), settings 1-4
        public Vector4 Q;        // settings 5-8
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public Matrix4x4 ViewProj, InvViewProj;
        public Vector4 Cam;      // camera position, time
        public Vector4 Screen;   // w, h, 1/w, 1/h (the picture)
        public Vector4 Mask;     // the depth's drawn size (w, h), widest outline (pixels), pixelate block (pixels)
        public Vector4 Right, Up; // the camera's (Up.w: 1 when depth runs far to near, 0 to 1 is far to near)
    }

    private const string Hlsl = @"
cbuffer C : register(b0)
{
    row_major float4x4 VP; row_major float4x4 IVP;
    float4 Cam; float4 Screen; float4 Mask; float4 Right; float4 Up;
};
cbuffer M : register(b1) { float4 Id; };
struct Look { float4 Light; float4 Rim; float4 Outline; float4 Misc; float4 Extra; float4 Origin; };
Texture2D<float2> MaskA : register(t0);
Texture2D<float> MaskB : register(t1);
Texture2D<float> SceneDepth : register(t2);
StructuredBuffer<Look> Looks : register(t3);
Texture2D<float4> SceneColor : register(t4);

// ---- Marking (drawn with the game's own vertex shader, straight after its own draw)
float4 PsMask(float4 pos : SV_Position) : SV_Target0 { return float4(Id.x, pos.z, 0, 0); }
float4 PsXray(float4 pos : SV_Position) : SV_Target0 { return float4(Id.x / 255.0, 0, 0, 0); }

// ---- Over the picture
float4 VsFull(uint vid : SV_VertexID) : SV_Position
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

int2 MaskPixel(float2 uv) { return int2(clamp(uv * Mask.xy, 0, Mask.xy - 1)); }

// The look marked at this pixel and still on top (nothing the game drew later covers it); -1 none.
int VisibleLook(int2 p)
{
    float2 a = MaskA.Load(int3(p, 0));
    int look = (int)round(a.x) - 1;
    if (look < 0) return -1;
    float d = SceneDepth.Load(int3(p, 0));
    // (hidden only where the game drew something nearer: with the body hidden, the scene behind it doesn't count)
    float tol = 2e-6 + abs(a.y) * 2e-4;
    bool covered = Up.w > 0.5 ? d > a.y + tol : d < a.y - tol;
    return covered ? -1 : look;
}

// The character's own depth where it's marked (exact, and there even with its body hidden), else the scene's.
float DepthAt(int2 p)
{
    float2 a = MaskA.Load(int3(p, 0));
    return a.x > 0.5 ? a.y : SceneDepth.Load(int3(p, 0));
}

float3 WorldAt(int2 p)
{
    p = clamp(p, 0, (int2)Mask.xy - 1);
    float2 uv = (p + 0.5) / Mask.xy;
    float d = DepthAt(p);
    float4 w = mul(float4(uv.x * 2 - 1, 1 - uv.y * 2, d, 1), IVP);
    return w.xyz / w.w;
}

// Which way the surface faces at a pixel, from the depth. One pixel each way (the smaller step, so edges don't smear)
// shows every triangle flat: the body looked polygonal under anything shaded by it. With roundness (a distance, metres)
// it's also measured across that far, on two rings and two pairs of directions, so the facets average out into the
// curve; points off this look, or far from this one in depth (another part in front or behind), are left out.
float3 SurfaceNormal(int2 p, float3 c0, float3 v, float roundness, int look)
{
    float3 xl = c0 - WorldAt(p - int2(1, 0)), xr = WorldAt(p + int2(1, 0)) - c0;
    float3 yu = c0 - WorldAt(p - int2(0, 1)), yd = WorldAt(p + int2(0, 1)) - c0;
    float3 dx = dot(xl, xl) < dot(xr, xr) ? xl : xr;
    float3 dy = dot(yu, yu) < dot(yd, yd) ? yu : yd;
    float3 n = normalize(cross(dx, dy));
    if (dot(n, v) < 0) n = -n;
    if (roundness <= 0) return n;
    float pix = max(sqrt(min(dot(dx, dx), dot(dy, dy))), 1e-5);
    float r = clamp(roundness / pix, 1.5, 48);
    float reach = roundness * 2.5 + pix * 3;
    float3 acc = n * 0.25;
    [unroll] for (int ring = 0; ring < 2; ring++)
        [unroll] for (int rot = 0; rot < 2; rot++)
        {
            float s = ring == 0 ? 0.5 : 1;
            float2 a = rot == 0 ? float2(1, 0) : float2(0.7071, 0.7071);
            float2 b = rot == 0 ? float2(0, 1) : float2(-0.7071, 0.7071);
            int2 oa = (int2)round(a * r * s), ob = (int2)round(b * r * s);
            float3 wa = WorldAt(p + oa), wma = WorldAt(p - oa), wb = WorldAt(p + ob), wmb = WorldAt(p - ob);
            bool ga = VisibleLook(p + oa) == look && length(wa - c0) < reach;
            bool gma = VisibleLook(p - oa) == look && length(wma - c0) < reach;
            bool gb = VisibleLook(p + ob) == look && length(wb - c0) < reach;
            bool gmb = VisibleLook(p - ob) == look && length(wmb - c0) < reach;
            float3 ex = ga && gma ? wa - wma : ga ? wa - c0 : gma ? c0 - wma : float3(0, 0, 0);
            float3 ey = gb && gmb ? wb - wmb : gb ? wb - c0 : gmb ? c0 - wmb : float3(0, 0, 0);
            if (dot(ex, ex) > 0 && dot(ey, ey) > 0)
            {
                float3 m = normalize(cross(ex, ey));
                if (dot(m, v) < 0) m = -m;
                acc += m * s;
            }
        }
    return normalize(acc);
}

float4 PsLight(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * Screen.zw;
    int2 p = MaskPixel(uv);
    int look = VisibleLook(p);
    float3 c = 0;
    if (look >= 0)
    {
        Look L = Looks[look];
        float pulse = L.Misc.y > 0 ? 0.6 + 0.4 * sin(Cam.w * L.Misc.y * 6.2831853) : 1;
        float rim = 0;
        if (L.Rim.w > 0)
        {
            // the surface's direction, from the depth (the smaller step each way, so edges don't smear)
            float3 c0 = WorldAt(p);
            float3 v = normalize(Cam.xyz - c0);
            float3 n = SurfaceNormal(p, c0, v, L.Origin.w, look);
            float facing = saturate(abs(dot(n, v)));
            rim = pow(saturate(1 - facing), max(L.Misc.x, 0.5));
        }
        c = (L.Light.rgb * L.Light.w * 0.5 + L.Rim.rgb * L.Rim.w * rim) * pulse;
    }
    else
    {
        // hidden behind something: a ghostly silhouette for the looks that see through walls
        int x = (int)round(MaskB.Load(int3(p, 0)) * 255) - 1;
        if (x >= 0)
        {
            Look L = Looks[x];
            if (L.Misc.z > 0.5)
            {
                float pulse = L.Misc.y > 0 ? 0.6 + 0.4 * sin(Cam.w * L.Misc.y * 6.2831853) : 1;
                float3 rc = L.Rim.w > 0 ? L.Rim.rgb : (L.Light.w > 0 ? L.Light.rgb : float3(0.55, 0.8, 1));
                // brighter toward the silhouette's edge
                int edge = 0;
                [unroll] for (int k = 0; k < 4; k++)
                {
                    int2 o = int2(k == 0 ? 3 : k == 1 ? -3 : 0, k == 2 ? 3 : k == 3 ? -3 : 0);
                    edge += MaskB.Load(int3(clamp(p + o, 0, (int2)Mask.xy - 1), 0)) > 0 ? 0 : 1;
                }
                c = rc * (0.18 + 0.15 * edge) * pulse;
            }
        }
    }
    if (max(c.r, max(c.g, c.b)) < 0.002) discard;
    return float4(c, 0);
}

// Pixelate (the censor mosaic): the picture in big blocks wherever most of a block is a pixelated look; each block the
// average of its character pixels (so the background doesn't bleed in), optionally in the Game Boy's four greens.
float4 PsPixel(float4 pos : SV_Position) : SV_Target0
{
    float size = max(Mask.w, 2);
    float2 block = floor(pos.xy / size) * size;
    float3 sum = 0;
    int hits = 0, gb = 0;
    [unroll] for (int y = 0; y < 4; y++)
        [unroll] for (int x = 0; x < 4; x++)
        {
            float2 at = min(block + (float2(x, y) + 0.5) * (size / 4), Screen.xy - 1);
            int look = VisibleLook(MaskPixel(at * Screen.zw));
            if (look < 0 || Looks[look].Extra.x < 1) continue;
            sum += SceneColor.Load(int3((int2)at, 0)).rgb;
            hits++;
            gb += Looks[look].Extra.y > 0.5 ? 1 : 0;
        }
    if (hits < 8) discard;
    float3 c = sum / hits;
    if (gb * 2 >= hits)
    {
        float l = dot(c, float3(0.299, 0.587, 0.114));
        c = l < 0.25 ? float3(0.06, 0.22, 0.06) : l < 0.5 ? float3(0.19, 0.38, 0.19) : l < 0.75 ? float3(0.55, 0.67, 0.06) : float3(0.61, 0.74, 0.06);
    }
    return float4(c, 1);
}

// ---- Material effects (Koikatsu Material Editor style): each look's list, applied in order on its visible pixels
struct Fx { float4 Head; float4 A; float4 B; float4 P; float4 Q; }; // Head: kind, strength, speed, 0; A, B: rgb, opacity
StructuredBuffer<Fx> Effects : register(t5);

float Lum(float3 c) { return dot(c, float3(0.299, 0.587, 0.114)); }
float Hash1(float n) { return frac(sin(n) * 43758.5453); }
float Hash2(float2 p) { p = frac(p * float2(123.34, 456.21)); p += dot(p, p + 45.32); return frac(p.x * p.y); }
float Hash3(float3 p) { p = frac(p * 0.3183099 + 0.1); p *= 17.0; return frac(p.x * p.y * p.z * (p.x + p.y + p.z)); }
float Noise3(float3 x)
{
    float3 i = floor(x), f = frac(x); f = f * f * (3 - 2 * f);
    return lerp(lerp(lerp(Hash3(i), Hash3(i + float3(1, 0, 0)), f.x), lerp(Hash3(i + float3(0, 1, 0)), Hash3(i + float3(1, 1, 0)), f.x), f.y),
                lerp(lerp(Hash3(i + float3(0, 0, 1)), Hash3(i + float3(1, 0, 1)), f.x), lerp(Hash3(i + float3(0, 1, 1)), Hash3(i + float3(1, 1, 1)), f.x), f.y), f.z);
}
float Fbm3(float3 p) { float v = 0, a = 0.5; [unroll] for (int k = 0; k < 5; k++) { v += a * Noise3(p); p = p * 2.02 + 3.1; a *= 0.5; } return v; }
// distance to the nearest cell edge (cracks, cells)
float2 Voronoi(float3 p)
{
    float3 i = floor(p), f = frac(p);
    float d1 = 8, d2 = 8;
    [unroll] for (int z = -1; z <= 1; z++) [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++)
    {
        float3 g = float3(x, y, z);
        float3 o = float3(Hash3(i + g), Hash3(i + g + 17.3), Hash3(i + g + 41.7));
        float d = length(g + o - f);
        if (d < d1) { d2 = d1; d1 = d; } else if (d < d2) d2 = d;
    }
    return float2(d1, d2 - d1);
}
float3 HueShift(float3 c, float deg)
{
    float a = radians(deg); float cs = cos(a), sn = sin(a);
    float3x3 toY = float3x3(0.299, 0.587, 0.114, 0.596, -0.274, -0.322, 0.211, -0.523, 0.312);
    float3 yiq = mul(toY, c);
    yiq = float3(yiq.x, yiq.y * cs - yiq.z * sn, yiq.y * sn + yiq.z * cs);
    float3x3 toR = float3x3(1, 0.956, 0.621, 1, -0.272, -0.647, 1, -1.106, 1.703);
    return mul(toR, yiq);
}
float3 Rainbow(float h) { return saturate(abs(frac(h + float3(0, 2.0 / 3, 1.0 / 3)) * 6 - 3) - 1); }
float3 Pic(float2 px) { return SceneColor.Load(int3(clamp((int2)px, 0, (int2)Screen.xy - 1), 0)).rgb; }
bool Mine(float2 px) { return VisibleLook(MaskPixel(px * Screen.zw)) >= 0; }
// a direction on the surface as a step across the picture (pixels)
float2 ScreenStep(float3 wp, float3 d)
{
    float4 a = mul(float4(wp, 1), VP), b = mul(float4(wp + d * 0.05, 1), VP);
    float2 sa = a.xy / a.w, sb = b.xy / b.w;
    float2 s = (sb - sa) * float2(0.5, -0.5) * Screen.xy;
    float len = length(s);
    return len > 1e-4 ? s / len : 0;
}
// a step in the world as a step across the picture (pixels, not normalised)
float2 ScreenOff(float3 wp, float3 d)
{
    float4 a = mul(float4(wp, 1), VP), b = mul(float4(wp + d, 1), VP);
    return (b.xy / b.w - a.xy / a.w) * float2(0.5, -0.5) * Screen.xy;
}
// a bead of water sitting on the surface: dt is this pixel's offset from its centre along the surface, r its radius.
// Clear: what's behind is seen through it, bent and flipped; a dark edge where light bends away; a sharp point of
// light; a bright crescent on the far side where it focuses the light.
float3 Bead(float3 o, float2 px, float3 wp, float3 dt, float r, float3 n, float3 v, float3 L)
{
    float q = length(dt) / r;
    if (q >= 1) return o;
    float h = sqrt(1 - q * q);
    float3 nb = normalize(n * h + dt / r);
    float2 off = ScreenOff(wp, -dt * 4);
    float3 inside = Pic(px + off) * 0.9 + 0.03;
    float3 Lt = L - n * dot(L, n);
    float side = dot(normalize(dt + 1e-6), normalize(Lt + 1e-6));
    float dark = smoothstep(0.5, 1, q) * (0.7 - side * 0.25);
    float rl = saturate(dot(reflect(-v, nb), L));
    float spec = pow(rl, 160) * 2.5 + pow(rl, 30) * 0.5;
    float caustic = smoothstep(0.45, 0.85, q) * smoothstep(0.98, 0.8, q) * saturate(-side) * 0.35 * (0.4 + Lum(o));
    float fres = pow(1 - saturate(dot(nb, v)), 4) * 0.25;
    float3 b = inside * (1 - dark) + spec + caustic + fres * (0.3 + Lum(o));
    return lerp(o, b, smoothstep(1, 0.82, q));
}
float Sobel(float2 px, float w)
{
    float tl = Lum(Pic(px + float2(-w, -w))), t = Lum(Pic(px + float2(0, -w))), tr = Lum(Pic(px + float2(w, -w)));
    float l = Lum(Pic(px + float2(-w, 0))), r = Lum(Pic(px + float2(w, 0)));
    float bl = Lum(Pic(px + float2(-w, w))), b = Lum(Pic(px + float2(0, w))), br = Lum(Pic(px + float2(w, w)));
    float gx = -tl - 2 * l - bl + tr + 2 * r + br, gy = -tl - 2 * t - tr + bl + 2 * b + br;
    return sqrt(gx * gx + gy * gy);
}
float3 Thermal(float t)
{
    t = saturate(t);
    float3 c = lerp(float3(0, 0, 0.1), float3(0.2, 0, 0.6), saturate(t * 4));
    c = lerp(c, float3(0.9, 0, 0.3), saturate(t * 4 - 1));
    c = lerp(c, float3(1, 0.6, 0), saturate(t * 4 - 2));
    return lerp(c, float3(1, 1, 0.85), saturate(t * 4 - 3));
}

// Where the scene's own depth puts a pixel (full precision: the mask's copy of the depth is coarser, and anything
// worked out from small differences in it comes out striped).
float3 WorldScene(int2 p)
{
    p = clamp(p, 0, (int2)Mask.xy - 1);
    float2 uv = (p + 0.5) / Mask.xy;
    float4 w = mul(float4(uv.x * 2 - 1, 1 - uv.y * 2, SceneDepth.Load(int3(p, 0)), 1), IVP);
    return w.xyz / w.w;
}

static const float2 Ring8[8] = { float2(1, 0), float2(0.7071, 0.7071), float2(0, 1), float2(-0.7071, 0.7071), float2(-1, 0), float2(-0.7071, -0.7071), float2(0, -1), float2(0.7071, -0.7071) };

float3 ApplyFx(Fx f, float3 c, float2 px, int2 mp, float3 wp, float3 rel, float3 n, float3 v, float rim)
{
    int kind = (int)round(f.Head.x);
    float t = Cam.w * f.Head.z;
    // each colour's opacity: painted over the picture, as a tint, or as added light
    float3 A = lerp(c, f.A.rgb, f.A.a), B = lerp(c, f.B.rgb, f.B.a);
    float3 Am = lerp(1, f.A.rgb, f.A.a), Aa = f.A.rgb * f.A.a, Ba = f.B.rgb * f.B.a;
    float4 P = f.P;
    float3 L = normalize(v + Up.xyz * 0.7 + Right.xyz * 0.4); // a light from above the camera
    float3 o = c;
    [branch] switch (kind)
    {
    case 1: { // Colour grade
        o = HueShift(c, P.x); float l = Lum(o); o = lerp(l, o, P.y); o = (o - 0.5) * P.z + 0.5; o *= P.w * Am; break; }
    case 2: o = 1 - c; break; // Invert
    case 3: { float l = Lum(c); o = lerp(l, float3(1.07, 0.74, 0.43) * l, P.x); break; } // Greyscale / sepia
    case 4: { float lv = max(P.x, 2); o = floor(c * lv + 0.5) / lv; break; } // Posterize
    case 5: { // Toon
        float l = Lum(c); float bands = max(P.x, 2);
        float q = floor(l * bands) / (bands - 1);
        float s = lerp(q, l, P.y);
        o = c / max(l, 1e-3) * s;
        o *= lerp(Am, 1, saturate(s * 2));
        o += Ba * pow(saturate(dot(reflect(-v, n), L)), 30) * P.z;
        break; }
    case 6: o = A + Ba * pow(rim, 2) * P.x; break; // Silhouette
    case 7: { // Hologram
        float lines = frac(rel.y * P.x - t * 0.5);
        float scan = 0.55 + 0.45 * smoothstep(0.0, 0.2, lines) * smoothstep(1.0, 0.6, lines);
        float flick = 1 - P.y * step(0.85, Hash1(floor(t * 12)));
        float grain = 1 + (Hash2(px + floor(t * 30)) - 0.5) * P.z;
        o = (A * (0.35 + Lum(c) * 1.2) * scan + Ba * pow(rim, 1.5) * 1.5) * flick * grain;
        break; }
    case 8: o = A * P.y * (1 - rim) + Ba * pow(rim, max(0.2, 1 / max(P.x, 0.05))) * 1.5; break; // X-ray
    case 9: o = Thermal(Lum(c) * P.y + P.x); break; // Thermal vision
    case 10: { // Night vision
        float l = Lum(c) * 2.2;
        o = A * l + (Hash2(px + frac(t) * 100) - 0.5) * P.x;
        o *= 1 - P.y * 0.5 * (0.5 + 0.5 * sin(px.y * 3.14159));
        break; }
    case 11: { // Metal
        float3 r = reflect(-v, n);
        float env = saturate(r.y * 0.5 + 0.5);
        env = pow(env, max(P.y, 0.1)) + 0.15 * sin(r.x * 6 + r.z * 4);
        float spec = pow(saturate(dot(r, L)), max(P.x, 1)) * 1.5;
        float3 m = A * (0.25 + env) + spec;
        o = lerp(m, m * Lum(c) * 2, P.z);
        break; }
    case 12: { // Glass
        float2 off = ScreenStep(wp, n) * P.x * (1 - rim * 0.5);
        o = Pic(px + off) * lerp(1, Am, P.z) + Ba * pow(rim, 2) * P.y;
        break; }
    case 13: { // Goo / slime (rounded: drawn by its own pass, PsSlime)
        if (P.w > 0.5) break;
        float w = Noise3(rel * 8 + t * 0.6) - 0.5;
        float2 off = (ScreenStep(wp, n) + w) * P.x;
        float3 behind = Pic(px + off);
        o = lerp(behind, A * (0.5 + Lum(behind)), P.z);
        o += pow(saturate(dot(reflect(-v, n), L)), 40) * P.y + Aa * rim * 0.6;
        break; }
    case 14: { // Ice / frost
        float2 vo = Voronoi(rel * max(P.w, 0.5) * 10);
        o = lerp(c, A, P.x) + rim * 0.5 * Aa;
        o += smoothstep(0.06, 0.0, vo.y) * P.y * 0.8;
        o += step(0.995 - P.z * 0.02, Hash2(floor(px / 2) + floor(t * 3))) * P.z * 2;
        break; }
    case 15: { // Stone
        float l = Lum(c);
        float ns = Fbm3(rel * max(P.x, 0.5) * 12);
        float2 vo = Voronoi(rel * max(P.x, 0.5) * 4);
        o = A * (0.55 + 0.45 * l) * (0.65 + 0.7 * ns) * (1 - P.y * 0.6);
        o *= 1 - smoothstep(0.05, 0.0, vo.y) * P.z * 0.7;
        break; }
    case 16: { // Space
        float3 q = rel * max(P.y, 0.1) * 3 + float3(0, 0, t * 0.05);
        float neb = Fbm3(q);
        o = lerp(A, B, saturate(neb * 1.6 - 0.3)) * smoothstep(0.25, 0.85, neb) * 1.4;
        float3 sc = floor(rel * max(P.y, 0.1) * 60);
        float s = Hash3(sc);
        o += step(1 - P.x * 0.03, s) * (0.6 + 0.4 * sin(t * 3 + s * 40));
        break; }
    case 17: { // Lava
        float3 q = rel * max(P.x, 0.1) * 5 + float3(0, -t * 0.15, 0);
        float a = Fbm3(q);
        float glow = pow(saturate(1 - abs(a * 2 - 1) * 2.5), 3) * P.y;
        o = lerp(B * (0.4 + a), A, saturate(glow)) * (1 + glow * 2);
        break; }
    case 18: { // Water caustics
        float3 q = rel * max(P.x, 0.1) * 6 + float3(t * 0.2, t * 0.3, 0);
        float2 vo = Voronoi(q);
        float caust = pow(saturate(1 - vo.y * 3), 6);
        o = lerp(c, A, 0.35) + caust * P.y;
        break; }
    case 19: { // Stripes
        float a = radians(P.y); float s = rel.x * cos(a) + rel.y * sin(a);
        o = frac(s / max(P.x * 0.01, 0.002) - t) < 0.5 ? A : B; break; }
    case 20: { float s = max(P.x * 0.01, 0.002); float3 g = floor(rel / s); o = fmod(abs(g.x + g.y + g.z), 2) < 1 ? A : B; break; } // Checker
    case 21: { // Polka dots
        float s = max(P.x * 0.01, 0.002); float3 g = frac(rel / s + float3(0, t * 0.2, 0)) - 0.5;
        o = length(g) < P.y * 0.5 ? A : B; break; }
    case 22: { // Camouflage
        float nz = Fbm3(rel * max(P.x, 0.1) * 6);
        float k = max(P.y, 1) * 8;
        o = nz < 0.42 ? A : nz < 0.55 ? lerp(A, B, 0.5) : B;
        o *= 0.8 + 0.4 * Lum(c); break; }
    case 23: { // Iridescent
        float h = (1 - saturate(dot(n, v))) * P.x + rel.y * 0.5 + t * P.y * 0.2;
        o = lerp(c, Rainbow(h) * (0.6 + Lum(c)), P.z); break; }
    case 24: o = HueShift(c, t * 60); break; // Hue cycle
    case 25: { // CRT
        float2 sp = float2(P.y, 0);
        o = float3(Pic(px + sp).r, c.g, Pic(px - sp).b);
        o *= 1 - P.x * 0.5 * (0.5 + 0.5 * sin(px.y * 3.14159));
        o *= 1 - 0.25 * P.z * smoothstep(0.9, 1.0, frac(px.y / Screen.y - t * 0.3));
        o += (Hash2(px + frac(t) * 61) - 0.5) * P.w;
        break; }
    case 26: { // Glitch
        float bs = max(P.x, 2);
        float rw = floor(px.y / bs);
        float h = Hash2(float2(rw, floor(t * 8)));
        float2 sh = h < P.y ? float2((Hash1(rw + floor(t * 8) * 7) - 0.5) * bs * 6, 0) : 0;
        float2 sp = float2(P.z, 0);
        o = float3(Pic(px + sh + sp).r, Pic(px + sh).g, Pic(px + sh - sp).b);
        break; }
    case 27: { // Blur
        float r = max(P.x, 0.5); float3 sum = 0; float wsum = 0;
        [loop] for (int y = -3; y <= 3; y++) [loop] for (int x = -3; x <= 3; x++)
        {
            float w = exp(-(x * x + y * y) / 6.0);
            sum += Pic(px + float2(x, y) * r / 3) * w; wsum += w;
        }
        o = sum / wsum; break; }
    case 28: { // Pencil sketch
        float e = Sobel(px, 1) * P.x;
        float l = Lum(c);
        float hatch = (1 - l) * P.y * step(0.5, frac((px.x + px.y) / 5));
        o = lerp(A, B, saturate(e + hatch)); break; }
    case 29: { // Oil painting (Kuwahara)
        int r = clamp((int)P.x, 1, 6);
        float3 m[4]; float3 s2[4];
        [unroll] for (int k = 0; k < 4; k++) { m[k] = 0; s2[k] = 0; }
        [loop] for (int y = 0; y <= r; y++) [loop] for (int x = 0; x <= r; x++)
        {
            float3 a = Pic(px + float2(-x, -y)), b = Pic(px + float2(x, -y)), cc = Pic(px + float2(-x, y)), d = Pic(px + float2(x, y));
            m[0] += a; s2[0] += a * a; m[1] += b; s2[1] += b * b; m[2] += cc; s2[2] += cc * cc; m[3] += d; s2[3] += d * d;
        }
        float cnt = (r + 1) * (r + 1); float best = 1e9;
        [unroll] for (int k = 0; k < 4; k++)
        {
            float3 mu = m[k] / cnt; float3 vr = abs(s2[k] / cnt - mu * mu);
            float sv = vr.r + vr.g + vr.b;
            if (sv < best) { best = sv; o = mu; }
        }
        break; }
    case 30: { // Ink lines
        float e = Sobel(px, max(P.x, 1));
        float ln = smoothstep(P.y, P.y + 0.1, e);
        o = lerp(lerp(1, c, P.z), A, ln); break; }
    case 31: { // Halftone
        float a = radians(P.y); float2 rp = float2(px.x * cos(a) - px.y * sin(a), px.x * sin(a) + px.y * cos(a));
        float s = max(P.x, 2); float2 g = frac(rp / s) - 0.5;
        float r = sqrt(1 - Lum(c)) * 0.7;
        o = length(g) < r ? A : B; break; }
    case 32: { // Dither
        float ps = max(P.y, 1); int2 q = (int2)(px / ps) & 3;
        float bayer[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
        float lv = max(P.x, 2) - 1;
        float l = Lum(Pic(floor(px / ps) * ps));
        float d = floor(l * lv + bayer[q.y * 4 + q.x] / 16.0) / lv;
        o = lerp(A, B, saturate(d)); break; }
    case 33: { // Cross-hatch
        float l = Lum(c); float s = max(P.x, 3); float w = max(P.y, 0.5);
        float ink = 0;
        if (l < 0.8 && abs(fmod(px.x + px.y, s)) < w) ink = 1;
        if (l < 0.6 && abs(fmod(px.x - px.y + 1000, s)) < w) ink = 1;
        if (l < 0.4 && abs(fmod(px.x, s)) < w) ink = 1;
        if (l < 0.2 && abs(fmod(px.y, s)) < w) ink = 1;
        o = ink > 0 ? A : B; break; }
    case 34: { // Emboss
        float e = Lum(Pic(px - 1)) - Lum(Pic(px + 1));
        float3 relief = 0.5 + e * P.x * 2;
        o = lerp(relief, c * relief * 2, P.y); break; }
    case 35: { // Chromatic aberration
        float2 dir = normalize(px - Screen.xy * 0.5 + 0.001) * P.x;
        o = float3(Pic(px + dir).r, c.g, Pic(px - dir).b); break; }
    case 36: o = c + (Hash2(px + frac(t) * 97) - 0.5) * P.x; break; // Film grain
    case 37: { // Sparkle
        float3 cell = floor(rel * max(P.y, 1) * 40);
        float h = Hash3(cell);
        float tw = saturate(sin(t * 4 + h * 60));
        o = c + Aa * step(1 - P.x * 0.05, h) * pow(tw, 6) * 3; break; }
    case 38: { // Snow
        float cover = smoothstep(1 - P.x * 1.5, 1.1 - P.x * 1.5, n.y);
        o = lerp(c, A, cover);
        o += cover * step(0.993 - P.y * 0.02, Hash2(floor(px / 2))) * 1.5; break; }
    case 39: { // Wet / oily
        o = c * (1 - P.x * 0.45);
        o += pow(saturate(dot(reflect(-v, n), L)), max(P.z, 2)) * P.y * 1.5; break; }
    case 40: { // Hex tiles
        float s = max(P.x, 3);
        float2 r = float2(1, 1.732);
        float2 h = r * 0.5;
        float2 a = fmod(px, r * s) - h * s, b = fmod(px - h * s, r * s) - h * s;
        float2 g = dot(a, a) < dot(b, b) ? a : b;
        o = Pic(px - g) * (1 - P.y * smoothstep(0.42 * s, 0.5 * s, max(abs(g.x) * 0.866 + abs(g.y) * 0.5, abs(g.y)))); break; }
    case 41: { // Energy bands
        float b = frac(rel.y / max(P.x * 0.01, 0.01) - t);
        float band = 1 - smoothstep(0, max(P.y, 0.01), abs(b - 0.5) * 2);
        o = c + Aa * band * 2; break; }
    case 42: o = lerp(A, B, saturate(Lum(c))); break; // Gradient map
    case 43: { // Heat haze
        float2 w = float2(Noise3(float3(px * max(P.y, 0.1) * 0.05, t)), Noise3(float3(px * max(P.y, 0.1) * 0.05 + 7, t))) - 0.5;
        o = Pic(px + w * P.x * 2); break; }
    case 44: o = c * (1 - P.x) * Am; break; // Shadow
    case 45: { // Cel shading (light-direction bands from the surface)
        float d = saturate(dot(n, L) * 0.5 + 0.5);
        float bands = max(P.x, 2);
        float s = floor(d * bands) / (bands - 1);
        o = c * lerp(Am, 1, s) + Ba * step(1 - P.y * 0.1, pow(rim, 1)) ; break; }
    case 52: { // Koikatsu skin shading: a soft tinted shadow by the light's direction and under curves, shine, rim
        float ly = radians(P.w), lp = radians(f.Q.x);
        float3 Lk = normalize(v * (cos(ly) * cos(lp)) + Right.xyz * (sin(ly) * cos(lp)) + Up.xyz * sin(lp));
        float nl = dot(n, Lk);
        float soft = 0.02 + P.z * 0.6;
        float lit = smoothstep(P.y - soft, P.y + soft, nl);
        lit *= 1 - f.Q.y * smoothstep(0.15, 0.9, -n.y);
        float3 shadow = c * lerp(1, f.A.rgb, f.A.a) * (1 - P.x * 0.8);
        o = lerp(shadow, c, lit);
        float3 h = normalize(Lk + v);
        o += Ba * f.Q.z * pow(saturate(dot(n, h)), 64) * (0.3 + 0.7 * lit);
        o += Ba * f.Q.w * pow(saturate(rim), 3) * 0.6 * (0.4 + 0.6 * lit);
        break; }
    case 53: { // Body definition: shadow in the skin's creases and where parts rest on each other, light on its ridges,
               // and the muscle detail already in the picture brought out (all from the body's own shape and shading)
        float2 uvc = (mp + 0.5) / Mask.xy;
        float4 wa = mul(float4((uvc.x + 4.0 / Mask.x) * 2 - 1, 1 - uvc.y * 2, DepthAt(mp), 1), IVP);
        float mpp = max(length(wa.xyz / wa.w - wp) / 4, 1e-6); // metres a mask pixel covers here
        float dist0 = length(Cam.xyz - WorldScene(mp));
        float r1 = max(P.z, 0.1) * 0.01, r2 = max(f.Q.x, 0.5) * 0.01, r3 = max(f.Q.z, 0.2) * 0.01;
        float s1 = clamp(r1 / mpp, 1, 48), s2 = clamp(r2 / mpp, 2, 140), s3 = clamp(r3 / mpp, 1, 64);
        float cav = 0, occ = 0, blur = 0, n1 = 0, n3 = 0;
        [unroll] for (int k = 0; k < 8; k++)
        {
            int2 p1 = mp + (int2)round(Ring8[k] * s1);
            if (VisibleLook(p1) >= 0) { cav += clamp((length(Cam.xyz - WorldScene(p1)) - dist0) / r1, -1, 1); n1 += 1; }
            int2 p2 = mp + (int2)round(Ring8[k] * s2);
            if (VisibleLook(p2) >= 0) occ += saturate((dist0 - length(Cam.xyz - WorldScene(p2))) / r2 - 0.25);
            float2 q = px + Ring8[k] * s3 * Screen.xy / Mask.xy;
            if (VisibleLook(MaskPixel(q * Screen.zw)) >= 0) { blur += Lum(Pic(q)); n3 += 1; }
        }
        cav = n1 > 0 ? cav / n1 : 0;   // above 0: a ridge (what's round it is further away); below: a crease
        cav = sign(cav) * max(abs(cav) - 0.02, 0);
        occ /= 8;
        float l = Lum(c);
        float det = n3 > 0 ? l - blur / n3 : 0;
        o = c * clamp(1 + det / max(l, 0.08) * f.Q.y * 2.5, 0.3, 2.5);
        float sh = saturate(saturate(-cav * 9) * P.x + occ * 1.5 * P.w);
        o = lerp(o, o * lerp(1, f.A.rgb, f.A.a) * 0.5, sh);
        o += Ba * saturate(cav * 6 - 0.6) * P.y * 0.3 * (0.3 + l);
        break; }
    case 46: { // Gold statue / chrome (metal keeping the shape)
        float3 r = reflect(-v, n);
        float env = 0.35 + 0.65 * saturate(r.y * 0.5 + 0.5) + 0.2 * sin(r.x * 8);
        float spec = pow(saturate(dot(r, L)), 60) * 2;
        o = A * env * (0.6 + 0.8 * Lum(c)) + spec; break; }
    case 47: { // Pulse (brightness throb)
        o = c * (1 + P.x * (0.5 + 0.5 * sin(t * 6.2831853))) + Aa * P.y * (0.5 + 0.5 * sin(t * 6.2831853)); break; }
    case 48: { // Rainbow shift (over the body)
        o = lerp(c, Rainbow(rel.y * max(P.x, 0.1) - t * 0.3) * (0.4 + Lum(c)), P.y); break; }
    case 49: { // Noise dissolve to colour
        float nz = Fbm3(rel * max(P.y, 0.1) * 8);
        float th = P.x + (P.z > 0.5 ? 0.5 + 0.5 * sin(t) : 0) * 0.5;
        float edge = smoothstep(th - 0.05, th, nz) - smoothstep(th, th + 0.02, nz);
        o = nz < th ? A : c;
        o += Ba * edge * 3; break; }
    case 51: { // Wet (rain or sweat): a film of water on the skin, beads sitting on it, and now and then one that
        // grows heavy and runs down in fits and starts, wandering, leaving a wet trail that dries off behind it
        float sweat = saturate(P.x);
        float wetness = P.z;
        // -- the film: darker and richer underneath, uneven (streaked downwards, patchier for sweat), with tiny
        // ripples that break the shine into glints, and the surroundings mirrored at grazing angles
        float u = atan2(rel.z, rel.x) * 0.15;
        float fm = Noise3(float3(u * 45, rel.y * 9, 3.7)) * 0.65 + Noise3(float3(u * 110, rel.y * 30, 9.1)) * 0.35;
        float film = lerp(saturate(0.45 + fm * 0.8), smoothstep(0.38, 0.72, fm), sweat);
        float3 wet = c * (1 - P.w * 0.45 * (0.6 + 0.4 * film));
        wet = max(lerp(Lum(wet), wet, 1 + 0.3 * P.w), 0);
        float3 g = float3(Noise3(rel * 300), Noise3(rel * 300 + 17.3), Noise3(rel * 300 + 41.9)) - 0.5;
        float3 nm = normalize(n + g * 0.2);
        float3 R = reflect(-v, nm);
        float glints = pow(saturate(dot(R, L)), 70) * 1.2 * film;
        float broad = pow(saturate(dot(reflect(-v, n), L)), 20) * 0.3 * (0.5 + 0.5 * film);
        float fres = 0.03 + 0.97 * pow(1 - saturate(dot(n, v)), 5);
        float3 env = Pic(px + ScreenOff(wp, R * 0.15));
        o = wet + (glints + broad) * wetness * (0.7 + 0.3 * Lum(c)) + env * fres * 0.55 * wetness * (0.4 + 0.6 * film);
        float size = 0.008 * max(f.Q.x, 0.3);
        // -- beads: scattered through space, so wherever the skin passes one it shows as a round bead. Each one moves
        // on its own: little ones cling, middling ones creep down in small jerks, bigger ones slide further; every
        // bead holds and lets go at its own times, then soaks in and a new one forms elsewhere. Rain brings new ones
        // often; sweat ones swell slowly first. (A bead may have come down from the cells above, so those are looked at.)
        {
            float cell = size * lerp(2.3, 3.2, sweat);
            float3 c0 = floor(rel / cell);
            float life = lerp(6, 14, sweat);
            float bestQ = 2; float3 bestDt = 0; float bestR = 0;
            [unroll] for (int up_ = 0; up_ < 4; up_++)
            {
                float3 ci = c0 + float3(0, up_, 0);
                float sd0 = dot(ci, float3(17.13, 57.71, 113.37));
                float hb = Hash1(sd0 * 0.731 + 0.37);
                float ph = Cam.w / (life * (0.8 + hb * 0.4)) + hb;
                float cyc = floor(ph), age = frac(ph);
                float sd = sd0 + cyc * 7.31;
                float hc = Hash1(sd * 1.13 + 7.7);
                if (hc > P.y * lerp(0.55, 0.4, sweat)) continue;
                float big = Hash1(sd * 0.917 + 7.77);
                float rb = size * (0.25 + 0.75 * big) * 0.9;
                rb *= lerp(smoothstep(0, 0.05, age), 0.35 + 0.65 * smoothstep(0, 0.6, age), sweat) * smoothstep(1, 0.9, age);
                // how it moves: steps of a few mm with a random hold before each, further for bigger beads
                float tAge = age * life;
                float rate = lerp(1.4, 0.45, sweat) * (0.6 + Hash1(sd * 0.917 + 16.28) * 0.8);
                float sgt = tAge * rate;
                float seg = floor(sgt);
                float hold = lerp(0.3, 0.9, Hash1(sd * 0.61 + seg * 5.13));
                float stepLen = size * lerp(0.9, 0.5, sweat) * (0.4 + Hash1(sd * 0.43 + seg * 9.71 + 3.3) * 1.2);
                float travel = (seg + smoothstep(hold, 1, frac(sgt))) * stepLen;
                float reach = cell * 3.4 * saturate((big - 0.3) * 1.6) * (0.4 + 0.6 * Hash1(sd * 0.917 + 24.42));
                travel = min(travel, min(reach, cell * 3.4));
                float3 jit = (float3(Hash1(sd * 0.917 + 12.21), Hash1(sd * 0.917 + 21.83), Hash1(sd * 0.917 + 31.08)) - 0.5) * float3(0.55, 0.8, 0.55);
                float3 pt = (ci + 0.5 + jit) * cell - float3(0, travel, 0);
                // a slight sideways drift as it goes, the same path each time it moves
                pt.xz += (float2(Noise3(float3(ci.xz, pt.y * 60)), Noise3(float3(ci.zx + 9.1, pt.y * 60))) - 0.5) * size * 0.8 * saturate(travel / max(cell, 1e-4));
                float3 d = rel - pt;
                float off_ = dot(d, n);
                float re = rb * sqrt(saturate(1 - off_ * off_ / (rb * rb * 2.5)));
                float3 dt = d - n * off_;
                float q = re > size * 0.08 ? length(dt) / re : 2;
                if (q < bestQ) { bestQ = q; bestDt = dt; bestR = re; }
            }
            if (bestQ < 1)
                o = Bead(o, px, wp, bestDt, bestR, n, v, L);
        }
        // -- running drops: one at a time down a column, starting somewhere random, holding, then lurching on
        // (quicker and further for rain), wandering a little side to side, slowing to a stop and soaking in
        {
            float cw = size * 7;
            float col = floor(u / cw);
            float hc = Hash1(col * 7.31 + 1.7);
            float T = lerp(5, 12, sweat) * (0.7 + hc * 0.6);
            float ph = Cam.w / T + hc * 3;
            float cyc = floor(ph), tc = frac(ph) * T;
            float hr = Hash2(float2(col, cyc));
            float there = step(hr, P.y * lerp(0.9, 0.5, sweat));
            float y0 = 0.15 + pow(Hash2(float2(cyc, col + 3.1)), 1.5) * 1.6;
            float rate = lerp(1.6, 0.5, sweat) * (0.7 + hr * 0.6);
            float stepLen = lerp(0.035, 0.012, sweat);
            float sgt = tc * rate;
            float seg = floor(sgt);
            float hold = lerp(0.25, 0.8, Hash2(float2(seg, col + cyc * 0.37)));
            float travel = (seg + smoothstep(hold, 1, frac(sgt))) * stepLen;
            float maxTravel = lerp(0.12, 0.45, Hash2(float2(col + 9.2, cyc))) * lerp(1, 0.4, sweat);
            float fade = smoothstep(maxTravel, maxTravel * 0.8, travel);
            travel = min(travel, maxTravel);
            float yd = y0 - travel;
            float wobbleK = 22, wob = cw * 0.22;
            float centre = (col + 0.5) * cw;
            float pathHere = centre + (Noise3(float3(col * 3.7, rel.y * wobbleK, cyc)) - 0.5) * wob * 2;
            float pathAtDrop = centre + (Noise3(float3(col * 3.7, yd * wobbleK, cyc)) - 0.5) * wob * 2;
            float r = size * (0.7 + 0.3 * hr) * fade;
            if (there > 0 && r > size * 0.1)
            {
                // the trail: a thin wet line along the path it took, drying from the top, broken into droplets in places
                float above = rel.y - yd;
                float trailFade = lerp(0.18, 0.06, sweat);
                float tw = r * 0.35 * saturate(1 - above / (trailFade * 2));
                float onTrail = step(0, above) * step(rel.y, y0) * smoothstep(tw, tw * 0.3, abs(u - pathHere)) * exp(-above / trailFade);
                float pieces = step(0.35, Noise3(float3(col, rel.y * 90, cyc)));
                onTrail *= lerp(0.55, 1, pieces);
                o = lerp(o, o * 0.85 + pow(saturate(dot(R, L)), 60) * 1.4, onTrail * 0.8);
                // the drop: a teardrop, its tail up the path
                float du = u - pathAtDrop;
                float dyv = rel.y - yd;
                float dyS = dyv > 0 ? dyv * 0.55 : dyv;
                float3 tU = normalize(float3(-rel.z, 0, rel.x) + 1e-6);
                float3 dt = (tU * du + float3(0, dyS, 0));
                dt -= n * dot(dt, n);
                o = Bead(o, px, wp, dt, r, n, v, L);
            }
        }
        break; }
    case 50: { // Outline glow inside (fresnel colour)
        o = c + Aa * pow(rim, max(P.x, 0.5)) * P.y * 2; break; }
    case 99: { // (test, research console only) the surface's direction as a colour, against the camera's axes
        float3 fw = normalize(cross(Right.xyz, Up.xyz));
        o = float3(dot(n, Right.xyz), dot(n, Up.xyz), abs(dot(n, fw))) * 0.5 + 0.5; break; }
    }
    return lerp(c, o, saturate(f.Head.y));
}

float4 PsMaterial(float4 pos : SV_Position) : SV_Target0
{
    float2 px = pos.xy;
    int2 mp = MaskPixel(px * Screen.zw);
    int look = VisibleLook(mp);
    if (look < 0) discard;
    Look Lk = Looks[look];
    int first = (int)Lk.Extra.z, count = (int)Lk.Extra.w;
    if (count <= 0) discard;
    float3 c = Pic(px);
    float3 wp = WorldAt(mp);
    float3 v = normalize(Cam.xyz - wp);
    float3 n = SurfaceNormal(mp, wp, v, Lk.Origin.w, look);
    float rim = saturate(1 - saturate(dot(n, v)));
    float3 rel = wp - Lk.Origin.xyz;
    [loop] for (int i = 0; i < count; i++)
        c = ApplyFx(Effects[first + i], c, px, mp, wp, rel, n, v, rim);
    return float4(saturate(c), 1);
}

// ---- Rounded slime: the character as one wobbling blob of jelly. Its shape is how much of a disc round each pixel is
// slime (thin bits melt away, gaps between fingers and legs fill in, edges round off), its surface tilts with that, and
// what's behind is bent through it, tinted deeper where it's thicker, with a wet shine.
int SlimeOf(int look)
{
    Look Lk = Looks[look];
    int first = (int)Lk.Extra.z, count = (int)Lk.Extra.w;
    for (int i = 0; i < count; i++)
    {
        Fx f = Effects[first + i];
        if ((int)round(f.Head.x) == 13 && f.P.w > 0.5) return first + i;
    }
    return -1;
}

float4 PsSlime(float4 pos : SV_Position) : SV_Target0
{
    float2 px = pos.xy;
    float R = max(Right.w, 2);
    float2 g = 0;
    float covered = 0, total = 0;
    int fx = -1;
    float tBase = Cam.w;
    // the centre counts double
    int lc = VisibleLook(MaskPixel(px * Screen.zw));
    int fc = lc >= 0 ? SlimeOf(lc) : -1;
    if (fc >= 0) { covered += 2; fx = fc; }
    total += 2;
    [loop] for (int ring = 1; ring <= 3; ring++)
    {
        [loop] for (int k = 0; k < 12; k++)
        {
            float a = (k + ring * 0.5) * 0.5235988;
            float2 dir = float2(cos(a), sin(a));
            float rr = R * ring / 3.0;
            // (the edge breathes a little)
            rr *= 1 + 0.12 * sin(tBase * 2.3 + a * 3 + ring);
            float2 q = px + dir * rr;
            if (any(q < 0) || any(q >= Screen.xy)) { total += 1; continue; }
            int lk = VisibleLook(MaskPixel(q * Screen.zw));
            int f = lk >= 0 ? SlimeOf(lk) : -1;
            total += 1;
            if (f >= 0)
            {
                covered += 1;
                g += dir * (1.0 - (ring - 1) * 0.25);
                if (fx < 0) fx = f;
            }
        }
    }
    if (fx < 0) discard;
    float C = covered / total;
    float alpha = smoothstep(0.42, 0.58, C);
    if (alpha <= 0.001) discard;
    Fx F = Effects[fx];
    float t = Cam.w * F.Head.z;
    float3 A = F.A.rgb;
    float4 P = F.P;
    float4 Q = F.Q;
    // the surface: tipped outward where the blob thins, a slow wobble on top
    float2 outward = -g / max(covered, 1);
    float2 wob = float2(Noise3(float3(px * 0.02, t * 0.7)), Noise3(float3(px * 0.02 + 9, t * 0.7))) - 0.5;
    float2 tilt = outward * 2.2 + wob * 0.6;
    float3 V = normalize(cross(Right.xyz, Up.xyz));
    float3 N = normalize(Right.xyz * tilt.x - Up.xyz * tilt.y + V * (0.35 + C));
    if (dot(N, V) < 0) N = -N;
    float3 L = normalize(V + Up.xyz * 0.8 + Right.xyz * 0.35);
    // the body's own shape through it (where the body is: its own surface, from its depth)
    float shade = 1, lines = 0;
    int2 mp = MaskPixel(px * Screen.zw);
    if (lc >= 0 && (Q.x > 0.001 || Q.y > 0.001))
    {
        float3 wp = WorldAt(mp);
        float3 Ns = SurfaceNormal(mp, wp, V, Looks[lc].Origin.w, lc);
        N = normalize(lerp(N, Ns, Q.x));
        shade = lerp(1, 0.45 + 0.75 * saturate(dot(Ns, L)), Q.x);
        // where one part passes in front of another: a jump in depth round about
        float d0 = length(wp - Cam.xyz), jump = 0;
        [unroll] for (int k = 0; k < 4; k++)
        {
            int2 o = int2(k == 0 ? 2 : k == 1 ? -2 : 0, k == 2 ? 2 : k == 3 ? -2 : 0);
            int2 q2 = clamp(mp + o, 0, (int2)Mask.xy - 1);
            if (MaskA.Load(int3(q2, 0)).x < 0.5) continue;
            jump = max(jump, abs(length(WorldAt(q2) - Cam.xyz) - d0));
        }
        lines = smoothstep(0.02, 0.06, jump) * Q.y;
    }
    // what's behind, bent through it
    float2 off = (tilt * P.x * 1.5) + wob * P.x;
    float3 behind = Pic(px + off);
    float thick = saturate(C * 1.3);
    float3 o = lerp(behind, A * (0.3 + Lum(behind) * 0.9), saturate(P.z * F.A.a * (0.35 + thick * 0.65)));
    o *= shade;
    float facing = saturate(dot(N, V));
    o += A * pow(1 - facing, 2.5) * 0.7;
    o += pow(saturate(dot(reflect(-V, N), L)), 70) * P.y * 1.8;
    o += pow(saturate(dot(reflect(-V, N), normalize(V - Up.xyz * 0.3 - Right.xyz * 0.6))), 25) * P.y * 0.25;
    // (the inner lines: a darker crease with a bright lip)
    o = lerp(o, A * 0.25, lines * 0.8) + lines * 0.15;
    return float4(saturate(o), alpha * saturate(F.Head.y) * saturate(Q.z));
}

float4 PsOutline(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * Screen.zw;
    int2 p = MaskPixel(uv);
    if (VisibleLook(p) >= 0) discard;
    // a marked pixel round about, within its look's outline width
    float scale = max(Mask.x * Screen.z, 0.25); // (mask pixels per picture pixel)
    float reach = Mask.z * scale;
    float step = max(1.0, reach / 6.0);
    [loop] for (float r = 1; r <= reach + 0.01; r += step)
    {
        [loop] for (int k = 0; k < 12; k++)
        {
            float a = k * 0.5235988;
            int2 q = p + int2(round(cos(a) * r), round(sin(a) * r));
            if (any(q < 0) || any(q >= (int2)Mask.xy)) continue;
            int look = VisibleLook(q);
            if (look < 0) continue;
            Look L = Looks[look];
            if (L.Outline.w * scale >= r) return float4(L.Outline.rgb, L.Misc.w);
        }
    }
    discard;
    return 0;
}
";

    private static nint Device()
    {
        var d = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        return d == null ? 0 : (nint)d->D3D11Forwarder;
    }

    private static nint Context()
    {
        var d = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        return d == null ? 0 : (nint)d->D3D11DeviceContext;
    }

    private static nint Check(int hr, nint obj, string what)
    {
        if(hr < 0 || obj == 0)
            throw new InvalidOperationException($"{what} couldn't be made ({hr:X8})");
        return obj;
    }

    // ---- Compiling shaders: cached on disk, warmed up in the background
    // D3DCompile at the top optimisation level took 20-35 s on the render thread the first frame after every load (the
    // game froze that long; once it was killed). The compiled code is kept on disk by a hash of its source, entry and
    // target, and at load a background task compiles anything not cached yet, so the render thread only loads it.

    private static readonly ConcurrentDictionary<string, byte[]> _compiled = new();
    private static readonly object _compileLock = new();
    public static string CacheNote = "";

    private static string CacheKey(string source, string entry, string target)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(source + "\n" + entry + "\n" + target));
        return entry + "_" + target + "_" + Convert.ToHexString(hash, 0, 8);
    }

    private static string CacheDir => System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shadercache");

    /// <summary>The compiled bytecode (any thread): from memory, from disk, or compiled now (and kept).</summary>
    private static byte[] CompiledCode(string source, string entry, string target)
    {
        string key = CacheKey(source, entry, target);
        if(_compiled.TryGetValue(key, out var have))
            return have;
        string file = System.IO.Path.Combine(CacheDir, key + ".cso");
        try
        {
            if(System.IO.File.Exists(file))
            {
                var bytes = System.IO.File.ReadAllBytes(file);
                if(bytes.Length > 0)
                    return _compiled[key] = bytes;
            }
        }
        catch
        {
        }
        // (one compile at a time: the warm-up and a draw asking for the same one don't both do it)
        lock(_compileLock)
        {
            if(_compiled.TryGetValue(key, out have))
                return have;
            var src = Encoding.ASCII.GetBytes(source);
            var name = Encoding.ASCII.GetBytes("LimberEffects\0");
            var e = Encoding.ASCII.GetBytes(entry + "\0");
            var t = Encoding.ASCII.GetBytes(target + "\0");
            nint code = 0, errors = 0;
            int hr;
            fixed(byte* ps = src, pn = name, pe = e, pt = t)
                hr = D3DCompile(ps, (nuint)src.Length, pn, null, null, pe, pt, 1u << 15, 0, &code, &errors);
            if(hr < 0 || code == 0)
            {
                string message = "";
                if(errors != 0)
                {
                    var p = ((delegate* unmanaged[Stdcall]<nint, byte*>)V(errors, 3))(errors);
                    var n = ((delegate* unmanaged[Stdcall]<nint, nuint>)V(errors, 4))(errors);
                    message = Encoding.ASCII.GetString(p, (int)Math.Min(n, 2000));
                }
                Release(errors);
                Release(code);
                throw new InvalidOperationException($"shader {entry}: {message}");
            }
            Release(errors);
            var bytesPtr = ((delegate* unmanaged[Stdcall]<nint, byte*>)V(code, 3))(code);
            var size = ((delegate* unmanaged[Stdcall]<nint, nuint>)V(code, 4))(code);
            var result = new ReadOnlySpan<byte>(bytesPtr, (int)size).ToArray();
            Release(code);
            _compiled[key] = result;
            try
            {
                System.IO.Directory.CreateDirectory(CacheDir);
                System.IO.File.WriteAllBytes(file, result);
            }
            catch
            {
            }
            return result;
        }
    }

    private static nint Compile(string entry, string target, string? source = null)
    {
        var bytes = CompiledCode(source ?? Hlsl, entry, target);
        nint shader = 0;
        var device = Device();
        int made;
        fixed(byte* b = bytes)
            made = target.StartsWith("vs", StringComparison.Ordinal)
                ? ((delegate* unmanaged[Stdcall]<nint, byte*, nuint, nint, nint*, int>)V(device, 12))(device, b, (nuint)bytes.Length, 0, &shader)
                : ((delegate* unmanaged[Stdcall]<nint, byte*, nuint, nint, nint*, int>)V(device, 15))(device, b, (nuint)bytes.Length, 0, &shader);
        if(made < 0 || shader == 0)
            throw new InvalidOperationException($"shader {entry}: couldn't be made ({made:X8})");
        return shader;
    }

    /// <summary>At load: every effect shader compiled (or found on disk) in the background, so no draw waits for one.</summary>
    public static void WarmUp()
    {
        (string Source, string Entry, string Target)[] all =
        [
            (Hlsl, "VsFull", "vs_5_0"), (Hlsl, "PsMask", "ps_5_0"), (Hlsl, "PsXray", "ps_5_0"), (Hlsl, "PsLight", "ps_5_0"),
            (Hlsl, "PsOutline", "ps_5_0"), (Hlsl, "PsPixel", "ps_5_0"), (Hlsl, "PsMaterial", "ps_5_0"), (Hlsl, "PsSlime", "ps_5_0"),
            (LqHlsl, "PsLiquid", "ps_5_0"),
            (RayHlsl, "VsFull", "vs_5_0"), (RayHlsl, "PsGi", "ps_5_0"), (RayHlsl, "PsTemporal", "ps_5_0"), (RayHlsl, "PsDenoise", "ps_5_0"),
            (RayHlsl, "PsRefl", "ps_5_0"), (RayHlsl, "PsComposite", "ps_5_0"), (RayHlsl, "PsShadow", "ps_5_0"),
            (ScreenHlsl, "VsFull", "vs_5_0"), (ScreenHlsl, "PsAo", "ps_5_0"), (ScreenHlsl, "PsAoBlur", "ps_5_0"), (ScreenHlsl, "PsPrep", "ps_5_0"),
            (ScreenHlsl, "PsBloomDown", "ps_5_0"), (ScreenHlsl, "PsBlurH", "ps_5_0"), (ScreenHlsl, "PsBlurV", "ps_5_0"), (ScreenHlsl, "PsFinal", "ps_5_0"),
            (VolHlsl, "VsBlob", "vs_5_0"), (VolHlsl, "PsBlob", "ps_5_0"), ("#define SURFACE_ONLY 1\n" + VolHlsl, "PsDecal", "ps_5_0"),
            (VolHlsl, "PsDecal", "ps_5_0"), (VolHlsl, "PsNull", "ps_5_0"),
        ];
        Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int fresh = 0, failed = 0;
            foreach(var (source, entry, target) in all)
            {
                try
                {
                    string key = CacheKey(source, entry, target);
                    bool onDisk = System.IO.File.Exists(System.IO.Path.Combine(CacheDir, key + ".cso"));
                    CompiledCode(source, entry, target);
                    if(!onDisk)
                        fresh++;
                }
                catch
                {
                    failed++;
                }
            }
            CacheNote = $"effect shaders ready: {all.Length - failed} of {all.Length} ({fresh} compiled now, the rest from the cache) in {clock.ElapsedMilliseconds} ms";
            Plugin.Log.Information("Limber: " + CacheNote);
        });
    }

    private static void Setup()
    {
        var device = Device();
        if(device == 0)
            throw new InvalidOperationException("no device");
        _vsFull = Compile("VsFull", "vs_5_0");
        _psMask = Compile("PsMask", "ps_5_0");
        _psXray = Compile("PsXray", "ps_5_0");
        _psLight = Compile("PsLight", "ps_5_0");
        _psOutline = Compile("PsOutline", "ps_5_0");
        _psPixel = Compile("PsPixel", "ps_5_0");
        _psMaterial = Compile("PsMaterial", "ps_5_0");
        _psSlime = Compile("PsSlime", "ps_5_0");

        nint o = 0;
        var cbDesc = new BufferDesc { ByteWidth = (uint)((sizeof(Constants) + 15) / 16 * 16), Usage = UsageDynamic, BindFlags = BindConstant, CpuAccessFlags = CpuWrite };
        _cb = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cbDesc, null, &o), o, "constants");
        var mDesc = new BufferDesc { ByteWidth = 16, Usage = UsageDynamic, BindFlags = BindConstant, CpuAccessFlags = CpuWrite };
        nint mo = 0;
        _maskCb = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &mDesc, null, &mo), mo, "mask constants");

        nint MakeBlend(RtBlend rt)
        {
            var b = new BlendDesc { RT0 = rt };
            nint s = 0;
            return Check(((delegate* unmanaged[Stdcall]<nint, BlendDesc*, nint*, int>)V(device, 20))(device, &b, &s), s, "blend");
        }
        _blendAdd = MakeBlend(new RtBlend { BlendEnable = 1, Src = 2, Dest = 2, Op = 1, SrcAlpha = 1, DestAlpha = 2, OpAlpha = 1, WriteMask = 0x7 });
        _blendSolid = MakeBlend(new RtBlend { BlendEnable = 0, Src = 2, Dest = 1, Op = 1, SrcAlpha = 2, DestAlpha = 1, OpAlpha = 1, WriteMask = 0x7 });
        _blendWrite = MakeBlend(new RtBlend { BlendEnable = 0, Src = 2, Dest = 1, Op = 1, SrcAlpha = 2, DestAlpha = 1, OpAlpha = 1, WriteMask = 0xF });
        _blendNoColour = MakeBlend(new RtBlend { BlendEnable = 0, Src = 2, Dest = 1, Op = 1, SrcAlpha = 2, DestAlpha = 1, OpAlpha = 1, WriteMask = 0 });
        _blendAlpha = MakeBlend(new RtBlend { BlendEnable = 1, Src = 5, Dest = 6, Op = 1, SrcAlpha = 1, DestAlpha = 2, OpAlpha = 1, WriteMask = 0x7 });

        nint MakeDepth(bool on, int func)
        {
            var d = new DepthDesc
            {
                DepthEnable = on ? 1 : 0, WriteMask = 0, Func = func, StencilEnable = 0, StencilMasks = 0xFFFF,
                Front = new StencilOp { Fail = 1, DepthFail = 1, Pass = 1, Func = 8 }, Back = new StencilOp { Fail = 1, DepthFail = 1, Pass = 1, Func = 8 },
            };
            nint ds = 0;
            return Check(((delegate* unmanaged[Stdcall]<nint, DepthDesc*, nint*, int>)V(device, 21))(device, &d, &ds), ds, "depth state");
        }
        _depthOff = MakeDepth(false, 8);
        _depthEqual = MakeDepth(true, 3);
        // (Limber's own depth for a hidden body: nearest wins; 4 less or equal, 7 greater or equal for depth that runs backwards)
        var dw = new DepthDesc
        {
            DepthEnable = 1, WriteMask = 1, Func = 4, StencilEnable = 0, StencilMasks = 0xFFFF,
            Front = new StencilOp { Fail = 1, DepthFail = 1, Pass = 1, Func = 8 }, Back = new StencilOp { Fail = 1, DepthFail = 1, Pass = 1, Func = 8 },
        };
        nint dws = 0;
        _depthOwn = Check(((delegate* unmanaged[Stdcall]<nint, DepthDesc*, nint*, int>)V(device, 21))(device, &dw, &dws), dws, "depth state");
        dw.Func = 7;
        nint dwr = 0;
        _depthOwnR = Check(((delegate* unmanaged[Stdcall]<nint, DepthDesc*, nint*, int>)V(device, 21))(device, &dw, &dwr), dwr, "depth state");

        var r = new RasterDesc { Fill = 3, Cull = 1, DepthClip = 1 };
        nint rs = 0;
        _rasterNone = Check(((delegate* unmanaged[Stdcall]<nint, RasterDesc*, nint*, int>)V(device, 22))(device, &r, &rs), rs, "rasterizer");

        EnsureLooks(16);
        // (what a shader resource view's class looks like: how the game's own are recognised in its memory)
        _srvClass = *(nint*)_looksSrv;
    }

    private static void EnsureLooks(int count)
    {
        if(count <= _looksCap && _looksBuf != 0)
            return;
        Release(_looksSrv);
        Release(_looksBuf);
        int cap = Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)count));
        var device = Device();
        var desc = new BufferDesc { ByteWidth = (uint)(cap * sizeof(LookGpu)), Usage = UsageDynamic, BindFlags = BindSrv, CpuAccessFlags = CpuWrite, MiscFlags = MiscStructured, StructureByteStride = (uint)sizeof(LookGpu) };
        nint b = 0;
        _looksBuf = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &desc, null, &b), b, "looks");
        var srv = new BufferSrvDesc { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = (uint)cap };
        nint v = 0;
        _looksSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, BufferSrvDesc*, nint*, int>)V(device, 7))(device, _looksBuf, &srv, &v), v, "looks view");
        _looksCap = cap;
    }

    private static void EnsureFx(int count)
    {
        if(count <= _fxCap && _fxBuf != 0)
            return;
        Release(_fxSrv);
        Release(_fxBuf);
        int cap = Math.Max(16, (int)BitOperations.RoundUpToPowerOf2((uint)count));
        var device = Device();
        var desc = new BufferDesc { ByteWidth = (uint)(cap * sizeof(FxGpu)), Usage = UsageDynamic, BindFlags = BindSrv, CpuAccessFlags = CpuWrite, MiscFlags = MiscStructured, StructureByteStride = (uint)sizeof(FxGpu) };
        nint b = 0;
        _fxBuf = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &desc, null, &b), b, "material effects");
        var srv = new BufferSrvDesc { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = (uint)cap };
        nint v = 0;
        _fxSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, BufferSrvDesc*, nint*, int>)V(device, 7))(device, _fxBuf, &srv, &v), v, "material effects view");
        _fxCap = cap;
    }

    // The masks, the game depth's size.
    private static void EnsureMasks(uint w, uint h)
    {
        if(_maskARtv != 0 && _maskW == w && _maskH == h)
            return;
        foreach(var o in new[] { _maskARtv, _maskASrv, _maskA, _maskBRtv, _maskBSrv, _maskB, _ownDsv, _ownDepth })
            Release(o);
        _maskA = _maskARtv = _maskASrv = _maskB = _maskBRtv = _maskBSrv = _ownDsv = _ownDepth = 0;
        var device = Device();
        (nint Tex, nint Rtv, nint Srv) Make(uint format, string what)
        {
            var desc = new Texture2DDesc { Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = format, SampleCount = 1, Usage = UsageDefault, BindFlags = BindSrv | BindRt };
            nint t = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(device, 5))(device, &desc, null, &t), t, what);
            nint rt = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 9))(device, t, null, &rt), rt, what + " target");
            nint sv = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 7))(device, t, null, &sv), sv, what + " view");
            return (t, rt, sv);
        }
        (_maskA, _maskARtv, _maskASrv) = Make(FormatR32G32F, "mask");
        (_maskB, _maskBRtv, _maskBSrv) = Make(FormatR8, "see-through mask");
        var dd = new Texture2DDesc { Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = 40, SampleCount = 1, Usage = UsageDefault, BindFlags = 0x40 };
        nint dt = 0;
        _ownDepth = Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(device, 5))(device, &dd, null, &dt), dt, "depth");
        nint dv = 0;
        _ownDsv = Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 10))(device, _ownDepth, null, &dv), dv, "depth view");
        _maskW = w;
        _maskH = h;
        ClearMasks(Context());
    }

    private static void ClearMasks(nint c)
    {
        if(c == 0)
            return;
        float* zero = stackalloc float[4];
        if(_maskARtv != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)V(c, 50))(c, _maskARtv, zero);
        if(_maskBRtv != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, void>)V(c, 50))(c, _maskBRtv, zero);
        if(_ownDsv != 0)
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, float, byte, void>)V(c, 53))(c, _ownDsv, 1, _reversed ? 0f : 1f, 0);
    }

    // ---- Which of the game's draws are the chosen characters' (by their own bone matrices) and which look each gets

    private sealed class Entry
    {
        public (uint Start, uint Count, int Look)[] Ranges = [];
        public int Fallback = -1;
        public bool SeeThrough;
        public string File = "";
        /// <summary>A character the monitors draw live (LiveCharacters): its draws are run again from the camera prop.</summary>
        public bool Live;
        /// <summary>A character with Climax liquid on it (see EffectRenderer.Liquid).</summary>
        public bool Liquid;
    }

    // Draws of a chosen character that matched none of the model's meshes (for the log: which file, where its indices start).
    private static readonly ConcurrentDictionary<(string File, uint Start), byte> Unmatched = new();
    private static readonly HashSet<(string, uint)> UnmatchedLogged = new();

    // a bone matrix buffer's view -> what's drawn with it
    private static volatile Dictionary<nint, Entry> _map = new();

    private sealed class ModelData
    {
        public List<(uint Start, uint Count, int Table, string Part)> Meshes = new();
    }

    private static readonly ConcurrentDictionary<string, Task<ModelData?>> Models = new(StringComparer.OrdinalIgnoreCase);

    private static ModelData? ReadModel(string file)
    {
        try
        {
            var data = Limber.UI.LimberTab.ReadModelFile(file);
            if(data == null)
                return null;
            var result = new ModelData();
            // (a penis model worn as gear: its own part, the skin's look where that look asks for it, gear otherwise)
            bool penis = Shaders.IsPenisModel(data);
            foreach(var (_, start, count, table, material) in MdlRigger.MeshRanges(data, 0))
                result.Meshes.Add((start, count, table, MdlRigger.IsSkinMaterial(material) ? "Skin" : penis ? "Penis" : Shaders.PartOf(material, 0, false)));
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static ModelData? ModelOf(string file)
    {
        if(Models.Count > 256)
            Models.Clear();
        var task = Models.GetOrAdd(file, f => Task.Run(() => ReadModel(f)));
        if(!task.IsCompleted)
            return null;
        try
        {
            return task.Result;
        }
        catch
        {
            return null;
        }
    }

    // A bone table's ring buffers -> their shader resource views (found in the game's objects by their class; only views
    // of buffers).
    // (with what the table pointed at when its views were found: a table at the same address after an appearance change
    // is a new model's, often at the old one's address, and its views are new ones; the old ones may be freed)
    private static readonly Dictionary<nint, (long Sig, nint[] Views, int Seen)> ViewsOf = new();
    private static int _frame;

    /// <summary>Bone tables' views checked against what the table points at now (off: as before, for the research console).</summary>
    public static bool CheckViews = true;
    public static int CachedTables => ViewsOf.Count;
    public static int Rescans { get; private set; }

    private static long TableSig(nint table)
    {
        long sig = 17;
        for(int k = 0; k < 4; k++)
            sig = sig * 31 + SafeMemory.ReadPointer(table + 0x90 + k * 8);
        return sig;
    }
    private static readonly HashSet<string> Reported = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsBufferView(nint view)
    {
        nint res = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(view, 7))(view, &res);
        if(res == 0)
            return false;
        int dimension = 0;
        ((delegate* unmanaged[Stdcall]<nint, int*, void>)V(res, 7))(res, &dimension);
        Release(res);
        return dimension == 1;
    }

    private static nint[] TableViews(nint table)
    {
        long sig = TableSig(table);
        if(ViewsOf.TryGetValue(table, out var known) && known.Views.Length > 0)
        {
            bool good = !CheckViews || known.Sig == sig && known.Views.All(v => SafeMemory.Plausible(v) && SafeMemory.ReadPointer(v) == _srvClass);
            if(good)
            {
                ViewsOf[table] = (known.Sig, known.Views, _frame);
                return known.Views;
            }
            Rescans++;
        }
        var found = new List<nint>();
        void Scan(nint at, int bytes, int depth)
        {
            if(!SafeMemory.Plausible(at))
                return;
            for(int off = 0; off + 8 <= bytes; off += 8)
            {
                nint p = SafeMemory.ReadPointer(at + off);
                if(!SafeMemory.Plausible(p))
                    continue;
                if(SafeMemory.ReadPointer(p) == _srvClass)
                {
                    if(!found.Contains(p) && IsBufferView(p))
                        found.Add(p);
                }
                else if(depth > 0)
                    Scan(p, 0x80, depth - 1);
            }
        }
        for(int k = 0; k < 4; k++)
            Scan(SafeMemory.ReadPointer(table + 0x90 + k * 8), 0x100, 0);
        if(found.Count == 0)
            for(int k = 0; k < 4; k++)
                Scan(SafeMemory.ReadPointer(table + 0x90 + k * 8), 0x100, 1);
        var views = found.ToArray();
        ViewsOf[table] = (sig, views, _frame);
        return views;
    }

    private static readonly List<LookGpu> _looks = new();
    private static float _widest, _block, _slime;
    private static readonly List<FxGpu> _fx = new();
    private static readonly List<bool> _hide = new();

    // A setting of a material effect (one it was saved without: its default).
    private static float Par(MaterialFx f, int i)
    {
        if(f.P is { } p && i < p.Length)
            return p[i];
        var d = MaterialFx.DefOf(f.Kind);
        return d != null && i < d.Params.Length ? d.Params[i].Default : 0f;
    }

    private static LookGpu ToGpu(ShaderLook l)
    {
        Vector3 C(float[]? a, Vector3 d) => a is { Length: >= 3 } ? new Vector3(a[0], a[1], a[2]) : d;
        return new LookGpu
        {
            Light = new Vector4(C(l.Light, new(1f, 0.55f, 0.85f)), Math.Max(0f, l.LightStrength) * Shaders.Alpha(l.Light)),
            Rim = new Vector4(C(l.Rim, new(0.55f, 0.8f, 1f)), Math.Max(0f, l.RimStrength) * Shaders.Alpha(l.Rim)),
            Outline = new Vector4(C(l.Outline, Vector3.Zero), Shaders.Alpha(l.Outline) > 0f ? Math.Clamp(l.OutlineWidth, 0f, 20f) : 0f),
            Misc = new Vector4(Math.Clamp(l.RimTightness, 0.5f, 12f), Math.Max(0f, l.Pulse), l.SeeThrough ? 1f : 0f, Shaders.Alpha(l.Outline)),
            Extra = new Vector4(Math.Clamp(l.Pixelate, 0f, 64f), l.GameBoy ? 1f : 0f, 0f, 0f),
        };
    }

    // The map for the next frame's draws, and the looks.
    private static void BuildMap(IReadOnlyList<Shaders.EffectTarget> targets)
    {
        var map = new Dictionary<nint, Entry>();
        var shared = new HashSet<nint>();
        _frame++;
        // (tables nobody has had for a few seconds: their models are gone)
        if(CheckViews && (_frame & 255) == 0)
            foreach(var (table, known) in ViewsOf.ToArray())
                if(_frame - known.Seen > 240)
                    ViewsOf.Remove(table);
        _looks.Clear();
        _hide.Clear();
        _fx.Clear();
        _widest = 0f;
        _block = 0f;
        _slime = 0f;
        foreach(var target in targets)
        {
            var gameObject = ActorSkeleton.GetObject(target.Index);
            if(gameObject == null || (nint)gameObject != target.Address || gameObject->DrawObject == null)
                continue;
            var lookOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // (the material Glow can't light skin, the game's skin shader has no glow: for skin, that look's drawn light
            // takes it instead)
            var skinOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var glowOnlyOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var defOf = new Dictionary<string, ShaderLook>(StringComparer.OrdinalIgnoreCase);
            bool seeThrough = false;
            foreach(var l in target.Looks.Where(l => l.Enabled && l.HasEffects()).OrderBy(l => l.Part == "All" ? 0 : 1))
            {
                lookOf[l.Part] = _looks.Count;
                defOf[l.Part] = l;
                var g = ToGpu(l);
                int fxFirst = _fx.Count;
                foreach(var f in (l.Fx ?? new()).Where(f => f.On).Take(8))
                {
                    int kind = MaterialFx.IdOf(f.Kind);
                    if(kind <= 0)
                        continue;
                    if(kind == 13 && f.P is { Length: > 3 } && f.P[3] > 0.5f)
                        _slime = MathF.Max(_slime, f.P[3]);
                    _fx.Add(new FxGpu
                    {
                        Head = new Vector4(kind, Math.Clamp(f.Strength, 0f, 1f), f.Speed, 0f),
                        A = new Vector4(MaterialFx.Colour(f.A), MaterialFx.Opacity(f.A)),
                        B = new Vector4(MaterialFx.Colour(f.B), MaterialFx.Opacity(f.B)),
                        P = new Vector4(Par(f, 0), Par(f, 1), Par(f, 2), Par(f, 3)),
                        Q = new Vector4(Par(f, 4), Par(f, 5), Par(f, 6), Par(f, 7)),
                    });
                }
                g.Extra.Z = fxFirst;
                g.Extra.W = _fx.Count - fxFirst;
                g.Origin = new Vector4(gameObject->Position.X, gameObject->Position.Y, gameObject->Position.Z, Math.Clamp(l.Roundness, 0f, 10f) * 0.01f);
                _looks.Add(g);
                _hide.Add(l.HideBody);
                if(l.GlowStrength > 0f)
                {
                    var glow = l.Glow is { Length: >= 3 } gc ? new Vector3(gc[0], gc[1], gc[2]) : Vector3.One;
                    var sg = g;
                    var mixed = sg.Light.W > 0f ? (new Vector3(sg.Light.X, sg.Light.Y, sg.Light.Z) * sg.Light.W + glow * l.GlowStrength) / (sg.Light.W + l.GlowStrength) : glow;
                    float glowAmount = l.GlowStrength * Shaders.Alpha(l.Glow);
                    mixed = sg.Light.W > 0f ? (new Vector3(sg.Light.X, sg.Light.Y, sg.Light.Z) * sg.Light.W + glow * glowAmount) / (sg.Light.W + glowAmount) : glow;
                    sg.Light = new Vector4(mixed, sg.Light.W + glowAmount);
                    skinOf[l.Part] = _looks.Count;
                    _looks.Add(sg);
                    _hide.Add(l.HideBody);
                    // (the glow alone, for a look whose effects are kept off the body but whose material isn't)
                    var go = new LookGpu { Light = new Vector4(glow, glowAmount), Rim = default, Outline = default, Misc = new Vector4(3f, 0f, 0f, 0f), Extra = default, Origin = g.Origin };
                    glowOnlyOf[l.Part] = _looks.Count;
                    _looks.Add(go);
                    _hide.Add(false);
                }
                _widest = MathF.Max(_widest, g.Outline.W);
                _block = MathF.Max(_block, g.Extra.X);
                seeThrough |= l.SeeThrough;
            }
            if(lookOf.Count == 0)
                continue;
            // A part's look: its own, else the one for everything; the effects only where that look lets them (body: skin,
            // face, hair; outfit: gear), and the skin's drawn glow only where its material changes are let on the body.
            int LookFor(string part)
            {
                if(part == "Penis")
                    part = (defOf.TryGetValue("Skin", out var skinDef) ? skinDef : defOf.TryGetValue("All", out var allDef) ? allDef : null) is { PenisToo: true } ? "Skin" : "Gear";
                string from = lookOf.ContainsKey(part) ? part : "All";
                if(!defOf.TryGetValue(from, out var def))
                    return -1;
                bool effects = def.EffectOn(part);
                bool glow = part == "Skin" && def.MaterialOn(part) && skinOf.ContainsKey(from);
                if(effects && glow)
                    return skinOf[from];
                if(effects)
                    return lookOf[from];
                if(glow)
                    return glowOnlyOf[from];
                return -1;
            }
            var cb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)gameObject->DrawObject;
            int slots = SafeMemory.Read<int>((nint)(&cb->SlotCount), 0);
            nint models = SafeMemory.ReadPointer((nint)(&cb->Models));
            if(slots <= 0 || slots > 64 || models == 0)
                continue;
            foreach(var (slot, file) in LiveMesh.ModelFiles((nint)cb))
            {
                if(slot >= slots || !file.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    continue;
                nint model = SafeMemory.ReadPointer(models + slot * 8);
                if(!SafeMemory.Plausible(model))
                    continue;
                var data = ModelOf(file);
                nint list = SafeMemory.ReadPointer(model + 0x58);
                int tables = SafeMemory.Read<int>(model + 0x60, 0);
                if(!SafeMemory.Plausible(list) || tables <= 0 || tables > 16)
                    continue;
                int views = 0;
                for(int t = 0; t < tables; t++)
                {
                    // (a draw that matches none of the meshes: by the model, gear for equipment, the body for the rest)
                    bool gearFile = file.Contains("/equipment/", StringComparison.OrdinalIgnoreCase) || file.Contains("/accessory/", StringComparison.OrdinalIgnoreCase)
                                    || file.Contains("/weapon/", StringComparison.OrdinalIgnoreCase);
                    var entry = new Entry { Fallback = LookFor(gearFile ? "Gear" : "Skin"), SeeThrough = seeThrough, File = file };
                    // (every mesh of the model: where their indices start tells them apart, whichever bone table they use)
                    if(data != null)
                        entry.Ranges = data.Meshes.Select(m => (m.Start, m.Count, LookFor(m.Part))).ToArray();
                    foreach(var view in TableViews(list + t * 0xE0))
                    {
                        // (a view found under more than one table isn't one character's own: left out)
                        if(!map.TryAdd(view, entry))
                            shared.Add(view);
                        views++;
                    }
                }
                if(Reported.Add(file))
                    Plugin.Log.Information($"Limber: effects on {file}: {tables} bone tables, {views} of the game's views found for them");
            }
        }
        // the characters the monitors draw live: their bone tables' views marked (added if no effect chose them)
        var liveSeen = new HashSet<nint>();
        foreach(var (address, index) in LiveCharacters.Targets)
        {
            var go = LiveCharacters.Resolve(address, index);
            if(go == null || go->DrawObject == null)
                continue;
            var lcb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)go->DrawObject;
            int lslots = SafeMemory.Read<int>((nint)(&lcb->SlotCount), 0);
            nint lmodels = SafeMemory.ReadPointer((nint)(&lcb->Models));
            if(lslots <= 0 || lslots > 64 || lmodels == 0)
                continue;
            foreach(var (slot, file) in LiveMesh.ModelFiles((nint)lcb))
            {
                if(slot >= lslots || !file.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    continue;
                nint model = SafeMemory.ReadPointer(lmodels + slot * 8);
                if(!SafeMemory.Plausible(model))
                    continue;
                nint list = SafeMemory.ReadPointer(model + 0x58);
                int tables = SafeMemory.Read<int>(model + 0x60, 0);
                if(!SafeMemory.Plausible(list) || tables <= 0 || tables > 16)
                    continue;
                for(int t = 0; t < tables; t++)
                {
                    Entry? fresh = null;
                    foreach(var view in TableViews(list + t * 0xE0))
                    {
                        if(!liveSeen.Add(view))
                        {
                            shared.Add(view);
                            continue;
                        }
                        if(map.TryGetValue(view, out var have))
                            have.Live = true;
                        else
                            map[view] = fresh ??= new Entry { Fallback = -1, File = file, Live = true };
                    }
                }
            }
        }
        // the characters with liquid on them: their bone tables' views marked too
        foreach(var (address, index) in LiquidTargets)
        {
            var go = ActorSkeleton.GetObject(index);
            if(go == null || (nint)go != address || go->DrawObject == null)
                continue;
            var qcb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)go->DrawObject;
            int qslots = SafeMemory.Read<int>((nint)(&qcb->SlotCount), 0);
            nint qmodels = SafeMemory.ReadPointer((nint)(&qcb->Models));
            if(qslots <= 0 || qslots > 64 || qmodels == 0)
                continue;
            foreach(var (slot, file) in LiveMesh.ModelFiles((nint)qcb))
            {
                // (the hair too: the liquid waits until all of her has been drawn, or the hair is drawn over it)
                if(slot >= qslots || !file.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    continue;
                nint model = SafeMemory.ReadPointer(qmodels + slot * 8);
                if(!SafeMemory.Plausible(model))
                    continue;
                nint list = SafeMemory.ReadPointer(model + 0x58);
                int tables = SafeMemory.Read<int>(model + 0x60, 0);
                if(!SafeMemory.Plausible(list) || tables <= 0 || tables > 16)
                    continue;
                for(int t = 0; t < tables; t++)
                {
                    Entry? fresh = null;
                    foreach(var view in TableViews(list + t * 0xE0))
                    {
                        if(map.TryGetValue(view, out var have))
                            have.Liquid = true;
                        else
                            map[view] = fresh ??= new Entry { Fallback = -1, File = file, Liquid = true };
                    }
                }
            }
        }
        foreach(var view in shared)
            map.Remove(view);
        BuildProps();
        Views = map.Count + _vbMap.Count;
        foreach(var (key, _) in Unmatched)
            if(UnmatchedLogged.Add(key))
                Plugin.Log.Information($"Limber: effects: a draw of {key.File} starting at index {key.Start} matched none of its meshes");
        _hidden = _hide.ToArray();
        _map = map;
        if(map.Count > 0 || _vbMap.Count > 0)
            EnsureHooks();
        SetHooks(map.Count > 0 || _vbMap.Count > 0);
    }

    // ---- Props (Scene > Props, Koikatsu props): drawn effects on them too
    //
    // A prop has no bones, so its draws can't be told by their bone tables as a character's are: they're told by the
    // vertex buffer bound instead. Each prop part's buffers are found once (on a worker thread, as Koikatsu props find
    // theirs), then looked up through where the game reads them every frame (a Koikatsu prop's is Limber's own copy).
    // One model placed twice, or the same item in the world, shares its buffers: they get the look too.

    /// <summary>A placed prop with drawn effects on (framework thread writes, render thread reads).</summary>
    public sealed record PropTarget(nint[] Objects, string[] Paths, Vector3 Origin, ShaderLook[] Looks);

    public static volatile IReadOnlyList<PropTarget> PropTargets = Array.Empty<PropTarget>();

    // a vertex buffer -> what's drawn with it (render thread)
    private static volatile Dictionary<nint, Entry> _vbMap = new();
    // each prop part's search and buffers found (render thread)
    private sealed class PropFind
    {
        public LiveMesh.Search? Search;
        public List<LiveMesh.Found> Found = new();
        public int Tries, Wait;
        public int Seen;
    }
    private static readonly Dictionary<nint, PropFind> PropFinds = new();
    private static int _propFrame;

    /// <summary>Props with effects on, and how many of their buffers are known (for the page and the console).</summary>
    public static string PropStatus { get; private set; } = "";

    private static void BuildProps()
    {
        var targets = PropTargets;
        var vb = new Dictionary<nint, Entry>();
        _propFrame++;
        int parts = 0, known = 0;
        foreach(var t in targets)
        {
            // its look for the props' part (Gear: they're things), else for everything
            var l = t.Looks.Where(x => x.Enabled && x.HasEffects()).FirstOrDefault(x => x.Part.Equals("Gear", StringComparison.OrdinalIgnoreCase))
                    ?? t.Looks.Where(x => x.Enabled && x.HasEffects()).FirstOrDefault(x => x.Part.Equals("All", StringComparison.OrdinalIgnoreCase));
            if(l == null || !l.EffectOn("Gear"))
                continue;
            var g = ToGpu(l);
            int fxFirst = _fx.Count;
            foreach(var f in (l.Fx ?? new()).Where(f => f.On).Take(8))
            {
                int kind = MaterialFx.IdOf(f.Kind);
                if(kind <= 0)
                    continue;
                _fx.Add(new FxGpu
                {
                    Head = new Vector4(kind, Math.Clamp(f.Strength, 0f, 1f), f.Speed, 0f),
                    A = new Vector4(MaterialFx.Colour(f.A), MaterialFx.Opacity(f.A)),
                    B = new Vector4(MaterialFx.Colour(f.B), MaterialFx.Opacity(f.B)),
                    P = new Vector4(Par(f, 0), Par(f, 1), Par(f, 2), Par(f, 3)),
                    Q = new Vector4(Par(f, 4), Par(f, 5), Par(f, 6), Par(f, 7)),
                });
            }
            g.Extra.Z = fxFirst;
            g.Extra.W = _fx.Count - fxFirst;
            g.Origin = new Vector4(t.Origin, Math.Clamp(l.Roundness, 0f, 10f) * 0.01f);
            if(l.GlowStrength > 0f)
            {
                // (no glowing material on a prop: its glow drawn as light)
                var glow = l.Glow is { Length: >= 3 } gc ? new Vector3(gc[0], gc[1], gc[2]) : Vector3.One;
                float amount = l.GlowStrength * Shaders.Alpha(l.Glow);
                g.Light = g.Light.W > 0f ? new Vector4((new Vector3(g.Light.X, g.Light.Y, g.Light.Z) * g.Light.W + glow * amount) / (g.Light.W + amount), g.Light.W + amount) : new Vector4(glow, amount);
            }
            int look = _looks.Count;
            _looks.Add(g);
            _hide.Add(l.HideBody);
            _widest = MathF.Max(_widest, g.Outline.W);
            _block = MathF.Max(_block, g.Extra.X);
            var entry = new Entry { Fallback = look, SeeThrough = l.SeeThrough, File = "prop" };
            for(int i = 0; i < t.Objects.Length && i < t.Paths.Length; i++)
            {
                nint obj = t.Objects[i];
                if(obj == 0)
                    continue;
                parts++;
                if(!PropFinds.TryGetValue(obj, out var find))
                    PropFinds[obj] = find = new PropFind();
                find.Seen = _propFrame;
                if(find.Found.Count == 0)
                {
                    if(find.Search != null)
                    {
                        if(find.Search.Done)
                        {
                            find.Found = find.Search.Take().Where(f => f.IsVertex).ToList();
                            find.Search = null;
                            if(find.Found.Count == 0)
                                find.Wait = 60 * Math.Min(++find.Tries, 10);
                        }
                    }
                    else if(find.Wait-- <= 0 && find.Tries < 20)
                    {
                        nint handle = SafeMemory.ReadPointer((nint)(&((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject*)obj)->ModelResourceHandle));
                        find.Search = handle != 0 ? LiveMesh.ProbeFromInBackground([obj, handle], t.Paths[i]) : null;
                        if(find.Search == null)
                            find.Wait = 60;
                    }
                }
                if(find.Found.Count > 0)
                    known++;
                foreach(var f in find.Found)
                    // (where the game reads it now: a Koikatsu prop's buffer is swapped for Limber's copy)
                    if(SafeMemory.TryRead<nint>(f.Holder, out var held) && held != 0)
                        vb[held] = entry;
            }
        }
        // (parts gone: forgotten)
        if((_propFrame & 127) == 0)
            foreach(var (obj, find) in PropFinds.ToArray())
                if(_propFrame - find.Seen > 120)
                    PropFinds.Remove(obj);
        PropStatus = targets.Count == 0 ? "" : $"{targets.Count} prop(s) with effects: {known} of {parts} part(s) found, {vb.Count} buffer(s)";
        _vbMap = vb;
    }

    // The vertex buffer bound for this draw, if it's a prop's.
    private static Entry? PropOf(nint ctx)
    {
        var vbs = _vbMap;
        if(vbs.Count == 0)
            return null;
        nint buffer = 0;
        uint stride = 0, offset = 0;
        // IAGetVertexBuffers (slot 0)
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)V(ctx, 79))(ctx, 0, 1, &buffer, &stride, &offset);
        if(buffer == 0)
            return null;
        Release(buffer);
        return vbs.TryGetValue(buffer, out var e) ? e : null;
    }

    // ---- The game's draws, marked as they happen

    private delegate void DrawIndexedDelegate(nint ctx, uint count, uint start, int baseVertex);
    private delegate void DrawIndexedInstancedDelegate(nint ctx, uint count, uint instances, uint start, int baseVertex, uint startInstance);

    private static Hook<DrawIndexedDelegate>? _drawIndexed;
    private static Hook<DrawIndexedInstancedDelegate>? _drawIndexedInstanced;
    private delegate void SetTargetsDelegate(nint ctx, uint count, nint* rtvs, nint dsv);
    private delegate void SetTargetsUavDelegate(nint ctx, uint count, nint* rtvs, nint dsv, uint uavStart, uint uavCount, nint* uavs, uint* counts);
    private static Hook<SetTargetsDelegate>? _setTargets;
    private static Hook<SetTargetsUavDelegate>? _setTargetsUav;

    // The game turns to another picture: if the liquid is waiting for the one it's leaving, it's drawn now.
    private static void SetTargetsDetour(nint ctx, uint count, nint* rtvs, nint dsv)
    {
        System.Threading.Interlocked.Increment(ref _inDetour);
        try
        {
            if(_gPendingFrame == _lqFrame && !_volInside)
                VolTargetsG(ctx, count == 0 || rtvs == null ? 0 : rtvs[0]);
            if(_volPendingFrame == _lqFrame && !_volInside)
                VolTargets(ctx, count == 0 || rtvs == null ? 0 : rtvs[0]);
            _setTargets!.Original(ctx, count, rtvs, dsv);
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _inDetour);
        }
    }

    private static void SetTargetsUavDetour(nint ctx, uint count, nint* rtvs, nint dsv, uint uavStart, uint uavCount, nint* uavs, uint* counts)
    {
        System.Threading.Interlocked.Increment(ref _inDetour);
        try
        {
            // (count 0xFFFFFFFF: the targets are kept as they are)
            if(_gPendingFrame == _lqFrame && !_volInside && count != 0xFFFFFFFF)
                VolTargetsG(ctx, count == 0 || rtvs == null ? 0 : rtvs[0]);
            if(_volPendingFrame == _lqFrame && !_volInside && count != 0xFFFFFFFF)
                VolTargets(ctx, count == 0 || rtvs == null ? 0 : rtvs[0]);
            _setTargetsUav!.Original(ctx, count, rtvs, dsv, uavStart, uavCount, uavs, counts);
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _inDetour);
        }
    }

    private static bool _hookTried;
    private static int _marked;
    private static nint _mainDepth;

    private static void EnsureHooks()
    {
        if(_hookTried)
            return;
        _hookTried = true;
        try
        {
            var c = Context();
            if(c == 0)
                return;
            _drawIndexed = Plugin.GameInterop.HookFromAddress<DrawIndexedDelegate>(V(c, 12), DrawIndexedDetour);
            _drawIndexedInstanced = Plugin.GameInterop.HookFromAddress<DrawIndexedInstancedDelegate>(V(c, 20), DrawIndexedInstancedDetour);
            _setTargets = Plugin.GameInterop.HookFromAddress<SetTargetsDelegate>(V(c, 33), SetTargetsDetour);
            _setTargetsUav = Plugin.GameInterop.HookFromAddress<SetTargetsUavDelegate>(V(c, 34), SetTargetsUavDetour);
        }
        catch(Exception e)
        {
            _error = "couldn't watch the game's draws: " + e.Message;
            _failed = true;
            Plugin.Log.Warning(e, "Limber: the shader effects can't watch the game's draws");
        }
    }

    // Research (the terrain scan): the draws watched whether or not anything has an effect on.
    private static volatile bool _keepHooks;

    internal static void WatchDraws(bool on)
    {
        _keepHooks = on;
        if(on)
        {
            EnsureHooks();
            SetHooks(true);
        }
        else
            SetHooks(_map.Count > 0);
    }

    /// <summary>The terrain's scaling went on or off: the draws watched (or not) to match.</summary>
    internal static void RefreshHooks()
    {
        if(TerrainScale.On)
            EnsureHooks();
        SetHooks(_map.Count > 0);
    }

    private static void SetHooks(bool on)
    {
        on |= _keepHooks || TerrainScale.On;
        try
        {
            if(on)
            {
                if(_drawIndexed is { IsEnabled: false })
                    _drawIndexed.Enable();
                if(_drawIndexedInstanced is { IsEnabled: false })
                    _drawIndexedInstanced.Enable();
                if(_setTargets is { IsEnabled: false })
                    _setTargets.Enable();
                if(_setTargetsUav is { IsEnabled: false })
                    _setTargetsUav.Enable();
            }
            else
            {
                if(_drawIndexed is { IsEnabled: true })
                    _drawIndexed.Disable();
                if(_drawIndexedInstanced is { IsEnabled: true })
                    _drawIndexedInstanced.Disable();
                if(_setTargets is { IsEnabled: true })
                    _setTargets.Disable();
                if(_setTargetsUav is { IsEnabled: true })
                    _setTargetsUav.Disable();
            }
        }
        catch
        {
        }
    }

    // How many of the game's draws are inside Limber's code right now (the render thread's). Turning the plugin off
    // waits for none: taking the hooks away under a draw that's still in here crashed the game (25 Nov).
    private static int _inDetour;

    private static void DrawIndexedDetour(nint ctx, uint count, uint start, int baseVertex)
    {
        System.Threading.Interlocked.Increment(ref _inDetour);
        try
        {
            DrawIndexedBody(ctx, count, start, baseVertex);
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _inDetour);
        }
    }

    private static void DrawIndexedInstancedDetour(nint ctx, uint count, uint instances, uint start, int baseVertex, uint startInstance)
    {
        System.Threading.Interlocked.Increment(ref _inDetour);
        try
        {
            DrawIndexedInstancedBody(ctx, count, instances, start, baseVertex, startInstance);
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _inDetour);
        }
    }

    private static void DrawIndexedBody(nint ctx, uint count, uint start, int baseVertex)
    {
        int look = -1;
        bool seeThrough = false, ours = false, live = false;
        if(OtherDraws.Active)
            OtherDraws.NoteIndexed(ctx, false, count, 0);
        if(TerrainScan.Active)
            TerrainScan.OnDraw(ctx, count, false);
        if(TerrainScale.On)
        {
            TerrainScale.OnDraw(ctx);
            TerrainScale.OnInstancedDraw(ctx, 1);
        }
        try
        {
            ours = Which(ctx, start, out look, out seeThrough, out live);
            // a hidden body: not drawn into the picture, only into Limber's depth and mask
            if(ours && Hidden(look) && MarkHidden(ctx, look, seeThrough, () => _drawIndexed!.Original(ctx, count, start, baseVertex)))
                return;
        }
        catch
        {
            // never stop the game drawing
        }
        // (world scale: the grass is drawn through a camera buffer with the scaling in it)
        if(TerrainScale.On && TerrainScale.BeginGrass(ctx))
        {
            _drawIndexed!.Original(ctx, count, start, baseVertex);
            TerrainScale.EndGrass(ctx);
            return;
        }
        _drawIndexed!.Original(ctx, count, start, baseVertex);
        if(_liquidHit)
            LiquidOnDraw(ctx, () => _drawIndexed!.Original(ctx, count, start, baseVertex));
        if(live)
            try
            {
                LiveCharacters.Replay(ctx, () => _drawIndexed!.Original(ctx, count, start, baseVertex));
            }
            catch
            {
            }
        if(!ours)
            return;
        try
        {
            Mark(ctx, look, seeThrough, () => _drawIndexed!.Original(ctx, count, start, baseVertex));
        }
        catch
        {
        }
    }

    private static bool Hidden(int look)
    {
        var hidden = _hidden;
        return look >= 0 && look < hidden.Length && hidden[look];
    }

    private static void DrawIndexedInstancedBody(nint ctx, uint count, uint instances, uint start, int baseVertex, uint startInstance)
    {
        int look = -1;
        bool seeThrough = false, ours = false, live = false;
        if(OtherDraws.Active)
            OtherDraws.NoteIndexed(ctx, true, count, instances);
        if(TerrainScan.Active)
            TerrainScan.OnDraw(ctx, count, true);
        if(TerrainScan.Active)
            TerrainScan.OnInstancedDraw(ctx, count, instances, startInstance);
        if(TerrainScale.On)
        {
            TerrainScale.OnDraw(ctx);
            TerrainScale.OnInstancedDraw(ctx, instances);
        }
        try
        {
            ours = Which(ctx, start, out look, out seeThrough, out live);
            if(ours && Hidden(look) && MarkHidden(ctx, look, seeThrough, () => _drawIndexedInstanced!.Original(ctx, count, instances, start, baseVertex, startInstance)))
                return;
        }
        catch
        {
        }
        _drawIndexedInstanced!.Original(ctx, count, instances, start, baseVertex, startInstance);
        if(_liquidHit)
            LiquidOnDraw(ctx, () => _drawIndexedInstanced!.Original(ctx, count, instances, start, baseVertex, startInstance));
        if(live)
            try
            {
                LiveCharacters.Replay(ctx, () => _drawIndexedInstanced!.Original(ctx, count, instances, start, baseVertex, startInstance));
            }
            catch
            {
            }
        if(!ours)
            return;
        try
        {
            Mark(ctx, look, seeThrough, () => _drawIndexedInstanced!.Original(ctx, count, instances, start, baseVertex, startInstance));
        }
        catch
        {
        }
    }

    // A hidden body's draw (into the main picture only; false: not that, so the game draws it as usual): the game's own
    // draw with no colour into Limber's depth (its own shader still cuts out see-through hair), then the mask against it.
    private static bool MarkHidden(nint c, int look, bool seeThrough, Action draw)
    {
        if(_ownDsv == 0)
            return false;
        nint* rtvs = stackalloc nint[8];
        nint dsv = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)V(c, 89))(c, 8, rtvs, &dsv);
        bool main = false;
        if(dsv != 0)
        {
            nint res = 0;
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(dsv, 7))(dsv, &res);
            main = res != 0 && res == _mainDepth;
            Release(res);
        }
        if(!main)
        {
            for(int i = 0; i < 8; i++)
                Release(rtvs[i]);
            Release(dsv);
            return false;
        }
        nint blend = 0, depth = 0, ps = 0, psCb = 0;
        float* factor = stackalloc float[4];
        uint sampleMask = 0, stencilRef = 0, classes = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, float*, uint*, void>)V(c, 91))(c, &blend, factor, &sampleMask);
        ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, void>)V(c, 92))(c, &depth, &stencilRef);
        ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)V(c, 74))(c, &ps, null, &classes);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 77))(c, 1, 1, &psCb);
        try
        {
            float* none = stackalloc float[4];
            // 1. its depth, with the game's own shaders (no colour anywhere)
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 0, null, _ownDsv);
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendNoColour, none, 0xFFFFFFFF);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _reversed ? _depthOwnR : _depthOwn, 0);
            draw();

            // 2. the mask where that depth is this draw
            Mapped m;
            if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _maskCb, 0, 4, 0, &m) < 0)
                return true;
            *(Vector4*)m.Data = new Vector4(look + 1, 0, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _maskCb, 0);
            nint mcb = _maskCb;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 1, 1, &mcb);
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendWrite, none, 0xFFFFFFFF);
            nint rt = _maskARtv;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rt, _ownDsv);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthEqual, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psMask, null, 0);
            draw();
            if(seeThrough)
            {
                rt = _maskBRtv;
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rt, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthOff, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psXray, null, 0);
                draw();
            }
            _marked++;
            return true;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 8, rtvs, dsv);
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, blend, factor, sampleMask);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, depth, stencilRef);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, ps, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 1, 1, &psCb);
            for(int i = 0; i < 8; i++)
                Release(rtvs[i]);
            Release(dsv);
            Release(blend);
            Release(depth);
            Release(ps);
            Release(psCb);
        }
    }

    // Is this draw one of the chosen characters' meshes? Which look then.
    private static bool Which(nint ctx, uint start, out int look, out bool seeThrough) => Which(ctx, start, out look, out seeThrough, out _);

    private static bool Which(nint ctx, uint start, out int look, out bool seeThrough, out bool live)
    {
        look = -1;
        seeThrough = false;
        live = false;
        _liquidHit = false;
        var map = _map;
        if((map.Count == 0 && _vbMap.Count == 0) || _maskARtv == 0)
            return false;
        if(map.Count == 0)
        {
            var prop = PropOf(ctx);
            if(prop == null)
                return false;
            look = prop.Fallback;
            seeThrough = prop.SeeThrough;
            return look >= 0;
        }
        nint* views = stackalloc nint[16];
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(ctx, 84))(ctx, 0, 16, views);
        Entry? entry = null;
        for(int i = 0; i < 16; i++)
        {
            if(views[i] == 0)
                continue;
            if(entry == null && map.TryGetValue(views[i], out var e))
                entry = e;
            Release(views[i]);
        }
        if(entry == null)
        {
            var prop = PropOf(ctx);
            if(prop == null)
                return false;
            look = prop.Fallback;
            seeThrough = prop.SeeThrough;
            return look >= 0;
        }
        live = entry.Live;
        _liquidHit = entry.Liquid;
        look = entry.Fallback;
        bool matched = false;
        foreach(var (s, c, l) in entry.Ranges)
            if(start >= s && start < s + c)
            {
                look = l;
                matched = true;
                break;
            }
        if(!matched && Unmatched.Count < 64 && entry.Ranges.Length > 0)
            Unmatched.TryAdd((entry.File, start), 0);
        seeThrough = entry.SeeThrough;
        return look >= 0;
    }

    private static void Mark(nint c, int look, bool seeThrough, Action draw)
    {
        // into the main picture only (not shadows or reflections): its depth buffer is the game's own
        nint* rtvs = stackalloc nint[8];
        nint dsv = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)V(c, 89))(c, 8, rtvs, &dsv);
        bool main = false;
        if(dsv != 0)
        {
            nint res = 0;
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(dsv, 7))(dsv, &res);
            main = res != 0 && res == _mainDepth;
            Release(res);
        }
        if(!main)
        {
            for(int i = 0; i < 8; i++)
                Release(rtvs[i]);
            Release(dsv);
            return;
        }
        CbProbe.OnCharacterDraw(c);
        nint blend = 0, depth = 0, ps = 0, psCb = 0;
        float* factor = stackalloc float[4];
        uint sampleMask = 0, stencilRef = 0, classes = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, float*, uint*, void>)V(c, 91))(c, &blend, factor, &sampleMask);
        ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, void>)V(c, 92))(c, &depth, &stencilRef);
        ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)V(c, 74))(c, &ps, null, &classes);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 77))(c, 1, 1, &psCb);
        try
        {
            Mapped m;
            if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _maskCb, 0, 4, 0, &m) < 0)
                return;
            *(Vector4*)m.Data = new Vector4(look + 1, 0, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _maskCb, 0);
            nint mcb = _maskCb;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 1, 1, &mcb);
            float* none = stackalloc float[4];
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendWrite, none, 0xFFFFFFFF);

            // what shows: the same draw again, only where it's what the depth now holds
            nint rt = _maskARtv;
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rt, dsv);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthEqual, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psMask, null, 0);
            draw();
            // what's behind things (for seeing through walls): no depth test
            if(seeThrough)
            {
                rt = _maskBRtv;
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rt, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthOff, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psXray, null, 0);
                draw();
            }
            _marked++;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 8, rtvs, dsv);
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, blend, factor, sampleMask);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, depth, stencilRef);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, ps, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 1, 1, &psCb);
            for(int i = 0; i < 8; i++)
                Release(rtvs[i]);
            Release(dsv);
            Release(blend);
            Release(depth);
            Release(ps);
            Release(psCb);
        }
    }

    // ---- The device's state, kept and put back (for the effects over the picture)

    private struct Saved
    {
        public fixed long Rtv[8];
        public nint Dsv, Blend, Depth, Raster, Vs, Ps, Layout, PsCb;
        public fixed long PsSrv[6];
        public fixed float BlendFactor[4];
        public uint SampleMask, StencilRef, Topology, ViewportCount, VsInstances, PsInstances;
        public Viewport Vp0;
        public fixed long VsClass[256];
        public fixed long PsClass[256];
    }

    private static Saved* _saved;

    private static void Save(nint c)
    {
        if(_saved == null)
            _saved = (Saved*)NativeMemory.AllocZeroed((nuint)sizeof(Saved));
        var s = _saved;
        ((delegate* unmanaged[Stdcall]<nint, uint, long*, nint*, void>)V(c, 89))(c, 8, s->Rtv, &s->Dsv);
        ((delegate* unmanaged[Stdcall]<nint, nint*, float*, uint*, void>)V(c, 91))(c, &s->Blend, s->BlendFactor, &s->SampleMask);
        ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, void>)V(c, 92))(c, &s->Depth, &s->StencilRef);
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(c, 94))(c, &s->Raster);
        s->ViewportCount = 1;
        ((delegate* unmanaged[Stdcall]<nint, uint*, Viewport*, void>)V(c, 95))(c, &s->ViewportCount, &s->Vp0);
        s->VsInstances = 256;
        ((delegate* unmanaged[Stdcall]<nint, nint*, long*, uint*, void>)V(c, 76))(c, &s->Vs, s->VsClass, &s->VsInstances);
        s->PsInstances = 256;
        ((delegate* unmanaged[Stdcall]<nint, nint*, long*, uint*, void>)V(c, 74))(c, &s->Ps, s->PsClass, &s->PsInstances);
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(c, 78))(c, &s->Layout);
        ((delegate* unmanaged[Stdcall]<nint, uint*, void>)V(c, 83))(c, &s->Topology);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 77))(c, 0, 1, &s->PsCb);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, long*, void>)V(c, 73))(c, 0, 6, s->PsSrv);
    }

    private static void Restore(nint c)
    {
        var s = _saved;
        ((delegate* unmanaged[Stdcall]<nint, uint, long*, nint, void>)V(c, 33))(c, 8, s->Rtv, s->Dsv);
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, s->Blend, s->BlendFactor, s->SampleMask);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, s->Depth, s->StencilRef);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 43))(c, s->Raster);
        if(s->ViewportCount > 0)
            ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)V(c, 44))(c, 1, &s->Vp0);
        ((delegate* unmanaged[Stdcall]<nint, nint, long*, uint, void>)V(c, 11))(c, s->Vs, s->VsClass, s->VsInstances);
        ((delegate* unmanaged[Stdcall]<nint, nint, long*, uint, void>)V(c, 9))(c, s->Ps, s->PsClass, s->PsInstances);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 17))(c, s->Layout);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(c, 24))(c, s->Topology);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 0, 1, &s->PsCb);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, long*, void>)V(c, 8))(c, 0, 6, s->PsSrv);
        for(int i = 0; i < 8; i++)
            Release((nint)s->Rtv[i]);
        for(int i = 0; i < 6; i++)
            Release((nint)s->PsSrv[i]);
        for(uint i = 0; i < s->VsInstances; i++)
            Release((nint)s->VsClass[i]);
        for(uint i = 0; i < s->PsInstances; i++)
            Release((nint)s->PsClass[i]);
        foreach(var o in new[] { s->Dsv, s->Blend, s->Depth, s->Raster, s->Vs, s->Ps, s->Layout, s->PsCb })
            Release(o);
        NativeMemory.Clear(s, (nuint)sizeof(Saved));
    }

    private static readonly Guid Texture2DId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    /// <summary>
    /// Once a frame, when the game has drawn it (render thread): the effects from what was marked over the picture, the
    /// masks cleared, and which draws to mark next frame. Nothing when nobody has an effect on.
    /// </summary>
    public static void Draw(IReadOnlyList<Shaders.EffectTarget> targets)
    {
        Drawn = _marked;
        _marked = 0;
        if(_failed)
        {
            if(_map.Count > 0)
            {
                _map = new();
                SetHooks(false);
            }
            return;
        }
        if(targets.Count == 0 && LiveCharacters.Targets.Count == 0 && PropTargets.Count == 0 && LiquidTargets.Count == 0)
        {
            if(_map.Count > 0)
            {
                _map = new();
                SetHooks(false);
                ClearMasks(Context());
            }
            Views = 0;
            return;
        }
        var c = Context();
        var device = Device();
        var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if(c == 0 || device == 0 || kernel == null || kernel->SwapChain == null || kernel->SwapChain->DXGISwapChain == null)
            return;
        nint backTex = 0, backRtv = 0;
        bool saved = false;
        try
        {
            if(_vsFull == 0)
                Setup();
            // the game's depth: what the masks match in size, and how its draws into the picture are told apart
            var rtm = RenderTargetManager.Instance();
            if(rtm == null || rtm->DepthStencil == null || rtm->DepthStencil->D3D11ShaderResourceView == null || rtm->DepthStencil->D3D11Texture2D == null)
                return;
            var ds = rtm->DepthStencil;
            _mainDepth = (nint)ds->D3D11Texture2D;
            Texture2DDesc dd;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(_mainDepth, 10))(_mainDepth, &dd);
            if(dd.SampleCount != 1 || dd.Width == 0 || dd.Height == 0)
            {
                _error = "the game's depth can't be read (multisampled)";
                return;
            }
            _reversed = DepthRunsBackwards();
            bool sameSize = _maskW == dd.Width && _maskH == dd.Height;
            EnsureMasks(dd.Width, dd.Height);
            var looks = _looks.ToArray();

            // 1. the effects from this frame's marks
            if(sameSize && looks.Length > 0)
            {
                var swap = (nint)kernel->SwapChain->DXGISwapChain;
                var iid = Texture2DId;
                nint t = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)V(swap, 9))(swap, 0, &iid, &t);
                if(hr >= 0 && t != 0)
                {
                    backTex = t;
                    Texture2DDesc bd;
                    ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(backTex, 10))(backTex, &bd);
                    nint r = 0;
                    if(bd.Width > 0 && bd.Height > 0 && bd.SampleCount == 1
                       && ((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 9))(device, backTex, null, &r) >= 0 && r != 0)
                    {
                        backRtv = r;
                        uint aw = ds->ActualWidth > 0 ? (uint)ds->ActualWidth : dd.Width, ah = ds->ActualHeight > 0 ? (uint)ds->ActualHeight : dd.Height;
                        var constants = MakeConstants(bd.Width, bd.Height, aw, ah, looks.Length);
                        if(constants != null)
                        {
                            Save(c);
                            saved = true;
                            Composite(c, backRtv, backTex, bd, constants.Value, looks, (nint)ds->D3D11ShaderResourceView);
                            Restore(c);
                            saved = false;
                        }
                    }
                }
            }
            ClearMasks(c);

            // 2. which draws to mark next frame
            BuildMap(targets);
            _error = "";
        }
        catch(Exception e)
        {
            _failed = true;
            _error = e.Message;
            _map = new();
            SetHooks(false);
            Plugin.Log.Warning(e, "Limber: the shader effects can't be drawn");
        }
        finally
        {
            if(saved)
                Restore(c);
            Release(backRtv);
            Release(backTex);
        }
    }

    // A copy of the picture (what the pixelate reads from), the picture's size and format.
    private static bool CopyPicture(nint c, nint backTex, Texture2DDesc bd)
    {
        if(_sceneCopy == 0 || _sceneW != bd.Width || _sceneH != bd.Height || _sceneFormat != bd.Format)
        {
            Release(_sceneCopySrv);
            Release(_sceneCopy);
            _sceneCopySrv = _sceneCopy = 0;
            var device = Device();
            var desc = new Texture2DDesc { Width = bd.Width, Height = bd.Height, MipLevels = 1, ArraySize = 1, Format = bd.Format, SampleCount = 1, Usage = UsageDefault, BindFlags = BindSrv };
            nint t = 0;
            if(((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(device, 5))(device, &desc, null, &t) < 0 || t == 0)
                return false;
            nint v = 0;
            if(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 7))(device, t, null, &v) < 0 || v == 0)
            {
                Release(t);
                return false;
            }
            _sceneCopy = t;
            _sceneCopySrv = v;
            _sceneW = bd.Width;
            _sceneH = bd.Height;
            _sceneFormat = bd.Format;
        }
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(c, 47))(c, _sceneCopy, backTex);
        return true;
    }

    private static void Composite(nint c, nint backRtv, nint backTex, Texture2DDesc bd, Constants constants, LookGpu[] looks, nint sceneSrv)
    {
        bool material = _fx.Count > 0;
        // (nothing drawing into the picture while it's copied)
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 0, null, 0);
        bool copied = (material || _block >= 1f) && CopyPicture(c, backTex, bd);
        bool pixelate = _block >= 1f && copied;
        material &= copied;
        EnsureLooks(looks.Length);
        if(material)
        {
            EnsureFx(_fx.Count);
            Mapped fm;
            if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _fxBuf, 0, 4, 0, &fm) < 0)
                return;
            var fx = _fx.ToArray();
            fixed(FxGpu* p = fx)
                Buffer.MemoryCopy(p, fm.Data, (long)_fxCap * sizeof(FxGpu), (long)fx.Length * sizeof(FxGpu));
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _fxBuf, 0);
        }
        Mapped m;
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _looksBuf, 0, 4, 0, &m) < 0)
            return;
        fixed(LookGpu* p = looks)
            Buffer.MemoryCopy(p, m.Data, (long)_looksCap * sizeof(LookGpu), (long)looks.Length * sizeof(LookGpu));
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _looksBuf, 0);
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _cb, 0, 4, 0, &m) < 0)
            return;
        *(Constants*)m.Data = constants;
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _cb, 0);

        nint* none = stackalloc nint[6];
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, none);
        nint rtv = backRtv;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rtv, 0);
        var vp = new Viewport { Width = bd.Width, Height = bd.Height, MinDepth = 0, MaxDepth = 1 };
        ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)V(c, 44))(c, 1, &vp);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 17))(c, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(c, 24))(c, 4);
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 43))(c, _rasterNone);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthOff, 0);
        nint cb = _cb;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 0, 1, &cb);
        nint* inputs = stackalloc nint[6] { _maskASrv, _maskBSrv, sceneSrv, _looksSrv, copied ? _sceneCopySrv : 0, material ? _fxSrv : 0 };
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, inputs);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 11))(c, _vsFull, null, 0);
        float* zero = stackalloc float[4];

        // the material effects first (they turn the picture there into something else)
        if(material)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendSolid, zero, 0xFFFFFFFF);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psMaterial, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);
            // the rounded slime (over and round the character, blended in at its soft edge)
            if(_slime > 0.5f)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendAlpha, zero, 0xFFFFFFFF);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psSlime, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);
            }
            // (the mosaic reads what they made)
            if(pixelate)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, none);
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 0, null, 0);
                CopyPicture(c, backTex, bd);
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rtv, 0);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, inputs);
            }
        }
        // the mosaic (it replaces the picture there), then the rest over it
        if(pixelate)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendSolid, zero, 0xFFFFFFFF);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psPixel, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);
        }

        // the outline (drawn over), then the light, rim and see-through silhouette (added on)
        if(_widest > 0f)
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendAlpha, zero, 0xFFFFFFFF);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psOutline, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);
        }
        ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendAdd, zero, 0xFFFFFFFF);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _psLight, null, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);

        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, none);
    }

    /// <summary>Whether the game's depth goes from 1 near to 0 far (for other overlays' depth tests).</summary>
    public static bool DepthBackwards => DepthRunsBackwards();

    // Whether the game's depth goes from 1 near to 0 far (most modern games), from its camera.
    private static bool DepthRunsBackwards()
    {
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        if(control == null)
            return _reversed;
        var vp = control->ViewProjectionMatrix;
        if(!Matrix4x4.Invert(vp, out var ivp))
            return _reversed;
        var ch = Vector4.Transform(new Vector4(0, 0, 1, 0), ivp);
        var mid = Vector4.Transform(new Vector4(0, 0, 0.5f, 1), ivp);
        if(MathF.Abs(ch.W) < 1e-12f || MathF.Abs(mid.W) < 1e-12f)
            return _reversed;
        var cam = new Vector3(ch.X, ch.Y, ch.Z) / ch.W;
        var fwd = new Vector3(mid.X, mid.Y, mid.Z) / mid.W - cam;
        if(fwd.LengthSquared() < 1e-12f)
            return _reversed;
        fwd = Vector3.Normalize(fwd);
        float Z(Vector3 at)
        {
            var c = Vector4.Transform(new Vector4(at, 1), vp);
            return MathF.Abs(c.W) < 1e-8f ? 0f : c.Z / c.W;
        }
        return Z(cam + fwd * 50f) < Z(cam + fwd * 1f);
    }

    private static Constants? MakeConstants(uint w, uint h, uint maskW, uint maskH, int looks)
    {
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        if(control == null)
            return null;
        var vp = control->ViewProjectionMatrix;
        if(!Matrix4x4.Invert(vp, out var ivp))
            return null;
        var ch = Vector4.Transform(new Vector4(0, 0, 1, 0), ivp);
        if(MathF.Abs(ch.W) < 1e-12f)
            return null;
        var cam = new Vector3(ch.X, ch.Y, ch.Z) / ch.W;
        if(!MathUtil.IsFinite(cam))
            return null;
        Vector3 Unproject(float x, float y)
        {
            var q = Vector4.Transform(new Vector4(x, y, 0.5f, 1), ivp);
            return new Vector3(q.X, q.Y, q.Z) / q.W;
        }
        var right = Unproject(1, 0) - Unproject(-1, 0);
        var up = Unproject(0, 1) - Unproject(0, -1);
        right = right.LengthSquared() > 1e-12f ? Vector3.Normalize(right) : Vector3.UnitX;
        up = up.LengthSquared() > 1e-12f ? Vector3.Normalize(up) : Vector3.UnitY;
        return new Constants
        {
            ViewProj = vp,
            InvViewProj = ivp,
            Cam = new Vector4(cam, (float)(Environment.TickCount64 % 3_600_000) / 1000f),
            Screen = new Vector4(w, h, 1f / w, 1f / h),
            Mask = new Vector4(maskW, maskH, _widest, _block),
            Right = new Vector4(right, _slime),
            Up = new Vector4(up, _reversed ? 1f : 0f),
        };
    }
}
