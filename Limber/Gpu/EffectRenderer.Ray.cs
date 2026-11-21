using System;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace Limber.Gpu;

/// <summary>
/// Scene > Ray tracing: rays traced through what's on screen, the way ReShade's RTGI does it (a DirectX 11 game can't
/// hand its scene to the graphics card's ray tracing hardware, and a plugin only sees the drawn picture and its depth).
/// Each frame: bounce light and occlusion traced at half size (rays marched through the depth, the picture where they
/// land taken as the light coming from there), blended with the last frames where they still match (reprojected by
/// last frame's camera), smoothed along surfaces; reflections traced the same way; then put into the picture with
/// contact shadows traced toward a light. It runs before the screen shaders, so their grading goes over it.
/// </summary>
public static unsafe partial class EffectRenderer
{
    public static Func<RayFxSettings?>? RaySettings;
    /// <summary>The chosen character: where they stand, their mouth, and which way they face (for fog and breath).</summary>
    public static Func<(Vector3 Feet, Vector3 Mouth, Vector3 Forward)?>? RayActor;
    private static long _flashStart = -100000, _nextFlash;
    private static float _boltX = 0.5f, _boltSeed;
    private static readonly Random Rng = new();
    public static string RayError { get; private set; } = "";
    public static string RayNote { get; private set; } = "";

    [StructLayout(LayoutKind.Sequential)]
    private struct RayConstants
    {
        public Matrix4x4 VP, IVP, PrevVP;
        public Vector4 Cam, PrevCam, Screen, Depth, Gi, Ao, Rf, Sd, Light, Rn, Rn2, Rn3, Rn4, Wd, Wd2, Ht, Sn, Br, Bf, Gr, GrC, Fg, FgC, Th, Gl, Uw, UwC, Pass;
    }

    private static nint _rVs, _rGi, _rTemporal, _rDenoise, _rRefl, _rComposite, _rShadow, _rCb;
    private static bool _rFailed;
    private static ScreenTarget? _rSrc, _rTrace, _rDen1, _rDen2, _rReflT, _rSh1, _rSh2;
    private static readonly ScreenTarget?[] _rHist = new ScreenTarget?[2], _rHistD = new ScreenTarget?[2];
    private static int _rFrame, _rPing;
    private static Matrix4x4 _rPrevVP;
    private static Vector3 _rPrevCam;
    private static long _rLastTick;
    private static uint _rLastW, _rLastH;

    public static void RayRetry()
    {
        foreach(var o in new[] { _rVs, _rGi, _rTemporal, _rDenoise, _rRefl, _rComposite, _rShadow, _rCb })
            Release(o);
        _rVs = _rGi = _rTemporal = _rDenoise = _rRefl = _rComposite = _rShadow = _rCb = 0;
        _rFailed = false;
        RayError = "";
    }

    private static void SetupRay()
    {
        var device = Device();
        if(device == 0)
            throw new InvalidOperationException("no device");
        _rVs = Compile("VsFull", "vs_5_0", RayHlsl);
        _rGi = Compile("PsGi", "ps_5_0", RayHlsl);
        _rTemporal = Compile("PsTemporal", "ps_5_0", RayHlsl);
        _rDenoise = Compile("PsDenoise", "ps_5_0", RayHlsl);
        _rRefl = Compile("PsRefl", "ps_5_0", RayHlsl);
        _rComposite = Compile("PsComposite", "ps_5_0", RayHlsl);
        _rShadow = Compile("PsShadow", "ps_5_0", RayHlsl);
        var cbDesc = new BufferDesc { ByteWidth = (uint)((sizeof(RayConstants) + 15) / 16 * 16), Usage = UsageDynamic, BindFlags = BindConstant, CpuAccessFlags = CpuWrite };
        nint o = 0;
        _rCb = Check(((delegate* unmanaged[Stdcall]<nint, BufferDesc*, void*, nint*, int>)V(device, 3))(device, &cbDesc, null, &o), o, "ray constants");
    }

    /// <summary>Once a frame (render thread), after the effects on characters and before the screen shaders.</summary>
    public static void DrawRay()
    {
        var s = RaySettings?.Invoke();
        if(s == null || !s.AnyDrawn || _rFailed)
        {
            RayNote = "";
            return;
        }
        if(s.OnlyInGPose && !Plugin.ClientState.IsGPosing)
        {
            RayNote = "waiting for GPose";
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
                Setup();
            if(_sSampler == 0)
                SetupScreen();
            if(_rVs == 0)
                SetupRay();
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
            uint w = bd.Width, h = bd.Height;
            uint tw = s.HalfSize ? Math.Max(1, w / 2) : w, th = s.HalfSize ? Math.Max(1, h / 2) : h;
            EnsureTarget(ref _rSrc, w, h, bd.Format, false);
            EnsureTarget(ref _rTrace, tw, th, 10, true);
            EnsureTarget(ref _rDen1, tw, th, 10, true);
            EnsureTarget(ref _rDen2, tw, th, 10, true);
            for(int i = 0; i < 2; i++)
            {
                EnsureTarget(ref _rHist[i], tw, th, 10, true);
                EnsureTarget(ref _rHistD[i], tw, th, 41 /* R32_FLOAT */, true);
            }
            bool traced = s.On;
            bool refl = traced && s.Reflections > 0.001f;
            if(refl)
                EnsureTarget(ref _rReflT, tw, th, 10, true);
            bool shadows = traced && s.Shadows > 0.001f;
            if(shadows)
            {
                EnsureTarget(ref _rSh1, tw, th, 10, true);
                EnsureTarget(ref _rSh2, tw, th, 10, true);
            }

            var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
            if(control == null)
                return;
            var vp = control->ViewProjectionMatrix;
            if(!Matrix4x4.Invert(vp, out var ivp))
                return;
            var ch = Vector4.Transform(new Vector4(0, 0, 1, 0), ivp);
            if(MathF.Abs(ch.W) < 1e-12f)
                return;
            var cam = new Vector3(ch.X, ch.Y, ch.Z) / ch.W;
            _reversed = DepthRunsBackwards();
            Texture2DDesc dd;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)V((nint)ds->D3D11Texture2D, 10))((nint)ds->D3D11Texture2D, &dd);
            float dw = ds->ActualWidth > 0 ? ds->ActualWidth : dd.Width, dh = ds->ActualHeight > 0 ? ds->ActualHeight : dd.Height;
            // (history only when last frame was drawn just before, at the same size: else it starts again)
            long now = Environment.TickCount64;
            bool fresh = !s.Settle || now - _rLastTick > 250 || _rLastW != tw || _rLastH != th || _rFrame == 0;
            _rLastTick = now;
            _rLastW = tw;
            _rLastH = th;
            _rFrame++;
            // the light the contact shadows are cast from (toward it)
            Vector3 toLight;
            float yaw = s.LightYaw * MathF.PI / 180f, pitch = Math.Clamp(s.LightPitch, 5f, 89f) * MathF.PI / 180f;
            if(s.LightFromCamera)
            {
                var fwd = CameraForward(ivp, cam);
                var flat = Vector3.Normalize(new Vector3(fwd.X, 0f, fwd.Z));
                var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, flat));
                // (from the camera's side: yaw round from straight behind the camera toward its left)
                var back = -flat;
                var dir = back * MathF.Cos(yaw) - right * MathF.Sin(yaw);
                toLight = Vector3.Normalize(dir * MathF.Cos(pitch) + Vector3.UnitY * MathF.Sin(pitch));
            }
            else
                toLight = Vector3.Normalize(new Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch), MathF.Cos(yaw) * MathF.Cos(pitch)));
            var k = new RayConstants
            {
                VP = vp, IVP = ivp, PrevVP = fresh ? vp : _rPrevVP,
                Cam = new Vector4(cam, (float)(now % 3_600_000) / 1000f),
                PrevCam = new Vector4(fresh ? cam : _rPrevCam, _rFrame % 1024),
                Screen = new Vector4(w, h, 1f / w, 1f / h),
                Depth = new Vector4(dw, dh, _reversed ? 1f : 0f, 0f),
                Gi = new Vector4(Math.Clamp(s.Gi, 0f, 4f), Math.Clamp(s.GiRadius, 0.1f, 6f), Math.Clamp(s.GiRays, 1, 6), Math.Clamp(s.GiSaturation, 0f, 2f)),
                Ao = new Vector4(Math.Clamp(s.Ao, 0f, 2f), s.Settle ? 1f : 0f, fresh ? 1f : 0f, 0f),
                Rf = new Vector4(Math.Clamp(s.Reflections, 0f, 2f), s.ReflectFloorsOnly ? 1f : 0f, Math.Clamp(s.Roughness, 0f, 1f), 0f),
                Sd = new Vector4(Math.Clamp(s.Shadows, 0f, 1f), Math.Clamp(s.ShadowLength, 0.02f, 2f), 0f, 0f),
                Light = new Vector4(toLight, 0f),
            };
            if(!traced)
            {
                k.Rf.X = 0f;
                k.Sd.X = 0f;
            }
            // rain, wind and heat
            float wa = s.WindAngle * MathF.PI / 180f;
            float wind = Math.Clamp(s.Wind, 0f, 20f);
            // (one picture pixel's width at a metre away, so drops stay a pixel or two wide at any distance)
            var mid = Vector4.Transform(new Vector4(0, 0, 0.5f, 1), ivp);
            var edge = Vector4.Transform(new Vector4(2f / w, 0, 0.5f, 1), ivp);
            float pixAngle = 0.001f;
            if(MathF.Abs(mid.W) > 1e-12f && MathF.Abs(edge.W) > 1e-12f)
            {
                var a = new Vector3(mid.X, mid.Y, mid.Z) / mid.W;
                var b = new Vector3(edge.X, edge.Y, edge.Z) / edge.W;
                float away = Vector3.Distance(a, cam);
                if(away > 1e-6f)
                    pixAngle = Vector3.Distance(a, b) / away;
            }
            k.Wd = new Vector4(s.WindOn ? 1f : 0f, Math.Clamp(s.WindAmount, 0f, 1f), Math.Clamp(s.WindKind, 0, 3), Math.Clamp(s.Gusts, 0f, 1f));
            k.Wd2 = new Vector4(Math.Clamp(s.DustHaze, 0f, 1f), Math.Clamp(s.WindSize, 0.25f, 4f), MathF.Sin(wa) * wind, MathF.Cos(wa) * wind);
            k.Ht = new Vector4(s.Heat ? Math.Clamp(s.HeatShimmer, 0f, 2f) : 0f, s.Heat ? Math.Clamp(s.HeatMirage, 0f, 1f) : 0f, s.Heat ? Math.Clamp(s.HeatHaze, 0f, 1f) : 0f, s.Heat ? Math.Clamp(s.HeatTint, 0f, 1f) : 0f);
            // snow, breath, light shafts, fog, lightning, glowing things, underwater
            var actor = RayActor?.Invoke();
            float groundY = actor?.Feet.Y ?? cam.Y - 1.6f;
            k.Sn = new Vector4(s.Snow ? 1f : 0f, Math.Clamp(s.SnowAmount, 0f, 1f), s.Snow ? Math.Clamp(s.SnowSettle, 0f, 1f) : 0f, Math.Clamp(s.SnowSize, 0.3f, 3f));
            bool breath = actor != null && s.Breath && (s.Snow || s.BreathAlways);
            k.Br = actor is { } ac ? new Vector4(ac.Mouth, breath ? Math.Clamp(s.BreathAmount, 0f, 2f) : 0f) : Vector4.Zero;
            k.Bf = actor is { } af ? new Vector4(af.Forward, breath ? 1f : 0f) : Vector4.Zero;
            Vector4 C(float[]? v, Vector3 f) => v is { Length: >= 3 } ? new Vector4(v[0], v[1], v[2], 0f) : new Vector4(f, 0f);
            k.Gr = new Vector4(Math.Clamp(s.GodRays, 0f, 3f), Math.Clamp(s.GodRayLength, 0.1f, 1f), 0f, 0f);
            k.GrC = C(s.GodRayColour, new Vector3(1f, 0.92f, 0.75f));
            k.Fg = new Vector4(Math.Clamp(s.Fog, 0f, 2f), Math.Clamp(s.FogHeight, 0.1f, 20f), 0f, groundY);
            k.FgC = C(s.FogColour, new Vector3(0.78f, 0.8f, 0.84f));
            // (lightning: when it flashes, chosen here so the whole picture flashes together)
            float flash = 0f;
            if(s.Lightning)
            {
                if(now >= _nextFlash)
                {
                    _flashStart = now;
                    _boltX = 0.15f + (float)Rng.NextDouble() * 0.7f;
                    _boltSeed = (float)Rng.NextDouble() * 100f;
                    double u = Math.Max(1e-3, Rng.NextDouble());
                    _nextFlash = now + (long)(-Math.Log(u) * 60000.0 / Math.Clamp(s.LightningRate, 0.2f, 60f)) + 400;
                }
                float dt = (now - _flashStart) / 1000f;
                if(dt < 1.2f)
                    flash = MathF.Max(MathF.Exp(-dt / 0.05f), MathF.Max(dt > 0.12f ? 0.7f * MathF.Exp(-(dt - 0.12f) / 0.06f) : 0f, dt > 0.3f ? 0.9f * MathF.Exp(-(dt - 0.3f) / 0.12f) : 0f));
            }
            k.Th = new Vector4(flash * Math.Clamp(s.LightningBrightness, 0f, 3f), _boltX, _boltSeed, s.Lightning ? 1f : 0f);
            k.Gl = new Vector4(s.Glow ? 1f : 0f, Math.Clamp(s.GlowKind, 0, 2), Math.Clamp(s.GlowAmount, 0f, 1f), Math.Clamp(s.GlowSize, 0.3f, 3f));
            k.Uw = new Vector4(s.Underwater ? 1f : 0f, Math.Clamp(s.WaterClarity, 2f, 200f), Math.Clamp(s.Caustics, 0f, 2f), Math.Clamp(s.Waves, 0f, 2f));
            k.UwC = C(s.WaterColour, new Vector3(0.1f, 0.45f, 0.55f));
            k.UwC.W = Math.Clamp(s.Bubbles, 0f, 1f);
            if(s.Rain)
            {
                k.Rn = new Vector4(Math.Clamp(s.RainAmount, 0f, 1f), Math.Clamp(s.RainDropLength, 0.05f, 2f), Math.Clamp(s.RainSpeed, 1f, 30f), MathF.Sin(wa) * wind);
                k.Rn2 = new Vector4(MathF.Cos(wa) * wind, Math.Clamp(s.Splashes, 0f, 1f), Math.Clamp(s.Wetness, 0f, 1f), Math.Clamp(s.Puddles, 0f, 1f));
                k.Rn3 = new Vector4(Math.Clamp(s.LensDrops, 0f, 1f), Math.Clamp(s.RainBrightness, 0f, 3f), s.Sheltered ? 1f : 0f, Math.Clamp(s.RainHaze, 0f, 1f));
                k.Rn4 = new Vector4(pixAngle, 1f, traced ? 1f : 0f, 0f);
            }
            else
                k.Rn4 = new Vector4(pixAngle, 0f, traced ? 1f : 0f, 0f);
            _rPrevVP = vp;
            _rPrevCam = cam;

            Save(c);
            saved = true;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 75))(c, 0, 1, &oldSampler);
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, 0, null, 0);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(c, 47))(c, _rSrc!.Tex, backTex);
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 17))(c, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(c, 24))(c, 4);
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(c, 43))(c, _rasterNone);
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 36))(c, _depthOff, 0);
            float* zero = stackalloc float[4];
            ((delegate* unmanaged[Stdcall]<nint, nint, float*, uint, void>)V(c, 35))(c, _blendWrite, zero, 0xFFFFFFFF);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 11))(c, _rVs, null, 0);
            nint sampler = _sSampler;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 10))(c, 0, 1, &sampler);
            nint cb = _rCb;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 16))(c, 0, 1, &cb);

            // t0 the picture, t1 the depth, t2..t5 the pass's own inputs
            void Pass(nint rt0, nint rt1, uint pw, uint ph, nint ps, nint t2, nint t3, nint t4, nint t5, float step = 0f)
            {
                nint* none = stackalloc nint[6];
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, none);
                k.Pass = new Vector4(pw, ph, 1f / pw, 1f / ph);
                k.Depth.W = step;
                Mapped m;
                if(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(c, 14))(c, _rCb, 0, 4, 0, &m) < 0)
                    return;
                *(RayConstants*)m.Data = k;
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(c, 15))(c, _rCb, 0);
                nint* rtvs = stackalloc nint[2] { rt0, rt1 };
                ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)V(c, 33))(c, rt1 != 0 ? 2u : 1u, rtvs, 0);
                var view = new Viewport { Width = pw, Height = ph, MinDepth = 0, MaxDepth = 1 };
                ((delegate* unmanaged[Stdcall]<nint, uint, Viewport*, void>)V(c, 44))(c, 1, &view);
                nint* inputs = stackalloc nint[6] { _rSrc!.Srv, depthSrv, t2, t3, t4, t5 };
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, inputs);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint*, uint, void>)V(c, 9))(c, ps, null, 0);
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, void>)V(c, 13))(c, 3, 0);
            }

            int cur = _rPing, prev = 1 - _rPing;
            if(traced)
            {
                // 1. bounce light and occlusion traced
                Pass(_rTrace!.Rtv, 0, tw, th, _rGi, 0, 0, 0, 0);
                // 2. blended with the last frames (where they still match), and the distances kept for the next
                Pass(_rHist[cur]!.Rtv, _rHistD[cur]!.Rtv, tw, th, _rTemporal, _rTrace.Srv, _rHist[prev]!.Srv, _rHistD[prev]!.Srv, 0);
                // 3. smoothed along surfaces (twice, wider the second time)
                Pass(_rDen1!.Rtv, 0, tw, th, _rDenoise, _rHist[cur]!.Srv, 0, 0, 0, 1f);
                Pass(_rDen2!.Rtv, 0, tw, th, _rDenoise, _rDen1.Srv, 0, 0, 0, 2.5f);
            }
            // 4. reflections
            nint reflSrv = 0;
            if(refl)
            {
                Pass(_rReflT!.Rtv, 0, tw, th, _rRefl, 0, 0, 0, 0);
                // (smoothed along surfaces too: the bounce light is done with this target)
                Pass(_rDen1!.Rtv, 0, tw, th, _rDenoise, _rReflT.Srv, 0, 0, 0, 1f);
                reflSrv = _rDen1.Srv;
            }
            // 5. contact shadows, smoothed along surfaces
            nint shadowSrv = 0;
            if(shadows)
            {
                Pass(_rSh1!.Rtv, 0, tw, th, _rShadow, 0, 0, 0, 0);
                Pass(_rSh2!.Rtv, 0, tw, th, _rDenoise, _rSh1.Srv, 0, 0, 0, 1f);
                Pass(_rSh1.Rtv, 0, tw, th, _rDenoise, _rSh2.Srv, 0, 0, 0, 2.5f);
                shadowSrv = _rSh1.Srv;
            }
            // 6. into the picture
            Pass(backRtv, 0, w, h, _rComposite, traced ? _rDen2!.Srv : 0, reflSrv, shadowSrv, 0);
            nint* clear = stackalloc nint[6];
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 8))(c, 0, 6, clear);
            _rPing = prev;

            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)V(c, 10))(c, 0, 1, &oldSampler);
            Restore(c);
            saved = false;
            RayNote = (s.Rain ? "rain; " : "") + (s.WindOn ? "wind; " : "") + (s.Heat ? "heat; " : "") + (s.Snow ? "snow; " : "") + (breath ? "breath; " : "")
                + (s.GodRays > 0 ? "light shafts; " : "") + (s.Fog > 0 ? "fog; " : "") + (s.Lightning ? "lightning; " : "") + (s.Glow ? "glowing things; " : "") + (s.Underwater ? "underwater; " : "") + (!traced ? "" : $"traced at {tw} x {th}, {Math.Clamp(s.GiRays, 1, 6)} ray(s) a pixel{(s.Settle ? ", settling over frames" : "")}{(refl ? ", reflections" : "")}{(s.Shadows > 0 ? ", contact shadows" : "")}");
            RayError = "";
        }
        catch(Exception e)
        {
            _rFailed = true;
            RayError = e.Message;
            Plugin.Log.Warning(e, "Limber: the ray tracing can't be drawn");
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

    // Where the camera looks (from the inverse view-projection).
    private static Vector3 CameraForward(Matrix4x4 ivp, Vector3 cam)
    {
        var q = Vector4.Transform(new Vector4(0, 0, 0.5f, 1), ivp);
        if(MathF.Abs(q.W) < 1e-12f)
            return Vector3.UnitZ;
        var f = new Vector3(q.X, q.Y, q.Z) / q.W - cam;
        return f.LengthSquared() > 1e-12f ? Vector3.Normalize(f) : Vector3.UnitZ;
    }

    private const string RayHlsl = @"
cbuffer R : register(b0)
{
    row_major float4x4 VP; row_major float4x4 IVP; row_major float4x4 PrevVP;
    float4 Cam; float4 PrevCam; float4 Screen; float4 Depth;
    float4 Gi; float4 Ao; float4 Rf; float4 Sd; float4 Light; float4 Rn; float4 Rn2; float4 Rn3; float4 Rn4; float4 Wd; float4 Wd2; float4 Ht; float4 Sn; float4 Br; float4 Bf; float4 Gr; float4 GrC; float4 Fg; float4 FgC; float4 Th; float4 Gl; float4 Uw; float4 UwC; float4 PassSize;
};
Texture2D<float4> Src : register(t0);
Texture2D<float> SceneDepth : register(t1);
Texture2D<float4> In2 : register(t2);
Texture2D<float4> In3 : register(t3);
Texture2D<float> In4 : register(t4);
Texture2D<float4> In5 : register(t5);
SamplerState Lin : register(s0);

float4 VsFull(uint vid : SV_VertexID) : SV_Position
{
    float2 uv = float2((vid << 1) & 2, vid & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

float Hash(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.zyx + 31.32);
    return frac((p.x + p.y) * p.z);
}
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
    if (IsSky(d)) return 100000;
    return length(WorldAt(uv, d) - Cam.xyz);
}
// the surface's direction there (the smaller step each way, so edges don't smear)
float3 NormalAt(float2 uv, float3 P)
{
    float2 px = Screen.zw;
    float3 Pr = WorldAt(uv + float2(px.x, 0), RawDepth(uv + float2(px.x, 0)));
    float3 Pl = WorldAt(uv - float2(px.x, 0), RawDepth(uv - float2(px.x, 0)));
    float3 Pd = WorldAt(uv + float2(0, px.y), RawDepth(uv + float2(0, px.y)));
    float3 Pu = WorldAt(uv - float2(0, px.y), RawDepth(uv - float2(0, px.y)));
    float3 dx = length(Pr - P) < length(P - Pl) ? Pr - P : P - Pl;
    float3 dy = length(Pd - P) < length(P - Pu) ? Pd - P : P - Pu;
    float3 N = normalize(cross(dx, dy));
    if (dot(N, Cam.xyz - P) < 0) N = -N;
    return N;
}
// The same, measured across about 2 cm as well, so a character's triangles don't each shade flat (they did: blotchy
// faces and faceted clothes). Points of something else (much nearer or further) are left out.
float3 SmoothNormalAt(float2 uv, float3 P)
{
    float3 n = NormalAt(uv, P);
    float dist = length(P - Cam.xyz);
    float pix = max(length(WorldAt(uv + float2(Screen.z, 0), RawDepth(uv + float2(Screen.z, 0))) - P), 0.00001);
    float R = 0.02;
    float r = clamp(R / pix, 1.5, 24);
    float reach = R * 2.5 + pix * 3;
    float3 acc = n * 0.25;
    [unroll] for (int k = 0; k < 2; k++)
    {
        float2 a = k == 0 ? float2(1, 0) : float2(0.7071, 0.7071);
        float2 b = k == 0 ? float2(0, 1) : float2(-0.7071, 0.7071);
        float2 oa = a * r * Screen.zw, ob = b * r * Screen.zw;
        float3 wa = WorldAt(uv + oa, RawDepth(uv + oa)), wma = WorldAt(uv - oa, RawDepth(uv - oa));
        float3 wb = WorldAt(uv + ob, RawDepth(uv + ob)), wmb = WorldAt(uv - ob, RawDepth(uv - ob));
        bool ga = length(wa - P) < reach, gma = length(wma - P) < reach, gb = length(wb - P) < reach, gmb = length(wmb - P) < reach;
        float3 ex = ga && gma ? wa - wma : ga ? wa - P : gma ? P - wma : float3(0, 0, 0);
        float3 ey = gb && gmb ? wb - wmb : gb ? wb - P : gmb ? P - wmb : float3(0, 0, 0);
        if (dot(ex, ex) > 0 && dot(ey, ey) > 0)
        {
            float3 m = normalize(cross(ex, ey));
            if (dot(m, Cam.xyz - P) < 0) m = -m;
            acc += m;
        }
    }
    return normalize(acc);
}

bool Project(float3 P, out float2 uv)
{
    float4 c = mul(float4(P, 1), VP);
    uv = float2(0, 0);
    if (c.w <= 0.001) return false;
    uv = float2(c.x / c.w * 0.5 + 0.5, 0.5 - c.y / c.w * 0.5);
    return uv.x > 0 && uv.y > 0 && uv.x < 1 && uv.y < 1;
}
// A ray marched through the depth: where it first goes behind something (within a thickness), and how far it went.
bool Trace(float3 P, float3 dir, float range, int steps, float jitter, out float2 hitUv, out float hitT)
{
    hitUv = float2(0, 0);
    hitT = range;
    [loop] for (int i = 1; i <= steps; i++)
    {
        float s = (i - 1 + jitter) / steps;
        float t = range * s * s + 0.02;
        float3 Q = P + dir * t;
        float2 uv;
        if (!Project(Q, uv)) return false;
        float scene = DistAt(uv);
        float q = length(Q - Cam.xyz);
        float thick = max(0.08, t * 0.4);
        if (q > scene + 0.01 && q < scene + thick)
        {
            hitUv = uv;
            hitT = t;
            return true;
        }
    }
    return false;
}
// The same, then the hit narrowed down between the last step in front and the first behind (a mirror's exact spot).
bool TraceFine(float3 P, float3 dir, float range, int steps, out float2 hitUv, out float hitT)
{
    hitUv = float2(0, 0);
    hitT = range;
    float last = 0.02;
    [loop] for (int i = 1; i <= steps; i++)
    {
        float s = (float)i / steps;
        float t = range * s * s + 0.02;
        float3 Q = P + dir * t;
        float2 uv;
        if (!Project(Q, uv)) return false;
        float scene = DistAt(uv);
        float q = length(Q - Cam.xyz);
        if (q > scene + 0.005)
        {
            if (q > scene + max(0.08, t * 0.25)) return false;
            float a = last, b = t;
            [unroll] for (int k = 0; k < 5; k++)
            {
                float m = (a + b) * 0.5;
                float2 mu;
                Project(P + dir * m, mu);
                if (length(P + dir * m - Cam.xyz) > DistAt(mu) + 0.005) b = m; else a = m;
            }
            hitT = b;
            Project(P + dir * b, hitUv);
            return true;
        }
        last = t;
    }
    return false;
}

// a direction round N, more of them toward it (cosine-weighted)
float3 Around(float3 N, float u, float v)
{
    float a = u * 6.2831853;
    float r = sqrt(v);
    float3 T = normalize(abs(N.y) < 0.99 ? cross(N, float3(0, 1, 0)) : cross(N, float3(1, 0, 0)));
    float3 B = cross(N, T);
    return normalize(T * (cos(a) * r) + B * (sin(a) * r) + N * sqrt(max(0, 1 - v)));
}

// ---- 1. Bounce light and occlusion: rgb the light coming from what the rays hit, a how open it is
float4 PsGi(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float d = RawDepth(uv);
    if (IsSky(d)) return float4(0, 0, 0, 1);
    float3 P = WorldAt(uv, d);
    float3 N = SmoothNormalAt(uv, P);
    float3 light = 0;
    float occ = 0;
    int rays = (int)Gi.z;
    float frame = PrevCam.w;
    [loop] for (int i = 0; i < rays; i++)
    {
        float u = Hash(float3(pos.xy, frame * 7 + i * 13));
        float v = Hash(float3(pos.yx + 17.3, frame * 3 + i * 29));
        float j = Hash(float3(pos.xy * 1.7, frame + i));
        float3 dir = Around(N, u, v);
        float2 h;
        float t;
        if (Trace(P + N * 0.02, dir, Gi.y, 12, j, h, t))
        {
            float3 c = Src.SampleLevel(Lin, h, 0).rgb;
            float l = Lum(c);
            c = lerp(float3(l, l, l), c, Gi.w);
            float fall = saturate(1 - t / Gi.y);
            light += c * fall;
            occ += fall;
        }
    }
    return float4(light / rays, saturate(1 - occ / rays));
}

// ---- 2. Over time: blended with last frame's result where that point was then (two outputs: result, distance)
struct TemporalOut { float4 Result : SV_Target0; float Dist : SV_Target1; };
TemporalOut PsTemporal(float4 pos : SV_Position)
{
    TemporalOut o;
    float2 uv = pos.xy * PassSize.zw;
    float4 now = In2.SampleLevel(Lin, uv, 0);
    float d = RawDepth(uv);
    o.Result = now;
    o.Dist = 100000;
    if (IsSky(d)) return o;
    float3 P = WorldAt(uv, d);
    o.Dist = length(P - Cam.xyz);
    if (Ao.y < 0.5 || Ao.z > 0.5) return o;
    float4 c = mul(float4(P, 1), PrevVP);
    if (c.w <= 0.001) return o;
    float2 puv = float2(c.x / c.w * 0.5 + 0.5, 0.5 - c.y / c.w * 0.5);
    if (puv.x <= 0 || puv.y <= 0 || puv.x >= 1 || puv.y >= 1) return o;
    float then = In4.SampleLevel(Lin, puv, 0);
    float expect = length(P - PrevCam.xyz);
    if (abs(then - expect) > expect * 0.04 + 0.03) return o;
    float4 old = In3.SampleLevel(Lin, puv, 0);
    o.Result = lerp(old, now, 0.12);
    return o;
}

// ---- 3. Smoothed along surfaces: only from neighbours at the same distance and facing the same way
float4 PsDenoise(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float d = RawDepth(uv);
    float4 here = In2.SampleLevel(Lin, uv, 0);
    if (IsSky(d)) return here;
    float3 P = WorldAt(uv, d);
    float3 N = NormalAt(uv, P);
    float d0 = length(P - Cam.xyz);
    float4 sum = 0;
    float w = 0;
    [unroll] for (int y = -2; y <= 2; y++)
        [unroll] for (int x = -2; x <= 2; x++)
        {
            float2 q = uv + float2(x, y) * PassSize.zw * Depth.w;
            float dq = RawDepth(q);
            if (IsSky(dq)) continue;
            float3 Q = WorldAt(q, dq);
            float k = exp(-abs(length(Q - Cam.xyz) - d0) / max(d0 * 0.02, 0.02)) * pow(saturate(dot(NormalAt(q, Q), N) * 0.5 + 0.5), 4) * exp(-(x * x + y * y) / 6.0);
            sum += In2.SampleLevel(Lin, q, 0) * k;
            w += k;
        }
    return w > 0.0001 ? sum / w : here;
}

// ---- 4. Reflections: rgb what the mirrored ray sees, a how much of it shows
float4 PsRefl(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float d = RawDepth(uv);
    if (IsSky(d)) return 0;
    float3 P = WorldAt(uv, d);
    float3 N = NormalAt(uv, P);
    float weight = Rf.y > 0.5 ? saturate((N.y - 0.75) / 0.15) : 1;
    if (weight <= 0) return 0;
    float3 V = normalize(P - Cam.xyz);
    float3 R = normalize(reflect(V, N));
    float2 h;
    float t;
    if (!TraceFine(P + N * 0.03, R, 30, 32, h, t)) return 0;
    float fresnel = 0.04 + 0.96 * pow(1 - saturate(dot(-V, N)), 5);
    // (faded toward the picture's edges, where the ray runs out of picture)
    float2 e = min(h, 1 - h);
    float edge = saturate(min(e.x, e.y) * 10);
    // rough: what it sees blurred, the more the further the reflected thing is
    float3 c = Src.SampleLevel(Lin, h, 0).rgb;
    if (Rf.z > 0.01)
    {
        float spread = Rf.z * saturate(t / 4) * 0.02;
        [unroll] for (int k = 0; k < 8; k++)
        {
            float a = k * 0.785398;
            c += Src.SampleLevel(Lin, h + float2(cos(a), sin(a) * Screen.x * Screen.w) * spread * (0.5 + (k & 1) * 0.5), 0).rgb;
        }
        c /= 9;
    }
    return float4(c, weight * edge * saturate(fresnel * 2 + 0.15));
}

// ---- Rain
float Hash2(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
float Noise2(float2 p)
{
    float2 i = floor(p), f = frac(p);
    f = f * f * (3 - 2 * f);
    return lerp(lerp(Hash2(i), Hash2(i + float2(1, 0)), f.x), lerp(Hash2(i + float2(0, 1)), Hash2(i + float2(1, 1)), f.x), f.y);
}
// One layer of falling drops where the view ray is this far out: columns on a grid across the ground, each with drops
// falling down it (slanted by the wind), drawn as streaks a pixel or two wide.
float RainLayer(float3 W, float3 dir, float dist, float layer)
{
    float speed = Rn.z;
    float3 p = W;
    p.xz -= float2(Rn.w, Rn2.x) * (p.y / speed);
    float cell = 0.06 + dist * 0.02;
    float2 c = floor(p.xz / cell);
    float2 f = p.xz / cell - c;
    float h = Hash2(c + layer * 17.13);
    if (h > Rn.x * 0.9 + 0.05) return 0;
    float2 at = float2(Hash2(c + 3.1), Hash2(c + 7.7)) * 0.8 + 0.1;
    // (how far beside the drop across the screen; how far in front or behind doesn't matter: each layer stands for a
    // slab of rain that deep)
    float2 side = normalize(float2(-dir.z, dir.x) + float2(0.0001, 0));
    float across = abs(dot((f - at) * cell, side)) / max(dist * Rn4.x, 0.0001);
    if (across > 2.2) return 0;
    float L = Rn.y * (0.6 + h * 0.8) * 1.4;
    float period = 0.8 + Hash2(c + 5.5) * 1.6;
    float y = p.y + Cam.w * speed + Hash2(c + 11.3) * 50;
    float fy = frac(y / period) * period;
    if (fy > L) return 0;
    return saturate(1 - across / 2.2) * (1 - fy / L) * (0.6 + h * 0.6);
}
float Splashes(float3 P, float3 N)
{
    float cell = 0.16;
    float2 c = floor(P.xz / cell);
    float s = 0;
    [unroll] for (int z = -1; z <= 1; z++)
        [unroll] for (int x = -1; x <= 1; x++)
        {
            float2 cc = c + float2(x, z);
            float h = Hash2(cc * 1.31 + 0.7);
            if (h > Rn2.y * Rn.x * 1.2) continue;
            float2 at = (cc + float2(Hash2(cc + 1.1), Hash2(cc + 2.3))) * cell;
            // (where the drop lands on this surface, which may slope: measured along it, so a ring stays round)
            float3 A = float3(at.x, P.y - (N.x * (at.x - P.x) + N.z * (at.y - P.z)) / max(N.y, 0.2), at.y);
            float life = 0.3;
            float period = life * (2 + Hash2(cc + 9.1) * 4);
            float age = fmod(Cam.w + Hash2(cc + 4.4) * period, period);
            if (age > life) continue;
            float k = age / life;
            float r = length(P - A);
            float ring = exp(-pow((r - k * 0.07) / 0.009, 2)) * (1 - k) * (1 - k) * 0.7;
            float hit = exp(-pow(r / 0.012, 2)) * saturate(1 - k * 5);
            s += ring + hit * 1.5;
        }
    return s;
}
// the ripples' slope at a point (for a puddle's mirror)
float2 Ripples(float3 P, float3 N)
{
    float e = 0.004;
    float a = Splashes(P, N), bx = Splashes(P + float3(e, 0, 0), N), bz = Splashes(P + float3(0, 0, e), N);
    return float2(bx - a, bz - a) * 0.6;
}
// drops on the lens: round blobs that bend what's behind them, appearing and running off over time
float4 LensDrop(float2 uv)
{
    float aspect = Screen.x * Screen.w;
    float2 g = float2(uv.x * aspect, uv.y) * 9;
    float2 c = floor(g);
    float h = Hash2(c + 0.37);
    if (h > Rn3.x * 0.8) return 0;
    float life = 4 + h * 6;
    float age = fmod(Cam.w + Hash2(c + 2.2) * life, life);
    float fall = max(age - life * 0.6, 0) * 0.15;
    float2 at = c + float2(Hash2(c + 5.1), Hash2(c + 6.3)) * 0.6 + 0.2 + float2(0, fall);
    float r = 0.12 + h * 0.18;
    float2 d = g - at;
    d.y *= 1 + fall * 3;
    float l = length(d);
    if (l > r) return 0;
    float fade = saturate(age / 0.3) * saturate((life - age) / 0.5);
    return float4(d / r, l / r, fade);
}

// ---- Wind: things blowing past in layers (dust, leaves, petals or snow), tumbling, in gusts
float3 Hash3(float3 p)
{
    return float3(Hash(p), Hash(p + 17.31), Hash(p + 41.77));
}
float4 WindLayer(float3 W, float3 dir, float dist, float layer, float kind, float amount, float sizeMul)
{
    float t = Cam.w;
    float2 wv = Wd2.zw;
    float wl = max(length(wv), 0.3);
    // gusts: the air's travel sped up and slowed down smoothly
    float travel = t + Wd.w * 1.2 * sin(t * 0.45 + layer) + Wd.w * 0.6 * sin(t * 1.3 + layer * 2.1);
    float fall = kind > 2.5 ? 1.0 : kind > 0.5 ? 0.45 : 0.05;
    float3 p = W - float3(wv.x, -fall, wv.y) * travel * (kind < 0.5 ? 1 : 0.8);
    float size = (kind < 0.5 ? 0.004 : kind < 1.5 ? 0.025 : kind < 2.5 ? 0.015 : 0.008) * sizeMul;
    float cs = (kind < 0.5 ? 0.14 : 0.3) + dist * 0.05;
    float3 cell = floor(p / cs);
    float3 h = Hash3(cell + layer * 7.13);
    if (h.x > amount * 0.8 + 0.02) return 0;
    // where in its cell, and tumbling round there
    float3 at = (cell + 0.15 + Hash3(cell + 3.3) * 0.7) * cs;
    at += float3(sin(t * (2 + h.y * 3) + h.z * 6.28), cos(t * (1.5 + h.z * 2) + h.y * 6.28), sin(t * 1.7 + h.x * 6.28)) * cs * 0.12;
    float3 off = at - p;
    float3 perp = off - dir * dot(off, dir);
    float px = max(dist * Rn4.x, 0.00001);
    float r = max(size * (0.6 + h.y * 0.8), px * 0.9);
    // dust streaks along the wind; leaves and petals flutter (a flattened, turning shape)
    float3 wdir = normalize(float3(wv.x, 0, wv.y) + 0.0001);
    float3 wp = normalize(wdir - dir * dot(wdir, dir) + 0.0001);
    float along = dot(perp, wp), across = length(perp - wp * along);
    float a, vein = 0;
    if (kind > 0.5 && kind < 1.5)
    {
        // a leaf: pointed at both ends, turning (its width seen edge-on to flat), a darker vein down the middle
        float turn = abs(sin(t * (3 + h.x * 4) + h.z * 6.28)) * 0.75 + 0.25;
        float len = r * 2.2, u = along / len;
        if (abs(u) >= 1) return 0;
        float half = r * turn * (1 - u * u);
        a = saturate((half - across) / px);
        vein = saturate(1 - across / max(px * 0.8, half * 0.15)) * 0.35;
    }
    else
    {
        float stretch = kind < 0.5 ? 1 + wl * 0.8 : 1.3 + 0.3 * sin(t * 6 + h.z * 6.28);
        float e = sqrt(pow(along / (r * stretch), 2) + pow(across / r, 2));
        // (a crisp edge a pixel wide; dust and snow a little softer)
        a = saturate((1 - e) * r / px * (kind < 0.5 || kind > 2.5 ? 0.6 : 1));
    }
    if (a <= 0) return 0;
    float3 col = kind < 0.5 ? float3(0.75, 0.67, 0.52) :
                 kind < 1.5 ? lerp(lerp(float3(0.35, 0.5, 0.15), float3(0.75, 0.45, 0.12), h.z), float3(0.55, 0.3, 0.1), h.y * 0.5) :
                 kind < 2.5 ? lerp(float3(1, 0.75, 0.85), float3(1, 0.95, 0.97), h.z) : float3(0.95, 0.97, 1);
    col *= (0.7 + h.y * 0.5) * (1 - vein);
    return float4(col, a * (kind < 0.5 ? 0.7 : 1));
}
float3 WindOver(float3 c, float2 uv, float sceneDist, float3 dir, float sky)
{
    if (Wd.x < 0.5) return c;
    float layers[7] = { 1.3, 2.0, 3.0, 4.5, 6.5, 10.0, 16.0 };
    // lit like what's round them (dark at night, bright in the sun)
    float around = (Lum(Src.SampleLevel(Lin, uv + float2(0.06, 0), 0).rgb) + Lum(Src.SampleLevel(Lin, uv - float2(0.06, 0), 0).rgb)
                  + Lum(Src.SampleLevel(Lin, uv + float2(0, 0.06), 0).rgb) + Lum(Src.SampleLevel(Lin, uv - float2(0, 0.06), 0).rgb)) * 0.25;
    float3 light = 0.12 + around * 1.4 + sky * 0.15;
    [loop] for (int i = 6; i >= 0; i--)
    {
        float dl = layers[i];
        if (dl >= sceneDist) continue;
        float4 p = WindLayer(Cam.xyz + dir * dl, dir, dl, i, Wd.z, Wd.y, Wd2.y);
        c = lerp(c, p.rgb * light, p.a);
    }
    // blowing dust: drifting haze low down
    if (Wd2.x > 0)
    {
        float far = min(sceneDist, 40);
        float3 m = Cam.xyz + dir * far * 0.5;
        float2 q = m.xz * 0.12 - Wd2.zw * Cam.w * 0.12;
        float n = Noise2(q) * 0.6 + Noise2(q * 2.7 + 5.1) * 0.4;
        float low = saturate(1 - (m.y - Cam.y + 1.5) / 3);
        float amount = Wd2.x * n * low * (1 - exp(-far * 0.08));
        c = lerp(c, float3(0.72, 0.65, 0.52) * (0.5 + sky * 0.7), saturate(amount * 0.6));
    }
    return c;
}

// ---- Heat wave: the picture bent by air rising off hot ground (more far away and low down)
float2 HeatShift(float2 uv, float dist)
{
    if (Ht.x <= 0) return float2(0, 0);
    float t = Cam.w;
    float far = saturate((dist - 3) / 50) + (dist > 5000 ? 0.4 : 0);
    float low = saturate(uv.y * 1.2);
    float2 q = float2(uv.x * 90, uv.y * 40 + t * 1.6);
    float2 n = float2(Noise2(q) - 0.5, Noise2(q * 1.7 + 13.1 + float2(0, t * 0.8)) - 0.5);
    return n * Ht.x * 0.004 * far * (0.4 + low);
}
float3 HeatOver(float3 c, float sceneDist, float sky)
{
    if (Ht.z <= 0 && Ht.w <= 0) return c;
    float haze = (1 - exp(-min(sceneDist, 400) * 0.006 * Ht.z)) * 0.7;
    c = lerp(c, float3(0.95, 0.88, 0.75) * (0.55 + sky * 0.6), haze);
    c *= lerp(float3(1, 1, 1), float3(1.08, 1.0, 0.86), Ht.w);
    return c;
}

// The falling rain and the haze over the picture, up to what's this far away.
float3 RainOver(float3 c, float2 uv, float sceneDist, float2 px)
{
    if (Rn4.y < 0.5) return c;
    float3 a = WorldAt(uv, 0.5);
    float3 dir = normalize(a - Cam.xyz);
    float drops = 0;
    float layers[8] = { 0.6, 1.2, 2.0, 3.0, 4.5, 7.0, 11.0, 17.0 };
    [loop] for (int i = 0; i < 8; i++)
    {
        float dl = layers[i];
        if (dl >= sceneDist) break;
        drops += RainLayer(Cam.xyz + dir * dl, dir, dl, i) * (1 - i * 0.07);
    }
    float sky = Lum(Src.SampleLevel(Lin, float2(0.5, 0.1), 0).rgb);
    float3 rainLight = float3(0.8, 0.84, 0.9) * (0.35 + sky * 0.8) * Rn3.y;
    drops = saturate(drops * 0.6);
    c = lerp(c, max(c, rainLight), drops) + rainLight * drops * 0.18;
    float haze = (1 - exp(-min(sceneDist, 300) * 0.012 * Rn3.w * (0.3 + Rn.x))) * 0.8;
    c = lerp(c, float3(0.55, 0.58, 0.62) * (0.5 + sky * 0.6), haze);
    return c;
}

// ---- Contact shadows (half size, then smoothed along surfaces): only where something else is in the way (turned
// away from the light, the game shades it already)
float4 PsShadow(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * PassSize.zw;
    float d = RawDepth(uv);
    if (IsSky(d)) return 0;
    float3 P = WorldAt(uv, d);
    float3 N = SmoothNormalAt(uv, P);
        // soft: four rays toward a light with some size, thin things casting thin shadows, nothing within a few
        // centimetres counted (a nose doesn't shadow its own cheek)
        float shadow = 0;
        if (dot(N, Light.xyz) > -0.2)
        {
            float3 T = normalize(cross(Light.xyz, abs(Light.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0)));
            float3 B = cross(Light.xyz, T);
            float spin = Hash(float3(pos.xy, 1.7)) * 6.2831853;
            [loop] for (int r = 0; r < 4; r++)
            {
                float a = spin + r * 1.5707963;
                float3 L = normalize(Light.xyz + (T * cos(a) + B * sin(a)) * 0.06);
                float3 S = P + N * 0.03 + L * 0.04;
                [loop] for (int i = 1; i <= 12; i++)
                {
                    float t = Sd.y * ((i - 0.5 + Hash(float3(pos.xy, r * 3 + i)) * 0.5) / 12);
                    float3 Q = S + L * t;
                    float2 q;
                    if (!Project(Q, q)) break;
                    float scene = DistAt(q);
                    float qd = length(Q - Cam.xyz);
                    if (qd > scene + 0.005 && qd < scene + 0.04 + t * 0.08)
                    {
                        shadow += 1 - t / Sd.y * 0.6;
                        break;
                    }
                }
            }
            shadow /= 4;
        }
    return float4(shadow, 0, 0, 1);
}

// Where the horizon is on the picture (straight out from the camera, level).
float HorizonY()
{
    float3 f = normalize(WorldAt(float2(0.5, 0.5), 0.5) - Cam.xyz);
    float3 flat = normalize(float3(f.x, 0, f.z) + 0.0001);
    float2 m;
    Project(Cam.xyz + flat * 1000, m);
    return m.y;
}
// ---- Snow falling (as the wind carries it), glowing things, underwater specks and bubbles, breath, fog, light shafts
float3 SnowOver(float3 c, float2 uv, float sceneDist, float3 dir, float sky)
{
    if (Sn.x < 0.5) return c;
    float layers[7] = { 1.3, 2.0, 3.0, 4.5, 6.5, 10.0, 16.0 };
    float around = (Lum(Src.SampleLevel(Lin, uv + float2(0.06, 0), 0).rgb) + Lum(Src.SampleLevel(Lin, uv - float2(0.06, 0), 0).rgb)) * 0.5;
    float3 light = 0.2 + around * 1.2 + sky * 0.2;
    [loop] for (int i = 6; i >= 0; i--)
    {
        float dl = layers[i];
        if (dl >= sceneDist) continue;
        float4 p = WindLayer(Cam.xyz + dir * dl, dir, dl, i + 20, 3, Sn.y, Sn.w);
        c = lerp(c, p.rgb * light, p.a);
    }
    return c;
}

// one layer of glowing things: fireflies wander and blink, embers rise and flicker, magic motes spiral and twinkle;
// rgb the light added
float3 GlowLayer(float3 W, float3 dir, float dist, float layer, float kind, float amount, float sizeMul)
{
    float t = Cam.w;
    float3 p = W;
    if (kind > 0.5 && kind < 1.5) p.y -= t * 0.6;                       // embers rise
    if (kind > 1.5) p.xz -= float2(sin(t * 0.3), cos(t * 0.3)) * 0.4;   // magic drifts round
    float cs = 0.6 + dist * 0.08;
    float3 cell = floor(p / cs);
    float3 h = Hash3(cell + layer * 5.7 + 91.3);
    if (h.x > amount * 0.7 + 0.03) return 0;
    float3 at = (cell + 0.2 + Hash3(cell + 2.2) * 0.6) * cs;
    float sp = kind < 0.5 ? 0.5 : kind < 1.5 ? 1.5 : 1.0;
    at += float3(sin(t * sp * (0.7 + h.y) + h.z * 6.28), sin(t * sp * (0.5 + h.z) + h.x * 6.28) * 0.6, cos(t * sp * (0.6 + h.x) + h.y * 6.28)) * cs * 0.25;
    float3 off = at - p;
    float3 perp = off - dir * dot(off, dir);
    float px = max(dist * Rn4.x, 0.00001);
    float r = max(0.006 * sizeMul * (0.6 + h.y * 0.8), px);
    float d = length(perp);
    float core = saturate(1 - d / r);
    float halo = exp(-pow(d / (r * 5), 2)) * 0.35;
    float blink = kind < 0.5 ? smoothstep(0.2, 0.9, sin(t * (1.2 + h.z) + h.x * 20) * 0.5 + 0.5)
                : kind < 1.5 ? 0.6 + 0.4 * sin(t * 13 + h.z * 40) : 0.5 + 0.5 * pow(sin(t * 3 + h.y * 30) * 0.5 + 0.5, 4);
    float3 col = kind < 0.5 ? float3(0.75, 1.0, 0.35) : kind < 1.5 ? lerp(float3(1, 0.35, 0.05), float3(1, 0.7, 0.2), h.z) : lerp(float3(0.5, 0.6, 1), float3(0.9, 0.5, 1), h.z);
    return col * (core * 2 + halo) * blink;
}
float3 GlowOver(float3 c, float sceneDist, float3 dir)
{
    if (Gl.x < 0.5) return c;
    float layers[6] = { 1.5, 2.5, 4.0, 6.0, 9.0, 14.0 };
    [loop] for (int i = 0; i < 6; i++)
    {
        float dl = layers[i];
        if (dl >= sceneDist) break;
        c += GlowLayer(Cam.xyz + dir * dl, dir, dl, i, Gl.y, Gl.z, Gl.w);
    }
    return c;
}

float3 UnderwaterOver(float3 c, float sceneDist, float3 dir, float sky)
{
    if (Uw.x < 0.5) return c;
    // deep water's colour, the further the more
    float3 deep = UwC.rgb * (0.35 + sky * 0.6);
    c = lerp(c, deep, 1 - exp(-min(sceneDist, 1000) / Uw.y));
    float layers[6] = { 0.8, 1.4, 2.2, 3.5, 5.5, 8.5 };
    [loop] for (int i = 0; i < 6; i++)
    {
        float dl = layers[i];
        if (dl >= sceneDist) break;
        float3 W = Cam.xyz + dir * dl;
        // specks drifting (marine snow)
        float4 sp = WindLayer(W, dir, dl, i + 40, 0, 0.5, 0.6);
        c = lerp(c, deep * 1.8 + 0.1, sp.a * 0.5);
        // bubbles rising: rings, brighter at the top
        if (UwC.w > 0)
        {
            float3 p = W;
            p.y -= Cam.w * 0.5;
            float cs = 0.35 + dl * 0.06;
            float3 cell = floor(p / cs);
            float3 h = Hash3(cell + i * 3.3 + 7.1);
            if (h.x < UwC.w * 0.5)
            {
                float3 at = (cell + 0.2 + Hash3(cell + 4.4) * 0.6) * cs;
                at.x += sin(Cam.w * 3 + h.y * 6.28) * cs * 0.06;
                float3 off = at - p;
                float3 perp = off - dir * dot(off, dir);
                float px = max(dl * Rn4.x, 0.00001);
                float r = max(0.006 * (0.5 + h.z), px * 2);
                float d = length(perp) / r;
                float ring = saturate(1 - abs(d - 0.85) / 0.2) * step(d, 1.1);
                float shine = saturate(1 - length(perp / r - float3(-0.3, 0.3, 0)) / 0.3);
                c = lerp(c, float3(0.85, 0.95, 1) * (0.5 + sky), saturate(ring * 0.6 + shine * 0.5));
            }
        }
    }
    return c;
}

// breath: a puff from the mouth every few seconds, drifting forward and up, spreading and fading
float3 BreathOver(float3 c, float sceneDist, float3 dir, float sky)
{
    if (Bf.w < 0.5 || Br.w <= 0) return c;
    if (Br.w > 1.5)
    {
        // (test: a red disc where the mouth is)
        float tm = dot(Br.xyz - Cam.xyz, dir);
        if (tm > 0 && length(Cam.xyz + dir * tm - Br.xyz) < 0.02) return float3(1, 0, 0);
    }
    float period = 3.4;
    float age = fmod(Cam.w, period);
    if (age > 1.8) return c;
    float k = age / 1.8;
    float3 up = float3(0, 1, 0);
    float3 centre = Br.xyz + Bf.xyz * (0.03 + k * 0.28) + up * (k * 0.08) - up * 0.02;
    float radius = 0.025 + k * 0.1;
    float tc = dot(centre - Cam.xyz, dir);
    if (tc <= 0 || tc > sceneDist + radius) return c;
    float3 near = Cam.xyz + dir * tc;
    float d = length(near - centre) / radius;
    float wisp = Noise2(near.xy * 40 + Cam.w) * 0.5 + Noise2(near.zy * 70 - Cam.w) * 0.5;
    float a = exp(-d * d * 2) * (1 - k) * saturate(k * 6) * Br.w * (0.5 + wisp * 0.7);
    return lerp(c, float3(0.92, 0.95, 1) * (0.35 + sky * 0.6 + Lum(c) * 0.4), saturate(a * 0.7));
}

// low fog drifting along the ground (thicker low down), marched through
float3 FogOver(float3 c, float sceneDist, float3 dir, float sky)
{
    if (Fg.x <= 0) return c;
    float far = min(sceneDist, 150);
    float T = 1;
    float stepLen = far / 10;
    float2 drift = Wd2.zw * Cam.w * 0.2 + float2(Cam.w * 0.05, 0);
    [loop] for (int i = 0; i < 10; i++)
    {
        float3 p = Cam.xyz + dir * (stepLen * (i + 0.5));
        float h = p.y - Fg.w;
        float low = saturate((Fg.y - h) / max(Fg.y, 0.1));
        if (low <= 0) continue;
        float n = Noise2(p.xz * 0.08 + drift * 0.08) * 0.6 + Noise2(p.xz * 0.25 - drift * 0.15) * 0.4;
        float dens = Fg.x * low * low * saturate(n * 1.6 - 0.2) * 0.12;
        T *= exp(-dens * stepLen);
    }
    float3 fc = FgC.rgb * (0.3 + sky * 0.8);
    return c * T + fc * (1 - T);
}

// light shafts: the bright sky toward the light, smeared toward it through gaps
float3 GodRaysOver(float3 c, float2 uv)
{
    if (Gr.x <= 0) return c;
    float2 sun;
    float3 L = Light.xyz;
    float4 sc = mul(float4(Cam.xyz + L * 1000, 1), VP);
    if (sc.w <= 0.01) return c;
    sun = float2(sc.x / sc.w * 0.5 + 0.5, 0.5 - sc.y / sc.w * 0.5);
    float2 delta = (sun - uv) / 32 * Gr.y;
    float2 q = uv;
    float decay = 1, sum = 0;
    float jitter = Hash(float3(uv * 917, Cam.w));
    q += delta * jitter;
    [loop] for (int i = 0; i < 32; i++)
    {
        q += delta;
        if (q.x < 0 || q.y < 0 || q.x > 1 || q.y > 1) break;
        float d = RawDepth(q);
        float bright = IsSky(d) ? Lum(Src.SampleLevel(Lin, q, 0).rgb) : 0;
        sum += bright * decay;
        decay *= 0.94;
    }
    // (strongest looking toward the light)
    float facing = saturate(dot(normalize(WorldAt(uv, 0.5) - Cam.xyz), L) * 0.5 + 0.5);
    return c + GrC.rgb * sum / 32 * Gr.x * 1.5 * facing;
}

// lightning: the whole scene lit up for a moment, a bolt in the sky
float3 LightningOver(float3 c, float2 uv, bool sky)
{
    if (Th.w < 0.5 || Th.x <= 0) return c;
    c += (c * 1.5 + float3(0.1, 0.12, 0.18)) * Th.x * float3(0.85, 0.9, 1.1);
    if (sky)
    {
        float hy = HorizonY();
        float d = 10;
        float2 a = float2(Th.y, -0.02);
        [loop] for (int k = 1; k <= 12; k++)
        {
            float f = k / 12.0;
            float2 b = float2(Th.y + (Hash(float3(k, Th.z, 1)) - 0.5) * 0.08 * f + (Hash(float3(k * 0.5, Th.z, 2)) - 0.5) * 0.03, lerp(-0.02, hy, f));
            float2 ab = b - a, ap = uv - a;
            float s = saturate(dot(ap, ab) / max(dot(ab, ab), 1e-6));
            float2 e = (ap - ab * s) * float2(Screen.x * Screen.w, 1);
            d = min(d, length(e));
            a = b;
        }
        float bolt = exp(-d * 900) + exp(-d * 120) * 0.35;
        c += float3(0.85, 0.9, 1) * bolt * saturate(Th.x * 1.5) * 2;
    }
    return c;
}

// Everything in the air over the picture, up to what's this far away: rain, wind, heat haze.
float3 Over(float3 c, float2 uv, float sceneDist, float2 px)
{
    float3 dir = normalize(WorldAt(uv, 0.5) - Cam.xyz);
    float sky = Lum(Src.SampleLevel(Lin, float2(0.5, 0.1), 0).rgb);
    c = FogOver(c, sceneDist, dir, sky);
    c = UnderwaterOver(c, sceneDist, dir, sky);
    c = RainOver(c, uv, sceneDist, px);
    c = WindOver(c, uv, sceneDist, dir, sky);
    c = SnowOver(c, uv, sceneDist, dir, sky);
    c = BreathOver(c, sceneDist, dir, sky);
    c = GlowOver(c, sceneDist, dir);
    c = HeatOver(c, sceneDist, sky);
    c = GodRaysOver(c, uv);
    c = LightningOver(c, uv, sceneDist > 5000);
    return c;
}

// ---- 5. Into the picture: lit by the bounce, shaded by the occlusion and the contact shadows, the reflections over
float4 PsComposite(float4 pos : SV_Position) : SV_Target0
{
    float2 uv = pos.xy * Screen.zw;
    if (Rn4.y > 0.5 && Rn3.x > 0)
    {
        // drops on the lens: what's behind bent (and upside down, as a drop does), a dark rim
        float4 ld = LensDrop(uv);
        if (ld.w > 0)
            uv = uv - ld.xy * 0.03 * ld.w;
    }
    float d = RawDepth(uv);
    float distHere = IsSky(d) ? 100000 : length(WorldAt(uv, d) - Cam.xyz);
    uv += HeatShift(uv, distHere);
    if (Uw.x > 0.5 && Uw.w > 0)
        uv += float2(sin(uv.y * 40 + Cam.w * 1.7) + sin(uv.y * 23 - Cam.w * 1.1) * 0.5, cos(uv.x * 35 + Cam.w * 1.3)) * Uw.w * 0.0015;
    float3 c = Src.SampleLevel(Lin, uv, 0).rgb;
    d = RawDepth(uv);
    if (IsSky(d)) return float4(Over(c, uv, 100000, pos.xy), 1);
    float4 g = Rn4.z > 0.5 ? In2.SampleLevel(Lin, uv, 0) : float4(0, 0, 0, 1);
    float ao = lerp(1, g.a, saturate(Ao.x));
    // the surface's own colour (the picture with its light taken out, roughly) lit by what bounces onto it
    float l = Lum(c);
    float3 albedo = c / max(l + 0.15, 0.25);
    c = c * ao + albedo * g.rgb * Gi.x * 0.6;
    if (Rf.x > 0)
    {
        float4 r = In3.SampleLevel(Lin, uv, 0);
        c = lerp(c, r.rgb, saturate(r.a * Rf.x));
    }
    if (Sd.x > 0)
    {
        // (traced at half size and smoothed along surfaces beforehand)
        float shadow = In4.SampleLevel(Lin, uv, 0);
        c *= 1 - Sd.x * shadow * 0.5;
    }
    if (Rn4.y > 0.5)
    {
        float3 P = WorldAt(uv, d);
        float3 N = SmoothNormalAt(uv, P);
        float dist = length(P - Cam.xyz);
        // under a roof (something above it on screen): dry
        float open = 1;
        if (Rn3.z > 0.5)
        {
            float2 hh;
            float tt;
            if (Trace(P + N * 0.05, float3(0, 1, 0), 4, 10, 0.5, hh, tt)) open = 0;
        }
        float up = saturate((N.y - 0.55) / 0.3);
        float wet = open * Rn2.z * Rn.x * lerp(0.35, 1, up);
        // wet: darker and a little more saturated
        float l2 = Lum(c);
        c = lerp(c, lerp(float3(l2, l2, l2), c, 1.15) * 0.62, wet * 0.8);
        // puddles: patches on near-flat ground only (water runs off a slope), mirroring what's above them along the
        // surface's own facing, rippling where drops land
        float flat = smoothstep(0.94, 0.975, N.y);
        float pud = open * flat * Rn2.w * smoothstep(0.55, 0.7, Noise2(P.xz * 0.6) * 0.7 + Noise2(P.xz * 2.3) * 0.3 + Rn2.w * 0.25);
        // (on a wet slope: a faint sheen instead)
        float sheen = open * up * (1 - flat) * Rn2.z * Rn.x * 0.35;
        if (pud > 0.01 || (sheen > 0.02 && dist < 40))
        {
            float2 rip = Ripples(P, N);
            float3 Np = normalize(N + float3(rip.x, 0, rip.y) * Rn2.y);
            float3 V = normalize(P - Cam.xyz);
            float2 hh;
            float tt;
            float3 R = reflect(V, Np);
            float3 rc = c * 0.4;
            if (TraceFine(P + Np * 0.03, R, 25, 24, hh, tt)) rc = Src.SampleLevel(Lin, hh, 0).rgb;
            else if (R.y > 0.2) rc = lerp(c * 0.5, float3(0.55, 0.6, 0.66) * (0.6 + Lum(c)), 0.6);
            float fresnel = 0.04 + 0.96 * pow(1 - saturate(dot(-V, Np)), 5);
            c = lerp(c, rc, max(pud * saturate(0.35 + fresnel), sheen * saturate(fresnel * 3)));
        }
        // splashes where drops land on what faces up
        if (Rn2.y > 0 && up > 0 && open > 0 && dist < 25)
            c += Splashes(P, N) * up * Rn3.y * 0.35 * saturate(1.2 - dist / 25) * float3(0.85, 0.9, 0.95) * (0.5 + Lum(c));
    }
    // settled snow and underwater light patterns on surfaces
    if (Sn.z > 0 || (Uw.x > 0.5 && Uw.z > 0))
    {
        float3 P = WorldAt(uv, d);
        float3 N = SmoothNormalAt(uv, P);
        float dist = length(P - Cam.xyz);
        float sky = Lum(Src.SampleLevel(Lin, float2(0.5, 0.1), 0).rgb);
        if (Sn.z > 0)
        {
            float open = 1;
            float2 hh;
            float tt;
            if (Trace(P + N * 0.05, float3(0, 1, 0), 4, 10, 0.5, hh, tt)) open = 0;
            float cover = Sn.z * open * smoothstep(0.35, 0.8, N.y) * saturate(0.55 + Noise2(P.xz * 1.3) * 0.5 + Noise2(P.xz * 7) * 0.2);
            float3 snowc = float3(0.93, 0.95, 1) * (0.22 + Lum(c) * 0.8 + sky * 0.25);
            c = lerp(c, snowc, saturate(cover));
            // glints
            float g = step(0.996, Hash(floor(P * 300))) * cover;
            c += g * 0.6 * (0.3 + sky);
        }
        if (Uw.x > 0.5 && Uw.z > 0)
        {
            float t = Cam.w;
            float2 q = P.xz * 1.4 + P.y * 0.3;
            float n1 = Noise2(q + float2(t * 0.35, t * 0.2)), n2 = Noise2(q * 1.6 - float2(t * 0.25, -t * 0.3) + 7.7);
            float caust = pow(saturate(1 - abs(n1 + n2 - 1) * 3), 3);
            c += c * caust * Uw.z * 1.5 * (0.35 + 0.65 * saturate(N.y * 0.5 + 0.5)) * exp(-dist / Uw.y);
        }
    }
    // a mirage: far flat ground showing the sky (as a hot road does), wavering
    if (Ht.y > 0)
    {
        float3 P = WorldAt(uv, d);
        float dist = length(P - Cam.xyz);
        float3 N = NormalAt(uv, P);
        float k = Ht.y * saturate((dist - 20) / 60) * smoothstep(0.85, 0.97, N.y);
        if (k > 0.01)
        {
            // (what's as far above the horizon as this is below it: the sky over the far ground)
            float wob = (Noise2(float2(uv.x * 60, Cam.w * 2)) - 0.5) * 0.004;
            float3 skyc = Src.SampleLevel(Lin, float2(uv.x + wob, saturate(2 * HorizonY() - uv.y)), 0).rgb;
            c = lerp(c, skyc, k * 0.6);
        }
    }
    c = Over(c, uv, length(WorldAt(uv, d) - Cam.xyz), pos.xy);
    return float4(saturate(c), 1);
}
";
}
