using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace Limber.Gpu;

/// <summary>
/// Scene > Screen shaders: the whole picture's look, as GPosers' ReShade presets do it. Each frame, once the game has
/// drawn (and after Limber's own effects on characters), the picture is copied and drawn over in a few passes: ambient
/// occlusion from the game's depth, depth of field, bloom, then the grade (exposure, white balance, split toning,
/// contrast and a film curve, saturation and vibrance, black and white or sepia, fade), lens fringes, sharpening,
/// vignette, grain and a letterbox. It works on the finished picture, so the game's own UI takes it too: by default
/// it's only on in GPose (where the UI is usually hidden).
/// </summary>
public static unsafe partial class EffectRenderer
{
    /// <summary>The settings in force (the plugin sets it).</summary>
    public static Func<ScreenFxSettings?>? ScreenSettings;
    /// <summary>Where the chosen character is, for depth of field focused on them (the plugin sets it).</summary>
    public static Func<Vector3?>? ScreenFocus;
    public static string ScreenError { get; private set; } = "";
    /// <summary>The passes drawn last frame (for the page and the console).</summary>
    public static string ScreenNote { get; private set; } = "";

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenConstants
    {
        public Matrix4x4 VP, IVP;
        public Vector4 Cam, Screen, Depth, G1, G2, Sh, Hi, Mono, Bl, Df, Df2, Fp, Vg, VgC, Ln, Bx, BxC, Pass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SamplerDesc
    {
        public uint Filter, U, V, W;
        public float MipLodBias;
        public uint MaxAnisotropy, Comparison;
        public float B0, B1, B2, B3, MinLod, MaxLod;
    }

    private sealed class ScreenTarget
    {
        public nint Tex, Rtv, Srv;
        public uint W, H, Format;
    }

    private static nint _sVs, _sAo, _sAoBlur, _sPrep, _sBloomDown, _sBlurH, _sBlurV, _sFinal, _sCb, _sSampler;
    private static bool _sFailed;
    private static ScreenTarget? _sSrc, _sWork, _sAo1, _sAo2, _sB1, _sB2;

    /// <summary>After an error: the shaders made again on the next frame.</summary>
    public static void ScreenRetry()
    {
        foreach(var o in new[] { _sVs, _sAo, _sAoBlur, _sPrep, _sBloomDown, _sBlurH, _sBlurV, _sFinal, _sCb, _sSampler })
            Release(o);
        _sVs = _sAo = _sAoBlur = _sPrep = _sBloomDown = _sBlurH = _sBlurV = _sFinal = _sCb = _sSampler = 0;
        _sFailed = false;
        ScreenError = "";
    }

    private static void SetupScreen()
    {
        var device = Device();
        if(device == 0)
            throw new InvalidOperationException("no device");
        _sVs = Compile("VsFull", "vs_5_0", ScreenHlsl);
        _sAo = Compile("PsAo", "ps_5_0", ScreenHlsl);
        _sAoBlur = Compile("PsAoBlur", "ps_5_0", ScreenHlsl);
        _sPrep = Compile("PsPrep", "ps_5_0", ScreenHlsl);
        _sBloomDown = Compile("PsBloomDown", "ps_5_0", ScreenHlsl);
        _sBlurH = Compile("PsBlurH", "ps_5_0", ScreenHlsl);
        _sBlurV = Compile("PsBlurV", "ps_5_0", ScreenHlsl);
        _sFinal = Compile("PsFinal", "ps_5_0", ScreenHlsl);
        var cbDesc = new BufferDesc { ByteWidth = (uint)((sizeof(ScreenConstants) + 15) / 16 * 16), Usage = UsageDynamic, BindFlags = BindConstant, CpuAccessFlags = CpuWrite };
        nint o = 0;
        _sCb = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cbDesc, null, &o), o, "screen constants");
        // linear filtering, clamped at the edges
        var sd = new SamplerDesc { Filter = 0x15, U = 3, V = 3, W = 3, MaxAnisotropy = 1, Comparison = 1, MaxLod = float.MaxValue };
        nint so = 0;
        _sSampler = Check(((delegate* unmanaged[Stdcall]<nint, SamplerDesc*, nint*, int>)V(device, 23))(device, &sd, &so), so, "screen sampler");
    }

    private static void EnsureTarget(ref ScreenTarget? t, uint w, uint h, uint format, bool renderTarget)
    {
        if(t != null && t.W == w && t.H == h && t.Format == format)
            return;
        if(t != null)
        {
            Release(t.Srv);
            Release(t.Rtv);
            Release(t.Tex);
        }
        t = null;
        var device = Device();
        var desc = new Texture2DDesc
        {
            Width = w, Height = h, MipLevels = 1, ArraySize = 1, Format = format, SampleCount = 1, Usage = UsageDefault,
            BindFlags = BindSrv | (renderTarget ? BindRt : 0),
        };
        nint tex = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void*, nint*, int>)V(device, 5))(device, &desc, null, &tex), tex, "a screen texture");
        nint srv = 0;
        if(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 7))(device, tex, null, &srv) < 0 || srv == 0)
        {
            Release(tex);
            throw new InvalidOperationException("a screen texture's view couldn't be made");
        }
        nint rtv = 0;
        if(renderTarget && (((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 9))(device, tex, null, &rtv) < 0 || rtv == 0))
        {
            Release(srv);
            Release(tex);
            throw new InvalidOperationException("a screen texture's target couldn't be made");
        }
        t = new ScreenTarget { Tex = tex, Rtv = rtv, Srv = srv, W = w, H = h, Format = format };
    }

    /// <summary>Once a frame (render thread), after the effects on characters.</summary>
    public static void DrawScreen()
    {
        var s = ScreenSettings?.Invoke();
        if(s == null || !s.On || _sFailed)
        {
            ScreenNote = "";
            return;
        }
        if(s.OnlyInGPose && !Plugin.ClientState.IsGPosing)
        {
            ScreenNote = "waiting for GPose";
            return;
        }
        var c = Context();
        var device = Device();
        var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        if(c == 0 || device == 0 || kernel == null || kernel->SwapChain == null || kernel->SwapChain->DXGISwapChain == null)
            return;
        nint backTex = 0, backRtv = 0, oldSampler = 0;
        bool saved = false;
        try
        {
            if(_vsFull == 0)
                Setup(); // (the shared states: blending, depth, rasterizer)
            if(_sVs == 0)
                SetupScreen();
            var rtm = RenderTargetManager.Instance();
            if(rtm == null || rtm->DepthStencil == null || rtm->DepthStencil->D3D11ShaderResourceView == null || rtm->DepthStencil->D3D11Texture2D == null)
                return;
            var ds = rtm->DepthStencil;
            var depthSrv = (nint)ds->D3D11ShaderResourceView;
            var swap = (nint)kernel->SwapChain->DXGISwapChain;
            var iid = Texture2DId;
            nint t = 0;
            if(((delegate* unmanaged[Stdcall]<nint, uint, Guid*, nint*, int>)V(swap, 9))(swap, 0, &iid, &t) < 0 || t == 0)
                return;
            backTex = t;
            Texture2DDesc bd;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V(backTex, 10))(backTex, &bd);
            if(bd.Width == 0 || bd.Height == 0 || bd.SampleCount != 1)
                return;
            nint r = 0;
            if(((delegate* unmanaged[Stdcall]<nint, nint, void*, nint*, int>)V(device, 9))(device, backTex, null, &r) < 0 || r == 0)
                return;
            backRtv = r;
            uint w = bd.Width, h = bd.Height, hw = Math.Max(1, w / 2), hh = Math.Max(1, h / 2), qw = Math.Max(1, w / 4), qh = Math.Max(1, h / 4);
            bool ao = s.Ao > 0.001f, bloom = s.Bloom > 0.001f;
            EnsureTarget(ref _sSrc, w, h, bd.Format, false);
            EnsureTarget(ref _sWork, w, h, 10 /* R16G16B16A16_FLOAT */, true);
            if(ao)
            {
                EnsureTarget(ref _sAo1, hw, hh, 61 /* R8_UNORM */, true);
                EnsureTarget(ref _sAo2, hw, hh, 61, true);
            }
            if(bloom)
            {
                EnsureTarget(ref _sB1, qw, qh, 10, true);
                EnsureTarget(ref _sB2, qw, qh, 10, true);
            }
            if(MakeScreenConstants(s, w, h, ds) is not { } k)
                return;

            Save(c);
            saved = true;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 75))(c, 0, 1, &oldSampler);
            // the picture copied (nothing drawing into it meanwhile)
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 0, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(c, 47))(c, _sSrc!.Tex, backTex);
            // the state every pass shares
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 17))(c, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(c, 24))(c, 4);
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 43))(c, _rasterNone);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthOff, 0);
            float* zero = stackalloc float[4];
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendWrite, zero, 0xFFFFFFFF);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 11))(c, _sVs, null, 0);
            nint sampler = _sSampler;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 10))(c, 0, 1, &sampler);
            nint cb = _sCb;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 0, 1, &cb);

            var passes = new System.Collections.Generic.List<string>();
            void Pass(nint target, uint pw, uint ph, nint ps, nint t0, nint t1, nint t2, nint t3, nint t4)
            {
                nint* none = stackalloc nint[5];
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 5, none);
                k.Pass = new Vector4(pw, ph, 1f / pw, 1f / ph);
                Mapped m;
                if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _sCb, 0, 4, 0, &m) < 0)
                    return;
                *(ScreenConstants*)m.Data = k;
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _sCb, 0);
                nint rtv = target;
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 1, &rtv, 0);
                var vp = new Viewport { Width = pw, Height = ph, MinDepth = 0, MaxDepth = 1 };
                ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)V(c, 44))(c, 1, &vp);
                nint* inputs = stackalloc nint[5] { t0, t1, t2, t3, t4 };
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 5, inputs);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, ps, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);
            }

            // t0 the picture, t1 the depth, t2 the occlusion, t3 the bloom, t4 the picture after focus
            nint aoSrv = 0;
            if(ao)
            {
                Pass(_sAo1!.Rtv, hw, hh, _sAo, _sSrc.Srv, depthSrv, 0, 0, 0);
                Pass(_sAo2!.Rtv, hw, hh, _sAoBlur, _sSrc.Srv, depthSrv, _sAo1.Srv, 0, 0);
                aoSrv = _sAo2.Srv;
                passes.Add("occlusion");
            }
            Pass(_sWork!.Rtv, w, h, _sPrep, _sSrc.Srv, depthSrv, aoSrv, 0, 0);
            if(s.Dof)
                passes.Add("depth of field");
            nint bloomSrv = 0;
            if(bloom)
            {
                Pass(_sB1!.Rtv, qw, qh, _sBloomDown, 0, 0, 0, 0, _sWork.Srv);
                Pass(_sB2!.Rtv, qw, qh, _sBlurH, 0, 0, 0, _sB1.Srv, 0);
                Pass(_sB1.Rtv, qw, qh, _sBlurV, 0, 0, 0, _sB2.Srv, 0);
                bloomSrv = _sB1.Srv;
                passes.Add("bloom");
            }
            Pass(backRtv, w, h, _sFinal, 0, depthSrv, 0, bloomSrv, _sWork.Srv);
            passes.Add("grade");
            nint* clear = stackalloc nint[5];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 5, clear);

            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 10))(c, 0, 1, &oldSampler);
            Restore(c);
            saved = false;
            ScreenNote = string.Join(", ", passes) + $" at {w} x {h}";
            ScreenError = "";
        }
        catch(Exception e)
        {
            _sFailed = true;
            ScreenError = e.Message;
            Plugin.Log.Warning(e, "Limber: the screen shaders can't be drawn");
        }
        finally
        {
            if(saved)
            {
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 10))(c, 0, 1, &oldSampler);
                Restore(c);
            }
            Release(oldSampler);
            Release(backRtv);
            Release(backTex);
        }
    }

    private static ScreenConstants? MakeScreenConstants(ScreenFxSettings s, uint w, uint h, FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Texture* ds)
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
        if(!Limber.Core.MathUtil.IsFinite(cam))
            return null;
        _reversed = DepthRunsBackwards();
        Texture2DDesc dd;
        ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V((nint)ds->D3D11Texture2D, 10))((nint)ds->D3D11Texture2D, &dd);
        float dw = ds->ActualWidth > 0 ? ds->ActualWidth : dd.Width, dh = ds->ActualHeight > 0 ? ds->ActualHeight : dd.Height;
        Vector4 C3(float[]? c, float a, Vector3 fallback) => c is { Length: >= 3 } ? new Vector4(c[0], c[1], c[2], a) : new Vector4(fallback, a);
        var focus = s.Dof && s.FocusMode == 2 ? ScreenFocus?.Invoke() : null;
        return new ScreenConstants
        {
            VP = vp, IVP = ivp,
            Cam = new Vector4(cam, (float)(Environment.TickCount64 % 3_600_000) / 1000f),
            Screen = new Vector4(w, h, 1f / w, 1f / h),
            Depth = new Vector4(dw, dh, _reversed ? 1f : 0f, 0f),
            G1 = new Vector4(Math.Clamp(s.Exposure, -4f, 4f), Math.Clamp(s.Contrast, 0f, 3f), Math.Clamp(s.Saturation, 0f, 3f), Math.Clamp(s.Vibrance, -1f, 1f)),
            G2 = new Vector4(Math.Clamp(s.Temperature, -1f, 1f), Math.Clamp(s.Tint, -1f, 1f), Math.Clamp(s.Fade, 0f, 0.5f), Math.Clamp(s.FilmCurve, 0f, 1f)),
            Sh = C3(s.Shadows, Math.Clamp(s.SplitStrength, 0f, 1f), new Vector3(0.5f)),
            Hi = C3(s.Highlights, 0f, new Vector3(0.5f)),
            Mono = new Vector4(Math.Clamp(s.Mono, 0f, 1f), Math.Clamp(s.Sepia, 0f, 1f), Math.Clamp(s.Ao, 0f, 2f), Math.Clamp(s.AoRadius, 0.05f, 2f)),
            Bl = new Vector4(Math.Clamp(s.Bloom, 0f, 3f), Math.Clamp(s.BloomThreshold, 0f, 0.98f), Math.Clamp(s.BloomRadius, 0.25f, 4f), 0f),
            Df = new Vector4(s.Dof ? 1f : 0f, s.FocusMode == 2 && focus == null ? 1f : s.FocusMode, Math.Clamp(s.Blur, 0f, 32f), Math.Clamp(s.FocusRange, 0f, 2f)),
            Df2 = new Vector4(Math.Clamp(s.FocusDistance, 0.1f, 500f), s.NearBlur ? 1f : 0f, Math.Clamp(s.TiltCentre, 0f, 1f), Math.Clamp(s.TiltWidth, 0f, 0.5f)),
            Fp = focus is { } f ? new Vector4(f, 1f) : Vector4.Zero,
            Vg = new Vector4(Math.Clamp(s.Vignette, 0f, 1f), Math.Clamp(s.VignetteSize, 0f, 1.5f), Math.Clamp(s.VignetteSoftness, 0.01f, 1.5f), 0f),
            VgC = C3(s.VignetteColour, 0f, Vector3.Zero),
            Ln = new Vector4(Math.Clamp(s.Grain, 0f, 0.5f), Math.Clamp(s.GrainSize, 1f, 6f), Math.Clamp(s.Aberration, 0f, 3f), Math.Clamp(s.Sharpen, 0f, 2f)),
            Bx = new Vector4(s.Letterbox > 0.1f ? Math.Clamp(s.Letterbox, 0.3f, 4f) : 0f, 0f, 0f, 0f),
            BxC = C3(s.LetterboxColour, 0f, Vector3.Zero),
        };
    }

    private const string ScreenHlsl = @"
cbuffer S : register(b0)
{
    row_major float4x4 VP; row_major float4x4 IVP;
    float4 Cam; float4 Screen; float4 Depth;
    float4 G1; float4 G2; float4 Sh; float4 Hi; float4 Mono; float4 Bl; float4 Df; float4 Df2; float4 Fp;
    float4 Vg; float4 VgC; float4 Ln; float4 Bx; float4 BxC; float4 PassSize;
};
Texture2D<float4> Src : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float> AoTex : register(t2);
Texture2D<float4> BloomTex : register(t3);
Texture2D<float4> Work : register(t4);
SamplerState Lin : register(s0);

float4 VsFull(uint vid : SV_VertexID) : SV_Position
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

float Hash(float2 p) { return frac(sin(dot(p, float2(12.9898, 78.233))) * 43758.5453); }
float Lum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float RawDepth(float2 uv)
{
    int2 p = int2(clamp(uv * Depth.xy, float2(0, 0), Depth.xy - 1));
    return SceneDepth.Load(int3(p, 0));
}
bool IsSky(float d) { return Depth.z > 0.5 ? d <= 0.0000001 : d >= 0.9999999; }
float3 WorldAt(float2 uv, float d)
{
    float4 w = mul(float4(uv.x * 2 - 1, 1 - uv.y * 2, d, 1), IVP);
    return w.xyz / w.w;
}
float DistAt(float2 uv)
{
    float d = RawDepth(uv);
    if (IsSky(d)) return 10000;
    return length(WorldAt(uv, d) - Cam.xyz);
}

// ---- Ambient occlusion (half size): how much of the open half-space round each point the nearby surface fills
float PsAo(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float d = RawDepth(uv);
    if (IsSky(d)) return 1;
    float3 P = WorldAt(uv, d);
    float2 px = Screen.zw;
    float3 Pr = WorldAt(uv + float2(px.x, 0), RawDepth(uv + float2(px.x, 0)));
    float3 Pl = WorldAt(uv - float2(px.x, 0), RawDepth(uv - float2(px.x, 0)));
    float3 Pd = WorldAt(uv + float2(0, px.y), RawDepth(uv + float2(0, px.y)));
    float3 Pu = WorldAt(uv - float2(0, px.y), RawDepth(uv - float2(0, px.y)));
    float3 dx = length(Pr - P) < length(P - Pl) ? Pr - P : P - Pl;
    float3 dy = length(Pd - P) < length(P - Pu) ? Pd - P : P - Pu;
    float3 N = normalize(cross(dx, dy));
    float3 V = normalize(Cam.xyz - P);
    if (dot(N, V) < 0) N = -N;
    float pixWorld = max(min(length(dx), length(dy)), 0.00001);
    float R = Mono.w;
    float rPix = clamp(R / pixWorld, 2, 160);
    float occ = 0;
    float rot = Hash(pos.xy) * 6.2831853;
    [unroll] for (int i = 0; i < 12; i++)
    {
        float a = rot + i * 2.3999632;
        float t = (i + 0.5) / 12;
        float2 q = uv + float2(cos(a), sin(a)) * rPix * sqrt(t) * px;
        float dq = RawDepth(q);
        if (IsSky(dq)) continue;
        float3 v = WorldAt(q, dq) - P;
        float l = length(v);
        occ += saturate(dot(v, N) / max(l, 0.0001) - 0.1) * saturate(1 - l / (R * 1.5));
    }
    return saturate(1 - Mono.z * occ / 12 * 1.6);
}

// (blurred, keeping to surfaces at the same distance)
float PsAoBlur(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float d0 = DistAt(uv);
    float sum = 0, w = 0;
    [unroll] for (int y = -2; y <= 2; y++)
        [unroll] for (int x = -2; x <= 2; x++)
        {
            float2 q = uv + float2(x, y) * PassSize.zw;
            float k = exp(-abs(DistAt(q) - d0) / max(d0 * 0.03, 0.02));
            sum += AoTex.SampleLevel(Lin, q, 0) * k;
            w += k;
        }
    return sum / max(w, 0.0001);
}

// ---- Depth of field
float FocusDist()
{
    if (Df.y < 0.5) return Df2.x;
    if (Df.y > 1.5 && Df.y < 2.5 && Fp.w > 0.5)
    {
        float direct = length(Fp.xyz - Cam.xyz);
        float4 c = mul(float4(Fp.xyz, 1), VP);
        if (c.w > 0.01)
        {
            float2 uv = float2(c.x / c.w * 0.5 + 0.5, 0.5 - c.y / c.w * 0.5);
            if (uv.x > 0.01 && uv.y > 0.01 && uv.x < 0.99 && uv.y < 0.99)
            {
                float dd = DistAt(uv);
                if (dd > direct * 0.6 && dd < direct * 1.4) return dd;
            }
        }
        return direct;
    }
    float f = DistAt(float2(0.5, 0.5));
    f = min(f, DistAt(float2(0.47, 0.5)));
    f = min(f, DistAt(float2(0.53, 0.5)));
    f = min(f, DistAt(float2(0.5, 0.46)));
    f = min(f, DistAt(float2(0.5, 0.54)));
    return min(f, 500);
}
// how blurred a point is (0 sharp .. 1 the most), and its distance
float CocAt(float2 uv, float focus, out float dist)
{
    dist = DistAt(uv);
    if (Df.y > 2.5)
        return saturate((abs(uv.y - Df2.z) - Df2.w) / 0.35);
    float rel = (dist - focus) / max(focus, 0.05);
    if (rel < 0 && Df2.y < 0.5) return 0;
    float a = max(abs(rel) - Df.w, 0);
    return saturate(a / (rel < 0 ? 0.4 : 1.5));
}

float3 Picture(float2 uv)
{
    float3 c = Src.SampleLevel(Lin, uv, 0).rgb;
    if (Mono.z > 0) c *= AoTex.SampleLevel(Lin, uv, 0);
    return c;
}

float4 PsPrep(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * Screen.zw;
    float3 c = Picture(uv);
    if (Df.x > 0.5)
    {
        float focus = FocusDist();
        float d0;
        float coc0 = CocAt(uv, focus, d0);
        float R = Df.z * Screen.y / 1080;
        float3 sum = c;
        float w = 1;
        [loop] for (int i = 0; i < 40; i++)
        {
            float r = sqrt((i + 0.5) / 40) * R;
            float a = i * 2.3999632;
            float2 q = uv + float2(cos(a), sin(a)) * r * Screen.zw;
            float dq;
            float cq = CocAt(q, focus, dq);
            // a sample counts where its own blur reaches this far; one behind this point only as far as this one's
            float k = saturate(cq * R - r + 1);
            if (dq > d0 && Df.y < 2.5) k = min(k, saturate(coc0 * R - r + 1));
            sum += Picture(q) * k;
            w += k;
        }
        c = sum / w;
    }
    return float4(c, 1);
}

// ---- Bloom (quarter size): the bright parts, spread
float4 PsBloomDown(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float2 h = PassSize.zw * 0.5;
    float3 c = (Work.SampleLevel(Lin, uv + float2(-h.x, -h.y), 0).rgb + Work.SampleLevel(Lin, uv + float2(h.x, -h.y), 0).rgb
              + Work.SampleLevel(Lin, uv + float2(-h.x, h.y), 0).rgb + Work.SampleLevel(Lin, uv + float2(h.x, h.y), 0).rgb) * 0.25;
    float l = max(c.r, max(c.g, c.b));
    float k = saturate((l - Bl.y) / max(1 - Bl.y, 0.05));
    return float4(c * k * k, 1);
}
float4 Blur9(float2 uv, float2 dir)
{
    float W[5] = { 0.227027, 0.1945946, 0.1216216, 0.054054, 0.016216 };
    float3 s = BloomTex.SampleLevel(Lin, uv, 0).rgb * W[0];
    [unroll] for (int i = 1; i < 5; i++)
    {
        s += BloomTex.SampleLevel(Lin, uv + dir * i, 0).rgb * W[i];
        s += BloomTex.SampleLevel(Lin, uv - dir * i, 0).rgb * W[i];
    }
    return float4(s, 1);
}
float4 PsBlurH(float4 pos : SV_Position) : SV_Target0 { return Blur9(pos.xy * PassSize.zw, float2(PassSize.z * Bl.z * 1.5, 0)); }
float4 PsBlurV(float4 pos : SV_Position) : SV_Target0 { return Blur9(pos.xy * PassSize.zw, float2(0, PassSize.w * Bl.z * 1.5)); }

// ---- The grade and the finish, into the picture
float4 PsFinal(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * Screen.zw;
    if (Bx.x > 0.1)
    {
        float aspect = Screen.x * Screen.w;
        if (Bx.x > aspect)
        {
            float bar = (1 - aspect / Bx.x) * 0.5;
            if (uv.y < bar || uv.y > 1 - bar) return float4(BxC.rgb, 1);
        }
        else
        {
            float bar = (1 - Bx.x / aspect) * 0.5;
            if (uv.x < bar || uv.x > 1 - bar) return float4(BxC.rgb, 1);
        }
    }
    float3 c;
    if (Ln.z > 0)
    {
        float2 o = (uv - 0.5) * Ln.z * 0.006;
        c = float3(Work.SampleLevel(Lin, uv + o, 0).r, Work.SampleLevel(Lin, uv, 0).g, Work.SampleLevel(Lin, uv - o, 0).b);
    }
    else
        c = Work.SampleLevel(Lin, uv, 0).rgb;
    if (Ln.w > 0)
    {
        float3 n = Work.SampleLevel(Lin, uv + float2(Screen.z, 0), 0).rgb + Work.SampleLevel(Lin, uv - float2(Screen.z, 0), 0).rgb
                 + Work.SampleLevel(Lin, uv + float2(0, Screen.w), 0).rgb + Work.SampleLevel(Lin, uv - float2(0, Screen.w), 0).rgb;
        c += clamp((Lum(c) - Lum(n * 0.25)) * Ln.w * 1.5, -0.08, 0.08);
    }
    if (Bl.x > 0)
        c += BloomTex.SampleLevel(Lin, uv, 0).rgb * Bl.x;
    c *= exp2(G1.x);
    c *= float3(1 + G2.x * 0.15, 1, 1 - G2.x * 0.15);
    c *= float3(1 + G2.y * 0.06, 1 - G2.y * 0.1, 1 + G2.y * 0.06);
    float l = saturate(Lum(c));
    c += (Sh.rgb - 0.5) * Sh.w * (1 - l) * (1 - l) * 0.6;
    c += (Hi.rgb - 0.5) * Sh.w * l * l * 0.6;
    c = (c - 0.5) * G1.y + 0.5;
    if (G2.w > 0)
    {
        float3 s = saturate(c);
        c = lerp(c, s * s * (3 - 2 * s), G2.w);
    }
    l = Lum(c);
    float sat = max(c.r, max(c.g, c.b)) - min(c.r, min(c.g, c.b));
    float vib = 1 + G1.w * (1 - saturate(sat * 2));
    c = lerp(float3(l, l, l), c, G1.z * vib);
    l = Lum(c);
    c = lerp(c, float3(l, l, l), Mono.x);
    float3 sepia = float3(dot(c, float3(0.393, 0.769, 0.189)), dot(c, float3(0.349, 0.686, 0.168)), dot(c, float3(0.272, 0.534, 0.131)));
    c = lerp(c, sepia, Mono.y);
    c = G2.z + c * (1 - G2.z);
    if (Vg.x > 0)
    {
        float aspect = Screen.x * Screen.w;
        float2 v = (uv - 0.5) * float2(aspect, 1);
        float r = length(v) / (0.5 * sqrt(1 + aspect * aspect));
        float k = smoothstep(Vg.y - Vg.z * 0.5, Vg.y + Vg.z * 0.5, r);
        c = lerp(c, VgC.rgb, k * Vg.x);
    }
    if (Ln.x > 0)
    {
        float2 g = floor(pos.xy / max(Ln.y, 1));
        float n = Hash(g + frac(Cam.w * 7.13) * 91.7) - 0.5;
        c += n * Ln.x * (1 - 0.5 * saturate(Lum(c)));
    }
    return float4(saturate(c), 1);
}
";
}
