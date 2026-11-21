using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using Limber.BodyRig;
using Limber.Core;

namespace Limber.Gpu;

/// <summary>
/// Automated collision tests, run from the research console ("lab ..."), so collision bugs can be found and checked
/// without anyone doing it by hand.
///
/// A test probe (a capsule like a finger or a hand, added to the props every soft body sees) is moved against a
/// character's soft part by a script: poke straight in and back out, sweep across at depth, or rest lightly on it.
/// Every frame it measures, from the soft body's own collision surface:
/// - how deep the surface sits inside the probe (penetration);
/// - how far the probe has gone in past the resting surface, and how far the surface was pushed in (dent): a dent
///   much smaller than the push means it passes through;
/// - how much the part's bones move frame to frame while nothing changes (jitter);
/// - the largest bone shift (explosions) and NaNs;
/// - how long it takes to settle afterwards.
/// It writes a report with verdicts, a per-frame CSV and screenshots to the research folder.
/// </summary>
public static unsafe class CollisionLab
{
    /// <summary>The soft bodies to test (set by the plugin), by name: breasts, butt, belly, testicles.</summary>
    public static (string Name, SoftBody Body)[] Bodies = [];

    private sealed class Test
    {
        public string Name = "test";
        public string Part = "breasts";
        public int Side;            // breasts / butt: 0 left, 1 right
        public string Mode = "poke"; // poke, sweep, rest
        public int Who = -1;        // object index (-1: whoever the part simulates first)
        public float Radius = 0.012f, Length = 0.05f;
        public float Start = 0.10f;  // m in front of the resting surface it starts
        public float Depth = 0.03f;  // m it goes in past the resting surface
        public float Speed = 0.25f;  // m/s
        public float Hold = 1.5f;    // s held at depth (poke / rest)
        public float Width = 0.10f;  // m swept across (sweep)
        public float Settle = 1.5f;  // s watched after it leaves
        public bool Shots = true;
        public bool Approach = true; // false: appears at depth at once (teleport test)
        public float Tremble;        // m: the probe shakes this much about its path (a collider on a moving hand)
        public float Frequency = 7f; // Hz of the shaking
        public string Dir = "";      // where it comes from: front, back, outer, inner, up, down ("" = the part's usual)
        public Vector3 Offset;       // m: the spot aimed at, off the part's middle (to the character's right, up, forward)
        public bool NippleStays;     // the test expects the nipple not to move (aimed away from it)

        // set up at the start
        public SoftBody? Body;
        public nint Address;
        public ushort Index;
        public Vector3 CentreLocal, OutLocal, RightLocal; // in the character's frame (position + yaw)
        public float RestFront;   // resting surface along Out from Centre at the start (m)
        public double T0;
        public string Phase = "";
    }

    private static Test? _test;
    private static volatile PropWorld[] _probe = [];
    public static volatile bool Done = true;
    public static string Report = "";
    private static readonly Guid ProbeId = new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab00");

    /// <summary>The props every soft body sees, with the probe added while a test runs (called in the bone update).</summary>
    public static PropWorld[] With(PropWorld[] world)
    {
        var p = _probe;
        if(p.Length == 0)
            p = CollisionScenes.Props;
        if(p.Length == 0)
            return Done ? world : p;
        // (while a test runs, only its own colliders count: one of the user's left against the body would be in every
        // measurement)
        return p;
    }

    // ---- Starting a test

    /// <summary>Console: "lab poke part=breasts side=l depth=3 speed=25 radius=1.2 ..." (cm and cm/s). Returns an error or "".</summary>
    public static string Start(string[] args)
    {
        if(!Done)
            return "a test is already running";
        // (whole situations: a board under or on the part, the two sides pressed together, a rod between them)
        if(args.Length > 0 && CollisionScenes.Is(args[0]))
        {
            string error = CollisionScenes.Start(args);
            if(error.Length == 0)
            {
                Done = false;
                Report = "";
            }
            return error;
        }
        var t = new Test();
        foreach(var a in args)
        {
            int eq = a.IndexOf('=');
            if(eq < 0)
            {
                if(a is "poke" or "sweep" or "rest")
                    t.Mode = a;
                continue;
            }
            string k = a[..eq].ToLowerInvariant(), v = a[(eq + 1)..];
            float F() => float.Parse(v, CultureInfo.InvariantCulture);
            switch(k)
            {
                case "name": t.Name = v; break;
                case "part": t.Part = v.ToLowerInvariant(); break;
                case "side": t.Side = v.StartsWith("r", StringComparison.OrdinalIgnoreCase) ? 1 : 0; break;
                case "who": t.Who = int.Parse(v); break;
                case "radius": t.Radius = F() * 0.01f; break;
                case "length": t.Length = F() * 0.01f; break;
                case "start": t.Start = F() * 0.01f; break;
                case "depth": t.Depth = F() * 0.01f; break;
                case "speed": t.Speed = MathF.Max(F() * 0.01f, 0.005f); break;
                case "hold": t.Hold = F(); break;
                case "width": t.Width = F() * 0.01f; break;
                case "settle": t.Settle = F(); break;
                case "shots": t.Shots = v != "0"; break;
                case "approach": t.Approach = v != "0"; break;
                case "tremble": t.Tremble = F() * 0.001f; break; // mm
                case "freq": t.Frequency = MathF.Max(F(), 0.1f); break;
                case "dir": t.Dir = v.ToLowerInvariant(); break;
                case "ox": t.Offset.X = F() * 0.01f; break;
                case "oy": t.Offset.Y = F() * 0.01f; break;
                case "oz": t.Offset.Z = F() * 0.01f; break;
                case "nipple": t.NippleStays = v == "0"; break;
                default: return $"unknown setting {k}";
            }
        }
        var body = Bodies.FirstOrDefault(b => b.Name.StartsWith(t.Part, StringComparison.OrdinalIgnoreCase)).Body;
        if(body == null)
            return $"no soft body called {t.Part} (have: {string.Join(", ", Bodies.Select(b => b.Name))})";
        t.Body = body;
        // who: the given character, else the first one this part simulates
        nint address = 0;
        ushort index = 0;
        if(t.Who >= 0)
        {
            var go = ActorSkeleton.GetObject((ushort)t.Who);
            if(go == null)
                return $"no character at index {t.Who}";
            address = (nint)go;
            index = (ushort)t.Who;
        }
        else
        {
            var simulated = body.Shifts.Keys.ToList();
            for(ushort i = 0; i < 440 && address == 0; i++)
            {
                var go = ActorSkeleton.GetObject(i);
                if(go != null && go->DrawObject != null && simulated.Contains((nint)go))
                {
                    address = (nint)go;
                    index = i;
                }
            }
            if(address == 0)
                return $"the {t.Part} soft body isn't simulating anyone right now (is Body physics on, and the part rigged?)";
        }
        t.Address = address;
        t.Index = index;
        // where: the part's resting surface points near this character, on the chosen side
        var (pos, yaw) = Placement(t);
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var fwd = Vector3.Transform(Vector3.UnitZ, rot);
        var right = Vector3.Transform(-Vector3.UnitX, rot);
        var rest = Near(Surfaces(body, t.Address).AtRest, pos, 0.9f);
        if(rest.Count < 4)
            return $"too few surface points for {t.Part} near the character ({rest.Count})";
        var centreAll = Average(rest);
        // a side (left / right of the body's middle) for paired parts
        var sideRest = rest.Where(p => (Vector3.Dot(p - pos, right) > 0f) == (t.Side == 1)).ToList();
        if(sideRest.Count >= 4 && t.Part is "breasts" or "butt")
            rest = sideRest;
        var centre = Average(rest);
        // pushed in from the front for breasts / belly / testicles, from behind for the butt, unless told otherwise
        // ("outer" / "inner": from the side of the body the part is on, or from its middle)
        var sideways = t.Side == 1 ? right : -right;
        var outward = t.Dir switch
        {
            "front" => fwd,
            "back" => -fwd,
            "outer" => sideways,
            "inner" => -sideways,
            "up" => Vector3.UnitY,
            "down" => -Vector3.UnitY,
            _ => t.Part == "butt" ? -fwd : fwd,
        };
        // the spot aimed at, and the surface's height there (the points near the line through it; all of them if none)
        centre += right * t.Offset.X + Vector3.UnitY * t.Offset.Y + fwd * t.Offset.Z;
        var under = rest.Where(p =>
        {
            var d = p - centre;
            return (d - outward * Vector3.Dot(d, outward)).Length() < 0.035f;
        }).ToList();
        float front = (under.Count > 0 ? under : rest).Max(p => Vector3.Dot(p - centre, outward));
        t.CentreLocal = Vector3.Transform(centre - pos, Quaternion.Inverse(rot));
        t.OutLocal = Vector3.Transform(outward, Quaternion.Inverse(rot));
        t.RightLocal = Vector3.Transform(right, Quaternion.Inverse(rot));
        t.RestFront = front;
        t.T0 = Now();
        _samples.Clear();
        _lastShifts = null;
        _lastClock = 0;
        _lastDent = 0f;
        LiveRig.TakePressStats();
        _shotDeep = _shotSweep = false;
        _test = t;
        Done = false;
        Report = "";
        return "";
    }

    private static (Vector3 Position, float Yaw) Placement(Test t)
    {
        var go = ActorSkeleton.GetObject(t.Index);
        if(go == null || (nint)go != t.Address)
            return (Vector3.Zero, 0f);
        return (new Vector3(go->Position.X, go->Position.Y, go->Position.Z), go->Rotation);
    }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    private static List<Vector3> Near(Vector3[] points, Vector3 at, float range)
    {
        var list = new List<Vector3>();
        foreach(var p in points)
        {
            var d = p - at;
            d.Y = 0f;
            if(float.IsFinite(p.X) && d.Length() < range)
                list.Add(p);
        }
        return list;
    }

    private static Vector3 Average(List<Vector3> points)
    {
        var s = Vector3.Zero;
        foreach(var p in points)
            s += p;
        return points.Count > 0 ? s / points.Count : s;
    }

    // ---- The probe, moved by the script (framework thread, before the bone update)

    /// <summary>Called once a frame before the soft bodies run (plugin's framework update): where the probe is now.</summary>
    public static void Update()
    {
        CollisionScenes.Update();
        var t = _test;
        if(t == null)
        {
            if(_probe.Length > 0)
                _probe = [];
            return;
        }
        var (pos, yaw) = Placement(t);
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        var centre = pos + Vector3.Transform(t.CentreLocal, rot);
        var outward = Vector3.Normalize(Vector3.Transform(t.OutLocal, rot));
        var right = Vector3.Normalize(Vector3.Transform(t.RightLocal, rot));
        double s = Now() - t.T0;
        // the probe's tip (its end nearest the body) along Out from the centre, and sideways
        float far = t.RestFront + t.Start, deep = t.RestFront - t.Depth;
        float tipOut, side = 0f;
        float travel = MathF.Max(far - deep, 0.001f) / t.Speed;
        if(!t.Approach)
            travel = 0f;
        string phase;
        switch(t.Mode)
        {
            case "sweep":
            {
                float across = t.Width / t.Speed;
                if(s < travel) { phase = "in"; tipOut = far - (float)s * t.Speed; side = -t.Width * 0.5f; }
                else if(s < travel + across) { phase = "sweep"; tipOut = deep; side = -t.Width * 0.5f + (float)(s - travel) * t.Speed; }
                else if(s < travel * 2 + across) { phase = "out"; tipOut = deep + (float)(s - travel - across) * t.Speed; side = t.Width * 0.5f; }
                else if(s < travel * 2 + across + t.Settle) { phase = "settle"; tipOut = far + 1f; side = t.Width * 0.5f; }
                else { phase = "done"; tipOut = far + 1f; }
                break;
            }
            case "rest":
            {
                deep = t.RestFront - MathF.Min(t.Depth, 0.005f);
                travel = t.Approach ? MathF.Max(far - deep, 0.001f) / t.Speed : 0f;
                goto default;
            }
            default:
            {
                if(s < travel) { phase = "in"; tipOut = far - (float)s * t.Speed; }
                else if(s < travel + t.Hold) { phase = "hold"; tipOut = deep; }
                else if(s < travel * 2 + t.Hold) { phase = "out"; tipOut = deep + (float)(s - travel - t.Hold) * t.Speed; }
                else if(s < travel * 2 + t.Hold + t.Settle) { phase = "settle"; tipOut = far + 1f; }
                else { phase = "done"; tipOut = far + 1f; }
                break;
            }
        }
        t.Phase = phase;
        if(phase == "done" || phase == "settle")
        {
            _probe = [];
            if(phase == "done")
                Finish();
            return;
        }
        // (shaking about its path: in and out, and sideways at another rate)
        float shakeUp = 0f;
        if(t.Tremble > 0f)
        {
            float w = MathF.Tau * t.Frequency * (float)s;
            tipOut += t.Tremble * MathF.Sin(w);
            side += t.Tremble * MathF.Sin(w * 1.31f + 1f);
            shakeUp = t.Tremble * MathF.Sin(w * 0.77f + 2f);
        }
        // the capsule lies along Out: tip end (A) at tipOut, the other end Length further out
        // (sideways: across Out, level where it can be)
        var sideDir = Vector3.Cross(Vector3.UnitY, outward);
        sideDir = sideDir.LengthSquared() > 1e-4f ? Vector3.Normalize(sideDir) : right;
        var a = centre + outward * (tipOut + t.Radius) + sideDir * side + Vector3.Cross(outward, sideDir) * shakeUp;
        var b = a + outward * MathF.Max(t.Length, 0.001f);
        var frame = new Limber.Core.Frame((a + b) * 0.5f, Quaternion.Identity);
        _probe = [new PropWorld(ProbeId, a, b, t.Radius, frame, Limber.Core.Frame.Identity, 1f, true, bones: true, mesh: true)];
        _lastProbe = (a, b, t.Radius, outward, centre, sideDir, phase);
        _probeMoved = _haveProbeAt ? Vector3.Distance(a, _probeAt) : 0f;
        _probeAt = a;
        _haveProbeAt = true;
    }

    private static Vector3 _probeAt;
    private static bool _haveProbeAt;
    private static float _probeMoved;

    private static (Vector3 A, Vector3 B, float R, Vector3 Out, Vector3 Centre, Vector3 Right, string Phase) _lastProbe;

    // ---- Measuring (once a frame, at present)

    private static double _lastClock;

    private sealed record Sample(double T, string Phase, float Penetration, float PushIn, float Dent, float Jitter, float MaxShift, bool NaN, float Ms)
    {
        public float Nipple;        // the nipple bone's shift (this side), m
        public float DentSpeed;     // how fast the surface under the probe moved, m/s
        public float ProbeMoved;    // how far the probe moved this frame, m
        public int SkinPressed;     // skin vertices the colliders pressed (live rig)
        public int SkinInside;      // of them, still inside a collider after
        public float SkinMaxPush;   // the furthest one was pushed (model units)
        public int MeshTouched;     // the live mesh's count
        public float[] Profile = []; // the dent at 0, 1, 2, 3, 4 cm from the probe's line
    }

    private static float _lastDent;

    private static readonly List<Sample> _samples = new();
    private static Dictionary<string, Vector3>? _lastShifts;
    private static bool _shotDeep, _shotSweep;

    /// <summary>The Research page: the probe drawn over the game while a test runs.</summary>
    public static bool ShowProbe = true;
    /// <summary>The Research page: what's running, or the last report.</summary>
    public static string Running => _test is { } t ? $"{t.Name}: {t.Mode} on {t.Part}, {t.Phase}" : CollisionScenes.Running;

    /// <summary>A close-up picture round this spot in the world.</summary>
    /// <summary>The surface a test measures: the breasts' real skin when the soft body on the skin has them (where the
    /// body puts each point, and where it's drawn), else the lattice soft body's own surface points.</summary>
    internal static (Vector3[] AtRest, Vector3[] Now) Surfaces(SoftBody body, nint address)
    {
        // (the part's own points of the soft body on the skin, breasts or butt: the lattice's surface isn't where the skin is)
        int fleshPart = body.Part == RigParts.Breasts ? 0 : body.Part == RigParts.Butt ? 2 : body.Part == RigParts.Testicles ? 4 : body.Part == RigParts.Belly ? 6 : -1;
        if(fleshPart >= 0 && LiveRig.FleshHas(address, fleshPart) && LiveRig.FleshSkin(address) is { } skin && skin.Rest.Length == skin.Now.Length)
        {
            var (rest, now) = skin.Of(fleshPart);
            if(rest.Length >= 8)
                return (rest, now);
        }
        return (body.GrabSurface, body.DebugSurface);
    }

    internal static void ShotAt(string name, Vector3 at)
    {
        _probeAt = at;
        _haveProbeAt = true;
        Shot(name);
    }

    private static void DrawProbe()
    {
        if(!ShowProbe || _probe.Length == 0 || !_haveProbeAt)
            return;
        try
        {
            var (a, b, r, _, _, across, _) = _lastProbe;
            if(!Plugin.GameGui.WorldToScreen(a, out var sa, out bool va) || !va || !Plugin.GameGui.WorldToScreen(b, out var sb, out _)
                || !Plugin.GameGui.WorldToScreen(a + across * r, out var sr, out _))
                return;
            float width = MathF.Max(2f, Vector2.Distance(sa, sr) * 2f);
            var draw = Dalamud.Bindings.ImGui.ImGui.GetBackgroundDrawList();
            draw.AddLine(sa, sb, 0x8040FFFF, width);
            draw.AddCircleFilled(sa, width * 0.5f, 0x8040FFFF);
            draw.AddCircle(sa, width * 0.5f, 0xFF00A0FF, 24, 1.5f);
        }
        catch
        {
        }
    }

    public static void Frame()
    {
        DrawProbe();
        CollisionScenes.Measure();
        var t = _test;
        if(t == null || t.Body == null)
            return;
        try
        {
            Measure(t);
        }
        catch(Exception e)
        {
            Report += "measuring failed: " + e.Message + "\n";
        }
    }

    private static void Measure(Test t)
    {
        var body = t.Body!;
        var (a, b, r, outward, centre, right, phase) = _lastProbe;
        if(string.IsNullOrEmpty(phase))
            return;
        var go = ActorSkeleton.GetObject(t.Index);
        if(go == null || (nint)go != t.Address || go->DrawObject == null)
            return;
        var pos = new Vector3(go->Position.X, go->Position.Y, go->Position.Z);
        var (restAll, nowAll) = Surfaces(body, t.Address);
        var now = Near(nowAll, pos, 0.9f);
        var rest = Near(restAll, pos, 0.9f);
        bool nan = nowAll.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z));
        var shape = new Shape(a, b, r);
        // penetration: how deep any surface point is inside the probe
        float pen = 0f;
        foreach(var p in now)
            pen = MathF.Max(pen, r - shape.Gap(p));
        // the probe's tip past the resting surface, and how far the surface under it was pushed in: the surface right
        // under the probe's axis, blended from the four surface points nearest it sideways (the same points at rest and
        // now: the two lists line up), so a probe between the points still counts
        float tipS = Vector3.Dot(a - centre, outward) - r;
        float restUnder = t.RestFront, nowUnder = t.RestFront;
        if(restAll.Length == nowAll.Length && restAll.Length >= 4)
        {
            var nearest = new List<(float D, int I)>();
            for(int i = 0; i < restAll.Length; i++)
            {
                var d = restAll[i] - a;
                d -= outward * Vector3.Dot(d, outward);
                var flat = restAll[i] - pos;
                flat.Y = 0f;
                if(flat.Length() < 0.9f && Vector3.Dot(restAll[i] - centre, outward) > -0.05f)
                    nearest.Add((d.LengthSquared(), i));
            }
            nearest.Sort((x, y) => x.D.CompareTo(y.D));
            if(nearest.Count >= 3 && nearest[0].D < 0.05f * 0.05f)
            {
                float wsum = 0f, ru = 0f, nu = 0f;
                var under = Vector3.Zero;
                foreach(var (d2, i) in nearest.Take(4))
                {
                    float w = 1f / (d2 + 1e-6f);
                    wsum += w;
                    ru += w * Vector3.Dot(restAll[i] - centre, outward);
                    nu += w * Vector3.Dot(nowAll[i] - centre, outward);
                    under += w * nowAll[i];
                }
                restUnder = ru / wsum;
                nowUnder = nu / wsum;
                // the blended point under the probe: inside it too?
                pen = MathF.Max(pen, r - shape.Gap(under / wsum));
            }
        }
        float pushIn = MathF.Max(0f, restUnder - tipS);
        float dent = MathF.Max(0f, restUnder - nowUnder);
        // the dent's shape: how deep it is at 0, 1, 2, 3 and 4 cm from the probe's line (the surface points in each ring)
        var profile = new float[5];
        if(restAll.Length == nowAll.Length)
        {
            var sum = new float[5];
            var count = new int[5];
            for(int i = 0; i < restAll.Length; i++)
            {
                var d = restAll[i] - a;
                float lateral = (d - outward * Vector3.Dot(d, outward)).Length();
                var flat = restAll[i] - pos;
                flat.Y = 0f;
                int ring = (int)MathF.Round(lateral * 100f);
                if(ring > 4 || flat.Length() >= 0.9f || Vector3.Dot(restAll[i] - centre, outward) < -0.05f)
                    continue;
                sum[ring] += Vector3.Dot(restAll[i] - nowAll[i], outward);
                count[ring]++;
            }
            for(int k = 0; k < 5; k++)
                profile[k] = count[k] > 0 ? sum[k] / count[k] : float.NaN;
        }
        // the part's bones: their offsets from rest (model space), the largest and the change since last frame
        float maxShift = 0f, jitter = 0f, nipple = 0f;
        var shifts = body.Shifts.TryGetValue((nint)go, out var sh) ? sh : null;
        if(shifts != null)
        {
            int n = 0;
            string nippleEnd = t.Side == 0 ? "l_nip" : "r_nip";
            foreach(var (name, v) in shifts)
            {
                if(name.EndsWith(nippleEnd, StringComparison.Ordinal))
                    nipple = v.Length();
                if(!float.IsFinite(v.X))
                    nan = true;
                maxShift = MathF.Max(maxShift, v.Length());
                if(_lastShifts != null && _lastShifts.TryGetValue(name, out var was))
                {
                    jitter += (v - was).Length();
                    n++;
                }
            }
            jitter = n > 0 ? jitter / n : 0f;
            _lastShifts = new Dictionary<string, Vector3>(shifts);
        }
        // (the frame's time, in ms)
        double clock = Now();
        float frameMs = _lastClock > 0 ? (float)((clock - _lastClock) * 1000.0) : 0f;
        _lastClock = clock;
        var press = LiveRig.TakePressStats();
        _samples.Add(new Sample(clock - t.T0, phase, pen, pushIn, dent, jitter, maxShift, nan, frameMs)
        {
            Nipple = nipple,
            DentSpeed = frameMs > 0.5f ? MathF.Abs(dent - _lastDent) / (frameMs * 0.001f) : 0f,
            ProbeMoved = _probeMoved,
            SkinPressed = press.Pressed,
            SkinInside = press.Inside,
            SkinMaxPush = press.MaxPush,
            MeshTouched = LiveSoftBody.LastTouched,
            Profile = profile,
        });
        _lastDent = dent;
        // pictures: at the deepest point, and halfway through a sweep
        if(t.Shots && !_shotDeep && (phase == "hold" || (phase == "sweep" && _samples.Count(s => s.Phase == "sweep") == 1)))
        {
            _shotDeep = true;
            Shot($"{t.Name}_deep");
        }
        if(t.Shots && !_shotSweep && phase == "sweep" && Vector3.Dot(a - centre, right) > 0f)
        {
            _shotSweep = true;
            Shot($"{t.Name}_sweep");
        }
    }

    // The surface's height along Out (from the centre) under the probe: the front-most point within reach of the
    // probe's axis line. (None under it: the fallback.)
    private static float Under(List<Vector3> points, Vector3 centre, Vector3 outward, Vector3 right, Vector3 tip, float reach, float fallback)
    {
        float best = float.NegativeInfinity;
        foreach(var p in points)
        {
            var d = p - tip;
            var lateral = d - outward * Vector3.Dot(d, outward);
            if(lateral.Length() > reach)
                continue;
            best = MathF.Max(best, Vector3.Dot(p - centre, outward));
        }
        return float.IsFinite(best) ? best : fallback;
    }

    private static void Shot(string name)
    {
        var rgba = FrameGrab.Grab(out int w, out int h, out _);
        if(rgba == null || w == 0)
            return;
        int ow = Math.Min(w, 1280), oh = ow * h / w;
        // a close-up round the probe when it's on screen (a third of the picture, enlarged); else the whole picture
        float cx = w * 0.5f, cy = h * 0.5f, cw = w, ch = h;
        try
        {
            if(_haveProbeAt && Plugin.GameGui.WorldToScreen(_probeAt, out var at, out bool inView) && inView)
            {
                var size = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
                if(size.X > 1f && size.Y > 1f)
                {
                    cw = w / 3f;
                    ch = h / 3f;
                    cx = Math.Clamp(at.X / size.X * w, cw * 0.5f, w - cw * 0.5f);
                    cy = Math.Clamp(at.Y / size.Y * h, ch * 0.5f, h - ch * 0.5f);
                }
            }
        }
        catch
        {
        }
        try
        {
            Annotate(rgba, w, h);
        }
        catch
        {
        }
        var rgb = FrameGrab.CropScale(rgba, w, h, cx, cy, cw, ch, ow, oh);
        try
        {
            FrameGrab.SavePng(Path.Combine(ResearchConsole.Folder, name + ".png"), rgb, ow, oh);
        }
        catch
        {
        }
    }

    // ---- The pictures' notes: the test colliders (yellow) and the soft bodies' own surface points (cyan: where the
    // physics thinks the skin is), drawn into the picture itself (Limber's overlays aren't in what's grabbed)

    /// <summary>The lattice soft bodies' surface points drawn into the pictures (off for film strips).</summary>
    public static bool AnnotateDots = true;

    internal static void Annotate(byte[] rgba, int w, int h)
    {
        var size = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
        if(size.X < 1f || size.Y < 1f)
            return;
        float sx = w / size.X, sy = h / size.Y;
        bool At(Vector3 world, out Vector2 pixel)
        {
            pixel = default;
            if(!Plugin.GameGui.WorldToScreen(world, out var s, out bool inView) || !inView)
                return false;
            pixel = new Vector2(s.X * sx, s.Y * sy);
            return true;
        }
        void Dot(Vector2 at, int half, byte r, byte g, byte b)
        {
            int x0 = (int)at.X, y0 = (int)at.Y;
            for(int y = y0 - half; y <= y0 + half; y++)
                for(int x = x0 - half; x <= x0 + half; x++)
                    if(x >= 0 && y >= 0 && x < w && y < h)
                    {
                        int i = (y * w + x) * 4;
                        rgba[i] = r;
                        rgba[i + 1] = g;
                        rgba[i + 2] = b;
                    }
        }
        void Line(Vector2 a, Vector2 b, byte r, byte g, byte bl)
        {
            int n = (int)Math.Clamp(Vector2.Distance(a, b), 1f, 8000f);
            for(int i = 0; i <= n; i++)
                Dot(Vector2.Lerp(a, b, i / (float)n), 1, r, g, bl);
        }
        // the soft bodies' surface, as the physics has it now
        foreach(var (_, body) in Bodies)
            foreach(var p in AnnotateDots ? body.DebugSurface : [])
                if(float.IsFinite(p.X) && At(p, out var px))
                    Dot(px, 2, 0, 255, 255);
        // the colliders
        var props = _probe.Length > 0 ? _probe : CollisionScenes.Props;
        foreach(var p in props)
        {
            var sh = p.Shape;
            if(!sh.Box)
            {
                // a capsule: its two sides and its ends, as seen
                if(!At(sh.A, out var a) || !At(sh.B, out var b))
                    continue;
                var axis = sh.B - sh.A;
                var any = MathF.Abs(Vector3.Dot(Vector3.Normalize(axis.LengthSquared() > 1e-8f ? axis : Vector3.UnitY), Vector3.UnitY)) > 0.9f ? Vector3.UnitX : Vector3.UnitY;
                var u = Vector3.Normalize(Vector3.Cross(axis.LengthSquared() > 1e-8f ? axis : Vector3.UnitY, any));
                var v = Vector3.Normalize(Vector3.Cross(axis.LengthSquared() > 1e-8f ? axis : Vector3.UnitY, u));
                Vector2 last = default;
                for(int end = 0; end < 2; end++)
                {
                    var c = end == 0 ? sh.A : sh.B;
                    bool have = false;
                    for(int k = 0; k <= 24; k++)
                    {
                        float ang = MathF.Tau * k / 24f;
                        if(At(c + (u * MathF.Cos(ang) + v * MathF.Sin(ang)) * sh.R, out var q))
                        {
                            if(have)
                                Line(last, q, 255, 220, 0);
                            last = q;
                            have = true;
                        }
                        else
                            have = false;
                    }
                }
                foreach(var dir in new[] { u, -u, v, -v })
                    if(At(sh.A + dir * sh.R, out var q0) && At(sh.B + dir * sh.R, out var q1))
                        Line(q0, q1, 255, 220, 0);
                continue;
            }
            var half = sh.Half + new Vector3(sh.R);
            var corner = new Vector2[8];
            bool ok = true;
            for(int i = 0; i < 8 && ok; i++)
                ok = At(sh.A + sh.U * ((i & 1) == 0 ? -half.X : half.X) + sh.V * ((i & 2) == 0 ? -half.Y : half.Y) + sh.W * ((i & 4) == 0 ? -half.Z : half.Z), out corner[i]);
            if(!ok)
                continue;
            for(int i = 0; i < 8; i++)
                for(int bit = 1; bit < 8; bit <<= 1)
                    if((i & bit) == 0)
                        Line(corner[i], corner[i | bit], 255, 220, 0);
        }
    }

    // ---- The report

    private static void Finish()
    {
        var t = _test;
        _test = null;
        _probe = [];
        if(t == null)
            return;
        var sb = new StringBuilder();
        sb.Append($"== lab {t.Name}: {t.Mode} on {t.Part}{(t.Part is "breasts" or "butt" ? t.Side == 0 ? " (left)" : " (right)" : "")} of #{t.Index}, probe r {t.Radius * 100:0.0} cm, depth {t.Depth * 100:0.0} cm, speed {t.Speed * 100:0} cm/s{(t.Tremble > 0f ? $", shaking {t.Tremble * 1000:0.#} mm at {t.Frequency:0.#} Hz" : "")}{(t.Dir.Length > 0 ? $", from {t.Dir}" : "")}{(t.Offset != Vector3.Zero ? $", aimed ({t.Offset.X * 100:0.#} {t.Offset.Y * 100:0.#} {t.Offset.Z * 100:0.#}) cm off the middle" : "")}, {_samples.Count} frames\n");
        string Mm(float m) => (m * 1000f).ToString("0.0", CultureInfo.InvariantCulture) + " mm";
        foreach(var phase in new[] { "in", "hold", "sweep", "out", "settle" })
        {
            var ps = _samples.Where(s => s.Phase == phase).ToList();
            if(ps.Count == 0)
                continue;
            sb.Append($"  {phase,-6} {ps.Count,4} frames: penetration max {Mm(ps.Max(s => s.Penetration))} avg {Mm(ps.Average(s => s.Penetration))}; "
                      + $"pushed in max {Mm(ps.Max(s => s.PushIn))}, dent max {Mm(ps.Max(s => s.Dent))}; jitter avg {Mm(ps.Average(s => s.Jitter))}/frame max {Mm(ps.Max(s => s.Jitter))}; "
                      + $"bone shift max {Mm(ps.Max(s => s.MaxShift))}; frame {ps.Average(s => s.Ms):0.0} ms\n");
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"         nipple shift max {Mm(ps.Max(s => s.Nipple))}; surface speed max {ps.Max(s => s.DentSpeed) * 100:0.0} cm/s; probe moving {Mm(ps.Average(s => s.ProbeMoved))}/frame; "
                + $"skin: {ps.Average(s => s.SkinPressed):0} vertices pressed (max {ps.Max(s => s.SkinPressed)}), up to {ps.Max(s => s.SkinInside)} left inside a collider, pushed up to {ps.Max(s => s.SkinMaxPush) * 1000:0.0} mm; live mesh touched {ps.Max(s => s.MeshTouched)}\n"));
        }
        // the dent's shape at its deepest
        var deepest = _samples.Where(s => s.Profile.Length == 5).OrderByDescending(s => s.Dent).FirstOrDefault();
        if(deepest != null && deepest.Dent > 0.001f)
            sb.Append("  dent's shape at its deepest (mm, at 0 / 1 / 2 / 3 / 4 cm from the probe's line): "
                + string.Join(" / ", deepest.Profile.Select(v => float.IsNaN(v) ? "-" : (v * 1000f).ToString("0.0", CultureInfo.InvariantCulture))) + "\n");
        // how quickly the surface answers: from the first touch to 90% of the dent it ends up with
        var firstTouch = _samples.FirstOrDefault(s => s.PushIn > 0.002f);
        var holding = _samples.Where(s => s.Phase == "hold").ToList();
        if(firstTouch != null && holding.Count > 5)
        {
            float final = holding.Skip(holding.Count / 2).Average(s => s.Dent);
            var reached = _samples.FirstOrDefault(s => s.T >= firstTouch.T && s.Dent >= final * 0.9f);
            if(final > 0.002f && reached != null)
                sb.Append(string.Create(CultureInfo.InvariantCulture, $"  the surface took {(reached.T - firstTouch.T) * 1000:0} ms from the first touch to 90% of its dent ({Mm(final)})\n"));
        }
        // verdicts
        var touching = _samples.Where(s => s.PushIn > 0.002f).ToList();
        var verdicts = new List<string>();
        if(_samples.Any(s => s.NaN))
            verdicts.Add("EXPLODED: NaN in the soft body");
        if(_samples.Count > 0 && _samples.Max(s => s.MaxShift) > 0.08f)
            verdicts.Add($"EXPLODED: a bone moved {Mm(_samples.Max(s => s.MaxShift))} off rest");
        if(touching.Count > 0)
        {
            float ratio = touching.Average(s => s.Dent / MathF.Max(s.PushIn, 1e-4f));
            if(ratio < 0.5f)
                verdicts.Add($"PASSES THROUGH: the surface gave {ratio * 100:0}% of how far the probe went in");
            float pen = touching.Max(s => s.Penetration);
            if(pen > 0.005f)
                verdicts.Add($"SINKS IN: surface up to {Mm(pen)} inside the probe");
        }
        else
            verdicts.Add("never touched (the probe didn't reach the surface: check depth / the part's placement)");
        var held = _samples.Where(s => s.Phase is "hold" or "rest").Skip(20).ToList();
        if(held.Count > 10 && t.Tremble <= 0f && held.Average(s => s.Jitter) > 0.0003f)
            verdicts.Add($"JITTERS: bones move {Mm(held.Average(s => s.Jitter))}/frame while the probe is still");
        // (a shaking probe: the bones may follow it, not more than it moves itself)
        if(held.Count > 10 && t.Tremble > 0f && held.Average(s => s.Jitter) > held.Average(s => s.ProbeMoved) * 1.5f + 0.0002f)
            verdicts.Add($"JITTERS: bones move {Mm(held.Average(s => s.Jitter))}/frame (max {Mm(held.Max(s => s.Jitter))}) for a probe shaking {Mm(held.Average(s => s.ProbeMoved))}/frame");
        if(t.NippleStays && _samples.Count > 0 && _samples.Max(s => s.Nipple) > 0.002f)
            verdicts.Add($"NIPPLE MOVES: {Mm(_samples.Max(s => s.Nipple))} with the probe away from it");
        if(_samples.Any(s => s.SkinInside > 0))
            verdicts.Add($"SKIN INSIDE: up to {_samples.Max(s => s.SkinInside)} skin vertices left inside a collider");
        if(!t.Approach && firstTouch != null && _samples.Where(s => s.T >= firstTouch.T).Take(3).Any(s => s.Dent > 0.005f && s.Dent >= s.PushIn * 0.7f))
            verdicts.Add("INSTANT: the surface jumped out of the probe within 3 frames (not eased)");
        var settle = _samples.Where(s => s.Phase == "settle").ToList();
        if(settle.Count > 0)
        {
            var calm = settle.FirstOrDefault(s => s.MaxShift < 0.003f && s.Jitter < 0.0003f);
            double start = settle[0].T;
            if(calm == null)
                verdicts.Add($"DOESN'T SETTLE: still {Mm(settle[^1].MaxShift)} off rest after {t.Settle:0.0} s");
            else
                sb.Append($"  settled after {(calm.T - start):0.00} s\n");
        }
        sb.Append(verdicts.Count == 0 ? "  verdict: OK\n" : "  verdict: " + string.Join("; ", verdicts) + "\n");
        // the per-frame record
        try
        {
            var csv = new StringBuilder("t,phase,penetration_mm,pushin_mm,dent_mm,jitter_mm,maxshift_mm,nan,ms,nipple_mm,dentspeed_cms,probemoved_mm,skinpressed,skininside,skinmaxpush_mm\n");
            foreach(var s in _samples)
                csv.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{s.T:0.000},{s.Phase},{s.Penetration * 1000:0.00},{s.PushIn * 1000:0.00},{s.Dent * 1000:0.00},{s.Jitter * 1000:0.000},{s.MaxShift * 1000:0.00},{(s.NaN ? 1 : 0)},{s.Ms:0.00},{s.Nipple * 1000:0.00},{s.DentSpeed * 100:0.0},{s.ProbeMoved * 1000:0.00},{s.SkinPressed},{s.SkinInside},{s.SkinMaxPush * 1000:0.00}\n"));
            File.WriteAllText(Path.Combine(ResearchConsole.Folder, $"lab_{t.Name}.csv"), csv.ToString());
            sb.Append($"  frames: lab_{t.Name}.csv{(t.Shots ? $", pictures: {t.Name}_deep.png" + (t.Mode == "sweep" ? $", {t.Name}_sweep.png" : "") : "")}\n");
        }
        catch
        {
        }
        Report = sb.ToString();
        Done = true;
    }

    /// <summary>Stops a running test (no report).</summary>
    public static void Stop()
    {
        _test = null;
        _probe = [];
        CollisionScenes.Stop();
        Done = true;
    }

    // ---- Settings from the console: "cfg get Path.To.Thing", "cfg set Path.To.Thing value", "cfg dump Path"

    public static string Config(string verb, string path, string value)
    {
        object? root = LiveCharacters.Config;
        if(root == null)
            return "no settings";
        object? owner = null;
        PropertyInfo? prop = null;
        object? at = root;
        foreach(var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if(at == null)
                return $"{path}: nothing at {part}";
            if(at is System.Collections.IList list && int.TryParse(part, out int ix))
            {
                if(ix < 0 || ix >= list.Count)
                    return $"{path}: no item {ix}";
                owner = null;
                prop = null;
                at = list[ix];
                continue;
            }
            var p = at.GetType().GetProperty(part, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if(p == null)
                return $"{path}: {at.GetType().Name} has no {part} (has: {string.Join(", ", at.GetType().GetProperties().Select(x => x.Name))})";
            owner = at;
            prop = p;
            at = p.GetValue(at);
        }
        switch(verb)
        {
            case "get":
                return $"{path} = {Show(at)}";
            case "dump":
                try
                {
                    var json = Newtonsoft.Json.JsonConvert.SerializeObject(at, Newtonsoft.Json.Formatting.Indented);
                    return json.Length > 6000 ? json[..6000] + "\n..." : json;
                }
                catch(Exception e)
                {
                    return "couldn't show it: " + e.Message;
                }
            case "set":
                if(owner == null || prop == null || !prop.CanWrite)
                    return $"{path} can't be set";
                object? v;
                var type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if(type == typeof(float))
                    v = float.Parse(value, CultureInfo.InvariantCulture);
                else if(type == typeof(double))
                    v = double.Parse(value, CultureInfo.InvariantCulture);
                else if(type == typeof(int))
                    v = int.Parse(value, CultureInfo.InvariantCulture);
                else if(type == typeof(bool))
                    v = value is "1" or "true" or "on";
                else if(type == typeof(string))
                    v = value;
                else if(type.IsEnum)
                    v = Enum.Parse(type, value, true);
                else
                    return $"{path}: can't set a {type.Name}";
                var before = prop.GetValue(owner);
                prop.SetValue(owner, v);
                return $"{path}: {Show(before)} -> {Show(v)}";
            default:
                return "cfg get|set|dump PATH [VALUE]";
        }
    }

    private static string Show(object? o) => o switch
    {
        null => "null",
        float f => f.ToString("0.####", CultureInfo.InvariantCulture),
        string s => s,
        System.Collections.IEnumerable e when o is not string => $"[{string.Join(", ", e.Cast<object?>().Take(12).Select(Show))}]",
        _ => o.ToString() ?? "",
    };
}
