using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Limber.Rig;

namespace Limber.Gpu;

/// <summary>
/// The Climax liquid that has landed on a character, drawn as part of the character itself, by the game's own drawing:
/// right after the game draws one of the character's meshes into its picture (the lit, coloured pass, before fog, depth
/// of field, bloom, tone mapping and anti-aliasing), the same draw is made once more with a pixel shader of Limber's that
/// finds, for each pixel of the mesh, where on the body it is (from the pixel's own depth) and how much liquid lies
/// there (the landed drops, looked up through a grid), and whitens what the game just drew there. So the liquid is on
/// the real surface, pixel for pixel, lit and shadowed by the game's own light (it multiplies the lit skin), hidden by
/// whatever hides the skin, and goes through everything the game does to its picture afterwards.
/// </summary>
public static unsafe partial class EffectRenderer
{
    /// <summary>The characters with liquid on them (framework thread writes).</summary>
    public static volatile List<(nint Address, ushort Index)> LiquidTargets = new();
    public static ClimaxService? LiquidSource;
    public static Func<ClimaxLook?> LiquidLook = () => null;
    public static string LiquidError = "";
    /// <summary>For the research console.</summary>
    public static string LiquidInfo => $"skin layer: {_lqDraws} draws last frame, {_lqDrops} drops, passes seen: {_lqPasses}; {LiquidError}";
    /// <summary>Research: which of the game's passes it draws in (-1: any with one target; else only a target of this format).</summary>
    public static int LiquidFormat = -1;
    public static float LiquidWhiten = 1f, LiquidKernel = 1f, LiquidRelief = 0.0022f, LiquidGlint = 0.5f, LiquidSheen = 0.05f;
    public static int LiquidDebug;
    /// <summary>The game's own light on the liquid's own colour (its strength; 0: the old way, the lit skin made white).</summary>
    public static float LiquidLit = 0f, LiquidKeepShine = 0.5f;

    [ThreadStatic] private static bool _liquidHit;
    private static nint _lqPs, _lqCb, _lqBlend, _lqDepth, _lqDrops_, _lqDropsSrv, _lqCells, _lqCellsSrv;
    private static int _lqDropCap;
    private static bool _lqFailed;
    private static int _lqFrame = -1, _lqDraws, _lqDrawsNow, _lqDrops;
    private static string _lqPasses = "";
    private static readonly Dictionary<string, int> _lqPassCount = new();
    private static ClimaxService.Piece[] _lqTake = new ClimaxService.Piece[1024];
    private static Vector4[] _lqSorted = new Vector4[1024];
    private static uint[] _lqTable = new uint[LqTable];
    private const int LqTable = 16384;
    private const float LqCell = 0.012f;

    [StructLayout(LayoutKind.Sequential)]
    private struct LqConstants
    {
        public Matrix4x4 InvViewProj;
        public Vector4 View;     // viewport x, y, 1/w, 1/h
        public Vector4 Grid;     // cell size, table size, kernel scale, debug
        public Vector4 Whiten;   // what the lit skin is multiplied by where the liquid is full (rgb), 0
        public Vector4 Look;     // finish (0 translucent, 1 opaque, 2 solid), a lone drop's weight, 0, 0
        public Vector4 Cam;      // the camera's place
        public Vector4 LightDir; // a light for its own shine (from the camera's upper left), strength of the relief
        public Vector4 Shine;    // the highlight's strength (in the picture's own brightness), its sharpness, the sheen, the rim's shade
        public Vector4 Tint;     // the liquid's own colour; how much of the game's shine on what's under it is kept
    }

    private const string LqHlsl = @"
cbuffer L : register(b5)
{
    row_major float4x4 IVP;
    float4 View; float4 Grid; float4 Whiten; float4 Look; float4 Cam; float4 LightDir; float4 Shine; float4 Tint;
};
StructuredBuffer<float4> Drops : register(t20);
StructuredBuffer<uint> Cells : register(t21);
Texture2D<float4> LightD : register(t0);
Texture2D<float4> LightS : register(t1);
Texture2D<float4> Tex2 : register(t2);
Texture2D<float4> Tex3 : register(t3);
SamplerState Smp : register(s0);

uint HashOf(int3 c)
{
    return (((uint)(c.x * 73856093)) ^ ((uint)(c.y * 19349663)) ^ ((uint)(c.z * 83492791))) % (uint)Grid.y;
}

struct Out { float4 add : SV_Target0; float4 mul : SV_Target1; };

Out PsLiquid(float4 pos : SV_Position)
{
    float2 uv = (pos.xy - View.xy) * View.zw;
    float4 w = mul(float4(uv.x * 2 - 1, 1 - uv.y * 2, pos.z, 1), IVP);
    float3 p = w.xyz / w.w;
    int3 c0 = (int3)floor(p / Grid.x);
    float sum = 0; float3 grad = 0;
    [loop] for (int dz = -1; dz <= 1; dz++)
    [loop] for (int dy = -1; dy <= 1; dy++)
    [loop] for (int dx = -1; dx <= 1; dx++)
    {
        uint e = Cells[HashOf(c0 + int3(dx, dy, dz))];
        uint start = e >> 8, n = min(e & 255, 24);
        [loop] for (uint k = 0; k < n; k++)
        {
            float4 d = Drops[start + k];
            float3 v = p - d.xyz; float R = min(d.w * Grid.z, Grid.x);
            float q = 1 - dot(v, v) / (R * R);
            if (q > 0) { sum += q * q * q; grad += v * (-6 * q * q / (R * R)); }
        }
    }
    if (sum < 0.02) discard;
    // (white where it has gathered, a milky film where it's thin)
    float lo = Look.x < 0.5 ? 1.1 : (Look.x < 1.5 ? 0.55 : 0.4), hi = Look.x < 0.5 ? 2.8 : (Look.x < 1.5 ? 1.1 : 0.6);
    float film = (Look.x < 0.5 ? 0.3 : (Look.x < 1.5 ? 0.35 : 0)) * smoothstep(0.25, 0.6, sum);
    float cover = max(smoothstep(lo, hi, sum), film);
    // Its own surface: the skin's (from how the pixel's place changes across the screen), raised where there's more
    // liquid, levelling off where it's deep: round at its rims and along a rope, flat on top of a pool.
    float3 N = normalize(cross(ddy(p), ddx(p)));
    float3 V = normalize(Cam.xyz - p);
    if (dot(N, V) < 0) N = -N;
    float lvl = 1.6;
    float3 gh = grad * exp(-sum / lvl);              // the slope of lvl * (1 - exp(-sum / lvl))
    float3 gt = gh - N * dot(gh, N);
    float3 n = normalize(N - gt * LightDir.w);
    float3 L = normalize(LightDir.xyz);
    float3 H = normalize(L + V);
    float ndl = dot(n, L), ndh = saturate(dot(n, H)), ndv = saturate(dot(n, V));
    // lit a little by its own shape (on top of the game's light on the skin under it), darker at its rim
    float shape = lerp(0.82, 1.08, saturate(ndl * 0.5 + 0.5)) * lerp(Shine.w, 1, smoothstep(0.15, 0.9, cover));
    float glint = pow(ndh, Shine.y) * Shine.x + pow(ndh, 12) * Shine.z + pow(1 - ndv, 4) * Shine.z * 0.6;
    Out o;
    o.add = float4(float3(1, 0.98, 0.95) * glint * cover, 0);
    o.mul = float4(lerp(float3(1, 1, 1), Whiten.rgb * shape, cover), 1);
    if (Whiten.w > 0.5)
    {
        // The game's own light at this very spot (what it has gathered for the skin under it), on the liquid's
        // own colour: lit as the world lights it, whatever is underneath.
        float3 ld = LightD.Load(int3(pos.xy, 0)).rgb, ls = LightS.Load(int3(pos.xy, 0)).rgb;
        float bright = max(ld.r, max(ld.g, ld.b));
        float3 body = Tint.rgb * ld * shape * Whiten.w + ls * Tint.w;
        o.add = float4((body + float3(1, 0.98, 0.95) * glint * (0.25 + bright)) * cover, 0);
        o.mul = float4((1 - cover).xxx, 1);
    }
    if (Grid.w > 2.5 && Grid.w < 3.5) { o.add = float4(LightD.Load(int3(pos.xy, 0)).rgb, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 4.5 && Grid.w < 5.5) { o.add = float4(LightD.Load(int3(pos.xy, 0)).rgb * 100, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 5.5 && Grid.w < 6.5) { o.add = float4(LightD.Load(int3(pos.xy, 0)).aaa, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 6.5 && Grid.w < 7.5) { o.add = float4(Tex2.Load(int3(pos.xy, 0)).rgb, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 7.5 && Grid.w < 8.5) { o.add = float4(Tex3.Load(int3(pos.xy, 0)).rgb, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 8.5 && Grid.w < 9.5) { float2 suv = pos.xy * View.zw; o.add = float4(LightD.SampleLevel(Smp, suv, 0).rgb, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 3.5 && Grid.w < 4.5) { o.add = float4(LightS.Load(int3(pos.xy, 0)).rgb, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 0.5 && Grid.w < 1.5) { o.add = float4(cover, 0, cover, 0); o.mul = float4(0, 0, 0, 1); }
    if (Grid.w > 1.5 && Grid.w < 2.5) { o.add = float4(n * 0.5 + 0.5, 0); o.mul = float4(0, 0, 0, 1); }
    return o;
}
";

    private static void LiquidSetup()
    {
        var device = Device();
        _lqPs = Compile("PsLiquid", "ps_5_0", LqHlsl);
        nint o = 0;
        var cb = new BufferDesc { ByteWidth = (uint)((sizeof(LqConstants) + 15) / 16 * 16), Usage = 2, BindFlags = 4, CpuAccessFlags = 0x10000 };
        _lqCb = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cb, null, &o), o, "liquid constants");
        // result = add + what's there * mul (two colours out of the shader)
        uint* bd = stackalloc uint[66];
        for(int i = 0; i < 66; i++)
            bd[i] = 0;
        for(int rt = 0; rt < 8; rt++)
        {
            uint* t = bd + 2 + rt * 8;
            t[0] = rt == 0 ? 1u : 0u; // blend on
            t[1] = 2;  // src: one
            t[2] = 16; // dest: second colour
            t[3] = 1;  // add
            t[4] = 1;  // alpha src: zero
            t[5] = 2;  // alpha dest: one
            t[6] = 1;
            t[7] = 0x0F;
        }
        o = 0;
        _lqBlend = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 20))(device, bd, &o), o, "liquid blend");
        // only where this very mesh is what's drawn (the same depth), nothing written
        uint* dd = stackalloc uint[13];
        dd[0] = 1; dd[1] = 0; dd[2] = 3; dd[3] = 0; dd[4] = 0;
        dd[5] = 1; dd[6] = 1; dd[7] = 1; dd[8] = 8;
        dd[9] = 1; dd[10] = 1; dd[11] = 1; dd[12] = 8;
        o = 0;
        _lqDepth = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 21))(device, dd, &o), o, "liquid depth");
        var cd = new BufferDesc { ByteWidth = LqTable * 4, Usage = 2, BindFlags = 8, CpuAccessFlags = 0x10000, MiscFlags = 0x40, StructureByteStride = 4 };
        o = 0;
        _lqCells = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cd, null, &o), o, "liquid cells");
        var sv = new BufferSrvDesc { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = LqTable };
        o = 0;
        _lqCellsSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, BufferSrvDesc*, nint*, int>)V(device, 7))(device, _lqCells, &sv, &o), o, "liquid cells view");
    }

    private static void LiquidEnsureDrops(int count)
    {
        if(count <= _lqDropCap)
            return;
        Release(_lqDropsSrv);
        Release(_lqDrops_);
        _lqDrops_ = _lqDropsSrv = 0;
        int cap = Math.Max(1024, (int)BitOperations.RoundUpToPowerOf2((uint)count));
        var device = Device();
        var d = new BufferDesc { ByteWidth = (uint)(cap * 16), Usage = 2, BindFlags = 8, CpuAccessFlags = 0x10000, MiscFlags = 0x40, StructureByteStride = 16 };
        nint o = 0;
        _lqDrops_ = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &d, null, &o), o, "liquid drops");
        var sv = new BufferSrvDesc { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = (uint)cap };
        o = 0;
        _lqDropsSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, BufferSrvDesc*, nint*, int>)V(device, 7))(device, _lqDrops_, &sv, &o), o, "liquid drops view");
        _lqDropCap = cap;
    }

    private static uint LqHash(int x, int y, int z) => (((uint)(x * 73856093)) ^ ((uint)(y * 19349663)) ^ ((uint)(z * 83492791))) % LqTable;

    /// <summary>When the picture is finished: the next frame starts.</summary>
    public static void LiquidFrame()
    {
        _lqPresentSeq = Limber.Rig.ClimaxService.PublishSeq;
        LqPresentThread = Environment.CurrentManagedThreadId;
        if(_volBlobs > 0)
        {
            VolFrames++;
            if(_gDoneFrame != _lqFrame) VolMissG++;
            if(_volDoneFrame != _lqFrame) VolMissC++;
        }
        _lqFrame++;
        _lqDraws = _lqDrawsNow;
        long tick = System.Diagnostics.Stopwatch.GetTimestamp();
        if(_lqTick != 0)
        {
            double ms = (tick - _lqTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            LqWorstMs = Math.Max(LqWorstMs, ms);
            if(ms > 50 && ms < 5000 && LqSlow.Length < 1500)
                LqSlow += $" [{ms:0} ms: step {Limber.Rig.ClimaxService.LastStepMs:0.0}, build {_volLastBuildMs:0.0}, grew {_volGrew}, flying {LiquidSource?.Flying}, landed {LiquidSource?.Landed}]";
        }
        _volGrew = false;
        if(_lqTick != 0)
            _lqFrameMs += ((tick - _lqTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency - _lqFrameMs) * 0.05;
        _lqTick = tick;
        _volDrawn = _volDrawnNow;
        _volDrawnNow = 0;
        _lqDrawsNow = 0;
        if((_lqFrame & 63) == 0)
        {
            lock(_lqPassCount)
            {
                _lqPasses = string.Join(", ", System.Linq.Enumerable.Select(_lqPassCount, kv => $"{kv.Key} x{kv.Value}"));
                _lqPassCount.Clear();
            }
        }
    }

    private static int _lqPrepared = -2, _lqAir = -2;
    private static bool _lqReady;
    private static long _lqTick;
    private static double _lqFrameMs;
    public static bool LiquidCamProbe;
    public static string LqSlow = "";
    internal static bool _volGrew;
    internal static double _volLastBuildMs;
    // (research: for each picture, how many bone updates newer than the last finished picture the liquid drawn in it is)
    internal static int _lqPresentSeq;
    public static int LqPresentThread, LqDrawThread;
    public static readonly int[] LqAhead = new int[4];
    /// <summary>The longest frame since last asked (ms).</summary>
    public static double LqWorstMs;

    // Once a frame, at the first of its draws: the landed drops sorted into the grid and sent to the graphics card.
    private static bool LiquidPrepare(nint c)
    {
        if(_lqPrepared == _lqFrame)
            return _lqReady;
        _lqPrepared = _lqFrame;
        _lqReady = false;
        var source = LiquidSource;
        var look = LiquidLook();
        if(source == null || look == null)
            return false;
        if(_lqPs == 0)
            LiquidSetup();
        int count = source.Take(ref _lqTake);
        // the landed ones
        int n = 0;
        if(_lqSorted.Length < count)
            _lqSorted = new Vector4[Math.Max(count, _lqSorted.Length * 2)];
        var cellOf = new uint[count];
        var counts = new int[LqTable];
        var where = new int[count];
        float spread = MathF.Max(look.CoatSpread, 0.2f) * 0.72f;
        for(int i = 0; i < count; i++)
        {
            ref var pc = ref _lqTake[i];
            if(pc.B.W >= 0f)
                continue;
            var p = new Vector3(pc.A.X, pc.A.Y, pc.A.Z);
            uint h = LqHash((int)MathF.Floor(p.X / LqCell), (int)MathF.Floor(p.Y / LqCell), (int)MathF.Floor(p.Z / LqCell));
            where[n] = i;
            cellOf[n] = h;
            counts[h]++;
            n++;
        }
        _lqDrops = n;
        if(n == 0)
            return false;
        var start = new int[LqTable];
        int at = 0;
        for(int h = 0; h < LqTable; h++)
        {
            start[h] = at;
            _lqTable[h] = (uint)(at << 8) | (uint)Math.Min(counts[h], 255);
            at += counts[h];
        }
        for(int k = 0; k < n; k++)
        {
            ref var pc = ref _lqTake[where[k]];
            _lqSorted[start[cellOf[k]]++] = new Vector4(pc.A.X, pc.A.Y, pc.A.Z, MathF.Abs(pc.A.W) * spread);
        }
        LiquidEnsureDrops(n);
        Mapped m;
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _lqDrops_, 0, 4, 0, &m) < 0)
            return false;
        fixed(Vector4* src = _lqSorted)
            Buffer.MemoryCopy(src, m.Data, (long)_lqDropCap * 16, (long)n * 16);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _lqDrops_, 0);
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _lqCells, 0, 4, 0, &m) < 0)
            return false;
        fixed(uint* src = _lqTable)
            Buffer.MemoryCopy(src, m.Data, LqTable * 4, LqTable * 4);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _lqCells, 0);

        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        if(control == null || !Matrix4x4.Invert(control->ViewProjectionMatrix, out var ivp))
            return false;
        var chh = Vector4.Transform(new Vector4(0, 0, 1, 0), ivp);
        if(MathF.Abs(chh.W) < 1e-12f)
            return false;
        var cam = new Vector3(chh.X, chh.Y, chh.Z) / chh.W;
        Vector3 Un(float x, float y)
        {
            var v4 = Vector4.Transform(new Vector4(x, y, 0.5f, 1), ivp);
            return new Vector3(v4.X, v4.Y, v4.Z) / v4.W;
        }
        var fwd = Vector3.Normalize(Un(0, 0) - cam);
        var rightV = Vector3.Normalize(Un(1, 0) - Un(-1, 0));
        var upV = Vector3.Normalize(Un(0, 1) - Un(0, -1));
        var light = Vector3.Normalize(-fwd * 0.6f - rightV * 0.45f + upV * 0.75f);
        Viewport vp;
        uint vps = 1;
        ((delegate* unmanaged[Stdcall]<nint, uint*, Viewport*, void>)V(c, 95))(c, &vps, &vp);
        if(vps == 0 || vp.Width < 1f || vp.Height < 1f)
            return false;
        // (the lit skin made white: what it's multiplied by; a skin's own colour is about this, so its inverse)
        var tone = new Vector3(0.62f, 0.42f, 0.33f);
        var white = new Vector3(look.Color.X / tone.X, look.Color.Y / tone.Y, look.Color.Z / tone.Z) * (0.92f * LiquidWhiten);
        var k0 = new LqConstants
        {
            InvViewProj = ivp,
            View = new Vector4(vp.X, vp.Y, 1f / vp.Width, 1f / vp.Height),
            Grid = new Vector4(LqCell, LqTable, LiquidKernel, LiquidDebug),
            Whiten = new Vector4(white, LiquidLit),
            Tint = new Vector4(look.Color, LiquidKeepShine),
            Look = new Vector4(Math.Clamp(look.Finish, 0, 2), 0, 0, 0),
            Cam = new Vector4(cam, 0),
            LightDir = new Vector4(light, LiquidRelief),
            Shine = new Vector4(LiquidGlint, 90f, LiquidSheen, 0.8f),
        };
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _lqCb, 0, 4, 0, &m) < 0)
            return false;
        *(LqConstants*)m.Data = k0;
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _lqCb, 0);
        _lqReady = true;
        return true;
    }

    // After the game's own draw of one of the character's meshes: once more, with the liquid.
    private static void LiquidOnDraw(nint c, Action draw)
    {
        if(_lqFailed || _mainDepth == 0)
            return;
        nint* rtvs = stackalloc nint[8];
        nint dsv = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)V(c, 89))(c, 8, rtvs, &dsv);
        nint blend = 0, depth = 0, ps = 0, psCb = 0;
        nint* srv = stackalloc nint[2];
        srv[0] = srv[1] = 0;
        bool saved = false;
        try
        {
            bool main = false;
            if(dsv != 0)
            {
                nint res = 0;
                ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(dsv, 7))(dsv, &res);
                main = res != 0 && res == _mainDepth;
                Release(res);
            }
            int targets = 0;
            for(int i = 0; i < 8; i++)
                if(rtvs[i] != 0)
                    targets++;
            if(!main || targets == 0)
                return;
            uint format = 0;
            {
                nint res = 0;
                ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(rtvs[0], 7))(rtvs[0], &res);
                if(res != 0)
                {
                    Texture2DDesc td;
                    ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(res, 10))(res, &td);
                    format = td.Format;
                    Release(res);
                }
            }
            lock(_lqPassCount)
            {
                string key = $"{targets} target(s) format {format}";
                _lqPassCount[key] = _lqPassCount.GetValueOrDefault(key) + 1;
            }
            if(targets == 5 && LiquidVolumeOn)
            {
                VolLayers(rtvs);
                if(main)
                {
                    VolRememberG(rtvs, dsv);
                    VolKeepCamera(c);
                    // (research: what the game's own camera constants for her draw hold)
                    if(LiquidCamProbe && CbProbe.Asked)
                    {
                        LiquidCamProbe = false;
                        CbProbe.OnCharacterDraw(c);
                    }
                }
            }
            if(targets != 1 || (LiquidFormat >= 0 && format != LiquidFormat))
                return;
            if(LiquidVolumeOn)
            {
                VolRemember(rtvs[0], dsv);
                return;
            }
            if(!LiquidPrepare(c))
                return;
            float* factor = stackalloc float[4];
            uint sampleMask = 0, stencilRef = 0, classes = 0;
            ((delegate* unmanaged[Stdcall]<nint, nint*, float*, uint*, void>)V(c, 91))(c, &blend, factor, &sampleMask);
            ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, void>)V(c, 92))(c, &depth, &stencilRef);
            ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)V(c, 74))(c, &ps, null, &classes);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 77))(c, 5, 1, &psCb);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 73))(c, 20, 2, srv);
            saved = true;
            if(LiquidProbeLeft > 0)
                LiquidProbeDraw(c, ps);
            try
            {
                nint cb = _lqCb;
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 5, 1, &cb);
                nint* mine = stackalloc nint[2] { _lqDropsSrv, _lqCellsSrv };
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 20, 2, mine);
                float* none = stackalloc float[4];
                ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _lqBlend, none, 0xFFFFFFFF);
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _lqDepth, stencilRef);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _lqPs, null, 0);
                draw();
                _lqDrawsNow++;
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, blend, factor, sampleMask);
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, depth, stencilRef);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, ps, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 5, 1, &psCb);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 20, 2, srv);
            }
        }
        catch(Exception e)
        {
            _lqFailed = true;
            LiquidError = e.Message;
        }
        finally
        {
            for(int i = 0; i < 8; i++)
                Release(rtvs[i]);
            Release(dsv);
            if(saved)
            {
                Release(blend);
                Release(depth);
                Release(ps);
                Release(psCb);
                Release(srv[0]);
                Release(srv[1]);
            }
        }
    }

    /// <summary>Research: what the game's own shader reads when it draws her (one line for each shader seen).</summary>
    public static int LiquidProbeLeft;
    public static readonly Dictionary<nint, string> LiquidProbeSeen = new();

    private static void LiquidProbeDraw(nint c, nint ps)
    {
        LiquidProbeLeft--;
        lock(LiquidProbeSeen)
        {
            if(LiquidProbeSeen.ContainsKey(ps))
                return;
            var sb = new System.Text.StringBuilder();
            nint* views = stackalloc nint[20];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 73))(c, 0, 20, views);
            for(int i = 0; i < 20; i++)
            {
                if(views[i] == 0)
                    continue;
                nint res = 0;
                ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(views[i], 7))(views[i], &res);
                if(res != 0)
                {
                    int dim = 0;
                    ((delegate* unmanaged[Stdcall]<nint, int*, void>)V(res, 7))(res, &dim);
                    if(dim == 3)
                    {
                        Texture2DDesc td;
                        ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(res, 10))(res, &td);
                        sb.Append($" t{i}:{td.Width}x{td.Height} f{td.Format}{(td.ArraySize > 1 ? " x" + td.ArraySize : "")};");
                    }
                    else
                        sb.Append($" t{i}:dim{dim};");
                    Release(res);
                }
                Release(views[i]);
            }
            LiquidProbeSeen[ps] = sb.ToString();
        }
    }

    public static void LiquidRetry()
    {
        _lqFailed = false;
        LiquidError = "";
    }
}
