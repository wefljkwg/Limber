using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Limber.BodyRig;
using Limber.Core;

namespace Limber.Gpu;

/// <summary>
/// Physics tests of whole situations (the collision lab's pokes test one finger): test colliders arranged about both
/// breasts (or the butt) and moved in steps by a script, with what the soft part does measured at each step.
///
///   shelf    a flat board under the part, raised step by step (resting on a table, an arm, a hand from below)
///   weight   a flat board on top of it, lowered step by step (something lying on it)
///   squeeze  two boards from the outer sides, pressed toward the middle step by step (squished together)
///   between  a rod standing between the two sides, sliding up and down (with squeeze=N: the sides pressed onto it)
///
/// Console: "lab shelf depth=4 step=1 hold=1.2", "lab squeeze depth=4", "lab between radius=2 stroke=5 squeeze=2" (cm).
/// At each step: how far the colliders are in, the deepest any surface point sits inside one, how far each side was
/// lifted / pushed forward / pushed outward, the gap left between the two sides and whether one crossed the middle,
/// the bones' jitter, the nipples' shift, and what happened to the skin.
/// </summary>
public static unsafe class CollisionScenes
{
    private sealed class Scene
    {
        public string Kind = "shelf", Name = "", Part = "breasts";
        public float Depth = 0.04f, Step = 0.01f, Hold = 1.2f, Radius = 0.02f, Length = 0.16f, Stroke = 0.05f, Frequency = 1f, Squeeze, Table = -1f;
        public bool Shots = true;
        public SoftBody? Body;
        public nint Address;
        public ushort Index;
        public double T0;
        // the part at rest, in the character's frame (right, up, forward from where it stands)
        public float Bottom, Top, Front, Back, OuterLeft, OuterRight, Middle, RestGap;
        public int Steps;
        public int StepNow = -1;
        public string Phase = "";
        public float Amount;
    }

    private sealed record Sample(int Step, string Phase, float Amount, float Penetration, float LiftL, float LiftR, float ForwardL, float ForwardR,
        float OutL, float OutR, float Gap, int Crossed, float Jitter, float MaxShift, float NippleL, float NippleR, int SkinPressed, int SkinInside, float SkinMaxPush, bool NaN);

    private static Scene? _scene;
    private static readonly List<Sample> Samples = new();
    private static Dictionary<string, Vector3>? _lastShifts;
    private static volatile PropWorld[] _props = [];
    private static readonly HashSet<int> Shot = new();
    private static readonly Guid[] Ids = [new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab01"), new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab02"), new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab03"),
        new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab04"), new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab05"), new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab06"), new("6c1b0b5e-9f3a-4c41-9b1e-1ab0c011ab07")];

    public static bool Is(string kind) => kind is "shelf" or "weight" or "squeeze" or "between" or "drop" or "assisted";
    public static PropWorld[] Props => _props;
    public static string Running => _scene is { } s ? $"{s.Name}: {s.Kind}, step {s.StepNow + 1} of {s.Steps} ({s.Phase})" : "";

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    private static bool Where(Scene s, out Vector3 pos, out Vector3 right, out Vector3 fwd)
    {
        pos = right = fwd = default;
        var go = ActorSkeleton.GetObject(s.Index);
        if(go == null || (nint)go != s.Address || go->DrawObject == null)
            return false;
        pos = new Vector3(go->Position.X, go->Position.Y, go->Position.Z);
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, go->Rotation);
        fwd = Vector3.Transform(Vector3.UnitZ, rot);
        right = Vector3.Transform(-Vector3.UnitX, rot);
        return true;
    }

    /// <summary>Console: "lab shelf|weight|squeeze|between ..." (cm). Returns an error or "".</summary>
    public static string Start(string[] args)
    {
        var s = new Scene { Kind = args[0] };
        s.Name = s.Kind;
        foreach(var a in args.Skip(1))
        {
            int eq = a.IndexOf('=');
            if(eq < 0)
                continue;
            string k = a[..eq].ToLowerInvariant(), v = a[(eq + 1)..];
            float F() => float.Parse(v, CultureInfo.InvariantCulture);
            switch(k)
            {
                case "name": s.Name = v; break;
                case "part": s.Part = v.ToLowerInvariant(); break;
                case "depth": s.Depth = F() * 0.01f; break;
                case "step": s.Step = MathF.Max(F() * 0.01f, 0.002f); break;
                case "hold": s.Hold = MathF.Max(F(), 0.3f); break;
                case "radius": s.Radius = F() * 0.01f; break;
                case "length": s.Length = F() * 0.01f; break;
                case "stroke": s.Stroke = F() * 0.01f; break;
                case "freq": s.Frequency = MathF.Max(F(), 0.05f); break;
                case "squeeze": s.Squeeze = F() * 0.01f; break;
                case "table": s.Table = F() * 0.01f; break;
                case "shots": s.Shots = v != "0"; break;
                default: return $"unknown setting {k}";
            }
        }
        var body = CollisionLab.Bodies.FirstOrDefault(b => b.Name.StartsWith(s.Part, StringComparison.OrdinalIgnoreCase)).Body;
        if(body == null)
            return $"no soft body called {s.Part}";
        s.Body = body;
        var simulated = body.Shifts.Keys.ToList();
        for(ushort i = 0; i < 440 && s.Address == 0; i++)
        {
            var go = ActorSkeleton.GetObject(i);
            if(go != null && go->DrawObject != null && simulated.Contains((nint)go))
            {
                s.Address = (nint)go;
                s.Index = i;
            }
        }
        if(s.Address == 0)
            return $"the {s.Part} soft body isn't simulating anyone right now (is Body physics on, and the part rigged?)";
        if(!Where(s, out var pos, out var right, out var fwd))
            return "the character went away";
        var rest = CollisionLab.Surfaces(body, s.Address).AtRest.Where(p => float.IsFinite(p.X) && Flat(p - pos) < 0.9f).ToList();
        if(rest.Count < 8)
            return $"too few surface points for {s.Part} near the character ({rest.Count})";
        s.Middle = rest.Average(p => Vector3.Dot(p - pos, right));
        var left = rest.Where(p => Vector3.Dot(p - pos, right) < s.Middle).ToList();
        var rightSide = rest.Where(p => Vector3.Dot(p - pos, right) >= s.Middle).ToList();
        if(left.Count < 4 || rightSide.Count < 4)
            return "couldn't tell the part's two sides apart";
        s.Bottom = rest.Min(p => p.Y - pos.Y);
        s.Top = rest.Max(p => p.Y - pos.Y);
        s.Front = rest.Max(p => Vector3.Dot(p - pos, fwd));
        s.Back = rest.Min(p => Vector3.Dot(p - pos, fwd));
        s.OuterLeft = rest.Min(p => Vector3.Dot(p - pos, right));
        s.OuterRight = rest.Max(p => Vector3.Dot(p - pos, right));
        s.RestGap = Gap(left, rightSide);
        s.Steps = s.Kind is "between" or "assisted" ? 1 : Math.Clamp((int)MathF.Ceiling(s.Depth / s.Step), 1, 12);
        s.T0 = Now();
        Samples.Clear();
        Shot.Clear();
        _lastShifts = null;
        LiveRig.TakePressStats();
        _scene = s;
        return "";
    }

    private static float Flat(Vector3 v)
    {
        v.Y = 0f;
        return v.Length();
    }

    private static float Gap(List<Vector3> a, List<Vector3> b)
    {
        float best = float.MaxValue;
        foreach(var p in a)
            foreach(var q in b)
                best = MathF.Min(best, Vector3.DistanceSquared(p, q));
        return best < float.MaxValue ? MathF.Sqrt(best) : 0f;
    }

    private const float Move = 0.45f, Approach = 0.03f;

    /// <summary>Framework thread, before the soft bodies run: where the colliders are now.</summary>
    public static void Update()
    {
        var s = _scene;
        if(s == null)
        {
            if(_props.Length > 0)
                _props = [];
            return;
        }
        if(!Where(s, out var pos, out var right, out var fwd))
        {
            Stop("the character went away");
            return;
        }
        double t = Now() - s.T0;
        // step by step: each a short move, then held; then back out and a second to settle
        double per = Move + s.Hold;
        double total = s.Steps * per;
        float amount;
        if(t < total)
        {
            int step = (int)(t / per);
            double within = t - step * per;
            float from = step == 0 ? -Approach : Target(s, step - 1), to = Target(s, step);
            float f = (float)Math.Clamp(within / Move, 0, 1);
            f = f * f * (3f - 2f * f);
            amount = from + (to - from) * f;
            s.StepNow = step;
            s.Phase = within < Move ? "move" : "hold";
        }
        else if(s.Kind == "drop" && t < total + 2.6)
        {
            // (let go all at once: what lifted them is gone, and they fall, onto the table if there is one)
            amount = Target(s, s.Steps - 1);
            s.Phase = "fall";
        }
        else if(s.Kind != "drop" && t < total + 0.6)
        {
            float f = (float)((t - total) / 0.6);
            amount = Target(s, s.Steps - 1) + (-Approach - Target(s, s.Steps - 1)) * f;
            s.Phase = "out";
        }
        else if(t < total + (s.Kind == "drop" ? 3.0 : 1.6))
        {
            s.Phase = "settle";
            _props = [];
            return;
        }
        else
        {
            Finish();
            return;
        }
        s.Amount = amount;
        var rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(fwd.X, fwd.Z));
        var up = Vector3.UnitY;
        Vector3 At(float r, float u, float f) => pos + right * r + up * u + fwd * f;
        float midDepth = (s.Front + s.Back) * 0.5f, width = s.OuterRight - s.OuterLeft, height = s.Top - s.Bottom;
        var list = new List<PropWorld>();
        PropWorld Board(int id, Vector3 centre, Vector3 size)
            => new(Ids[id], centre, centre, 0f, new Limber.Core.Frame(centre, rot), Limber.Core.Frame.Identity, 1f, true, bones: true, mesh: true, box: size);
        void Sides(float inBy)
        {
            const float thick = 0.02f;
            var size = new Vector3(thick, height + 0.06f, (s.Front - s.Back) + 0.06f);
            list.Add(Board(1, At(s.OuterLeft + inBy - thick * 0.5f, (s.Top + s.Bottom) * 0.5f, midDepth), size));
            list.Add(Board(2, At(s.OuterRight - inBy + thick * 0.5f, (s.Top + s.Bottom) * 0.5f, midDepth), size));
        }
        switch(s.Kind)
        {
            case "shelf":
                list.Add(Board(0, At(s.Middle, s.Bottom + amount - 0.01f, midDepth + 0.02f), new Vector3(width + 0.12f, 0.02f, (s.Front - s.Back) + 0.10f)));
                break;
            case "weight":
                list.Add(Board(0, At(s.Middle, s.Top - amount + 0.01f, midDepth + 0.02f), new Vector3(width + 0.12f, 0.02f, (s.Front - s.Back) + 0.10f)));
                break;
            case "squeeze":
                Sides(amount);
                break;
            case "assisted":
            {
                // The reference clip "Assisted Drop", marked by hand from its frames (one cycle 1.67 s): two cupped
                // hands (a board at the side, one under) hold the breasts from the outside and below; for the first
                // half they rest; then they lift (0.4 s) by Depth, squeezing in 3 cm; then they're pulled out and down
                // (0.2 s) and the breasts fall onto the lap (a board 4 cm under where they hang) with the shaft
                // (Radius) standing between them.
                float cycle = 1f / MathF.Max(s.Frequency, 0.05f);
                // (the lap and the hands come up under the breasts from below them over the first second, and the cycles
                // start then: put at once where they belong, 6 cm up inside the hanging breasts, the boards cut through
                // them, the bottom of each breast was left hanging under the lap for the whole test and the hands
                // lifted from inside the flesh)
                const float Enter = 1.2f;
                float come = Math.Clamp((float)t / Enter, 0f, 1f);
                come = come * come * (3f - 2f * come);
                float p = (float)(Math.Max(t - Enter, 0.0) % cycle) / cycle;
                static float Ease(float x) { x = Math.Clamp(x, 0f, 1f); return x * x * (3f - 2f * x); }
                float lift = p < 0.51f ? 0f : p < 0.76f ? Ease((p - 0.51f) / 0.25f) : p < 0.80f ? 1f : p < 0.92f ? 1f - Ease((p - 0.80f) / 0.12f) : 0f;
                float away = p < 0.79f ? 0f : p < 0.86f ? Ease((p - 0.79f) / 0.07f) : p < 0.92f ? 1f : 1f - Ease((p - 0.92f) / 0.08f);
                float inBy = 0.02f + 0.03f * lift - 0.06f * away;
                // (let go, the hands drop away under the breasts faster than they fall, and wait below the top of the lap:
                // they come back up under the breasts from there. Taken away and put back, they turned up inside the
                // flesh lying on the lap and pushed it down into it.)
                float raise = s.Depth * lift * (1f - away) - 0.06f * away;
                // (under the breast's weight: the fingertips a few centimetres short of its tip. Set from the middle of all
                // its skin, which reaches back round the side of the chest, the hands were under its back half only and
                // the front half hung over the fingers.)
                float depthAt = s.Front - 0.11f;
                // (the lap: in the clip the breasts lie on it, spread; "table" is how far up into where they hang it is)
                float lap = s.Bottom - 0.04f + ((s.Table >= 0f ? s.Table : 0.06f) + 0.04f) * come;
                for(int hand = 0; hand < 2; hand++)
                {
                    float sign = hand == 0 ? 1f : -1f;
                    float outer = hand == 0 ? s.OuterLeft : s.OuterRight;
                    // (the palm against the side, the fingers under)
                    list.Add(Board(hand * 2, At(outer + sign * (inBy - 0.015f), lap + 0.085f + raise, depthAt), new Vector3(0.03f, 0.14f, 0.16f)));
                                            // (its top just proud of the lap, so the breast lying there lies on the hand too and the hand comes in under
                        // it; a hand put at once inside the flesh pushed it aside and came up through it)
                        list.Add(Board(hand * 2 + 1, At(outer + sign * (inBy + 0.05f), lap + 0.005f - 0.02f + raise, depthAt), new Vector3(0.11f, 0.04f, 0.14f)));
                }
                list.Add(Board(4, At(s.Middle, lap - 0.01f, midDepth + 0.02f), new Vector3(width + 0.3f, 0.02f, (s.Front - s.Back) + 0.3f)));
                if(s.Radius > 0.001f)
                {
                    float f2 = s.Back + (s.Front - s.Back) * 0.45f;
                    var foot = At((s.OuterLeft + s.OuterRight) * 0.5f, lap, f2);
                    var tip = foot + up * (s.Length > 0.02f ? s.Length : 0.22f);
                    list.Add(new PropWorld(Ids[5], foot, tip, s.Radius, new Limber.Core.Frame((foot + tip) * 0.5f, Quaternion.Identity), Limber.Core.Frame.Identity, 1f, true, bones: true, mesh: true));
                }
                break;
            }
            case "drop":
            {
                // something big lying across under both sides, lifting them; then gone at once. A table under them if asked.
                if(s.Phase != "fall")
                {
                    float dropR = MathF.Max(s.Radius, 0.01f);
                    var dropC = At((s.OuterLeft + s.OuterRight) * 0.5f, s.Bottom + amount - dropR, midDepth + 0.02f);
                    var dropHalf = right * (width * 0.5f + 0.04f);
                    list.Add(new PropWorld(Ids[0], dropC - dropHalf, dropC + dropHalf, dropR, new Limber.Core.Frame(dropC, Quaternion.Identity), Limber.Core.Frame.Identity, 1f, true, bones: true, mesh: true));
                }
                if(s.Table >= 0f)
                    list.Add(Board(1, At(s.Middle, s.Bottom - s.Table - 0.01f, midDepth + 0.02f), new Vector3(width + 0.2f, 0.02f, (s.Front - s.Back) + 0.2f)));
                break;
            }
            default: // between
            {
                // a rod standing in the cleft (a little in front of where the two sides meet the chest), sliding up
                // and down its own length; the sides pressed onto it if asked
                float slide = s.Stroke * 0.5f * MathF.Sin(MathF.Tau * s.Frequency * (float)t);
                float f = s.Back + (s.Front - s.Back) * 0.45f;
                // (it comes up into the cleft from below over the first second and a half: put there all at once it was
                // a test of something else, a collider turning up inside the flesh)
                float enter = Math.Clamp((float)t / 1.5f, 0f, 1f);
                enter = enter * enter * (3f - 2f * enter);
                // (halfway between the two outer edges: the average of the points is off to whichever side has more of them)
                var a = At((s.OuterLeft + s.OuterRight) * 0.5f, s.Bottom - 0.03f + slide - MathF.Max(s.Length, 0.02f) * (1f - enter), f);
                var b = a + up * MathF.Max(s.Length, 0.02f);
                list.Add(new PropWorld(Ids[0], a, b, s.Radius, new Limber.Core.Frame((a + b) * 0.5f, Quaternion.Identity), Limber.Core.Frame.Identity, 1f, true, bones: true, mesh: true));
                if(s.Squeeze > 0f)
                    Sides(MathF.Min(amount + Approach, s.Squeeze + Approach) - Approach);
                break;
            }
        }
        _props = list.ToArray();
    }

    private static float Target(Scene s, int step) => s.Kind == "between" ? MathF.Max(s.Squeeze, 0f) : MathF.Min((step + 1) * s.Step, s.Depth);

    /// <summary>Once a frame, at present: the measuring (and the colliders drawn).</summary>
    public static void Measure()
    {
        Draw();
        var s = _scene;
        if(s?.Body == null || s.StepNow < 0 || s.Phase is "" or "settle")
            return;
        try
        {
            if(!Where(s, out var pos, out var right, out var fwd))
                return;
            var body = s.Body;
            var (restAll, nowAll) = CollisionLab.Surfaces(body, s.Address);
            if(restAll.Length != nowAll.Length || restAll.Length < 8)
                return;
            var props = _props;
            float pen = 0f;
            var liftL = 0f;
            var liftR = 0f;
            float fwdL = 0f, fwdR = 0f, outL = 0f, outR = 0f;
            int nL = 0, nR = 0, crossed = 0;
            bool nan = false;
            var nowL = new List<Vector3>();
            var nowR = new List<Vector3>();
            for(int i = 0; i < restAll.Length; i++)
            {
                var r = restAll[i];
                var n = nowAll[i];
                if(!float.IsFinite(r.X) || Flat(r - pos) >= 0.9f)
                    continue;
                if(!float.IsFinite(n.X) || !float.IsFinite(n.Y) || !float.IsFinite(n.Z))
                {
                    nan = true;
                    continue;
                }
                foreach(var p in props)
                    pen = MathF.Max(pen, p.Shape.R - p.Shape.Gap(n));
                bool isLeft = Vector3.Dot(r - pos, right) < s.Middle;
                var d = n - r;
                float side = Vector3.Dot(n - pos, right) - s.Middle;
                if(isLeft)
                {
                    nL++;
                    liftL += d.Y;
                    fwdL += Vector3.Dot(d, fwd);
                    outL -= Vector3.Dot(d, right);
                    nowL.Add(n);
                    if(side > 0.003f)
                        crossed++;
                }
                else
                {
                    nR++;
                    liftR += d.Y;
                    fwdR += Vector3.Dot(d, fwd);
                    outR += Vector3.Dot(d, right);
                    nowR.Add(n);
                    if(side < -0.003f)
                        crossed++;
                }
            }
            if(nL == 0 || nR == 0)
                return;
            float maxShift = 0f, jitter = 0f, nipL = 0f, nipR = 0f;
            if(body.Shifts.TryGetValue(s.Address, out var shifts))
            {
                int n = 0;
                foreach(var (name, v) in shifts)
                {
                    if(!float.IsFinite(v.X))
                        nan = true;
                    maxShift = MathF.Max(maxShift, v.Length());
                    if(name.EndsWith("l_nip", StringComparison.Ordinal))
                        nipL = v.Length();
                    else if(name.EndsWith("r_nip", StringComparison.Ordinal))
                        nipR = v.Length();
                    if(_lastShifts != null && _lastShifts.TryGetValue(name, out var was))
                    {
                        jitter += (v - was).Length();
                        n++;
                    }
                }
                jitter = n > 0 ? jitter / n : 0f;
                _lastShifts = new Dictionary<string, Vector3>(shifts);
            }
            var press = LiveRig.TakePressStats();
            Samples.Add(new Sample(s.StepNow, s.Phase, s.Amount, MathF.Max(pen, 0f), liftL / nL, liftR / nR, fwdL / nL, fwdR / nR, outL / nL, outR / nR,
                Gap(nowL, nowR), crossed, jitter, maxShift, nipL, nipR, press.Pressed, press.Inside, press.MaxPush, nan));
            // a close-up at the middle of each step's hold (the first few steps and the last)
            if(s.Shots && s.Phase == "hold" && !Shot.Contains(s.StepNow) && (s.StepNow < 2 || s.StepNow == s.Steps - 1)
                && Samples.Count(x => x.Step == s.StepNow && x.Phase == "hold") > 20)
            {
                Shot.Add(s.StepNow);
                CollisionLab.ShotAt($"{s.Name}_step{s.StepNow + 1}", pos + right * s.Middle + Vector3.UnitY * (s.Top + s.Bottom) * 0.5f + fwd * s.Front);
            }
        }
        catch(Exception e)
        {
            CollisionLab.Report += "measuring failed: " + e.Message + "\n";
        }
    }

    private static void Draw()
    {
        if(!CollisionLab.ShowProbe)
            return;
        try
        {
            var draw = Dalamud.Bindings.ImGui.ImGui.GetBackgroundDrawList();
            foreach(var p in _props)
            {
                if(!p.IsBox)
                {
                    if(Plugin.GameGui.WorldToScreen(p.A, out var a, out bool va) && va && Plugin.GameGui.WorldToScreen(p.B, out var b, out _)
                        && Plugin.GameGui.WorldToScreen(p.A + Vector3.UnitX * p.Radius, out var r, out _))
                        draw.AddLine(a, b, 0x8040FFFF, MathF.Max(2f, Vector2.Distance(a, r) * 2f));
                    continue;
                }
                // a board: its twelve edges
                var sh = p.Shape;
                var half = sh.Half + new Vector3(sh.R);
                Span<Vector2> c = stackalloc Vector2[8];
                bool ok = true;
                for(int i = 0; i < 8 && ok; i++)
                {
                    var w = sh.A + sh.U * ((i & 1) == 0 ? -half.X : half.X) + sh.V * ((i & 2) == 0 ? -half.Y : half.Y) + sh.W * ((i & 4) == 0 ? -half.Z : half.Z);
                    ok = Plugin.GameGui.WorldToScreen(w, out c[i], out bool v) && v;
                }
                if(!ok)
                    continue;
                for(int i = 0; i < 8; i++)
                    for(int bit = 1; bit < 8; bit <<= 1)
                        if((i & bit) == 0)
                            draw.AddLine(c[i], c[i | bit], 0xC040FFFF, 2f);
            }
        }
        catch
        {
        }
    }

    private static void Stop(string why)
    {
        _scene = null;
        _props = [];
        CollisionLab.Report = "  " + why + "\n";
        CollisionLab.Done = true;
    }

    public static void Stop()
    {
        _scene = null;
        _props = [];
    }

    private static void Finish()
    {
        var s = _scene;
        _scene = null;
        _props = [];
        if(s == null)
            return;
        string Mm(float m) => (m * 1000f).ToString("0.0", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append(string.Create(CultureInfo.InvariantCulture,
            $"== lab {s.Name}: {s.Kind} on {s.Part} of #{s.Index}; at rest {(s.OuterRight - s.OuterLeft) * 100:0.0} cm wide, {(s.Top - s.Bottom) * 100:0.0} cm tall, {(s.Front - s.Back) * 100:0.0} cm deep, {Mm(s.RestGap)} mm between the two sides; {Samples.Count} frames\n"));
        sb.Append("  (mm) step: in by | deepest inside a collider | lifted L R | forward L R | outward L R | gap between sides | points across the middle | jitter per frame avg max | bone shift max | nipple L R | skin pressed, left inside\n");
        var verdicts = new List<string>();
        for(int step = 0; step < s.Steps; step++)
        {
            var hold = Samples.Where(x => x.Step == step && x.Phase == "hold").ToList();
            hold = hold.Skip(hold.Count * 2 / 5).ToList();
            if(hold.Count == 0)
                continue;
            sb.Append(string.Create(CultureInfo.InvariantCulture,
                $"  {step + 1,2}: {Mm(hold.Average(x => x.Amount)),5} | {Mm(hold.Max(x => x.Penetration)),5} | {Mm(hold.Average(x => x.LiftL)),5} {Mm(hold.Average(x => x.LiftR)),5} | {Mm(hold.Average(x => x.ForwardL)),5} {Mm(hold.Average(x => x.ForwardR)),5} | "
                + $"{Mm(hold.Average(x => x.OutL)),5} {Mm(hold.Average(x => x.OutR)),5} | {Mm(hold.Average(x => x.Gap)),5} | {hold.Max(x => x.Crossed),3} | {Mm(hold.Average(x => x.Jitter)),4} {Mm(hold.Max(x => x.Jitter)),4} | {Mm(hold.Max(x => x.MaxShift)),5} | "
                + $"{Mm(hold.Max(x => x.NippleL)),5} {Mm(hold.Max(x => x.NippleR)),5} | {hold.Average(x => x.SkinPressed):0}, {hold.Max(x => x.SkinInside)}\n"));
        }
        var moving = Samples.Where(x => x.Phase == "move").ToList();
        if(moving.Count > 0)
            sb.Append($"  while moving: jitter avg {Mm(moving.Average(x => x.Jitter))} max {Mm(moving.Max(x => x.Jitter))} mm per frame, deepest inside {Mm(moving.Max(x => x.Penetration))} mm\n");
        var held = Samples.Where(x => x.Phase == "hold").ToList();
        if(Samples.Any(x => x.NaN))
            verdicts.Add("EXPLODED: NaN in the soft body");
        if(Samples.Count > 0 && Samples.Max(x => x.MaxShift) > 0.08f)
            verdicts.Add($"EXPLODED: a bone moved {Mm(Samples.Max(x => x.MaxShift))} mm off rest");
        if(held.Count > 0)
        {
            if(held.Max(x => x.Penetration) > 0.005f)
                verdicts.Add($"SINKS IN: the surface up to {Mm(held.Max(x => x.Penetration))} mm inside a collider while it's held");
            if(s.Kind != "between" && held.Average(x => x.Jitter) > 0.0003f)
                verdicts.Add($"JITTERS: bones move {Mm(held.Average(x => x.Jitter))} mm per frame (max {Mm(held.Max(x => x.Jitter))}) while the colliders are still");
            if(held.Max(x => x.Crossed) > 0)
                verdicts.Add($"SIDES CROSS: up to {held.Max(x => x.Crossed)} surface points on the other side's half");
            if(held.Any(x => x.SkinInside > 0))
                verdicts.Add($"SKIN INSIDE: up to {held.Max(x => x.SkinInside)} skin vertices left inside a collider");
            var last = held.Where(x => x.Step == s.Steps - 1).ToList();
            if(last.Count > 0)
            {
                float lift = (last.Average(x => x.LiftL) + last.Average(x => x.LiftR)) * 0.5f;
                float outward = (last.Average(x => x.OutL) + last.Average(x => x.OutR)) * 0.5f;
                float amount = last.Average(x => x.Amount);
                if(s.Kind == "shelf" && lift < amount * 0.3f)
                    verdicts.Add($"DOESN'T REST ON IT: the board came up {Mm(amount)} mm and the part rose {Mm(lift)} mm");
                if(s.Kind == "weight" && -lift < amount * 0.3f)
                    verdicts.Add($"DOESN'T GIVE UNDER IT: the board came down {Mm(amount)} mm and the part sank {Mm(-lift)} mm");
                if(s.Kind == "squeeze" && -outward < amount * 0.3f)
                    verdicts.Add($"DOESN'T SQUEEZE: the boards came in {Mm(amount)} mm and the sides moved in {Mm(-outward)} mm");
            }
        }
        sb.Append(verdicts.Count == 0 ? "  verdict: OK\n" : "  verdict: " + string.Join("; ", verdicts) + "\n");
        try
        {
            var csv = new StringBuilder("step,phase,amount_mm,penetration_mm,lift_l,lift_r,forward_l,forward_r,out_l,out_r,gap_mm,crossed,jitter_mm,maxshift_mm,nipple_l,nipple_r,skinpressed,skininside\n");
            foreach(var x in Samples)
                csv.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{x.Step + 1},{x.Phase},{x.Amount * 1000:0.0},{x.Penetration * 1000:0.00},{x.LiftL * 1000:0.00},{x.LiftR * 1000:0.00},{x.ForwardL * 1000:0.00},{x.ForwardR * 1000:0.00},{x.OutL * 1000:0.00},{x.OutR * 1000:0.00},{x.Gap * 1000:0.00},{x.Crossed},{x.Jitter * 1000:0.000},{x.MaxShift * 1000:0.00},{x.NippleL * 1000:0.00},{x.NippleR * 1000:0.00},{x.SkinPressed},{x.SkinInside}\n"));
            File.WriteAllText(Path.Combine(ResearchConsole.Folder, $"lab_{s.Name}.csv"), csv.ToString());
        }
        catch
        {
        }
        CollisionLab.Report = sb.ToString();
        CollisionLab.Done = true;
    }
}
