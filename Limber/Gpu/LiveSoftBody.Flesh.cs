using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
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
        private long _ticks;
        private int _busy, _quiet = int.MaxValue / 2;
        private readonly int _slots;            // the highest bone slot used + 1

        public int Particles => _physics.Count;
        public volatile int Touched;
        public volatile float Milliseconds;
        public volatile bool Active;
        public volatile string Error = "";

        private Flesh(Physics physics, MeshState[] meshes, int[][] groupOf, float[][] fade, int slots)
        {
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
                    f[v] = of[v] >= 0 ? SmoothStep(groups[of[v]].Mask / 0.5f) : 0f;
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

        /// <summary>This frame's bones and colliders: a step is worked out on a worker thread (if the last is done).</summary>
        public void Queue(Matrix4x4[] m, Shape[] colliders, Guid[] ids, float[] own, float[] cling, float[] share)
        {
            if (m.Length < _slots || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return;
            var tuning = Physics.Tuning.From(Settings());
            float smoothing = Math.Clamp(Settings().Smoothing, 0f, 1f);
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                try
                {
                    Step(m, colliders, ids, own, cling, share, tuning, smoothing);
                    Error = "";
                }
                catch (Exception e)
                {
                    Error = e.Message;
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
            _quiet = int.MaxValue / 2;
            Active = false;
        }

        private void Step(Matrix4x4[] m, Shape[] colliders, Guid[] ids, float[] own, float[] cling, float[] share, Physics.Tuning tuning, float smoothing)
        {
            // Where the body puts each surface point now, and which way it faces.
            var posedAll = new Vector3[_meshes.Length][];
            var facingAll = new Vector3[_meshes.Length][];
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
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
                }
                posedAll[mi] = posed;
                facingAll[mi] = facing;
            }

            // Anything near the breasts? (A box round them, grown by a hand's width.) If not, and not for a while:
            // nothing to do, the skin is where the lattice puts it.
            bool near = false;
            var centre = (lo + hi) * 0.5f;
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
                    Active = false;
                    Touched = 0;
                }
                _ticks = 0;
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
            int touched = 0;
            bool moving = false;
            for (int mi = 0; mi < _meshes.Length; mi++)
            {
                var groups = _meshes[mi].Groups;
                int n = groups.Length;
                var posed = posedAll[mi];
                var facing = facingAll[mi];
                var offsets = new Vector3[n];
                for (int g = 0; g < n; g++)
                    offsets[g] = _physics.Steady(mi, g, _physics.Offset(mi, g), tuning.Steadiness);
                SmoothKeepingShape(groups, offsets, (int)MathF.Round(3f * smoothing), 0.3f);
                for (int g = 0; g < n; g++)
                {
                    var off = offsets[g];
                    float need = 0f;
                    if (colliders.Length > 0 && tuning.Strength > 0f)
                    {
                        var at = posed[g] + off;
                        var pressed = PressIn(at, facing[g], colliders, own, tuning.Strength);
                        need = Vector3.Dot(at - pressed, facing[g]);
                    }
                    float depth = _physics.Press(mi, g, need, dt, tuning.ImprintDepth);
                    if (depth > 0f)
                    {
                        off -= facing[g] * depth;
                        if (need > 0f)
                            touched++;
                    }
                    offsets[g] = MathUtil.IsFinite(off) && off.LengthSquared() < 0.04f ? off : Vector3.Zero;
                }
                SolidNipples(groups, offsets, facing);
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
            }
            Touched = touched;
            Milliseconds = _physics.LastMilliseconds;
            Active = true;
            _offsets = moving ? result : null;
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
