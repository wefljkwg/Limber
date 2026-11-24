using System;
using Limber.BodyRig;
using System.Collections.Generic;
using System.Numerics;
using Limber.Core;

namespace Limber.Gpu;

public static unsafe partial class LiveSoftBody
{
    /// <summary>
    /// The breasts as one real soft body each (position based, shape matching): particles on the skin and through
    /// the inside, held to their shape in overlapping clusters (firmness, and the volume stays), the rim and the chest
    /// wall held to the body, colliders as hard limits (each particle out on the side it was on, so nothing slips
    /// through a finger), and the two breasts pushing on each other. A hand dents the skin and moves the whole breast
    /// in the same step; the flesh bulges around it; it springs back and wobbles on its own.
    /// Every breast vertex follows the particles around it; a last pass presses in the exact shape of what touches.
    /// </summary>
    private sealed class Physics
    {
        // Model-space metres. Worked out offline on a real body (see the notes in the plugin's history).
        private const float ShellSpacing = 0.016f, InnerSpacing = 0.020f, Spacing = 0.018f, ClusterReach = 1.7f;
        private const int EmbedCount = 8;

        /// <summary>The settings one step uses (a copy, so the UI can change them while a step runs).</summary>
        public readonly record struct Tuning(float Strength, float Firm, float Home, float Damp, float ContactKeep, float BreastPush,
            int Iterations, float Steadiness, float ImprintDepth, float ClingRange, float SideFirm, float MaxBulge, float Carry,
            int Substeps = 4, float Friction = 0.5f, float Paizuri = 0f, float Squish = 0.7f, int PartsOn = -1, float ThighGive = 0.015f)
        {
            public static Tuning From(LiveMeshSettings s) => new(
                Math.Clamp(s.Strength, 0f, 1f),
                Lerp(0.25f, 0.85f, Math.Clamp(s.Firmness, 0f, 1f)),
                Lerp(0.002f, 0.1f, Math.Clamp(s.PullBack, 0f, 1f)),
                Lerp(0.95f, 0.995f, Math.Clamp(s.Bounce, 0f, 1f)),
                1f - Math.Clamp(s.Friction, 0f, 1f),
                Math.Clamp(s.BreastPush, 0f, 1f),
                Math.Clamp(s.Accuracy, 2, 16),
                Math.Clamp(s.Steadiness, 0f, 0.9f),
                Math.Clamp(s.ImprintDepth, 0f, 10f) * 0.01f,
                Math.Clamp(s.ClingRange, 0.2f, 15f) * 0.01f,
                Math.Clamp(s.SideFirmness, 0f, 1f),
                Math.Clamp(s.MaxBulge, 0.2f, 10f) * 0.01f,
                Math.Clamp(s.Carry, 0f, 1f) * Math.Clamp(s.Friction, 0.2f, 1f) * FleshTune.CarryScale,
                Math.Clamp(s.Substeps, 1, 8),
                Math.Clamp(s.Friction, 0f, 1f),
                Math.Clamp(s.Paizuri, 0f, 1f),
                Math.Clamp(s.Squish, 0f, 1.5f),
                s.PartsOn(),
                Math.Clamp(s.ThighGive, 0f, 6f) * 0.01f);
        }
        // A particle touching nothing moves at most this far a 60 fps frame (one coming free of a finger eases back);
        // per substep it's the same per second.
        private static float MaxMove => FleshTune.MaxMove;
        // Contacts: no bounce back off a collider below this speed (m/s); nothing faster than MaxSpeed (m/s).
        private static float NoBounceSpeed => FleshTune.NoBounceSpeed;
        private static float MaxSpeed => FleshTune.MaxSpeed;
        // The fine press-in on top of the particles (the exact shape of what touches): at most this deep, deeper by
        // at most PressRate a frame, easing back out over PressEase seconds.
        private static float PressRate => FleshTune.PressRate;
        private static float PressEase => FleshTune.PressEase;

        private readonly int _n;
        private readonly Vector3[] _rest;
        private readonly int[][] _bone;
        private readonly float[][] _weight;
        private readonly float[] _pin;
        private readonly byte[] _side;
        private readonly float[] _radius;
        private readonly bool[] _onSkin;
        private readonly Vector3[] _restNormal, _facing; // each particle's outward direction (rest / this frame)
        private readonly Dictionary<Guid, Shape> _lastShape = new(); // each collider as it was last step
        private readonly int[] _clusterStart, _cluster;
        private readonly Quaternion[] _clusterTurn;
        private readonly Vector3[] _x, _v, _target, _before, _acc;
        // The body's place for each particle at the start and end of this frame (the substeps go between them), and
        // each touching particle's contact this substep (the way out and how deep it was).
        private readonly Vector3[] _targetStart, _targetEnd, _hitNormal;
        private readonly float[] _hitDepth;
        private readonly int[] _count;
        private readonly bool[] _touch;
        // Per mesh, per surface point: how far the fine press-in has it pushed in (eased).
        public readonly float[][] Depth;
        private readonly Vector3[][] _shown; // per mesh, per surface point: the steadied offset
        // Each side this step: its skin physics on (the part's own switch), and the box round where the body puts it.
        private readonly bool[] _sideOn = new bool[Sides];
        // ...and whether it has anything to do: a collider near it, or it hasn't settled since one was (else it's left
        // where the body has it and none of the work is done for it).
        private readonly bool[] _sideBusy = new bool[Sides];
        private readonly int[] _sideQuiet = new int[Sides];
        /// <summary>How many of the parts' sides were worked on last step, of how many there are.</summary>
        public (int Busy, int All) SidesBusy { get; private set; }
        private readonly Vector3[] _sideLo = new Vector3[Sides], _sideHi = new Vector3[Sides];
        private float _thighGive = 0.015f;
        /// <summary>Which sides are which part: 0 / 1 breasts, 2 / 3 butt, 4 / 5 testicles, 6 belly, 8 / 9 thighs.</summary>
        public const int BellySide = 6, ThighSide = 8;
        private readonly Dictionary<Guid, Vector3[]> _side0 = new(); // per collider: the side each particle was on
        private readonly List<(int A, int B)> _pairs = new();
        // Each side's middle (where the body puts it, this frame): a collider never pushes skin out away from it.
        // The whole breast giving way (its "bulk"): what pushes on a lot of it (a board under it, the other breast, a hand
        // cupping it) moves all of it, most at the tip and not at all at the chest, instead of only squashing the flesh
        // where it touches. Each side's bulk follows the average of how far its flesh is held off its place, as a
        // spring with weight of its own: it gives way gradually, and swings back (and a little past) when let go.
        private readonly Vector3[] _bulk = new Vector3[Sides], _bulkVelocity = new Vector3[Sides], _bulkApplied = new Vector3[Sides];
        // How heavy each side is: its volume (from how many particles fill it) against a middling breast's, as a
        // length (the cube root). A heavier breast swings back slower, gives way further, and its flesh closes
        // further round what's pressed into it.
        private readonly float[] _heft = new float[Sides];
        private readonly float[] _litres = new float[Sides];
        private readonly bool[] _wasTouch;  // touching a collider at the end of the last substep
        // How big what touches each side is this step (litres, all of it together): something small and light dents a
        // heavy breast without moving it; something as big as the breast lifts or shoves it whole.
        private readonly float[] _objectLitres = new float[Sides];
        private readonly bool[] _loose = new bool[Sides];
        private bool _between, _betweenNow; // a collider is touching both breasts at once (last step / this one)
        private float _squish = 0.7f;       // (this step's Squish: how much of what's pressed in comes out elsewhere, and how much the breast settles)
        private float _paizuri;             // (this step's Paizuri tightness)
        /// <summary>(for the tests) How far up the breasts' bulk is (m, the higher side), how fast it's going up, and how big
        /// what's touching them is (litres).</summary>
        public float BulkUp => MathF.Max(_bulk[0].Y, _bulk[1].Y);
        public bool HasSide(int side) => side >= 0 && side < Sides && _litres[side] > 0f;
        public Vector3 Bulk(int side) => side >= 0 && side < Sides ? _bulk[side] : Vector3.Zero;
        public float BulkSpeed => MathF.Abs(_bulkVelocity[0].Y) > MathF.Abs(_bulkVelocity[1].Y) ? _bulkVelocity[0].Y : _bulkVelocity[1].Y;
        public float Touching => MathF.Max(_objectLitres[0], _objectLitres[1]);
        /// <summary>(measuring) What decided each side's bulk last step.</summary>
        public string BulkNote = "";
        /// <summary>How many particles each part has.</summary>
        public string PartCounts
        {
            get
            {
                var n = new int[Sides];
                for (int i = 0; i < _n; i++)
                    if (_side[i] < Sides)
                        n[_side[i]]++;
                return $"breasts {n[0] + n[1]}, butt {n[2] + n[3]}, testicles {n[4] + n[5]}, belly {n[6] + n[7]}, thighs {n[8] + n[9]}; busy: {string.Join(" ", System.Linq.Enumerable.Where(System.Linq.Enumerable.Range(0, Sides), k => _sideBusy[k]))}";
            }
        }
        public string Weights => $"left {_litres[0]:0.00} l (heft {_heft[0]:0.00}), right {_litres[1]:0.00} l (heft {_heft[1]:0.00})";
        private readonly Vector3[] _body;   // where the body itself puts each particle (before the bulk moves it)
        private readonly float[] _lift;     // how much of its side's bulk each particle takes (0 at the chest, 1 furthest from it)
        private readonly Vector3[] _sideCentre = new Vector3[Sides];
        private readonly int[] _sideCount = new int[Sides];
        private bool _started;

        // Per mesh, per surface point: the particles it follows and how much.
        public readonly (int[] P, float[] W)[][] Embed;
        public int Count => _n;
        public float LastMilliseconds;

        private Physics(List<Particle> particles, List<int[]> clusters, (int[] P, float[] W)[][] embed)
        {
            _n = particles.Count;
            _rest = new Vector3[_n];
            _bone = new int[_n][];
            _weight = new float[_n][];
            _pin = new float[_n];
            _side = new byte[_n];
            _radius = new float[_n];
            _onSkin = new bool[_n];
            _restNormal = new Vector3[_n];
            _facing = new Vector3[_n];
            for (int i = 0; i < _n; i++)
            {
                var p = particles[i];
                _rest[i] = p.Rest;
                _bone[i] = p.Bone;
                _weight[i] = p.Weight;
                _pin[i] = p.Pin;
                _side[i] = (byte)p.Side;
                _radius[i] = Spacing * 0.5f;
                _onSkin[i] = p.OnSkin;
                _restNormal[i] = p.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(p.Normal) : Vector3.UnitZ;
            }
            _clusterStart = new int[_n + 1];
            var flat = new List<int>();
            for (int i = 0; i < _n; i++)
            {
                _clusterStart[i] = flat.Count;
                flat.AddRange(clusters[i]);
            }
            _clusterStart[_n] = flat.Count;
            _cluster = flat.ToArray();
            _clusterTurn = new Quaternion[_n];
            Array.Fill(_clusterTurn, Quaternion.Identity);
            _x = new Vector3[_n];
            _v = new Vector3[_n];
            _body = new Vector3[_n];
            _lift = new float[_n];
            _wasTouch = new bool[_n];
            for (int i = 0; i < _n; i++)
                if (_side[i] < Sides)
                    _litres[_side[i]] += (_onSkin[i] ? ShellSpacing * ShellSpacing * ShellSpacing * 0.5f : InnerSpacing * InnerSpacing * InnerSpacing) * 1000f;
            for (int k = 0; k < Sides; k++)
                _heft[k] = Math.Clamp(MathF.Cbrt(MathF.Max(_litres[k], 0.01f) / MathF.Max(FleshTune.HeftLitres, 0.01f)), FleshTune.HeftMin, FleshTune.HeftMax);
            {
                // (how far each particle is from the nearest one held to the body, as a share of the furthest on its side)
                var far = new float[Sides];
                for (int i = 0; i < _n; i++)
                {
                    float best = float.MaxValue;
                    for (int j = 0; j < _n; j++)
                        if (_pin[j] >= 0.99f && _side[j] == _side[i])
                            best = MathF.Min(best, Vector3.DistanceSquared(_rest[i], _rest[j]));
                    _lift[i] = best == float.MaxValue ? -1f : MathF.Sqrt(best);
                    if (_side[i] < Sides)
                        far[_side[i]] = MathF.Max(far[_side[i]], _lift[i]);
                }
                for (int i = 0; i < _n; i++)
                {
                    float most = _side[i] < Sides ? far[_side[i]] : 0f;
                    // (all of it by a third of the way out from the chest: only the root shears. Rising evenly all the way
                    // to the tip, a breast lifted on a hand was stretched instead: its tip went up with the hand, its
                    // middle half as far, and its lower half hung where it was, twice as tall as before.)
                    float t = _lift[i] < 0f || most <= 1e-5f ? 0f : Math.Clamp(_lift[i] / (most * Math.Clamp(FleshTune.RootDepth, 0.05f, 1f)), 0f, 1f);
                    _lift[i] = t * t * (3f - 2f * t) * (1f - _pin[i]);
                }
            }
            _target = new Vector3[_n];
            _before = new Vector3[_n];
            _targetStart = new Vector3[_n];
            _targetEnd = new Vector3[_n];
            _hitNormal = new Vector3[_n];
            _hitDepth = new float[_n];
            _acc = new Vector3[_n];
            _count = new int[_n];
            _touch = new bool[_n];
            Embed = embed;
            Depth = new float[embed.Length][];
            _shown = new Vector3[embed.Length][];
            for (int m = 0; m < embed.Length; m++)
            {
                Depth[m] = new float[embed[m].Length];
                _shown[m] = new Vector3[embed[m].Length];
            }
        }

        private sealed class Particle
        {
            public Vector3 Rest;
            public int[] Bone = [];
            public float[] Weight = [];
            public float Pin;
            public int Side;
            public Vector3 Normal; // outward (skin: the surface's own; inside: out along the breast)
            public bool OnSkin;    // one of the skin's own particles (not the flesh under it)
        }

        // ---- Building (once, when the live mesh starts)

        public static Physics? Build(List<MeshState> meshes) => Factory(meshes)();

        /// <summary>
        /// Does the slow part (particles, clusters, what each point follows) once, off the frame; what it returns makes
        /// a fresh soft body from that at once (each start, each redraw of the same model).
        /// </summary>
        public static Func<Physics?> Factory(List<MeshState> meshes)
        {
            var parts = Parts(meshes);
            if (parts == null)
                return () => null;
            var (particles, clusters, embed) = parts.Value;
            return () => new Physics(particles, clusters, embed);
        }

        private static (List<Particle>, List<int[]>, (int[] P, float[] W)[][])? Parts(List<MeshState> meshes)
        {
            var particles = new List<Particle>();
            for (int side = 0; side < Sides; side++)
                BuildSide(meshes, side, particles);
            if (particles.Count < 40)
                return null;

            // A grid over the particles (each cell the clusters' reach): neighbours are only looked for in the cells
            // round a point, not among every particle (that was most of the wait when the soft body started).
            float cell = Spacing * ClusterReach;
            var grid = new Dictionary<(int, int, int), List<int>>();
            (int, int, int) Cell(Vector3 v) => ((int)MathF.Floor(v.X / cell), (int)MathF.Floor(v.Y / cell), (int)MathF.Floor(v.Z / cell));
            for (int i = 0; i < particles.Count; i++)
            {
                var c = Cell(particles[i].Rest);
                if (!grid.TryGetValue(c, out var list))
                    grid[c] = list = new List<int>();
                list.Add(i);
            }
            IEnumerable<int> Near(Vector3 v, int rings)
            {
                var (cx, cy, cz) = Cell(v);
                for (int x = -rings; x <= rings; x++)
                    for (int y = -rings; y <= rings; y++)
                        for (int z = -rings; z <= rings; z++)
                            if (grid.TryGetValue((cx + x, cy + y, cz + z), out var list))
                                foreach (var i in list)
                                    yield return i;
            }

            // Clusters: each particle and its neighbours on the same breast (at rest).
            var clusters = new List<int[]>(particles.Count);
            float reach2 = Spacing * ClusterReach * Spacing * ClusterReach;
            for (int i = 0; i < particles.Count; i++)
            {
                var list = new List<int>();
                foreach (int j in Near(particles[i].Rest, 1))
                    if (particles[j].Side == particles[i].Side && Vector3.DistanceSquared(particles[i].Rest, particles[j].Rest) <= reach2)
                        list.Add(j);
                list.Sort();
                clusters.Add(list.ToArray());
            }

            // Every surface point follows the particles nearest it (same breast).
            var embed = new (int[] P, float[] W)[meshes.Count][];
            for (int m = 0; m < meshes.Count; m++)
            {
                var groups = meshes[m].Groups;
                embed[m] = new (int[], float[])[groups.Length];
                var best = new (float D, int P)[EmbedCount];
                for (int g = 0; g < groups.Length; g++)
                {
                    int found = 0;
                    void Consider(int p)
                    {
                        if (particles[p].Side != groups[g].Side)
                            return;
                        float d = Vector3.DistanceSquared(groups[g].Rest, particles[p].Rest);
                        if (found < EmbedCount)
                        {
                            best[found++] = (d, p);
                            return;
                        }
                        int worst = 0;
                        for (int k = 1; k < EmbedCount; k++)
                            if (best[k].D > best[worst].D)
                                worst = k;
                        if (d < best[worst].D)
                            best[worst] = (d, p);
                    }
                    // the cells round it first (wider if too few there), every particle only as a last resort
                    for (int rings = 1; rings <= 3 && found < EmbedCount; rings++)
                    {
                        found = 0;
                        foreach (int p in Near(groups[g].Rest, rings))
                            Consider(p);
                    }
                    if (found < EmbedCount)
                    {
                        found = 0;
                        for (int p = 0; p < particles.Count; p++)
                            Consider(p);
                    }
                    var ids = new int[found];
                    var ws = new float[found];
                    float total = 0f;
                    for (int k = 0; k < found; k++)
                    {
                        ids[k] = best[k].P;
                        float d = MathF.Sqrt(best[k].D) / Spacing;
                        ws[k] = MathF.Exp(-d * d);
                        total += ws[k];
                    }
                    if (total <= 1e-12f)
                    {
                        ids = [];
                        ws = [];
                    }
                    else
                        for (int k = 0; k < found; k++)
                            ws[k] /= total;
                    embed[m][g] = (ids, ws);
                }
            }
            return (particles, clusters, embed);
        }

        private static void BuildSide(List<MeshState> meshes, int side, List<Particle> particles)
        {
            // The breast's skin points (most of their weight on the breast).
            var skin = new List<Group>();
            foreach (var mesh in meshes)
                foreach (var g in mesh.Groups)
                    if (g.Side == side && g.Mask > 0.15f)
                        skin.Add(g);
            if (skin.Count < 20)
                return;

            // The skin: one particle per ShellSpacing box. Held to the body at the rim, free over the breast.
            var taken = new HashSet<(int, int, int)>();
            foreach (var g in skin)
            {
                // (a thigh's skin is firm and all much the same: coarser than a breast's)
                float box = side >= ThighSide ? ShellSpacing * 1.6f : ShellSpacing;
                var key = ((int)MathF.Floor(g.Rest.X / box), (int)MathF.Floor(g.Rest.Y / box), (int)MathF.Floor(g.Rest.Z / box));
                if (!taken.Add(key))
                    continue;
                particles.Add(new Particle { Rest = g.Rest, Bone = g.Bone, Weight = g.Weight, Pin = MathF.Max(Math.Clamp(1f - (g.Mask - 0.15f) / 0.45f, 0f, 1f), side >= ThighSide ? FleshTune.ThighHold : 0f), Side = side, Normal = g.RestNormal, OnSkin = true });
            }

            // (A thigh is its skin only, held firmly to the leg: no loose flesh under it to fill.)
            if (side >= ThighSide)
                return;

            // The base (where the breast meets the chest): a plane through the rim, facing out along the breast.
            var rim = skin.FindAll(g => g.Mask < 0.35f);
            if (rim.Count < 3)
                return;
            var centre = Vector3.Zero;
            foreach (var g in rim)
                centre += g.Rest;
            centre /= rim.Count;
            var normal = SmallestAxis(rim, centre);
            var middle = Vector3.Zero;
            foreach (var g in skin)
                middle += g.Rest;
            middle /= skin.Count;
            if (Vector3.Dot(middle - centre, normal) < 0f)
                normal = -normal;
            var u = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX));
            var v = Vector3.Cross(normal, u);
            float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue, maxH = 0f;
            foreach (var g in skin)
            {
                var rel = g.Rest - centre;
                float a = Vector3.Dot(rel, u), b = Vector3.Dot(rel, v), h = Vector3.Dot(rel, normal);
                minU = MathF.Min(minU, a); maxU = MathF.Max(maxU, a);
                minV = MathF.Min(minV, b); maxV = MathF.Max(maxV, b);
                maxH = MathF.Max(maxH, h);
            }

            // The breast's own surface, for the inside test.
            var triangles = new List<(Vector3, Vector3, Vector3)>();
            foreach (var mesh in meshes)
            {
                var t = mesh.Triangles;
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    var ga = mesh.Groups[t[i]];
                    var gb = mesh.Groups[t[i + 1]];
                    var gc = mesh.Groups[t[i + 2]];
                    if (ga.Side == side && gb.Side == side && gc.Side == side)
                        triangles.Add((ga.Rest, gb.Rest, gc.Rest));
                }
            }

            // The inside: a grid on the base, kept where a ray out along the breast crosses its skin an odd number of
            // times; the layer on the chest wall is held to the body. (Each column of the grid is one line out along the
            // breast: its crossings with the skin are found once, among only the triangles over that column, and each
            // point on it counts the ones in front of it; the nearest skin point comes from a grid. Both used to go
            // through everything for every point: most of the wait when the soft body started.)
            float cell2 = InnerSpacing;
            var columns = new Dictionary<(int, int), List<int>>();
            for (int k = 0; k < triangles.Count; k++)
            {
                var (ta, tb, tc) = triangles[k];
                float a0 = Vector3.Dot(ta - centre, u), a1 = Vector3.Dot(tb - centre, u), a2 = Vector3.Dot(tc - centre, u);
                float b0 = Vector3.Dot(ta - centre, v), b1 = Vector3.Dot(tb - centre, v), b2 = Vector3.Dot(tc - centre, v);
                int i0 = (int)MathF.Floor(MathF.Min(a0, MathF.Min(a1, a2)) / cell2), i1 = (int)MathF.Floor(MathF.Max(a0, MathF.Max(a1, a2)) / cell2);
                int j0 = (int)MathF.Floor(MathF.Min(b0, MathF.Min(b1, b2)) / cell2), j1 = (int)MathF.Floor(MathF.Max(b0, MathF.Max(b1, b2)) / cell2);
                if (i1 - i0 > 64 || j1 - j0 > 64)
                    continue; // (a degenerate sliver along the line: never crossed)
                for (int i = i0; i <= i1; i++)
                    for (int j = j0; j <= j1; j++)
                    {
                        if (!columns.TryGetValue((i, j), out var list))
                            columns[(i, j)] = list = new List<int>();
                        list.Add(k);
                    }
            }
            float skinCell = ShellSpacing * 2f;
            var skinGrid = new Dictionary<(int, int, int), List<Group>>();
            (int, int, int) SkinCell(Vector3 q) => ((int)MathF.Floor(q.X / skinCell), (int)MathF.Floor(q.Y / skinCell), (int)MathF.Floor(q.Z / skinCell));
            foreach (var g in skin)
            {
                var c = SkinCell(g.Rest);
                if (!skinGrid.TryGetValue(c, out var list))
                    skinGrid[c] = list = new List<Group>();
                list.Add(g);
            }
            Group? Nearest(Vector3 q, out float best)
            {
                best = float.MaxValue;
                Group? found = null;
                var (cx, cy, cz) = SkinCell(q);
                for (int ring = 1; ring <= 8; ring++)
                {
                    for (int x = -ring; x <= ring; x++)
                        for (int y = -ring; y <= ring; y++)
                            for (int z = -ring; z <= ring; z++)
                            {
                                if (Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z))) != ring && ring > 1)
                                    continue; // (only the new shell of cells)
                                if (!skinGrid.TryGetValue((cx + x, cy + y, cz + z), out var list))
                                    continue;
                                foreach (var g in list)
                                {
                                    float d = Vector3.DistanceSquared(q, g.Rest);
                                    if (d < best)
                                    {
                                        best = d;
                                        found = g;
                                    }
                                }
                            }
                    // anything further out is at least (ring) cells away
                    if (found != null && MathF.Sqrt(best) <= ring * skinCell)
                        break;
                }
                return found;
            }
            var hitsAt = new List<float>();
            for (float a = minU + InnerSpacing * 0.5f; a < maxU; a += InnerSpacing)
            {
                for (float b = minV + InnerSpacing * 0.5f; b < maxV; b += InnerSpacing)
                {
                    // where this column's line crosses the skin (distance out from the base)
                    var o = centre + u * a + v * b;
                    hitsAt.Clear();
                    if (columns.TryGetValue(((int)MathF.Floor(a / cell2), (int)MathF.Floor(b / cell2)), out var near))
                        foreach (int k in near)
                            if (Cross(o, normal, triangles[k], out float t))
                                hitsAt.Add(t);
                    if (hitsAt.Count == 0)
                        continue;
                    for (float h = InnerSpacing * 0.5f; h < maxH; h += InnerSpacing)
                    {
                        int ahead = 0;
                        foreach (float t in hitsAt)
                            if (t - h > 1e-6f)
                                ahead++;
                        if ((ahead & 1) == 0)
                            continue;
                        var p = o + normal * h;
                        var nearest = Nearest(p, out float best);
                        if (nearest == null || MathF.Sqrt(best) < ShellSpacing * 0.6f || nearest.Mask < 0.3f)
                            continue;
                        particles.Add(new Particle { Rest = p, Bone = nearest.Bone, Weight = nearest.Weight, Pin = h < InnerSpacing * 1.2f ? 1f : 0f, Side = side,
                            // (which way is "out" for flesh under the skin: as for the skin nearest it)
                            Normal = nearest.RestNormal.LengthSquared() > 1e-12f ? nearest.RestNormal : normal });
                    }
                }
            }
        }

        // Where a line (origin, direction) crosses one triangle: its distance along the line (either way).
        private static bool Cross(Vector3 origin, Vector3 dir, (Vector3 A, Vector3 B, Vector3 C) tri, out float t)
        {
            t = 0f;
            var (a, b, c) = tri;
            var e1 = b - a;
            var e2 = c - a;
            var p = Vector3.Cross(dir, e2);
            float det = Vector3.Dot(e1, p);
            if (MathF.Abs(det) < 1e-12f)
                return false;
            float inv = 1f / det;
            var s = origin - a;
            float uu = Vector3.Dot(s, p) * inv;
            if (uu < 0f || uu > 1f)
                return false;
            var q = Vector3.Cross(s, e1);
            float vv = Vector3.Dot(dir, q) * inv;
            if (vv < 0f || uu + vv > 1f)
                return false;
            t = Vector3.Dot(e2, q) * inv;
            return true;
        }

        private static int Crossings(Vector3 origin, Vector3 dir, List<(Vector3 A, Vector3 B, Vector3 C)> triangles)
        {
            int hits = 0;
            foreach (var (a, b, c) in triangles)
            {
                var e1 = b - a;
                var e2 = c - a;
                var p = Vector3.Cross(dir, e2);
                float det = Vector3.Dot(e1, p);
                if (MathF.Abs(det) < 1e-12f)
                    continue;
                float inv = 1f / det;
                var s = origin - a;
                float uu = Vector3.Dot(s, p) * inv;
                if (uu < 0f || uu > 1f)
                    continue;
                var q = Vector3.Cross(s, e1);
                float vv = Vector3.Dot(dir, q) * inv;
                if (vv < 0f || uu + vv > 1f)
                    continue;
                if (Vector3.Dot(e2, q) * inv > 1e-6f)
                    hits++;
            }
            return hits;
        }

        // The direction the points spread least along (the normal of the plane through them).
        private static Vector3 SmallestAxis(List<Group> points, Vector3 centre)
        {
            float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            foreach (var g in points)
            {
                var d = g.Rest - centre;
                xx += d.X * d.X; xy += d.X * d.Y; xz += d.X * d.Z;
                yy += d.Y * d.Y; yz += d.Y * d.Z; zz += d.Z * d.Z;
            }
            // Inverse iteration on (C + small) finds the smallest axis: solve C x = previous, a few times.
            var c = new Matrix4x4(xx, xy, xz, 0, xy, yy, yz, 0, xz, yz, zz, 0, 0, 0, 0, 1);
            float trace = xx + yy + zz;
            c.M11 += trace * 1e-4f; c.M22 += trace * 1e-4f; c.M33 += trace * 1e-4f;
            if (!Matrix4x4.Invert(c, out var inv))
                return Vector3.UnitZ;
            var x = Vector3.Normalize(new Vector3(0.3f, 0.2f, 0.9f));
            for (int i = 0; i < 30; i++)
            {
                var y = Vector3.TransformNormal(x, inv);
                if (y.LengthSquared() < 1e-30f)
                    break;
                x = Vector3.Normalize(y);
            }
            return x;
        }

        // ---- Every frame (worker thread)

        public void Reset()
        {
            _started = false;
            Array.Clear(_bulk);
            Array.Clear(_bulkVelocity);
            foreach (var d in Depth)
                Array.Clear(d);
            foreach (var d in _shown)
                Array.Clear(d);
        }

        /// <summary>Frame-to-frame jitter smoothed out of a surface point's offset (0 = none).</summary>
        public Vector3 Steady(int mesh, int group, Vector3 offset, float steadiness)
        {
            ref var shown = ref _shown[mesh][group];
            // Small changes are eased a lot, big ones hardly at all: skin held still against a still collider settles
            // (it used to shiver a few tenths of a millimetre), and skin really moving isn't left behind.
            float change = Vector3.Distance(offset, shown);
            float follow = Math.Clamp(change / MathF.Max(FleshTune.SteadyRange, 1e-5f), FleshTune.SteadyMin, 1f) * (1f - steadiness);
            shown = Vector3.Lerp(shown, offset, Math.Clamp(follow, 0.02f, 1f));
            if (!MathUtil.IsFinite(shown))
                shown = offset;
            return shown;
        }

        /// <summary>The fine press-in at one surface point: <paramref name="need"/> is how far in (along the skin's
        /// facing) it would take to clear what touches it; the result is how far in it's shown.</summary>
        public float Press(int mesh, int group, float need, float dt, float max)
        {
            ref float depth = ref Depth[mesh][group];
            need = Math.Clamp(need, 0f, max);
            float grow = MathF.Min(need, depth + PressRate);
            depth = MathF.Max(grow, depth * MathF.Exp(-dt / PressEase));
            if (!float.IsFinite(depth))
                depth = 0f;
            return depth;
        }

        /// <summary>One step: from the skinning matrices (rest model space to posed) and the colliders (model space).</summary>
        public void Step(Matrix4x4[] m, Shape[] colliders, Guid[] ids, float[] own, float[] cling, float[] share, float dt, Tuning tuning)
        {
            float strength = tuning.Strength;
            _paizuri = tuning.Paizuri;
            _squish = tuning.Squish;
            _betweenNow = false;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < _n; i++)
            {
                var q = Vector3.Zero;
                float total = 0f;
                var bones = _bone[i];
                var weights = _weight[i];
                var nn = Vector3.Zero;
                for (int b = 0; b < bones.Length; b++)
                {
                    q += Vector3.Transform(_rest[i], m[bones[b]]) * weights[b];
                    nn += Vector3.TransformNormal(_restNormal[i], m[bones[b]]) * weights[b];
                    total += weights[b];
                }
                _target[i] = total > 0f ? q / total : _rest[i];
                _facing[i] = nn.LengthSquared() > 1e-20f ? Vector3.Normalize(nn) : _restNormal[i];
            }
            Array.Clear(_sideCentre);
            Array.Clear(_sideCount);
            for (int i = 0; i < _n; i++)
                if (_side[i] < Sides)
                {
                    _sideCentre[_side[i]] += _target[i];
                    _sideCount[_side[i]]++;
                }
            for (int k = 0; k < Sides; k++)
                if (_sideCount[k] > 0)
                    _sideCentre[k] /= _sideCount[k];
            for (int k = 0; k < Sides; k++)
            {
                _sideOn[k] = (tuning.PartsOn >> (k >> 1) & 1) != 0;
                _sideLo[k] = new Vector3(float.MaxValue);
                _sideHi[k] = new Vector3(float.MinValue);
            }
            for (int i = 0; i < _n; i++)
                if (_side[i] < Sides)
                {
                    _sideLo[_side[i]] = Vector3.Min(_sideLo[_side[i]], _target[i]);
                    _sideHi[_side[i]] = Vector3.Max(_sideHi[_side[i]], _target[i]);
                }
            _thighGive = tuning.ThighGive;
            {
                int busy = 0, all = 0;
                for (int k = 0; k < Sides; k++)
                {
                    if (_sideCount[k] == 0)
                    {
                        _sideBusy[k] = false;
                        continue;
                    }
                    all++;
                    bool near = false;
                    if (_sideOn[k])
                        for (int c = 0; c < colliders.Length && !near; c++)
                            near = (c >= own.Length || own[c] > 0f) && NearSide(colliders[c], k) && CloseToSide(colliders[c], k);
                    _sideQuiet[k] = near ? 0 : Math.Min(_sideQuiet[k] + 1, 100000);
                    // (a second and a half to settle after the last thing near it left)
                    bool was = _sideBusy[k];
                    _sideBusy[k] = _sideOn[k] && (near || (was && _sideQuiet[k] < 90) || _bulk[k].LengthSquared() > 1e-8f);
                    if (_sideBusy[k])
                        busy++;
                    else if (was)
                        for (int i = 0; i < _n; i++)
                            if (_side[i] == k)
                            {
                                _x[i] = _target[i];
                                _v[i] = Vector3.Zero;
                            }
                }
                SidesBusy = (busy, all);
            }
            Array.Copy(_target, _body, _n);
            if (!_started)
            {
                Array.Clear(_bulk);
                Array.Clear(_bulkVelocity);
            }
            // (the flesh goes with its bulk at once, as one mass: left to catch up with where the bulk puts it, at the few
            // millimetres a frame loose flesh may move, a breast let go sank back slowly instead of dropping)
            if (!_started)
                Array.Clear(_bulkApplied);
            for (int k = 0; k < Sides; k++)
                _loose[k] = _objectLitres[k] <= 0f; // (as of the last step)
            Array.Clear(_objectLitres);
            for (int i = 0; i < _n; i++)
                if (_side[i] < Sides)
                {
                    _target[i] += _bulk[_side[i]] * _lift[i];
                    // (only with nothing touching that side: held by something, the flesh stays against it while the
                    // bulk catches up to where it's held)
                    // (and, held or not, the flesh that nothing is touching: a breast let go by the hands under it while a
                    // palm still lay against its side hung in the air where it had been lifted and sank at the few
                    // millimetres a frame loose flesh may move, a fifth of a second late and at half the speed)
                    // (only as it falls. Whichever way the bulk went, every twitch of it sideways went straight into all
                    // the free flesh, and a breast wedged itself 10 cm back into the chest.)
                    if (_loose[_side[i]] || !_wasTouch[i])
                    {
                        var carried = (_bulk[_side[i]] - _bulkApplied[_side[i]]) * _lift[i];
                        if (!_loose[_side[i]])
                            carried = new Vector3(0f, MathF.Min(carried.Y, 0f), 0f);
                        _x[i] += carried;
                        _targetStart[i] += carried;
                    }
                }
            Array.Copy(_bulk, _bulkApplied, Sides);
            bool reset = !_started;
            if (!reset)
                for (int i = 0; i < _n; i++)
                    if (!MathUtil.IsFinite(_x[i]) || Vector3.DistanceSquared(_x[i], _target[i]) > FleshTune.ResetFar * FleshTune.ResetFar)
                    {
                        reset = true;
                        break;
                    }
            if (reset)
            {
                Array.Copy(_target, _x, _n);
                Array.Copy(_target, _targetStart, _n);
                Array.Clear(_v);
                _side0.Clear();
                _lastShape.Clear();
                _started = true;
            }
            Array.Copy(_target, _targetEnd, _n);
            // A collider that's gone takes what the flesh remembered of it with it (which side of it each bit was on).
            // (Kept, a collider taken away and brought back somewhere else found the flesh "on the side" it had been
            // on where it was before: under a hand that now came up from below, so the hand pushed the breast down.)
            if (_side0.Count > 0)
            {
                List<Guid>? gone = null;
                foreach (var key in _side0.Keys)
                    if (Array.IndexOf(ids, key) < 0)
                        (gone ??= new List<Guid>()).Add(key);
                if (gone != null)
                    foreach (var key in gone)
                    {
                        _side0.Remove(key);
                        _lastShape.Remove(key);
                    }
            }

            // Small steps (XPBD style): Substeps a 60 fps frame (the same number per second at any frame rate), each
            // with its share of the solver passes (Accuracy passes a 60 fps frame in all), collisions in every one.
            // Everything that used to be "per frame" is per second now: damping, pull back, the move limit, contact grip.
            int iterations = tuning.Iterations;
            int perFrame = Math.Clamp(tuning.Substeps, 1, 8);
            int steps = Math.Clamp((int)MathF.Ceiling(dt * 60f * perFrame - 0.01f), 1, 16);
            float h = dt / steps;
            int passes = Math.Max(1, (int)MathF.Round(iterations / (float)perFrame));
            float frameShare = 60f * h; // this substep as a share of a 60 fps frame
            // (firmness and pull back are per pass: as much in all per 60 fps frame as Accuracy passes used to give)
            float per = iterations / (float)(perFrame * passes);
            float firm = 1f - MathF.Pow(1f - Math.Clamp(tuning.Firm, 0f, 0.999f), per);
            float home = 1f - MathF.Pow(1f - Math.Clamp(tuning.Home, 0f, 0.999f), per);
            float damp = MathF.Pow(Math.Clamp(tuning.Damp, 0f, 1f), frameShare);
            float keep = MathF.Pow(Math.Clamp(tuning.ContactKeep, 0f, 1f), frameShare);
            float maxMove = MaxMove * frameShare;
            float friction = tuning.Friction;
            float inv = 1f / MathF.Max(h, 1e-5f);

            for (int step = 0; step < steps; step++)
            {
                float frac = (step + 1) / (float)steps;
                // The flesh goes with the body: what the body moved each bit of it this substep, it moves at once, and
                // only then gives, wobbles and is pressed, measured from there. (It used to chase the body from where it
                // was, at the few millimetres a frame loose flesh may move: in fast movement (a jump, a dance, the
                // character moved or turned quickly) it fell tens of centimetres behind, the skin tore away from the
                // body round the breast, and at 35 cm it was taken for blown up and snapped back.)
                float carryShare = Math.Clamp(FleshTune.BodyCarry, 0f, 1f) / steps;
                for (int i = 0; i < _n; i++)
                {
                    _x[i] += (_targetEnd[i] - _targetStart[i]) * carryShare;
                    _target[i] = Vector3.Lerp(_targetStart[i], _targetEnd[i], frac);
                }
                Array.Copy(_x, _before, _n);
                Array.Clear(_touch);
                Array.Clear(_hitDepth);
                for (int i = 0; i < _n; i++)
                    _x[i] += _v[i] * h;
                if (step == 0)
                    FindPairs();

                for (int pass = 0; pass < passes; pass++)
                {
                    ShapeMatch(firm);
                    for (int i = 0; i < _n; i++)
                    {
                        if (_side[i] < Sides && !_sideBusy[_side[i]])
                        {
                            // (a part whose skin physics is off, or with nothing near it: where the body has it, nothing more)
                            _x[i] = _target[i];
                            continue;
                        }
                        float hold = _pin[i] + (1f - _pin[i]) * home;
                        _x[i] += (_target[i] - _x[i]) * hold;
                    }
                    Directional(tuning.SideFirm, tuning.MaxBulge);
                    Envelop(tuning.MaxBulge);
                    if (strength > 0f)
                        Collide(colliders, ids, own, cling, share, strength, tuning.ClingRange, remember: pass == passes - 1,
                            carry: step == 0 && pass == 0 ? tuning.Carry : 0f);
                    Breasts(tuning.BreastPush);
                }

                for (int i = 0; i < _n; i++)
                {
                    var n = _hitNormal[i];
                    float depth = _hitDepth[i];
                    if (!_touch[i])
                    {
                        var move = _x[i] - _before[i];
                        float len = move.Length();
                        if (len > maxMove)
                            _x[i] = _before[i] + move * (maxMove / len);
                    }
                    else if (depth > 0f && friction > 0f)
                    {
                        // Static friction (position level): sliding along the collider by less than the friction times
                        // how deep it was pushed out this substep is undone (the skin grips instead of creeping).
                        var d = _x[i] - _before[i];
                        var along = d - n * Vector3.Dot(d, n);
                        if (along.Length() < friction * depth * 0.5f)
                            _x[i] -= along;
                    }
                    var v = (_x[i] - _before[i]) * inv;
                    if (_touch[i] && depth > 0f)
                    {
                        // No bounce off at low speed; dynamic friction slows sliding by at most the push it got.
                        float vn = Vector3.Dot(v, n);
                        if (vn > 0f && vn < NoBounceSpeed)
                        {
                            v -= n * vn;
                            vn = 0f;
                        }
                        var vt = v - n * vn;
                        float slide = vt.Length();
                        if (slide > 1e-6f)
                            v -= vt * (MathF.Min(slide, friction * 0.25f * depth * inv) / slide);
                    }
                    // Damping (and the contact's own hold) per second.
                    v *= damp * (_touch[i] ? keep : 1f);
                    float speed = v.Length();
                    if (speed > MaxSpeed)
                        v *= MaxSpeed / speed;
                    _v[i] = v;
                    if (!MathUtil.IsFinite(_v[i]) || !MathUtil.IsFinite(_x[i]))
                    {
                        _v[i] = Vector3.Zero;
                        _x[i] = _target[i];
                    }
                }
            }
            Array.Copy(_touch, _wasTouch, _n);
            _between = _betweenNow;
            // Each side's bulk. While something holds the breast, it goes to where the flesh that's touched is held, by how
            // big what holds it is against the breast's own weight (a fingertip: hardly at all, the flesh just dents;
            // a hand under it, a board, something as big as itself: nearly all the way, the whole breast carried). With
            // nothing touching it, it springs back to the body, or falls if it's above where it hangs.
            // (It used to follow the average over ALL its flesh of how far that was held off its place: two hands
            // under a breast lying on a lap lifted less than the lap alone did, the hands being a smaller part of it.)
            {
                // Every contact pushes the flesh one way along one of the body's own directions (across, up, forward), and
                // the whole breast has to be at least as far that way as the flesh pushed furthest that way is (the
                // furthest fifth of it: one stray point doesn't decide). Pushed both ways along a direction (squeezed),
                // it sits between the two.
                // (It was an average, in several forms, of how far all the touched flesh was held off its place. But
                // flesh under a breast being lifted is touched at every depth, the bottom skin moved the whole way and
                // what was 5 cm above it only half: the average was half the lift, the bulk went half way, and the
                // other half was the breast squashed flat on the hand.)
                Span<int> touched = stackalloc int[Sides];
                touched.Clear();
                if (_asked == null)
                {
                    _asked = new List<float>[Sides * 6];
                    for (int j = 0; j < _asked.Length; j++)
                        _asked[j] = new List<float>();
                }
                for (int j = 0; j < _asked.Length; j++)
                    _asked[j].Clear();
                for (int i = 0; i < _n; i++)
                    if (_side[i] < Sides && _touch[i] && _lift[i] > 0.05f)
                    {
                        // (not the flesh at the root, which is the chest's: it can't speak for where the breast goes up or
                        // forward. Across it can: what stands deep in the cleft touches hardly anything but the root of
                        // each breast, and with no say there one breast never knew anything was between them: it
                        // wasn't parted, and wasn't drawn in round it either.)
                        var n = _hitNormal[i];
                        if (n.LengthSquared() < 0.25f)
                            continue;
                        var off = _x[i] - _body[i];
                        int side = _side[i];
                        bool root = _lift[i] < FleshTune.CarryRoot;
                        if (MathF.Abs(n.X) > 0.5f)
                        {
                            // (the root asks for less: its own flesh hardly goes with the bulk, so parting it takes little of it)
                            _asked[side * 6 + (n.X > 0f ? 0 : 1)].Add(root ? off.X * (_lift[i] / MathF.Max(FleshTune.CarryRoot, 1e-3f)) : off.X);
                            touched[side]++;
                            continue;
                        }
                        if (root)
                            continue;
                        touched[side]++;
                        if (MathF.Abs(n.Y) > 0.5f)
                            _asked[side * 6 + (n.Y > 0f ? 2 : 3)].Add(off.Y);
                        if (MathF.Abs(n.Z) > 0.5f)
                            _asked[side * 6 + (n.Z > 0f ? 4 : 5)].Add(off.Z);
                    }
                if (LiveSoftBody.FleshRecording)
                {
                    Span<int> all = stackalloc int[Sides], rooted = stackalloc int[Sides], blind = stackalloc int[Sides];
                    all.Clear(); rooted.Clear(); blind.Clear();
                    Span<float> liftSum = stackalloc float[Sides];
                    liftSum.Clear();
                    for (int i = 0; i < _n; i++)
                        if (_side[i] < Sides)
                        {
                            liftSum[_side[i]] += _lift[i];
                            if (!_touch[i])
                                continue;
                            all[_side[i]]++;
                            if (_lift[i] < FleshTune.CarryRoot)
                                rooted[_side[i]]++;
                            else if (_hitNormal[i].LengthSquared() < 0.25f)
                                blind[_side[i]]++;
                        }
                    var note = new System.Text.StringBuilder();
                    for (int k = 0; k < Math.Min(Sides, 2); k++)
                        note.Append($"side {k}: {_sideCount[k]} particles (mean share {liftSum[k] / Math.Max(_sideCount[k], 1):0.00}), {all[k]} touched, {rooted[k]} of them root, {blind[k]} without a way, "
                            + $"{touched[k]} asking (x {_asked![k * 6].Count}/{_asked[k * 6 + 1].Count}, y {_asked[k * 6 + 2].Count}/{_asked[k * 6 + 3].Count}, z {_asked[k * 6 + 4].Count}/{_asked[k * 6 + 5].Count}), "
                            + $"object {_objectLitres[k]:0.00} l, between {_between}; ");
                    BulkNote = note.ToString();
                }
                for (int k = 0; k < Sides; k++)
                {
                    if (_sideCount[k] == 0)
                        continue;
                    if (k >= BellySide || !_sideBusy[k])
                    {
                        // (the belly and the thighs don't go anywhere whole; nor does a part that's off)
                        _bulk[k] = Vector3.Zero;
                        _bulkVelocity[k] = Vector3.Zero;
                        continue;
                    }
                    float heft = FleshTune.HeftOn ? _heft[k] : 1f;
                    Vector3 force;
                    if (touched[k] >= 3 && _objectLitres[k] > 0f)
                    {
                        float against = FleshTune.MassShare <= 0f ? 1f
                            : _objectLitres[k] / MathF.Max(_objectLitres[k] + _litres[k] * FleshTune.MassShare, 1e-4f);
                        float carry = MathF.Pow(Math.Clamp(against, 0f, 1f), MathF.Max(FleshTune.CarryPower, 0.1f));
                        var want = new Vector3(Asked(k, 0, touched[k]), Asked(k, 1, touched[k]), Asked(k, 2, touched[k])) * carry;
                        if (!MathUtil.IsFinite(want))
                            want = Vector3.Zero;
                        // Held up, it settles onto what holds it under its own weight (the heavier, the more): it
                        // doesn't sit on a hand or a table like a ball, it flattens on it and spreads.
                        if (want.Y > 0f && FleshTune.Sag > 0f)
                            want.Y *= 1f - Math.Clamp(FleshTune.Sag * heft * (_squish / 0.7f), 0f, 0.6f);
                        // Never far into the other breast: pressed together from outside they meet and are squeezed
                        // (the flesh itself gives), they don't change places.
                        if (k < 2 && _sideCount[0] > 0 && _sideCount[1] > 0)
                        {
                            var other = _sideCentre[1 - k] - _sideCentre[k];
                            other.Y = 0f;
                            if (other.LengthSquared() > 1e-8f)
                            {
                                other = Vector3.Normalize(other);
                                float toward = Vector3.Dot(want, other);
                                if (toward > FleshTune.TowardMax)
                                    want -= other * (toward - FleshTune.TowardMax);
                            }
                        }
                        // Paizuri: with something between the two breasts, each is drawn in toward the other round it.
                        if (_between && _paizuri > 0f && k < 2 && _sideCount[0] > 0 && _sideCount[1] > 0)
                        {
                            var toOther = _sideCentre[1 - k] - _sideCentre[k];
                            if (toOther.LengthSquared() > 1e-8f)
                                want += Vector3.Normalize(toOther) * (_paizuri * FleshTune.PaizuriIn);
                        }
                        force = (want - _bulk[k]) * FleshTune.BulkFollow - _bulkVelocity[k] * FleshTune.BulkFollowDamp;
                        // Held, but by nothing under it (a palm against its side, something between the two): lifted above
                        // where it hangs it isn't taken down to its place by what holds it, it falls there under its own
                        // weight, as it does let go of altogether. (Snapped down at 2 m/s the moment the hand under it
                        // left: no fall, and nothing to land with.)
                        bool propped = _asked![k * 6 + 2].Count >= Math.Max(3, (int)(touched[k] * FleshTune.CarryFew));
                        if (!propped && _bulk[k].Y > 0f && FleshTune.Fall > 0f)
                            force.Y = -FleshTune.Fall * Math.Clamp(_bulk[k].Y / 0.004f, 0f, 1f) - _bulkVelocity[k].Y * (FleshTune.BulkDamp / MathF.Sqrt(heft)) * 0.2f;
                    }
                    else
                    {
                        force = -_bulk[k] * (FleshTune.BulkReturn / heft) - _bulkVelocity[k] * (FleshTune.BulkDamp / MathF.Sqrt(heft));
                        // Lifted above where it hangs, it isn't sprung back down: it falls, under its own weight (and
                        // arrives with the speed of the fall: it goes on a little past, or flattens on what's under it).
                        if (_bulk[k].Y > 0f && FleshTune.Fall > 0f)
                        {
                            force.Y += _bulk[k].Y * (FleshTune.BulkReturn / heft);
                            force.Y -= FleshTune.Fall * Math.Clamp(_bulk[k].Y / 0.004f, 0f, 1f);
                        }
                    }
                    _bulkVelocity[k] += force * dt;
                    _bulk[k] += _bulkVelocity[k] * dt;
                    float size = _bulk[k].Length();
                    if (!MathUtil.IsFinite(_bulk[k]) || !MathUtil.IsFinite(_bulkVelocity[k]))
                    {
                        _bulk[k] = Vector3.Zero;
                        _bulkVelocity[k] = Vector3.Zero;
                    }
                    else if (size > FleshTune.BulkMax)
                    {
                        _bulk[k] *= FleshTune.BulkMax / size;
                        _bulkVelocity[k] = Vector3.Zero;
                    }
                }
            }
            Array.Copy(_targetEnd, _targetStart, _n);
            for (int k = 0; k < colliders.Length && k < ids.Length; k++)
                _lastShape[ids[k]] = colliders[k];
            LastMilliseconds = (float)clock.Elapsed.TotalMilliseconds;
        }

        // How far along one of the body's directions (0 across, 1 up, 2 forward) what touches a side asks its bulk to
        // be: at least as far as the flesh pushed that way is, at most as far as the flesh pushed the other way.
        private List<float>[]? _asked;
        private float Asked(int side, int axis, int total)
        {
            var plus = _asked![side * 6 + axis * 2];
            var minus = _asked[side * 6 + axis * 2 + 1];
            // (a direction only a few of the contacts push in doesn't move the whole breast: a board's edge, a fingertip)
            int few = Math.Max(3, (int)(total * FleshTune.CarryFew));
            bool least = plus.Count >= few, most = minus.Count >= few;
            float lo = least ? Furthest(plus, true) : 0f, hi = most ? Furthest(minus, false) : 0f;
            if (least && most)
                // (between the two by how much of the flesh pushes each way: a few stragglers caught under a board that
                // lifts the rest don't halve the lift)
                return lo > hi ? (lo * plus.Count + hi * minus.Count) / (plus.Count + minus.Count) : Math.Clamp(0f, lo, hi);
            if (least)
                return MathF.Max(lo, 0f);
            return most ? MathF.Min(hi, 0f) : 0f;
        }

        private static float Furthest(List<float> values, bool largest)
        {
            values.Sort();
            int take = Math.Max(1, values.Count / 5);
            float sum = 0f;
            for (int j = 0; j < take; j++)
                sum += largest ? values[values.Count - 1 - j] : values[j];
            return sum / take;
        }

        // The flesh pressed in has to go somewhere. What colliders push in on a side (how far in, over all the skin
        // they touch) comes out again in the skin that's free: most right beside what presses it, less further away, but
        // over the whole breast (squeezed between two arms it swells above and below them; lifted on a hand it fills
        // out on top; pressed flat it spreads sideways). Squish is how much of it: 0, the flesh is just squashed and
        // its volume lost; 1, all of it comes out somewhere.
        // (It keeps the books, it doesn't add a push every pass: what's already out counts against what's owed.)
        private void Envelop(float maxBulge)
        {
            float gain = FleshTune.Envelop * _squish * (_between ? 1f + _paizuri * FleshTune.PaizuriWrap * 0.5f : 1f);
            if (gain <= 0f)
                return;
            Span<float> pressed = stackalloc float[Sides];
            Span<float> reach = stackalloc float[Sides];
            Span<float> share = stackalloc float[Sides];
            Span<float> outNow = stackalloc float[Sides];
            Span<Vector3> centre = stackalloc Vector3[Sides];
            pressed.Clear();
            reach.Clear();
            share.Clear();
            outNow.Clear();
            centre.Clear();
            for (int i = 0; i < _n; i++)
            {
                if (!_onSkin[i] || _side[i] >= Sides || _pin[i] >= 0.99f)
                    continue;
                float outward = Vector3.Dot(_x[i] - _target[i], _facing[i]);
                if (!_wasTouch[i])
                {
                    outNow[_side[i]] += outward;
                    continue;
                }
                if (outward >= 0f)
                    continue;
                pressed[_side[i]] -= outward;
                centre[_side[i]] += _x[i] * -outward;
            }
            bool any = false;
            for (int k = 0; k < Sides; k++)
                if (pressed[k] > 1e-5f)
                {
                    centre[k] /= pressed[k];
                    any = true;
                }
            if (!any)
                return;
            for (int i = 0; i < _n; i++)
            {
                if (!_onSkin[i] || !_wasTouch[i] || _side[i] >= Sides || pressed[_side[i]] <= 1e-5f || _pin[i] >= 0.99f)
                    continue;
                float inward = -Vector3.Dot(_x[i] - _target[i], _facing[i]);
                if (inward > 0f)
                    reach[_side[i]] += Vector3.Distance(_x[i], centre[_side[i]]) * inward / pressed[_side[i]];
            }
            for (int pass = 0; pass < 2; pass++)
                for (int i = 0; i < _n; i++)
                {
                    int side = _side[i];
                    if (!_onSkin[i] || _wasTouch[i] || side >= Sides || pressed[side] <= 1e-5f || _pin[i] >= 0.99f)
                        continue;
                    float heft = FleshTune.HeftOn ? _heft[side] : 1f;
                    float far = MathF.Max(0f, Vector3.Distance(_x[i], centre[side]) - reach[side]) / MathF.Max(FleshTune.EnvelopRange * heft * (1f + _squish), 1e-4f);
                    float w = (FleshTune.SquishWide + (1f - FleshTune.SquishWide) * MathF.Exp(-far * far)) * (1f - _pin[i]);
                    if (pass == 0)
                    {
                        share[side] += w;
                        continue;
                    }
                    float owed = pressed[side] * gain - outNow[side];
                    if (share[side] <= 1e-6f || owed <= 0f)
                        continue;
                    float most = MathF.Max(maxBulge, FleshTune.EnvelopMax * MathF.Min(_squish, 1.5f)) * heft;
                    float now = Vector3.Dot(_x[i] - _target[i], _facing[i]);
                    float add = MathF.Min(owed * w / share[side] * 0.5f, most - now);
                    if (add > 0f)
                        _x[i] += _facing[i] * add;
                }
        }

        // Skin isn't equally soft every way: in and out (along its own facing) it gives freely; sideways it's held
        // a little more firmly toward where the body puts it (no sloshing), unless something is touching it; and it
        // never swells further out than the bulge limit.
        // Whether a collider is anywhere near a part's side: inside the box round where the body puts it, grown by the
        // collider's own size, how far its flesh is carried, and how far the flesh's memory of a collider reaches.
        private bool NearSide(in Shape shape, int side)
        {
            if (_sideCount[side] == 0)
                return false;
            float grow = (shape.Box ? shape.Half.Length() : Vector3.Distance(shape.A, shape.B) * 0.5f) + shape.R + 0.12f + _bulk[side].Length();
            var middle = (shape.A + shape.B) * 0.5f;
            var lo = _sideLo[side] - new Vector3(grow);
            var hi = _sideHi[side] + new Vector3(grow);
            return middle.X >= lo.X && middle.X <= hi.X && middle.Y >= lo.Y && middle.Y <= hi.Y && middle.Z >= lo.Z && middle.Z <= hi.Z;
        }

        // ...and really close to its flesh (the box round a thigh takes in the hand hanging beside it): within a hand's
        // width of some of it, looking at every sixth particle where it is now. (The firm parts wake later: a hand
        // hanging a couple of centimetres off a thigh or the butt all day shouldn't keep them worked out.)
        private bool CloseToSide(in Shape shape, int side)
        {
            float within = shape.R + (side < 2 ? 0.03f : 0.012f);
            for (int i = side % 6; i < _n; i += 6)
                if (_side[i] == side && shape.Gap(_x[i]) < within)
                    return true;
            return false;
        }

        private void Directional(float sideFirm, float maxBulge)
        {
            float side = sideFirm * 0.12f;
            for (int i = 0; i < _n; i++)
            {
                var d = _x[i] - _target[i];
                var n = _facing[i];
                float outward = Vector3.Dot(d, n);
                // (as far as Squish lets the flesh that's pressed in come out elsewhere, if that's more)
                float most = MathF.Max(maxBulge, FleshTune.EnvelopMax * MathF.Min(_squish, 1.5f)) * (FleshTune.HeftOn && _side[i] < Sides ? _heft[_side[i]] : 1f);
                if (outward > most)
                {
                    _x[i] -= n * (outward - most);
                    outward = most;
                }
                if (side > 0f && !_touch[i])
                    _x[i] -= (d - n * Vector3.Dot(d, n)) * side;
            }
        }

        /// <summary>How far a surface point is moved off where the body puts it (posed model space).</summary>
        public Vector3 Offset(int mesh, int group)
        {
            var (p, w) = Embed[mesh][group];
            var d = Vector3.Zero;
            for (int k = 0; k < p.Length; k++)
                d += (_x[p[k]] - _body[p[k]]) * w[k];
            return d;
        }

        // Each cluster: the best rotation of its rest shape (as the body puts it) onto where its particles are, and
        // each particle pulled toward where that puts it (averaged over the clusters it's in).
        private void ShapeMatch(float firm)
        {
            Array.Clear(_acc);
            Array.Clear(_count);
            for (int c = 0; c < _n; c++)
            {
                int start = _clusterStart[c], end = _clusterStart[c + 1];
                int k = end - start;
                if (k < 2 || (_side[c] < Sides && !_sideBusy[_side[c]]))
                    continue;
                var cx = Vector3.Zero;
                var ct = Vector3.Zero;
                for (int j = start; j < end; j++)
                {
                    cx += _x[_cluster[j]];
                    ct += _target[_cluster[j]];
                }
                cx /= k;
                ct /= k;
                // A = sum (x - cx)(t - ct)^T, as its three columns.
                Vector3 a0 = Vector3.Zero, a1 = Vector3.Zero, a2 = Vector3.Zero;
                for (int j = start; j < end; j++)
                {
                    int p = _cluster[j];
                    var dx = _x[p] - cx;
                    var dt = _target[p] - ct;
                    a0 += dx * dt.X;
                    a1 += dx * dt.Y;
                    a2 += dx * dt.Z;
                }
                var q = ExtractRotation(a0, a1, a2, _clusterTurn[c]);
                _clusterTurn[c] = q;
                for (int j = start; j < end; j++)
                {
                    int p = _cluster[j];
                    _acc[p] += cx + Vector3.Transform(_target[p] - ct, q);
                    _count[p]++;
                }
            }
            for (int i = 0; i < _n; i++)
                if (_count[i] > 0)
                    _x[i] += (_acc[i] / _count[i] - _x[i]) * firm;
        }

        // Rotational part of A (columns a0, a1, a2), warm-started from last frame's (Müller et al. 2016).
        private static Quaternion ExtractRotation(Vector3 a0, Vector3 a1, Vector3 a2, Quaternion q)
        {
            for (int i = 0; i < 6; i++)
            {
                var r0 = Vector3.Transform(Vector3.UnitX, q);
                var r1 = Vector3.Transform(Vector3.UnitY, q);
                var r2 = Vector3.Transform(Vector3.UnitZ, q);
                var omega = Vector3.Cross(r0, a0) + Vector3.Cross(r1, a1) + Vector3.Cross(r2, a2);
                float denom = MathF.Abs(Vector3.Dot(r0, a0) + Vector3.Dot(r1, a1) + Vector3.Dot(r2, a2)) + 1e-9f;
                omega /= denom;
                float w = omega.Length();
                if (w < 1e-9f || !float.IsFinite(w))
                    break;
                q = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(omega / w, w) * q);
            }
            return MathUtil.IsFinite(q) ? q : Quaternion.Identity;
        }

        // Colliders are solid: a particle inside goes out on the side it was on before (or came from, if it went
        // right across a thin one in a frame). Strength below 1 lets the collider sink in that much.
        private void Collide(Shape[] colliders, Guid[] ids, float[] own, float[] cling, float[] share, float strength, float clingRange, bool remember, float carry)
        {
            float margin = Skin * 0.5f;
            float litresLeft = 0f, litresRight = 0f;
            Span<int> touchesSide = stackalloc int[Sides];
            Span<bool> nearSide = stackalloc bool[Sides];
            Span<float> litresSide = stackalloc float[Sides];
            litresSide.Clear();
            for (int k = 0; k < colliders.Length; k++)
            {
                var shape = colliders[k];
                float r = shape.R;
                float s = strength * (k < own.Length ? own[k] : 1f);
                if (s <= 0f)
                    continue;
                float sticky = k < cling.Length ? Math.Clamp(cling[k], 0f, 1f) : 0f;
                float size = k < share.Length ? Math.Clamp(share[k], 0f, 1f) : 1f;
                if (!_side0.TryGetValue(ids[k], out var memory))
                    _side0[ids[k]] = memory = new Vector3[_n];
                // How it moved since last step (a fast hand / shaft): skin it touches is carried along by that much
                // (times the grip), so it's dragged with it instead of the collider slipping past or through.
                Shape last = default;
                bool moved = carry > 0f && _lastShape.TryGetValue(ids[k], out last) && last.Box == shape.Box;
                int touchesLeft = 0, touchesRight = 0;
                touchesSide.Clear();
                // Which parts this collider is anywhere near (the box round each, grown by how far flesh is carried and
                // how far its memory of a collider reaches): the others' particles aren't looked at at all. (Every
                // collider was measured against every particle of every part in every pass: a hand at the breasts
                // against the thighs, the arms hanging by the hips against the breasts.)
                for (int side = 0; side < Sides; side++)
                    nearSide[side] = _sideBusy[side] && NearSide(shape, side);
                for (int i = 0; i < _n; i++)
                {
                    if (_side[i] < Sides && !nearSide[_side[i]])
                    {
                        if (remember && memory[i] != Vector3.Zero)
                            memory[i] = Vector3.Zero;
                        continue;
                    }
                    var x = _x[i];
                    float t = shape.Along(x);
                    float d = shape.Gap(x, out var c, out var normal);
                    // (a particle on the skin is the skin: it comes right up to the collider. Kept half a particle's
                    // spacing off it, like the flesh under the skin, a dent was a centimetre wider and deeper than
                    // what made it, all round: skin moved before it was touched.)
                    float reach = (shape.Box ? r : r * s) + (_onSkin[i] ? FleshTune.SkinRadius : _radius[i] * size) + margin;
                    var was = memory[i];
                    bool have = was.LengthSquared() > 0.25f;
                    // Right across it since last frame: along its side only (round its ends it's just sliding).
                    bool crossed = have && d >= reach && t > 0f && t < 1f && Vector3.Dot(normal, was) < -0.2f && d < reach * 2f + 0.02f;
                    if (d < reach || crossed)
                    {
                        // No side yet (it arrived inside, e.g. placed between the breasts): out toward its own side,
                        // where the body puts it, never through to the other breast.
                        var way = have ? was : OwnWay(_target[i], shape, normal);
                        // (A box it's well inside, by a way it remembers that runs the long way through it: the nearest face instead.
                        // Flesh a board came down on from above, that remembered being behind it, was held in it and worked back
                        // out the far end a little each pass, and took its whole breast 12 cm back into the chest with it.)
                        if (have && shape.Box && d < reach && normal.LengthSquared() > 0.5f && shape.Exit(x, way, reach) > (reach - d) * 3f + 0.01f)
                            way = normal;
                        bool across = false;
                        // Under it, not along ahead of it: whatever of the way out runs along the skin is turned into
                        // the body (and nothing of it lifts the skin off the body), so a collider moving across the
                        // breast rides over the skin, which dips under it and comes back up behind. (Pushed out
                        // sideways, on the side it was first met, the skin was ploughed along in front of it: the
                        // nipple went 4 cm with a fingertip 1.5 cm deep.)
                        // (not for a box: a board, a table, a cupped hand's flat is something the flesh lies on or is carried
                        // by; turned aside into the body, flesh at the edge of the breast slid off a board lifting it and the
                        // board came up through it)
                        if (FleshTune.Dive > 0f && !shape.Box)
                        {
                            var f = _facing[i];
                            float outward = Vector3.Dot(way, f);
                            var under = way - f * MathF.Max(outward, 0f);
                            float along = MathF.Sqrt(MathF.Max(0f, 1f - outward * outward));
                            under -= f * (FleshTune.Dive * along);
                            if (under.LengthSquared() > 1e-8f)
                                way = Vector3.Normalize(under);
                        }
                        // Never out away from its own breast (through the collider to the far side): a collider put
                        // between the breasts, its line past some of one breast's skin, pulled that skin across
                        // into it. Such a point goes out toward its own side's middle instead.
                        // (Only for flesh that hasn't a side of it yet. Flesh that has been against it all along stays on
                        // the side it's on: asked every time, flesh lying on a hand or a rod that lifted it higher than
                        // its breast's own middle was "on the wrong side", sent down through what carried it, and the
                        // breast fell through the hand halfway up. Where the breast is now, not where the body has it.)
                        if (!have && _side[i] < Sides && _sideCount[_side[i]] > 0)
                        {
                            var toOwn = _sideCentre[_side[i]] + _bulk[_side[i]] - c;
                            toOwn = shape.Across(toOwn);
                            // (only when its breast's middle is clearly to one side of the collider: one pushed straight
                            // in at the middle has it on its own line, and "toward it" means nothing there)
                            float clear = r + FleshTune.OwnSideClear;
                            if (toOwn.LengthSquared() > clear * clear)
                            {
                                toOwn = Vector3.Normalize(toOwn);
                                if (Vector3.Dot(way, toOwn) < -0.2f)
                                {
                                    way = toOwn;
                                    across = true;
                                }
                                else if (!shape.Box && (t < 0f || t > 1f) && FleshTune.TipPart > 0f)
                                {
                                    // Past a capsule's end (it comes in tip first between the breasts): parted to
                                    // its own side, like round a wedge, instead of carried along ahead of the tip
                                    // (held there by friction, then slipping aside all at once).
                                    var parted = way + toOwn * FleshTune.TipPart;
                                    if (parted.LengthSquared() > 1e-8f)
                                        way = Vector3.Normalize(parted);
                                }
                            }
                        }
                        // (along the way out itself, as far as it takes to be clear. Put at "the collider's nearest point plus
                        // the way out", right for a way straight out of it, a point sent under a collider was first
                        // pulled sideways to under its middle: dragged, by up to the collider's own thickness.)
                        _x[i] = d < reach || shape.Box ? x + way * shape.Exit(x, way, reach) : c + way * reach; // (else: right across it, back to its side)
                        // A box below full strength gives: the flesh goes only part of the way out each pass, so its own
                        // shape and weight hold it partly inside (a capsule's strength makes it thinner instead).
                        if (shape.Box && s < 1f)
                            _x[i] = x + (_x[i] - x) * (s * s);
                        // Never much further than it is inside: a way out that slants along the collider (turned under it,
                        // or remembered from where it was first met) can be several times as long as the flesh is deep
                        // in it, and all of that at once hollowed the flesh out round the collider, wider than the
                        // collider is. The rest of the way comes in the next passes, if it's still inside then.
                        if (d < reach && FleshTune.PushSlant > 0f)
                        {
                            var out0 = _x[i] - x;
                            float gone = out0.Length(), enough = (reach - d) * FleshTune.PushSlant + 0.0005f;
                            if (gone > enough)
                                _x[i] = x + out0 * (enough / gone);
                        }
                        // Never all at once: a collider that turns up inside the flesh (placed there, or one the skin
                        // has to go back across) pushes it out over a few steps, not in one jump.
                        // (Only then. Flesh a collider has been against all along stays out of it, however far that is
                        // from where the body would have it: limited too, flesh carried a few centimetres was pulled back
                        // toward its place by more than the limit each pass, the push out was given up, and a hand
                        // lifting a breast came up through it. That was the ceiling on every lift.)
                        if (!have || across)
                        {
                            // (measured from where it was when this substep began: every pass of the substep brings it
                            // back out to that limit, so it gets out for good in a few substeps; a limit on each push by
                            // itself left it inside for ever, the flesh's own shape pulling it back in between)
                            var push = _x[i] - _before[i];
                            float far = push.Length(), most = across ? FleshTune.CrossStep : FleshTune.MaxPush;
                            if (far > most && most > 0f && Vector3.Distance(x, _before[i]) <= most + 1e-5f)
                                _x[i] = _before[i] + push * (most / far);
                            else if (far > most && most > 0f)
                                _x[i] = x;
                        }
                        // The flesh at the root of the breast only gives so far from where the body has it (the less the nearer
                        // the chest, which doesn't give at all): past that the collider goes into it, as it goes into the
                        // chest. (Without it, a hand lifting a breast took the skin up by the armpit, which the breast's
                        // bulk hardly moves, all the way up with it: a horn of skin 15 cm long. Only the root: the same
                        // limit on all the flesh let the hand through the lagging middle of the breast, and the part left
                        // under the hand was held down by it while the rest went up.)
                        // (A thigh is muscle on a bone: it gives a centimetre or two all over, no more.)
                        bool thigh = _side[i] >= ThighSide;
                        if (thigh || (FleshTune.MaxDent > 0f && _lift[i] < FleshTune.RootShare))
                        {
                            var from = _x[i] - _target[i];
                            float most = thigh ? _thighGive
                                : FleshTune.MaxDent * (FleshTune.RootDent + (1f - FleshTune.RootDent) * Math.Clamp(_lift[i] / MathF.Max(FleshTune.RootShare, 1e-3f), 0f, 1f));
                            float far2 = from.LengthSquared();
                            if (far2 > most * most)
                                _x[i] = _target[i] + from * (most / MathF.Sqrt(far2));
                        }
                        _touch[i] = true;
                        if (_side[i] < Sides)
                            touchesSide[_side[i]]++;
                        if (_side[i] == 0)
                            touchesLeft++;
                        else if (_side[i] == 1)
                            touchesRight++;
                        float pushed = Vector3.Distance(_x[i], x);
                        if (pushed > _hitDepth[i] && float.IsFinite(pushed))
                        {
                            _hitDepth[i] = pushed;
                            _hitNormal[i] = way;
                        }
                        if (moved)
                        {
                            float tt = Math.Clamp(t, 0f, 1f);
                            var before = last.Box ? last.A : Vector3.Lerp(last.A, last.B, tt);
                            var now = shape.Box ? shape.A : Vector3.Lerp(shape.A, shape.B, tt);
                            var slide = now - before;
                            // Only along the surface (pushing in and out is the collision's job); never a jump.
                            slide -= way * Vector3.Dot(slide, way);
                            if (slide.LengthSquared() < 0.03f * 0.03f)
                                _x[i] += slide * carry;
                        }
                        if (remember)
                            memory[i] = way;
                    }
                    else
                    {
                        // Skin cling: skin near the collider (on its own side) is drawn onto its surface, so it wraps
                        // round it (something held between the breasts), fading out over the cling range.
                        if (sticky > 0f && d < reach + clingRange && (!have || Vector3.Dot(normal, was) > 0f))
                        {
                            float fade = 1f - (d - reach) / clingRange;
                            _x[i] += (c + normal * reach - x) * (sticky * 0.35f * fade);
                            _touch[i] = true;
                        }
                        if (remember)
                            memory[i] = d < reach * 3f + 0.03f ? normal : Vector3.Zero;
                    }
                }
                NoteBetween(touchesLeft, touchesRight, shape);
                if (touchesLeft >= 3)
                    litresLeft += Litres(shape);
                if (touchesRight >= 3)
                    litresRight += Litres(shape);
                // (the other soft parts, the butt: each side by itself)
                for (int side = 2; side < Sides; side++)
                    if (touchesSide[side] >= 3)
                        litresSide[side] += Litres(shape);
            }
            _objectLitres[0] = MathF.Max(_objectLitres[0], litresLeft);
            _objectLitres[1] = MathF.Max(_objectLitres[1], litresRight);
            for (int side = 2; side < Sides; side++)
                _objectLitres[side] = MathF.Max(_objectLitres[side], litresSide[side]);
        }

        // How big what's touching is (litres): a capsule's own volume; a box's (a board, a table: as good as immovable).
        private static float Litres(in Shape shape)
        {
            if (shape.Box)
                return MathF.Max(8f * (shape.Half.X + shape.R) * (shape.Half.Y + shape.R) * (shape.Half.Z + shape.R) * 1000f, 20f);
            float r = shape.R, length = Vector3.Distance(shape.A, shape.B);
            return MathF.PI * r * r * (length + r * 4f / 3f) * 1000f;
        }

        // Between the two breasts: touching both, and passing near the middle of the line from one's middle to the
        // other's (something lying across under both, or on top of both, touches both too, but isn't between them).
        private void NoteBetween(int left, int right, in Shape shape)
        {
            if (left < 3 || right < 3 || _sideCount[0] == 0 || _sideCount[1] == 0)
                return;
            var middle = (_sideCentre[0] + _sideCentre[1]) * 0.5f;
            var nearest = shape.Box ? shape.A : Shape.Closest(shape.A, shape.B, middle);
            if (Vector3.Distance(nearest, middle) < FleshTune.BetweenReach + shape.R)
                _betweenNow = true;
        }

        private static Vector3 OwnWay(Vector3 home, in Shape shape, Vector3 normal)
        {
            shape.Gap(home, out _, out var fromAxis);
            if (fromAxis.LengthSquared() > 0.5f)
                return fromAxis;
            return normal.LengthSquared() > 0.5f ? normal : Vector3.UnitY;
        }

        // Particle pairs (one on each breast) close enough to touch this frame (a coarse grid, once per frame).
        private void FindPairs()
        {
            _pairs.Clear();
            var grid = new Dictionary<(int, int, int), List<int>>();
            // (each pair's right side: 1 for the breasts, 3 for the butt, 5 for the testicles)
            for (int i = 0; i < _n; i++)
            {
                if ((_side[i] & 1) != 1)
                    continue;
                var key = Cell(_x[i]);
                if (!grid.TryGetValue(key, out var list))
                    grid[key] = list = new List<int>();
                list.Add(i);
            }
            if (grid.Count == 0)
                return;
            float reach2 = Spacing * 1.5f * Spacing * 1.5f;
            for (int i = 0; i < _n; i++)
            {
                if ((_side[i] & 1) != 0)
                    continue;
                var (cx, cy, cz) = Cell(_x[i]);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dz = -1; dz <= 1; dz++)
                            if (grid.TryGetValue((cx + dx, cy + dy, cz + dz), out var list))
                                foreach (int j in list)
                                    if (_side[j] == _side[i] + 1 && Vector3.DistanceSquared(_x[i], _x[j]) < reach2)
                                        _pairs.Add((i, j));
            }
        }

        private static (int, int, int) Cell(Vector3 p)
            => ((int)MathF.Floor(p.X / Spacing), (int)MathF.Floor(p.Y / Spacing), (int)MathF.Floor(p.Z / Spacing));

        // The two breasts push each other apart where they meet (never further apart than the body has them).
        private void Breasts(float push)
        {
            if (push <= 0f)
                return;
            foreach (var (i, j) in _pairs)
            {
                var d = _x[i] - _x[j];
                float len = d.Length();
                float gap = MathF.Min(Spacing, Vector3.Distance(_target[i], _target[j]));
                if (len < 1e-9f || len >= gap)
                    continue;
                var corr = d * ((gap - len) * 0.5f * push / len);
                _x[i] += corr * (1f - _pin[i]);
                _x[j] -= corr * (1f - _pin[j]);
            }
        }
    }

    // The exact shape of what touches, pressed into the skin (finer than the particles): each point still inside a
    // collider goes straight in against the skin's facing until it's clear of all of them (at most 10 cm).
    private static Vector3 PressIn(Vector3 at, Vector3 facing, Shape[] colliders, float[] own, float strength)
    {
        float margin = Skin * 0.25f;
        bool Inside(Vector3 y)
        {
            for (int k = 0; k < colliders.Length; k++)
            {
                var shape = colliders[k];
                float s = strength * (k < own.Length ? own[k] : 1f);
                if (s > (shape.Box ? 0.999f : 0f) && shape.Gap(y) < (shape.Box ? shape.R : shape.R * s) + margin)
                    return true;
            }
            return false;
        }
        if (!Inside(at))
            return at;
        var way = -facing;
        const float Step = 0.004f;
        float hi = -1f;
        for (int k = 1; k <= 25; k++)
        {
            if (!Inside(at + way * (Step * k)))
            {
                hi = Step * k;
                break;
            }
        }
        if (hi < 0f)
            return at;
        float lo = hi - Step;
        for (int i = 0; i < 10; i++)
        {
            float mid = (lo + hi) * 0.5f;
            if (Inside(at + way * mid))
                lo = mid;
            else
                hi = mid;
        }
        return at + way * hi;
    }
}
