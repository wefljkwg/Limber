using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Limber.Core;

namespace Limber.Rig;

/// <summary>The Oral page's settings (saved).</summary>
public sealed class OralSettings
{
    /// <summary>Running now. Never saved: Oral is always off when Limber starts, and is turned on each time.</summary>
    [Newtonsoft.Json.JsonIgnore]
    public bool Enabled { get; set; }
    /// <summary>The character whose mouth moves (and their place in the object table, as a hint).</summary>
    public string Giver { get; set; } = "";
    public int GiverIndex { get; set; } = -1;
    /// <summary>The partner (whose shaft the mouth follows).</summary>
    public string Receiver { get; set; } = "";
    public int ReceiverIndex { get; set; } = -1;

    /// <summary>Strokes per second.</summary>
    public float Speed { get; set; } = 0.7f;
    /// <summary>How far down the shaft the lips go at the deepest (0 = the tip, 1 = the base).</summary>
    public float Deepest { get; set; } = 0.55f;
    /// <summary>How far down they stay at the shallowest.</summary>
    public float Shallowest { get; set; } = 0.06f;
    /// <summary>0 = every stroke the same; 1 = strokes vary a lot in depth and pace, with the odd pause.</summary>
    public float Variation { get; set; } = 0.5f;
    /// <summary>The shaft's thickness (radius, metres) where Limber can't measure it.</summary>
    public float Thickness { get; set; } = 0.017f;
    /// <summary>Head pitch on top of facing along the shaft (degrees; + = chin down).</summary>
    public float HeadAngle { get; set; } = -25f;
    /// <summary>How much the head nods with the strokes (degrees).</summary>
    public float Nod { get; set; }
    /// <summary>Share of every stroke held at the deep end (0..0.6), on top of the odd longer pause.</summary>
    public float DeepHold { get; set; } = 0.3f;
    /// <summary>Degrees the chin tips up at the deep end (the neck stretched forward).</summary>
    public float DeepChinUp { get; set; } = 10f;
    /// <summary>How far the lips are drawn forward round the shaft on the way out (0..1; suction).</summary>
    public float LipSuck { get; set; } = 0.7f;
    /// <summary>How far the eyes close at the deep end (0..1).</summary>
    public float EyesCloseDeep { get; set; } = 0.85f;
    /// <summary>How far (metres) the mouth's corners come forward along the shaft.</summary>
    public float CornerForward { get; set; } = 0.0045f;
    /// <summary>How much the head follows the shaft's bend at the lips (0 = only its overall direction).</summary>
    public float FollowBend { get; set; } = 0.2f;
    /// <summary>How closely the lips wrap round the shaft (0..1).</summary>
    public float LipFit { get; set; } = 1f;
    /// <summary>How much the lips grip and get pulled along with each stroke (0..1).</summary>
    public float LipGrip { get; set; } = 0.5f;
    /// <summary>How far the jaw opens to fit (0..1.5; 1 = just enough).</summary>
    public float JawOpen { get; set; } = 0.8f;
    /// <summary>Cheeks drawn in on the way out (0..1).</summary>
    public float Suction { get; set; } = 0.5f;
    /// <summary>The opening's shape: 1 = a circle round the shaft, 0 = the lips keep their own angles (an oval).</summary>
    public float Roundness { get; set; } = 1f;
    /// <summary>The opening's width against its height (1 = as tall as wide).</summary>
    public float MouthWidth { get; set; } = 1f;
    /// <summary>Lips tighter (negative, metres) or looser (positive) round the shaft.</summary>
    public float Tightness { get; set; }
    /// <summary>How much the partner's shaft moves with it (tilts with the strokes, tugged by the lips).</summary>
    public float PartnerMoves { get; set; } = 0.5f;

    /// <summary>How firmly the lips keep their shape in the live mesh (0..1: higher moves the lip as a whole).</summary>
    public float LipFirmness { get; set; } = 0.7f;
    /// <summary>How snugly the mouth corners tuck in against the shaft (0..1).</summary>
    public float CornerTuck { get; set; } = 0.7f;

    /// <summary>Lips pushed forward and rolled outward round the shaft (0..1), so their inside shows all round.</summary>
    public float Pout { get; set; } = 0.5f;
    /// <summary>How full the lips are while it runs (1 = as they are).</summary>
    public float LipThickness { get; set; } = 1f;
    /// <summary>The head moved (metres, in the head's axes) while the mouth stays on the shaft (the lips reach over to it).</summary>
    public float OffsetRight { get; set; }
    public float OffsetUp { get; set; }
    /// <summary>The head moved with its mouth (metres, in the head's axes): the lips' opening goes along with the head.</summary>
    public float HeadMouthRight { get; set; }
    public float HeadMouthUp { get; set; }

    /// <summary>Lip bones placed by hand in the mouth shape editor: bone -> [x across, y up] (1 = the shaft's edge).</summary>
    public Dictionary<string, float[]> LipShape { get; set; } = new();
    /// <summary>Moving a lip bone in the editor moves its other-side partner the mirror way.</summary>
    public bool LipShapeMirror { get; set; } = true;

    /// <summary>Oral shapes the mouth at all (lips, jaw, teeth, cheeks). Off: the mouth is left as it is.</summary>
    public bool MouthRig { get; set; } = true;
    /// <summary>The lips as a live mesh: the face model's own lip vertices fitted onto the shaft (exact seal).</summary>
    public bool LipMesh { get; set; } = true;
    /// <summary>How far lip points reach to close onto the shaft (0..1).</summary>
    public float LipSeal { get; set; } = 0.6f;
    /// <summary>The live-mesh mouth opening's size against the shaft (1 = just round it), all round...</summary>
    public float OpenSize { get; set; } = 1f;
    /// <summary>...and its height and width on their own (1 = as the shaft).</summary>
    public float OpenHeight { get; set; } = 1f;
    public float OpenWidth { get; set; } = 1f;
    /// <summary>With a big shaft: how far the chin tips up (degrees at the biggest)...</summary>
    public float ChinUp { get; set; } = 12f;
    /// <summary>...and how much the cheeks fill out (0..1.5).</summary>
    public float Cheeks { get; set; } = 0.6f;

    /// <summary>Draw the shaft as Limber sees it, and where the lips should be (for checking).</summary>
    [Newtonsoft.Json.JsonIgnore]
    public bool ShowGuide { get; set; }

    /// <summary>Read the shaft's shape from the partner's model (experimental; off: its bones and the Thickness slider).</summary>
    public bool MeasureShaft { get; set; } = true;
    /// <summary>Which way the racial refit is read (-1 = not at all; 0..3: the four ways it might be stored).</summary>
    public int FitVariant { get; set; }

    /// <summary>Shrink the teeth away into the mouth while it runs.</summary>
    public bool HideTeeth { get; set; } = true;

    // ---- The mouth's path (Style = Path)

    /// <summary>How the two meet: the shaft bending into the mouth (Path), or the head doing all the work (Classic, as before).</summary>
    public OralStyle Style { get; set; } = OralStyle.Path;
    /// <summary>Path: how much of the way the head moves to the shaft (0..1); the shaft bends the rest.</summary>
    public float HeadShare { get; set; } = 1f;
    /// <summary>Path: how much the head turns to face down the shaft (0..1); the shaft bends at the lips for the rest.</summary>
    public float HeadTurnShare { get; set; } = 1f;
    /// <summary>Path: how much the shaft bends onto the mouth's path (0..1).</summary>
    public float ShaftFollows { get; set; } = 0f;
    /// <summary>Path: the most the shaft swings or bends at any joint (degrees); past that the head comes the rest of the way.</summary>
    public float MaxShaftBend { get; set; } = 35f;
    /// <summary>Path: how fast the shaft's tip may move (metres per second), so it never jumps.</summary>
    public float TipSpeed { get; set; } = 1.5f;
    /// <summary>Path: it may go on past the back of the mouth, down the throat. Off: it stops at the back of the mouth.</summary>
    public bool Throat { get; set; } = true;
    /// <summary>Path: how much the shaft bends down into the throat once its tip is past the back of the mouth (0..1).</summary>
    public float ThroatBend { get; set; } = 1f;
    /// <summary>Path: how much the throat swells round the shaft in it, by the shaft's thickness (0..2).</summary>
    public float ThroatBulge { get; set; } = 1f;
    /// <summary>How much further the jaw opens for a thick shaft (0..1).</summary>
    public float JawForSize { get; set; } = 1f;
    /// <summary>Path: how deep the mouth is (1 = an average mouth, lips to the back of the mouth ~8 cm).</summary>
    public float MouthDepth { get; set; } = 1f;
    /// <summary>Path: how much the lips are pushed in and pulled out by the strokes (0..1).</summary>
    public float PushPull { get; set; } = 0.5f;
    /// <summary>Path: how far (metres) a gripping lip stretches with the shaft before it slips.</summary>
    public float GripSlip { get; set; } = 0.006f;
    /// <summary>How many joints above the head bend to bring it to the shaft (1 the neck, 2 and the top of the back, 3 more of the back).</summary>
    public int HeadChain { get; set; } = 1;
    /// <summary>The strokes held where they are (the mouth stays on, for posing around it).</summary>
    public bool Paused { get; set; }
    /// <summary>Lip mesh: how much the moved lips and skin are relaxed (rounder, no pinches, spikes or facets).</summary>
    public float LipSmooth { get; set; } = 0.6f;
    /// <summary>Lip mesh: how far the lips swell and curl outward round the shaft (0..1.5).</summary>
    public float LipRoll { get; set; } = 0.6f;
    /// <summary>Frames the lips' fit is led by (+) or held back by (-), against the shaft's motion relative to the head.</summary>
    public float LipLead { get; set; }
    /// <summary>How quickly the lips take up a new fit (per second).</summary>
    public float LipEase { get; set; } = 20f;
    /// <summary>How far (metres) the lips sit off the shaft.</summary>
    public float LipMargin { get; set; }
    /// <summary>Lip mesh: the lips wrap onto the shaft's own skin (its real shape) instead of a round tube.</summary>
    public bool LipSkinWrap { get; set; } = true;
    /// <summary>Path: how far in front of the lips the face reaches (nose, chin): the deepest stroke stops that far from the partner's body (model metres).</summary>
    public float FaceGap { get; set; } = 0.012f;
    /// <summary>How much of each stroke the neck does (the head and nose moving in and out on their own); the body does the rest.</summary>
    public float NeckStroke { get; set; } = 0.25f;
    /// <summary>How far forward her neck leans under her head (degrees from upright): her body is moved to keep it so.</summary>
    public float NeckLean { get; set; } = 30f;
    /// <summary>The most she leans in beyond Lean in where her hips can't reach (degrees); past that her neck reaches.</summary>
    public float MostLean { get; set; } = 12f;
    /// <summary>How much of the head's reach the hips make up instead (0..1): they rise and come towards the partner,
    /// so the back and neck don't have to curl as far.</summary>
    public float HipsPull { get; set; } = 1f;
    /// <summary>How far (degrees) she leans in from the hips towards the partner, the back straight, with Hips pull on.</summary>
    public float Lean { get; set; } = -8f;
    /// <summary>Path: what happens to the teeth.</summary>
    public OralTeeth Teeth { get; set; } = OralTeeth.Leave;
}

/// <summary>How the mouth and the shaft meet.</summary>
public enum OralStyle
{
    /// <summary>As before: the head moves all the way onto a fixed point of the shaft; the shaft barely moves.</summary>
    Classic,
    /// <summary>The shaft bends into a path through the mouth; the head only comes part of the way.</summary>
    Path,
}

/// <summary>What the Path style does with the teeth.</summary>
public enum OralTeeth
{
    /// <summary>Moved up and back behind the lips, as far as the shaft's thickness needs.</summary>
    Tuck,
    /// <summary>Shrunk away (as Classic does).</summary>
    Hide,
    /// <summary>Left as they are.</summary>
    Leave,
}

/// <summary>
/// Oral: one character's mouth follows a partner's shaft. Limber's own design:
///
/// - The shaft is read live from the partner's body-mod chain (iv_ochinko_a..f) as a bent line with its tip
///   continued past the last bone; the lips travel along that curve (not a straight line), measured in arc length.
/// - Depth over time comes from a stroke generator: each stroke gets its own depth, pace and pause from a seeded
///   hash, eased in and out, so the rhythm varies without random jitter; the result is smoothed so changes in the
///   settings never jump.
/// - The head is placed so the centre of the lips (measured from the face's own lip bones) sits on the curve, facing
///   down the shaft, by bending the neck and spine through the head's IK handle.
/// - The jaw opens just enough for the shaft's thickness at the lips; every lip bone is then put on a ring round the
///   shaft at its own angle (upper on top, corners at the sides), pulled along the shaft by the stroke's speed
///   (grip) and the cheeks drawn in on the way out.
/// Everything happens on this PC only, on adult characters only.
/// </summary>
public sealed unsafe partial class OralService
{
    private const string Head = "j_kao";
    private static readonly string[] ShaftBones = ["iv_ochinko_a", "iv_ochinko_b", "iv_ochinko_c", "iv_ochinko_d", "iv_ochinko_e", "iv_ochinko_f"];
    // (older faces: j_f_ulip_a, j_f_lip_l...; Dawntrail faces: j_f_ulip_01_l, j_f_umlip_01_l, j_f_uslip_l...)
    private static readonly string[] LipPrefixes = ["j_f_ulip", "j_f_umlip", "j_f_uslip", "j_f_dlip", "j_f_dmlip", "j_f_dslip", "j_f_lip"];

    private readonly RigService _rigs;
    private readonly IObjectTable _objects;
    private readonly IClientState _clientState;
    private readonly Func<OralSettings> _settings;
    private readonly SkeletonInfoCache _cache = new(); // bone update thread only

    public Func<bool> Allowed = () => true;

    // Framework thread -> bone update thread.
    private volatile bool _running;
    private nint _giver, _receiver;
    private ushort _giverIndex, _receiverIndex;
    private volatile float _blend;       // 0 = the head as it's held, 1 = following the shaft
    private volatile float _depth;       // 0..1 along the shaft from the tip (smoothed)
    private volatile float _depthSpeed;  // per second
    private volatile float _nod;         // degrees right now
    private volatile float _suckNow;     // 0..1: how strongly it's drawing out right now (eased)
    private volatile float _shape;       // where in the stroke: 0 = shallowest, 1 = deepest
    private bool _madeGoal;
    private bool _madeHips;
    // (the body's centre, so the hips, the whole back and the head all rise together; the feet stay planted)
    private const string Hips = "n_hara";
    private static readonly string[] Feet = ["j_asi_d_l", "j_asi_d_r"];
    private readonly List<string> _madeFeet = [];
    private Vector3 _animHead;                 // the head as animated (model space), before the hips moved; bone update only
    private bool _hasAnimHead;
    private Vector3 _headNeed, _headNeedSlow, _hipsNow;
    private float _extraLean;              // radians: more lean where the hips can't reach (smoothed)
    private float _jawRadius;              // the shaft's thickness the jaw opens for, steady over a few strokes       // the head's reach (model space), smoothed; the hips' move right now

    // The stroke generator (framework thread).
    private double _phase;
    private long _stroke = -1;
    private float _strokeDepth = 1f, _strokePace = 1f, _strokeHold;
    private float _rawDepth;

    // Bone thread -> UI.
    public volatile string Status = "";
    /// <summary>What "Show the shaft" draws (world space).</summary>
    public sealed record GuideShape(Vector3[] Line, float[] Radius, Vector3 LipsShouldBe, Vector3 LipsAre, Vector3[]? Path = null);
    public volatile GuideShape? Guide;
    /// <summary>A sample of the shaft's skinned vertices (world), when it's read from the model.</summary>
    public volatile Vector3[]? GuideDots;

    /// <summary>Render thread: the shaft as Limber sees it (rings along it), where the lips should be (green) and
    /// where they are (orange). For checking the fit.</summary>
    public void DrawGuide(IGameGui gui)
    {
        var g = Guide;
        if(!_running || g == null || !_settings().ShowGuide)
            return;
        var draw = Dalamud.Bindings.ImGui.ImGui.GetBackgroundDrawList();
        bool Screen(Vector3 w, out Vector2 at) => gui.WorldToScreen(w, out at, out bool shown) && shown;
        for(int i = 0; i < g.Line.Length; i++)
        {
            if(i > 0 && Screen(g.Line[i - 1], out var a) && Screen(g.Line[i], out var b))
                draw.AddLine(a, b, 0xFFFFC040, 2f);
            var along = g.Line[Math.Min(i + 1, g.Line.Length - 1)] - g.Line[Math.Max(i - 1, 0)];
            if(along.LengthSquared() < 1e-10f)
                continue;
            along = Vector3.Normalize(along);
            var u = Norm(Vector3.Cross(along, MathF.Abs(along.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            var v = Vector3.Cross(along, u);
            Vector2? first = null, previous = null;
            for(int k = 0; k <= 16; k++)
            {
                float t = k / 16f * MathF.PI * 2f;
                if(!Screen(g.Line[i] + (u * MathF.Cos(t) + v * MathF.Sin(t)) * g.Radius[i], out var p))
                {
                    previous = null;
                    continue;
                }
                if(previous is { } q)
                    draw.AddLine(q, p, 0xA0FFC040, 1f);
                previous = p;
                first ??= p;
            }
        }
        if(_settings().MeasureShaft && GuideDots is { } dots)
            foreach(var d in dots)
                if(Screen(d, out var at))
                    draw.AddCircleFilled(at, 2f, 0xFFFF60FF);
        // (Path style: the mouth's path in light blue, the back of the mouth as a dot)
        if(g.Path is { Length: >= 2 } path)
        {
            for(int i = 1; i < path.Length; i++)
                if(Screen(path[i - 1], out var a) && Screen(path[i], out var b))
                    draw.AddLine(a, b, 0xFFFFD040, 2f);
            if(path.Length >= 3 && Screen(path[2], out var back))
                draw.AddCircleFilled(back, 4f, 0xFFFFD040);
        }
        if(Screen(g.LipsShouldBe, out var target))
            draw.AddCircleFilled(target, 5f, 0xFF40FF40);
        if(Screen(g.LipsAre, out var lips))
            draw.AddCircle(lips, 7f, 0xFF20A0FF, 16, 2f);
    }

    /// <summary>One lip bone in the mouth shape editor: where it goes (x across, y up; 1 = the shaft's edge).</summary>
    public readonly record struct LipDot(string Bone, float X, float Y, bool Moved);

    /// <summary>The lip bones as they're placed right now, for the mouth shape editor.</summary>
    public volatile LipDot[] LipDots = [];

    /// <summary>Which face bones are used as the lips, and as what (for checking a face's bones).</summary>
    public volatile string MouthBones = "";

    public OralService(RigService rigs, IObjectTable objects, IClientState clientState, Func<OralSettings> settings)
    {
        _rigs = rigs;
        _objects = objects;
        _clientState = clientState;
        _settings = settings;
    }

    public bool Running => _running;

    // ---- Framework thread

    public void Update(double seconds)
    {
        var s = _settings();
        float dt = (float)Math.Clamp(seconds, 0, 0.1);
        bool want = s.Enabled && Allowed();
        nint giver = 0, receiver = 0;
        ushort gi = 0, ri = 0;
        if(want)
        {
            want = Find(s.Giver, s.GiverIndex, out giver, out gi) && Find(s.Receiver, s.ReceiverIndex, out receiver, out ri) && giver != receiver
                && Limber.Koi.Safety.AdultAllowed(giver) && Limber.Koi.Safety.AdultAllowed(receiver);
            if(!want)
                Status = "Choose two adult characters in the scene (the one with the mouth, and the partner).";
        }

        // Ease in when starting, out when stopping (then the head is let go if Limber took hold of it for this).
        float blend = _blend + (want ? dt : -dt) / 1.2f;
        _blend = Math.Clamp(blend, 0f, 1f);
        if(want)
        {
            _giver = giver; _giverIndex = gi;
            _receiver = receiver; _receiverIndex = ri;
            HoldHead(giver, gi, s.Giver);
            if(s.MeasureShaft)
                MeasureShaft(receiver);
            else
                ShaftInfo = "";
        }
        _running = want || _blend > 0f;
        if(!_running && _holding)
            LetGoHead();
        if(!_running)
        {
            _phase = 0;
            _stroke = -1;
            _rawDepth = 0f;
            _depth = 0f;
            return;
        }
        Advance(s, dt);
    }

    private void Advance(OralSettings s, float dt)
    {
        if(s.Paused)
            dt = 0f;
        float variation = Math.Clamp(s.Variation, 0f, 1f);
        _phase += dt * Math.Clamp(s.Speed, 0.05f, 4f) / MathF.Max(0.4f, _strokePace);
        long stroke = (long)Math.Floor(_phase);
        if(stroke != _stroke)
        {
            // A new stroke: its own depth, pace and pause at the deep end.
            _stroke = stroke;
            _strokeDepth = 1f - variation * 0.5f * Hash(stroke * 3 + 1);
            _strokePace = 1f + variation * (Hash(stroke * 3 + 2) - 0.4f) * 0.7f;
            _strokeHold = Hash(stroke * 3 + 3) < variation * 0.35f ? 0.12f + 0.2f * variation : 0f;
        }
        float p = (float)(_phase - stroke);
        // In (a little slower), hold at the deep end, out.
        float hold = MathF.Min(0.75f, _strokeHold + Math.Clamp(s.DeepHold, 0f, 0.6f)), inPart = 0.45f * (1f - hold);
        float shape = p < inPart ? Smoother(p / inPart)
            : p < inPart + hold ? 1f
            : 1f - Smoother((p - inPart - hold) / MathF.Max(1e-3f, 1f - inPart - hold));
        float shallow = Math.Clamp(s.Shallowest, 0f, 1f), deep = Math.Clamp(s.Deepest, shallow, 1f);
        float target = shallow + (shallow + (deep - shallow) * _strokeDepth - shallow) * shape;
        float before = _rawDepth;
        _rawDepth += (target - _rawDepth) * MathF.Min(1f, dt * 18f);
        _depth = _rawDepth;
        _depthSpeed = dt > 1e-4f ? (_rawDepth - before) / dt : 0f;
        _nod = s.Nod * (shape - 0.5f) - Math.Clamp(s.DeepChinUp, -30f, 30f) * shape;
        // (on the way out: eased, for the lips drawn forward and the cheeks drawn in)
        float outward = Math.Clamp(-_depthSpeed * 3f, 0f, 1f);
        _suckNow += (outward - _suckNow) * MathF.Min(1f, dt * (outward > _suckNow ? 10f : 4f));
        _shape = shape;
    }

    private static float Smoother(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * x * (x * (x * 6f - 15f) + 10f);
    }

    private static float Hash(long n)
    {
        unchecked
        {
            ulong h = (ulong)n * 0xD6E8FEB86659FD93UL;
            h ^= h >> 32;
            h *= 0xD6E8FEB86659FD93UL;
            h ^= h >> 29;
            return (h & 0xFFFFFF) / (float)0xFFFFFF;
        }
    }

    // What Oral took hold of on the giver: goals it added (taken out again when it stops), and the user's own head goal
    // as it was before Oral steered it (put back exactly when it stops). Nothing else of the pose is touched.
    private Goal? _headBefore;          // the user's head goal as it was (null: Oral added the head goal itself)
    private bool _holding;
    /// <summary>Research: where the head was sent (world), and how far the hips moved (model).</summary>
    public volatile object? HeadTargetWorldBox;
    public Vector3 HeadTargetWorld { get => HeadTargetWorldBox is Vector3 v ? v : default; set => HeadTargetWorldBox = value; }
    public Vector3 HipsMoved => _hipsNow;
    public Vector3 NeckFix => _neckFix;
    // Oral's own goals as it set them (once placed): one the user has since moved, turned or attached is theirs from then on.
    private readonly Dictionary<string, (Frame Local, GoalSpace Space, string? Parent)> _madeAs = new();

    // Whether the user has changed one of Oral's goals (it's theirs now: kept when Oral stops, and through a reload).
    private bool TakenOver(ActorRig rig, string bone)
    {
        var g = rig.Find(bone);
        if(g == null || !g.HasTarget)
            return false;
        if(!_madeAs.TryGetValue(bone, out var was))
        {
            _madeAs[bone] = (g.Local, g.Space, g.ParentBone);
            return false;
        }
        return g.Space != was.Space || g.ParentBone != was.Parent
            || Vector3.DistanceSquared(g.Local.Position, was.Local.Position) > 1e-6f
            || MathF.Abs(Quaternion.Dot(g.Local.Rotation, was.Local.Rotation)) < 0.99995f;
    }

    // The user's now: Oral lets them be (and still steers the head while it runs).
    private void HandOver(ActorRig rig)
    {
        if(_madeGoal && TakenOver(rig, Head))
        {
            _madeGoal = false;
            _headBefore = rig.Find(Head)?.Clone();
        }
        if(_madeHips && TakenOver(rig, Hips))
            _madeHips = false;
        for(int i = _madeFeet.Count - 1; i >= 0; i--)
            if(TakenOver(rig, _madeFeet[i]))
                _madeFeet.RemoveAt(i);
    }

    /// <summary>The bones Oral holds on this character itself (not the user's pose).</summary>
    public HashSet<string> OwnGoals(nint address)
    {
        var own = new HashSet<string>();
        if(!_holding || address != _giver)
            return own;
        if(_madeGoal)
            own.Add(Head);
        if(_madeHips)
            own.Add(Hips);
        foreach(var f in _madeFeet)
            own.Add(f);
        return own;
    }

    private void HoldHead(nint address, ushort index, string name)
    {
        lock(_rigs.Sync)
        {
            var rig = _rigs.GetOrCreateRig(address, index, name);
            var goal = rig.Find(Head);
            if(_holding)
                HandOver(rig);
            if(!_holding)
            {
                // Taking hold: remember the user's own head goal as it is.
                _holding = true;
                _madeAs.Clear();
                _headBefore = goal?.Clone();
                _madeGoal = goal == null;
            }
            if(goal == null)
            {
                goal = rig.GetOrAdd(Head);
                _madeGoal = true;
                _headBefore = null;
            }
            if(_madeGoal)
            {
                goal.Enabled = true;
                // (how many joints above the head bend to bring it to the shaft: the neck only by default; the
                // upper back curled her into a hunch)
                goal.ChainLength = Math.Clamp(_settings().HeadChain, 1, 4);
            }
            // The hips: they come part of the way too (Hips pull), unless the Pose page already holds them.
            var hips = rig.Find(Hips);
            if(hips == null && _settings().HipsPull > 0f)
            {
                hips = rig.GetOrAdd(Hips);
                hips.Solve = GoalSolve.Rigid;
                _madeHips = true;
            }
            if(_madeHips && hips != null)
            {
                hips.Enabled = true;
                hips.KeepPosition();
                hips.LockRotation = true;
                // The feet stay where they are (the knees bend as the hips rise), unless the user holds them already.
                foreach(var foot in Feet)
                    if(rig.Find(foot) == null)
                    {
                        var f = rig.GetOrAdd(foot);
                        f.Enabled = true;
                        f.KeepPosition();
                        _madeFeet.Add(foot);
                    }
            }
            // (the head is steered with its turn too; a user's goal gets its own settings back when Oral stops)
            goal.KeepPosition();
            if(!goal.LockRotation)
            {
                goal.LockRotation = true;
                goal.CaptureRotation = true;
            }
        }
    }

    private void LetGoHead()
    {
        lock(_rigs.Sync)
        {
            var rig = _rigs.GetRig(_giver);
            if(rig != null)
            {
                HandOver(rig);
                if(_madeGoal)
                    rig.Remove(Head);
                else if(_headBefore != null && rig.Find(Head) is { } head)
                {
                    // The user's head goal exactly as it was.
                    int at = rig.Goals.IndexOf(head);
                    if(at >= 0)
                        rig.Goals[at] = _headBefore;
                }
                if(_madeHips)
                    rig.Remove(Hips);
                foreach(var foot in _madeFeet)
                    rig.Remove(foot);
                if(rig.Goals.Count == 0)
                    _rigs.RemoveRig(_giver);
            }
        }
        _madeGoal = false;
        _madeHips = false;
        _madeFeet.Clear();
        _headBefore = null;
        _holding = false;
        _hasAnimHead = false;
        _steadyDir = null;
        _reach = 0f;
        _steadyRot = null;
        _headNeed = Vector3.Zero;
        _headNeedSlow = Vector3.Zero;
        _extraLean = 0f;
        _neckFix = Vector3.Zero;
        _hipsNow = Vector3.Zero;
    }

    /// <summary>The partner the mouth follows, for posing them first (so a posed shaft is where the head goes).</summary>
    public nint Follows(nint actor) => _running && actor == _giver ? _receiver : 0;

    /// <summary>The mouth's stroke right now (for the face morphs): depth 0 (at the tip) to 1 (all the way), its speed
    /// per second (+ going deeper), how big the shaft is for the mouth (0..1), and how far Oral has taken over (0..1).</summary>
    /// <summary>(Path style also: how far it really is in the mouth, how far the back of the mouth is, and the shaft's
    /// length (world metres; Inside -1 = not known), and the lips pushed in (+) or pulled out (-), -1..1.)</summary>
    public readonly record struct Mouth(nint Giver, float Depth, float Speed, float Big, float Blend,
        float Inside = -1f, float Back = 0f, float Length = 0f, float PushPull = 0f);
    public Mouth? MouthState => !_running || _giver == 0 ? null
        : _pathActive && _shaftLength > 1e-3f
            ? new Mouth(_giver, Math.Clamp(_inside / _shaftLength, 0f, 1f), _depthSpeed, _bigness, _blend, _inside, _back, _shaftLength, _pushPullShown)
            : new Mouth(_giver, _depth, _depthSpeed, _bigness, _blend);

    /// <summary>Whether this character is Oral's partner right now (its shaft is read as posed).</summary>
    public bool IsPartner(nint actor) => _running && actor == _receiver;

    /// <summary>Stops (eases out) when the head is let go on the Pose page.</summary>
    public int StopFor(nint actor, string? bone)
    {
        var s = _settings();
        if(!s.Enabled || (actor != 0 && actor != _giver) || (bone != null && bone != Head))
            return 0;
        s.Enabled = false;
        _madeGoal = false; // (the Pose page is letting go of it already)
        _headBefore = null;
        return 1;
    }

    private bool Find(string name, int hint, out nint address, out ushort index)
    {
        address = 0;
        index = 0;
        if(string.IsNullOrEmpty(name))
            return false;
        bool gposing = _clientState.IsGPosing;
        int best = -1;
        foreach(var obj in _objects)
        {
            if(obj is not ICharacter || obj.Address == 0)
                continue;
            if(((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address)->DrawObject == null)
                continue;
            if(!string.Equals(obj.Name.TextValue, name, StringComparison.Ordinal))
                continue;
            int score = ((obj.ObjectIndex >= 200) == gposing ? 2 : 0) + (obj.ObjectIndex == hint ? 1 : 0);
            if(score > best)
            {
                best = score;
                address = obj.Address;
                index = obj.ObjectIndex;
            }
        }
        return best >= 0;
    }

    // ---- The shaft (world space), read from the partner each frame

    private readonly struct Shaft
    {
        public readonly Vector3[] Points;   // base .. tip (the shaft's real middle when measured)
        public readonly float[] Along;      // arc length at each point
        public readonly float[]? Radii;     // its real thickness at each point (world metres), when measured
        public float Length => Along[^1];
        public bool Measured => Radii != null;

        public Shaft(Vector3[] points, float[]? radii = null)
        {
            Points = points;
            Radii = radii;
            Along = new float[points.Length];
            for(int i = 1; i < points.Length; i++)
                Along[i] = Along[i - 1] + Vector3.Distance(points[i - 1], points[i]);
        }

        /// <summary>The measured thickness <paramref name="fromTip"/> metres down from the tip (world), or -1.</summary>
        public float RadiusAt(float fromTip)
        {
            if(Radii == null)
                return -1f;
            float s = Math.Clamp(Length - fromTip, 0f, Length);
            int i = 1;
            while(i < Points.Length - 1 && Along[i] < s)
                i++;
            float seg = MathF.Max(1e-6f, Along[i] - Along[i - 1]);
            float t = Math.Clamp((s - Along[i - 1]) / seg, 0f, 1f);
            return Radii[i - 1] + (Radii[i] - Radii[i - 1]) * t;
        }

        /// <summary>The point <paramref name="fromTip"/> metres down from the tip, and the direction base -> tip there.</summary>
        public (Vector3 Point, Vector3 Tangent) At(float fromTip)
        {
            float s = Math.Clamp(Length - fromTip, 0f, Length);
            int i = 1;
            while(i < Points.Length - 1 && Along[i] < s)
                i++;
            float seg = MathF.Max(1e-6f, Along[i] - Along[i - 1]);
            float t = Math.Clamp((s - Along[i - 1]) / seg, 0f, 1f);
            var point = Vector3.Lerp(Points[i - 1], Points[i], t);
            // Direction blended between neighbouring segments, so it turns smoothly along a bent shaft.
            var here = Points[i] - Points[i - 1];
            var next = i + 1 < Points.Length ? Points[i + 1] - Points[i] : here;
            var prev = i - 2 >= 0 ? Points[i - 1] - Points[i - 2] : here;
            var dir = t < 0.5f ? Vector3.Lerp(Norm(prev), Norm(here), 0.5f + t) : Vector3.Lerp(Norm(here), Norm(next), t - 0.5f);
            return (point, Norm(dir));
        }
    }

    private static Vector3 Norm(Vector3 v) => v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitY;

    private bool TryShaft(out Shaft shaft)
    {
        shaft = default;
        if(!ActorSkeleton.TryGet(_receiver, _receiverIndex, _cache, out var sk) || sk.Info.Count == 0)
        {
            Status = "Can't see the partner's skeleton.";
            return false;
        }
        _axisNow = AxisNow(sk);
        if(_settings().MeasureShaft && TryMeasuredShaft(sk, out shaft))
            return true;
        var points = new List<Vector3>(ShaftBones.Length + 1);
        foreach(var name in ShaftBones)
            if(sk.TryGetDrawnWorldFrame(name, _cache, out var f))
                points.Add(f.Position);
        if(points.Count < 2)
        {
            Status = "The partner has no shaft bones (needs an IVCS / YAS skeleton with a penis).";
            return false;
        }
        // The last bone sits inside the glans: continue the line a little to the real tip.
        var last = points[^1] - points[^2];
        points.Add(points[^1] + last * 0.6f);
        shaft = new Shaft(points.ToArray());
        return shaft.Length > 0.01f;
    }

    // ---- The shaft's real shape: the partner's own mesh, posed the way the game draws it

    // Framework thread: the partner's model files read (off the game's threads): every shaft vertex with its bone
    // weights, refitted to the partner's body the way the game refits a model made for another body (its racial
    // deformer file). Bone thread: those vertices skinned every frame with the partner's bones, then measured.
    private sealed class ShaftVertices
    {
        public required string Key;                      // which models (and body) it came from
        public required Vector3[] Bind;                  // where each vertex rests on the partner's body (model space)
        public required string[][] Bones;                // what each is weighted to
        public required float[][] Weights;
        public required Dictionary<string, Matrix4x4>? Fitting; // per bone: the game's refit to this body (null: none)
    }

    private sealed class Skinning
    {
        public required ShaftVertices From;
        public required string[] Slots;                  // bone names
        public required Matrix4x4[] RestInverse;         // per slot: the bone's rest pose, inverted
        public required int[][] Slot;                    // per vertex: its bones' slots
        public required Vector3[] Fitted;                // per vertex: refitted to this body's rest shape
    }

    private volatile ShaftVertices? _shaftVertices;
    private System.Threading.Tasks.Task? _measuring;
    private string _measuredKey = "";
    private long _nextMeasureCheck;
    private Skinning? _skinning; // bone update thread only
    private ShaftVertices? _skinningFailed;
    public volatile string ShaftInfo = "";
    public volatile string MeasureNote = "";
    public float BodyGap => _bodyFromTip;

    // The body id (101 = Midlander man ... 1801 = Viera woman) a character is drawn with.
    private static ushort BodyId(nint character)
    {
        var c = (byte*)&((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)character)->DrawData.CustomizeData;
        byte race = c[0], sex = c[1], tribe = c[4];
        int pair = race switch
        {
            1 => tribe == 2 ? 3 : 1, // Hyur: Midlander, Highlander
            2 => 5, 3 => 11, 4 => 7, 5 => 9, 6 => 13, 7 => 15, 8 => 17,
            _ => 0,
        };
        return pair == 0 ? (ushort)0 : (ushort)((pair + (sex == 1 ? 1 : 0)) * 100 + 1);
    }

    private void MeasureShaft(nint receiver)
    {
        long now = Environment.TickCount64;
        if(now < _nextMeasureCheck || _measuring is { IsCompleted: false })
            return;
        _nextMeasureCheck = now + 2000;
        var drawObject = (nint)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)receiver)->DrawObject;
        var files = Limber.Gpu.LiveMesh.ModelFiles(drawObject);
        ushort body = BodyId(receiver);
        int variant = _settings().FitVariant;
        string key = receiver.ToString() + "|" + body + "|" + variant + "|" + string.Join("|", files.ConvertAll(f => f.File));
        if(key == _measuredKey)
            return;
        _measuredKey = key;
        var read = ReadFile;
        _measuring = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var bind = new List<Vector3>();
                var bones = new List<string[]>();
                var weights = new List<float[]>();
                ushort modelBody = 0;
                foreach(var (_, file) in files)
                {
                    var data = read(file);
                    if(data == null)
                        continue;
                    try
                    {
                        var found = Limber.BodyRig.MdlRigger.WeightedVertices(data, n => n.StartsWith("iv_ochinko_", StringComparison.Ordinal), 0.5f);
                        if(found.Count == 0)
                            continue;
                        foreach(var (p, b, w) in found)
                        {
                            bind.Add(p);
                            bones.Add(b);
                            weights.Add(w);
                        }
                        if(modelBody == 0)
                            modelBody = Limber.BodyRig.Deformers.BodyOf(file);
                    }
                    catch
                    {
                        // not a model Limber can read: skip it
                    }
                }
                if(bind.Count < 40)
                {
                    _shaftVertices = null;
                    ShaftInfo = "Couldn't read the shaft from the partner's model: using its bones and the Thickness slider.";
                    return;
                }
                // The game's refit of a model made for another body to this one (none needed for the same body).
                Dictionary<string, Matrix4x4>? fitting = null;
                string fitNote = "";
                if(modelBody != 0 && body != 0 && modelBody != body && variant >= 0)
                {
                    var pbd = Limber.BodyRig.RigBuilder.ReadActive(Limber.BodyRig.Deformers.GamePath, out _);
                    fitting = pbd != null ? Limber.BodyRig.Deformers.Fitting(pbd, modelBody, body, variant) : null;
                    fitNote = fitting != null ? $", refitted from body {modelBody:D4} to {body:D4}" : $" (made for body {modelBody:D4}, couldn't refit it to {body:D4})";
                }
                _shaftVertices = new ShaftVertices { Key = key, Bind = bind.ToArray(), Bones = bones.ToArray(), Weights = weights.ToArray(), Fitting = fitting };
                ShaftInfo = $"Shaft read from the partner's model: {bind.Count} points{fitNote}.";
            }
            catch(Exception e)
            {
                _shaftVertices = null;
                ShaftInfo = "Couldn't read the shaft: " + e.Message;
            }
        });
    }

    /// <summary>Reads a model file the way the game loaded it (set by the plugin).</summary>
    public Func<string, byte[]?> ReadFile = _ => null;

    // A bone's rest frame in model space (the skeleton's reference pose, from the root down).
    private static bool RestFrame(in ActorSkeleton sk, int bone, out Frame frame)
    {
        frame = Frame.Identity;
        var chain = new List<int>();
        for(int b = bone; b >= 0; b = sk.Info.ParentOf(b))
            chain.Add(b);
        var position = Vector3.Zero;
        var rotation = Quaternion.Identity;
        for(int i = chain.Count - 1; i >= 0; i--)
        {
            if(!sk.TryGetReferenceLocal(chain[i], out var p, out var q))
                return false;
            position += Vector3.Transform(p, rotation);
            rotation = Quaternion.Normalize(rotation * q);
        }
        frame = new Frame(position, rotation);
        return true;
    }

    // Once per model: each vertex refitted to this body's rest shape (a bone the refit file doesn't list fits like
    // the nearest bone above it that it does), and the bones' rest poses for skinning.
    private Skinning? BuildSkinning(ActorSkeleton sk, ShaftVertices v)
    {
        var slots = new List<string>();
        var slotOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var perVertex = new int[v.Bind.Length][];
        for(int i = 0; i < v.Bind.Length; i++)
        {
            var b = v.Bones[i];
            perVertex[i] = new int[b.Length];
            for(int k = 0; k < b.Length; k++)
            {
                if(!slotOf.TryGetValue(b[k], out int slot))
                {
                    slot = slots.Count;
                    slots.Add(b[k]);
                    slotOf[b[k]] = slot;
                }
                perVertex[i][k] = slot;
            }
        }
        var restInverse = new Matrix4x4[slots.Count];
        var fit = new Matrix4x4[slots.Count];
        for(int s = 0; s < slots.Count; s++)
        {
            var rest = RestMatrix(sk, slots[s]);
            restInverse[s] = Matrix4x4.Invert(rest, out var inv) ? inv : Matrix4x4.Identity;
            fit[s] = Matrix4x4.Identity;
            if(v.Fitting == null)
                continue;
            // This bone's refit, or the nearest one above it that has one.
            int bone = sk.Info.IndexOf(slots[s]);
            string? name = slots[s];
            for(int guard = 0; name != null && guard < 64; guard++)
            {
                if(v.Fitting.TryGetValue(name, out var m))
                {
                    fit[s] = m;
                    break;
                }
                bone = bone >= 0 ? sk.Info.ParentOf(bone) : -1;
                name = bone >= 0 ? sk.Info.Names[bone] : null;
            }
        }
        var fitted = new Vector3[v.Bind.Length];
        for(int i = 0; i < v.Bind.Length; i++)
        {
            var w = v.Weights[i];
            var at = Vector3.Zero;
            float total = 0f;
            for(int k = 0; k < w.Length; k++)
            {
                at += Vector3.Transform(v.Bind[i], fit[perVertex[i][k]]) * w[k];
                total += w[k];
            }
            fitted[i] = total > 0f ? at / total : v.Bind[i];
        }
        return new Skinning { From = v, Slots = slots.ToArray(), RestInverse = restInverse, Slot = perVertex, Fitted = fitted };
    }

    // The shaft as it's drawn right now: its vertices skinned with the partner's bones (as the game does), then
    // measured in slices along its bones: each slice's own middle (the line) and how far its skin is from that
    // (the thickness), and the tip where the vertices end.
    private bool TryMeasuredShaft(ActorSkeleton sk, out Shaft shaft)
    {
        shaft = default;
        // The partner's skin as Climax reads it (every model they have on, skinned the way it's drawn): its points on
        // the shaft bones are the shaft, wherever the model puts it.
        var skinNow = _partnerSkin.Get(_receiver, sk, Environment.TickCount64);
        if(skinNow != null && _partnerSkin.PointsOn(_receiver, IsShaftBone) is { Length: >= 40 } on)
        {
            var fromSkin = new List<Vector3>(on.Length);
            var normals = new List<Vector3>(on.Length);
            foreach(int i in on)
                if(i < skinNow.Count && (skinNow.Valid.Length <= i || skinNow.Valid[i]))
                {
                    fromSkin.Add(sk.WorldToModelPoint(skinNow.Pos[i]));
                    normals.Add(i < skinNow.Nrm.Length ? skinNow.Nrm[i] : Vector3.Zero);
                }
            if(fromSkin.Count >= 40 && MeasureSlices(sk, fromSkin.ToArray(), "skin", out shaft))
            {
                var world = new Vector3[fromSkin.Count];
                for(int i = 0; i < world.Length; i++)
                    world[i] = sk.ModelToWorldPoint(fromSkin[i]);
                _shaftSkinNormalWorld = normals.ToArray();
                _shaftSkinWorld = world;
                BodyFromTip(skinNow, on, shaft);
                return true;
            }
        }
        var vertices = _shaftVertices;
        if(vertices == null || ReferenceEquals(_skinningFailed, vertices))
        {
            MeasureNote = vertices == null ? "no vertices read" : "skinning failed";
            return false;
        }
        if(_skinning == null || !ReferenceEquals(_skinning.From, vertices))
        {
            _skinning = BuildSkinning(sk, vertices);
            if(_skinning == null)
            {
                _skinningFailed = vertices;
                return false;
            }
        }
        var skin = _skinning;
        // Each bone as drawn now (model space): its copy in a skeleton mod's extra skeleton if it has one.
        var now = new Matrix4x4[skin.Slots.Length];
        for(int s = 0; s < now.Length; s++)
        {
            Frame frame;
            Vector3 size;
            if(sk.TryFindExtraBone(skin.Slots[s], _cache, out int part, out int pb))
            {
                frame = sk.GetPartialFrame(part, pb);
                size = sk.GetPartialScale(part, pb);
            }
            else if(sk.Info.IndexOf(skin.Slots[s]) is int body and >= 0)
            {
                frame = sk.GetModelFrame(body);
                size = sk.GetModelScale(body);
            }
            else
            {
                now[s] = Matrix4x4.Identity;
                continue;
            }
            now[s] = skin.RestInverse[s] * (Matrix4x4.CreateScale(size) * Matrix4x4.CreateFromQuaternion(frame.Rotation) * Matrix4x4.CreateTranslation(frame.Position));
        }
        int n = skin.Fitted.Length;
        var posed = new Vector3[n];
        var dots = new Vector3[Math.Min(n, 400)];
        for(int i = 0; i < n; i++)
        {
            var w = vertices.Weights[i];
            var at = Vector3.Zero;
            float total = 0f;
            for(int k = 0; k < w.Length; k++)
            {
                at += Vector3.Transform(skin.Fitted[i], now[skin.Slot[i][k]]) * w[k];
                total += w[k];
            }
            posed[i] = total > 0f ? at / total : skin.Fitted[i];
        }
        // (for "Show the shaft": a sample of the skinned vertices themselves, to check them against the real mesh)
        for(int i = 0; i < dots.Length; i++)
            dots[i] = sk.ModelToWorldPoint(posed[(int)((long)i * n / dots.Length)]);
        GuideDots = dots;
        return MeasureSlices(sk, posed, "model", out shaft);
    }

    private readonly ClimaxSurface _partnerSkin = new();
    private Vector3? _axisNow; // the shaft's own straight line as posed now (world, base -> tip), before any bend of Oral's

    // The shaft's direction from its bones as the partner is posed this frame (not as last frame was drawn, which
    // carries the bend into the mouth: aiming at that kept her head low and the shaft bent down into it).
    private Vector3? AxisNow(in ActorSkeleton sk)
    {
        Vector3? first = null, last = null;
        foreach(var name in ShaftBones)
        {
            Vector3 at;
            if(sk.TryFindExtraBone(name, _cache, out int part, out int pb))
                at = sk.ModelToWorldPoint(sk.GetPartialFrame(part, pb).Position);
            else if(sk.Info.IndexOf(name) is int b and >= 0)
                at = sk.ModelToWorldPoint(sk.GetModelFrame(b).Position);
            else
                continue;
            first ??= at;
            last = at;
        }
        if(first is not { } f || last is not { } l || Vector3.DistanceSquared(f, l) < 1e-6f)
            return null;
        return Vector3.Normalize(l - f);
    }
    public static string LipBoneNote = "";
    private long _nextLipCheck;
    public static string JawNote = "";
    private float _jawExtra;               // model metres the jaw opens past the shaft's thickness, for the lower lip
    private Vector3[]? _lineInHead;        // last frame's shaft line in the head's space (for LipLead)
    private float[]? _radiiMem;            // each slice's thickness, held steady over time
    private float _radiiLength;
    private volatile Vector3[]? _shaftSkinWorld;
    private volatile Vector3[]? _shaftSkinNormalWorld; // their normals (world), for the lips to collide with // the shaft's own skin points (world), for the lips to wrap onto
    private volatile float _bodyFromTip = -1f; // world metres from the shaft's tip back to the partner's body above it (-1: unknown)
    private int[]? _shaftSet;
    private bool[]? _isShaft;

    // How far back from the tip the partner's body is, above the shaft (where her nose and face would meet it): the
    // nearest of their skin points (not the shaft's) close round its base on the upper side. The scrotum below
    // doesn't count (the chin goes past it).
    private void BodyFromTip(ClimaxSurface.Frame skin, int[] shaftPoints, Shaft shaft)
    {
        if(!ReferenceEquals(_shaftSet, shaftPoints))
        {
            _isShaft = new bool[skin.Count];
            foreach(int i in shaftPoints)
                if(i < _isShaft.Length)
                    _isShaft[i] = true;
            _shaftSet = shaftPoints;
        }
        var isShaft = _isShaft!;
        var bottom = shaft.Points[0];
        var tip = shaft.Points[^1];
        float length = shaft.Length;
        var axis = tip - bottom;
        if(axis.LengthSquared() < 1e-8f)
            return;
        axis = Vector3.Normalize(axis);
        var up = Vector3.UnitY - axis * axis.Y;
        up = up.LengthSquared() > 1e-6f ? Vector3.Normalize(up) : Vector3.UnitZ;
        float best = float.MinValue;
        for(int i = 0; i < skin.Count; i++)
        {
            if(i < isShaft.Length && isShaft[i])
                continue;
            if(skin.Valid.Length > i && !skin.Valid[i])
                continue;
            var v = skin.Pos[i] - bottom;
            if(v.LengthSquared() > 0.01f)
                continue;
            float along = Vector3.Dot(v, axis);
            if(along < -0.04f || along > length * 0.6f)
                continue;
            var across = v - axis * along;
            if(across.LengthSquared() > 0.045f * 0.045f || Vector3.Dot(across, up) < 0.005f)
                continue;
            best = MathF.Max(best, along);
        }
        _bodyFromTip = best > float.MinValue ? MathF.Max(0f, length - best) : -1f;
    }
    private static bool IsShaftBone(string name) => name.StartsWith("iv_ochinko", StringComparison.Ordinal);

    // The shaft measured from its points (model space): slices along its bones, each slice's middle and thickness.
    private bool MeasureSlices(ActorSkeleton sk, Vector3[] posed, string from, out Shaft shaft)
    {
        shaft = default;
        int n = posed.Length;
        // The bones' line as drawn (model space), to measure along.
        var line = new List<Vector3>(ShaftBones.Length);
        foreach(var name in ShaftBones)
            if(sk.TryGetDrawnWorldFrame(name, _cache, out var f))
                line.Add(sk.WorldToModelPoint(f.Position));
        int k2 = line.Count;
        if(k2 < 2)
        {
            MeasureNote = "no shaft bones";
            return false;
        }
        var along = new float[k2];
        for(int i = 1; i < k2; i++)
            along[i] = along[i - 1] + Vector3.Distance(line[i - 1], line[i]);
        var place = new float[n];
        for(int i = 0; i < n; i++)
        {
            float best = float.MaxValue;
            for(int j = 0; j + 1 < k2; j++)
            {
                var d = line[j + 1] - line[j];
                float len2 = d.LengthSquared();
                if(len2 < 1e-10f)
                    continue;
                float t = Vector3.Dot(posed[i] - line[j], d) / len2;
                t = j + 2 < k2 ? Math.Clamp(t, 0f, 1f) : Math.Clamp(t, 0f, 4f);
                float dist = Vector3.DistanceSquared(posed[i], line[j] + d * t);
                if(dist < best)
                {
                    best = dist;
                    place[i] = along[j] + MathF.Sqrt(len2) * t;
                }
            }
        }
        var sorted = (float[])place.Clone();
        Array.Sort(sorted);
        float start = sorted[(int)(n * 0.01f)], end = sorted[Math.Min(n - 1, (int)(n * 0.985f))];
        {
            var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
            foreach(var p in posed) { lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            MeasureNote = $"{n} points from {lo.X:0.000},{lo.Y:0.000},{lo.Z:0.000} to {hi.X:0.000},{hi.Y:0.000},{hi.Z:0.000}; "
                + $"line {line[0].X:0.000},{line[0].Y:0.000},{line[0].Z:0.000} to {line[^1].X:0.000},{line[^1].Y:0.000},{line[^1].Z:0.000}; along {start:0.000}..{end:0.000}";
        }
        if(end - start < 0.01f)
            return false;
        // Slices: each one's middle and thickness (the middle of its points' distances, so a stray one doesn't count).
        const int Slices = 20;
        var centres = new List<Vector3>(Slices + 1);
        var radii = new List<float>(Slices + 1);
        var members = new List<int>[Slices];
        for(int sl = 0; sl < Slices; sl++)
            members[sl] = new List<int>();
        for(int i = 0; i < n; i++)
        {
            int sl = (int)((place[i] - start) / (end - start) * Slices);
            if(sl >= 0 && sl < Slices)
                members[sl].Add(i);
        }
        var distances = new List<float>();
        for(int sl = 0; sl < Slices; sl++)
        {
            var m = members[sl];
            if(m.Count < 4)
                continue;
            var c = Vector3.Zero;
            foreach(int i in m)
                c += posed[i];
            c /= m.Count;
            // Across the shaft (square to its line): the middle and half-width of the slice's points both ways, from
            // their spread (5% to 95%): right even when one side has more points than the other (the plain average
            // and the middle distance from it came out a quarter too thin).
            var axisDir = line[^1] - line[0];
            axisDir = axisDir.LengthSquared() > 1e-10f ? Vector3.Normalize(axisDir) : Vector3.UnitZ;
            var uDir = Vector3.Cross(axisDir, MathF.Abs(axisDir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX);
            uDir = Vector3.Normalize(uDir);
            var vDir = Vector3.Cross(axisDir, uDir);
            distances.Clear();
            var us = new List<float>(m.Count);
            var vs = new List<float>(m.Count);
            foreach(int i in m)
            {
                us.Add(Vector3.Dot(posed[i] - c, uDir));
                vs.Add(Vector3.Dot(posed[i] - c, vDir));
            }
            us.Sort();
            vs.Sort();
            float P(List<float> l, float q) => l[Math.Clamp((int)(q * (l.Count - 1)), 0, l.Count - 1)];
            float u0 = P(us, 0.05f), u1 = P(us, 0.95f), v0 = P(vs, 0.05f), v1 = P(vs, 0.95f);
            c += uDir * ((u0 + u1) * 0.5f) + vDir * ((v0 + v1) * 0.5f);
            centres.Add(c);
            radii.Add(((u1 - u0) + (v1 - v0)) * 0.25f / 0.95f);
        }
        MeasureNote += $"; slices {centres.Count} (from the {from}); radii mm " + string.Join(" ", System.Linq.Enumerable.Select(radii, r => (r * 1000f).ToString("0.0")));
        if(centres.Count < 4)
            return false;
        // A slice has only a dozen or so points, so one comes out too thin or too fat now and then (8 mm between 14s):
        // each slice's thickness is the middle of its own and its neighbours' (two each way), so the lips don't sink
        // in and pop out as they slide past it. (The last two, rounding off to the tip, keep their own.)
        if(radii.Count >= 5)
        {
            var raw = radii.ToArray();
            var window = new float[5];
            for(int i = 0; i < raw.Length - 2; i++)
            {
                int lo = Math.Max(0, i - 2), hi = Math.Min(raw.Length - 3, i + 2), count = hi - lo + 1;
                for(int j = 0; j < count; j++)
                    window[j] = raw[lo + j];
                Array.Sort(window, 0, count);
                radii[i] = window[count / 2];
            }
            // (then three passes of a 1-2-1 average, the tip's two held: a bigger shaft has fewer points per slice, and
            // the median still left 16 mm next to 23 mm, which the lips rode up and down over)
            var smooth = radii.ToArray();
            for(int pass = 0; pass < 3; pass++)
            {
                var prev = (float[])smooth.Clone();
                for(int i = 1; i < smooth.Length - 3; i++)
                    smooth[i] = (prev[i - 1] + prev[i] * 2f + prev[i + 1]) * 0.25f;
            }
            // (and held steady over time: a shaft's thickness doesn't change, but read across the bend down the throat it
            // came out 14 mm one frame and 17 the next; each slice moves 3% of the way to a new reading)
            if(_radiiMem == null || _radiiMem.Length != smooth.Length || MathF.Abs(_radiiLength - (end - start)) > 0.01f)
            {
                _radiiMem = (float[])smooth.Clone();
                _radiiLength = end - start;
            }
            else
                for(int i = 0; i < smooth.Length; i++)
                    _radiiMem[i] += (smooth[i] - _radiiMem[i]) * 0.03f;
            for(int i = 0; i < smooth.Length; i++)
                radii[i] = _radiiMem[i];
            MeasureNote += "; kept " + string.Join(" ", System.Linq.Enumerable.Select(radii, r => (r * 1000f).ToString("0.0")));
        }
        // The middle line smoothed along its length (four passes of a 1-2-1 average, the ends held): each slice's middle
        // comes from a dozen points and the line zig-zagged, its direction swinging by up to 40° from one slice to the
        // next, and the lips wrapped round it stepped at every slice. (Local, not one curve for the whole shaft: when
        // it bends down the throat the part at the lips stays where it is.)
        if(centres.Count >= 5)
        {
            var tmp = new Vector3[centres.Count];
            for(int pass = 0; pass < 4; pass++)
            {
                for(int i = 0; i < centres.Count; i++)
                    tmp[i] = i == 0 || i == centres.Count - 1 ? centres[i] : (centres[i - 1] + centres[i] * 2f + centres[i + 1]) * 0.25f;
                for(int i = 0; i < centres.Count; i++)
                    centres[i] = tmp[i];
            }
        }
        // The very tip: just past the last slice, rounded off.
        var lastDir = centres[^1] - centres[^2];
        centres.Add(centres[^1] + (lastDir.LengthSquared() > 1e-12f ? Vector3.Normalize(lastDir) : Vector3.UnitY) * radii[^1] * 0.6f);
        radii.Add(radii[^1] * 0.35f);
        // Gently smoothed (no steps between slices).
        var points = new Vector3[centres.Count];
        var thick = new float[centres.Count];
        float scale = MathF.Max(0.01f, sk.RootScale.Y);
        for(int i = 0; i < centres.Count; i++)
        {
            var c = centres[i];
            float r = radii[i];
            if(i > 0 && i + 1 < centres.Count - 1)
            {
                c = centres[i - 1] * 0.25f + centres[i] * 0.5f + centres[i + 1] * 0.25f;
                r = radii[i - 1] * 0.25f + radii[i] * 0.5f + radii[i + 1] * 0.25f;
            }
            points[i] = sk.ModelToWorldPoint(c);
            thick[i] = r * scale;
        }
        shaft = new Shaft(points, thick);
        return shaft.Length > 0.01f;
    }

    // ---- Bone update (posing stage): where the giver's head goes

    /// <summary>The head's target (model space) when it's following the shaft; null otherwise.</summary>
    public Frame? HeadTarget(nint address, string bone, Frame held, ActorSkeleton giver)
    {
        if(!_running || address != _giver)
            return null;
        if(bone == Hips)
            return _madeHips ? HipsTarget(giver) : null;
        if(bone != Head)
            return null;
        var target = HeadTargetCore(held, giver);
        if(target is { } tw)
        {
            HeadTargetWorld = Vector3.Transform(tw.Position, giver.ModelToWorld);
            _headGoal = tw.Position;
            _hasHeadGoal = true;
        }
        // How far the head has to reach from where the animation has it (the hips make up a share of that).
        var reach = target is { } t && _hasAnimHead ? t.Position - _animHead : Vector3.Zero;
        if(!MathUtil.IsFinite(reach))
            reach = Vector3.Zero;
        // (the body carries the stroke: the hips follow the head's reach closely, the neck only takes up what's left)
        _headNeed = Vector3.Lerp(_headNeed, reach, 0.6f);
        _headNeedSlow = Vector3.Lerp(_headNeedSlow, reach, 0.02f);
        return target;
    }

    // The hips (moved first, before the head): as animated, moved by a share of the head's reach. Mostly up and
    // towards the partner; never down, and never more than about a hand's length.
    // After posing: where the neck ended up. Her body is moved (through the hips, next frame) until the neck sits the
    // natural way under the head: the head above the neck's base, the neck leaning forward only Neck lean degrees.
    // Whatever the reach, the body does it, not a neck bent flat or kinked.
    private Vector3 _neckFix;
    private Vector3 _towards = Vector3.UnitZ;
    private Vector3 _headGoal;            // the head's target this frame (model space)
    private bool _hasHeadGoal; // which way she faces the shaft (model space, level)
    private void KeepNeckNatural(in ActorSkeleton giver, OralSettings s)
    {
        if(!_madeHips)
        {
            _neckFix = Vector3.Zero;
            return;
        }
        int kb = giver.Info.IndexOf("j_kubi"), kh = giver.Info.IndexOf(Head);
        if(kb < 0 || kh < 0)
            return;
        var neck = giver.GetModelFrame(kb).Position;
        // (where the head is meant to be, not where it got to: measured from where it got to, a head that fell short
        // pulled the body down after it, further each frame)
        if(!_hasHeadGoal)
            return;
        var head = _headGoal;
        var d = giver.GetModelFrame(kh).Position - neck;
        float len = d.Length();
        if(len < 1e-4f)
            return;
        // (forward: the way she faces the shaft, not the way the neck happens to lean: a neck bent sideways must not
        // carry her body off sideways)
        var forward = _towards;
        float tilt = Math.Clamp(s.NeckLean, 0f, 70f) * MathF.PI / 180f;
        var natural = (Vector3.UnitY * MathF.Cos(tilt) + forward * MathF.Sin(tilt)) * len;
        // (where the neck's base should be for the head where it is; the body is moved by a share of the difference,
        // forward/back and up/down only)
        var fix = (head - natural) - neck;
        var side = Vector3.Cross(Vector3.UnitY, forward);
        fix -= side * Vector3.Dot(fix, side);
        _neckFix += fix * 0.08f * Smoother(_blend);
        float most = 0.2f;
        if(_neckFix.Length() > most)
            _neckFix = _neckFix / _neckFix.Length() * most;
        if(!MathUtil.IsFinite(_neckFix))
            _neckFix = Vector3.Zero;
    }

    private Frame? HipsTarget(ActorSkeleton giver)
    {
        int h = giver.Info.IndexOf(Head), k = giver.Info.IndexOf(Hips);
        if(h < 0 || k < 0)
            return null;
        _animHead = giver.GetModelFrame(h).Position;
        _hasAnimHead = true;
        var now = giver.GetModelFrame(k);
        float pull = Math.Clamp(_settings().HipsPull, 0f, 1f) * Smoother(_blend);
        var need = _headNeedSlow;
        // The stroke itself (the head's reach now, less its average): carried by the body along a smooth line,
        // forward and back with a little rise, never the sudden lift of swinging round the knees.
        // (a share of it is left to the neck, so the head and nose still go forward and back a little on their own)
        var stroke = (_headNeed - _headNeedSlow) * pull * (1f - Math.Clamp(_settings().NeckStroke, 0f, 1f));
        stroke.Y = 0.35f * MathF.Max(0f, Vector2.Dot(new Vector2(stroke.X, stroke.Z),
            Vector2.Normalize(new Vector2(_headNeedSlow.X, _headNeedSlow.Z) + new Vector2(1e-6f, 1e-6f))));
        // She leans in from the hips (the back kept straight): that brings the head part of the way already.
        var flatNeed = new Vector3(need.X, 0f, need.Z);
        // (her own forward: the body leans and moves the way she faces, never sideways)
        var towards = Vector3.UnitZ;
        _towards = towards;
        var lean = Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitY, towards)),
            Math.Clamp(_settings().Lean, -10f, 45f) * MathF.PI / 180f * Smoother(_blend));
        var leanHead = Vector3.Transform(_animHead - now.Position, lean) + now.Position - _animHead;
        need -= leanHead;
        var move = new Vector3(need.X, MathF.Max(0f, need.Y), need.Z) * pull;
        // (rising helps more than leaning: a head that has to come down is reached by coming forward instead)
        if(need.Y < 0f)
            move.Y += MathF.Min(-need.Y, new Vector2(need.X, need.Z).Length()) * 0.25f * pull;
        float most = 0.18f;
        if(move.Length() > most)
            move = move / move.Length() * most;
        // Kneeling or sitting on the heels, the hips swing up round the knees (the thighs keep their length): rise as
        // far as coming forward needs, and never further forward than over the knees.
        int al = giver.Info.IndexOf("j_asi_a_l"), ar = giver.Info.IndexOf("j_asi_a_r");
        int bl = giver.Info.IndexOf("j_asi_b_l"), br = giver.Info.IndexOf("j_asi_b_r");
        if(al >= 0 && ar >= 0 && bl >= 0 && br >= 0)
        {
            var a = (giver.GetModelFrame(al).Position + giver.GetModelFrame(ar).Position) * 0.5f;
            var knee = (giver.GetModelFrame(bl).Position + giver.GetModelFrame(br).Position) * 0.5f;
            float thigh = Vector3.Distance(a, knee);
            var flat = new Vector2(a.X + move.X - knee.X, a.Z + move.Z - knee.Z);
            if(flat.Length() > thigh * 0.95f && flat.Length() > 1e-5f)
            {
                // (hips further than the thigh reaches from the knee: only as far as it reaches)
                var keep = flat / flat.Length() * thigh * 0.95f;
                move.X = keep.X + knee.X - a.X;
                move.Z = keep.Y + knee.Z - a.Z;
                flat = keep;
            }
            if(knee.Y < a.Y)
            {
                float y = knee.Y + MathF.Sqrt(MathF.Max(0f, thigh * thigh - flat.LengthSquared()));
                move.Y = MathF.Max(move.Y, y - a.Y);
                // Never so high that her head ends up above the shaft (her neck would then bend forward and down to
                // reach it): the hips stay lower, further back on the circle round the knees, and she leans in for the rest.
                float allowed = MathF.Max(0f, need.Y + 0.015f);
                if(move.Y > allowed)
                {
                    move.Y = allowed;
                    float hh = a.Y + move.Y - knee.Y;
                    float reach = MathF.Sqrt(MathF.Max(0f, thigh * thigh - hh * hh));
                    if(flat.LengthSquared() > 1e-10f && reach > flat.Length())
                    {
                        var back = flat / flat.Length() * reach;
                        move.X = back.X + knee.X - a.X;
                        move.Z = back.Y + knee.Z - a.Z;
                    }
                }
            }
            if(move.Y > most)
                move.Y = most;
        }
        // Whatever the hips couldn't reach forward (they stop over the knees) she makes up by leaning in further (the
        // back straight), not by jutting her neck out. Followed slowly, like the rest of the steady stance.
        {
            var flatLeft = new Vector2(need.X - move.X, need.Z - move.Z);
            float left = Vector2.Dot(flatLeft, new Vector2(towards.X, towards.Z)) * pull;
            float arm = MathF.Max(0.2f, Vector3.Distance(_animHead, now.Position));
            float extra = left > 0f ? MathF.Min(MathF.Atan2(left, arm), Math.Clamp(_settings().MostLean, 0f, 60f) * MathF.PI / 180f) : 0f;
            _extraLean += (extra - _extraLean) * 0.05f;
            if(_extraLean > 1e-4f)
                lean = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(Vector3.UnitY, towards)), _extraLean) * lean);
        }
        move += stroke + _neckFix;
        // (forward/back and up/down only: never off to the side)
        {
            var sideAxis = Vector3.Cross(Vector3.UnitY, _towards);
            if(sideAxis.LengthSquared() > 1e-6f)
            {
                sideAxis = Vector3.Normalize(sideAxis);
                move -= sideAxis * Vector3.Dot(move, sideAxis);
            }
        }
        if(!MathUtil.IsFinite(move))
            return null;
        _hipsNow = move;
        return new Frame(now.Position + move, Quaternion.Normalize(lean * now.Rotation));
    }

    private Frame? HeadTargetCore(Frame held, ActorSkeleton giver)
    {
        float blend = Smoother(_blend);
        if(blend <= 0f)
            return null;
        if(!TryShaft(out var shaft))
            return null;
        if(!TryMouth(giver, out var mouthLocal, out var localForward, out var localUp))
        {
            Status = "Can't find this character's lips.";
            return null;
        }
        var s = _settings();
        if(s.Style == OralStyle.Path)
            return HeadTargetPath(s, held, giver, shaft, blend);
        float fromTip = _depth * shaft.Length;
        var (pointWorld, tangentWorld) = shaft.At(fromTip);
        var point = giver.WorldToModelPoint(pointWorld);
        var tangent = Norm(Vector3.Transform(tangentWorld, Quaternion.Inverse(giver.RootRotation)));

        // Face down the shaft (towards its base), keeping the head's own up as much as possible. Mostly along the
        // shaft as a whole (its base to its tip), only a little along its bend right at the lips: following every
        // bend made the head nod up and down on every stroke.
        var whole = Norm(Vector3.Transform(shaft.Points[^1] - shaft.Points[0], Quaternion.Inverse(giver.RootRotation)));
        float bend = Math.Clamp(s.FollowBend, 0f, 1f);
        var forward = -Norm(Vector3.Lerp(whole, tangent, bend));
        var up = Vector3.Transform(localUp, held.Rotation);
        up -= forward * Vector3.Dot(up, forward);
        if(up.LengthSquared() < 1e-6f)
            up = Vector3.UnitY - forward * forward.Y;
        var nowForward = Vector3.Transform(localForward, held.Rotation);
        var nowUp = Vector3.Transform(localUp, held.Rotation);
        var rotation = Quaternion.Normalize(MathUtil.AlignFrames(nowForward, nowUp, forward, Norm(up)) * held.Rotation);
        // Pitch on top (head angle + the nod), round the head's own side axis.
        // (a big shaft tips the chin up: the head tilts back to take it straighter)
        float pitch = (s.HeadAngle + _nod - Math.Clamp(s.ChinUp, 0f, 40f) * _bigSteady * blend) * MathF.PI / 180f;
        if(pitch != 0f)
        {
            var side = Norm(Vector3.Cross(Vector3.Transform(localUp, rotation), Vector3.Transform(localForward, rotation)));
            rotation = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(side, pitch) * rotation);
        }
        // The lips' centre on the shaft.
        // Nudged by the Mouth position sliders (in the head's own axes: right as the character sees it, up),
        // for faces whose lips sit a little off where Limber measures them.
        var localRight = Norm(Vector3.Cross(localUp, localForward));
        var nudge = localRight * (s.OffsetRight + s.HeadMouthRight) + localUp * (s.OffsetUp + s.HeadMouthUp);
        // With the lips' live mesh, the way a real mouth takes it: the upper lip (with the upper teeth) stays nearly
        // where it is and the shaft sits under it, the jaw dropping to make room. So the mouth's middle goes above
        // the shaft's line by nearly its radius (the lips only lift the upper lip a few mm).
        if(s.MouthRig && s.LipMesh && Limber.Gpu.LipMesh.HasShapes && Limber.Gpu.LipMesh.Owner == _giver)
        {
            float measuredHere = shaft.RadiusAt(fromTip);
            float r = measuredHere > 0f ? measuredHere / MathF.Max(0.01f, giver.RootScale.Y) : MathF.Max(0.004f, s.Thickness);
            r *= Math.Clamp(s.OpenSize, 0.5f, 2f) * Math.Clamp(s.OpenHeight, 0.5f, 2f);
            nudge += localUp * MathF.Max(0f, r - UpperLipLift) * blend;
        }
        var position = point - Vector3.Transform(mouthLocal - nudge, rotation); // (+ moves the mouth up / right)
        if(!MathUtil.IsFinite(position) || !MathUtil.IsFinite(rotation))
            return null;

        // (what it's doing, in numbers: for checking when something looks off)
        float turnDegrees = 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(held.Rotation, rotation)), 0f, 1f)) * 180f / MathF.PI;
        string numbers = $"shaft {shaft.Length * 100f:0.0} cm{(shaft.Measured ? " (measured)" : " (bones)")}, head moves {Vector3.Distance(held.Position, position) * 100f:0} cm and turns {turnDegrees:0}°";
        Status = Vector3.Distance(held.Position, position) > 0.6f
            ? "Following, but the partner is far away: move the two closer together. (" + numbers + ")"
            : "Following: " + numbers + ".";
        return new Frame(Vector3.Lerp(held.Position, position, blend), Quaternion.Slerp(held.Rotation, rotation, blend));
    }

    // Where the centre of the lips is from the head (in the head's own axes, from the face skeleton's copy of the
    // head so it doesn't matter what the body has done yet), and the head's forward / up axes (from the rest pose,
    // which faces +Z with +Y up).
    private bool TryMouth(in ActorSkeleton giver, out Vector3 mouthLocal, out Vector3 localForward, out Vector3 localUp)
        => TryMouth(giver, out mouthLocal, out localForward, out localUp, out _, out _);

    // (also: the head's frame the mouth is measured from (model space), and which extra skeleton has the face)
    private bool TryMouth(in ActorSkeleton giver, out Vector3 mouthLocal, out Vector3 localForward, out Vector3 localUp, out Frame head, out int part)
    {
        mouthLocal = default;
        localForward = Vector3.UnitZ;
        localUp = Vector3.UnitY;
        head = Frame.Identity;
        if(!FindLips(giver, out part, out var lips) || lips.Count == 0)
            return false;
        var info = giver.PartialInfo(part, _cache);
        if(info == null)
            return false;
        int root = info.IndexOf(Head);
        head = root >= 0 ? giver.GetPartialFrame(part, root) : giver.GetPartialParentFrame(part, 0, _cache);
        var centre = Vector3.Zero;
        foreach(var b in lips)
            centre += giver.GetPartialFrame(part, b).Position;
        centre /= lips.Count;
        var toHead = Quaternion.Inverse(head.Rotation);
        mouthLocal = Vector3.Transform(centre - head.Position, toHead);

        // The mouth's own axes, from the face itself: across from corner to corner, up from the lower lip to the
        // upper, and straight out of the mouth (away from the head). The way the mouth really opens, which isn't
        // quite the way the head faces.
        int cornerA = -1, cornerB = -1, upper = info.IndexOf("j_f_ulip_a"), lower = info.IndexOf("j_f_dlip_a");
        foreach(var b in lips)
            if(info.Names[b].StartsWith("j_f_lip", StringComparison.Ordinal))
            {
                if(cornerA < 0) cornerA = b;
                else if(cornerB < 0) cornerB = b;
            }
        if(cornerA >= 0 && cornerB >= 0 && upper >= 0 && lower >= 0)
        {
            var across = giver.GetPartialFrame(part, cornerB).Position - giver.GetPartialFrame(part, cornerA).Position;
            var up = giver.GetPartialFrame(part, upper).Position - giver.GetPartialFrame(part, lower).Position;
            var outward = Vector3.Cross(across, up);
            if(outward.LengthSquared() > 1e-12f && across.LengthSquared() > 1e-8f)
            {
                outward = Vector3.Normalize(outward);
                if(Vector3.Dot(outward, centre - head.Position) < 0f)
                    outward = -outward;
                // Up: the head's own up kept square to that (the lips' opening can tilt it).
                int bodyHead = giver.Info.IndexOf(Head);
                var headUp = bodyHead >= 0 && RestModel(giver, bodyHead, out var restTurn)
                    ? Vector3.Transform(Vector3.Transform(Vector3.UnitY, Quaternion.Inverse(restTurn)), head.Rotation)
                    : up;
                headUp -= outward * Vector3.Dot(headUp, outward);
                if(headUp.LengthSquared() > 1e-8f)
                {
                    localForward = Vector3.Transform(outward, toHead);
                    localUp = Vector3.Transform(Vector3.Normalize(headUp), toHead);
                    return true;
                }
            }
        }

        int body = giver.Info.IndexOf(Head);
        if(body >= 0 && RestModel(giver, body, out var rest))
        {
            var inverse = Quaternion.Inverse(rest);
            localForward = Vector3.Transform(Vector3.UnitZ, inverse);
            localUp = Vector3.Transform(Vector3.UnitY, inverse);
        }
        return true;
    }

    private static bool RestModel(in ActorSkeleton sk, int bone, out Quaternion rotation)
    {
        rotation = Quaternion.Identity;
        var chain = new List<int>();
        for(int b = bone; b >= 0; b = sk.Info.ParentOf(b))
            chain.Add(b);
        for(int i = chain.Count - 1; i >= 0; i--)
        {
            if(!sk.TryGetReferenceLocal(chain[i], out _, out var local))
                return false;
            rotation = Quaternion.Normalize(rotation * local);
        }
        return true;
    }

    private bool FindLips(in ActorSkeleton sk, out int part, out List<int> lips)
    {
        part = -1;
        lips = new List<int>();
        for(int p = 1; p < sk.PartialCount; p++)
        {
            var info = sk.PartialInfo(p, _cache);
            if(info == null)
                continue;
            for(int b = 0; b < info.Count; b++)
                foreach(var prefix in LipPrefixes)
                    if(info.Names[b].StartsWith(prefix, StringComparison.Ordinal))
                    {
                        lips.Add(b);
                        break;
                    }
            if(lips.Count > 0)
            {
                part = p;
                return true;
            }
        }
        return false;
    }

    // ---- Bone update (before posing): the partner's shaft moves with it

    /// <summary>
    /// The partner's shaft moves along: it tilts up a little as the mouth goes deeper (the head pushing on it) and
    /// is tugged toward the mouth on the way out (the lips holding on), stretching slightly toward the tip. Runs
    /// before posing, so the head then follows the shaft where it really is this frame.
    /// </summary>
    public void UpdatePartner()
    {
        // (Path style: last frame's bend taken back off if the game didn't rebuild the partner's pose since)
        RestoreBend();
        if(!_running || _blend <= 0f)
        {
            ResetPath();
            return;
        }
        var s = _settings();
        // Path style: the shaft bends onto the mouth's path after posing instead (UpdateMouth).
        if(s.Style == OralStyle.Path)
            return;
        float amount = Math.Clamp(s.PartnerMoves, 0f, 1f) * Smoother(_blend);
        if(amount <= 0f)
            return;
        if(!ActorSkeleton.TryGet(_receiver, _receiverIndex, _cache, out var sk) || sk.Info.Count == 0)
            return;
        var bones = new List<(int Part, int Bone)>();
        foreach(var name in ShaftBones)
        {
            if(sk.TryFindExtraBone(name, _cache, out int p, out int b))
                bones.Add((p, b));
            else if(sk.Info.IndexOf(name) is int body and >= 0)
                bones.Add((0, body));
        }
        if(bones.Count < 2)
            return;
        Frame Get((int Part, int Bone) x) => x.Part == 0 ? sk.GetModelFrame(x.Bone) : sk.GetPartialFrame(x.Part, x.Bone);
        void SetRotation((int Part, int Bone) x, Quaternion q)
        {
            if(x.Part == 0) sk.SetModelRotation(x.Bone, q);
            else sk.SetPartialRotation(x.Part, x.Bone, q);
        }
        void SetPosition((int Part, int Bone) x, Vector3 v)
        {
            if(x.Part == 0) sk.SetModelPosition(x.Bone, v);
            else sk.SetPartialPosition(x.Part, x.Bone, v);
        }

        var root = Get(bones[0]);
        var axis = Norm(Get(bones[^1]).Position - root.Position);
        // Tilt: round the side axis (across the body), up as the mouth goes deeper.
        var side = Vector3.Cross(Vector3.UnitY, axis);
        if(side.LengthSquared() < 1e-8f)
            side = Vector3.UnitX;
        side = Vector3.Normalize(side);
        float tilt = amount * (_shape - 0.3f) * 7f * MathF.PI / 180f;
        if(MathF.Abs(tilt) > 1e-5f)
            SetRotation(bones[0], Quaternion.Normalize(Quaternion.CreateFromAxisAngle(side, -tilt) * root.Rotation));

        // Tug: on the way out the lips pull the shaft a little longer, most at the tip.
        float tug = Math.Clamp(-_depthSpeed * 0.02f, 0f, 0.006f) * amount * (0.4f + Math.Clamp(s.LipGrip, 0f, 1f)) * MathF.Max(0.5f, sk.RootScale.Y);
        if(tug > 1e-5f)
        {
            float step = tug / (bones.Count - 1);
            var dir = Norm(Get(bones[^1]).Position - Get(bones[0]).Position);
            for(int i = 1; i < bones.Count; i++)
                SetPosition(bones[i], Get(bones[i]).Position + dir * step);
        }
    }

    // ---- Bone update (after posing): jaw open, lips round the shaft, cheeks

    /// <summary>Research: the giver's hair shrunk away (for close pictures of the mouth and cheeks), while Oral runs.</summary>
    public static volatile bool HideHairForShots;

    // The hair's bones (and with them the hair) shrunk to nothing: the top hair bones of each partial skeleton.
    private void ShrinkHair(in ActorSkeleton giver)
    {
        for(int p = 1; p < giver.PartialCount; p++)
        {
            var info = giver.PartialInfo(p, _cache);
            if(info == null)
                continue;
            for(int b = 0; b < info.Count; b++)
            {
                string name = info.Names[b];
                if(!(name.StartsWith("j_kami", StringComparison.Ordinal) || name.StartsWith("j_ex_h", StringComparison.Ordinal)))
                    continue;
                int parent = info.ParentOf(b);
                if(parent >= 0 && (info.Names[parent].StartsWith("j_kami", StringComparison.Ordinal) || info.Names[parent].StartsWith("j_ex_h", StringComparison.Ordinal)))
                    continue; // (only the top ones; their children go with them)
                giver.SetPartialScale(p, b, new Vector3(0.001f), children: true);
            }
        }
    }

    public void UpdateMouth()
    {
        _lipsHanded = false;
        try
        {
            DriveMouth();
        }
        finally
        {
            if(!_lipsHanded)
                Limber.Gpu.LipMesh.Hand(null);
        }
    }

    private bool _lipsHanded;

    // The throat swells round the shaft once its tip is past the back of the mouth: the neck widened (front to back
    // and side to side, not along it) by how thick the shaft down there is against a neck, eased in over the first
    // few cm. On the neck bone only (the head above keeps its size). Put back when it's out again.
    // The eyes close at the deep end (upper lids down, lower lids up a little), opening again on the way out.
    private float _eyesShut;
    private void CloseEyes(in ActorSkeleton giver, int part, SkeletonInfo info, OralSettings s, float blend, float scale)
    {
        float want = Math.Clamp(s.EyesCloseDeep, 0f, 1f) * blend * Smoother((_shape - 0.6f) / 0.35f);
        _eyesShut += (want - _eyesShut) * (want > _eyesShut ? 0.12f : 0.18f);
        if(_eyesShut < 0.01f || !TryMouth(giver, out _, out _, out var localUp, out var head, out _))
            return;
        var up = Vector3.Normalize(Vector3.Transform(localUp, head.Rotation));
        for(int b = 0; b < info.Count; b++)
        {
            string n = info.Names[b];
            bool upper = n.StartsWith("j_f_umab", StringComparison.Ordinal) || n.StartsWith("j_f_mabup", StringComparison.Ordinal);
            bool lower = n.StartsWith("j_f_dmab", StringComparison.Ordinal) || n.StartsWith("j_f_mabdn", StringComparison.Ordinal);
            if(!upper && !lower)
                continue;
            var f = giver.GetPartialFrame(part, b);
            var move = upper ? -up * (0.0052f * scale * _eyesShut) : up * (0.0016f * scale * _eyesShut);
            giver.SetPartialPosition(part, b, f.Position + move, children: true);
        }
    }

    private (Vector3 Before, Vector3 Written)? _neckSwell;
    private float _throatSwell;
    public string ThroatNote = "";

    private void SwellThroat(in ActorSkeleton giver, in Shaft shaft, OralSettings s, float blend, float scale)
    {
        int neck = giver.Info.IndexOf("j_kubi");
        if(neck < 0)
            return;
        var now = giver.GetModelScale(neck);
        // (if nothing rebuilt the pose since last frame it still holds what was written: start from before)
        var before = _neckSwell is { } was && now == was.Written ? was.Before : now;
        float want = 0f;
        if(_pathActive && s.Throat && _back > 1e-3f)
        {
            float past = _inside - _back;                       // world metres past the back of the mouth
            float k = Smoother(past / (0.035f * scale));
            // (the shaft's thickness over the part that's down there, against a neck ~4.5 cm thick)
            float girth = past > 0f ? GirthAt(MathF.Max(0f, past * 0.5f), shaft.Length, s) : 0f;
            want = Math.Clamp(s.ThroatBulge, 0f, 2f) * k * blend * Math.Clamp(girth / (0.045f * scale), 0f, 1f) * 0.4f;
        }
        _throatSwell += (want - _throatSwell) * 0.2f;
        ThroatNote = $"throat swells {_throatSwell * 100f:0}%";
        if(_throatSwell < 1e-3f)
        {
            if(_neckSwell is { } w && now == w.Written)
                giver.SetModelScale(neck, w.Before, children: false);
            _neckSwell = null;
            return;
        }
        var written = before * new Vector3(1f + _throatSwell, 1f + 0.1f * _throatSwell, 1f + _throatSwell);
        giver.SetModelScale(neck, written, children: false);
        _neckSwell = (before, giver.GetModelScale(neck));
    }

    private void DriveMouth()
    {
        if(!_running || _blend <= 0f)
            return;
        var s = _settings();
        if(!ActorSkeleton.TryGet(_giver, _giverIndex, _cache, out var giver) || giver.Info.Count == 0)
            return;
        KeepNeckNatural(giver, s);
        bool path = s.Style == OralStyle.Path;
        float dt = BoneDt();
        // Path style: the shaft bent onto the mouth's path first (the head is where posing left it), then read again.
        if(path)
            BendShaft(s, giver, Smoother(_blend), dt);
        else
        {
            _pathWorld = null;
            _bendOffsets = null;
            _anchors.Clear();
        }
        _pathActive = path && _pathWorld != null;
        if(!TryShaft(out var shaft) || !FindLips(giver, out int part, out var lips))
            return;
        var info = giver.PartialInfo(part, _cache);
        if(info == null)
            return;
        float blend = Smoother(_blend);
        float scale = MathF.Max(0.5f, giver.RootScale.Y);

        float fromTip = _depth * shaft.Length;
        // (Path: how deep it really is: where the bent shaft crosses the lips)
        if(_pathActive && _pathWorld is { } entryPath)
            fromTip = FromTipAt(shaft, entryPath[0], out _);
        var (pointWorld, tangentWorld) = shaft.At(fromTip);
        var axisPoint = giver.WorldToModelPoint(pointWorld);
        var axis = Norm(Vector3.Transform(tangentWorld, Quaternion.Inverse(giver.RootRotation)));
        // Thinner right at the tip.
        // The shaft's real thickness at the lips when measured (in this character's units), else the slider's.
        // (Path: from the thickness table, built once for this shaft)
        float measured = shaft.RadiusAt(fromTip);
        float radius = _pathActive ? GirthAt(fromTip, shaft.Length, s)
            : measured > 0f
            ? measured / MathF.Max(0.01f, giver.RootScale.Y)
            : MathF.Max(0.004f, s.Thickness) * (0.72f + 0.28f * Math.Clamp(fromTip / MathF.Max(1e-3f, shaft.Length * 0.1f), 0f, 1f));

        // How big it is for this mouth (0: up to ~3 cm across, 1: ~6 cm): bigger opens the jaw further, tips the chin
        // up and fills the cheeks out.
        float bigNow = Math.Clamp((radius * Math.Clamp(s.OpenSize, 0.5f, 2f) * Math.Clamp(s.OpenHeight, 0.5f, 2f) - 0.016f) / 0.014f, 0f, 1f);
        _bigness += (bigNow - _bigness) * 0.1f;
        _bigSteady += (bigNow - _bigSteady) * 0.01f;

        // Only once the lips have got there (the head may still be on its way, or out of reach).
        var mouth = Vector3.Zero;
        foreach(var b in lips)
            mouth += giver.GetPartialFrame(part, b).Position;
        mouth /= lips.Count;
        float away = Vector3.Distance(mouth, axisPoint);
        // (for "Show the shaft": the shaft as Limber sees it, where the lips should be, and where they are)
        var guideRadii = new float[shaft.Points.Length];
        for(int i = 0; i < guideRadii.Length; i++)
            guideRadii[i] = shaft.Radii?[i] ?? MathF.Max(0.004f, s.Thickness) * giver.RootScale.Y;
        Guide = new GuideShape(shaft.Points, guideRadii, pointWorld, giver.ModelToWorldPoint(mouth), _pathActive ? _pathWorld : null);

        // Path: how deep it is (for the face morphs), and the lips pushed in / pulled out by the change in depth,
        // dying away (a stroke in pushes them in, out pulls them out).
        if(_pathActive)
        {
            float inside = away <= 0.06f * scale ? fromTip : 0f;
            float change = inside - _lastInside;
            _lastInside = inside;
            if(MathF.Abs(change) > 0.1f)
                change = 0f; // (a jump, not a stroke)
            float most = 0.007f * scale;
            _pushPull = Math.Clamp((_pushPull + change / MathF.Max(0.01f, giver.RootScale.Y) * 0.25f * Math.Clamp(s.PushPull, 0f, 1f))
                * MathF.Exp(-dt / 0.3f), -most, most);
            _pushPullShown = _pushPull / most;
            _inside = inside;
            _back = _pathBackWorld;
            _shaftLength = shaft.Length;
        }

        // Mouth rig off: the mouth is left as it is (no lips, jaw, teeth or cheeks moved).
        if(!s.MouthRig)
        {
            LipDots = [];
            return;
        }
        if(away > 0.06f * scale)
        {
            _anchors.Clear(); // (not touching: the lips let go)
            return;
        }
        // The ring goes round the mouth where it actually is (across the shaft), not pulled over to the shaft's
        // line: if the head is a little off (out of reach, or nudged by the sliders) the lips keep their place, and
        // fade out of the wrap the further off it is.
        var across = mouth - axisPoint;
        var centre = axisPoint + across - Vector3.Normalize(axis) * Vector3.Dot(across, axis);
        float near = Math.Clamp(1f - (away - 0.02f * scale) / (0.035f * scale), 0f, 1f);

        int Bone(string name) => info.IndexOf(name);
        int Any(params string[] names)
        {
            foreach(var name in names)
                if(Bone(name) is int b and >= 0)
                    return b;
            return -1;
        }
        int upper = Any("j_f_ulip_a", "j_f_umlip_01_l", "j_f_ulip_01_l"), lower = Any("j_f_dlip_a", "j_f_dmlip_01_l", "j_f_dlip_01_l");
        int jaw = Any("j_f_ago", "j_f_dago");

        // Jaw: open just enough for the shaft between the lips (lip bones sit a few mm inside each lip).
        const float lipDepth = 0.004f;
        _jawGap = 0f;
        if(jaw >= 0 && upper >= 0 && lower >= 0 && s.JawOpen > 0f)
        {
            var u = giver.GetPartialFrame(part, upper).Position;
            var l = giver.GetPartialFrame(part, lower).Position;
            var pivot = giver.GetPartialFrame(part, jaw);
            float gap = Vector3.Distance(u, l);
            bool wrapped = s.LipMesh && Limber.Gpu.LipMesh.HasShapes && Limber.Gpu.LipMesh.Owner == _giver;
            // (the live-mesh mouth opens as tall as its Size and Height sliders say)
            // (the jaw opens for the shaft's thickness over a few strokes, not every slice of it: it doesn't flap with the
            // stroke; quicker to open further than to close)
            _jawRadius += (radius - _jawRadius) * (radius > _jawRadius ? 0.25f : 0.2f);
            float jr = _jawRadius;
            float tall = wrapped ? jr * Math.Clamp(s.OpenSize, 0.5f, 2f) * Math.Clamp(s.OpenHeight, 0.5f, 2f) : jr;
            // (a thick shaft opens the jaw further still: up to a fifth more as it goes from ~2.8 to ~5 cm across)
            tall *= 1f + 0.2f * Math.Clamp(s.JawForSize, 0f, 1f) * Math.Clamp((jr / scale - 0.014f) / 0.011f, 0f, 1f);
            float need = (2f * (tall + lipDepth * scale) - gap) * Math.Clamp(s.JawOpen, 0f, 1.5f);
            // With the lips' live mesh the jaw does the opening (the shaft sits under the upper lip, see HeadTarget):
            // down by the shaft's whole thickness, less the little the upper lip lifts.
            if(wrapped)
                need = MathF.Max(0f, 2f * tall - UpperLipLift - gap) * Math.Clamp(s.JawOpen, 0f, 1.5f);
            // The jaw lowers further while the lower lip has to be stretched down round the shaft: otherwise the lip
            // is pulled down off the chin and hangs over it. Wound up slowly until the lip sits on the shaft with
            // little left to push (about a mm), and let go slowly when it's no longer needed.
            if(wrapped)
            {
                bool fresh = Environment.TickCount64 - Limber.Gpu.LipMesh.LowerLipPushAt < 500;
                float push = fresh ? Limber.Gpu.LipMesh.LowerLipPush : 0f;
                _jawExtra = Math.Clamp(_jawExtra + (push - 0.0015f * scale) * 0.06f, 0f, 0.012f * scale);
                // (off: the lip mesh carries the chin down with the lower lip instead; the jaw opening further only
                // made the mesh stretch the lip further)
                _jawExtra = 0f;
                JawNote = $"jaw opens {_jawExtra * 1000f / scale:0.0} mm extra for the lower lip (lip stretched down {push * 1000f:0.0} mm)";
            }
            else
                _jawExtra = 0f;
            float arm = Vector3.Distance(pivot.Position, l);
            if(need > 0f && arm > 1e-3f)
            {
                float angle = MathF.Min(MathF.Atan2(need, arm), 44f * MathF.PI / 180f) * blend;
                // Round the head's sideways axis, whichever way takes the lower lip away from the upper one.
                var side = Norm(Vector3.Cross(l - pivot.Position, u - l));
                var turn = Quaternion.CreateFromAxisAngle(side, angle);
                var moved = pivot.Position + Vector3.Transform(l - pivot.Position, turn);
                if(Vector3.Distance(moved, u) < gap)
                    turn = Quaternion.CreateFromAxisAngle(side, -angle);
                giver.SetPartialRotation(part, jaw, Quaternion.Normalize(turn * pivot.Rotation));
                _jawGap = arm * MathF.Sin(angle) / MathF.Max(0.01f, scale);
            }
        }

        // Lips: a round ring round the shaft. Each lip bone gets its own place on the circle: the corners at the
        // sides, the upper lip's bones spread evenly over the top half (left to right, as they are on the face) and
        // the lower lip's over the bottom, so the opening is a circle, not the stretched oval the bones would make
        // on their own. A little way out from the shaft (the lip's own thickness), pushed slightly forward (lips
        // pursed round it) and pulled along by the stroke (grip).
        // With the face's own open-mouth shapes on (the lips' live mesh), those shape the lips: the lip bones stay out.
        bool shaped = s.LipMesh && Limber.Gpu.LipMesh.HasShapes && Limber.Gpu.LipMesh.Owner == _giver;
        float fit = shaped ? 0f : Math.Clamp(s.LipFit, 0f, 1f) * blend * near;
        float drag = Math.Clamp(_depthSpeed * shaft.Length * 0.06f * Math.Clamp(s.LipGrip, 0f, 1f), -0.007f, 0.007f) * scale;
        // Path: pushed in / pulled out by the depth's change, and each lip gripping the shaft until it slips.
        ActorSkeleton partner = default;
        bool gripping = _pathActive && near > 0.5f && s.LipGrip > 0f
            && ActorSkeleton.TryGet(_receiver, _receiverIndex, _cache, out partner) && partner.Info.Count > 0;
        if(!gripping)
            _anchors.Clear();
        float grip = Math.Clamp(s.LipGrip, 0f, 1f), slip = Math.Clamp(s.GripSlip, 0.001f, 0.02f) * scale;
        if(_pathActive)
            drag = _pushPull;
        // (The live lip mesh takes only the smooth push / pull: the grip's hold-then-slip jumped the lips a few mm at
        // every slip and pulled the inside of the mouth out round the shaft.)
        _centreGrip = 0f;
        if(fit > 0f)
        {
            // The mouth's centre again now the jaw is open (across the shaft only).
            var opened = Vector3.Zero;
            foreach(var b in lips)
                opened += giver.GetPartialFrame(part, b).Position;
            opened = opened / lips.Count - axisPoint;
            centre = axisPoint + opened - axis * Vector3.Dot(opened, axis);
            // The mouth's own up (upper lip over lower) and right, across the shaft.
            var up = upper >= 0 && lower >= 0
                ? giver.GetPartialFrame(part, upper).Position - giver.GetPartialFrame(part, lower).Position
                : Vector3.UnitY;
            up -= axis * Vector3.Dot(up, axis);
            up = up.LengthSquared() > 1e-10f ? Vector3.Normalize(up) : Norm(Vector3.UnitY - axis * axis.Y);
            var right = Norm(Vector3.Cross(up, axis));

            var corners = new List<(int Bone, float X)>();
            var tops = new List<(int Bone, float X)>();
            var bottoms = new List<(int Bone, float X)>();
            foreach(var b in lips)
            {
                var v = giver.GetPartialFrame(part, b).Position - centre;
                float x = Vector3.Dot(v, right), y = Vector3.Dot(v, up);
                string name = info.Names[b];
                if(name.StartsWith("j_f_lip", StringComparison.Ordinal))
                    corners.Add((b, x));
                else if(name.StartsWith("j_f_u", StringComparison.Ordinal) || (!name.StartsWith("j_f_d", StringComparison.Ordinal) && y >= 0f))
                    tops.Add((b, x));
                else
                    bottoms.Add((b, x));
            }
            tops.Sort((m1, m2) => m1.X.CompareTo(m2.X));
            bottoms.Sort((m1, m2) => m1.X.CompareTo(m2.X));
            MouthBones = $"Corners: {Names(corners)}\nUpper lip: {Names(tops)}\nLower lip: {Names(bottoms)}"
                + (jaw >= 0 ? "\nJaw: j_f_ago" : "\nJaw: (not found)");
            string Names(List<(int Bone, float X)> list) => list.Count == 0 ? "(none)" : string.Join(", ", list.ConvertAll(e => info.Names[e.Bone]));
            float thick = Math.Clamp(s.LipThickness, 0.5f, 2.5f);
            // Thicker lips: each lip bone bigger, and the ring out by the extra so the inside still meets the shaft.
            float ring = MathF.Max(0.002f, radius + lipDepth * scale * thick + s.Tightness * scale);
            float pout = Math.Clamp(s.Pout, 0f, 1f);
            float pursed = (0.002f + 0.008f * pout) * scale * fit;
            float roll = pout * 35f * MathF.PI / 180f * fit;
            float maxMove = 0.012f * scale;
            float roundness = Math.Clamp(s.Roundness, 0f, 1f), width = Math.Clamp(s.MouthWidth, 0.5f, 2f);
            var shape = s.LipShape;
            var dots = new List<LipDot>(lips.Count);
            void Place(int b, float angle, float grip)
            {
                var at = giver.GetPartialFrame(part, b).Position;
                float along = Vector3.Dot(at - centre, axis);
                string name = info.Names[b];
                Vector3 around;
                if(shape != null && shape.TryGetValue(name, out var mine) && mine is { Length: >= 2 })
                {
                    // Placed by hand in the mouth shape editor (x across, y up; 1 = the shaft's edge).
                    around = right * (mine[0] * width) + up * mine[1];
                    dots.Add(new LipDot(name, mine[0], mine[1], true));
                }
                else
                {
                    dots.Add(new LipDot(name, MathF.Cos(angle), MathF.Sin(angle), false));
                    // Round: the bone's own place on the circle; less round: nearer the angle it has on the face.
                    var off = at - centre;
                    float natural = MathF.Atan2(Vector3.Dot(off, up), Vector3.Dot(off, right));
                    float turn = MathF.IEEERemainder(angle - natural, MathF.PI * 2f);
                    angle = natural + turn * roundness;
                    around = right * (MathF.Cos(angle) * width) + up * MathF.Sin(angle);
                }
                var target = centre + around * ring + axis * (along * (1f - fit) + drag * grip - pursed);
                if(gripping)
                    target += axis * Grip(b, target, axis, slip, giver, partner) * Math.Clamp(s.LipGrip, 0f, 1f);
                // Never dragged far (a lip bone far off would pull the chin or cheek into a spike); this bone only,
                // so nothing hanging from it (chin, cheek) is pulled along.
                var move = (target - at) * fit;
                if(move.Length() > maxMove)
                    move *= maxMove / move.Length();
                giver.SetPartialPosition(part, b, at + move, children: false);
                var frame = giver.GetPartialFrame(part, b);
                // Pout: each lip rolled outward round the ring, so its inside (the lipstick) shows all the way round.
                if(roll > 0f)
                {
                    var rollAxis = Vector3.Cross(Norm(around), axis);
                    if(rollAxis.LengthSquared() > 1e-8f)
                        giver.SetPartialRotation(part, b, Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(rollAxis), roll) * frame.Rotation), children: false);
                }
                if(MathF.Abs(thick - 1f) > 1e-3f)
                    giver.SetPartialScale(part, b, giver.GetPartialScale(part, b) * (1f + (thick - 1f) * blend), children: false);
            }
            // The corners tucked in snug against the shaft (no gap or point showing from the side).
            float ringBefore = ring;
            ring = ringBefore * (1f - 0.12f * Math.Clamp(s.CornerTuck, 0f, 1f));
            foreach(var (b, x) in corners)
                Place(b, x >= 0f ? 0f : MathF.PI, 0.8f);
            ring = ringBefore;
            for(int i = 0; i < tops.Count; i++)
            {
                float t = (i + 1f) / (tops.Count + 1f);
                Place(tops[i].Bone, MathF.PI * (1f - t), 1f - 0.5f * MathF.Abs(2f * t - 1f));
            }
            for(int i = 0; i < bottoms.Count; i++)
            {
                float t = (i + 1f) / (bottoms.Count + 1f);
                Place(bottoms[i].Bone, MathF.PI * (1f + t), 1f - 0.5f * MathF.Abs(2f * t - 1f));
            }
            LipDots = dots.ToArray();
        }

        // Path: the teeth tucked up and back behind the lips, as far as the shaft's thickness needs (or as chosen).
        if(_pathActive && s.Teeth == OralTeeth.Tuck)
        {
            var mouthUp = upper >= 0 && lower >= 0
                ? giver.GetPartialFrame(part, upper).Position - giver.GetPartialFrame(part, lower).Position
                : Vector3.UnitY;
            mouthUp -= axis * Vector3.Dot(mouthUp, axis);
            mouthUp = mouthUp.LengthSquared() > 1e-10f ? Vector3.Normalize(mouthUp) : Norm(Vector3.UnitY - axis * axis.Y);
            TuckTeeth(giver, part, info, axisPoint, axis, mouthUp, radius, scale, blend * near, _bigness);
        }
        // Teeth out of sight: shrunk away into the mouth (the shaft would go right through them).
        else if(_pathActive ? s.Teeth == OralTeeth.Hide : s.HideTeeth)
        {
            for(int b = 0; b < info.Count; b++)
            {
                if(!info.Names[b].StartsWith("j_f_haguki", StringComparison.Ordinal))
                    continue;
                var frame = giver.GetPartialFrame(part, b);
                // (this bone only: the lower lip can hang from the lower teeth, and must stay where it is)
                // (moved well back into the mouth, out of sight behind the lips, and only a little smaller: shrunk to
                // nothing, the lip vertices that share the teeth's weights collapsed into flaps. "axis" points into
                // the mouth here, toward the shaft's tip.)
                giver.SetPartialPosition(part, b, frame.Position + axis * 0.03f * scale * blend, children: false);
                giver.SetPartialScale(part, b, giver.GetPartialScale(part, b) * (1f - 0.3f * blend), children: false);
            }
        }

        // Cheeks drawn in on the way out.
        float suck = Math.Clamp(s.Suction, 0f, 1f) * blend * Math.Clamp(_depthSpeed * 4f, -1f, 0f) * -1f;
        if(suck > 0f)
        {
            for(int b = 0; b < info.Count; b++)
            {
                if(!info.Names[b].StartsWith("j_f_hoho", StringComparison.Ordinal))
                    continue;
                var at = giver.GetPartialFrame(part, b).Position;
                var v = at - axisPoint;
                var radial = v - axis * Vector3.Dot(v, axis);
                if(radial.LengthSquared() < 1e-10f)
                    continue;
                giver.SetPartialPosition(part, b, at - Vector3.Normalize(radial) * 0.004f * scale * suck);
            }
        }

        HandLips(giver, shaft, s, blend);
        SwellThroat(giver, shaft, s, blend, scale);
        CloseEyes(giver, part, info, s, blend, scale);
        if(HideHairForShots)
            ShrinkHair(giver);
    }

    // ---- Bench export: one moment of the scene, for testing the lips offline

    /// <summary>
    /// Saves what the lips work from right now into the plugin's own folder (Bench/&lt;time&gt;): the face model file,
    /// the face bones' rest and posed matrices, the shaft (line and thickness), the partner's model files that hold
    /// the shaft with its bones' rest and posed matrices, and the settings. Game paths only (no folders, no names).
    /// Call on the framework thread (from the window), with Oral running.
    /// </summary>
    public string ExportBench()
    {
        try
        {
            if(!_running)
                return "Start Oral first.";
            var cache = new SkeletonInfoCache();
            if(!ActorSkeleton.TryGet(_giver, _giverIndex, cache, out var giver))
                return "Can't read the character's skeleton.";
            ActorSkeleton.TryGet(_receiver, _receiverIndex, cache, out var receiver);
            var face = Limber.Gpu.LipMesh.FaceModel;
            var frame = Limber.Gpu.LipMesh.LastFrame;
            var bones = Limber.Gpu.LipMesh.Bones;
            if(face == null || frame == null || bones == null)
                return "The lips' live mesh isn't running (turn on \"Lips wrap the shaft\").";
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            var dir = System.IO.Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "Bench", stamp);
            System.IO.Directory.CreateDirectory(dir);

            static float[] M(Matrix4x4 m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];
            static float[] V(Vector3 v) => [v.X, v.Y, v.Z];
            static string GamePath(string file)
            {
                var f = file.Replace('\\', '/');
                int at = f.IndexOf("chara/", StringComparison.OrdinalIgnoreCase);
                return at >= 0 ? f[at..] : System.IO.Path.GetFileName(f);
            }
            Matrix4x4 Posed(ActorSkeleton sk, string name)
            {
                Frame f;
                Vector3 size;
                if(sk.TryFindExtraBone(name, cache, out int part, out int pb))
                {
                    f = sk.GetPartialFrame(part, pb);
                    size = sk.GetPartialScale(part, pb);
                }
                else if(sk.Info.IndexOf(name) is int body and >= 0)
                {
                    f = sk.GetModelFrame(body);
                    size = sk.GetModelScale(body);
                }
                else
                    return Matrix4x4.Identity;
                return Matrix4x4.CreateScale(size) * Matrix4x4.CreateFromQuaternion(f.Rotation) * Matrix4x4.CreateTranslation(f.Position);
            }

            System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, "face.mdl"), face.Value.Data);
            var faceBones = new Dictionary<string, object>();
            foreach(var name in bones)
                faceBones[name] = new { rest = M(RestMatrix(giver, name)), posed = M(Posed(giver, name)) };

            // The partner: the model files that hold the shaft, and every bone they use.
            var partner = new List<object>();
            var partnerBones = new Dictionary<string, object>();
            if(receiver.Info != null && receiver.Info.Count > 0)
            {
                var drawObject = (nint)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)_receiver)->DrawObject;
                int index = 0;
                foreach(var (slot, file) in Limber.Gpu.LiveMesh.ModelFiles(drawObject))
                {
                    var data = ReadFile(file);
                    if(data == null)
                        continue;
                    List<(Vector3 Position, string[] Bones, float[] Weights)> found;
                    try
                    {
                        found = Limber.BodyRig.MdlRigger.WeightedVertices(data, n => n.StartsWith("iv_ochinko_", StringComparison.Ordinal), 0.3f);
                    }
                    catch
                    {
                        continue;
                    }
                    if(found.Count == 0)
                        continue;
                    string name = $"partner{index++}.mdl";
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, name), data);
                    partner.Add(new { file = name, gamePath = GamePath(file), slot, body = Limber.BodyRig.Deformers.BodyOf(file) });
                    foreach(var (_, names, _) in found)
                        foreach(var b in names)
                            if(!partnerBones.ContainsKey(b))
                                partnerBones[b] = new { rest = M(RestMatrix(receiver, b)), posed = M(Posed(receiver, b)) };
                }
            }

            var shaftLine = new List<float[]>();
            foreach(var v in frame.Shaft)
                shaftLine.Add(V(v));
            var s = _settings();
            // (the settings without who's in the scene)
            var settings = Newtonsoft.Json.Linq.JObject.FromObject(s);
            foreach(var key in new[] { "Giver", "GiverIndex", "Receiver", "ReceiverIndex" })
                settings.Remove(key);
            var doc = new
            {
                version = 1,
                face = new { file = "face.mdl", gamePath = GamePath(face.Value.File), bones = faceBones },
                giver = new { modelToWorld = M(giver.ModelToWorld), rootScale = V(giver.RootScale) },
                receiver = receiver.Info != null && receiver.Info.Count > 0
                    ? new { modelToWorld = M(receiver.ModelToWorld), rootScale = V(receiver.RootScale), body = BodyId(_receiver) }
                    : null,
                partner,
                partnerBones,
                shaft = new { line = shaftLine, radius = frame.Radius, measured = s.MeasureShaft },
                frame = new { seal = frame.Seal, forward = frame.Forward, openWidth = frame.OpenWidth, openHeight = frame.OpenHeight, cheekPuff = frame.CheekPuff, jawGap = frame.JawGap },
                settings,
                status = Limber.Gpu.LipMesh.Status,
            };
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "frame.json"),
                Newtonsoft.Json.JsonConvert.SerializeObject(doc, Newtonsoft.Json.Formatting.Indented));
            return $"Saved for the bench: Bench/{stamp} (in Limber's plugin folder).";
        }
        catch(Exception e)
        {
            return "Couldn't save: " + e.Message;
        }
    }

    // ---- The lips' live mesh (Limber.Gpu.LipMesh): this frame's face matrices and the shaft, for the render thread

    private string[]? _lipRestFor;
    private Matrix4x4[] _lipRestInverse = [];
    private float _jawGap; // how far the jaw bone drops the lower lip this frame (model metres)
    private float _bigness; // 0..1: how big the shaft is for the mouth (eased)
    private float _bigSteady; // the same over a few strokes (for the head's tilt: it doesn't change with every stroke)
    private const float UpperLipLift = -0.004f; // how far the upper lip lifts round the shaft (model metres; below 0: the shaft sits a little under the lips' middle, so the upper lip isn't pushed up to the nose)
    private long _nextLipTry;
    private string _lipTried = ""; // the face model the lips' live mesh last tried to start on

    private void HandLips(in ActorSkeleton giver, in Shaft shaft, OralSettings s, float blend)
    {
        var bones = Limber.Gpu.LipMesh.Bones;
        if(bones == null || Limber.Gpu.LipMesh.Owner != _giver || !s.LipMesh)
            return;
        if(!ReferenceEquals(_lipRestFor, bones))
        {
            _lipRestInverse = new Matrix4x4[bones.Length];
            for(int i = 0; i < bones.Length; i++)
                _lipRestInverse[i] = Matrix4x4.Invert(RestMatrix(giver, bones[i]), out var inv) ? inv : Matrix4x4.Identity;
            _lipRestFor = bones;
        }
        var skinning = new Matrix4x4[bones.Length];
        for(int i = 0; i < bones.Length; i++)
        {
            Frame frame;
            Vector3 size;
            if(giver.TryFindExtraBone(bones[i], _cache, out int p, out int b))
            {
                frame = giver.GetPartialFrame(p, b);
                size = giver.GetPartialScale(p, b);
            }
            else if(giver.Info.IndexOf(bones[i]) is int body and >= 0)
            {
                frame = giver.GetModelFrame(body);
                size = giver.GetModelScale(body);
            }
            else
            {
                skinning[i] = Matrix4x4.Identity;
                continue;
            }
            if(bones[i] == "j_f_dmlip_01_l")
                LipBoneNote = $"{bones[i]} at hand {giver.ModelToWorldPoint(frame.Position).X:0.0000} {giver.ModelToWorldPoint(frame.Position).Y:0.0000} {giver.ModelToWorldPoint(frame.Position).Z:0.0000}";
            var now = Matrix4x4.CreateScale(size) * Matrix4x4.CreateFromQuaternion(frame.Rotation) * Matrix4x4.CreateTranslation(frame.Position);
            skinning[i] = _lipRestInverse[i] * now;
        }
        float unit = 1f / MathF.Max(0.01f, giver.RootScale.Y);
        // (the head moved with its mouth: the lips are fitted to the shaft moved the same way, so they keep their
        // place on the face instead of reaching back over to it)
        var shift = Vector3.Zero;
        if((s.HeadMouthRight != 0f || s.HeadMouthUp != 0f) && TryMouth(giver, out _, out var mouthForward, out var mouthUp, out var headFrame, out _))
        {
            var mouthRight = Norm(Vector3.Cross(mouthUp, mouthForward));
            shift = Vector3.Transform(mouthRight * s.HeadMouthRight + mouthUp * s.HeadMouthUp, headFrame.Rotation) * blend;
        }
        var line = new Vector3[shaft.Points.Length];
        var radii = new float[shaft.Points.Length];
        float fallback = MathF.Max(0.004f, s.Thickness);
        for(int i = 0; i < line.Length; i++)
        {
            line[i] = giver.WorldToModelPoint(shaft.Points[i]) + shift;
            radii[i] = shaft.Radii != null ? shaft.Radii[i] * unit : fallback * (i == line.Length - 1 ? 0.5f : 1f);
            radii[i] = MathF.Max(0.002f, radii[i] + s.Tightness);
        }
        // Led / held back along the shaft's motion relative to the head (the lips are drawn a frame off the fit).
        if(giver.Info.IndexOf("j_kao") is int kao and >= 0)
        {
            var hf = giver.GetModelFrame(kao);
            var head = Matrix4x4.CreateFromQuaternion(hf.Rotation) * Matrix4x4.CreateTranslation(hf.Position);
            if(Matrix4x4.Invert(head, out var toHead))
            {
                var inHead = new Vector3[line.Length];
                for(int i = 0; i < line.Length; i++)
                    inHead[i] = Vector3.Transform(line[i], toHead);
                float lead = Math.Clamp(s.LipLead, -3f, 3f);
                if(lead != 0f && _lineInHead is { } before && before.Length == inHead.Length)
                    for(int i = 0; i < line.Length; i++)
                        line[i] = Vector3.Transform(inHead[i] + (inHead[i] - before[i]) * lead, head);
                _lineInHead = inHead;
            }
        }
        // The shaft's own skin round the mouth (giver model space), for the lips to wrap onto (only the measured shaft).
        Vector3[]? surface = null, surfaceNormals = null;
        if(s.LipSkinWrap && shaft.Measured && _shaftSkinWorld is { } skinWorld)
        {
            var near = new List<Vector3>(skinWorld.Length);
            foreach(var p in skinWorld)
                near.Add(giver.WorldToModelPoint(p) + shift);
            surface = near.Count > 0 ? near.ToArray() : null;
            // (the normals the same way: as directions, into the giver's model space)
            if(surface != null && _shaftSkinNormalWorld is { } nw && nw.Length == skinWorld.Length)
            {
                surfaceNormals = new Vector3[nw.Length];
                for(int i = 0; i < nw.Length; i++)
                {
                    var d = giver.WorldToModelPoint(skinWorld[i] + nw[i]) - giver.WorldToModelPoint(skinWorld[i]);
                    surfaceNormals[i] = d.LengthSquared() > 1e-12f ? Vector3.Normalize(d) : Vector3.Zero;
                }
            }
        }
        Limber.Gpu.LipMesh.Hand(new Limber.Gpu.LipMesh.Frame
        {
            Surface = surface,
            SurfaceNormals = surfaceNormals,
            Skinning = skinning,
            Shaft = line,
            Radius = radii,
            Seal = Math.Clamp(s.LipSeal, 0f, 1f) * blend,
            Smooth = Math.Clamp(s.LipSmooth, 0f, 1f),
            Roll = Math.Clamp(s.LipRoll, 0f, 1.5f),
            Ease = Math.Clamp(s.LipEase, 1f, 200f),
            CornerForward = Math.Clamp(s.CornerForward, -0.005f, 0.01f),
            Margin = Math.Clamp(s.LipMargin, 0f, 0.005f),
            Firmness = Math.Clamp(s.LipFirmness, 0f, 1f),
            Forward = (0.001f + 0.005f * Math.Clamp(s.Pout, 0f, 1.5f)) * blend,
            Suck = 0.008f * Math.Clamp(s.LipSuck, 0f, 1.5f) * _suckNow * blend,
            OpenWidth = Math.Clamp(s.OpenSize, 0.5f, 2f) * Math.Clamp(s.OpenWidth, 0.5f, 2f),
            OpenHeight = Math.Clamp(s.OpenSize, 0.5f, 2f) * Math.Clamp(s.OpenHeight, 0.5f, 2f),
            JawGap = _jawGap,
            // (Path: fuller the deeper it is in the mouth)
            CheekPuff = 0.009f * _bigness * Math.Clamp(s.Cheeks, 0f, 1.5f) * blend
                * (_pathActive && _back > 1e-3f ? 0.4f + 0.6f * Smoother(_inside / _back) : 1f) * (1f - _suckNow)
                // (and hollowed on the way out, sucking)
                - 0.005f * Math.Clamp(s.Suction, 0f, 1f) * _suckNow * blend,
            // the lips held by the shaft: pulled out with it on the way out, tucked in on the way in
            // (Path: pushed / pulled by the change in depth, and gripping until they slip)
            Drag = _pathActive
                // (a few mm at most: pulled further, the inside of the mouth came out round the shaft as a sleeve)
                // (pushed in less, and not at all once it's down the throat: there the lips were shoved back into
                // the mouth and the whole mouth looked pushed in)
                ? -Math.Clamp(_pushPull + _centreGrip, -0.0025f,
                    0.0012f * (1f - Smoother((_inside - _back) / MathF.Max(0.01f, 0.03f * MathF.Max(0.5f, giver.RootScale.Y))))) * blend
                : -Math.Clamp(_depthSpeed * shaft.Length * 0.06f * Math.Clamp(s.LipGrip, 0f, 1f), -0.007f, 0.007f) * blend,
        });
        _lipsHanded = true;
    }

    // A bone's rest-pose matrix in model space: a body bone from the body's reference pose; a face (or other extra
    // skeleton) bone from that skeleton's reference pose, hung from the body's copy of its root bone.
    public static Matrix4x4 RestMatrix(ActorSkeleton sk, string name)
    {
        static Matrix4x4 Local(FFXIVClientStructs.Havok.Common.Base.Math.QsTransform.hkQsTransformf t)
        {
            var position = *(Vector3*)&t.Translation;
            var rotation = Quaternion.Normalize(*(Quaternion*)&t.Rotation);
            var scale = *(Vector3*)&t.Scale;
            return Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);
        }
        Matrix4x4 Body(int bone)
        {
            var reference = sk.Pose->Skeleton->ReferencePose;
            var m = Matrix4x4.Identity;
            var chain = new List<int>();
            for(int b = bone; b >= 0; b = sk.Info.ParentOf(b))
                chain.Add(b);
            for(int i = chain.Count - 1; i >= 0; i--)
                if(chain[i] < reference.Length)
                    m = Local(reference[chain[i]]) * m;
            return m;
        }
        int index = sk.Info.IndexOf(name);
        if(index >= 0 && !ActorSkeleton.IsSkeletonModBone(name))
            return Body(index);
        for(int p = 1; p < sk.PartialCount; p++)
        {
            var pose = sk.PartialPose(p);
            var info = pose == null ? null : sk.PartialInfo(p, new SkeletonInfoCache());
            int bone = info?.IndexOf(name) ?? -1;
            if(bone < 0 || pose->Skeleton == null)
                continue;
            var reference = pose->Skeleton->ReferencePose;
            var chain = new List<int>();
            for(int b = bone; b >= 0; b = info!.ParentOf(b))
                chain.Add(b);
            // The root: where the body's copy of it rests (or the body bone this skeleton hangs from).
            int root = chain[^1];
            int bodyRoot = sk.Info.IndexOf(info!.Names[root]);
            if(bodyRoot < 0)
                bodyRoot = sk.PartialParentBone(p);
            var m = bodyRoot >= 0 ? Body(bodyRoot) : (root < reference.Length ? Local(reference[root]) : Matrix4x4.Identity);
            for(int i = chain.Count - 2; i >= 0; i--)
                if(chain[i] < reference.Length)
                    m = Local(reference[chain[i]]) * m;
            return m;
        }
        return index >= 0 ? Body(index) : Matrix4x4.Identity;
    }

    /// <summary>Render thread: start / stop the lips' live mesh with Oral, and run it.</summary>
    public void UpdateLipMesh()
    {
        var s = _settings();
        bool want = s.MouthRig && s.LipMesh && _running && _blend > 0f;
        if(!want)
        {
            if(Limber.Gpu.LipMesh.Running)
                Limber.Gpu.LipMesh.Stop();
            _lipTried = "";
            return;
        }
        if(Limber.Gpu.LipMesh.Owner != _giver)
        {
            // Starting means searching the face model's memory (slow): once per face model, not over and over.
            long now = Environment.TickCount64;
            if(now >= _nextLipTry)
            {
                _nextLipTry = now + 1000;
                var drawObject = (nint)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)_giver)->DrawObject;
                string face = "";
                foreach(var (_, file) in Limber.Gpu.LiveMesh.ModelFiles(drawObject))
                    if(Limber.Gpu.LipMesh.IsFace(file))
                        face = file;
                string key = _giver + "|" + face;
                if(drawObject != 0 && face.Length > 0 && key != _lipTried)
                {
                    _lipTried = key;
                    Limber.Gpu.LipMesh.Start(_giver, drawObject, ReadFile);
                }
            }
        }
        else
        {
            _lipTried = "";
            // A change of looks on the same character (another face, a redraw) leaves the live mesh on a face model
            // no longer drawn: the lips went back to plain. Checked once a second; started again on the new one.
            long now = Environment.TickCount64;
            if(now >= _nextLipCheck)
            {
                _nextLipCheck = now + 1000;
                var drawObject = (nint)((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)_giver)->DrawObject;
                string face = "";
                if(drawObject != 0)
                    foreach(var (_, file) in Limber.Gpu.LiveMesh.ModelFiles(drawObject))
                        if(Limber.Gpu.LipMesh.IsFace(file))
                            face = file;
                if(drawObject != Limber.Gpu.LipMesh.DrawObject || (face.Length > 0 && face != Limber.Gpu.LipMesh.FaceFile))
                {
                    Limber.Gpu.LipMesh.Stop();
                    _nextLipTry = 0;
                    return;
                }
            }
        }
        Limber.Gpu.LipMesh.Update();
    }
}
