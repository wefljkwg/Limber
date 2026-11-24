using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Numerics;
using Limber.Core;

namespace Limber.BodyRig;

/// <summary>
/// Soft breasts / soft testicles: moves a rig part's lattice bones (a 3 x 3 x 2 box per side). The whole part swings
/// as a weighted spring about its own bone (keeping its shape and volume), and each lattice point ripples around that
/// on springs to its neighbours, pushed out of capsules around the arms, hands and thighs, the floor, other
/// characters' hands, and props.
///
/// Runs in the bone update, after all posing (game animation, Koikatsu link, Limber's held bones), so it reacts to
/// the final motion. Characters without the rig bones are untouched.
/// </summary>
public sealed unsafe class SoftBody
{
    private readonly RigPart _part;
    private readonly int Side; // grid points per side
    // Substep length. The integration (symplectic Euler) is stable while h * omega < 2; the stiffest mode here
    // (anchorK 420 plus linkK 900 over up to 8 neighbours, at the lightest weight) has omega of at most about 125 rad/s,
    // so 1/120 s keeps h * omega near 1. Enough substeps are always taken to stay at or below this step.
    private const float MaxStep = 1f / 120f;
    private const int MaxSteps = 32; // 32 / 120 s covers everything below the 0.25 s reset threshold

    // Grid neighbours (structural + diagonal), computed once.
    private readonly (int A, int B)[] Links;
    private readonly int _maxNeighbours; // most links on any one point (for the stability cap)

    private sealed class Breast
    {
        public readonly int[] Bones;
        public readonly int[] Parents;
        public readonly Vector3[] RestLocal;
        public Vector3 Origin; // the part's own bone (world)
        public readonly Vector3[] Settled; // slow average of each point's offset (sag, held shape)
        public readonly Vector3[] Display; // what's written: the wobble around Settled, amplified
        public readonly Vector3[] Position; // world
        public readonly Vector3[] Velocity;
        public readonly Vector3[] Target;   // world, where the body puts each point this frame
        public readonly Vector3[] PrevTarget; // world, Target of the previous simulated frame
        public readonly Vector3[] Goal;     // world, where the swing puts each point this frame
        public readonly Vector3[] PrevGoal;
        public readonly Vector3[] RestTarget; // Target before the shape sliders / blend shapes
        // The nipple bone (-1 = none): carried by the lattice around it (fixed corner weights), sized by the shapes.
        public int NippleBone = -1, NippleParent = -1;
        public Vector3 NippleRestLocal, NippleRest;
        public (int Index, float W)[] NippleCorners = [];
        public Vector3 Swing, SwingVelocity, SwingSettled; // the whole breast's swing (its centre), world
        public Vector3 PrevTip, PrevPivot;
        public bool Started;
        // For each point and prop nearby: the side of the prop the point was on (out from its centre line).
        // A point found inside goes back out on that side, so a thin prop moving fast never lets it slip
        // through, and a hand pressing in keeps pushing it the way it's going.
        public readonly Dictionary<(Guid Prop, int Point), Vector3> PropSide = new();
        // How far props have turned the whole breast away (about its base), carried from frame to frame.
        public Quaternion PropTurn = Quaternion.Identity;
        // How far it's flattened on the floor (1 = not at all), eased from frame to frame.
        public float Squash = 1f;
        public float[]? Part; // the butt: how far each row and layer of the cheek is held away from the middle by a prop (m)
        public Vector3 SquashAxis = Vector3.UnitY, SquashRise;

        public Breast(int n)
        {
            Bones = new int[n];
            Parents = new int[n];
            RestLocal = new Vector3[n];
            Settled = new Vector3[n];
            Display = new Vector3[n];
            Position = new Vector3[n];
            Velocity = new Vector3[n];
            Target = new Vector3[n];
            PrevTarget = new Vector3[n];
            Goal = new Vector3[n];
            PrevGoal = new Vector3[n];
            RestTarget = new Vector3[n];
        }
    }

    private sealed class State
    {
        public SkeletonInfo? Info;
        public VirtualRig? Rig; // the live rig's bones it was mapped to (null: the skeleton's own)
        public readonly Breast Left, Right;
        public State(int n)
        {
            Left = new Breast(n);
            Right = new Breast(n);
        }
        public long LastTicks;
        public Vector3 LastRoot;
        public float MoveSpeed; // how fast the character goes (eased), m/s
        public readonly Dictionary<int, (Vector3 P, Quaternion R)> HeldLocal = new(); // the mod's bones under their parents, smoothed
        public int SeenFrame;
        public Vector3 SacShift; // testicles: how far the whole sac is moved out of the way of props (eased)
    }

    private readonly struct Capsule
    {
        public readonly Vector3 A, B;
        public readonly float Radius;
        public readonly nint Owner; // (hands: whose)
        public Capsule(Vector3 a, Vector3 b, float radius, nint owner = 0) { A = a; B = b; Radius = radius; Owner = owner; }
        public Capsule Grown(float scale, float add) => new(A, B, Radius * scale + add, Owner);
    }

    // This character's collision settings while it's simulated (Body > Physics collisions), and who it is.
    private CollisionSettings _col = new();
    // Collisions inside the substeps: the share of a 60 fps frame one Collide call stands for (scales friction so
    // the total per second is what it was at 60 fps), and 1 / the substep's length (static friction). Both 0 for the
    // last pass after the substeps (push out only: friction was already given in the substeps).
    private float _frictionShare = 1f, _invStep;
    private bool _countHits = true;
    // Below this speed (m/s) into a collider nothing bounces back off it (no low-speed jitter), whatever Rebound says.
    private const float NoBounceSpeed = 0.3f;
    private nint _self;

    private readonly Dictionary<nint, State> _states = new();
    private readonly List<Capsule> _capsules = new();
    private readonly List<Capsule> _otherHands = new();
    private readonly SkeletonInfoCache _infoCache = new();
    private int _frame;

    /// <summary>Characters to consider this frame (set from the framework thread).</summary>
    public volatile (nint Address, ushort Index)[] Candidates = Array.Empty<(nint, ushort)>();

    public Func<SoftBodySettings> Settings = () => new SoftBodySettings();
    /// <summary>The Body physics switch (off: no soft body at all).</summary>
    public static Func<bool> On = () => true;

    /// <summary>A region part (the belly): how grown each character's is now (0 = as modelled, 1 = a full-term
    /// pregnant belly; below 0 flatter) and its shape (-1 rounder and wider .. +1 more forward). Set by the plugin
    /// (Limber Animations' expansion), read in the bone update.</summary>
    public Func<nint, (float Amount, float Shape)> Growth = _ => (0f, 0f);
    /// <summary>Anyone's belly is grown (it's shown then even with the physics off).</summary>
    public Func<bool> Growing = () => false;

    /// <summary>Props (pill-shaped colliders) placed this frame; always collided with, whatever the Collisions setting.</summary>
    public Func<PropWorld[]> Props = () => [];

    /// <summary>Props that don't push the bones right now (a hand that's grabbing: its fingers would push the breast
    /// away from themselves and chase it).</summary>
    public Func<PropWorld, bool> Skip = _ => false;

    /// <summary>Hands locked onto the breasts right now: whose hand, which (0 left, 1 right), where it is (world), how
    /// strongly, and whether it carries the whole breast (else just the part under it). Set by the plugin.</summary>
    public Func<(nint Owner, int Side, Frame Hand, float Strength, bool Whole)[]> LockedHands = () => [];
    private (nint Owner, int Side, Frame Hand, float Strength, bool Whole)[] _locks = [];
    // Per lock and breast: where each grid point was in the hand's own space when it locked, and how much it follows.
    private readonly Dictionary<(nint Breasts, int Breast, nint Owner, int Side), (Vector3[] Local, float[] Weight, bool Whole)> _held = new();
    private readonly HashSet<(nint, int, nint, int)> _heldSeen = new();
    // Grid points within this of the hand follow it fully, fading out to nothing at LockFar (m).
    private const float LockNear = 0.06f, LockFar = 0.16f;
    // Whole breast: the breast nearest the hand is taken if any of it is within this of the hand (m).
    private const float LockWholeReach = 0.15f;

    /// <summary>How hard props push the bones (1 = all the way out, 0 = not at all).</summary>
    public Func<float> BoneStrength = () => 1f;
    private float _boneStrength = 1f;
    private float _contactShare = 1f; // (this run's share of a frame's contact push; see Shared)

    // A per-frame amount (0..1) as one run's share of it: the same total after all of a frame's runs.
    private float Shared(float perFrame)
        => perFrame >= 1f ? 1f : perFrame <= 0f ? 0f : 1f - MathF.Pow(1f - perFrame, _contactShare);
    private PropWorld[] _props = [];
    // How far the skin sits beyond a grid point (the bones are just inside the surface): props collide with
    // that, so they meet the skin instead of passing through it to reach the bones.
    private float _skin;

    public RigPart Part => _part;

    // Points on the part's surface (the front half of an ellipsoid filling the lattice box), each a fixed blend of
    // the 8 lattice bones around it, so it follows the bones the same way the mesh does. Props collide with these,
    // not with the bones themselves (the bones are a box around the part, far apart: corners stuck out past the
    // skin and a finger slipped in between them).
    private readonly (int[] Node, float[] W)[] _surface;
    private const float SurfaceSkin = 0.004f;

    /// <summary>Last frame's collision surface points and body capsules (world), for the "Show body colliders" view.</summary>
    public volatile Vector3[] DebugSurface = [];
    public volatile (Vector3 A, Vector3 B, float R)[] DebugCapsules = [];
    private readonly List<Vector3> _debugSurface = new();
    /// <summary>Last frame's resting surface points (world, where the body puts them: no collisions or jiggle), for
    /// grabbing fingers when the live mesh isn't running.</summary>
    public volatile Vector3[] GrabSurface = [];
    public volatile Vector3[] GrabNormals = [];
    private readonly List<Vector3> _grabSurface = new();
    private readonly List<Vector3> _grabNormals = new();

    /// <summary>
    /// Per character, last frame: how far each grid bone (and the nipple bone) was moved off its resting spot by the
    /// physics (jiggle, collisions), in model space, by bone name. Taken back out, what's left is the shape the
    /// sliders give it, steady: what grabbing fingers hold onto.
    /// </summary>
    public volatile Dictionary<nint, Dictionary<string, Vector3>> Shifts = new();
    private Dictionary<nint, Dictionary<string, Vector3>> _shiftsBuilding = new();

    // Diagnostics for the Rigging tab: characters simulated in the last update, and the largest movement shown.
    public volatile int LastCount;
    public volatile float LastMove;
    private int _count;
    private float _move;
    public long LastTicks;

    public SoftBody(RigPart part)
    {
        _part = part;
        Side = part.PerSide;
        Links = BuildLinks(part);
        var count = new int[part.PerSide];
        foreach (var (a, b) in Links)
        {
            count[a]++;
            count[b]++;
        }
        _maxNeighbours = Math.Max(1, count.Length > 0 ? count.Max() : 1);
        Mobility = BuildMobility(part);
        _surface = BuildSurface(part);
    }

    private static (int[] Node, float[] W)[] BuildSurface(RigPart part)
    {
        if (!part.Lattice || !part.BackLayerBones || part.Rows < 2 || part.Columns < 2 || part.Layers < 2)
            return [];
        var list = new List<(int[], float[])>();
        const int Rings = 7, Around = 14;
        const float Fill = 0.97f;
        void Add(float u, float v, float w)
        {
            // Lattice coordinates (u, v across, -0.5..0.5; w from the back face 0 to the front 1) to the cell's corners.
            float cu = (u + 0.5f) * (part.Columns - 1), cv = (0.5f - v) * (part.Rows - 1), cw = w * (part.Layers - 1);
            int iu = Math.Min((int)cu, part.Columns - 2), iv = Math.Min((int)cv, part.Rows - 2), iw = Math.Min((int)cw, part.Layers - 2);
            float fu = cu - iu, fv = cv - iv, fw = cw - iw;
            var nodes = new int[8];
            var weights = new float[8];
            int k = 0;
            for (int a = 0; a < 2; a++)
                for (int b = 0; b < 2; b++)
                    for (int e = 0; e < 2; e++)
                    {
                        nodes[k] = (iw + e) * part.PerLayer + (iv + b) * part.Columns + (iu + a);
                        weights[k] = (a == 1 ? fu : 1f - fu) * (b == 1 ? fv : 1f - fv) * (e == 1 ? fw : 1f - fw);
                        k++;
                    }
            list.Add((nodes, weights));
        }
        for (int ring = 1; ring <= Rings; ring++)
        {
            float th = MathF.PI / 2f * ring / Rings; // from the front to the side
            for (int j = 0; j < Around; j++)
            {
                float ph = MathF.Tau * j / Around;
                Add(0.5f * MathF.Sin(th) * MathF.Cos(ph) * Fill, 0.5f * MathF.Sin(th) * MathF.Sin(ph) * Fill, MathF.Max(0f, MathF.Cos(th) * Fill));
            }
        }
        Add(0f, 0f, Fill);
        return list.ToArray();
    }

    private static Vector3 At(Vector3[] nodes, in (int[] Node, float[] W) point)
    {
        var p = Vector3.Zero;
        for (int k = 0; k < point.Node.Length; k++)
            p += nodes[point.Node[k]] * point.W[k];
        return p;
    }

    /// <summary>
    /// Pushes the surface points out of the props by moving the lattice bones under them (each bone by the
    /// weighted average of the pushes of the points it carries, less at the rim). Out on the side each point was
    /// on before (or came from, if it went right across a thin prop in one frame), so it never flips through.
    /// </summary>
    /// <summary>Last frame: how many colliders could push this part (Bone collision on), and how many surface points they
    /// were pushing (0: none touching).</summary>
    public int LastProps { get; private set; }
    public int LastPropHits { get; private set; }
    private int _propsSeen, _propHits;

    private readonly List<(Guid Prop, (int[] Node, float[] W) Point)> _contacts = new();
    private Vector3[] _surfaceAt = [];

    /// <summary>
    /// For each round prop near the surface: a surface point right under where it comes closest, blended (by inverse
    /// square distance) from the four surface points nearest that spot. The fixed surface points are a few cm apart at
    /// the sides; a finger-sized prop pushed straight in passes between them and only shoves them aside.
    /// </summary>
    private List<(Guid Prop, (int[] Node, float[] W) Point)> ContactPoints(Breast breast, Vector3[] nodes)
    {
        _contacts.Clear();
        if (_surface.Length < 4 || _props.Length == 0)
            return _contacts;
        if (_surfaceAt.Length != _surface.Length)
            _surfaceAt = new Vector3[_surface.Length];
        for (int j = 0; j < _surface.Length; j++)
            _surfaceAt[j] = At(nodes, _surface[j]);
        Span<int> near = stackalloc int[4];
        Span<float> nearD = stackalloc float[4];
        var weights = new Dictionary<int, float>();
        foreach (var prop in _props)
        {
            if (prop.BoneStrength <= 0f || prop.IsBox)
                continue;
            float radius = prop.Radius * prop.BoneStrength * BoneShare(breast, prop) + SurfaceSkin;
            int best = -1;
            float bestGap = float.MaxValue;
            for (int j = 0; j < _surface.Length; j++)
            {
                float g = prop.Gap(_surfaceAt[j], out _, out _);
                if (g < bestGap)
                {
                    bestGap = g;
                    best = j;
                }
            }
            if (best < 0 || bestGap > radius + 0.03f)
                continue;
            prop.Gap(_surfaceAt[best], out var core, out _);
            for (int k = 0; k < 4; k++)
            {
                near[k] = -1;
                nearD[k] = float.MaxValue;
            }
            for (int j = 0; j < _surface.Length; j++)
            {
                float d = Vector3.DistanceSquared(_surfaceAt[j], core);
                for (int k = 0; k < 4; k++)
                    if (d < nearD[k])
                    {
                        for (int m = 3; m > k; m--)
                        {
                            nearD[m] = nearD[m - 1];
                            near[m] = near[m - 1];
                        }
                        nearD[k] = d;
                        near[k] = j;
                        break;
                    }
            }
            weights.Clear();
            float total = 0f;
            for (int k = 0; k < 4; k++)
            {
                if (near[k] < 0)
                    continue;
                float w = 1f / (nearD[k] + 1e-6f);
                total += w;
                var sp = _surface[near[k]];
                for (int m = 0; m < sp.Node.Length; m++)
                    weights[sp.Node[m]] = (weights.TryGetValue(sp.Node[m], out var had) ? had : 0f) + w * sp.W[m];
            }
            if (total <= 0f || weights.Count == 0)
                continue;
            var nodeList = new int[weights.Count];
            var wList = new float[weights.Count];
            int i = 0;
            foreach (var (node, w) in weights)
            {
                nodeList[i] = node;
                wList[i] = w / total;
                i++;
            }
            _contacts.Add((prop.Id, (nodeList, wList)));
        }
        return _contacts;
    }

    /// <summary>
    /// How much of a round prop the bones keep out of (its radius times this). The lattice's bones are a hand's width
    /// apart: giving way to something much thinner than that moves the whole part (a fingertip at the base of a breast
    /// carried the nipple off 2 cm, and the dent was as deep 4 cm away as under the finger). So a thin prop pushes the
    /// bones only with its core, as it goes deep, and the skin is pressed round the rest of it where it touches
    /// (Mesh collision). All of it for a prop as wide as the bones' spacing, a box, or one with Mesh collision off.
    /// </summary>
    private float BoneShare(Breast breast, in PropWorld prop)
    {
        if (prop.IsBox || !prop.Mesh || prop.MeshStrength <= 0f)
            return 1f;
        float spacing = SkinDepth(breast) * 2f;
        float x = Math.Clamp((prop.Radius - 0.15f * spacing) / (0.45f * spacing), 0f, 1f);
        return 0.2f + 0.8f * x * x * (3f - 2f * x);
    }

    // The middle of the breast at rest (its lattice's average).
    private static Vector3 Middle(Breast breast)
    {
        var m = Vector3.Zero;
        foreach (var p in breast.Target)
            m += p;
        return breast.Target.Length > 0 ? m / breast.Target.Length : m;
    }

    /// <summary>
    /// How far a surface point inside a round prop is pushed: into the body (toward the breast's middle, from where the
    /// point rests) until it's clear of the prop, when that's no deeper than the skin gives; else straight out of the
    /// prop the way <paramref name="normal"/> says. Pushed straight out, the points on a finger's sides went sideways,
    /// the breast slid away from under the finger and never dented; pushed in, they dimple round its tip.
    /// (Not when the prop's core lies deeper in the body than the point: something inside it, a thigh in a squat, say.)
    /// </summary>
    private Vector3 SurfacePush(Breast breast, in PropWorld prop, in (int[] Node, float[] W) sp, Vector3 point, float radius,
        Vector3 core, Vector3 normal, Vector3 middle)
    {
        if (!prop.IsBox)
        {
            var inward = middle - At(breast.Target, sp);
            float len = inward.Length();
            if (len > 1e-5f)
            {
                inward /= len;
                if (Vector3.Dot(core - point, inward) < radius * 0.5f)
                {
                    // (deeper than the skin gives: as far as it gives, and the prop sinks in past that. Switching to
                    // the sideways push there made the skin flip in and out as a prop hovered about that depth.)
                    float e = prop.Shape.Exit(point, inward, radius);
                    return inward * MathF.Min(e, SkinDepth(breast) * 2.5f);
                }
            }
            return core + normal * radius - point;
        }
        return normal * prop.Shape.Exit(point, normal, radius);
    }

    private void ProjectSurface(Breast breast, Vector3[] nodes, Vector3[]? velocity, bool remember)
    {
        if (_surface.Length == 0 || _props.Length == 0)
            return;
        // All the way out first (on a copy), then the strength's share of that, once: below 1 the breast gives in
        // to the prop that much (repeating a partial push would end up all the way out anyway).
        var start = nodes;
        nodes = (Vector3[])nodes.Clone();
        // A prop thinner than the gaps between the surface points (a finger, a thin rod) slips in between them: one
        // more point for each prop near the surface, right under it, that only that prop pushes.
        var contacts = ContactPoints(breast, nodes);
        int total = _surface.Length + contacts.Count;
        var middle = Middle(breast);
        Span<Vector3> acc = stackalloc Vector3[Side];
        Span<float> wsum = stackalloc float[Side];
        for (int iteration = 0; iteration < 4; iteration++)
        {
            acc.Clear();
            wsum.Clear();
            bool hit = false;
            for (int jj = 0; jj < total; jj++)
            {
                bool extra = jj >= _surface.Length;
                var sp = extra ? contacts[jj - _surface.Length].Point : _surface[jj];
                // (a contact point's side is remembered under one number past the surface's, per prop)
                int j = extra ? _surface.Length : jj;
                var point = At(nodes, sp);
                foreach (var prop in _props)
                {
                    if (prop.BoneStrength <= 0f || (extra && prop.Id != contacts[jj - _surface.Length].Prop))
                        continue;
                    float radius = prop.Radius * prop.BoneStrength * BoneShare(breast, prop) + SurfaceSkin;
                    float dist = prop.Gap(point, out var c, out var n);
                    var key = (prop.Id, j);
                    var side = RememberedSide(breast, prop, j);
                    float along = prop.Shape.Along(point);
                    // Right across it since last frame: along its side only (round its ends it's just sliding).
                    bool crossed = side is { } before && dist > 1e-6f && dist >= radius && along > 0f && along < 1f
                        && Vector3.Dot(n, before) < -0.2f && dist < radius * 2f + 0.02f;
                    if (dist >= radius && !crossed)
                    {
                        if (remember)
                        {
                            if (dist < radius * 3f + 0.03f && dist > 1e-6f)
                                breast.PropSide[key] = n;
                            else
                                breast.PropSide.Remove(key);
                        }
                        continue;
                    }
                    var normal = side ?? OwnSide(breast, prop, sp, n);
                    var push = SurfacePush(breast, prop, sp, point, radius, c, normal, middle);
                    if (remember)
                    {
                        breast.PropSide[key] = normal;
                        if (iteration == 0)
                            _propHits++;
                    }
                    for (int k = 0; k < sp.Node.Length; k++)
                    {
                        acc[sp.Node[k]] += push * sp.W[k];
                        wsum[sp.Node[k]] += sp.W[k];
                    }
                    hit = true;
                }
            }
            if (!hit)
                break;
            for (int n = 0; n < Side; n++)
            {
                if (wsum[n] <= 1e-6f)
                    continue;
                var move = acc[n] / wsum[n] * MathF.Min(1f, Mobility[n] * 1.5f);
                nodes[n] += move;
                if (velocity != null)
                {
                    float len = move.Length();
                    if (len > 1e-7f)
                    {
                        var dir = move / len;
                        float into = Vector3.Dot(velocity[n], dir);
                        if (into < 0f)
                            velocity[n] -= dir * into;
                    }
                }
            }
        }
        SpreadPush(breast, start, nodes);
        for (int n = 0; n < Side; n++)
            start[n] += (nodes[n] - start[n]) * _boneStrength;
    }

    /// <summary>
    /// The props' push on the lattice, made into a smooth dent: no bone pushed further than about a grid spacing,
    /// spread a little onto its neighbours, and neighbours never differing by more than a share of their spacing.
    /// Without this, a prop that arrives deep inside (a thigh collider swinging into the butt in a squat, say) shoves
    /// single bones right out and the skin over them spikes.
    /// </summary>
    private void SpreadPush(Breast breast, Vector3[] start, Vector3[] nodes)
    {
        Span<Vector3> d = stackalloc Vector3[Side];
        Span<Vector3> sum = stackalloc Vector3[Side];
        Span<int> count = stackalloc int[Side];
        float cap = SkinDepth(breast) * 2.5f;
        bool any = false;
        for (int i = 0; i < Side; i++)
        {
            d[i] = nodes[i] - start[i];
            float len = d[i].Length();
            if (len > cap && len > 1e-7f)
                d[i] *= cap / len;
            any |= len > 1e-7f;
        }
        if (!any)
            return;
        // spread onto the neighbours (each keeps most of its own)
        for (int pass = 0; pass < 2; pass++)
        {
            sum.Clear();
            count.Clear();
            foreach (var (a, c) in Links)
            {
                sum[a] += d[c];
                sum[c] += d[a];
                count[a]++;
                count[c]++;
            }
            for (int i = 0; i < Side; i++)
                if (count[i] > 0)
                {
                    var avg = sum[i] / count[i];
                    var blended = d[i] * 0.65f + avg * 0.35f;
                    // a pushed bone stays at least as far out as its share of the spread (the dent doesn't vanish)
                    d[i] = blended.LengthSquared() >= d[i].LengthSquared() * 0.5f ? blended : d[i] * 0.7f + avg * 0.3f;
                }
        }
        // neighbours within a share of their spacing of each other: the surface dents, it doesn't fold or spike
        for (int iteration = 0; iteration < 4; iteration++)
            foreach (var (a, c) in Links)
            {
                float rest = Vector3.Distance(breast.Target[a], breast.Target[c]);
                var diff = d[a] - d[c];
                float len = diff.Length();
                float allowed = rest * 0.45f;
                if (len > allowed && len > 1e-6f)
                {
                    var fix = diff * ((len - allowed) / len * 0.5f);
                    d[a] -= fix;
                    d[c] += fix;
                }
            }
        for (int i = 0; i < Side; i++)
            nodes[i] = start[i] + (Mobility[i] > 1e-4f ? d[i] : Vector3.Zero); // (the back face stays on the body)
    }

    // address -> (bone, scale before Limber, scale Limber wrote) for the size fallback.
    private readonly Dictionary<(nint, int), (Vector3 Before, Vector3 Written)> _scaled = new();

    private void ScaleBreastBones(in ActorSkeleton skeleton, nint address, SoftBodySettings s)
    {
        float size = Math.Clamp(s.Size * BodyShapes.ScaleOf(_part, s.Shapes ?? new()), 0.1f, 5f);
        foreach (var name in new[] { "j_mune_l", "j_mune_r" })
        {
            int bone = skeleton.Info.IndexOf(name);
            if (bone < 0)
                continue;
            var now = skeleton.GetModelScale(bone);
            // If nothing rebuilt the pose since last frame (animation paused), it still holds what was written:
            // start from what it was before, so the size doesn't pile up.
            var before = _scaled.TryGetValue((address, bone), out var last) && now == last.Written ? last.Before : now;
            var written = before * size;
            skeleton.SetModelScale(bone, written);
            _scaled[(address, bone)] = (before, skeleton.GetModelScale(bone));
        }
        if (_scaled.Count > 256)
            _scaled.Clear();
    }

    /// <summary>Bone update (after all posing).</summary>
    public void UpdateFrame()
    {
        var settings = Settings();
        // (a grown belly shows with the physics off too: still, just its shape)
        bool growing = _part.Region && Growing();
        if ((!settings.Enabled && settings.ShapeIsDefault && !growing) || (!On() && !growing))
        {
            _states.Clear();
            DebugSurface = [];
            DebugCapsules = [];
            GrabSurface = [];
            GrabNormals = [];
            Shifts = new();
            return;
        }
        if (!On())
        {
            settings = settings.Clone();
            settings.Enabled = false;
        }
        _frame++;
        _count = 0;
        _move = 0f;
        _locks = LockedHands() ?? [];
        _heldSeen.Clear();
        var candidates = Candidates;

        // Everyone's hands and forearms, so one character can press into another.
        _otherHands.Clear();
        var skeletons = new List<(nint Address, ActorSkeleton Skeleton)>(candidates.Length);
        foreach (var (address, index) in candidates)
        {
            if (!ActorSkeleton.TryGet(address, index, _infoCache, out var skeleton))
                continue;
            skeletons.Add((address, skeleton));
        }
        var col0 = settings.Collide ?? new CollisionSettings();
        if (settings.Enabled && settings.Collisions && (col0.OwnHands || col0.OthersHands))
            foreach (var (address, skeleton) in skeletons)
                AddHands(skeleton, _otherHands, address);

        foreach (var (address, skeleton) in skeletons)
        {
            if (!Limber.Koi.Safety.AdultAllowed(address))
                continue;
            var info = skeleton.Info;
            // The rig bones: in the skeleton (the rig mod), else Limber's own (the live rig, no redraw).
            var rig = new RigSkeleton(skeleton, info.IndexOf(_part.BoneName(true, 0)) < 0 ? VirtualRigs.For(address, info) : null);
            if (rig.IndexOf(_part.BoneName(true, 0)) < 0)
            {
                // No rig on this body (a model without Limber's grid): Size still works, by scaling the game's own
                // breast bones, like the game's bust slider does.
                if (_part == RigParts.Breasts)
                    ScaleBreastBones(skeleton, address, settings);
                continue;
            }

            if (!_states.TryGetValue(address, out var state) || state.Info != info || !ReferenceEquals(state.Rig, rig.Virtual))
            {
                state = new State(Side) { Info = info, Rig = rig.Virtual };
                if (!Map(rig, state.Left, true) || !Map(rig, state.Right, false))
                    continue;
                _states[address] = state;
            }
            state.SeenFrame = _frame;
            _count++;
            Simulate(rig, state, settings, address);
        }

        // Locks let go of: forget what they held.
        if (_held.Count > 0)
        {
            List<(nint, int, nint, int)>? gone = null;
            foreach (var key in _held.Keys)
                if (!_heldSeen.Contains(key))
                    (gone ??= new()).Add(key);
            if (gone != null)
                foreach (var key in gone)
                    _held.Remove(key);
        }
        LastCount = _count;
        LastProps = _propsSeen;
        LastPropHits = _propHits;
        _propsSeen = 0;
        _propHits = 0;
        LastMove = _move;
        DebugSurface = _debugSurface.ToArray();
        _debugSurface.Clear();
        GrabSurface = _grabSurface.ToArray();
        GrabNormals = _grabNormals.ToArray();
        _grabSurface.Clear();
        _grabNormals.Clear();
        Shifts = _shiftsBuilding;
        _shiftsBuilding = new();
        var capsules = new List<(Vector3, Vector3, float)>(_capsules.Count + _otherHands.Count);
        foreach (var c in _capsules)
            capsules.Add((c.A, c.B, c.Radius));
        foreach (var c in _otherHands)
            capsules.Add((c.A, c.B, c.Radius));
        DebugCapsules = capsules.ToArray();
        LastTicks = Environment.TickCount64;

        // Forget characters that are gone.
        if (_states.Count > 0)
        {
            List<nint>? stale = null;
            foreach (var (address, state) in _states)
                if (_frame - state.SeenFrame > 120)
                    (stale ??= new()).Add(address);
            if (stale != null)
                foreach (var a in stale)
                    _states.Remove(a);
        }
    }

    private bool Map(in RigSkeleton skeleton, Breast breast, bool left)
    {
        for (int i = 0; i < Side; i++)
        {
            breast.Bones[i] = skeleton.IndexOf(_part.BoneName(left, i));
            if (breast.Bones[i] < 0)
                return false;
            breast.Parents[i] = skeleton.ParentOf(breast.Bones[i]);
            if (breast.Parents[i] < 0 || !skeleton.TryGetReferenceLocal(breast.Bones[i], out breast.RestLocal[i], out _))
                return false;
        }
        breast.NippleBone = -1;
        if (_part.Nipples)
        {
            int nip = skeleton.IndexOf(_part.NippleName(left));
            int parent = nip >= 0 ? skeleton.ParentOf(nip) : -1;
            if (nip >= 0 && parent == breast.Parents[0] && skeleton.TryGetReferenceLocal(nip, out var local, out _))
            {
                breast.NippleBone = nip;
                breast.NippleParent = parent;
                breast.NippleRestLocal = local;
                breast.NippleCorners = LatticeCorners(breast.RestLocal, local);
            }
        }
        return true;
    }

    /// <summary>
    /// Which lattice nodes carry a point, and how much (the same 4-corner weights the rigger gives vertices), from the
    /// nodes' and the point's rest spots under the same parent bone.
    /// </summary>
    private (int Index, float W)[] LatticeCorners(Vector3[] nodes, Vector3 point)
    {
        int cols = _part.Columns, rows = _part.Rows, perLayer = _part.PerLayer, layers = _part.Layers;
        if (!_part.Lattice || nodes.Length < _part.PerSide || cols < 2 || rows < 2 || layers < 2)
            return [];
        var origin = nodes[0];
        var a = (nodes[cols - 1] - origin) / (cols - 1);
        var b = (nodes[(rows - 1) * cols] - origin) / (rows - 1);
        var c = (nodes[(layers - 1) * perLayer] - origin) / (layers - 1);
        var m = new Matrix4x4(a.X, a.Y, a.Z, 0, b.X, b.Y, b.Z, 0, c.X, c.Y, c.Z, 0, 0, 0, 0, 1);
        if (!Matrix4x4.Invert(m, out var inv))
            return [];
        var q = Vector3.Transform(point - origin, inv);
        float u = Math.Clamp(q.X, 0f, cols - 1), v = Math.Clamp(q.Y, 0f, rows - 1), d = Math.Clamp(q.Z, 0f, layers - 1);
        int c0 = Math.Min((int)MathF.Floor(u), cols - 2), r0 = Math.Min((int)MathF.Floor(v), rows - 2), l0 = Math.Min((int)MathF.Floor(d), layers - 2);
        float[] f = [u - c0, v - r0, d - l0];
        int[] axis = [0, 1, 2];
        Array.Sort(axis, (x, y) => f[y].CompareTo(f[x]));
        float[] w = [1f - f[axis[0]], f[axis[0]] - f[axis[1]], f[axis[1]] - f[axis[2]], f[axis[2]]];
        int[] at = [c0, r0, l0];
        var result = new List<(int, float)>(4);
        for (int k = 0; k < 4; k++)
        {
            if (w[k] > 1e-6f)
                result.Add((at[2] * perLayer + at[1] * cols + at[0], w[k]));
            if (k < 3)
                at[axis[k]]++;
        }
        return result.ToArray();
    }

    /// <summary>How the body turned the part since last frame (world): from its rest shape's frame then (its base to its
    /// middle, and to a corner of its base) to now. Null if it can't tell.</summary>
    private static Quaternion? BodyTurn(Breast b, Vector3 pivot, Vector3 restTip)
    {
        static bool Frame(Vector3 origin, Vector3 tip, Vector3 corner, out Matrix4x4 m)
        {
            m = default;
            var a = tip - origin;
            if (a.LengthSquared() < 1e-10f)
                return false;
            a = Vector3.Normalize(a);
            var c = corner - origin;
            c -= a * Vector3.Dot(c, a);
            if (c.LengthSquared() < 1e-10f)
                return false;
            c = Vector3.Normalize(c);
            var d = Vector3.Cross(a, c);
            m = new Matrix4x4(a.X, a.Y, a.Z, 0, c.X, c.Y, c.Z, 0, d.X, d.Y, d.Z, 0, 0, 0, 0, 1);
            return true;
        }
        if (b.PrevTarget.Length == 0 || !Frame(b.PrevPivot, b.PrevTip, b.PrevTarget[0], out var then) || !Frame(pivot, restTip, b.Target[0], out var now))
            return null;
        var turn = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(Matrix4x4.Transpose(then) * now));
        return float.IsFinite(turn.X) && float.IsFinite(turn.W) ? turn : null;
    }

    private void Simulate(in RigSkeleton skeleton, State state, SoftBodySettings s, nint self)
    {
        _col = s.Collide ?? new CollisionSettings();
        _self = self;
        long now = Stopwatch.GetTimestamp();
        // The breasts rest on this character's belly (where the belly was last frame).
        _belly = null;
        if (_part == RigParts.Breasts && Bellies.TryGetValue(self, out var belly) && Environment.TickCount64 - belly.Ticks < 500)
            _belly = belly;
        // Limber's own rig bones start each frame where their parents carry them (the game does that for real ones).
        if (skeleton.Virtual != null)
            foreach (var b in new[] { state.Left, state.Right })
            {
                foreach (var bone in b.Bones)
                    skeleton.Follow(bone);
                if (b.NippleBone >= 0)
                    skeleton.Follow(b.NippleBone);
            }
        float dt = state.LastTicks == 0 ? 0f : (float)((now - state.LastTicks) / (double)Stopwatch.Frequency);
        state.LastTicks = now;

        // The belly hangs from the pelvis, but the skin it carries is the waist's too: the waist's own shape (Body
        // Shape's Waist, Belly... scale the lower spine) taken onto it, more the higher up (the top row as much as the
        // spine, the bottom hardly), as the size of the spine bone over the pelvis's (so its turning, the head's, isn't).
        int spine = _part.Region ? skeleton.IndexOf("j_sebo_a") : -1, pelvis = _part.Region ? skeleton.IndexOf("j_kosi") : -1;
        Vector3 spineRatio = Vector3.One;
        Frame spineFrame = default;
        if (spine >= 0 && pelvis >= 0)
        {
            var ps = skeleton.GetModelScale(pelvis);
            var ss = skeleton.GetModelScale(spine);
            if (MathF.Abs(ps.X) > 1e-4f && MathF.Abs(ps.Y) > 1e-4f && MathF.Abs(ps.Z) > 1e-4f)
                spineRatio = ss / ps;
            if (!MathUtil.IsFinite(spineRatio) || Vector3.DistanceSquared(spineRatio, Vector3.One) < 1e-8f)
                spineRatio = Vector3.One;
            spineFrame = skeleton.GetModelFrame(spine);
        }
        // The bone a part hangs from as the body holds it: with the body mod's own jiggle ignored, where it sits at rest
        // under its own parent (the chest, the pelvis) as posed now; else where it is (its physics included).
        bool still = s.IgnoreModJiggle && !_part.Region;
        // (the bone's place under its parent, smoothed over about half a second: the game's quick jiggle taken out, but
        // where the pose and Body Shape put it (lifted, apart, turned) kept; the bone itself is put there too, so the
        // skin still on it, where the part fades into the body and under the butt's crease, stays with the part)
        if (still)
        {
            var held = new HashSet<int>();
            foreach (var b in new[] { state.Left, state.Right })
            {
                held.Add(b.Parents[0]);
                if (b.NippleBone >= 0)
                    held.Add(b.NippleParent);
            }
            bool fresh = dt <= 0f || dt > 0.25f;
            float ease = dt > 1e-4f ? 1f - MathF.Exp(-dt / 0.45f) : 0f;
            foreach (int bone in held)
            {
                int up = bone >= 0 ? skeleton.ParentOf(bone) : -1;
                if (up < 0)
                    continue;
                var pf = skeleton.GetModelFrame(up);
                var ps = skeleton.GetModelScale(up);
                var f = skeleton.GetModelFrame(bone);
                var inv = Quaternion.Inverse(pf.Rotation);
                var safe = new Vector3(MathF.Abs(ps.X) > 1e-4f ? ps.X : 1f, MathF.Abs(ps.Y) > 1e-4f ? ps.Y : 1f, MathF.Abs(ps.Z) > 1e-4f ? ps.Z : 1f);
                var lp = Vector3.Transform(f.Position - pf.Position, inv) / safe;
                var lr = Quaternion.Normalize(inv * f.Rotation);
                if (!MathUtil.IsFinite(lp) || !float.IsFinite(lr.W))
                    continue;
                if (fresh || !state.HeldLocal.TryGetValue(bone, out var was))
                    was = (lp, lr);
                else
                    was = (Vector3.Lerp(was.P, lp, ease), Quaternion.Normalize(Quaternion.Slerp(was.R, lr, ease)));
                state.HeldLocal[bone] = was;
                skeleton.SetModelPosition(bone, pf.Position + Vector3.Transform(was.P * ps, pf.Rotation));
                skeleton.SetModelRotation(bone, Quaternion.Normalize(pf.Rotation * was.R));
            }
        }
        else
            state.HeldLocal.Clear();
                // Where the body puts every grid point this frame: its rest spot under the breast bone as posed now.
        foreach (var b in new[] { state.Left, state.Right })
        {
            for (int i = 0; i < Side; i++)
            {
                var parent = skeleton.GetModelFrame(b.Parents[i]);
                var scale = skeleton.GetModelScale(b.Parents[i]);
                var model = parent.Position + Vector3.Transform(scale * b.RestLocal[i], parent.Rotation);
                if (spineRatio != Vector3.One)
                {
                    int row = i % _part.PerLayer / _part.Columns;
                    float f = _part.Rows > 1 ? 1f - 0.8f * row / (_part.Rows - 1) : 1f;
                    var inverse = Quaternion.Inverse(spineFrame.Rotation);
                    var local = Vector3.Transform(model - spineFrame.Position, inverse);
                    var shaped = spineFrame.Position + Vector3.Transform(local * spineRatio, spineFrame.Rotation);
                    model += (shaped - model) * f;
                }
                b.Target[i] = skeleton.ModelToWorldPoint(model);
                b.RestTarget[i] = b.Target[i];
            }
            b.Origin = skeleton.ModelToWorldPoint(skeleton.GetModelFrame(b.Parents[0]).Position);
            if (b.NippleBone >= 0)
            {
                var parent = skeleton.GetModelFrame(b.NippleParent);
                var scale = skeleton.GetModelScale(b.NippleParent);
                b.NippleRest = skeleton.ModelToWorldPoint(parent.Position + Vector3.Transform(scale * b.NippleRestLocal, parent.Rotation));
            }
        }

        // Shape sliders: scale / move each grid as a whole (this becomes the rest shape the physics springs toward).
        float uniform = 1f, nippleScale = 1f, nippleTilt = 0f;
        if (!s.ShapeIsDefault)
        {
            float separation = Math.Clamp(Vector3.Distance(state.Left.Origin, state.Right.Origin), 0.03f, 1f);
            var middle = (state.Left.Origin + state.Right.Origin) * 0.5f;
            // Blend shapes first (so the sliders below scale the shaped form).
            var shapes = s.Shapes;
            float shapeScale = BodyShapes.ScaleOf(_part, shapes);
            nippleScale = BodyShapes.ScaleOf(_part, shapes, nipple: true);
            nippleTilt = BodyShapes.TiltOf(_part, shapes);
            ApplyShapes(state.Left, true, shapes, middle);
            ApplyShapes(state.Right, false, shapes, middle);
            if (_part == RigParts.Breasts || _part == RigParts.Butt || _part == RigParts.Testicles)
            {
                ApplyParts(skeleton, state.Left, s, middle);
                ApplyParts(skeleton, state.Right, s, middle);
                ApplyTilt(skeleton, state.Left, s, middle);
                ApplyTilt(skeleton, state.Right, s, middle);
                // (the areolas and the tip are on the nipple bone: they size it too)
                if (_part == RigParts.Breasts)
                    nippleScale *= MathF.Pow(Math.Clamp(s.Part4, 0.1f, 5f), 0.7f) * MathF.Pow(Math.Clamp(s.Part5, 0.1f, 5f), 0.5f);
            }
            // Testicles grow as one sac: both sides about the same point (the middle, at the top and the back, where
            // they hang from), so together they're scaled exactly like one rigid shape and keep their modelled form.
            Vector3? shared = null;
            if (_part.GrowsFromTop && Axes(state.Left, middle, out _, out var upAxis, out var forwardAxis))
            {
                var all = state.Left.Target.Concat(state.Right.Target).ToArray();
                var c = Centre(all);
                float top = all.Max(p => Vector3.Dot(p - c, upAxis));
                float back = all.Min(p => Vector3.Dot(p - c, forwardAxis));
                shared = c + upAxis * top + forwardAxis * back;
            }
            Reshape(state.Left, s, separation, middle, shared, shapeScale);
            Reshape(state.Right, s, separation, middle, shared, shapeScale);
            if (_part == RigParts.Butt)
            {
                PressTogether(state.Left, middle);
                PressTogether(state.Right, middle);
            }
            float overall = Math.Clamp(s.Size * shapeScale, 0.1f, 5f);
            uniform = Math.Clamp(overall * MathF.Cbrt(Math.Clamp(s.Width, 0.1f, 5f) * Math.Clamp(s.Height, 0.1f, 5f)
                * Math.Clamp(s.Projection, 0.1f, 5f)), 0.1f, 5f);
        }

        // A grown belly (pregnant): its box spread out about one point (see Grow); heavier too.
        float grown = 0f;
        if (_part.Region)
        {
            var (amount, bias) = Growth(self);
            if (MathF.Abs(amount) > 1e-4f && float.IsFinite(amount))
            {
                grown = Math.Clamp(amount, -0.6f, 4f);
                Grow(skeleton, state, grown, Math.Clamp(bias, -1f, 1f));
            }
        }

        if (_part == RigParts.Butt)
            PartCheeks(state, dt);

        // Size of this body: the distance between the two grids' centres.
        var cl = Centre(state.Left.Target);
        var cr = Centre(state.Right.Target);
        float size = Math.Clamp(Vector3.Distance(cl, cr), 0.03f, 1f);

        // Teleports, loading screens, long hitches: start again from rest.
        var root = skeleton.RootPosition;
        bool reset = state.LastRoot == default || dt > 0.25f || Vector3.Distance(root, state.LastRoot) > 2f;
        bool advance = dt > 1e-4f; // called twice in one frame: just write the same result again
        // Walking / running: how fast the character goes (its root, eased so a step's stop and start don't flicker it).
        if (reset)
            state.MoveSpeed = 0f;
        else if (advance)
        {
            float speedNow = Vector3.Distance(root, state.LastRoot) / dt;
            if (float.IsFinite(speedNow))
                state.MoveSpeed += (MathF.Min(speedNow, 20f) - state.MoveSpeed) * (1f - MathF.Exp(-dt / 0.25f));
        }
        state.LastRoot = root;
        // Moving: below 1 part of the body's movement carries it rigidly (no lag, no flailing), above 1 it's swung more.
        float moving = Math.Clamp(s.Moving, 0f, 2f);
        float movingShare = Math.Clamp((state.MoveSpeed - 0.3f) / 1.2f, 0f, 1f);
        movingShare = movingShare * movingShare * (3f - 2f * movingShare);
        float moveResponse = 1f + (moving - 1f) * movingShare;
        float moveCarry = Math.Clamp(1f - moveResponse, 0f, 1f);

        // Two layers, so it moves like flesh and keeps its form:
        //  1. Swing: each breast as a whole is a weight on a spring, hanging from its own bone (the pivot, like the
        //     game's own breast bones). It lags, sways and bounces as one piece: the grid turns about the pivot (and
        //     stretches / squashes a little along it), so the shape is kept and nothing folds in on itself.
        //  2. Ripple: every grid point is a small mass sprung to where the swing puts it and to its neighbours, so
        //     the surface also ripples and gives way locally (collisions, props) on top of the swing.
        // Sliders go from -3 to 3 (0..1 is the normal range); beyond it they extrapolate, kept physically sane.
        float firm = Math.Clamp(s.Firmness, -3f, 3f);
        float weight = Math.Clamp(s.Weight + 0.25f * MathF.Max(0f, grown), -3f, 3f);
        float bounce = Math.Clamp(s.Bounce, -3f, 3f);
        float cohesion = Math.Clamp(s.Cohesion, -3f, 3f);
        float stretch = Math.Clamp(s.MaxStretch, 0f, 3f);

        // Swing: how fast it springs back (Firmness, slower when heavier), how long it keeps going (Bounce).
        float heaviness = Math.Clamp(Lerp(0.6f, 1.8f, weight), 0.3f, 5f);
        float omega = 2f * MathF.PI * Math.Clamp(Lerp(1.0f, 5.0f, firm), 0.4f, 12f) / MathF.Sqrt(heaviness);
        float zeta = Math.Clamp(Lerp(0.9f, 0.12f, bounce), 0.03f, 2f);
        float gravity = 9.8f * 0.35f * weight; // below 0: it floats upward
        // Capped: past this a big swing folds the surface where it meets the chest, at any setting.
        float maxAngle = Math.Clamp(Lerp(6f, 30f, stretch), 3f, 45f) * MathF.PI / 180f;
        float maxSquash = Math.Clamp(0.15f * stretch, 0.02f, 0.6f);

        // Ripple: how tightly each point follows the swing (Cohesion), its neighbours, its damping and its reach.
        // (Firmness holds the ripple to the swing too, not only the swing to the body: before, a firmer setting still
        // rippled and flailed just as much)
        float anchorK = Math.Clamp(Lerp(80f, 700f, cohesion), 20f, 3000f) * Math.Clamp(Lerp(1f, 5f, firm) / 2.4f, 0.4f, 5f);
        float linkK = 300f;
        float invMass = 1f / heaviness;
        float limit = (1.5f / MaxStep) * (1.5f / MaxStep);
        float stiffest = (anchorK + _maxNeighbours * linkK) * invMass;
        if (stiffest > limit)
        {
            float k = limit / stiffest;
            anchorK *= k;
            linkK *= k;
        }
        float rippleDamping = Math.Clamp(Lerp(18f, 4f, bounce), 0.5f, 80f);
        float maxRipple = Math.Clamp(0.2f * stretch, 0.02f, 0.6f) * size;

        if (s.Collisions)
            BuildColliders(skeleton.Real, size);
        else
            _capsules.Clear();
        // Only props with "Bone collision" on push the bones (the live mesh has its own, "Mesh collision").
        _props = _col.Props ? Array.FindAll(Props() ?? Array.Empty<PropWorld>(), p => p.Bones && !Skip(p)) : Array.Empty<PropWorld>();
        _propsSeen = Math.Max(_propsSeen, _props.Length);
        // The soft body on the skin itself (the live rig's, LiveSoftBody.Flesh) takes colliders on the breasts: the bones
        // leave them to it (both at once, the bones moved the whole breast away before the skin was touched).
        if ((_part == RigParts.Breasts && Limber.Gpu.LiveRig.FleshHas(self, 0)) || (_part == RigParts.Butt && Limber.Gpu.LiveRig.FleshHas(self, 2))
            || (_part == RigParts.Testicles && Limber.Gpu.LiveRig.FleshHas(self, 4)) || (_part == RigParts.Belly && Limber.Gpu.LiveRig.FleshHas(self, 6)))
            _props = Array.Empty<PropWorld>();
        _boneStrength = Math.Clamp(BoneStrength(), 0f, 1f);
        if (_boneStrength <= 0f)
            _props = Array.Empty<PropWorld>();
        float floor = _col.Floor ? root.Y + 0.01f + Math.Clamp(_col.FloorHeight, -200f, 200f) * 0.01f : -1e6f;
        float jiggle = Math.Clamp(s.Jiggle, 0f, 6f) * MathF.Max(1f, moveResponse);
        float keepShape = Math.Clamp(s.KeepShape, 0f, 1f);
        Span<Vector3> shown = stackalloc Vector3[Side]; // reused for both sides (no stackalloc inside the loop)
        Span<Vector3> turned = stackalloc Vector3[Side];

        // Testicles hang: the whole sac is a weight on a soft, stretchy cord from where it joins the body (the top and
        // back of the sac, shared by both sides), pulled down by real gravity, so it swings like a pendulum, falls the
        // way "down" is in any pose (lying back, on all fours, upside down), stretches longer as it's pulled, and both
        // sides move mostly together (one sac) with a little lag between them.
        bool hanging = _part.GrowsFromTop;
        Vector3? sacTop = null;
        float hang = Math.Clamp(s.Hang, 0f, 1f), together = Math.Clamp(s.Together, 0f, 1f);
        if (hanging)
        {
            var middle = (state.Left.Origin + state.Right.Origin) * 0.5f;
            if (Axes(state.Left, middle, out _, out var upAxis, out var forwardAxis))
            {
                var all = state.Left.Target.Concat(state.Right.Target).ToArray();
                var c = Centre(all);
                float top = all.Max(p => Vector3.Dot(p - c, upAxis));
                float back = all.Min(p => Vector3.Dot(p - c, forwardAxis));
                sacTop = c + upAxis * top * 0.85f + forwardAxis * back * 0.5f;
            }
            gravity = 9.8f * MathF.Max(weight, 0f) * Lerp(0.35f, 1f, hang);
            maxAngle = Math.Clamp(Lerp(25f, 85f, stretch / 0.9f), 5f, 110f) * MathF.PI / 180f;
            maxSquash = Math.Clamp(Lerp(0.08f, 0.4f, stretch / 0.9f), 0.03f, 0.8f);
            // (softer return: it hangs and sways more than it springs back to its modelled angle)
            omega *= Lerp(1f, 0.55f, hang);
        }

        // Testicles: props (e.g. colliders on the thighs) move the whole sac out of their way first, together, rather
        // than denting each side into a wider shape. Squeezed from both sides, it slides out forward (or down if
        // something's in front too).
        if (_part.GrowsFromTop)
        {
            var want = reset || !s.Enabled ? Vector3.Zero : SacEscape(state, size) * Math.Clamp(_col.SacSlide, 0f, 3f);
            if (reset || !s.Enabled)
                state.SacShift = Vector3.Zero;
            else if (advance)
            {
                // Out quickly, back slowly.
                bool outward = want.LengthSquared() > state.SacShift.LengthSquared();
                float k = 1f - MathF.Exp(-dt / (outward ? 0.04f : 0.25f));
                state.SacShift += (want - state.SacShift) * k;
            }
        }
        else
            state.SacShift = Vector3.Zero;

        var shifts = new Dictionary<string, Vector3>();
        foreach (var breast in new[] { state.Left, state.Right })
        {
            _skin = SkinDepth(breast);
            var restTip = Centre(breast.Target);
            var pivot = sacTop ?? breast.Origin;
            var other = breast == state.Left ? state.Right : state.Left;
            if (reset || !breast.Started || !s.Enabled)
            {
                // Start (or physics off): straight to the rest shape.
                for (int i = 0; i < Side; i++)
                {
                    breast.Position[i] = breast.Target[i];
                    breast.PrevTarget[i] = breast.Target[i];
                    breast.Velocity[i] = Vector3.Zero;
                    breast.Goal[i] = breast.Target[i];
                    breast.PrevGoal[i] = breast.Target[i];
                    breast.Display[i] = breast.Target[i];
                }
                breast.Swing = restTip;
                breast.SwingVelocity = Vector3.Zero;
                breast.SwingSettled = Vector3.Zero;
                breast.Squash = 1f;
                breast.PrevTip = restTip;
                breast.PrevPivot = pivot;
                breast.Started = s.Enabled;
                Write(skeleton, breast, uniform, nippleScale, nippleTilt);
                continue;
            }

            // Substeps: at least Steps per frame (at 60 fps; as many per second at any frame rate), never longer than
            // MaxStep. Collisions are solved inside every substep (fast arms no longer pass through between them).
            int perFrame = Math.Clamp(_col.Substeps, 1, 8);
            int steps = advance ? Math.Clamp(Math.Max((int)MathF.Ceiling(dt / MaxStep), (int)MathF.Ceiling(dt * 60f * perFrame - 0.01f)), 1, MaxSteps) : 0;
            // Contacts now run in every step and once more at the end: each run takes its share of a frame's push, so
            // soft contacts (Softness, Strength below 1, bone strength) feel as they did with one run a frame.
            _contactShare = 1f / (steps + 1);
            float h = steps > 0 ? dt / steps : 0f;
            float maxSpeed = Math.Clamp(_col.MaxSpeed, 0.5f, 100f);

            // ---- 1. Swing (the whole breast)
            if (steps > 0)
            {
                var tipVelocity = (restTip - breast.PrevTip) / dt;
                float swingKeep = MathF.Exp(-2f * zeta * omega * h);
                // Keep rotation: that share of how the body turned it this frame (the chest twisting, turning, rocking)
                // carried rigidly, so it turns with the chest instead of lagging and flinging round.
                float keepTurn = Math.Clamp(s.KeepRotation, 0f, 1f);
                if (keepTurn > 0f && BodyTurn(breast, pivot, restTip) is { } bodyTurn)
                {
                    var carried = Quaternion.Slerp(Quaternion.Identity, bodyTurn, keepTurn);
                    var turnAt = breast.PrevPivot;
                    breast.Swing = turnAt + Vector3.Transform(breast.Swing - turnAt, carried);
                    breast.SwingVelocity = Vector3.Transform(breast.SwingVelocity, carried);
                    for (int i = 0; i < Side; i++)
                    {
                        breast.Position[i] = turnAt + Vector3.Transform(breast.Position[i] - turnAt, carried);
                        breast.Velocity[i] = Vector3.Transform(breast.Velocity[i], carried);
                        // (and where the ripple's goal was, so it isn't pulled back the way it came)
                        breast.PrevGoal[i] = turnAt + Vector3.Transform(breast.PrevGoal[i] - turnAt, carried);
                    }
                }
                // (Moving: that share of the body's movement taken rigidly, and the swing's own speed eased off)
                if (moveCarry > 0f)
                {
                    breast.Swing += (restTip - breast.PrevTip) * moveCarry;
                    swingKeep *= 1f - moveCarry * MathF.Min(1f, 30f * h);
                }
                for (int step = 0; step < steps; step++)
                {
                    float frac = (step + 1) / (float)steps;
                    var tip = Vector3.Lerp(breast.PrevTip, restTip, frac);
                    var at = Vector3.Lerp(breast.PrevPivot, pivot, frac);
                    var down = new Vector3(0, -gravity, 0);
                    if (hanging)
                    {
                        // (the cord is much stiffer along its length than it is to swing: gravity mostly swings it
                        // round; it only stretches a little longer)
                        var cord = breast.Swing - at;
                        if (cord.LengthSquared() > 1e-10f)
                        {
                            var dir = Vector3.Normalize(cord);
                            float along = Vector3.Dot(down, dir);
                            down -= dir * (along * 0.8f);
                        }
                    }
                    var force = (tip - breast.Swing) * (omega * omega) + down;
                    if (hanging && together > 0f && other.Started)
                    {
                        // (one sac: each side is drawn to swing the way the other does)
                        var mine = breast.Swing - tip;
                        var theirs = other.Swing - Centre(other.Target);
                        force += (theirs - mine) * (omega * omega * 2f * together);
                        breast.SwingVelocity += (other.SwingVelocity - breast.SwingVelocity) * MathF.Min(1f, together * 6f * h);
                    }
                    breast.SwingVelocity += force * h;
                    breast.SwingVelocity = tipVelocity + (breast.SwingVelocity - tipVelocity) * swingKeep;
                    breast.Swing += breast.SwingVelocity * h;
                    // (at the limit it loses speed: half per 1/120 s, as it did with the old fixed steps)
                    if (LimitSwing(at, tip, ref breast.Swing, maxAngle, maxSquash))
                        breast.SwingVelocity = tipVelocity + (breast.SwingVelocity - tipVelocity) * MathF.Pow(0.5f, h * 120f);
                }
                breast.PrevTip = restTip;
                breast.PrevPivot = pivot;
            }

            // What's shown of the swing: Keep shape drops the resting sag; Jiggle exaggerates the movement.
            var raw = breast.Swing - restTip;
            float settle = advance ? 1f - MathF.Exp(-dt / 0.6f) : 0f;
            breast.SwingSettled += (raw - breast.SwingSettled) * settle;
            // (testicles: Hang shows how far they hang with gravity even at rest, whatever Keep shape says)
            float keepRest = hanging ? MathF.Min(1f - keepShape + hang, 1f) : 1f - keepShape;
            var swung = restTip + breast.SwingSettled * keepRest + (raw - breast.SwingSettled) * jiggle;
            LimitSwing(pivot, restTip, ref swung, maxAngle, maxSquash);

            // Turn (and stretch) the rest shape about the pivot to follow the swing: the ripple layer's goal.
            var restArm = restTip - pivot;
            float restLength = restArm.Length();
            float keepPlace = Math.Clamp(s.KeepPosition, 0f, 1f), keepAngle = Math.Clamp(s.KeepRotation, 0f, 1f);
            void Goals(Vector3 swungTip)
            {
                // Keep position: less of the swing; Keep rotation: what's left moves the part along instead of turning it.
                swungTip = restTip + (swungTip - restTip) * (1f - keepPlace);
                var slide = swungTip - restTip;
                var nowArm = swungTip - pivot;
                var turn = MathUtil.FromTo(restArm, nowArm);
                float lengthen = restLength > 1e-5f ? Math.Clamp(nowArm.Length() / restLength, 1f - maxSquash, 1f + maxSquash) : 1f;
                var axis = nowArm.LengthSquared() > 1e-12f ? Vector3.Normalize(nowArm) : Vector3.UnitY;
                // Volume kept: stretching along the swing makes it thinner across, squashing makes it wider.
                float across = 1f / MathF.Sqrt(lengthen);
                for (int i = 0; i < Side; i++)
                {
                    var q = Vector3.Transform(breast.Target[i] - pivot, turn);
                    float along = Vector3.Dot(q, axis);
                    q = axis * (along * lengthen) + (q - axis * along) * across;
                    var goal = pivot + q;
                    if (keepAngle > 0f)
                        goal = Vector3.Lerp(goal, breast.Target[i] + slide, keepAngle);
                    breast.Goal[i] = breast.Target[i] + (goal - breast.Target[i]) * Mobility[i];
                }
            }
            Goals(swung);
            if (state.SacShift != Vector3.Zero)
                for (int i = 0; i < Side; i++)
                    breast.Goal[i] += state.SacShift * Mobility[i];

            // Pressed onto something flat or big (a box, a large collider, the floor): the breast flattens against
            // it (shorter out from the body, wider across it, keeping its volume) instead of being shoved back into
            // the body. Never shorter than SquashMin of its length: beyond that it meets the surface instead.
            Squash(breast, pivot, floor, s.Collisions, steps > 0 ? dt : 0f);

            // Props turn the whole breast away a little (about its base) as well as denting it: a hand on its side
            // moves it over, two hands push both together. Solved on the surface points (see ProjectSurface), for
            // a share of each push (the rest is the dent), carried from frame to frame and easing back when let go.
            if (_props.Length > 0 && _surface.Length > 0 && steps > 0)
            {
                var turn = Quaternion.Slerp(breast.PropTurn, Quaternion.Identity, 1f - MathF.Exp(-dt / 0.3f));
                var middle = Middle(breast);
                float maxTurn = maxAngle * 0.6f;
                for (int pass = 0; pass < 8; pass++)
                {
                    for (int i = 0; i < Side; i++)
                    {
                        var g = pivot + Vector3.Transform(breast.Goal[i] - pivot, turn);
                        turned[i] = breast.Goal[i] + (g - breast.Goal[i]) * Mobility[i];
                    }
                    float deepest = 0f;
                    Vector3 push = Vector3.Zero, at = Vector3.Zero;
                    float carry = 1f;
                    for (int j = 0; j < _surface.Length; j++)
                    {
                        var sp = _surface[j];
                        var point = Vector3.Zero;
                        float mob = 0f;
                        for (int k = 0; k < sp.Node.Length; k++)
                        {
                            point += turned[sp.Node[k]] * sp.W[k];
                            mob += Mobility[sp.Node[k]] * sp.W[k];
                        }
                        foreach (var prop in _props)
                        {
                            if (prop.BoneStrength <= 0f)
                                continue;
                            float radius = prop.Radius * prop.BoneStrength * BoneShare(breast, prop) + SurfaceSkin;
                            float dist = prop.Gap(point, out var c, out var n);
                            if (dist >= radius)
                                continue;
                            var normal = RememberedSide(breast, prop, j) ?? OwnSide(breast, prop, _surface[j], n);
                            var o = SurfacePush(breast, prop, sp, point, radius, c, normal, middle);
                            if (o.Length() > deepest)
                            {
                                deepest = o.Length();
                                push = o;
                                at = point;
                                carry = MathF.Max(mob, 0.2f);
                            }
                        }
                    }
                    if (deepest < 1e-4f)
                        break;
                    var arm = at - pivot;
                    float arm2 = arm.LengthSquared();
                    if (arm2 < 1e-6f)
                        break;
                    var spin = Vector3.Cross(arm, push) / arm2 / carry * 0.35f;
                    float angle = spin.Length();
                    if (angle < 1e-6f)
                        break;
                    turn = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(spin / angle, angle) * turn);
                    float total = 2f * MathF.Acos(Math.Clamp(MathF.Abs(turn.W), 0f, 1f));
                    if (total > maxTurn)
                        turn = Quaternion.Slerp(Quaternion.Identity, turn, maxTurn / total);
                }
                breast.PropTurn = turn;
            }
            else if (_props.Length == 0)
                breast.PropTurn = Quaternion.Identity;
            if (breast.PropTurn != Quaternion.Identity)
            {
                var applied = Quaternion.Slerp(Quaternion.Identity, breast.PropTurn, _boneStrength);
                for (int i = 0; i < Side; i++)
                {
                    var g = pivot + Vector3.Transform(breast.Goal[i] - pivot, applied);
                    breast.Goal[i] += (g - breast.Goal[i]) * Mobility[i];
                }
            }

            // ---- 2. Ripple (each point around the swing)
            float keep = MathF.Exp(-rippleDamping * h);
            if (moveCarry > 0f && steps > 0)
            {
                for (int i = 0; i < Side; i++)
                    breast.Position[i] += (breast.Goal[i] - breast.PrevGoal[i]) * moveCarry;
                keep *= 1f - moveCarry * MathF.Min(1f, 30f * h);
            }
            for (int step = 0; step < steps; step++)
            {
                float frac = (step + 1) / (float)steps;
                for (int i = 0; i < Side; i++)
                {
                    var goal = Vector3.Lerp(breast.PrevGoal[i], breast.Goal[i], frac);
                    breast.Velocity[i] += (goal - breast.Position[i]) * (anchorK * invMass * h);
                }
                foreach (var (a, b) in Links)
                {
                    var rest = Vector3.Distance(breast.Goal[a], breast.Goal[b]);
                    var d = breast.Position[b] - breast.Position[a];
                    float len = d.Length();
                    if (len < 1e-6f)
                        continue;
                    var f = d / len * ((len - rest) * linkK * invMass * h * 0.5f);
                    breast.Velocity[a] += f;
                    breast.Velocity[b] -= f;
                }
                _frictionShare = 60f * h;
                _invStep = 1f / h;
                _countHits = false;
                for (int i = 0; i < Side; i++)
                {
                    var goalVelocity = (breast.Goal[i] - breast.PrevGoal[i]) / dt;
                    var relative = (breast.Velocity[i] - goalVelocity) * keep;
                    // Velocity cap (relative to where the body carries it): no wild flicks after a hard hit.
                    float speed = relative.Length();
                    if (speed > maxSpeed)
                        relative *= maxSpeed / speed;
                    breast.Velocity[i] = goalVelocity + relative;
                    breast.Position[i] += breast.Velocity[i] * h;
                    Collide(breast, i, floor, s.Collisions);
                }
            }
            _frictionShare = 0f;
            _invStep = 0f;
            _countHits = true;

            for (int i = 0; i < Side; i++)
            {
                var goal = breast.Goal[i];
                var goalVelocity = steps > 0 ? (goal - breast.PrevGoal[i]) / dt : Vector3.Zero;
                // Never further than the ripple's reach from where the swing puts it.
                var offset = breast.Position[i] - goal;
                float dist = offset.Length();
                if (dist > maxRipple)
                {
                    breast.Position[i] = goal + offset * (maxRipple / dist);
                    var dir = offset / dist;
                    float outward = Vector3.Dot(breast.Velocity[i] - goalVelocity, dir);
                    if (outward > 0)
                        breast.Velocity[i] -= dir * outward;
                }
                Collide(breast, i, floor, s.Collisions);
                breast.PrevTarget[i] = breast.Target[i];
            }
            ProjectSurface(breast, breast.Position, breast.Velocity, remember: true);
            for (int i = 0; i < Side; i++)
                shown[i] = breast.Position[i] - breast.Goal[i]; // the ripple on its own
            if (steps > 0)
                for (int i = 0; i < Side; i++)
                    breast.PrevGoal[i] = breast.Goal[i];

            // Smooth the ripple into one surface, then put it on the swing.
            Smooth(breast, shown, maxRipple * 1.5f);
            for (int i = 0; i < Side; i++)
            {
                breast.Display[i] = breast.Goal[i] + shown[i];
                // What's shown stays out of the props (eased at the rim, which is held to the body).
                if (_props.Length > 0 && _surface.Length == 0)
                {
                    var pushed = PushOutOfProps(breast, i, breast.Display[i]);
                    breast.Display[i] += (pushed - breast.Display[i]) * Mobility[i];
                }
                _move = MathF.Max(_move, Vector3.Distance(breast.Display[i], breast.Target[i]));
            }
            ProjectSurface(breast, breast.Display, null, remember: false);
            Lock(breast, breast == state.Left ? state.Right : state.Left, self, breast == state.Left ? 0 : 1);
            var centre = Vector3.Zero;
            for (int i = 0; i < Side; i++)
                centre += breast.Target[i];
            centre /= Side;
            foreach (var sp in _surface)
            {
                _debugSurface.Add(At(breast.Display, sp));
                var rest = At(breast.Target, sp);
                _grabSurface.Add(rest);
                var outward = rest - centre;
                _grabNormals.Add(outward.LengthSquared() > 1e-12f ? Vector3.Normalize(outward) : Vector3.UnitZ);
            }
            Write(skeleton, breast, uniform, nippleScale, nippleTilt);
            for (int i = 0; i < Side; i++)
                if (skeleton.NameOf(breast.Bones[i]) is { Length: > 0 } boneName)
                    shifts[boneName] = Vector3.TransformNormal(breast.Display[i] - breast.Target[i], skeleton.WorldToModel);
            if (breast.NippleBone >= 0 && skeleton.NameOf(breast.NippleBone).Length > 0)
            {
                var nip = Vector3.Zero;
                foreach (var (k, w) in breast.NippleCorners)
                    nip += (breast.Display[k] - breast.Target[k]) * w;
                shifts[skeleton.NameOf(breast.NippleBone)] = Vector3.TransformNormal(nip, skeleton.WorldToModel);
            }
        }
        _shiftsBuilding[self] = shifts;
        if (_part.Region)
            PublishBelly(state, self);
    }

    // ---- The belly as something the breasts rest on

    /// <summary>An ellipsoid in its own axes (world space).</summary>
    private readonly record struct Ellipsoid(Vector3 Centre, Vector3 Side, Vector3 Up, Vector3 Forward, Vector3 Radii)
    {
        // How far inside it a point is (0 outside), along the line from its centre.
        public float Depth(Vector3 q, out Vector3 outward)
        {
            var d = q - Centre;
            var l = new Vector3(Vector3.Dot(d, Side) / Radii.X, Vector3.Dot(d, Up) / Radii.Y, Vector3.Dot(d, Forward) / Radii.Z);
            float s = l.Length();
            float len = d.Length();
            outward = len > 1e-6f ? d / len : Forward;
            if (s >= 1f || s < 1e-4f)
                return 0f;
            return len * (1f / s - 1f);
        }
    }

    // Each character's belly now and at rest (as the belly soft body last had it), for the breasts.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, (Ellipsoid Now, Ellipsoid AtRest, long Ticks)> Bellies = new();
    private (Ellipsoid Now, Ellipsoid AtRest, long Ticks)? _belly;

    // The belly's front as an ellipsoid from its box: centred on the back face in the middle of the body, at the
    // oval's height; as wide as both halves, about as tall as the oval, as deep as the belly's front sits in the box.
    private Ellipsoid? BellyShape(Vector3[] l, Vector3[] r)
    {
        int cols = _part.Columns, rows = _part.Rows, perLayer = _part.PerLayer;
        if (!_part.Lattice || _part.Layers < 2 || rows < 2 || cols < 2)
            return null;
        int Id(int layer, int row, int col) => layer * perLayer + row * cols + col;
        int mid = rows / 2;
        var up = l[Id(0, 0, 0)] - l[Id(0, rows - 1, 0)];
        var forward = l[Id(1, mid, 0)] - l[Id(0, mid, 0)];
        float height = up.Length();
        if (height < 1e-4f)
            return null;
        up /= height;
        forward -= up * Vector3.Dot(forward, up);
        float depth = forward.Length();
        if (depth < 1e-4f)
            return null;
        forward /= depth;
        var side = Vector3.Cross(up, forward);
        float width = Vector3.Distance(l[Id(0, mid, cols - 1)], r[Id(0, mid, cols - 1)]) * 0.5f;
        float at = MdlRigger.RegionCentre * (rows - 1);
        int r0 = Math.Clamp((int)MathF.Floor(at), 0, rows - 2);
        float f = at - r0;
        var centre = (Vector3.Lerp(l[Id(0, r0, 0)], l[Id(0, r0 + 1, 0)], f) + Vector3.Lerp(r[Id(0, r0, 0)], r[Id(0, r0 + 1, 0)], f)) * 0.5f;
        // (a fitted box has the belly's front about 0.59 of the way to its front face)
        var radii = new Vector3(MathF.Max(0.01f, width * 0.9f), MathF.Max(0.01f, height * 0.65f), MathF.Max(0.01f, depth * 0.6f));
        return new Ellipsoid(centre, side, up, forward, radii);
    }

    private void PublishBelly(State state, nint self)
    {
        if (BellyShape(state.Left.Display, state.Right.Display) is { } now && BellyShape(state.Left.RestTarget, state.Right.RestTarget) is { } rest
            && MathUtil.IsFinite(now.Centre) && MathUtil.IsFinite(now.Radii))
            Bellies[self] = (now, rest, Environment.TickCount64);
    }

    // A breast point out of the belly, by as much as it's further in than its rest spot was in the belly at rest
    // (so where they already touch at rest nothing changes): a growing or bouncing belly lifts and pushes the
    // breasts, and breasts falling onto it stop on it.
    private Vector3 PushOutOfBelly(Vector3 p, Vector3 rest, ref Vector3 velocity)
    {
        if (_belly is not { } b)
            return p;
        float allowed = b.AtRest.Depth(rest, out _);
        float depth = b.Now.Depth(p, out var outward);
        float push = depth - allowed;
        if (push <= 1e-5f)
            return p;
        p += outward * push;
        float into = Vector3.Dot(velocity, outward);
        if (into < 0f)
            velocity -= outward * into;
        return p;
    }

    /// <summary>Keep a swing point within the largest turn about the pivot, and the largest stretch / squash.</summary>
    private static bool LimitSwing(Vector3 pivot, Vector3 restTip, ref Vector3 swing, float maxAngle, float maxSquash)
    {
        var rest = restTip - pivot;
        var now = swing - pivot;
        float restLength = rest.Length();
        float nowLength = now.Length();
        if (restLength < 1e-5f)
            return false;
        bool limited = false;
        var dir = nowLength > 1e-6f ? now / nowLength : rest / restLength;
        var turn = MathUtil.FromTo(rest, dir);
        float angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(turn.W), 0f, 1f));
        if (angle > maxAngle)
        {
            turn = Quaternion.Slerp(Quaternion.Identity, turn, maxAngle / angle);
            dir = Vector3.Transform(rest / restLength, turn);
            limited = true;
        }
        float length = Math.Clamp(nowLength, restLength * (1f - maxSquash), restLength * (1f + maxSquash));
        if (MathF.Abs(length - nowLength) > 1e-6f)
            limited = true;
        swing = pivot + dir * length;
        return limited;
    }

    // How freely each grid point may move: full in the middle, less at the rim where the breast meets the chest
    // (so the edge doesn't tear away from the surrounding skin).
    private readonly float[] Mobility;

    private static float[] BuildMobility(RigPart part)
    {
        var m = new float[part.PerSide];
        for (int layer = 0; layer < part.Layers; layer++)
        {
            // Lattice: layers nearer the chest move less (the back face, the part's own bone, doesn't move at all),
            // so the volume bends smoothly from the body out to the front.
            float depth = !part.Lattice ? 1f
                : part.BackLayerBones ? 0.1f + 0.9f * layer / (float)Math.Max(1, part.Layers - 1)
                : (layer + 1) / (float)part.Layers;
            for (int r = 0; r < part.Rows; r++)
            {
                for (int c = 0; c < part.Columns; c++)
                {
                    bool edgeRow = r == 0 || r == part.Rows - 1;
                    bool edgeCol = c == 0 || c == part.Columns - 1;
                    float rim = part.Region
                        // (a belly half: its inner column is the middle of the belly, the freest; the outer one is
                        // the flank, held to the waist; the top under the ribs least of all)
                        ? (c == 0 ? 1f : 0.55f) * (r == 0 ? 0.6f : r == part.Rows - 1 ? 0.8f : 1f)
                        // (the butt's bottom row is its crease with the thigh: held to the body more)
                        : part.Lattice && part.Backward && r == part.Rows - 1
                        ? (edgeCol ? 0.4f : 0.5f)
                        : part.Lattice
                        ? (edgeRow && edgeCol ? 0.65f : edgeRow || edgeCol ? 0.8f : 1f)
                        : (edgeRow && edgeCol ? 0.45f : edgeRow || edgeCol ? 0.7f : 1f);
                    m[layer * part.PerLayer + r * part.Columns + c] = rim * depth;
                }
            }
        }
        return m;
    }

    /// <summary>
    /// Make the displayed offsets move together as one smooth surface: average each point with its neighbours,
    /// ease the rim, keep neighbours from moving too differently (no folding into itself), cap the reach.
    /// </summary>
    private void Smooth(Breast b, Span<Vector3> offsets, float reach)
    {
        Span<Vector3> next = stackalloc Vector3[Side];
        Span<int> count = stackalloc int[Side];
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < Side; i++)
            {
                next[i] = Vector3.Zero;
                count[i] = 0;
            }
            foreach (var (a, c) in Links)
            {
                next[a] += offsets[c];
                next[c] += offsets[a];
                count[a]++;
                count[c]++;
            }
            for (int i = 0; i < Side; i++)
                if (count[i] > 0)
                    offsets[i] = offsets[i] * 0.5f + next[i] / count[i] * 0.5f;
        }

        for (int i = 0; i < Side; i++)
            offsets[i] *= Mobility[i];

        // Neighbours may not differ by more than a share of their spacing: the surface can stretch and ripple but
        // not cross over itself.
        for (int iteration = 0; iteration < 3; iteration++)
        {
            foreach (var (a, c) in Links)
            {
                float rest = Vector3.Distance(b.Target[a], b.Target[c]);
                var diff = offsets[a] - offsets[c];
                float len = diff.Length();
                float allowed = rest * 0.45f;
                if (len > allowed && len > 1e-6f)
                {
                    var fix = diff * ((len - allowed) / len * 0.5f);
                    offsets[a] -= fix;
                    offsets[c] += fix;
                }
            }
        }

        for (int i = 0; i < Side; i++)
        {
            float len = offsets[i].Length();
            if (len > reach)
                offsets[i] *= reach / len;
        }
    }

    /// <summary>Each grid bone's position (its rotation stays as the body set it), and its size from the shape sliders.</summary>
    private void Write(in RigSkeleton skeleton, Breast breast, float uniform, float nippleScale = 1f, float nippleTilt = 0f)
    {
        // The nipple bone rides on the lattice around it, sized with everything else and by the nipple shapes.
        if (breast.NippleBone >= 0)
        {
            var at = breast.NippleRest;
            foreach (var (k, w) in breast.NippleCorners)
                at += (breast.Display[k] - breast.RestTarget[k]) * w;
            var model = skeleton.WorldToModelPoint(at);
            if (MathUtil.IsFinite(model))
                skeleton.SetModelPosition(breast.NippleBone, model);
            float k2 = uniform * nippleScale;
            if (k2 != 1f)
                skeleton.SetModelScale(breast.NippleBone, skeleton.GetModelScale(breast.NippleParent) * k2);
            // Nipples up / down: the bone turned (the nipple, and the areola weighted round it, point up or down)
            // round the body's side to side axis, from how the body holds it this frame.
            if (nippleTilt != 0f)
            {
                var now = skeleton.GetModelFrame(breast.NippleBone).Rotation;
                var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -nippleTilt * MathF.PI / 180f);
                skeleton.SetModelRotation(breast.NippleBone, Quaternion.Normalize(turn * now));
            }
        }
        var root = skeleton.RootRotation;
        var inverseRoot = Quaternion.Inverse(root);
        for (int i = 0; i < Side; i++)
        {
            var model = skeleton.WorldToModelPoint(breast.Display[i]);
            if (MathUtil.IsFinite(model))
                skeleton.SetModelPosition(breast.Bones[i], model);

            // Turn each bone with the surface around it, so what sits in front of it (the nipple, the outer
            // skin) tilts with the surface instead of being sheared or pushed into it. (Not for a lattice: there
            // every vertex sits between bones, and moving them is all it takes to bend the volume smoothly.)
            var turn = _part.Lattice ? Quaternion.Identity : SurfaceTurn(breast, i);
            if (turn != Quaternion.Identity)
            {
                var modelTurn = Quaternion.Normalize(inverseRoot * turn * root);
                var parent = skeleton.GetModelFrame(breast.Parents[i]).Rotation;
                skeleton.SetModelRotation(breast.Bones[i], Quaternion.Normalize(modelTurn * parent));
            }

            // Scaled with the shape sliders: together with the bones' positions (scaled about one point) every vertex
            // on them is scaled exactly, inside the box or out.
            if (uniform != 1f)
                skeleton.SetModelScale(breast.Bones[i], skeleton.GetModelScale(breast.Parents[i]) * uniform);
        }
    }

    private const float MaxSurfaceTurn = 25f * MathF.PI / 180f;

    /// <summary>How the surface normal at grid point <paramref name="i"/> turned from rest to now (world).</summary>
    private Quaternion SurfaceTurn(Breast b, int i)
    {
        int cols = _part.Columns, rows = _part.Rows;
        int r = i / cols, c = i % cols;
        int left = r * cols + Math.Max(0, c - 1), right = r * cols + Math.Min(cols - 1, c + 1);
        int up = Math.Max(0, r - 1) * cols + c, down = Math.Min(rows - 1, r + 1) * cols + c;
        var restNormal = Vector3.Cross(b.Target[right] - b.Target[left], b.Target[down] - b.Target[up]);
        var nowNormal = Vector3.Cross(b.Display[right] - b.Display[left], b.Display[down] - b.Display[up]);
        if (restNormal.LengthSquared() < 1e-14f || nowNormal.LengthSquared() < 1e-14f)
            return Quaternion.Identity;
        var turn = MathUtil.FromTo(restNormal, nowNormal);
        float angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(turn.W), 0f, 1f));
        if (angle < 1e-4f)
            return Quaternion.Identity;
        if (angle > MaxSurfaceTurn)
            turn = Quaternion.Slerp(Quaternion.Identity, turn, MaxSurfaceTurn / angle);
        return turn;
    }

    /// <summary>One side's own axes (outward from the middle, up, forward), from its grid as it sits on the body now.</summary>
    private bool Axes(Breast b, Vector3 middle, out Vector3 outward, out Vector3 up, out Vector3 forward)
    {
        int cols = _part.Columns, rows = _part.Rows;
        outward = up = forward = default;
        var across = Vector3.Zero;
        var down = Vector3.Zero;
        for (int r = 0; r < rows; r++)
            across += b.Target[r * cols + cols - 1] - b.Target[r * cols];
        for (int c = 0; c < cols; c++)
            down += b.Target[(rows - 1) * cols + c] - b.Target[c];
        if (across.LengthSquared() < 1e-12f || down.LengthSquared() < 1e-12f)
            return false;
        outward = Vector3.Normalize(across);
        if (Vector3.Dot(outward, b.Origin - middle) < 0)
            outward = -outward;
        up = -down - outward * Vector3.Dot(-down, outward);
        if (up.LengthSquared() < 1e-12f)
            return false;
        up = Vector3.Normalize(up);
        forward = Vector3.Cross(outward, up);
        if (Vector3.Dot(forward, Centre(b.Target) - b.Origin) < 0)
            forward = -forward;
        return true;
    }

    /// <summary>
    /// The blend shapes: each set shape moves every node by its sculpted offset (in the box's own axes and size, so it
    /// fits any body and follows the pose), times its amount.
    /// </summary>
    // Breast 1..5: each layer of the lattice (base, middle, front) widened or narrowed about its own middle, across
    // (not along) the breast, by the parts that lie in it: 1 the base, 2 a bit out (between base and middle), 3 the
    // middle, 4 the areolas and 5 the tip (both at the front; they size the nipple bone too).
    private void ApplyParts(in RigSkeleton skeleton, Breast b, SoftBodySettings s, Vector3 middle)
    {
        float p1 = Math.Clamp(s.Part1, 0.1f, 5f), p2 = Math.Clamp(s.Part2, 0.1f, 5f), p3 = Math.Clamp(s.Part3, 0.1f, 5f);
        float p4 = Math.Clamp(s.Part4, 0.1f, 5f), p5 = Math.Clamp(s.Part5, 0.1f, 5f);
        var move = s.PartMove ?? [];
        bool moved = false;
        for (int k = 0; k < move.Length; k++)
            moved |= move[k] != 0f && float.IsFinite(move[k]);
        if (p1 == 1f && p2 == 1f && p3 == 1f && p4 == 1f && p5 == 1f && !moved)
            return;
        if (!_part.Lattice)
            return;
        // Along the way the breast's own bone points (as it's held now: a body mod's breasts pointing out and down
        // shape along that), not the character's axes; the lattice's own axes if the bone can't be read.
        if (!BoneAxes(skeleton, b, middle, out var outward, out var upAxis, out var forward)
            && !Axes(b, middle, out outward, out upAxis, out forward))
            return;
        forward = Outward(b, forward);
        // (moves are in breast-bone separations, like Lift and Spacing)
        float separation = 0.17f;
        {
            var c = Vector3.Zero;
            for (int k = 0; k < _part.PerLayer; k++)
                c += b.Target[k];
            separation = Math.Clamp(Vector3.Distance(c / _part.PerLayer, middle) * 2f, 0.03f, 1f);
        }
        Vector3 MoveOf(int part)
        {
            if (part * 3 + 2 >= move.Length)
                return Vector3.Zero;
            var m = new Vector3(move[part * 3], move[part * 3 + 1], move[part * 3 + 2]);
            return MathUtil.IsFinite(m) ? (outward * m.X + upAxis * m.Y + forward * m.Z) * separation : Vector3.Zero;
        }
        int perLayer = _part.PerLayer, layers = _part.Layers;
        // Testicles grow every way (each part bigger all round, and longer from the base), not only across.
        bool allWays = _part == RigParts.Testicles;
        var baseCentre = Vector3.Zero;
        for (int k = 0; k < perLayer; k++)
            baseCentre += b.Target[k];
        baseCentre /= perLayer;
        for (int l = 0; l < layers; l++)
        {
            float t = layers > 1 ? l / (float)(layers - 1) : 1f; // 0 the base, 1 the front
            // each part's share of this layer: by how near its place along the breast is (0, 0.25, 0.5, 0.75, 1)
            float W(float at) => MathF.Max(0f, 1f - MathF.Abs(t - at) / 0.5f);
            float f = MathF.Pow(p1, W(0f)) * MathF.Pow(p2, W(0.25f)) * MathF.Pow(p3, W(0.5f))
                      * MathF.Pow(p4, W(0.75f) * 0.8f) * MathF.Pow(p5, W(1f) * 0.6f);
            var shift = moved ? MoveOf(0) * W(0f) + MoveOf(1) * W(0.25f) + MoveOf(2) * W(0.5f) + MoveOf(3) * W(0.75f) + MoveOf(4) * W(1f) : Vector3.Zero;
            if (MathF.Abs(f - 1f) < 1e-4f && shift == Vector3.Zero)
                continue;
            var centre = Vector3.Zero;
            for (int k = 0; k < perLayer; k++)
                centre += b.Target[l * perLayer + k];
            centre /= perLayer;
            if (allWays)
            {
                // (the layer's place pushed out from the base along the part by its size too: it gets longer)
                var fromBase = centre - baseCentre;
                var alongBase = forward * Vector3.Dot(fromBase, forward);
                var newCentre = baseCentre + (fromBase - alongBase) + alongBase * f;
                for (int k = 0; k < perLayer; k++)
                {
                    int i = l * perLayer + k;
                    b.Target[i] = newCentre + (b.Target[i] - centre) * f + shift;
                }
                continue;
            }
            // (the butt across from the layer's inner edge, at the cleft, like Width: never through the other cheek)
            float innerAt = 0f;
            if (_part == RigParts.Butt)
            {
                innerAt = float.MaxValue;
                for (int k = 0; k < perLayer; k++)
                    innerAt = MathF.Min(innerAt, Vector3.Dot(b.Target[l * perLayer + k] - centre, outward));
            }
            for (int k = 0; k < perLayer; k++)
            {
                int i = l * perLayer + k;
                var d = b.Target[i] - centre;
                var along = forward * Vector3.Dot(d, forward);
                var acrossOut = outward * innerAt;
                b.Target[i] = centre + along + acrossOut + (d - along - acrossOut) * f + shift;
            }
        }
    }

    // Tilt: the whole breast turned about the middle of its base (where it meets the chest), out / in and up / down,
    // along its own bone's axes.
    private void ApplyTilt(in RigSkeleton skeleton, Breast b, SoftBodySettings s, Vector3 middle)
    {
        float outDeg = Math.Clamp(s.TiltOut, -80f, 80f), upDeg = Math.Clamp(s.TiltUp, -80f, 80f);
        if ((outDeg == 0f && upDeg == 0f) || !_part.Lattice)
            return;
        if (!BoneAxes(skeleton, b, middle, out var outward, out var up, out var forward)
            && !Axes(b, middle, out outward, out up, out forward))
            return;
        forward = Outward(b, forward);
        var pivot = Vector3.Zero;
        for (int k = 0; k < _part.PerLayer; k++)
            pivot += b.Target[k];
        pivot /= _part.PerLayer;
        float o = outDeg * MathF.PI / 180f, u = upDeg * MathF.PI / 180f;
        var turnOut = MathUtil.FromTo(forward, Vector3.Normalize(forward * MathF.Cos(o) + outward * MathF.Sin(o)));
        var turnUp = MathUtil.FromTo(forward, Vector3.Normalize(forward * MathF.Cos(u) + up * MathF.Sin(u)));
        var turn = Quaternion.Normalize(turnUp * turnOut);
        for (int i = 0; i < Side; i++)
            b.Target[i] = pivot + Vector3.Transform(b.Target[i] - pivot, turn);
    }

    // "Forward" for the parts' 1..5 and tilt: the way the part grows out of the body (base layer to the outermost),
    // so the butt's goes back and the testicles' out and down. (Breasts kept as they were: their bone's forward.)
    private Vector3 Outward(Breast b, Vector3 forward)
    {
        if (_part == RigParts.Breasts || _part.Layers < 2)
            return forward;
        int per = _part.PerLayer, last = (_part.Layers - 1) * per;
        var baseC = Vector3.Zero;
        var outerC = Vector3.Zero;
        for (int k = 0; k < per; k++)
        {
            baseC += b.Target[k];
            outerC += b.Target[last + k];
        }
        return Vector3.Dot(forward, outerC - baseC) < 0f ? -forward : forward;
    }

    // The part's own bone's axes (world): which of its axes is "forward" is the one nearest the character's forward,
    // "up" the one nearest its up (so a bone turned to point out and down keeps its own way), "outward" away from the
    // middle between the two sides.
    private static bool BoneAxes(in RigSkeleton skeleton, Breast b, Vector3 middle, out Vector3 outward, out Vector3 up, out Vector3 forward)
    {
        outward = up = forward = default;
        int bone = b.Parents.Length > 0 ? b.Parents[0] : -1;
        if (bone < 0)
            return false;
        var rotation = skeleton.GetModelFrame(bone).Rotation;
        if (!MathUtil.IsFinite(rotation))
            return false;
        Vector3[] axes =
        [
            Vector3.Transform(Vector3.UnitX, rotation), Vector3.Transform(Vector3.UnitY, rotation), Vector3.Transform(Vector3.UnitZ, rotation),
        ];
        Vector3 Nearest(Vector3 want, Vector3? not)
        {
            Vector3 best = Vector3.Zero;
            float bestDot = -2f;
            foreach (var a in axes)
                foreach (var s in new[] { a, -a })
                {
                    if (not is { } n && MathF.Abs(Vector3.Dot(s, n)) > 0.9f)
                        continue;
                    float d = Vector3.Dot(s, want);
                    if (d > bestDot)
                    {
                        bestDot = d;
                        best = s;
                    }
                }
            return best;
        }
        var f = Nearest(Vector3.UnitZ, null);
        var u = Nearest(Vector3.UnitY, f);
        if (f == Vector3.Zero || u == Vector3.Zero)
            return false;
        var root = skeleton.RootRotation;
        forward = Vector3.Normalize(Vector3.Transform(f, root));
        up = Vector3.Normalize(Vector3.Transform(u, root));
        outward = Vector3.Normalize(Vector3.Cross(up, forward));
        // (away from the middle between the two sides)
        if (Vector3.Dot(outward, b.Origin - middle) < 0f)
            outward = -outward;
        return MathUtil.IsFinite(outward) && MathUtil.IsFinite(up) && MathUtil.IsFinite(forward);
    }

    private void ApplyShapes(Breast b, bool left, IReadOnlyDictionary<string, float>? amounts, Vector3 middle)
    {
        if (!_part.Lattice || amounts == null || amounts.Count == 0 || !Axes(b, middle, out var outward, out var up, out var forward))
            return;
        int cols = _part.Columns, rows = _part.Rows, perLayer = _part.PerLayer, layers = _part.Layers;
        // The box's size: average width (first to last column), height (top to bottom row), depth (back to front).
        float width = 0f, height = 0f, depth = 0f;
        for (int l = 0; l < layers; l++)
            for (int r = 0; r < rows; r++)
                width += Vector3.Distance(b.Target[l * perLayer + r * cols], b.Target[l * perLayer + r * cols + cols - 1]);
        for (int l = 0; l < layers; l++)
            for (int c = 0; c < cols; c++)
                height += Vector3.Distance(b.Target[l * perLayer + c], b.Target[l * perLayer + (rows - 1) * cols + c]);
        for (int k = 0; k < perLayer; k++)
            depth += Vector3.Distance(b.Target[k], b.Target[(layers - 1) * perLayer + k]);
        width /= layers * rows;
        height /= layers * cols;
        depth /= perLayer;
        foreach (var shape in BodyShapes.For(_part))
        {
            float amount = BodyShapes.Amount(amounts, shape.Name);
            if (amount == 0f || (left ? shape.Left : shape.Right) == null)
                continue;
            for (int i = 0; i < Side; i++)
            {
                var d = shape.Node(left, i) * amount;
                b.Target[i] += outward * (d.X * width) + up * (d.Y * height) + forward * (d.Z * depth);
            }
        }
    }

    /// <summary>
    /// A region part (the belly) grown: both halves' boxes moved forward (and a little down), and spread out across and
    /// up and down about one point at the back of the belly (in the middle, at the height the weighting's oval is
    /// centred on), like a pregnant belly. Never stretched front to back, so the belly's own relief (the navel, the
    /// line down the middle) isn't deepened as it grows. The vertices on the box move by exactly that, times their
    /// share of the oval (the box's weights reproduce any even move), so it grows round and smooth with no edge, and
    /// the physics springs toward the grown shape.
    /// </summary>
    private void Grow(in RigSkeleton skeleton, State state, float amount, float bias)
    {
        int cols = _part.Columns, rows = _part.Rows, perLayer = _part.PerLayer;
        if (!_part.Lattice || _part.Layers < 2 || rows < 2 || cols < 2)
            return;
        int Id(int layer, int row, int col) => layer * perLayer + row * cols + col;
        var l = state.Left.Target;
        int midRow = rows / 2;
        var across = l[Id(0, midRow, cols - 1)] - l[Id(0, midRow, 0)];
        var up = l[Id(0, 0, 0)] - l[Id(0, rows - 1, 0)];
        var forward = l[Id(1, midRow, 0)] - l[Id(0, midRow, 0)];
        float height = up.Length();
        if (height < 1e-4f || forward.LengthSquared() < 1e-10f || across.LengthSquared() < 1e-10f)
            return;
        up /= height;
        forward -= up * Vector3.Dot(forward, up);
        if (forward.LengthSquared() < 1e-10f)
            return;
        forward = Vector3.Normalize(forward);
        var side = Vector3.Cross(up, forward);
        if (Vector3.Dot(side, across) < 0f)
            side = -side;
        // How big this body is: its hip joints apart (the box's own unit), else from the box's height.
        float unit = height / 1.55f;
        if (_part.SeparationBones is { } hips)
        {
            int a = skeleton.IndexOf(hips.Left), b = skeleton.IndexOf(hips.Right);
            if (a >= 0 && b >= 0)
            {
                float d = Vector3.Distance(skeleton.ModelToWorldPoint(skeleton.GetModelPosition(a)), skeleton.ModelToWorldPoint(skeleton.GetModelPosition(b)));
                if (d > 0.01f && d < 2f)
                    unit = d;
            }
        }
        // The point it spreads from: the back face, in the middle of the body, at the oval's height.
        float at = MdlRigger.RegionCentre * (rows - 1);
        int r0 = Math.Clamp((int)MathF.Floor(at), 0, rows - 2);
        float f = at - r0;
        var centre = (Vector3.Lerp(l[Id(0, r0, 0)], l[Id(0, r0 + 1, 0)], f)
            + Vector3.Lerp(state.Right.Target[Id(0, r0, 0)], state.Right.Target[Id(0, r0 + 1, 0)], f)) * 0.5f;
        float g = amount;
        float sx = MathF.Max(0.2f, 1f + g * (0.5f - 0.15f * bias)); // across
        float sy = MathF.Max(0.2f, 1f + g * 0.25f);                  // up and down
        // (a full-term belly sticks out about a hip-width's worth; it hangs a little lower too)
        var move = forward * (g * (0.95f + 0.25f * bias) * unit) - up * (g * 0.15f * unit);
        foreach (var half in new[] { state.Left, state.Right })
            for (int i = 0; i < Side; i++)
            {
                var d = half.Target[i] - centre;
                float x = Vector3.Dot(d, side), y = Vector3.Dot(d, up), z = Vector3.Dot(d, forward);
                half.Target[i] = centre + side * (x * sx) + up * (y * sy) + forward * z + move;
            }
    }

    /// <summary>Something between the butt's cheeks parts them (off: props only dent the skin).</summary>
    public static bool ButtPartOn = true;
    /// <summary>The furthest a cheek is moved aside (m), and how much room is left around the prop (m).</summary>
    public static float ButtPartMax = 0.09f, ButtPartMargin = 0.004f;
    /// <summary>Most the research console saw a cheek parted by, last frame (m).</summary>
    public static float ButtPartSeen;
    public static int ButtPartProps;
    public static bool ButtPartWatch;
    public static float ButtPartNear = float.MaxValue;
    public static string ButtPartNote = "";

    /// <summary>
    /// The butt's cheeks parted by what's between them. A prop only dented the skin where it touched: a shaft laid in the
    /// cleft sat on top of two cheeks that stayed shut under it (or went through them), and only a prop much fatter
    /// than what it stood for did anything. So where a prop reaches the middle of the body between the cheeks, each
    /// cheek's box is moved aside by as much as the prop takes up on its side: most at the cheek's inner face, less
    /// toward its outer side (the cheek is squeezed, not shoved), mostly at the rows and layers the prop is at and a
    /// little everywhere (flesh gives way as a whole). Eased in and out, quicker to open than to close.
    /// </summary>
    private void PartCheeks(State state, float dt)
    {
        var props = ButtPartOn ? Props() : null;
        var middle = (state.Left.Origin + state.Right.Origin) * 0.5f;
        int cols = _part.Columns, rows = _part.Rows, per = _part.PerLayer, layers = Side / Math.Max(1, per);
        if (cols < 2 || rows * layers <= 0)
            return;
        float seen = 0f;
        float near = float.MaxValue;
        string nearNote = "";
        Span<float> want = stackalloc float[rows * layers];
        foreach (var b in new[] { state.Left, state.Right })
        {
            b.Part ??= new float[rows * layers];
            if (b.Part.Length != rows * layers || !Axes(b, middle, out var outward, out _, out _))
                continue;
            bool innerFirst = Vector3.Dot(b.Target[0] - middle, outward) <= Vector3.Dot(b.Target[cols - 1] - middle, outward);
            want.Clear();
            float most = 0f;
            if (props != null)
                for (int l = 0; l < layers; l++)
                    for (int r = 0; r < rows; r++)
                    {
                        int at = l * per + r * cols + (innerFirst ? 0 : cols - 1);
                        var p = b.Target[at];
                        // (the outermost layer also stands for the skin past it: the box ends inside the cheek, and what
                        // lies in the cleft between the cheeks' crests is further out than any of its points)
                        var step = l == layers - 1 && layers > 1 ? p - b.Target[at - per] : Vector3.Zero;
                        float need = 0f;
                        for (int e = 0; e < (l == layers - 1 && layers > 1 ? 4 : 1); e++)
                        {
                        var pe = p + step * (0.5f * e);
                        // (the same row and layer, on the middle of the body: where the two cheeks meet)
                        var q = pe - outward * Vector3.Dot(pe - middle, outward);
                        foreach (var prop in props)
                        {
                            if (!(prop.Bones || prop.Mesh) || Skip(prop))
                                continue;
                            float radius = prop.Radius + ButtPartMargin;
                            float dist = prop.Gap(q, out var core, out _);
                            if (ButtPartWatch && dist < near) { near = dist; nearNote = FormattableString.Invariant($"nearest prop {dist * 100f:0.0} cm from the middle at {q.X:0.00} {q.Y:0.00} {q.Z:0.00} (prop core {core.X:0.00} {core.Y:0.00} {core.Z:0.00}, radius {prop.Radius * 100f:0.0} cm), inner point across {Vector3.Dot(p - middle, outward) * 100f:0.0} cm, layer step {step.Length() * 100f:0.0} cm"); }
                            if (!(dist < radius))
                                continue;
                            // How far the prop reaches onto this cheek's side there.
                            var v = core - q;
                            float across = Vector3.Dot(v, outward);
                            float off = MathF.Max(0f, v.LengthSquared() - across * across);
                            float reach = across + MathF.Sqrt(MathF.Max(0f, radius * radius - off));
                            if (dist < 0f)
                                reach = MathF.Max(reach, radius - dist);
                            if (float.IsFinite(reach))
                                need = MathF.Max(need, reach);
                        }
                        }
                        need = Math.Clamp(need, 0f, ButtPartMax);
                        want[l * rows + r] = need;
                        most = MathF.Max(most, need);
                    }
            float open = dt > 0f ? 1f - MathF.Exp(-dt / 0.04f) : 0f, close = dt > 0f ? 1f - MathF.Exp(-dt / 0.15f) : 0f;
            for (int k = 0; k < b.Part.Length; k++)
            {
                float goal = 0.65f * want[k] + 0.35f * most;
                b.Part[k] += (goal - b.Part[k]) * (goal > b.Part[k] ? open : close);
                if (!float.IsFinite(b.Part[k]))
                    b.Part[k] = 0f;
                seen = MathF.Max(seen, b.Part[k]);
            }
            for (int l = 0; l < layers; l++)
                for (int r = 0; r < rows; r++)
                {
                    float part = b.Part[l * rows + r];
                    if (part < 1e-5f)
                        continue;
                    for (int c = 0; c < cols; c++)
                    {
                        int fromInner = innerFirst ? c : cols - 1 - c;
                        b.Target[l * per + r * cols + c] += outward * (part * (1f - 0.55f * fromInner / (cols - 1)));
                    }
                }
        }
        ButtPartSeen = MathF.Max(ButtPartSeen, seen);
        if (ButtPartWatch && nearNote.Length > 0 && near < ButtPartNear) { ButtPartNear = near; ButtPartNote = nearNote; }
        ButtPartProps = Math.Max(ButtPartProps, props?.Length ?? -1);
    }

    /// <summary>How close to the middle of the body (m) a butt cheek's box starts being held back from it.</summary>
    public static float ButtPress = 0.012f;

    /// <summary>
    /// The butt's cheeks pressed together (Spacing below 0, or anything else that moves them in): a cheek's box never
    /// goes through the middle of the body. A point of it that would is held on its own side, closer to the middle the
    /// further it was pushed, never reaching it and never out of order with the points beside it: the cheek flattens
    /// against the other one, as flesh does. (Moved in as a whole, the two boxes went through each other, while the skin
    /// right in the cleft, shared between both, stayed where it was: the cheeks crossed and the gap stayed.)
    /// </summary>
    private void PressTogether(Breast b, Vector3 middle)
    {
        if (!Axes(b, middle, out var outward, out _, out _))
            return;
        float k = MathF.Max(1e-4f, ButtPress);
        for (int i = 0; i < Side; i++)
        {
            float a = Vector3.Dot(b.Target[i] - middle, outward);
            if (a >= k)
                continue;
            b.Target[i] += outward * (k * MathF.Exp((a - k) / k) - a);
        }
    }

    /// <summary>
    /// Scale one grid in its own frame (across, up, forward, taken from the grid as it sits on the body now, so it
    /// follows the pose) around the breast bone, then move it.
    /// </summary>
    private void Reshape(Breast b, SoftBodySettings s, float separation, Vector3 middle, Vector3? sharedPivot = null, float shapeScale = 1f)
    {
        if (!Axes(b, middle, out var outward, out var up, out var forward))
            return;

        float size = Math.Clamp(s.Size * shapeScale, 0.1f, 5f);
        var scale = new Vector3(size * Math.Clamp(s.Width, 0.1f, 5f), size * Math.Clamp(s.Height, 0.1f, 5f),
            size * Math.Clamp(s.Projection, 0.1f, 5f));
        var shift = outward * (Math.Clamp(s.Spacing, -3f, 3f) * separation) + up * (Math.Clamp(s.Lift, -3f, 3f) * separation);

        // Every point in this part's own axes (outward, up, forward), from its bone.
        Span<Vector3> local = stackalloc Vector3[Side];
        var centre = Vector3.Zero;
        float back = float.MaxValue, top = float.MinValue, inner = float.MaxValue;
        for (int i = 0; i < Side; i++)
        {
            var rel = b.Target[i] - b.Origin;
            local[i] = new Vector3(Vector3.Dot(rel, outward), Vector3.Dot(rel, up), Vector3.Dot(rel, forward));
            centre += local[i];
            back = MathF.Min(back, local[i].Z);
            top = MathF.Max(top, local[i].Y);
            inner = MathF.Min(inner, local[i].X);
        }
        centre /= Side;

        // What it grows from: breasts from their base on the chest (centred across and up); testicles from one
        // point shared by both sides. The bones are scaled by the same amount (see Write), so with Size alone this
        // is an exact scaling of the modelled shape: no creases, seams or flattening at any size.
        Vector3 pivot;
        if (sharedPivot is { } world)
        {
            var rel = world - b.Origin;
            pivot = new Vector3(Vector3.Dot(rel, outward), Vector3.Dot(rel, up), Vector3.Dot(rel, forward));
        }
        else
            // (a belly half from the middle of the body, so the two halves stay together)
            // (the butt across from its inner edge, at the cleft: the cheeks touch there, so grown from their middles
            // each would push its inner side through the other's and crumple the skin in the cleft)
            // (and out from its bone, not from the box's back face: the box sits on the outer part of the cheek, so
            // grown from its back face only the tip got longer; from the bone the whole cheek comes out, the skin
            // between following as the butt bone's own weights fade into the hips)
            pivot = new Vector3(_part.Region ? 0f : _part == RigParts.Butt ? inner : centre.X, centre.Y,
                _part == RigParts.Butt ? MathF.Min(back, 0f) : back);

        for (int i = 0; i < Side; i++)
        {
            var p = pivot + (local[i] - pivot) * scale;
            b.Target[i] = b.Origin + outward * p.X + up * p.Y + forward * p.Z + shift;
        }
    }

    // Push a point out of any body collider it has gone into further than it already was at rest (so rough
    // collider sizes never push the breast out of its own resting shape), and fully out of any prop.
    private void Collide(Breast breast, int i, float floor, bool bodyColliders)
    {
        var p = breast.Position[i];
        var rest = breast.Target[i];
        foreach (var prop in _surface.Length > 0 ? Array.Empty<PropWorld>() : _props)
        {
            // Strength: how far of the way out a prop pushes (below 1 the breast gives in to it).
            var velocity = breast.Velocity[i];
            float radius = prop.Radius * prop.BoneStrength + _skin;
            var key = (prop.Id, i);
            float dist = prop.Gap(p, out _, out var n);
            Vector3? side = null;
            if (breast.PropSide.TryGetValue(key, out var was))
            {
                // Across the prop's length as it is now (it may have turned since).
                var across = prop.Shape.Across(was);
                if (across.LengthSquared() > 1e-8f)
                    side = Vector3.Normalize(across);
            }
            if (dist >= radius)
            {
                // Right across it since last frame (out the other side, still close): it slipped through,
                // so back to the side it was on.
                bool crossed = side is { } before && dist > 1e-6f && Vector3.Dot(n, before) < -0.2f && dist < radius * 2f + 0.02f;
                if (!crossed)
                {
                    // Outside: remember the side while it's close, forget it once well away.
                    if (dist < radius * 3f + 0.03f && dist > 1e-6f)
                        breast.PropSide[key] = n;
                    else
                        breast.PropSide.Remove(key);
                    continue;
                }
            }
            var pushed = PushOutFully(p, rest, prop.Shape, radius, ref velocity, side);
            if (_countHits)
                _propHits++;
            if (prop.Gap(pushed, out _, out var now) > 1e-6f)
                breast.PropSide[key] = now;
            float strength = Shared(_boneStrength);
            p += (pushed - p) * strength;
            breast.Velocity[i] += (velocity - breast.Velocity[i]) * strength;
        }
        if (!bodyColliders)
        {
            breast.Position[i] = p;
            return;
        }
        foreach (var c in _capsules)
            p = Contact(p, rest, c, ref breast.Velocity[i]);
        float hand = Math.Clamp(_col.HandSize, 0.1f, 4f), margin = Math.Clamp(_col.Margin, 0f, 10f) * 0.01f;
        foreach (var c in _otherHands)
        {
            if (c.Owner == _self ? !_col.OwnHands : !_col.OthersHands)
                continue;
            p = Contact(p, rest, c.Grown(hand, margin), ref breast.Velocity[i]);
        }
        if (_col.GrownBelly)
            p = PushOutOfBelly(p, rest, ref breast.Velocity[i]);
        // (where the swing, flattened on the floor, puts it: a breast squashed as far as it goes isn't pushed further)
        float allowed = MathF.Min(floor, MathF.Min(rest.Y, breast.Goal[i].Y));
        if (p.Y < allowed)
        {
            p.Y = allowed;
            if (breast.Velocity[i].Y < 0)
                breast.Velocity[i].Y = 0;
        }
        breast.Position[i] = p;
    }

    private const float SquashMin = 0.45f;
    // A capsule this thick (m) or more flattens the breast like a box does; thinner ones dent it.
    private const float SquashThick = 0.08f;

    /// <summary>
    /// Testicles: how far to move the whole sac (both sides together, the top held: each point by its mobility) so
    /// its surface is out of the props. Pushes from one side move it away from that side; pushes that cancel out
    /// (a thigh on each side) mean it's squeezed, so it slides out forward instead, or down if something's in front.
    /// </summary>
    private Vector3 SacEscape(State state, float size)
    {
        if (_props.Length == 0)
            return Vector3.Zero;
        var middle = (state.Left.Origin + state.Right.Origin) * 0.5f;
        if (!Axes(state.Left, middle, out _, out var up, out var forward))
            return Vector3.Zero;
        // The points: the surface points (or the grid points that move) of both sides, where the pose puts them.
        var points = new List<(Vector3 At, float Mob)>();
        foreach (var b in new[] { state.Left, state.Right })
        {
            if (_surface.Length > 0)
                foreach (var sp in _surface)
                {
                    float mob = 0f;
                    for (int k = 0; k < sp.Node.Length; k++)
                        mob += Mobility[sp.Node[k]] * sp.W[k];
                    if (mob >= 0.25f)
                        points.Add((At(b.Target, sp), mob));
                }
            else
                for (int i = 0; i < Side; i++)
                    if (Mobility[i] >= 0.25f)
                        points.Add((b.Target[i], Mobility[i]));
        }
        if (points.Count == 0)
            return Vector3.Zero;
        var centre = Vector3.Zero;
        foreach (var (at, _) in points)
            centre += at;
        centre /= points.Count;

        float maxShift = Math.Clamp(size * 2.5f, 0.02f, 0.15f);
        var shift = Vector3.Zero;
        for (int iteration = 0; iteration < 12; iteration++)
        {
            var sum = Vector3.Zero;
            float magnitude = 0f;
            int count = 0;
            bool blockedAhead = false;
            foreach (var (rest, mob) in points)
            {
                var point = rest + shift * mob;
                foreach (var prop in _props)
                {
                    if (prop.BoneStrength <= 0f)
                        continue;
                    float radius = prop.Radius * prop.BoneStrength + SurfaceSkin;
                    float dist = prop.Gap(point, out var core, out var n);
                    if (dist >= radius)
                        continue;
                    if (n.LengthSquared() < 0.5f)
                    {
                        // Right on its centre line: out the way the sac's middle is from it.
                        var away = centre + shift * 0.5f - core;
                        n = away.LengthSquared() > 1e-10f ? Vector3.Normalize(away) : forward;
                    }
                    var push = prop.IsBox ? n * prop.Shape.Exit(point, n, radius) : core + n * radius - point;
                    // The sac moves this point by mob of the shift: the shift it needs is push / mob.
                    push /= MathF.Max(mob, 0.3f);
                    sum += push;
                    magnitude += push.Length();
                    count++;
                    if (Vector3.Dot(n, forward) < -0.5f)
                        blockedAhead = true; // something in front pushing it back
                }
            }
            if (count == 0)
                break;
            var net = sum / count;
            // Pushes that cancel each other out: squeezed. Slide out (forward, or down when blocked in front).
            float squeeze = MathF.Max(0f, magnitude / count - net.Length());
            var slide = blockedAhead ? -up : forward;
            shift += (net + slide * squeeze) * 0.6f;
            float len = shift.Length();
            if (len > maxShift)
                shift *= maxShift / len;
            if (!MathUtil.IsFinite(shift))
                return Vector3.Zero;
        }
        return shift * _boneStrength;
    }

    private void Squash(Breast breast, Vector3 pivot, float floor, bool useFloor, float dt)
    {
        var arm = Centre(breast.Goal) - pivot;
        var axis = arm.LengthSquared() > 1e-8f ? Vector3.Normalize(arm) : Vector3.UnitY;

        // What it's pressed on: the deepest one into its rest shape. A plane through it (its surface, facing out).
        float deepest = 0f, strength = 1f, plane = 0f;
        Vector3 up = Vector3.Zero;
        if (useFloor)
            for (int i = 0; i < Side; i++)
            {
                float into = floor - breast.Goal[i].Y;
                if (into > deepest)
                {
                    deepest = into;
                    up = Vector3.UnitY;
                    plane = floor;
                    strength = 1f;
                }
            }
        foreach (var prop in _part.GrowsFromTop ? Array.Empty<PropWorld>() : _props)
        {
            if (prop.BoneStrength <= 0f || (!prop.IsBox && prop.Radius < SquashThick))
                continue;
            float radius = prop.Radius * prop.BoneStrength + SurfaceSkin;
            for (int i = 0; i < Side; i++)
            {
                if (Mobility[i] < 0.3f)
                    continue; // the base against the body: where it's attached, not what's pressed
                float gap = prop.Gap(breast.Goal[i], out var core, out var n);
                float into = radius - gap;
                if (into <= deepest || n.LengthSquared() < 0.5f)
                    continue;
                deepest = into;
                up = n;
                plane = Vector3.Dot(core + n * radius, n);
                strength = prop.BoneStrength * _boneStrength;
            }
        }

        // How much it faces what it's pressed on: none side on, all of it from about 35 degrees (faded between,
        // so turning doesn't switch it on or off at once).
        float need = 1f;
        if (deepest > 0f)
        {
            float toward = -Vector3.Dot(axis, up);
            float facing = Math.Clamp((toward - 0.15f) / 0.45f, 0f, 1f);
            // Flattening: shorter along its length, wider only along the surface (the across direction level with
            // it), so how far in any point goes depends only on the flattening: one answer, no jumping.
            var rise = up - axis * Vector3.Dot(axis, up);
            bool level = rise.LengthSquared() < 1e-6f;
            if (!level)
                rise = Vector3.Normalize(rise);
            _squashAxis = axis;
            _squashRise = level ? Vector3.Zero : rise;
            float Low(float k)
            {
                float low = float.MaxValue;
                for (int i = 0; i < Side; i++)
                    low = MathF.Min(low, Vector3.Dot(SquashAt(breast, pivot, i, k), up));
                return low;
            }
            if (facing > 0f && Low(1f) < plane)
            {
                float lo = SquashMin, hi = 1f;
                if (Low(lo) < plane)
                    need = lo;
                else
                {
                    for (int it = 0; it < 14; it++)
                    {
                        float mid = (lo + hi) * 0.5f;
                        if (Low(mid) >= plane)
                            lo = mid;
                        else
                            hi = mid;
                    }
                    need = lo;
                }
                need = 1f + (need - 1f) * facing * Math.Clamp(strength, 0f, 1f);
                breast.SquashAxis = axis;
                breast.SquashRise = _squashRise;
            }
        }
        // Eased: quick onto it (the collision covers the moment between), slower letting go, so it fills back out
        // instead of springing (the ripple doesn't get a kick from a sudden change of shape).
        if (dt > 0f)
        {
            float rate = need < breast.Squash ? 1f - MathF.Exp(-dt / 0.04f) : 1f - MathF.Exp(-dt / 0.18f);
            breast.Squash += (need - breast.Squash) * rate;
        }
        breast.Squash = float.IsFinite(breast.Squash) ? Math.Clamp(breast.Squash, SquashMin, 1f) : 1f;
        if (breast.Squash >= 0.9999f)
            return;
        // (letting go: the way it was last flattened, so it fills back out the way it went)
        _squashAxis = breast.SquashAxis;
        _squashRise = breast.SquashRise;
        Span<Vector3> squashed = stackalloc Vector3[Side];
        for (int i = 0; i < Side; i++)
            squashed[i] = SquashAt(breast, pivot, i, breast.Squash);
        for (int i = 0; i < Side; i++)
            breast.Goal[i] = squashed[i];
    }

    private Vector3 _squashAxis, _squashRise;
    private Vector3 SquashAt(Breast breast, Vector3 pivot, int i, float k)
    {
        var q = breast.Goal[i] - pivot;
        float along = Vector3.Dot(q, _squashAxis);
        var lateral = q - _squashAxis * along;
        var upright = _squashRise * Vector3.Dot(lateral, _squashRise);
        float wide = 1f + (1f / MathF.Sqrt(k) - 1f) * Mobility[i];
        return pivot + _squashAxis * (along * (along > 0f ? k : 1f)) + upright + (lateral - upright) * wide;
    }

    // Props are solid: a point inside one goes all the way out to its surface, the nearest way (or, from right on
    // its centre line, back toward where the body puts the point).
    private static Vector3 PushOutFully(Vector3 p, Vector3 rest, in Shape shape, float radius, ref Vector3 velocity, Vector3? side = null)
    {
        float dist = shape.Gap(p, out var closest, out var away);
        if (dist >= radius && side == null)
            return p;
        Vector3 normal;
        if (side is { } known)
        {
            normal = known; // the side it was on before it got in
        }
        else if (away.LengthSquared() > 0.5f)
            normal = away;
        else
        {
            var back = rest - closest;
            normal = back.LengthSquared() > 1e-12f ? Vector3.Normalize(back) : Vector3.UnitY;
        }
        float into = Vector3.Dot(velocity, normal);
        if (into < 0)
            velocity -= normal * into;
        // A box: straight out that way (its faces are flat, so its nearest point isn't the way out).
        return shape.Box ? p + normal * shape.Exit(p, normal, radius) : closest + normal * radius;
    }

    // A surface point that's inside a prop with no side remembered (the prop arrived on it, e.g. placed between the
    // breasts): out toward its own breast, the side of the prop where the body puts the point, never through to the
    // other one.
    private Vector3 OwnSide(Breast breast, in PropWorld prop, in (int[] Node, float[] W) point, Vector3 normal)
    {
        var home = At(breast.Target, point);
        prop.Gap(home, out _, out var fromAxis);
        if (fromAxis.LengthSquared() > 0.5f)
            return fromAxis;
        return normal.LengthSquared() > 0.5f ? normal : Vector3.UnitY;
    }

    // Locked hands carry the grid points: each goes where it was in the hand's space when the lock was made. Just
    // the part under the hand (fully near it, fading out further away and toward the chest), or the whole breast
    // the hand is on (all of it, the chest side a little less so it stays attached and stretches). The physics goes
    // on from there, so it still wobbles and the live mesh still dents on top.
    private void Lock(Breast breast, Breast other, nint self, int which)
    {
        static float Closest(Breast b, Vector3 at)
        {
            float best = float.MaxValue;
            for (int i = 0; i < b.Display.Length; i++)
                best = MathF.Min(best, Vector3.DistanceSquared(b.Display[i], at));
            return MathF.Sqrt(best);
        }
        foreach (var (owner, side, hand, strength, whole) in _locks)
        {
            var key = (self, which, owner, side);
            _heldSeen.Add(key);
            if (_held.TryGetValue(key, out var held) && held.Whole != whole)
                _held.Remove(key); // switched between whole and part: take hold again from where it is now
            if (!_held.TryGetValue(key, out held))
            {
                var local = new Vector3[Side];
                var weight = new float[Side];
                bool any = false;
                if (whole)
                {
                    // Only the breast this hand is on (the nearer one), and only once it's at it.
                    float here = Closest(breast, hand.Position);
                    if (here > LockWholeReach || Closest(other, hand.Position) < here)
                        continue;
                }
                for (int i = 0; i < Side; i++)
                {
                    local[i] = hand.PointToLocal(breast.Display[i]);
                    if (whole)
                        weight[i] = MathF.Min(1f, Mobility[i] * 1.6f);
                    else
                    {
                        float d = Vector3.Distance(breast.Display[i], hand.Position);
                        weight[i] = Math.Clamp(1f - (d - LockNear) / (LockFar - LockNear), 0f, 1f) * Mobility[i];
                    }
                    any |= weight[i] > 0f;
                }
                if (!any)
                    continue; // nowhere near this breast: try again next frame
                _held[key] = held = (local, weight, whole);
            }
            float s = Math.Clamp(strength, 0f, 1f);
            for (int i = 0; i < Side; i++)
            {
                float w = held.Weight[i] * s;
                if (w <= 0f)
                    continue;
                var to = hand.PointFromLocal(held.Local[i]);
                if (!MathUtil.IsFinite(to))
                    continue;
                breast.Display[i] = Vector3.Lerp(breast.Display[i], to, w);
                breast.Position[i] = Vector3.Lerp(breast.Position[i], to, w);
                breast.Velocity[i] *= 1f - w;
            }
        }
    }

    // The side of a prop a point was last on (across the prop's length as it is now), or null.
    private static Vector3? RememberedSide(Breast breast, in PropWorld prop, int i)
    {
        if (!breast.PropSide.TryGetValue((prop.Id, i), out var was))
            return null;
        var across = prop.Shape.Across(was);
        return across.LengthSquared() > 1e-8f ? Vector3.Normalize(across) : null;
    }

    // The shown point, out of the props on the side its simulated point is on (never shown through a finger).
    private Vector3 PushOutOfProps(Breast breast, int i, Vector3 p)
    {
        var none = Vector3.Zero;
        foreach (var prop in _props)
        {
            float radius = prop.Radius * prop.BoneStrength + _skin;
            Vector3? side = null;
            if (breast.PropSide.TryGetValue((prop.Id, i), out var was))
            {
                var across = prop.Shape.Across(was);
                if (across.LengthSquared() > 1e-8f)
                    side = Vector3.Normalize(across);
            }
            float dist = prop.Gap(p, out _, out var n);
            if (dist >= radius && !(side is { } before && dist > 1e-6f && Vector3.Dot(n, before) < -0.2f && dist < radius * 2f + 0.02f))
                continue;
            var pushed = PushOutFully(p, p, prop.Shape, radius, ref none, side);
            p += (pushed - p) * Shared(_boneStrength);
        }
        return p;
    }

    /// <summary>
    /// One body collider's push, as the Physics collisions settings say: how far out (Strength, eased in over
    /// Softness), the slide along it held back (Friction), and a bounce off it (Rebound).
    /// </summary>
    private Vector3 Contact(Vector3 p, Vector3 rest, in Capsule c, ref Vector3 velocity)
    {
        var before = velocity;
        var pushed = PushOut(p, rest, c, ref velocity);
        var move = pushed - p;
        float depth = move.Length();
        if (depth < 1e-7f)
            return p;
        var normal = move / depth;
        float k = Math.Clamp(_col.Strength, 0f, 1f);
        float soft = Math.Clamp(_col.Softness, 0f, 1f);
        if (soft > 0f)
            k *= MathF.Min(1f, depth / (soft * 0.02f));
        k = Shared(k);
        // (what's not pushed out keeps some of its speed into it: it sinks in rather than stopping)
        velocity = before + (velocity - before) * k;
        float into = Vector3.Dot(before, normal);
        // Bounces back only when it hit fast: slow contact never bounces (no jitter while resting on something).
        if (into < -NoBounceSpeed)
            velocity -= normal * (into * Math.Clamp(_col.Rebound, 0f, 1f) * k);
        var along = velocity - normal * Vector3.Dot(velocity, normal);
        float friction = Math.Clamp(_col.Friction, 0f, 1f);
        // Static friction: sliding slower than the push it just got (speed into it + how deep it was, per substep)
        // times the friction is held still (it grips); faster, it slides, slowed by the friction for the time this
        // call stands for (per second the same as one 60 fps frame used to give).
        float pushSpeed = MathF.Max(0f, -into) + depth * _invStep;
        if (_invStep > 0f && friction > 0f && along.Length() < friction * pushSpeed * 0.5f)
            velocity -= along * k;
        else if (_frictionShare > 0f)
            velocity -= along * ((1f - MathF.Pow(1f - friction, _frictionShare)) * k);
        return p + move * k;
    }

    private static Vector3 PushOut(Vector3 p, Vector3 rest, in Capsule c, ref Vector3 velocity)
    {
        var closest = ClosestOnSegment(c.A, c.B, p);
        var d = p - closest;
        float dist = d.Length();
        if (dist >= c.Radius)
            return p;
        // How deep the resting point already sits in this collider: allow that much.
        float restDist = Vector3.Distance(rest, ClosestOnSegment(c.A, c.B, rest));
        float minDist = MathF.Min(c.Radius, restDist);
        if (dist >= minDist)
            return p;
        Vector3 normal = dist > 1e-6f ? d / dist : Vector3.Normalize(p - rest + new Vector3(0, 1e-4f, 0));
        // Deep inside and on the far side of the axis from where it rests (the collider swung through it): out the
        // way it rests, not straight through to the other side.
        var restSide = rest - ClosestOnSegment(c.A, c.B, rest);
        if (restSide.LengthSquared() > 1e-10f && Vector3.Dot(normal, restSide) < 0f)
            normal = Vector3.Normalize(restSide);
        var pushed = closest + normal * minDist;
        float into = Vector3.Dot(velocity, normal);
        if (into < 0)
            velocity -= normal * into;
        return pushed;
    }

    private void BuildColliders(in ActorSkeleton skeleton, float size)
    {
        _capsules.Clear();
        // (the belly's are off by default: the upper arms hang against the waist, so they'd always be pushing its
        // sides in; hands, props and the floor still push it)
        float scale = skeleton.RootScale.Y;
        float margin = Math.Clamp(_col.Margin, 0f, 10f) * 0.01f;
        foreach (var side in new[] { "l", "r" })
        {
            if (_col.OwnArms)
                AddCapsule(skeleton, "j_ude_a_" + side, "j_ude_b_" + side, MathF.Max(0.30f * size, 0.045f) * Math.Clamp(_col.ArmSize, 0.1f, 4f) + margin);
            // (the thigh: hip joint to knee; only what goes deeper into it than the skin rests pushes)
            if (_col.Thighs)
                AddCapsule(skeleton, "j_asi_a_" + side, "j_asi_b_" + side, 0.075f * scale * Math.Clamp(_col.ThighSize, 0.1f, 4f) + margin);
        }
    }

    private void AddCapsule(in ActorSkeleton skeleton, string from, string to, float radius)
    {
        int a = skeleton.Info.IndexOf(from), b = skeleton.Info.IndexOf(to);
        if (a < 0 || b < 0)
            return;
        _capsules.Add(new Capsule(
            skeleton.ModelToWorldPoint(skeleton.GetModelPosition(a)),
            skeleton.ModelToWorldPoint(skeleton.GetModelPosition(b)), radius)); // radius is already in world units (size)
    }

    // Forearms and hands (any character's), as capsules: elbow -> wrist, wrist -> middle knuckle.
    private static void AddHands(in ActorSkeleton skeleton, List<Capsule> into, nint owner)
    {
        float scale = skeleton.RootScale.Y;
        foreach (var side in new[] { "l", "r" })
        {
            int elbow = skeleton.Info.IndexOf("j_ude_b_" + side);
            int wrist = skeleton.Info.IndexOf("j_te_" + side);
            int knuckle = skeleton.Info.IndexOf("j_naka_a_" + side);
            if (elbow >= 0 && wrist >= 0)
                into.Add(new Capsule(skeleton.ModelToWorldPoint(skeleton.GetModelPosition(elbow)),
                    skeleton.ModelToWorldPoint(skeleton.GetModelPosition(wrist)), 0.035f * scale, owner));
            if (wrist >= 0 && knuckle >= 0)
                into.Add(new Capsule(skeleton.ModelToWorldPoint(skeleton.GetModelPosition(wrist)),
                    skeleton.ModelToWorldPoint(skeleton.GetModelPosition(knuckle)), 0.04f * scale, owner));
        }
    }

    // Half the average spacing between neighbouring grid points (at rest).
    private float SkinDepth(Breast b)
    {
        float sum = 0f;
        int n = 0;
        foreach (var (a, c) in Links)
        {
            sum += Vector3.Distance(b.Target[a], b.Target[c]);
            n++;
        }
        return n > 0 ? Math.Clamp(sum / n * 0.5f, 0.002f, 0.08f) : 0.01f;
    }

    private static Vector3 ClosestOnSegment(Vector3 a, Vector3 b, Vector3 p)
    {
        var ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-10f)
            return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0f, 1f);
        return a + ab * t;
    }

    private static Vector3 Centre(Vector3[] points)
    {
        var sum = Vector3.Zero;
        foreach (var p in points)
            sum += p;
        return sum / points.Length;
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static (int, int)[] BuildLinks(RigPart part)
    {
        var links = new List<(int, int)>();
        int Id(int l, int r, int c) => l * part.PerLayer + r * part.Columns + c;
        for (int l = 0; l < part.Layers; l++)
        {
            for (int r = 0; r < part.Rows; r++)
            {
                for (int c = 0; c < part.Columns; c++)
                {
                    // Within the layer: across, down and both diagonals.
                    if (c + 1 < part.Columns) links.Add((Id(l, r, c), Id(l, r, c + 1)));
                    if (r + 1 < part.Rows) links.Add((Id(l, r, c), Id(l, r + 1, c)));
                    if (r + 1 < part.Rows && c + 1 < part.Columns) links.Add((Id(l, r, c), Id(l, r + 1, c + 1)));
                    if (r + 1 < part.Rows && c > 0) links.Add((Id(l, r, c), Id(l, r + 1, c - 1)));
                    // To the next layer: straight through and slanting, so the box resists shearing.
                    if (l + 1 < part.Layers)
                    {
                        links.Add((Id(l, r, c), Id(l + 1, r, c)));
                        if (r + 1 < part.Rows) links.Add((Id(l, r, c), Id(l + 1, r + 1, c)));
                        if (r > 0) links.Add((Id(l, r, c), Id(l + 1, r - 1, c)));
                        if (c + 1 < part.Columns) links.Add((Id(l, r, c), Id(l + 1, r, c + 1)));
                        if (c > 0) links.Add((Id(l, r, c), Id(l + 1, r, c - 1)));
                    }
                }
            }
        }
        return links.ToArray();
    }
}
