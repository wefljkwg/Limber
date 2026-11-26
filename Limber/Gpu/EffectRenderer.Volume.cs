using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Limber.Rig;

namespace Limber.Gpu;

/// <summary>
/// The liquid as a body of its own in the game's world: every drop (landed, hanging, in the air) is a soft ball, the
/// balls run together into one surface, and that surface is found for each pixel by walking along its line of sight.
/// It's drawn into the game's own picture when the game has finished its solid things, with the game's own depth
/// (so it's hidden by what's in front of it and hides what's behind), and lit by what the game's light does to
/// whatever is under it.
/// </summary>
public static unsafe partial class EffectRenderer
{
    /// <summary>The liquid as a body with thickness (else: painted in the skin's own surface).</summary>
    public static bool LiquidVolumeOn = true;
    /// <summary>Tunables (research console): the surface's level, how far the landed balls sit in the skin (of their
    /// size), sizes of landed / airborne balls, which of the game's layers is the colour of things (-1: none).</summary>
    public static float VolIso = 0.44f, VolSink = 0.16f, VolSinkHeap = 0.05f, VolCoat = 1.6f, VolAir = 2f, VolGamma = 1f, VolShade = 1f, VolRatioMax = 3f, VolSmooth = 1.4f, VolGain = 1.28f, VolGlint = 0.9f, VolLink = 2.2f, VolFilm = 0.001f, VolLaplace = 0.25f, VolMid = 0.4f, VolRim = 0.4f, VolRimIn = 3f, VolRimBand = 4f, VolPool = 0.3f, VolMetaWide = 14f, VolMetaLevel = 0.7f, VolPoolFrom = 3f, VolPoolTo = 9f, VolOpaqueUp = 0.7f, VolAirMilk = 0.85f, VolLone = 0.6f, VolMergeFrom = 4500f, VolMergeMost = 1.9f, VolMergeNow, VolLoneFlat = 0.22f, VolMilkMax = 0.62f, VolMilkAt = 0.0013f, VolMilkRim = 6f, VolMilkGlint = 0f, VolMilkBright = 0.95f, VolFlat = 0.42f, VolFlatHeap = 0.5f, VolHeapAt = 9f, VolGrow = 0.04f, VolMerge = 0.005f, VolString = 1.1f, VolChroma = 0.5f;
    public static int VolAlbedo = 2, VolDebug;
    public static bool VolSoft = true;
    /// <summary>Research: the game's layers (their textures), for the console's snapd3d.</summary>
    public static string VolLayerPointers => string.Join(" ", System.Linq.Enumerable.Select(_volG, g => g.ToString("X")));
    public static string VolInfo => $"body: {_volBlobs} balls (typical {_volMeanR * 1000f:0.0} mm), drawn {_volDrawn} time(s) last frame, most in a cell {VolMostInCell} (landed {VolMostLandedInCell}), landed {VolLandedIn} made {VolLandedOut} (boxes of {VolMergeNow * 1000f:0.0} mm), layers {_volGSeen}, a frame takes {_lqFrameMs:0.0} ms, its build {_volBuildMs:0.00} ms; targets {LiquidTargets.Count}, watched meshes {_map.Count}, hooks {(_drawIndexed?.IsEnabled ?? false)}/{(_drawIndexedInstanced?.IsEnabled ?? false)}, waiting since frame {_volPendingFrame} of {_lqFrame}, failed {_lqFailed}, effects error '{_error}'; {LiquidError}";

    private const float VolCell = 0.028f;
    private static nint _volVs, _volPs, _volCb, _volRaster, _volDepthLess, _volDepthGreater, _volBg, _volBgSrv;
    private static uint _volBgW, _volBgH, _volBgF, _volZW, _volZH, _volZF;
    private static nint _volZ, _volZSrv;
    private static bool _volZFailed;
    private static nint _volRtv, _volDsv;
    private static readonly nint[] _volG = new nint[5], _volGSrv = new nint[5];
    private static int _volPendingFrame = -2, _volDoneFrame = -2, _volBlobs, _volDrawn, _volDrawnNow, _volGSeen;
    private static float _volMeanR, VolSinkNow = 0.5f;
    private static int _volLandedEnd, _volJoinStart;
    private static double _volBuildMs;
    private static Vector4[] _volBalls = new Vector4[4096];

    [StructLayout(LayoutKind.Sequential)]
    private struct VolConstants
    {
        public Matrix4x4 ViewProj;
        public Matrix4x4 InvViewProj;
        public Vector4 Cam;      // the camera's place
        public Vector4 View;     // 1/w, 1/h, cell size, table size
        public Vector4 Par;      // surface level, sink (unused in the shader), research view, which layer is colour
        public Vector4 Tint;     // the liquid's colour, finish
        public Vector4 Shine;    // glint, its sharpness, sheen, colour layer's gamma
        public Vector4 LightDir; // a light for its own shine, strength of its own shading
        public Vector4 Right;    // the camera's right, most the light under it may be multiplied
        public Vector4 Up;       // the camera's up
        public Vector4 More;     // how far round its rims the film reaches (metres of depth)
        public Vector4 More2;    // translucent: the most it covers, the thickness at which it's two thirds of that
        public Vector4 More2b;   // translucent: how bright it is
        public Vector4 Mat;      // what a thing under the liquid is turned into (the game's material layer), how much
        public Vector4 Rim;      // translucent: how much it covers in its middle, along its rim; the rim's fade-in and its band (metres of depth)
        public Vector4 Rim2;     // translucent: more in a pool; in the air
        public Vector4 Rim2b;    // translucent: the levels between which it's a pool
        public Vector4 Raise;    // the raised body: the levels between which it rises, how high (m), how strongly its slopes show in the film
        public Vector4 Extra;
        public Vector4 View2;    // the most balls of a grid cell looked at
        // (Extra: in the air: how much brighter than the picture around it is taken to be lit
    }

    private const string VolHlsl = @"
cbuffer L : register(b5)
{
    row_major float4x4 VP;
    row_major float4x4 IVP;
    float4 Cam; float4 View; float4 Par; float4 Tint; float4 Shine; float4 LightDir; float4 Right; float4 Up; float4 More; float4 More2; float4 More2b; float4 Mat; float4 Rim; float4 Rim2; float4 Rim2b; float4 Raise; float4 Extra; float4 View2;
};
// The game's own camera for the picture being drawn (a copy of its camera constants, taken at her draw): the one
// above is the game's camera as it is now, a frame or so ahead of the picture while it moves, and with it the liquid
// missed the skin it lies on and wasn't drawn at all for a frame here and there (the faster the camera, the more).
cbuffer GameCam : register(b6) { float4 gc[64]; };
float4 ToClip(float3 p) { float4 q = float4(p, 1); return Extra.z > 0.5 ? float4(dot(q, gc[6]), dot(q, gc[7]), dot(q, gc[8]), dot(q, gc[9])) : mul(q, VP); }
float4 FromClip(float4 q) { return Extra.z > 0.5 ? float4(dot(q, gc[10]), dot(q, gc[11]), dot(q, gc[12]), dot(q, gc[13])) : mul(q, IVP); }
float3 CamAt() { return Extra.z > 0.5 ? float3(gc[3].w, gc[4].w, gc[5].w) : Cam.xyz; }
struct Ball { float4 a; float4 b; };   // a: place, size (negative: lying on something); b: which way is out of what it lies on, how flat it lies
StructuredBuffer<Ball> Drops : register(t20);
StructuredBuffer<uint> Cells : register(t21);
Texture2D<float4> Bg : register(t22);
Texture2D<float4> G0 : register(t23);
Texture2D<float4> G1 : register(t24);
Texture2D<float4> G2 : register(t25);
Texture2D<float4> G3 : register(t26);
Texture2D<float4> G4 : register(t27);
Texture2D<float> SceneZ : register(t28);

struct VOut { float4 pos : SV_Position; float3 wp : TEXCOORD0; nointerpolation float4 sph : TEXCOORD1; };

VOut VsBlob(uint id : SV_VertexID)
{
    static const float2 cs[6] = { float2(-1, -1), float2(1, -1), float2(-1, 1), float2(-1, 1), float2(1, -1), float2(1, 1) };
    float4 d = Drops[id / 6].a;
    float2 c = cs[id % 6];
    float3 toCam = normalize(CamAt() - d.xyz);
    float3 r = normalize(cross(float3(0, 1, 0), toCam));
    float3 u = cross(toCam, r);
    VOut o;
    float dr = abs(d.w);
    o.wp = d.xyz + toCam * dr + (r * c.x + u * c.y) * (dr * 1.2 + (d.w < 0 ? 0.005 : 0));
    o.pos = ToClip(o.wp);
    // (into the game's layers goes only what lies on something: liquid in the air is drawn afterwards, once. Its
    // rays were worked out three times over here as well, and a spurt in the air took a tenth of a second a frame)
    if (Extra.y > 0.5 && d.w > 0) o.pos = float4(2, 2, 2, 1);
    o.sph = d;
    return o;
}

uint HashOf(int3 c)
{
    return (((uint)(c.x * 73856093)) ^ ((uint)(c.y * 19349663)) ^ ((uint)(c.z * 83492791))) % (uint)View.w;
}

// How far inside the liquid a place is (metres; negative outside): the balls around it are averaged into one ball
// (their centres and sizes, the nearer the more), and it's that ball's surface. A sheet of drops gives a level
// surface this way, a row of them a rope, not a string of beads.
// Liquid lying on something lies flat: each of its balls is a disc (measured stretched along the way out of the
// thing, so it reaches as far sideways but only a little way up), and so is the ball they're averaged into. Discs
// side by side overlap into a level sheet with round rims; balls made a heap of lumps.
static float3 gOff; static float gRbar; static float3 gNbar; static float gSbar; static float gSw; static float gSwH; static float3 gGradSw;
float FieldW(float3 p, out float3 g, float wide)
{
    int3 c0 = (int3)floor(p / View.z - 0.5);
    float sw = 0, swh = 0, sr = 0, ss = 0; float3 sx = 0, sn = 0, sgr = 0; g = 0;
    [loop] for (int k = 0; k < 8; k++)
    {
        uint e = Cells[HashOf(c0 + int3(k & 1, (k >> 1) & 1, (k >> 2) & 1))];
        uint start = e >> 8, n = min(e & 255, (uint)View2.x);
        [loop] for (uint j = 0; j < n; j++)
        {
            Ball bl = Drops[start + j];
            float4 d = bl.a;
            float3 v = p - d.xyz;
            // (a landed ball's way out is as long as the ball is heavy: how much liquid it stands for)
            float hv = dot(bl.b.xyz, bl.b.xyz);
            float wgt = hv > 1e-6 ? sqrt(hv) : 1;
            float3 bn = bl.b.xyz / wgt;
            v += bn * (dot(v, bn) * bl.b.w);
            // (never reaching past the cells looked in: a reach cut off at a cell's wall was a crease across the liquid)
            float rr = min(d.w * d.w * wide, View.z * View.z * 0.25);
            float q = 1 - dot(v, v) / rr;
            if (q > 0) { float w = q * q * q; swh += w * wgt; sgr += v * (-6 * q * q * wgt / rr); sw += w; sx += d.xyz * w; sr += abs(d.w) * w; sn += bn * w; ss += bl.b.w * w; }
        }
    }
    gOff = 0; gRbar = 0; gNbar = 0; gSbar = 0; gSw = sw; gSwH = swh; gGradSw = sgr;
    if (sw < 1e-5) return -1;
    float3 off = p - sx / sw;
    gOff = off; gRbar = sr / sw; gSbar = ss / sw;
    float nl = length(sn);
    gNbar = nl > 1e-5 * sw ? sn / nl : 0;
    float along = dot(off, gNbar);
    float3 offS = off + gNbar * (along * gSbar);
    // (which way its surface faces there)
    g = -(off + gNbar * (along * ((1 + gSbar) * (1 + gSbar) - 1)));
    return (Par.x * gRbar - length(offS)) / (1 + gSbar * abs(along) / max(length(off), 1e-6));
}

float Field(float3 p, out float3 g) { return FieldW(p, g, 1); }

float3 Layer(int2 px)
{
    int k = (int)Par.w;
    float4 a = k == 0 ? G0.Load(int3(px, 0)) : k == 1 ? G1.Load(int3(px, 0)) : k == 2 ? G2.Load(int3(px, 0)) : k == 3 ? G3.Load(int3(px, 0)) : G4.Load(int3(px, 0));
    return a.rgb;
}

// what light falls here, from what the game made of the thing under it
// (and how far that's to be trusted: on something nearly black there's hardly any light to read back off it)
float4 LightAt(int2 px)
{
    float3 b = Bg.Load(int3(px, 0)).rgb;
    if (Par.w < -0.5) return float4(b / float3(0.62, 0.42, 0.33), 1);
    float3 a = max(Layer(px), 0.0001);
    float w = smoothstep(Rim2b.x < 0 ? 0.08 : 0.025, Rim2b.x < 0 ? 0.3 : 0.12, max(a.r, max(a.g, a.b)));
    return float4(min(b / max(a, 0.04), b * Right.w + 0.02) * w, w);
}

float3 WideAt(float2 wp, int2 wh)
{
    int2 w0 = (int2)floor(wp); float2 wf = wp - w0;
    return lerp(lerp(Bg.Load(int3(clamp(w0, 0, wh), 6)).rgb, Bg.Load(int3(clamp(w0 + int2(1, 0), 0, wh), 6)).rgb, wf.x),
                lerp(Bg.Load(int3(clamp(w0 + int2(0, 1), 0, wh), 6)).rgb, Bg.Load(int3(clamp(w0 + int2(1, 1), 0, wh), 6)).rgb, wf.x), wf.y);
}

struct POut { float4 col : SV_Target0; float depth : SV_Depth; };

static float3 gOutN; static float gOutA; static float gOutGap; static bool gOutRaised; static bool gOutLanded;

// (what the game's material layer holds for skin, body and face alike)
bool IsSkin(float4 mat) { return abs(mat.r - 0.647) < 0.04 && abs(mat.b - 0.6) < 0.07; }

POut Core(VOut i)
{
    float3 ro = CamAt(), rd = normalize(i.wp - ro);
    // (a landed one's reach a little wider: its film goes on past it; cut off at the ball, a soft rim had square corners)
    float R = abs(i.sph.w) + (i.sph.w < 0 ? 0.004 : 0);
    bool landed = i.sph.w < 0;
    float3 oc = ro - i.sph.xyz;
    float b = dot(oc, rd), h = b * b - (dot(oc, oc) - R * R);
    if (h <= 0) discard;
    h = sqrt(h);
    float t0 = max(-b - h, 0), t1 = -b + h;
    float3 g;
    float iso = 0;
    int2 px = int2(i.pos.xy);
    // how far along this line of sight the game's own things are (what the liquid lies on, or what hides it)
    float zs = 0, sd = 1e9; float3 S0 = ro + rd * 100;
    if (Shine.w > 0)
    {
        zs = SceneZ.Load(int3(px, 0));
        float4 sw = FromClip(float4((i.pos.xy * View.xy) * float2(2, -2) + float2(-1, 1), zs, 1));
        S0 = sw.xyz / sw.w;
        sd = dot(S0 - ro, rd);
    }
    // (which way the thing there faces: from how its place changes from pixel to pixel)
    float3 nS = cross(ddx(S0), ddy(S0));
    nS = dot(nS, nS) > 1e-20 ? normalize(nS) : -rd;
    if (dot(nS, rd) > 0) nS = -nS;
    // (and the way the game shades it as facing: smooth across its triangles, where the one above is flat on each;
    // liquid shaded by the flat one showed the body's triangles)
    float3 nG = nS;
    if (More2b.z > 0.5 && sd < 1e8)
    {
        float3 e = G0.Load(int3(px, 0)).rgb * 2 - 1;
        if (dot(e, e) > 0.25) { e = normalize(e); if (dot(e, nS) > 0.3) nG = e; }
    }
    float ta = t0, tb = t1; bool hit = false;
    // Translucent, lying on something: no raised surface at all, a film in the thing's own surface whose outline is
    // where the drops' soft reaches, added up, pass a level: drops near each other run together into one flowing shape.
    bool flatOnly = landed && More2b.z > 0.5 && sd < 1e8;
    // ...and where it lies thick (a pool, a rope just landed, the bead at the foot of a run) a raised body on top of
    // that film, drawn after the game has lit the film: its real surface, found as the liquid's in the air is.
    bool raise = flatOnly && More2b.w > 0.5;
    float hRaise = 0, dRaise = 0, swRaise = 0; float3 gRaise = 0;
    g = 0;
    if (t0 < sd && !flatOnly)
    {
        // (already inside the liquid where the line of sight enters this ball: its surface is nearer, another ball's to find)
        if (Field(ro + rd * t0, g) >= iso) discard;
        float t = t0, least = (t1 - t0) / 24, most = (t1 - t0) / 5, end = min(t1, sd);
        [loop] for (int k = 0; k < 20; k++)
        {
            float fv = Field(ro + rd * t, g);
            if (fv >= 0) { tb = t; hit = true; break; }
            ta = t;
            t += clamp(-fv * 0.8, least, most);
            if (t > end) break;
        }
    }
    if (raise)
    {
        // How high the liquid stands at each place on the thing: from how much has gathered there (the same adding-up
        // of the drops' reaches that gives the film its outline, so the two always agree, and it's as smooth as that
        // is). Where the line of sight meets that raised surface: a few steps, each from the height found by the last.
        float cs = max(dot(-rd, nG), 0.3);
        float t = sd;
        [unroll] for (int k = 0; k < 3; k++)
        {
            float3 Sp = ro + rd * t - nG * ((sd - t) * cs + 0.0002);
            FieldW(Sp, g, Rim2.z);
            // (rising fast at first, then ever more slowly, never quite level: under a heavy coat there are still swells)
            float u = max(gSwH - Raise.x, 0), K = max(Raise.y - Raise.x, 0.01) * 0.5;
            hRaise = Raise.z * u * u / ((u + K) * (u + K));
            dRaise = Raise.z * 2 * u * K / ((u + K) * (u + K) * (u + K));
            t = sd - hRaise / cs;
        }
        swRaise = gSw; gRaise = gGradSw;
        if (hRaise > 0.00015) { hit = true; tb = t; }
    }
    // A film: where the liquid's surface dips under what it lies on (the skin the drops are set on is a millimetre
    // or so off the real one in places, and a thin coat would come and go), and a little way round its rims, the
    // liquid is laid on the thing itself, as thick as the thing is deep in it.
    bool film = false; float filmT = 0; float swS0 = 0; float3 gradS0 = 0;
    // (translucent: its rims fade out over a wider band)
    float margin = More.x * (Tint.w < 0.5 ? More2.z : 1);
    if (!hit)
    {
#ifdef SURFACE_ONLY
        discard;
#endif
        if (!landed || sd > t1 + 0.004 || sd > 1e8) discard;
        float3 S = ro + rd * (sd - 0.0002);
        float fS = FieldW(S, g, flatOnly ? Rim2.z : Par.y);
        if (fS <= -0.5) discard;
        float swS = gSw;
        swS0 = gSwH; gradS0 = gGradSw;
        // (only how far it is across the thing's face from the liquid's middle counts, not how deep: the drops are
        // taken to lie as far under the real face as they're set to be sunk)
        float3 off = gOff;
        float rbar = gRbar, st = 1 + gSbar;
        float3 lat = off - nS * dot(off, nS);
        // (as deep as the spot would be in the flat-lying liquid, were the drops as far under it as they're sunk)
        filmT = (Par.x * rbar - sqrt(dot(lat, lat) + More.y * More.y * rbar * rbar)) / st + margin;
        if (flatOnly) filmT = swS - Rim2.w;
        if (filmT <= 0) discard;
        film = true; tb = sd - 0.0002;
    }
    else if (!raise)
    {
        [loop] for (int m = 0; m < 5; m++)
        {
            float tm = (ta + tb) * 0.5;
            if (Field(ro + rd * tm, g) >= iso) tb = tm; else ta = tm;
        }
    }
    float3 p = ro + rd * tb;
    if (!film && !raise) FieldW(p, g, Par.y);
    float rb0 = gRbar, sb0 = gSbar;
    float3 n = normalize(-g + rd * -1e-6);
    float3 V = -rd;
    if (dot(n, V) < 0) n = normalize(n - 2 * dot(n, V) * V * 0.5);
    if (film)
    {
        float3 nl = n - nS * dot(n, nS); n = normalize(nS + nl * 0.6);
        if (flatOnly)
        {
            // (the film faces the way the liquid's height slopes there: the game's light then shows its swells)
            float u = max(swS0 - Raise.x, 0), K = max(Raise.y - Raise.x, 0.01) * 0.5;
            float3 gt = gradS0 - nG * dot(gradS0, nG);
            n = normalize(nG - gt * (Raise.z * 2 * u * K / ((u + K) * (u + K) * (u + K)) * Raise.w));
        }
    }
    else if (raise) { float3 gt = gRaise - nG * dot(gRaise, nG); n = normalize(nG - gt * dRaise); }
    // (translucent, lying on something: a smooth sheet, most of its little humps levelled in the shading)
    else if (landed && Tint.w < 0.5 && sd < 1e8 && !raise) n = normalize(lerp(n, nS, More2.w > 0.99 ? 0 : 0.8));
    float4 clip = ToClip(p);
    POut o;
    o.depth = film ? zs : clip.z / clip.w;
    int2 hi = int2(1.0 / View.xy) - 1;
    // the light here: from around the pixel (not the one spot: the skin's own little highlights aren't the liquid's)
    float3 E = 0; float4 Es = 0;
    static const int2 taps[5] = { int2(0, 0), int2(7, 3), int2(-7, -3), int2(3, -7), int2(-3, 7) };
    // (for liquid lying on something: looked up a little way in under its surface, so its rim seen against the
    // background still takes the light of what it lies on)
    int2 lp = px;
    if (landed)
    {
        float4 lc = ToClip(p - n * 0.004);
        lp = int2((lc.xy / lc.w * float2(0.5, -0.5) + 0.5) / View.xy);
    }
    [unroll] for (int a = 0; a < 5; a++) Es += LightAt(clamp(lp + taps[a], int2(0, 0), hi));
    E = Es.rgb / max(Es.a, 1e-3);
    float trust = Es.a / 5;
    // how far behind the liquid's surface the thing it lies on is (far: it's in the air)
    float gap = max(sd - tb, 0);
    // (never much brighter than the picture is around there: a lamp behind a drop in the air isn't light on the drop)
    float2 wp = i.pos.xy / 64.0 - 0.5;
    float3 wide = WideAt(wp, hi >> 6);
    { float wl = max(wide.r, max(wide.g, wide.b)) * 3.2 + 0.02; float el0 = max(E.r, max(E.g, E.b)); E *= min(1, wl / max(el0, 1e-4)); }
    { float el = dot(E, float3(0.3, 0.5, 0.2)); E = lerp(float3(el, el, el), E, Up.w) * Cam.w; }
    // In the air it isn't lit like whatever happens to be behind it (it looked see-through: dark over dark, light
    // over light): there, the light is taken from all around in the picture.
    {
        int2 wh = hi >> 6;
        float3 around = (wide + WideAt(wp + float2(2.5, 0), wh) + WideAt(wp - float2(2.5, 0), wh) + WideAt(wp + float2(0, 2.5), wh) + WideAt(wp - float2(0, 2.5), wh)) / 5;
        float al = dot(around, float3(0.3, 0.5, 0.2));
        float3 Ea = lerp(float3(al, al, al), around, Up.w * 0.3) / 0.5 * Cam.w * Extra.x;
        E = lerp(E, Ea, max(landed ? 0 : smoothstep(0.006, 0.04, gap), 1 - trust));
    }
    float bright = max(E.r, max(E.g, E.b));
    float3 L = normalize(LightDir.xyz), H = normalize(L + V);
    float ndv = saturate(dot(n, V)), ndh = saturate(dot(n, H));
    float wrap = saturate(dot(n, L) * 0.5 + 0.5);
    float shade = lerp(1, lerp(0.78, 1.0, pow(ndv, 0.7)) * lerp(0.84, 1.04, wrap), LightDir.w);
    // (in the air: shaded round, as a rope of milk is, darker on its far side; flat, it was a white line drawn on the picture)
    if (!landed) shade = lerp(Extra.w, 1.05, wrap) * lerp(0.7, 1.0, pow(ndv, 0.5));
    // (translucent: a soft sheen, not a hard wet glint)
    // (where it stands thick it's wet-looking even so)
    float soft = Tint.w < 0.5 ? (((raise && hit) || !landed) ? max(More2.w, 0.55) : More2.w) : 1;
    float glint = pow(ndh, Shine.y * lerp(0.3, 1, soft)) * Shine.x * soft + pow(ndh, 14) * More.w * soft + pow(1 - ndv, 4) * Shine.z * (landed && Tint.w < 0.5 ? 0 : 1);
    // how much liquid is behind this spot of its surface: down to the thing it lies on, or through itself
    float3 g2;
    float thick = filmT;
    if (!film)
    {
        if (landed)
            // (from how far it is to the thing it lies on, which is smooth; measured through the balls it showed their grid)
            thick = min(gap, 1.5 * Par.x * rb0) + margin + 0.5 * Par.x * rb0 / (1 + sb0);
        else
        {
            float est = max(max(Field(p + rd * 0.0007, g2), 0) * 2.5, max(Field(p + rd * 0.002, g2), 0) * 2) + 0.0006;
            thick = min(gap, est) + 0.001;
        }
    }
    // Translucent, as in the reference: a thin hazy film you see the thing through, denser in a band along its rim
    // (where a real smear gathers) and where it stands in a pool or a drip.
    float milk = 0; float ndvA = saturate(dot(n, -rd));
    if (Tint.w < 0.5 || flatOnly)
    {
        // (opaque and solid: the same shape, covering more)
        float up = Tint.w < 0.5 ? 0 : (Tint.w < 1.5 ? Rim2b.z : 1);
        float tE = film ? filmT : 100;
        float edge = smoothstep(0, Rim.z, tE);
        float band = 1 - smoothstep(Rim.z, Rim.w, tE);
        float pool = film ? smoothstep(Rim2b.x, Rim2b.y, tE) : smoothstep(0.0012, 0.0045, gap);
        milk = edge * saturate(lerp(lerp(Rim.x, 1, up), lerp(Rim.y, 1, up), band) + pool * Rim2.x);
        // (in the air: thinner toward its edges, where the light goes through less of it)
        if (!landed) milk = Rim2.y * smoothstep(0, 0.0012, thick) * lerp(0.45, 1, sqrt(ndvA));
    }
    float alpha = (Tint.w < 0.5 || flatOnly) ? milk : (Tint.w < 1.5 ? smoothstep(0, 0.0022, thick) : smoothstep(0, 0.0007, thick));
    if (raise && !film)
    {
        // (rising out of the film: nothing where it's level with it, all there from a millimetre or so up)
        // (and never past the film's own outline)
        float up = smoothstep(0.00015, 0.0011, hRaise) * smoothstep(0, Rim.z * 0.6, swRaise - Rim2.w);
        float body = Tint.w < 0.5 ? saturate(Rim.y + 0.55 * smoothstep(0.0008, Raise.z * 0.85, hRaise)) : 1;
        alpha = up * body;
        glint *= up;
        // (on a thing that isn't skin the film is drawn here too, not by the game: under the raised part's fading foot it's still there)
        float4 matR = G1.Load(int3(px, 0));
        float tF = swRaise - Rim2.w;
        if (!IsSkin(matR) && up < 0.999 && tF > 0)
        {
            float upF = Tint.w < 0.5 ? 0 : (Tint.w < 1.5 ? Rim2b.z : 1);
            float bandF = 1 - smoothstep(Rim.z, Rim.w, tF);
            alpha = max(alpha, smoothstep(0, Rim.z, tF) * saturate(lerp(lerp(Rim.x, 1, upF), lerp(Rim.y, 1, upF), bandF) + smoothstep(Rim2b.x, Rim2b.y, tF) * Rim2.x));
        }
    }
    gOutRaised = raise && !film; gOutLanded = landed;
    if (film) glint *= alpha;
    alpha *= More.z;
    float3 lit = Tint.rgb * E * shade + float3(1, 0.98, 0.95) * glint * (0.15 + bright);
    float2 bend = float2(dot(n, Right.xyz), -dot(n, Up.xyz)) * 14;
    float3 through = Bg.Load(int3(clamp(px + int2(landed ? bend * 0.3 : bend), int2(0, 0), hi), 0)).rgb;
    if (!landed) through *= float3(0.93, 0.93, 0.9);
    // (liquid lying thin on something only ever lightens it, in its own colour: a thin rim was a grey ring on warm skin)
    // (translucent: matt and a little dimmer than pure white, as milk is; it gleamed like wet paint)
    if (Tint.w < 0.5) lit *= More2b.x;
    if (landed) lit = lerp(max(lit, through * 1.12), lit, smoothstep(0.2, 0.75, alpha));
    o.col = float4(lerp(through, lit, alpha), 1);
    gOutN = n; gOutA = alpha; gOutGap = film ? 0 : gap;
    if (Par.z > 0.5 && Par.z < 1.5) o.col = float4(n * 0.5 + 0.5, 1) * bright;
    if (Par.z > 1.5 && Par.z < 2.5) o.col = float4(E, 1);
    if (Par.z > 2.5 && Par.z < 3.5) o.col = film ? float4(alpha, 0, 0, 1) : float4(0, alpha, landed ? 0 : 1, 1);
    if (Par.z > 9.5) { int k = (int)Par.z - 10; float4 a = k == 0 ? G0.Load(int3(px, 0)) : k == 1 ? G1.Load(int3(px, 0)) : k == 2 ? G2.Load(int3(px, 0)) : k == 3 ? G3.Load(int3(px, 0)) : G4.Load(int3(px, 0)); o.col = float4(a.rgb * max(bright, 0.3), 1); }
    return o;
}

POut PsBlob(VOut i)
{
    POut o = Core(i);
    // (what lies on a thing is in the game's own layers already: here only what's in the air)
    if (More2b.z > 0.5 && gOutGap <= More2b.y)
    {
        // (except on hair: the game doesn't take the hair's colour from its layers, so there the liquid is drawn here)
        // (and on cloth, metal and so on: only skin takes its colour from the layers. Never on the eyes themselves)
        float4 mat = G1.Load(int3(int2(i.pos.xy), 0));
        if (mat.b > mat.r + 0.15) discard;
        // (on skin the film is the game's own by now; only what stands out of it is drawn here)
        if (IsSkin(mat) && !gOutRaised && gOutLanded) discard;
    }
    return o;
}

float4 PsNull(VOut i) : SV_Target0 { return 0; }

// Written into the game's own layers, before the game lights its picture: the colour of things turned toward the
// liquid's, the way they face toward the liquid's surface, what they're made of toward something wet. The game then
// lights it, shadows it and reflects in it as it does everything else.
struct GOut { float4 t0 : SV_Target0; float4 t1 : SV_Target1; float4 t2 : SV_Target2; float4 t3 : SV_Target3; float4 t4 : SV_Target4; };

GOut PsDecal(VOut i)
{
    POut c = Core(i);
    if (gOutGap > More2b.y) discard;
    // (not on the eyes themselves: they went blank white. What a thing is made of, from a copy of that layer)
    float4 mat = G1.Load(int3(int2(i.pos.xy), 0));
    if (!IsSkin(mat)) discard;
    GOut o;
    float3 en = gOutN * 0.5 + 0.5;
    o.t0 = float4(en, gOutA);
    o.t1 = float4(Mat.rgb, gOutA * Mat.w);
    o.t2 = float4(Tint.rgb, gOutA);
    o.t3 = 0;
    o.t4 = float4(en, gOutA);
    return o;
}

";

    private static void VolDispose()
    {
        foreach(var o in new[] { _volVs, _volPs, _volCb, _volRaster, _volDepthLess, _volDepthGreater, _volBgSrv, _volBg, _volZSrv, _volZ, _volRtv, _volDsv, _volDropsSrv, _volDropsBuf })
            Release(o);
        _volVs = _volPs = _volCb = _volRaster = _volDepthLess = _volDepthGreater = _volBgSrv = _volBg = _volZSrv = _volZ = _volRtv = _volDsv = _volDropsSrv = _volDropsBuf = 0;
        _volDropsCap = 0;
        for(int i = 0; i < 5; i++)
        {
            Release(_volGSrv[i]);
            Release(_volG[i]);
            _volGSrv[i] = _volG[i] = 0;
        }
        _volPendingFrame = _volDoneFrame = -2;
        for(int i = 0; i < 5; i++)
        {
            Release(_gRtv[i]);
            _gRtv[i] = 0;
        }
        Release(_gDsv); Release(_volPsDecal); Release(_volDecalBlend); Release(_volMatSrv); Release(_volMat); Release(_volFaceSrv); Release(_volFace); Release(_volGameCam);
        _volMat = _volMatSrv = _volFace = _volFaceSrv = _volGameCam = 0;
        _gDsv = _volPsDecal = _volDecalBlend = 0;
        _gPendingFrame = _gDoneFrame = -2;
    }

    private static nint _volPsDecal, _volDecalBlend, _volPsDecalFilm, _volPsNull, _volDsDecalLess, _volDsDecalGreater, _volDsClear, _volNoColour;
    private static int _volBuiltFrame = -2;
    private static nint _volMat, _volMatSrv, _volFace, _volFaceSrv;
    private static uint _volMatW, _volMatH, _volFaceW, _volFaceH;
    /// <summary>How far behind the liquid a thing may be for the liquid to count as lying on it (metres); further: it's in the air.</summary>
    public static float VolAirGap = 0.02f, VolAirGain = 1.3f, VolAirStep = 0.7f, VolAirDark = 0.45f;
    // The raised body on the film: from how far out of the thing it shows (m; 0: no raised body), how round it stands
    // where much has gathered (1: a ball), and how much is "much".
    public static float VolRaiseFrom = 0.0016f, VolRaiseFlat = 1f, VolRaiseAt = 3f, VolBeadFlat = 0.9f, VolBeadSize = 1.2f;
    public static int VolLaplaceTimes = 1;
    public static float VolWeighPow = 0.4f, VolWeighMost = 2.5f, VolBeadWeight = 4f;
    // (the levels of gathered liquid between which it rises, how high it stands at most (m), how strongly the film shows its slopes)
    public static float VolRaiseA = 1f, VolRaiseB = 8f, VolRaiseHigh = 0.007f, VolRaiseBump = 1.5f;
    private static uint _volDecalMask = 0xFFFFFFFF;
    /// <summary>Written into the game's own layers before it lights the picture (else: drawn on the lit picture).</summary>
    public static bool VolDecal = true;
    public static int VolMostInCell, VolMostLandedInCell, VolCellMost = 96;
    /// <summary>The liquid drawn with the game's own camera for the picture (its constants, copied at her draw), not the game's camera as it is now.</summary>
    public static bool VolGameCam = true;
    private static nint _volGameCam;
    private static int _volGameCamFrame = -2;

    /// <summary>At her draw into the game's layers: a copy of the camera constants it's drawn with.</summary>
    private static void VolKeepCamera(nint c)
    {
        if(!VolGameCam)
            return;
        nint cb = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 72))(c, 0, 1, &cb);
        if(cb == 0)
            return;
        try
        {
            BufferDesc d;
            ((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void>)V(cb, 10))(cb, &d);
            if(d.ByteWidth != 1024)
                return;
            if(_volGameCam == 0)
            {
                var device = Device();
                var nd = new BufferDesc { ByteWidth = 1024, Usage = 0, BindFlags = 4 };
                nint o = 0;
                if(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &nd, null, &o) < 0 || o == 0)
                {
                    VolGameCam = false;
                    return;
                }
                _volGameCam = o;
            }
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(c, 47))(c, _volGameCam, cb);
            _volGameCamFrame = _lqFrame;
        }
        finally
        {
            Release(cb);
        }
    }
    /// <summary>Research: frames with liquid, frames it wasn't put in the game's layers, frames it wasn't drawn after its lighting; the largest shift between the two cameras (pixels).</summary>
    public static int VolFrames, VolMissG, VolMissC;
    public static float VolShift;
    /// <summary>Research: the material layer under the liquid (its three numbers, how much), and which of them are written (bits: 1 red, 2 green, 4 blue).</summary>
    public static float VolMatR = 0.647f, VolMatG = 0.2f, VolMatB = 0.6f, VolMatA = 1f;
    public static uint VolMatMask = 0;

    private static void VolDecalBlendMake()
    {
        if(_volDecalBlend != 0 && _volDecalMask == VolMatMask)
            return;
        Release(_volDecalBlend);
        _volDecalBlend = 0;
        var device = Device();
        uint* bd = stackalloc uint[66];
        for(int i = 0; i < 66; i++)
            bd[i] = 0;
        bd[1] = 1; // each layer its own
        for(int rt = 0; rt < 8; rt++)
        {
            uint* t = bd + 2 + rt * 8;
            t[0] = 1; t[1] = 5; t[2] = 6; t[3] = 1; t[4] = 1; t[5] = 2; t[6] = 1;
            t[7] = rt switch { 0 => 7u, 1 => VolMatMask & 7u, 2 => 7u, 4 => 7u, _ => 0u };
        }
        nint o = 0;
        _volDecalBlend = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 20))(device, bd, &o), o, "liquid layers blend");
        _volDecalMask = VolMatMask;
    }

    // ---- The game's layers (the pass before its lighting): where she's drawn into them, and when it leaves them
    private static readonly nint[] _gRtv = new nint[5];
    private static nint _gDsv;
    private static int _gPendingFrame = -2, _gDoneFrame = -2, _gHits, _gHitsBefore;
    private static bool _gOn;

    private static void VolRememberG(nint* rtvs, nint dsv)
    {
        for(int i = 0; i < 5; i++)
            if(rtvs[i] != _gRtv[i])
            {
                Release(_gRtv[i]);
                _gRtv[i] = rtvs[i];
                if(rtvs[i] != 0)
                    ((delegate* unmanaged[Stdcall]<nint, uint>)V(rtvs[i], 1))(rtvs[i]);
            }
        if(dsv != _gDsv)
        {
            Release(_gDsv);
            _gDsv = dsv;
            if(dsv != 0)
                ((delegate* unmanaged[Stdcall]<nint, uint>)V(dsv, 1))(dsv);
        }
        if(_gPendingFrame != _lqFrame)
        {
            _gHitsBefore = _gHits;
            _gHits = 0;
            _gOn = true;
        }
        _gHits++;
        _gPendingFrame = _lqFrame;
    }

    private static void VolTargetsG(nint c, nint next)
    {
        bool ours = next != 0 && next == _gRtv[0];
        if(_gOn && !ours && _gHits >= _gHitsBefore && _gDoneFrame != _lqFrame)
        {
            _gDoneFrame = _lqFrame;
            if(!_lqFailed && VolDecal && _gRtv[0] != 0 && _gDsv != 0)
            {
                _volInside = true;
                try
                {
                    VolDraw(c, true);
                }
                catch(Exception e)
                {
                    _lqFailed = true;
                    LiquidError = e.Message;
                }
                finally
                {
                    _volInside = false;
                }
            }
        }
        _gOn = ours;
    }

    private static void VolSetup()
    {
        var device = Device();
        _volVs = Compile("VsBlob", "vs_5_0", VolHlsl);
        _volPs = Compile("PsBlob", "ps_5_0", VolHlsl);
        _volPsDecal = Compile("PsDecal", "ps_5_0", "#define SURFACE_ONLY 1\n" + VolHlsl);
        _volPsDecalFilm = Compile("PsDecal", "ps_5_0", VolHlsl);
        _volPsNull = Compile("PsNull", "ps_5_0", VolHlsl);
        {
            // each pixel once (a bit of the stencil marks it; cleared again afterwards), the depth as the game left it
            uint* sd = stackalloc uint[13];
            for(int pass = 0; pass < 3; pass++)
            {
                sd[0] = pass < 2 ? 1u : 0u; sd[1] = 0; sd[2] = pass == 0 ? 4u : (pass == 1 ? 7u : 8u); sd[3] = 1; sd[4] = 0x80u | (0x80u << 8);
                sd[5] = 1; sd[6] = 1; sd[7] = pass < 2 ? 3u : 2u; sd[8] = pass < 2 ? 6u : 8u;
                sd[9] = 1; sd[10] = 1; sd[11] = pass < 2 ? 3u : 2u; sd[12] = pass < 2 ? 6u : 8u;
                nint so = 0;
                var made = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 21))(device, sd, &so), so, "liquid layers depth");
                if(pass == 0) _volDsDecalLess = made; else if(pass == 1) _volDsDecalGreater = made; else _volDsClear = made;
            }
            uint* nb = stackalloc uint[66];
            for(int i = 0; i < 66; i++)
                nb[i] = 0;
            for(int rt = 0; rt < 8; rt++)
            {
                uint* t = nb + 2 + rt * 8;
                t[1] = 2; t[2] = 1; t[3] = 1; t[4] = 2; t[5] = 1; t[6] = 1; t[7] = 0;
            }
            nint bo = 0;
            _volNoColour = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 20))(device, nb, &bo), bo, "liquid no colour");
        }
        nint o = 0;
        var cb = new BufferDesc { ByteWidth = (uint)((sizeof(VolConstants) + 15) / 16 * 16), Usage = 2, BindFlags = 4, CpuAccessFlags = 0x10000 };
        _volCb = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cb, null, &o), o, "liquid body constants");
        uint* rd = stackalloc uint[10];
        for(int i = 0; i < 10; i++)
            rd[i] = 0;
        rd[0] = 3; rd[1] = 1; rd[6] = 1;
        o = 0;
        _volRaster = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 22))(device, rd, &o), o, "liquid body raster");
        uint* dd = stackalloc uint[13];
        for(int pass = 0; pass < 2; pass++)
        {
            dd[0] = 1; dd[1] = 1; dd[2] = pass == 0 ? 4u : 7u; dd[3] = 0; dd[4] = 0;
            dd[5] = 1; dd[6] = 1; dd[7] = 1; dd[8] = 8;
            dd[9] = 1; dd[10] = 1; dd[11] = 1; dd[12] = 8;
            o = 0;
            var made = Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)V(device, 21))(device, dd, &o), o, "liquid body depth");
            if(pass == 0) _volDepthLess = made; else _volDepthGreater = made;
        }
        if(_lqCells == 0)
        {
            var cd = new BufferDesc { ByteWidth = LqTable * 4, Usage = 2, BindFlags = 8, CpuAccessFlags = 0x10000, MiscFlags = 0x40, StructureByteStride = 4 };
            o = 0;
            _lqCells = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cd, null, &o), o, "liquid cells");
            var sv = new BufferSrvDesc { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = LqTable };
            o = 0;
            _lqCellsSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, BufferSrvDesc*, nint*, int>)V(device, 7))(device, _lqCells, &sv, &o), o, "liquid cells view");
        }
    }

    // The game's draw of one of her meshes, into its picture: where the liquid will be drawn (kept for the pass's end).
    private static void VolRemember(nint rtv, nint dsv)
    {
        if(rtv != _volRtv)
        {
            Release(_volRtv);
            _volRtv = rtv;
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(rtv, 1))(rtv);
        }
        if(dsv != _volDsv)
        {
            Release(_volDsv);
            _volDsv = dsv;
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(dsv, 1))(dsv);
        }
        if(_volPendingFrame != _lqFrame)
        {
            _volHitsBefore = _volHits;
            _volHits = 0;
        }
        _volHits++;
        _volPendingFrame = _lqFrame;
    }

    // The game's draw of one of her meshes into its layers (colour, shape and so on, before any light): which they are.
    private static void VolLayers(nint* rtvs)
    {
        var device = Device();
        for(int i = 0; i < 5; i++)
        {
            nint res = 0;
            if(rtvs[i] != 0)
                ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(rtvs[i], 7))(rtvs[i], &res);
            if(res == _volG[i])
            {
                Release(res);
                continue;
            }
            Release(_volGSrv[i]);
            Release(_volG[i]);
            _volG[i] = res;
            _volGSrv[i] = 0;
            if(res != 0)
            {
                nint o = 0;
                ((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 7))(device, res, null, &o);
                _volGSrv[i] = o;
            }
        }
        _volGSeen = 0;
        for(int i = 0; i < 5; i++)
            if(_volGSrv[i] != 0)
                _volGSeen++;
    }

    [ThreadStatic] private static bool _volInside;
    /// <summary>Which of the game's turnings-away from her picture the liquid is drawn at (research).</summary>
    public static int VolLeaveAt = -1;
    private static int _volHitsBefore;
    public static int VolProbe;
    public static string VolLeaves = "";
    private static int _volLeaveFrame = -2, _volLeaveCount, _volHits;
    private static bool _volOn;
    private static System.Text.StringBuilder? _volLog;

    // The game sets what it draws into. While the liquid's picture is the one it has: note each time it turns away.
    private static void VolTargets(nint c, nint next)
    {
        if(_volLeaveFrame != _lqFrame)
        {
            _volLeaveFrame = _lqFrame;
            _volLeaveCount = 0;
            _volOn = true; // (it was the one bound when she was drawn)
            if(VolProbe > 0)
            {
                if(_volLog != null)
                    VolLeaves = _volLog.ToString();
                VolProbe--;
                _volLog = VolProbe > 0 ? new System.Text.StringBuilder() : null;
            }
        }
        bool ours = next == _volRtv;
        if(_volOn && !ours)
        {
            if(_volLog != null)
            {
                uint f = 0, w = 0;
                if(next != 0)
                {
                    nint res = 0;
                    ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(next, 7))(next, &res);
                    if(res != 0)
                    {
                        Texture2DDesc td;
                        ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(res, 10))(res, &td);
                        f = td.Format; w = td.Width;
                        Release(res);
                    }
                }
                _volLog.Append($" leave {_volLeaveCount} after {_volHits} of her draws -> format {f} width {w};");
            }
            // (when all of her has been drawn: as many of her draws as the frame before had. The game leaves and comes
            // back between her parts, and what's in the picture before her last part isn't the finished skin)
            if((VolLeaveAt >= 0 ? _volLeaveCount == VolLeaveAt : _volHits >= _volHitsBefore) && _volDoneFrame != _lqFrame)
                VolLeaving(c);
            _volLeaveCount++;
        }
        _volOn = ours;
    }

    private static void VolLeaving(nint c)
    {
        _volDoneFrame = _lqFrame;
        if(_lqFailed || _volRtv == 0)
            return;
        _volInside = true;
        try
        {
            VolDraw(c);
        }
        catch(Exception e)
        {
            _lqFailed = true;
            LiquidError = e.Message;
        }
        finally
        {
            _volInside = false;
        }
    }

    /// <summary>Before every draw of the game's while the liquid waits: has the game left the picture she was drawn in?</summary>
    private static void VolCheckEnd(nint c)
    {
        if(_volPendingFrame != _lqFrame || _volDoneFrame == _lqFrame || _volRtv == 0)
            return;
        nint now = 0;
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)V(c, 89))(c, 1, &now, null);
        Release(now);
        if(now == _volRtv)
            return;
        VolLeaving(c);
    }

    private static void VolAdd(ref int n, Vector3 p, float r)
    {
        if(n >= 120000)
            return;
        if(n >= _volBalls.Length)
            Array.Resize(ref _volBalls, _volBalls.Length * 2);
        if(n >= _volAux.Length)
            Array.Resize(ref _volAux, Math.Max(_volAux.Length * 2, n + 1));
        _volAux[n] = default;
        _volBalls[n++] = new Vector4(p, MathF.Min(r, VolCell * 0.5f / 1.45f));
    }

    // (for each ball: which way is out of what it lies on, and how flat it lies there: 1 / flatness - 1; nothing for one in the air)
    private static Vector4[] _volAux = new Vector4[4096], _volSorted = new Vector4[8192];
    private static nint _volDropsBuf, _volDropsSrv;
    private static int _volDropsCap;

    private static int VolBuild(ClimaxLook look)
    {
        int count = LiquidSource!.Take(ref _lqTake);
        LqAhead[Math.Clamp(Limber.Rig.ClimaxService.TakenSeq - _lqPresentSeq, 0, 3)]++;
        LqDrawThread = Environment.CurrentManagedThreadId;
        // ("how deep it is there": higher, and the drops sit less far in)
        VolSinkNow = Math.Clamp(VolSink - (look.CoatHeight - 0.3f) * 0.45f, 0.05f, 0.62f);
        int n = 0;
        float spread = MathF.Max(look.CoatSpread, 0.2f) * 0.72f * VolCoat;
        // (the landed ones first: they're joined up afterwards)
        for(int i = 0; i < count; i++)
        {
            ref var pc = ref _lqTake[i];
            if(pc.U.W > 0.5f || pc.B.W >= 0f)
                continue;
            float r = MathF.Abs(pc.A.W) * spread;
            if(n >= _volNrm.Length)
                Array.Resize(ref _volNrm, _volNrm.Length * 2);
            if(n < 120000)
            {
                _volNrm[n] = new Vector4(pc.U.X, pc.U.Y, pc.U.Z, 1f);
                if(n >= _volKey.Length)
                    Array.Resize(ref _volKey, Math.Max(_volKey.Length * 2, n + 1));
                _volKey[n] = (int)pc.V.X;
                if(n >= _volBead.Length)
                    Array.Resize(ref _volBead, Math.Max(_volBead.Length * 2, n + 1));
                _volBead[n] = pc.V.Y;
                if(n >= _volSub.Length)
                    Array.Resize(ref _volSub, Math.Max(_volSub.Length * 2, n + 1));
                _volSub[n] = (int)pc.V.Z;
            }
            VolAdd(ref n, new Vector3(pc.A.X, pc.A.Y, pc.A.Z), r);
        }
        if(VolMerge > 0f && n > 1)
        {
            n = VolCluster(n);
            VolEvenOut(n);
        }
        // sunk into what they lie on: a lone drop most (a thin coat), less where more has gathered (it stands higher)
        for(int i = 0; i < n; i++)
        {
            var b = _volBalls[i];
            var nr = _volNrm[i];
            float len = MathF.Sqrt(nr.X * nr.X + nr.Y * nr.Y + nr.Z * nr.Z);
            if(len < 1e-5f)
                continue;
            float heap = Math.Clamp((nr.W - 1f) / VolHeapAt, 0f, 1f);
            float sink = VolSinkNow + (VolSinkHeap - VolSinkNow) * heap;
            float flat = Math.Clamp(VolFlat + (VolFlatHeap - VolFlat) * heap, 0.15f, 1f);
            if(VolDecal && VolRaiseFrom > 0f)
            {
                // (with the film for the thin of it, the balls are only the thick of it: standing rounder the more has gathered)
                float much = Math.Clamp((nr.W - 1f) / MathF.Max(VolRaiseAt, 0.1f), 0f, 1f);
                flat = Math.Clamp(VolFlat + (VolRaiseFlat - VolFlat) * much * much, 0.15f, 1f);
                // (the head of a run: a round bead)
                if(_volBead[i] > 0.5f)
                {
                    flat = MathF.Max(flat, VolBeadFlat);
                    b.W = MathF.Min(b.W * VolBeadSize, VolCell * 0.5f / 1.45f);
                }
            }
            float k = b.W * sink * flat / len;
            _volBalls[i] = new Vector4(b.X - nr.X * k, b.Y - nr.Y * k, b.Z - nr.Z * k, b.W);
            // (how much liquid it stands for: more where more drops were gathered into it, most at the head of a run)
            float heavy = VolDecal ? Math.Clamp(MathF.Pow(MathF.Max(nr.W, 1f), VolWeighPow), 1f, VolWeighMost) * (_volBead[i] > 0.5f ? VolBeadWeight : 1f) : 1f;
            _volAux[i] = new Vector4(nr.X / len * heavy, nr.Y / len * heavy, nr.Z / len * heavy, 1f / flat - 1f);
        }
        int landedEnd = n;
        for(int i = 0; i < count; i++)
        {
            ref var pc = ref _lqTake[i];
            var a = new Vector3(pc.A.X, pc.A.Y, pc.A.Z);
            if(pc.U.W > 0.5f)
            {
                // a stretched drop: balls along its longest axis
                var ax1 = new Vector3(pc.U.X, pc.U.Y, pc.U.Z);
                var ax2 = new Vector3(pc.V.X, pc.V.Y, pc.V.Z);
                var ax3 = new Vector3(pc.B.X, pc.B.Y, pc.B.Z);
                float l1 = ax1.Length(), l2 = ax2.Length(), l3 = ax3.Length();
                var longest = l1 >= l2 && l1 >= l3 ? ax1 : (l2 >= l3 ? ax2 : ax3);
                float len = longest.Length();
                float thin = MathF.Max((l1 + l2 + l3 - len) * 0.5f, 0.0004f);
                // (a ball every ball's width as it's drawn, no closer: set by the drop's own size, with the balls drawn
                // twice as big, there were three times the balls needed, each one's rays through all the others:
                // a spurt in the air took a tenth of a second a frame)
                int steps = Math.Clamp((int)MathF.Ceiling(len / (thin * VolAir * VolAirStep)), 1, 12);
                for(int k = -steps; k <= steps; k++)
                    VolAdd(ref n, a + longest * (steps == 0 ? 0 : (float)k / steps * (1f - thin / MathF.Max(len, thin) * 0.5f)), thin * VolAir);
            }
            else if(pc.B.W < 0f)
            {
            }
            else
            {
                var b = new Vector3(pc.B.X, pc.B.Y, pc.B.Z);
                float ra = pc.A.W, rb = pc.B.W;
                float len = (b - a).Length();
                float big = pc.V.W > 1.5f ? VolString : (pc.V.W > 0.5f ? VolAir / 0.6f * 0.92f : VolAir);
                int steps = Math.Clamp((int)MathF.Ceiling(len / (MathF.Max(MathF.Min(ra, rb), 0.0004f) * big * VolAirStep)), 1, 16);
                for(int k = 0; k <= steps; k++)
                {
                    float t = (float)k / steps;
                    VolAdd(ref n, Vector3.Lerp(a, b, t), (ra + (rb - ra) * t) * big);
                }
            }
        }
        // (in the air: balls lying almost on top of each other made one. A thick stream is many ropes and the strings
        // between their drops, a few hundred balls in one cell of the grid; past the drawing's limit for a cell the
        // rest were left out, liquid already landed there with them, and each pixel went through all of them)
        if(VolAirMerge > 0f && n - landedEnd > 1)
            n = VolMergeAir(landedEnd, n);
        _volLandedEnd = landedEnd;
        _volJoinStart = n;
        // (not with the film: its outline is the drops' reaches added up, and the balls between made it a web of rings)
        if(VolLink > 0f && landedEnd > 0 && !VolDecal)
            n = VolJoin(n, landedEnd);
        return n;
    }

    private static int[] _vjHead = new int[16384], _vjNext = new int[1024];
    public static float VolAirMerge = 0.6f;
    private static readonly Dictionary<(int, int, int), int> _vaCell = new();

    private static int VolMergeAir(int from, int n)
    {
        // (a grid as fine as a fraction of the typical ball in the air)
        float sum = 0f;
        for(int i = from; i < n; i++)
            sum += _volBalls[i].W;
        float cell = MathF.Max(sum / (n - from) * VolAirMerge, 0.0008f);
        _vaCell.Clear();
        int w = from;
        for(int i = from; i < n; i++)
        {
            var b = _volBalls[i];
            var key = ((int)MathF.Floor(b.X / cell), (int)MathF.Floor(b.Y / cell), (int)MathF.Floor(b.Z / cell));
            if(_vaCell.TryGetValue(key, out int at))
            {
                if(b.W > _volBalls[at].W)
                    _volBalls[at].W = b.W;
                continue;
            }
            _vaCell[key] = w;
            _volBalls[w] = b;
            _volAux[w] = _volAux[i];
            w++;
        }
        return w;
    }
    private static float[] _veAvg = new float[1024];
    private static Vector3[] _vePos = new Vector3[1024], _veOld = new Vector3[1024];

    // How much has gathered at each landed ball, evened out over the balls around it (a centimetre or so): where
    // one stood higher than its neighbours for holding a few more drops, the liquid was a heap of lumps.
    private static void VolEvenOut(int landed)
    {
        const float cell = 0.011f;
        if(_vjNext.Length < landed)
            _vjNext = new int[Math.Max(landed, _vjNext.Length * 2)];
        if(_veAvg.Length < landed)
        {
            _veAvg = new float[Math.Max(landed, _veAvg.Length * 2)];
            _vePos = new Vector3[_veAvg.Length];
            _veOld = new Vector3[_veAvg.Length];
        }
        Array.Fill(_vjHead, -1);
        static int H(int x, int y, int z) => (int)((((uint)(x * 73856093)) ^ ((uint)(y * 19349663)) ^ ((uint)(z * 83492791))) & 16383);
        for(int i = 0; i < landed; i++)
        {
            var p = _volBalls[i];
            int h = H((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell));
            _vjNext[i] = _vjHead[h];
            _vjHead[h] = i;
            _veOld[i] = new Vector3(p.X, p.Y, p.Z);
        }
        for(int i = 0; i < landed; i++)
        {
            var p = _volBalls[i];
            int cx = (int)MathF.Floor(p.X / cell), cy = (int)MathF.Floor(p.Y / cell), cz = (int)MathF.Floor(p.Z / cell);
            float sum = 0f, wsum = 0f, mx = 0f, my = 0f, mz = 0f;
            for(int dz = -1; dz <= 1; dz++)
            for(int dy = -1; dy <= 1; dy++)
            for(int dx = -1; dx <= 1; dx++)
                for(int j = _vjHead[H(cx + dx, cy + dy, cz + dz)]; j >= 0; j = _vjNext[j])
                {
                    var q = _volBalls[j];
                    float ddx = q.X - p.X, ddy = q.Y - p.Y, ddz = q.Z - p.Z;
                    float d2 = ddx * ddx + ddy * ddy + ddz * ddz;
                    if(d2 > cell * cell * 2.25f)
                        continue;
                    float w = 1f - d2 / (cell * cell * 2.25f);
                    sum += _volNrm[j].W * w;
                    wsum += w;
                    mx += q.X * w; my += q.Y * w; mz += q.Z * w;
                }
            _veAvg[i] = wsum > 0f ? sum / wsum : _volNrm[i].W;
            _vePos[i] = wsum > 0f ? new Vector3(mx, my, mz) / wsum : new Vector3(p.X, p.Y, p.Z);
        }
        // (and each ball drawn toward the middle of those around it, as Yu and Turk do for particle fluids and Blender's
        // mesher does with its smoothing: a ragged, lobed outline becomes a flowing one)
        for(int i = 0; i < landed; i++)
        {
            _volNrm[i].W = _veAvg[i];
            var b = _volBalls[i];
            var to = Vector3.Lerp(new Vector3(b.X, b.Y, b.Z), _vePos[i], VolLaplace);
            _volBalls[i] = new Vector4(to, b.W);
        }
        // (and again, with the same neighbours: twice round is a good deal smoother than once)
        for(int pass = 1; pass < VolLaplaceTimes; pass++)
        {
            for(int i = 0; i < landed; i++)
            {
                var p = _volBalls[i];
                int cx = (int)MathF.Floor(_veOld[i].X / cell), cy = (int)MathF.Floor(_veOld[i].Y / cell), cz = (int)MathF.Floor(_veOld[i].Z / cell);
                float wsum = 0f, mx = 0f, my = 0f, mz = 0f;
                for(int dz = -1; dz <= 1; dz++)
                for(int dy = -1; dy <= 1; dy++)
                for(int dx = -1; dx <= 1; dx++)
                    for(int j = _vjHead[H(cx + dx, cy + dy, cz + dz)]; j >= 0; j = _vjNext[j])
                    {
                        var q = _volBalls[j];
                        float ddx = q.X - p.X, ddy = q.Y - p.Y, ddz = q.Z - p.Z;
                        float d2 = ddx * ddx + ddy * ddy + ddz * ddz;
                        if(d2 > cell * cell * 2.25f)
                            continue;
                        float w = 1f - d2 / (cell * cell * 2.25f);
                        wsum += w;
                        mx += q.X * w; my += q.Y * w; mz += q.Z * w;
                    }
                _vePos[i] = wsum > 0f ? new Vector3(mx, my, mz) / wsum : new Vector3(p.X, p.Y, p.Z);
            }
            for(int i = 0; i < landed; i++)
            {
                var b = _volBalls[i];
                _volBalls[i] = new Vector4(Vector3.Lerp(new Vector3(b.X, b.Y, b.Z), _vePos[i], VolLaplace), b.W);
            }
        }
    }
    private static int[] _vcKey = new int[3072];
    private static Vector4[] _vcSum = new Vector4[1024], _volNrm = new Vector4[4096], _vcNrm = new Vector4[1024];
    private static float[] _vcMax = new float[1024];
    private static int[] _volKey = new int[4096], _volSub = new int[4096];
    // (the drop at the head of a run: a bead)
    private static float[] _volBead = new float[4096], _vcBead = new float[1024];
    public static int VolLandedIn, VolLandedOut;

    // Landed drops lying nearly on top of each other made into one ball (many of them cost a lot to draw and add
    // nothing to see): one for each little box of space, at their middle, as big as the biggest.
    private static int VolCluster(int landed)
    {
        // (coarser the more there is: the cost of drawing goes by the fourth power of how close the balls lie, and
        // where so much has landed it's one sheet anyway)
        float box = VolMerge * Math.Clamp(MathF.Sqrt(landed / VolMergeFrom), 1f, VolMergeMost);
        VolMergeNow = box;
        if(_vjNext.Length < landed)
            _vjNext = new int[Math.Max(landed, _vjNext.Length * 2)];
        if(_vcSum.Length < landed)
        {
            int cap = Math.Max(landed, _vcSum.Length * 2);
            _vcSum = new Vector4[cap];
            _vcNrm = new Vector4[cap];
            _vcMax = new float[cap];
            _vcBead = new float[cap];
            _vcKey = new int[cap * 3];
        }
        Array.Fill(_vjHead, -1);
        int made = 0;
        for(int i = 0; i < landed; i++)
        {
            var p = _volBalls[i];
            int x = (int)MathF.Floor(p.X / box), y = (int)MathF.Floor(p.Y / box), z = (int)MathF.Floor(p.Z / box);
            // (set on a point of someone's skin: gathered by that point, so it's the same ball from frame to frame as she
            // moves. By boxes of the world, drops crossed from box to box with her breathing and the liquid jittered)
            if(_volKey[i] > 0)
                (x, y, z) = (_volKey[i], int.MinValue, _volSub[i]);
            int h = (int)((((uint)(x * 73856093)) ^ ((uint)(y * 19349663)) ^ ((uint)(z * 83492791))) & 16383);
            int at = _vjHead[h];
            while(at >= 0 && (_vcKey[at * 3] != x || _vcKey[at * 3 + 1] != y || _vcKey[at * 3 + 2] != z))
                at = _vjNext[at];
            if(at < 0)
            {
                at = made++;
                _vcKey[at * 3] = x; _vcKey[at * 3 + 1] = y; _vcKey[at * 3 + 2] = z;
                _vcSum[at] = default;
                _vcNrm[at] = default;
                _vcMax[at] = 0f;
                _vcBead[at] = 0f;
                _vjNext[at] = _vjHead[h];
                _vjHead[h] = at;
            }
            _vcSum[at] += new Vector4(p.X, p.Y, p.Z, 1f);
            _vcNrm[at] += _volNrm[i];
            _vcMax[at] = MathF.Max(_vcMax[at], p.W);
            _vcBead[at] = MathF.Max(_vcBead[at], _volBead[i]);
        }
        for(int k = 0; k < made; k++)
        {
            var sum = _vcSum[k];
            // (a little bigger for each one more that's in it: where much has gathered it stands higher)
            _volBalls[k] = new Vector4(sum.X / sum.W, sum.Y / sum.W, sum.Z / sum.W, MathF.Min(_vcMax[k] * (1f + VolGrow * MathF.Min(sum.W - 1f, 5f)), VolCell * 0.5f / 1.45f));
            _volNrm[k] = _vcNrm[k];
            _volBead[k] = _vcBead[k];
        }
        VolLandedIn = landed;
        VolLandedOut = made;
        return made;
    }
    private static uint[] _volCellOf = new uint[1024];
    private static readonly int[] _volCounts = new int[LqTable], _volStart = new int[LqTable];

    // Landed drops near each other but not touching: a ball between each and its nearest two, so a row of them is a
    // trail, not a string of pearls.
    private static int VolJoin(int n, int landed)
    {
        const float cell = 0.026f;
        if(_vjNext.Length < landed)
            _vjNext = new int[Math.Max(landed, _vjNext.Length * 2)];
        Array.Fill(_vjHead, -1);
        static int H(int x, int y, int z) => (int)((((uint)(x * 73856093)) ^ ((uint)(y * 19349663)) ^ ((uint)(z * 83492791))) & 16383);
        for(int i = 0; i < landed; i++)
        {
            var p = _volBalls[i];
            int h = H((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell));
            _vjNext[i] = _vjHead[h];
            _vjHead[h] = i;
        }
        for(int i = 0; i < landed; i++)
        {
            var p = _volBalls[i];
            var pi = new Vector3(p.X, p.Y, p.Z);
            int cx = (int)MathF.Floor(p.X / cell - 0.5f), cy = (int)MathF.Floor(p.Y / cell - 0.5f), cz = (int)MathF.Floor(p.Z / cell - 0.5f);
            int b1 = -1, b2 = -1; float d1 = float.MaxValue, d2 = float.MaxValue;
            float far = MathF.Min(p.W * VolLink, cell * 0.5f), near = p.W * 0.8f;
            for(int dz = 0; dz <= 1; dz++)
            for(int dy = 0; dy <= 1; dy++)
            for(int dx = 0; dx <= 1; dx++)
                for(int j = _vjHead[H(cx + dx, cy + dy, cz + dz)]; j >= 0; j = _vjNext[j])
                {
                    if(j == i)
                        continue;
                    var q = _volBalls[j];
                    float ddx = q.X - p.X, ddy = q.Y - p.Y, ddz = q.Z - p.Z;
                    float d = ddx * ddx + ddy * ddy + ddz * ddz;
                    if(d < near * near || d > far * far)
                        continue;
                    d = MathF.Sqrt(d);
                    if(d < d1) { b2 = b1; d2 = d1; b1 = j; d1 = d; }
                    else if(d < d2 && j != b1) { b2 = j; d2 = d; }
                }
            // (a drop all by itself is a small bead, not a wide disc)
            if(b1 < 0)
            {
                // (and lies flatter: a little smear, not a pearl)
                _volBalls[i].W *= VolLone;
                if(i < _volAux.Length && _volAux[i].W > 0f)
                    _volAux[i].W = 1f / VolLoneFlat - 1f;
            }
            for(int k = 0; k < 2; k++)
            {
                int j = k == 0 ? b1 : b2;
                if(j < 0 || (j < i && k == 0 && false))
                    continue;
                var q = _volBalls[j];
                var qj = new Vector3(q.X, q.Y, q.Z);
                float d = k == 0 ? d1 : d2;
                float r = MathF.Min(p.W, q.W) * 0.92f;
                int steps = d > p.W * 1.3f ? 2 : 1;
                for(int m = 1; m <= steps; m++)
                {
                    VolAdd(ref n, Vector3.Lerp(pi, qj, (float)m / (steps + 1)), r);
                    if(n - 1 < _volAux.Length && n - 1 > i)
                        _volAux[n - 1] = _volAux[i];
                }
            }
        }
        return n;
    }

    private static void VolDraw(nint c, bool decal = false)
    {
        var toRtv = decal ? _gRtv[0] : _volRtv;
        var toDsv = decal ? _gDsv : _volDsv;
        var look = LiquidLook();
        if(LiquidSource == null || look == null)
            return;
        if(_volVs == 0)
            VolSetup();
        int n;
        Mapped m;
        if(_volBuiltFrame != _lqFrame)
        {
        long b0 = System.Diagnostics.Stopwatch.GetTimestamp();
        n = VolBuild(look);
        _volBlobs = n;
        _volBuiltFrame = _lqFrame;
        if(n == 0)
            return;
        // sorted into the grid
        if(_volSorted.Length < n * 2)
            _volSorted = new Vector4[Math.Max(n * 2, _volSorted.Length * 2)];
        if(_volCellOf.Length < n)
            _volCellOf = new uint[Math.Max(n, _volCellOf.Length * 2)];
        var cellOf = _volCellOf;
        var counts = _volCounts;
        Array.Clear(counts);
        float sumR = 0;
        for(int i = 0; i < n; i++)
        {
            var p = _volBalls[i];
            uint h = LqHash((int)MathF.Floor(p.X / VolCell), (int)MathF.Floor(p.Y / VolCell), (int)MathF.Floor(p.Z / VolCell));
            cellOf[i] = h;
            counts[h]++;
            sumR += p.W;
        }
        _volMeanR = sumR / n;
        int most = 0;
        for(int h = 0; h < LqTable; h++)
            if(counts[h] > most)
                most = counts[h];
        VolMostInCell = most;
        {
            var lc = new Dictionary<uint, int>();
            int ml = 0;
            for(int i = 0; i < _volLandedEnd && i < n; i++)
            {
                int c2 = lc.GetValueOrDefault(cellOf[i]) + 1;
                lc[cellOf[i]] = c2;
                if(c2 > ml) ml = c2;
            }
            VolMostLandedInCell = ml;
        }
        var start = _volStart;
        int at = 0;
        for(int h = 0; h < LqTable; h++)
        {
            start[h] = at;
            _lqTable[h] = (uint)(at << 8) | (uint)Math.Min(counts[h], 255);
            at += counts[h];
        }
        for(int i = 0; i < n; i++)
        {
            var ball = _volBalls[i];
            // (the sign of its size: lying on something, or in the air)
            if(i < _volLandedEnd || i >= _volJoinStart)
                ball.W = -ball.W;
            int to = start[cellOf[i]]++;
            _volSorted[to * 2] = ball;
            _volSorted[to * 2 + 1] = _volAux[i];
        }
        if(n > _volDropsCap)
        {
            _volGrew = true;
            Release(_volDropsSrv);
            Release(_volDropsBuf);
            _volDropsBuf = _volDropsSrv = 0;
            _volDropsCap = 0;
            int cap = Math.Max(2048, (int)BitOperations.RoundUpToPowerOf2((uint)n));
            var dv = Device();
            var dd = new BufferDesc { ByteWidth = (uint)(cap * 32), Usage = 2, BindFlags = 8, CpuAccessFlags = 0x10000, MiscFlags = 0x40, StructureByteStride = 32 };
            nint made = 0;
            _volDropsBuf = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(dv, 3))(dv, &dd, null, &made), made, "liquid body balls");
            var sv = new BufferSrvDesc { Format = 0, ViewDimension = 1, FirstElement = 0, NumElements = (uint)cap };
            made = 0;
            _volDropsSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, BufferSrvDesc*, nint*, int>)V(dv, 7))(dv, _volDropsBuf, &sv, &made), made, "liquid body balls view");
            _volDropsCap = cap;
        }
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _volDropsBuf, 0, 4, 0, &m) < 0)
            return;
        fixed(Vector4* src = _volSorted)
            Buffer.MemoryCopy(src, m.Data, (long)_volDropsCap * 32, (long)n * 32);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _volDropsBuf, 0);
        if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _lqCells, 0, 4, 0, &m) < 0)
            return;
        fixed(uint* src = _lqTable)
            Buffer.MemoryCopy(src, m.Data, LqTable * 4, LqTable * 4);
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _lqCells, 0);
        _volLastBuildMs = (System.Diagnostics.Stopwatch.GetTimestamp() - b0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _volBuildMs += (_volLastBuildMs - _volBuildMs) * 0.1;
        }
        n = _volBlobs;
        if(n == 0)
            return;

        // the picture so far: a copy to read
        nint tex = 0;
        ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(toRtv, 7))(toRtv, &tex);
        if(tex == 0)
            return;
        if(decal)
        {
            VolDecalBlendMake();
            // copies of the layer that says what each thing is made of, and of the one that says which way it faces
            // (they're being drawn into, so can't be read themselves)
            void CopyOf(nint rtvOf, ref nint copy, ref nint srv, ref uint cw, ref uint ch)
            {
                nint mt = 0;
                if(rtvOf != 0)
                    ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(rtvOf, 7))(rtvOf, &mt);
                if(mt == 0)
                    return;
                Texture2DDesc md;
                ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(mt, 10))(mt, &md);
                if(copy == 0 || md.Width != cw || md.Height != ch)
                {
                    Release(srv);
                    Release(copy);
                    copy = srv = 0;
                    var dv = Device();
                    var nd2 = new Texture2DDesc { Width = md.Width, Height = md.Height, MipLevels = 1, ArraySize = 1, Format = md.Format, SampleCount = 1, BindFlags = 8 };
                    nint mo = 0;
                    if(md.SampleCount == 1 && ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(dv, 5))(dv, &nd2, null, &mo) >= 0)
                    {
                        copy = mo;
                        mo = 0;
                        if(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(dv, 7))(dv, copy, null, &mo) >= 0)
                            srv = mo;
                    }
                    cw = md.Width; ch = md.Height;
                }
                if(copy != 0)
                    ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(c, 47))(c, copy, mt);
                Release(mt);
            }
            CopyOf(_gRtv[1], ref _volMat, ref _volMatSrv, ref _volMatW, ref _volMatH);
            CopyOf(_gRtv[0], ref _volFace, ref _volFaceSrv, ref _volFaceW, ref _volFaceH);
        }
        try
        {
            Texture2DDesc td;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(tex, 10))(tex, &td);
            var device = Device();
            if(!decal && (_volBg == 0 || td.Width != _volBgW || td.Height != _volBgH || td.Format != _volBgF))
            {
                Release(_volBgSrv);
                Release(_volBg);
                _volBg = _volBgSrv = 0;
                var nd = new Texture2DDesc { Width = td.Width, Height = td.Height, MipLevels = 7, ArraySize = 1, Format = td.Format, SampleCount = 1, BindFlags = 8 | 32, MiscFlags = 1 };
                nint o = 0;
                _volBg = Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(device, 5))(device, &nd, null, &o), o, "liquid body picture copy");
                o = 0;
                _volBgSrv = Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 7))(device, _volBg, null, &o), o, "liquid body picture view");
                _volBgW = td.Width; _volBgH = td.Height; _volBgF = td.Format;
            }
            if(td.SampleCount > 1)
                return;
            // the game's depth so far: a copy to read (how far behind the liquid's surface the thing it lies on is)
            {
                nint ztex = 0;
                ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(toDsv, 7))(toDsv, &ztex);
                if(ztex != 0)
                {
                    Texture2DDesc zd;
                    ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(ztex, 10))(ztex, &zd);
                    if(!_volZFailed && (_volZ == 0 || zd.Width != _volZW || zd.Height != _volZH || zd.Format != _volZF))
                    {
                        Release(_volZSrv);
                        Release(_volZ);
                        _volZ = _volZSrv = 0;
                        _volZW = zd.Width; _volZH = zd.Height; _volZF = zd.Format;
                        uint view = zd.Format switch { 44 => 46u, 19 => 21u, 39 => 41u, 53 => 56u, _ => 0u };
                        if(view == 0 || zd.SampleCount > 1)
                            _volZFailed = true;
                        else
                        {
                            var nz = new Texture2DDesc { Width = zd.Width, Height = zd.Height, MipLevels = 1, ArraySize = 1, Format = zd.Format, SampleCount = 1, BindFlags = 8 };
                            nint o = 0;
                            int hr = ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(device, 5))(device, &nz, null, &o);
                            _volZ = hr < 0 ? 0 : o;
                            uint* vd = stackalloc uint[6];
                            vd[0] = view; vd[1] = 4; vd[2] = 0; vd[3] = 1; vd[4] = 0; vd[5] = 0;
                            o = 0;
                            if(_volZ != 0 && ((delegate* unmanaged[Stdcall]<nint, nint, uint*, nint*, int>)V(device, 7))(device, _volZ, vd, &o) >= 0)
                                _volZSrv = o;
                            if(_volZSrv == 0)
                            {
                                _volZFailed = true;
                                LiquidError = $"depth copy couldn't be made (format {zd.Format})";
                            }
                        }
                    }
                    if(_volZ != 0 && _volZSrv != 0)
                        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(c, 47))(c, _volZ, ztex);
                    Release(ztex);
                }
            }
            if(!decal)
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)V(c, 46))(c, _volBg, 0, 0, 0, 0, tex, 0, null);
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 54))(c, _volBgSrv);
            }

            var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
            if(control == null)
                return;
            var vpm = control->ViewProjectionMatrix;
            // (research: how far the game's own camera for this picture puts the liquid from where this one does)
            try
            {
                var cmr = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
                if(cmr != null && cmr->CurrentCamera != null && cmr->CurrentCamera->RenderCamera != null && n > 0)
                {
                    var rcam = cmr->CurrentCamera->RenderCamera;
                    var rvp = Matrix4x4.Multiply(*(Matrix4x4*)&rcam->ViewMatrix, *(Matrix4x4*)&rcam->ProjectionMatrix);
                    var probe = _volSorted[0];
                    var pa = Vector4.Transform(new Vector4(probe.X, probe.Y, probe.Z, 1), vpm);
                    var pb = Vector4.Transform(new Vector4(probe.X, probe.Y, probe.Z, 1), rvp);
                    if(pa.W > 1e-4f && pb.W > 1e-4f)
                    {
                        float dx = (pa.X / pa.W - pb.X / pb.W) * td.Width * 0.5f, dy = (pa.Y / pa.W - pb.Y / pb.W) * td.Height * 0.5f;
                        VolShift = MathF.Max(VolShift, MathF.Sqrt(dx * dx + dy * dy));
                    }
                }
            }
            catch
            {
            }
            if(!Matrix4x4.Invert(vpm, out var ivp))
                return;
            Vector3 Un(float x, float y, float z)
            {
                var v4 = Vector4.Transform(new Vector4(x, y, z, 1), ivp);
                return new Vector3(v4.X, v4.Y, v4.Z) / v4.W;
            }
            var cam4 = control->CameraManager.GetActiveCamera()->CameraBase.SceneCamera.Object.Position;
            var cam = new Vector3(cam4.X, cam4.Y, cam4.Z);
            var mid = Un(0, 0, 0.5f);
            var fwd = Vector3.Normalize(mid - cam);
            var rightV = Vector3.Normalize(Un(1, 0, 0.5f) - Un(-1, 0, 0.5f));
            var upV = Vector3.Normalize(Un(0, 1, 0.5f) - Un(0, -1, 0.5f));
            float Z(Vector3 p)
            {
                var v4 = Vector4.Transform(new Vector4(p, 1), vpm);
                return v4.Z / v4.W;
            }
            bool reversed = Z(cam + fwd * 2f) > Z(cam + fwd * 40f);
            var k0 = new VolConstants
            {
                ViewProj = vpm,
                InvViewProj = ivp,
                Cam = new Vector4(cam, VolGain),
                View = new Vector4(1f / td.Width, 1f / td.Height, VolCell, LqTable),
                Par = new Vector4(VolIso, VolSmooth * VolSmooth, VolDebug, VolAlbedo),
                Tint = new Vector4(Vector3.Lerp(look.Color, look.Color * new Vector3(1f, 0.93f, 0.7f), Math.Clamp(look.Yellow, 0f, 1f)), Math.Clamp(look.Finish, 0, 2)),
                Shine = new Vector4(VolGlint * MathF.Max(look.Shine2, 0f) / 1.4f, 140f * Math.Clamp(look.Gloss2 / 400f, 0.1f, 6f), LiquidSheen * MathF.Max(look.Rim, 0f) / 0.08f, _volZSrv != 0 && VolSoft ? 1 : 0),
                LightDir = new Vector4(Vector3.Normalize(-fwd * 0.6f - rightV * 0.45f + upV * 0.75f), Math.Clamp(VolShade * 2.2f / MathF.Max(look.Softness, 0.3f), 0f, 2.5f)),
                Right = new Vector4(rightV, VolRatioMax),
                Up = new Vector4(upV, VolChroma),
                More2b = new Vector4(VolMilkBright, VolAirGap, VolDecal ? 1 : 0, !decal && VolDecal && VolRaiseFrom > 0f ? 1 : 0),
                Rim = new Vector4(VolMid, VolRim, VolRimIn, VolRimBand),
                Rim2 = new Vector4(VolPool, VolAirMilk, VolMetaWide, VolMetaLevel),
                Rim2b = new Vector4(VolPoolFrom, VolPoolTo, VolOpaqueUp, VolRaiseFrom),
                Raise = new Vector4(VolRaiseA, VolRaiseB, VolRaiseHigh, VolRaiseBump),
                View2 = new Vector4(VolCellMost, 0, 0, 0),
                Extra = new Vector4(VolAirGain, decal ? 1 : 0, VolGameCam && _volGameCamFrame == _lqFrame ? 1 : 0, VolAirDark),
                Mat = new Vector4(VolMatR, VolMatG, VolMatB, VolMatA),
                More2 = new Vector4(VolMilkMax, VolMilkAt, VolMilkRim, VolMilkGlint),
                More = new Vector4(VolFilm, VolSinkNow * VolFlat, Math.Clamp(look.Opacity, 0f, 1f) * (1f - Math.Clamp(look.Transparency, 0f, 1f)), 0.12f * MathF.Max(look.Shine, 0f) / 0.12f),
            };
            if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _volCb, 0, 4, 0, &m) < 0)
                return;
            *(VolConstants*)m.Data = k0;
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _volCb, 0);

            // ---- the game's settings kept, ours, the draw, the game's back
            nint* oRtv = stackalloc nint[8];
            nint oDsv = 0, oBlend = 0, oDepth = 0, oRaster = 0, oVs = 0, oPs = 0, oLayout = 0, oVsCb = 0, oPsCb = 0;
            float* oFactor = stackalloc float[4];
            uint oMask = 0, oRef = 0, oTopo = 0, oVps = 1, oVsN = 0, oPsN = 0;
            Viewport oVp;
            nint* oPsSrv = stackalloc nint[9];
            nint* oVsSrv = stackalloc nint[2];
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint*, void>)V(c, 89))(c, 8, oRtv, &oDsv);
            ((delegate* unmanaged[Stdcall]<nint, nint*, float*, uint*, void>)V(c, 91))(c, &oBlend, oFactor, &oMask);
            ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, void>)V(c, 92))(c, &oDepth, &oRef);
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(c, 94))(c, &oRaster);
            ((delegate* unmanaged[Stdcall]<nint, uint*, Viewport*, void>)V(c, 95))(c, &oVps, &oVp);
            ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)V(c, 76))(c, &oVs, null, &oVsN);
            ((delegate* unmanaged[Stdcall]<nint, nint*, nint*, uint*, void>)V(c, 74))(c, &oPs, null, &oPsN);
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)V(c, 78))(c, &oLayout);
            ((delegate* unmanaged[Stdcall]<nint, uint*, void>)V(c, 83))(c, &oTopo);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 72))(c, 5, 1, &oVsCb);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 77))(c, 5, 1, &oPsCb);
            nint oVsCb6 = 0, oPsCb6 = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 72))(c, 6, 1, &oVsCb6);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 77))(c, 6, 1, &oPsCb6);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 73))(c, 20, 9, oPsSrv);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 84))(c, 20, 2, oVsSrv);
            try
            {
                if(decal)
                {
                    nint* five = stackalloc nint[5] { _gRtv[0], _gRtv[1], _gRtv[2], _gRtv[3], _gRtv[4] };
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 5, five, toDsv);
                }
                else
                {
                    nint rtv = _volRtv;
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rtv, _volDsv);
                }
                var vp = new Viewport { X = 0, Y = 0, Width = td.Width, Height = td.Height, MinDepth = 0, MaxDepth = 1 };
                ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)V(c, 44))(c, 1, &vp);
                float* none = stackalloc float[4];
                ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, decal ? _volDecalBlend : 0, none, 0xFFFFFFFF);
                if(decal)
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, reversed ? _volDsDecalGreater : _volDsDecalLess, 0x80);
                else
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, reversed ? _volDepthGreater : _volDepthLess, oRef);
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 43))(c, _volRaster);
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 17))(c, 0);
                ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(c, 24))(c, 4);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 11))(c, _volVs, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, decal ? _volPsDecalFilm : _volPs, null, 0);
                nint cb = _volCb;
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 7))(c, 5, 1, &cb);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 5, 1, &cb);
                nint gcb = _volGameCam;
                if(gcb != 0)
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 7))(c, 6, 1, &gcb);
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 6, 1, &gcb);
                }
                nint* mine = stackalloc nint[9] { _volDropsSrv, _lqCellsSrv, decal ? 0 : _volBgSrv, VolDecal && _volFaceSrv != 0 ? _volFaceSrv : (decal ? 0 : _volGSrv[0]), decal ? _volMatSrv : _volGSrv[1], decal ? 0 : _volGSrv[2], decal ? 0 : _volGSrv[3], decal ? 0 : _volGSrv[4], _volZSrv };
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 20, 9, mine);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 25))(c, 20, 2, mine);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, (uint)n * 6, 0);
                if(decal)
                {
                    // (then the mark taken off again)
                    ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, _volPsNull, null, 0);
                    ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _volNoColour, none, 0xFFFFFFFF);
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _volDsClear, 0);
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, (uint)n * 6, 0);
                }
                _volDrawnNow++;
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 8, oRtv, oDsv);
                ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, oBlend, oFactor, oMask);
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, oDepth, oRef);
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 43))(c, oRaster);
                if(oVps > 0)
                    ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)V(c, 44))(c, 1, &oVp);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 11))(c, oVs, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, oPs, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 17))(c, oLayout);
                ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(c, 24))(c, oTopo);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 7))(c, 5, 1, &oVsCb);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 5, 1, &oPsCb);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 7))(c, 6, 1, &oVsCb6);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 6, 1, &oPsCb6);
                Release(oVsCb6); Release(oPsCb6);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 20, 9, oPsSrv);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 25))(c, 20, 2, oVsSrv);
                for(int i = 0; i < 8; i++)
                    Release(oRtv[i]);
                for(int i = 0; i < 9; i++)
                    Release(oPsSrv[i]);
                Release(oVsSrv[0]); Release(oVsSrv[1]);
                Release(oDsv); Release(oBlend); Release(oDepth); Release(oRaster); Release(oVs); Release(oPs); Release(oLayout); Release(oVsCb); Release(oPsCb);
            }
        }
        finally
        {
            Release(tex);
        }
    }
}
