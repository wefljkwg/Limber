using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using Limber.BodyRig;
using Limber.Core;

namespace Limber.Gpu;

public static unsafe partial class LiveSoftBody
{
    /// <summary>One of the live rig's skin meshes, as the soft body needs it: its points at rest, what moves each
    /// (bone slots of the live rig's snapshot, with weights that add up to one), and how much of each is breast.</summary>
    public sealed class FleshMesh
    {
        public required Vector3[] Rest;
        public required Vector3[] Normal;
        public required int[] Start;      // point i's bones: Start[i] to Start[i + 1] in Slot / Weight
        public required int[] Slot;
        public required float[] Weight;
        public required float[] Mask;     // how much of it is breast (0: left alone)
        public required sbyte[] Side;     // 0 / 1 = left / right breast, -1 = neither
        public required int[] Triangles;  // in point numbers
    }

    /// <summary>The soft body's inner constants, changeable while the game runs (research console: "tune").</summary>
    public static class FleshTune
    {
        public static float BodyCarry = 1f;         // the share of the body's own movement the flesh goes with at once (1: all of it; less, and it lags behind fast movement by more than it can catch up)
        public static float MaxMove = 0.006f;       // m a 60 fps frame: the furthest a particle touching nothing moves
        public static float NoBounceSpeed = 0.2f;   // m/s: no bounce back off a collider below this
        public static float MaxSpeed = 2.5f;        // m/s
        public static float PressRate = 0.008f;     // m a frame: how fast the fine press-in deepens
        public static float PressEase = 0.1f;       // s: how fast it eases back out
        public static float SteadyRange = 0.002f;   // m: a change this big in a step is followed at once; smaller ones are eased
        public static float SteadyMin = 0.12f;      // the least of a (tiny) change followed in a step
        public static float BulkDrive = 900f;       // how hard the whole breast is driven toward where its flesh is held (per s²)
        public static float BulkReturn = 57f;       // its spring back to the body (per s²)
        public static float BulkDamp = 10f;         // and how fast its swing dies (per s)
        public static float BulkMax = 0.25f;        // m: the furthest the whole breast gives way
        public static float TipPart = 0f;           // how much skin ahead of a capsule's tip is parted to its own side (0: pushed straight ahead)
        public static float MaxPush = 0.012f;       // m a substep: the furthest a collider pushes a particle at once
        public static float CrossStep = 0.004f;     // m a substep: ...when it has to go back across the collider to its own side
        public static float PressSquare = 0.35f;    // the least a collider's way out counts as lining up with "into the body"
        public static float Dive = 4f;              // how much of a sideways way out of a collider is turned into the body (0: none)
        public static float CarryScale = 0.3f;      // the Carry slider's strength (skin carried along by a moving collider)
        public static float SkinRadius = 0.001f;    // m: how far a particle on the skin keeps off a collider (the flesh under it: half the particles' spacing)
        public static float Envelop = 1f;           // times the Squish slider: how much of the flesh pressed in comes out again elsewhere
        public static float EnvelopRange = 0.05f;   // m: how far round the contact it comes out (times the breast's heft)
        public static float SquishWide = 0.3f;      // how much of it comes out over the whole breast, however far from what presses (the rest: beside it)
        public static float EnvelopMax = 0.06f;     // m: the furthest the skin swells out at Squish 1 (times the heft)
        public static float HeftLitres = 0.5f;      // the volume of a breast of heft 1
        public static float HeftMin = 0.7f, HeftMax = 2f;
        public static bool HeftOn = true;
        public static bool OwnHands = true;         // the character's own forearms and hands press its skin
        public static bool OwnArms = false;         // ...and its upper arms (they rest against the sides of big breasts)
        public static float LimbSize = 1f;          // their thickness (times the built-in sizes)
        public static float Fall = 10f;             // m/s²: how fast a breast lifted above where it hangs falls back when let go
        public static float PaizuriPull = 1f;       // m/s²: at full Paizuri tightness, how hard each breast is drawn toward the other round what's between them
        public static float PaizuriWrap = 2f;       // ...and how much more the flesh closes over it (times the usual, added)
        public static float MassShare = 0.12f;      // how much of a breast's own weight what touches it has to match to move half of it whole (0: size doesn't matter)
        public static float BetweenReach = 0.06f;   // m: how near the middle between the breasts a collider touching both must pass to count as between them
        public static float ResetFar = 0.35f;       // m: flesh this far from where its bulk puts it is taken to have blown up, and everything starts over (at 15 cm, a breast lifted that far snapped back to rest: what lifted it went straight through)
        public static float BulkFollow = 400f;      // how fast the bulk goes to where the touched flesh is held (per s²)
        public static float BulkFollowDamp = 13f;  // ...and its damping (per s)
        public static float CarryPower = 2f;        // how sharply being carried whole falls off for things lighter than the breast
        public static float PaizuriIn = 0.03f;      // m: at full Paizuri tightness, how far each breast is drawn toward the other round what's between them
        public static float CarryRoot = 0.3f;       // flesh taking less part in the bulk than this (near the chest) has no say in where the breast goes
        public static float Sag = 0.08f;            // how much of being held up a breast of heft 1 gives back by settling onto what holds it (at Squish 0.7)
        public static float TowardMax = 0.012f;     // m: the furthest a breast held from outside goes whole toward the other one
        public static float CarryFew = 0.05f;       // a direction fewer than this share of the contacts push in does not move the whole breast
        public static float RootDepth = 0.35f;      // how far out from the chest (as a share of the way to the tip) a breast's flesh goes whole with its bulk (set when the soft body is built)
        public static float FadeFull = 0.5f;        // skin this much the breast's (by its bone weights) takes all of the soft body's move; less, less (set when the soft body is built)
        public static float RootShare = 0.2f;       // flesh taking less part in the bulk than this is the breast's root
        public static float MaxDent = 0.08f;        // m: the furthest a collider pushes the root's flesh from where the body has it (where the root ends)
        public static float RootDent = 0.25f;       // ...and how much of that right at the chest
        public static float PushSlant = 1.5f;       // a push out of a collider is at most this many times as long as the flesh is deep in it (0: no limit)
        public static float ThighHold = 0.5f;       // how firmly a thigh's skin is held to the leg (0: as loose as a breast's; 1: rigid) (set when the soft body is built)
        public static float OwnSideClear = 0.02f;   // m: how far past a collider's side a breast's middle must be to count as "its side"

        public static string Describe()
            => string.Join("\n", typeof(FleshTune).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .Select(f => $"  {f.Name} = {(f.FieldType == typeof(bool) ? f.GetValue(null) : Convert.ToSingle(f.GetValue(null)).ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture))}")) + "\n";

        public static string Set(string name, float value)
        {
            var field = typeof(FleshTune).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (field == null || !float.IsFinite(value))
                return $"  no such constant: {name}\n" + Describe();
            if (field.FieldType == typeof(bool))
            {
                field.SetValue(null, value != 0f);
                return $"  {field.Name}: {value != 0f}";
            }
            float before = Convert.ToSingle(field.GetValue(null));
            field.SetValue(null, value);
            return $"  {field.Name}: {before} -> {value}";
        }
    }

    /// <summary>One step of the soft body on the skin, measured on the skin itself (m; research console: "fleshlog").</summary>
    public readonly record struct FleshStat(long Ticks, float Inside, float MaxOffset, float JitterAvg, float JitterMax, float VolumeL, float VolumeR,
        float Gap, int Close, float Nipple, float Ms, int Moved, int Colliders, float Slide = 0f, float BulkUp = 0f, float BulkSpeed = 0f, float Touching = 0f, Vector3 BulkL = default, Vector3 BulkR = default, Vector3 ShownL = default, Vector3 ShownR = default);

    public static volatile bool FleshRecording;
    private static readonly List<FleshStat> FleshLog = new();
    private static readonly List<string> FleshJumps = new();   // (measuring) the biggest sudden moves, and what made them

    public static void FleshLogStart()
    {
        lock (FleshLog)
        {
            FleshLog.Clear();
            FleshJumps.Clear();
        }
        FleshRecording = true;
    }

    /// <summary>What was recorded, in a few slices of time: how the skin did against the colliders.</summary>
    public static string FleshLogReport(int slices)
    {
        FleshRecording = false;
        FleshStat[] all;
        lock (FleshLog)
            all = FleshLog.ToArray();
        if (all.Length == 0)
            return "  nothing recorded (the soft body on the skin never woke: no collider near the breasts?)\n";
        var sb = new StringBuilder();
        double t0 = all[0].Ticks, per = Stopwatch.Frequency;
        double length = (all[^1].Ticks - t0) / per;
        slices = Math.Clamp(slices, 1, 40);
        sb.Append($"  {all.Length} steps in {length:0.0} s; skin inside a collider up to {all.Max(a => a.Inside) * 1000f:0.0} mm, moved up to {all.Max(a => a.MaxOffset) * 1000f:0.0} mm, "
            + $"volume {all.Min(a => MathF.Min(a.VolumeL, a.VolumeR)) * 100f:0.0}..{all.Max(a => MathF.Max(a.VolumeL, a.VolumeR)) * 100f:0.0}%, "
            + $"breasts closest {all.Min(a => a.Gap) * 1000f:0.0} mm, step {all.Average(a => a.Ms):0.0} ms (max {all.Max(a => a.Ms):0.0})\n");
        sb.Append("  (mm) s | colliders | inside max | moved max | points moved | change a step avg, max | volume L R % | gap min | points under 1.5 mm apart | nipple max | along the skin max | bulk up, its speed cm/s, touching l\n");
        for (int k = 0; k < slices; k++)
        {
            double from = length * k / slices, to = length * (k + 1) / slices;
            var part = all.Where(a => (a.Ticks - t0) / per >= from && ((a.Ticks - t0) / per < to || k == slices - 1)).ToArray();
            if (part.Length == 0)
                continue;
            sb.Append($"   {from,4:0.0} | {part.Max(a => a.Colliders)} | {part.Max(a => a.Inside) * 1000f,5:0.0} | {part.Max(a => a.MaxOffset) * 1000f,5:0.0} | {part.Average(a => a.Moved),5:0} | "
                + $"{part.Average(a => a.JitterAvg) * 1000f,5:0.00} {part.Max(a => a.JitterMax) * 1000f,5:0.0} | {part.Average(a => a.VolumeL) * 100f,5:0.0} {part.Average(a => a.VolumeR) * 100f,5:0.0} | "
                + $"{part.Min(a => a.Gap) * 1000f,5:0.0} | {part.Max(a => a.Close),4} | {part.Max(a => a.Nipple) * 1000f,5:0.0} | {part.Max(a => a.Slide) * 1000f,5:0.0} | {part[^1].BulkUp * 1000f,5:0.0} {part[^1].BulkSpeed * 100f,6:0.0} {part[^1].Touching,5:0.0} | L {part[^1].BulkL.X * 1000f,4:0} {part[^1].BulkL.Y * 1000f,4:0} {part[^1].BulkL.Z * 1000f,4:0}  R {part[^1].BulkR.X * 1000f,4:0} {part[^1].BulkR.Y * 1000f,4:0} {part[^1].BulkR.Z * 1000f,4:0} | shown L {part[^1].ShownL.X * 1000f,4:0} {part[^1].ShownL.Y * 1000f,4:0} {part[^1].ShownL.Z * 1000f,4:0}  R {part[^1].ShownR.X * 1000f,4:0} {part[^1].ShownR.Y * 1000f,4:0} {part[^1].ShownR.Z * 1000f,4:0}\n");
        }
        lock (FleshLog)
            foreach (var jump in FleshJumps)
                sb.Append("  jump: ").Append(jump).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// The particle soft body (see Physics) on the live rig's own skin: the real skin of the breasts is what colliders
    /// touch (not the lattice's bones), the flesh under it gives way and bulges round them, and the two breasts push
    /// on each other. The live rig asks for a step each frame (worked out on a worker thread) and adds the latest
    /// offsets to the skin it writes. It only runs while a collider is near the breasts, and a little after (to spring
    /// back): otherwise the skin is exactly where the lattice puts it.
    /// </summary>
    public sealed class Flesh
    {
        private readonly Physics _physics;
        private readonly MeshState[] _meshes;
        private readonly int[][] _groupOf;      // per mesh, per point: its surface point (-1: none)
        private readonly float[][] _fade;       // per mesh, per point: how much of the offset it takes
        private volatile Vector3[]?[]? _offsets; // per mesh, per point (posed model space): the last step's
        private volatile Vector3[]?[]? _normals; // per mesh, per point: how its (unit) normal changed, posed model space
        private long _ticks;
        private Vector3[][]? _rawBefore;        // (measuring) last step's particle offsets, per mesh per surface point
        private Vector3[][]? _pressWay;         // per mesh, per surface point: the way its fine press-in last went
        private Vector3[][]? _previous;         // (measuring) last step's offsets, per mesh per surface point
        /// <summary>The breasts' middle and size where the body has them (model space), last step.</summary>
        public Vector3 Centre;
        public float Radius;
        /// <summary>The breasts' skin in the world, last step (every third surface point): where the body puts each
        /// point, and where it's drawn. For the collision tests, which measure the skin itself with it.</summary>
        public sealed class SkinShot
        {
            public required Vector3[] Rest, Now;
            /// <summary>Which part each point is on: 0 / 1 the breasts, 2 / 3 the butt.</summary>
            public required sbyte[] Side;

            /// <summary>The points of one part (its first side: 0 the breasts, 2 the butt).</summary>
            public (Vector3[] AtRest, Vector3[] Now) Of(int part)
            {
                var rest = new List<Vector3>();
                var now = new List<Vector3>();
                for (int i = 0; i < Side.Length; i++)
                    if ((Side[i] & ~1) == part)
                    {
                        rest.Add(Rest[i]);
                        now.Add(Now[i]);
                    }
                return (rest.ToArray(), now.ToArray());
            }
        }
        public volatile SkinShot? Skin;
        private const int SkinEvery = 3;

        private void PublishSkin(Vector3[][] posedAll, Vector3[][]? offsets, Matrix4x4 world)
        {
            if (!ResearchConsole.Enabled)
            {
                Skin = null;
                return;
            }
            int count = 0;
            foreach (var posed in posedAll)
                count += (posed.Length + SkinEvery - 1) / SkinEvery;
            var rest = new Vector3[count];
            var now = new Vector3[count];
            var sides = new sbyte[count];
            int at = 0;
            for (int mi = 0; mi < posedAll.Length; mi++)
                for (int g = 0; g < posedAll[mi].Length; g += SkinEvery)
                {
                    rest[at] = Vector3.Transform(posedAll[mi][g], world);
                    now[at] = offsets?[mi] is { } off && g < off.Length ? Vector3.Transform(posedAll[mi][g] + off[g], world) : rest[at];
                    sides[at] = (sbyte)_meshes[mi].Groups[g].Side;
                    at++;
                }
            Skin = new SkinShot { Rest = rest, Now = now, Side = sides };
        }
        private int _busy, _quiet = int.MaxValue / 2;
        private readonly int _slots;            // the highest bone slot used + 1

        public int Particles => _physics.Count;
        public string Weights => _physics.Weights;
        public string BulkNote => _physics.BulkNote;
        public (int Busy, int All) SidesBusy => _physics.SidesBusy;
        public string PartCounts => _physics.PartCounts;
        /// <summary>It has flesh on this side (0 / 1 the breasts, 2 / 3 the butt).</summary>
        public bool HasSide(int side) => _physics.HasSide(side) || _physics.HasSide(side ^ 1);
        public volatile int Touched;
        public volatile float Milliseconds;
        public volatile bool Active;
        public volatile string Error = "";

        // Its points by where they rest (for the clothing's skin surface, which follows the same skin).
        private readonly Dictionary<(int, int, int), List<(int Code, Vector3 At)>> _byRest = new();
        private const float FindCell = 0.006f;
        private static (int, int, int) FindKey(Vector3 p) => ((int)MathF.Floor(p.X / FindCell), (int)MathF.Floor(p.Y / FindCell), (int)MathF.Floor(p.Z / FindCell));

        /// <summary>The point of the soft body's skin resting nearest this spot (within 8 mm), as a number for
        /// <see cref="OffsetOf"/>; -1: none.</summary>
        public int Find(Vector3 rest)
        {
            var (cx, cy, cz) = FindKey(rest);
            int found = -1;
            float best = 0.008f * 0.008f;
            for (int x = -2; x <= 2; x++)
                for (int y = -2; y <= 2; y++)
                    for (int z = -2; z <= 2; z++)
                        if (_byRest.TryGetValue((cx + x, cy + y, cz + z), out var list))
                            foreach (var (code, at) in list)
                            {
                                float d = Vector3.DistanceSquared(at, rest);
                                if (d < best)
                                {
                                    best = d;
                                    found = code;
                                }
                            }
            return found;
        }

        /// <summary>How far the last step moved that point (posed model space).</summary>
        public Vector3 OffsetOf(int code)
        {
            var all = _offsets;
            if (all == null || code < 0)
                return Vector3.Zero;
            int mesh = code >> 20, point = code & 0xFFFFF;
            return mesh < all.Length && all[mesh] is { } offsets && point < offsets.Length ? offsets[point] : Vector3.Zero;
        }

        private Flesh(Physics physics, MeshState[] meshes, int[][] groupOf, float[][] fade, int slots)
        {
            for (int mi = 0; mi < meshes.Length && mi < 2048; mi++)
                foreach (var grp in meshes[mi].Groups)
                {
                    if (grp.Members.Length == 0 || grp.Members[0] > 0xFFFFF)
                        continue;
                    var key = FindKey(grp.Rest);
                    if (!_byRest.TryGetValue(key, out var list))
                        _byRest[key] = list = new List<(int, Vector3)>();
                    list.Add(((mi << 20) | grp.Members[0], grp.Rest));
                }
            _physics = physics;
            _meshes = meshes;
            _groupOf = groupOf;
            _fade = fade;
            _slots = slots;
        }

        /// <summary>Made once per plan (slow: off the frame). Null if there's too little breast skin.</summary>
        public static Flesh? Build(IReadOnlyList<FleshMesh> inputs)
        {
            var meshes = new MeshState[inputs.Count];
            var groupOf = new int[inputs.Count][];
            var fade = new float[inputs.Count][];
            int slots = 0;
            for (int mi = 0; mi < inputs.Count; mi++)
            {
                var input = inputs[mi];
                int n = input.Rest.Length;
                var of = new int[n];
                Array.Fill(of, -1);
                var byPosition = new Dictionary<(int, int, int), int>();
                var groups = new List<Group>();
                var members = new List<List<int>>();
                for (int v = 0; v < n; v++)
                {
                    if (input.Side[v] < 0 || input.Mask[v] <= 0.02f)
                        continue;
                    var p = input.Rest[v];
                    var key = ((int)MathF.Round(p.X * 20000f), (int)MathF.Round(p.Y * 20000f), (int)MathF.Round(p.Z * 20000f));
                    if (!byPosition.TryGetValue(key, out int g))
                    {
                        g = groups.Count;
                        byPosition[key] = g;
                        int a = input.Start[v], b = input.Start[v + 1];
                        var bones = new int[b - a];
                        var weights = new float[b - a];
                        for (int k = a; k < b; k++)
                        {
                            bones[k - a] = input.Slot[k];
                            weights[k - a] = input.Weight[k];
                            slots = Math.Max(slots, input.Slot[k] + 1);
                        }
                        groups.Add(new Group { Rest = p, Bone = bones, Weight = weights, Mask = Math.Min(input.Mask[v], 1f), Side = input.Side[v] });
                        members.Add(new List<int>());
                    }
                    of[v] = g;
                    members[g].Add(v);
                }
                var links = new HashSet<(int, int)>();
                var triangles = new List<int>();
                var normals = new Vector3[groups.Count];
                var t = input.Triangles;
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    int a = t[i] < n ? of[t[i]] : -1, b = t[i + 1] < n ? of[t[i + 1]] : -1, c = t[i + 2] < n ? of[t[i + 2]] : -1;
                    if (a >= 0 && b >= 0 && a != b)
                        links.Add(a < b ? (a, b) : (b, a));
                    if (b >= 0 && c >= 0 && b != c)
                        links.Add(b < c ? (b, c) : (c, b));
                    if (c >= 0 && a >= 0 && c != a)
                        links.Add(c < a ? (c, a) : (a, c));
                    if (a < 0 || b < 0 || c < 0 || a == b || b == c || a == c)
                        continue;
                    triangles.Add(a);
                    triangles.Add(b);
                    triangles.Add(c);
                    var face = Vector3.Cross(groups[b].Rest - groups[a].Rest, groups[c].Rest - groups[a].Rest);
                    normals[a] += face;
                    normals[b] += face;
                    normals[c] += face;
                }
                var neighbours = groups.Select(_ => new List<int>()).ToArray();
                foreach (var (x, y) in links)
                {
                    neighbours[x].Add(y);
                    neighbours[y].Add(x);
                }
                for (int g = 0; g < groups.Count; g++)
                {
                    var grp = groups[g];
                    grp.Members = members[g].ToArray();
                    grp.Neighbours = neighbours[g].ToArray();
                    grp.Lengths = neighbours[g].Select(o => Vector3.Distance(grp.Rest, groups[o].Rest)).ToArray();
                    if (normals[g].LengthSquared() > 1e-20f)
                        grp.RestNormal = Vector3.Normalize(normals[g]);
                    else
                    {
                        // (no whole triangle on the breast at this point: the model's own normal)
                        var own = input.Normal[grp.Members[0]];
                        grp.RestNormal = own.LengthSquared() > 1e-12f ? Vector3.Normalize(own) : Vector3.UnitZ;
                    }
                    float spacing = grp.Lengths.Length > 0 ? grp.Lengths.Average() : 0.003f;
                    grp.Area = spacing * spacing;
                }
                MarkNipples(groups, Array.Empty<string>());
                meshes[mi] = new MeshState { Layout = default!, Groups = groups.ToArray(), Triangles = triangles.ToArray() };
                groupOf[mi] = of;
                var f = new float[n];
                for (int v = 0; v < n; v++)
                    f[v] = of[v] >= 0 ? SmoothStep(groups[of[v]].Mask / MathF.Max(FleshTune.FadeFull, 0.02f)) : 0f;
                fade[mi] = f;
            }
            var physics = Physics.Build(meshes.ToList());
            return physics == null ? null : new Flesh(physics, meshes, groupOf, fade, slots);
        }

        /// <summary>The last step's offsets for one mesh's points (posed model space); null: nothing moved.</summary>
        public Vector3[]? Offsets(int mesh)
        {
            var all = _offsets;
            return all != null && mesh >= 0 && mesh < all.Length ? all[mesh] : null;
        }

        /// <summary>How the last step turned each point's normal (the change of the unit normal, posed model space), so
        /// dents and bulges are lit as dents and bulges; null: nothing moved.</summary>
        public Vector3[]? Normals(int mesh)
        {
            var all = _normals;
            return all != null && mesh >= 0 && mesh < all.Length ? all[mesh] : null;
        }

        /// <summary>This frame's bones and colliders: a step is worked out on a worker thread (if the last is done).</summary>
        public void Queue(Matrix4x4[] m, Shape[] colliders, Guid[] ids, float[] own, float[] cling, float[] share, Matrix4x4 world, int parts = -1)
        {
            if (m.Length < _slots || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return;
            // (each collider's own strength already has the overall sliders in it: see LiveRig)
            var tuning = Physics.Tuning.From(Settings()) with { Strength = 1f };
            tuning = tuning with { PartsOn = tuning.PartsOn & parts };
            float smoothing = Math.Clamp(Settings().Smoothing, 0f, 1f);
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                try
                {
                    Step(m, colliders, ids, own, cling, share, tuning, smoothing, world);
                }
                catch (Exception e)
                {
                    Error = $"{DateTime.Now:HH:mm:ss} {e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}";
                    _offsets = null;
                }
                finally
                {
                    Volatile.Write(ref _busy, 0);
                }
            }, null);
        }

        /// <summary>Back to where the body puts everything (the soft body switched off).</summary>
        public void Rest()
        {
            _offsets = null;
            _normals = null;
            _quiet = int.MaxValue / 2;
            Active = false;
        }

        private void Step(Matrix4x4[] m, Shape[] colliders, Guid[] ids, float[] own, float[] cling, float[] share, Physics.Tuning tuning, float smoothing, Matrix4x4 world)
        {
            // Where the body puts each surface point now, and which way it faces.
            var posedAll = new Vector3[_meshes.Length][];
            var facingAll = new Vector3[_meshes.Length][];
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            Vector3 breastLo = new(float.MaxValue), breastHi = new(float.MinValue); // (the breasts by themselves: what a camera is aimed at)
            for (int mi = 0; mi < _meshes.Length; mi++)
            {
                var groups = _meshes[mi].Groups;
                var posed = new Vector3[groups.Length];
                var facing = new Vector3[groups.Length];
                for (int g = 0; g < groups.Length; g++)
                {
                    var grp = groups[g];
                    var q = Vector3.Zero;
                    var nn = Vector3.Zero;
                    float total = 0f;
                    for (int b = 0; b < grp.Bone.Length; b++)
                    {
                        q += Vector3.Transform(grp.Rest, m[grp.Bone[b]]) * grp.Weight[b];
                        nn += Vector3.TransformNormal(grp.RestNormal, m[grp.Bone[b]]) * grp.Weight[b];
                        total += grp.Weight[b];
                    }
                    posed[g] = MathF.Abs(total) > 1e-4f ? q / total : grp.Rest;
                    facing[g] = nn.LengthSquared() > 1e-20f ? Vector3.Normalize(nn) : grp.RestNormal;
                    lo = Vector3.Min(lo, posed[g]);
                    hi = Vector3.Max(hi, posed[g]);
                    if (grp.Side < 2)
                    {
                        breastLo = Vector3.Min(breastLo, posed[g]);
                        breastHi = Vector3.Max(breastHi, posed[g]);
                    }
                }
                posedAll[mi] = posed;
                facingAll[mi] = facing;
            }

            // Anything near the breasts? (A box round them, grown by a hand's width.) If not, and not for a while:
            // nothing to do, the skin is where the lattice puts it.
            bool near = false;
            var centre = (lo + hi) * 0.5f;
            bool anyBreast = breastLo.X <= breastHi.X;
            Centre = anyBreast ? (breastLo + breastHi) * 0.5f : centre;
            Radius = (anyBreast ? breastHi - breastLo : hi - lo).Length() * 0.5f;
            var half = (hi - lo) * 0.5f + new Vector3(0.06f);
            for (int k = 0; k < colliders.Length && !near; k++)
            {
                var shape = colliders[k];
                float reach = shape.R + (shape.Box ? shape.Half.Length() : 0f);
                var c = ClosestOnLine(shape.A, shape.B, centre);
                var d = Vector3.Abs(c - centre) - half;
                near = d.X < reach && d.Y < reach && d.Z < reach;
            }
            if (near)
                _quiet = 0;
            else if (_quiet < int.MaxValue / 2)
                _quiet++;
            if (_quiet > 150)
            {
                if (Active)
                {
                    _physics.Reset();
                    _offsets = null;
                    _normals = null;
                    Active = false;
                    Touched = 0;
                }
                _ticks = 0;
                PublishSkin(posedAll, null, world);
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double since = _ticks == 0 ? 1.0 / 60.0 : (now - _ticks) / (double)Stopwatch.Frequency;
            if (_ticks == 0 || since > 0.25)
                _physics.Reset(); // just started, paused, or the game hitched: from where the body is
            _ticks = now;
            float dt = (float)Math.Clamp(since, 1.0 / 240.0, 1.0 / 20.0);
            _physics.Step(m, colliders, ids, own, cling, share, dt, tuning);

            var result = new Vector3[]?[_meshes.Length];
            var normalResult = new Vector3[]?[_meshes.Length];
            var shownAll = new Vector3[_meshes.Length][];
            int touched = 0;
            bool moving = false;
            bool measure = FleshRecording;
            float statInside = 0f, statOffset = 0f, statJitter = 0f, statJitterMax = 0f, statNipple = 0f, statGap = 0.05f;
            int statMoved = 0, statClose = 0;
            float statSlide = 0f;
            Vector3 shownL = Vector3.Zero, shownR = Vector3.Zero;
            int shownCountL = 0, shownCountR = 0;
            double volPosedL = 0, volPosedR = 0, volNowL = 0, volNowR = 0;
            if (measure && (_previous == null || _previous.Length != _meshes.Length))
                _previous = new Vector3[_meshes.Length][];
            for (int mi = 0; mi < _meshes.Length; mi++)
            {
                var groups = _meshes[mi].Groups;
                int n = groups.Length;
                var posed = posedAll[mi];
                var facing = facingAll[mi];
                var offsets = new Vector3[n];
                _pressWay ??= new Vector3[_meshes.Length][];
                var pressWay = _pressWay[mi] is { } ways && ways.Length == n ? ways : _pressWay[mi] = new Vector3[n];
                Vector3[]? rawOffsets = measure ? new Vector3[n] : null, smoothOffsets = null;
                float[]? needs = measure ? new float[n] : null, depths = measure ? new float[n] : null;
                for (int g = 0; g < n; g++)
                {
                    var raw = _physics.Offset(mi, g);
                    if (rawOffsets != null)
                        rawOffsets[g] = raw;
                    offsets[g] = _physics.Steady(mi, g, raw, tuning.Steadiness);
                }
                SmoothKeepingShape(groups, offsets, (int)MathF.Round(3f * smoothing), 0.3f);
                if (measure)
                    smoothOffsets = (Vector3[])offsets.Clone();
                for (int g = 0; g < n; g++)
                {
                    var off = offsets[g];
                    float need = 0f;
                    if (colliders.Length > 0 && tuning.Strength > 0f)
                    {
                    {
                        var way = PressNeed(posed[g] + off, facing[g], colliders, own, tuning.Strength);
                        need = way.Length();
                        if (need > 1e-6f)
                            pressWay[g] = way / need;
                    }
                    }
                    float depth = _physics.Press(mi, g, need, dt, tuning.ImprintDepth);
                    if (needs != null)
                    {
                        needs[g] = need;
                        depths![g] = depth;
                    }
                    if (depth > 0f)
                    {
                        off += (pressWay[g] == Vector3.Zero ? -facing[g] : pressWay[g]) * depth;
                        if (need > 0f)
                            touched++;
                    }
                    offsets[g] = MathUtil.IsFinite(off) && off.LengthSquared() < 0.16f ? off : Vector3.Zero;
                }
                SolidNipples(groups, offsets, facing);
                shownAll[mi] = offsets;
                if (measure)
                {
                    var previous = _previous![mi];
                    if (previous == null || previous.Length != n)
                        previous = _previous[mi] = (Vector3[])offsets.Clone();
                    var right = new Dictionary<(int, int, int), List<Vector3>>();
                    const float Cell = 0.006f;
                    (int, int, int) CellOf(Vector3 p) => ((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell), (int)MathF.Floor(p.Z / Cell));
                    for (int g = 0; g < n; g++)
                    {
                        var grp = groups[g];
                        var at = posed[g] + offsets[g];
                        float shownShare = SmoothStep(grp.Mask / MathF.Max(FleshTune.FadeFull, 0.02f));
                        float len = offsets[g].Length() * shownShare;
                        statOffset = MathF.Max(statOffset, len);
                        if (grp.Mask > 0.5f && grp.Nipple <= 0f)
                            statSlide = MathF.Max(statSlide, (offsets[g] - facing[g] * Vector3.Dot(offsets[g], facing[g])).Length());
                        float change = Vector3.Distance(offsets[g], previous[g]) * shownShare;
                        if (change > 0.008f)
                            lock (FleshLog)
                                if (FleshJumps.Count < 10 && FleshLog.Count > 40)
                                    FleshJumps.Add($"{change * 1000f:0.0} mm at step {FleshLog.Count}: side {grp.Side}, mask {grp.Mask:0.00}, nipple {grp.Nipple:0.00}, at ({posed[g].X * 100f:0.0} {posed[g].Y * 100f:0.0} {posed[g].Z * 100f:0.0}) cm, raw was {(_rawBefore != null && _rawBefore.Length > mi && _rawBefore[mi] != null && g < _rawBefore[mi].Length ? _rawBefore[mi][g].Length() * 1000f : -1f):0.0}; particles {rawOffsets![g].Length() * 1000f:0.0}, "
                                        + $"steadied+smoothed {smoothOffsets![g].Length() * 1000f:0.0}, press need {needs![g] * 1000f:0.0} depth {depths![g] * 1000f:0.0}, shown {len * 1000f:0.0} (was {previous[g].Length() * 1000f:0.0})");
                        if (len > 0.0005f || change > 0.0002f)
                        {
                            statMoved++;
                            statJitter += change;
                            statJitterMax = MathF.Max(statJitterMax, change);
                        }
                        // (where the skin that's drawn has gone, each side's own average: is what's shown what was worked out?)
                        if (grp.Mask > 0.5f && grp.Side == 0)
                        {
                            shownL += offsets[g];
                            shownCountL++;
                        }
                        else if (grp.Mask > 0.5f && grp.Side == 1)
                        {
                            shownR += offsets[g];
                            shownCountR++;
                        }
                        if (grp.Nipple >= 1f)
                            statNipple = MathF.Max(statNipple, len);
                        if (grp.Mask > 0.5f)
                            for (int k = 0; k < colliders.Length; k++)
                            {
                                var shape = colliders[k];
                                float s = tuning.Strength * (k < own.Length ? own[k] : 1f);
                                if (s > 0f)
                                    statInside = MathF.Max(statInside, (shape.Box ? shape.R : shape.R * s) - shape.Gap(at));
                            }
                        if (grp.Side == 1 && grp.Mask > 0.5f)
                        {
                            var key = CellOf(at);
                            if (!right.TryGetValue(key, out var list))
                                right[key] = list = new List<Vector3>();
                            list.Add(at);
                        }
                        previous[g] = offsets[g];
                    }
                    _rawBefore ??= new Vector3[_meshes.Length][];
                    _rawBefore[mi] = rawOffsets!;
                    for (int g = 0; g < n; g++)
                    {
                        if (groups[g].Side != 0 || groups[g].Mask <= 0.5f)
                            continue;
                        var at = posed[g] + offsets[g];
                        var (cx, cy, cz) = CellOf(at);
                        float best = float.MaxValue;
                        for (int x = -2; x <= 2; x++)
                            for (int y = -2; y <= 2; y++)
                                for (int z = -2; z <= 2; z++)
                                    if (right.TryGetValue((cx + x, cy + y, cz + z), out var list))
                                        foreach (var q in list)
                                            best = MathF.Min(best, Vector3.DistanceSquared(at, q));
                        if (best < float.MaxValue)
                        {
                            float d = MathF.Sqrt(best);
                            statGap = MathF.Min(statGap, d);
                            if (d < 0.0015f)
                                statClose++;
                        }
                    }
                    var t = _meshes[mi].Triangles;
                    for (int i = 0; i + 2 < t.Length; i += 3)
                    {
                        int a = t[i], b = t[i + 1], c = t[i + 2];
                        int side = groups[a].Side;
                        if (side > 1 || groups[b].Side != side || groups[c].Side != side)
                            continue;
                        double before = Vector3.Dot(posed[a] - centre, Vector3.Cross(posed[b] - centre, posed[c] - centre));
                        double after = Vector3.Dot(posed[a] + offsets[a] - centre, Vector3.Cross(posed[b] + offsets[b] - centre, posed[c] + offsets[c] - centre));
                        if (side == 0)
                        {
                            volPosedL += before;
                            volNowL += after;
                        }
                        else
                        {
                            volPosedR += before;
                            volNowR += after;
                        }
                    }
                }
                var of = _groupOf[mi];
                var fade = _fade[mi];
                var points = new Vector3[of.Length];
                for (int v = 0; v < of.Length; v++)
                    if (of[v] >= 0)
                    {
                        points[v] = offsets[of[v]] * fade[v];
                        moving |= points[v].LengthSquared() > 1e-10f;
                    }
                result[mi] = points;
                // The surface's own normals, where the body puts it and as it's drawn now (from the triangles): the change
                // goes onto each vertex's normal.
                {
                    var before = new Vector3[n];
                    var after = new Vector3[n];
                    var drawn = new Vector3[n];
                    for (int g = 0; g < n; g++)
                        drawn[g] = posed[g] + offsets[g] * SmoothStep(groups[g].Mask / MathF.Max(FleshTune.FadeFull, 0.02f));
                    var tris = _meshes[mi].Triangles;
                    for (int i = 0; i + 2 < tris.Length; i += 3)
                    {
                        int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                        var f0 = Vector3.Cross(posed[b] - posed[a], posed[c] - posed[a]);
                        var f1 = Vector3.Cross(drawn[b] - drawn[a], drawn[c] - drawn[a]);
                        before[a] += f0; before[b] += f0; before[c] += f0;
                        after[a] += f1; after[b] += f1; after[c] += f1;
                    }
                    var change = new Vector3[of.Length];
                    for (int v = 0; v < of.Length; v++)
                    {
                        int g = of[v];
                        if (g < 0 || before[g].LengthSquared() < 1e-20f || after[g].LengthSquared() < 1e-20f)
                            continue;
                        var d = Vector3.Normalize(after[g]) - Vector3.Normalize(before[g]);
                        if (MathUtil.IsFinite(d) && d.LengthSquared() > 1e-8f)
                            change[v] = d;
                    }
                    normalResult[mi] = change;
                }
            }
            if (measure)
                lock (FleshLog)
                    if (FleshLog.Count < 20000)
                        FleshLog.Add(new FleshStat(now, MathF.Max(statInside, 0f), statOffset, statMoved > 0 ? statJitter / statMoved : 0f, statJitterMax,
                            Math.Abs(volPosedL) > 1e-12 ? (float)(volNowL / volPosedL) : 1f, Math.Abs(volPosedR) > 1e-12 ? (float)(volNowR / volPosedR) : 1f,
                            statGap, statClose, statNipple, _physics.LastMilliseconds, statMoved, colliders.Length, statSlide, _physics.BulkUp, _physics.BulkSpeed, _physics.Touching, _physics.Bulk(0), _physics.Bulk(1), shownL / Math.Max(shownCountL, 1), shownR / Math.Max(shownCountR, 1)));
            PublishSkin(posedAll, shownAll, world);
            Touched = touched;
            Milliseconds = _physics.LastMilliseconds;
            Active = true;
            _normals = moving ? normalResult : null;
            _offsets = moving ? result : null;
        }

        /// <summary>
        /// Where a point of skin still inside a collider has to go to clear it (finer than the particles): out of the
        /// collider its own shortest way, less whatever of that would lift the skin off the body (so the walls of a dent
        /// move aside round what's pressed in, and its floor goes in); straight in if hardly anything is left of it.
        /// It starts from nothing at the collider's surface and grows smoothly. (Marching straight in along the
        /// skin's facing until clear jumped from nothing to a whole chord the moment a point came inside side on, the
        /// skin flickered by that much, and a dent's walls stayed inside what made it.)
        /// </summary>
        private static Vector3 PressNeed(Vector3 at, Vector3 facing, Shape[] colliders, float[] own, float strength)
        {
            float margin = LiveSoftBody.Skin * 0.25f, most = 0f;
            var need = Vector3.Zero;
            for (int k = 0; k < colliders.Length; k++)
            {
                var shape = colliders[k];
                float s = strength * (k < own.Length ? own[k] : 1f);
                if (s <= 0f)
                    continue;
                float inside = (shape.Box ? shape.R : shape.R * s) + margin - shape.Gap(at, out _, out var outward);
                if (inside <= most)
                    continue;
                var way = outward * inside;
                float off = Vector3.Dot(way, facing);
                if (off > 0f)
                    way -= facing * off;
                if (way.LengthSquared() < inside * inside * FleshTune.PressSquare * FleshTune.PressSquare)
                    way = -facing * inside;
                most = inside;
                need = way;
            }
            return need;
        }

        private static Vector3 ClosestOnLine(Vector3 a, Vector3 b, Vector3 p)
        {
            var ab = b - a;
            float len = ab.LengthSquared();
            if (len < 1e-12f)
                return a;
            return a + ab * Math.Clamp(Vector3.Dot(p - a, ab) / len, 0f, 1f);
        }
    }
}
