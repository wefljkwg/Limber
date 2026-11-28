using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Limber.BodyRig;
using Limber.Core;

namespace Limber.Gpu;

/// <summary>
/// The lips as a live mesh, for Oral: the face model's own lip vertices fitted onto the shaft every frame, so the
/// lips close round it exactly (however few lip bones the face has, and whatever shape the shaft is).
///
/// Per frame: the bone hook hands over the face's skinning matrices and the shaft (its measured middle line and
/// thickness, in the character's model space). On the render thread each lip point is skinned to where the face
/// puts it; points inside the shaft go out to its surface, and lip points near it are drawn onto the surface
/// (fading with distance and with how much of the point is lip), so the lips wrap and seal instead of the shaft
/// passing through them; the result is smoothed over the mesh (keeping its depth), eased in time, turned back into
/// the model's rest space and written into the face model's vertex buffer.
/// Only on this PC; nothing is sent anywhere.
/// </summary>
public static unsafe class LipMesh
{
    // Lip bones, both ways faces name them (older faces: j_f_ulip_a, j_f_lip_l...; Dawntrail faces: j_f_ulip_01_l,
    // j_f_umlip_01_l (the lips' middle), j_f_uslip_l (the sides)...).
    private static readonly string[] LipPrefixes = ["j_f_ulip", "j_f_umlip", "j_f_uslip", "j_f_dlip", "j_f_dmlip", "j_f_dslip", "j_f_lip"];
    private static readonly string[] UpperPrefixes = ["j_f_ulip", "j_f_umlip", "j_f_uslip"];
    private static readonly string[] LowerPrefixes = ["j_f_dlip", "j_f_dmlip", "j_f_dslip"];

    public static bool IsUpperLip(string name) => Array.Exists(UpperPrefixes, p => name.StartsWith(p, StringComparison.Ordinal));
    public static bool IsLowerLip(string name) => Array.Exists(LowerPrefixes, p => name.StartsWith(p, StringComparison.Ordinal));
    /// <summary>A face model's file (game path or Penumbra's replacement).</summary>
    public static bool IsFace(string file) => file.Replace('\\', '/').Contains("/face/", StringComparison.OrdinalIgnoreCase);

    public static bool IsLipBone(string name) => Array.Exists(LipPrefixes, p => name.StartsWith(p, StringComparison.Ordinal));

    private sealed class Point // one surface point (vertices at the same spot, split by UV seams, move as one)
    {
        public Vector3 Rest, RestNormal;
        public int[] Members = [];
        public int[] Bone = [];
        public float[] Weight = [];
        public float Mask;          // how much of it is lip (0..1)
        public float Inside;        // how much of it is teeth / tongue (0..1)
        public int Side;            // +1 upper lip, -1 lower lip, 0 neither (corners, skin)
        public int[] Neighbours = [];
        public Vector3 Offset;      // shown offset (posed model space)
        public Vector3 RestOffset;  // shown offset from the open-mouth shapes (rest space, like a blend shape)
    }

    private sealed class Mesh
    {
        public Vector3[]? Prev1, Prev2; // the last two frames' shape offsets (stutter meter)
        public Vector3[]? Shown;        // the shape offsets as last drawn (eased toward the fit)
        public long LastWrite;
        public required MdlRigger.MeshLayout Layout;
        public required Point[] Points;
        public required int[] Triangles; // point indices
        public Wrap? Wrap;               // the lips wrapped onto the shaft (null: fitting live instead)
    }

    // The lips wrapped onto the shaft (see BuildWrap / FitWrap).
    private sealed class Wrap
    {
        public Vector3 Centre;      // the lips' middle (rest space)
        public float Half;          // half the width of where the lips touch
        public float RingZ;         // how far forward the lips' front rims reach (rest space): the flat ring's place
        public float[]? PushPast;
        public Vector3[]? PushMem;  // per point: the first pass's push, eased   // per point: the same, for the final push out of the shaft
        public float[]? WallPast;   // per touching point: how far the shaft's skin stands past the round tube there (smoothed)
        public int[] Inner = [];    // the points on the surfaces where the two lips touch (they go onto the shaft)
        public float[] Theta = [];  // per inner point: its place round the shaft (radians; upper lip over the top)
        public float[] Behind = []; // per inner point: how far behind its own lip's front rim it is
        public int[] Free = [];     // the points that follow (lips and skin round them)
        public int[][] FreeNear = [];  // per free point: its free neighbours (index into Free)
        public int[][] InnerNear = []; // per free point: its inner neighbours (index into Inner)
        public float[] Degree = [];    // per free point: how many neighbours it has in all
        public float[] PoutWeight = [];// per point: how much it pushes forward with the lips
        public float[] CheekWeight = [];// per point: how much it fills out with the cheeks
        public bool[] Interior = [];   // per point: inside the mouth (hidden behind the lips: never pushed out)
        public int[] Band = [];        // the lips themselves: each rides round with its own lip's rim (keeps its fullness)
        public (int A, int B, float T)[] BandRim = []; // per band point: the two rim points (inner index) it sits between
        public int[] BandSide = [];    // per band point: +1 upper lip, -1 lower lip
        public int[][] BandNear = [];  // per free point: its band neighbours (index into Band)
        public Vector3[] Solved = [];  // per free point: last frame's move (the next frame's start)
        public float Open, Radius, Error;
    }

    private static string _baseStatus = "";
    private static long _nextStatus;

    private sealed class State
    {
        public required LiveMesh.Found Target;
        public required byte[] Original;
        public byte[] FileData = [];     // the whole face model file (for the bench export)
        public required byte[] Work;
        public required List<Mesh> Meshes;
        public required string[] Bones;
        public nint Address;
        public nint DrawObject;           // the character's draw object it was started on
        public nint Replacement;
        public object? LastFrame;
        public long LastTicks;
        public string File = "";
        public int ByteWidth;
        public bool Clean = true; // the buffer holds the model's own vertices
        public int SculptVersion = -1; // the mesh sculpt's edits last written while the lips are still
    }

    /// <summary>What the bone hook hands over each frame.</summary>
    public sealed class Frame
    {
        public required Matrix4x4[] Skinning;   // per bone slot: rest model space -> posed model space
        public required Vector3[] Shaft;        // the shaft's middle, base -> tip (model space)
        public required float[] Radius;         // its thickness there (model metres)
        public float Seal;                      // 0..1: how far lip points reach to close onto it
        public float Smooth = 0.6f;
        public float CornerForward = 0.003f;    // model metres the mouth's corners come forward along the shaft
        public float Suck;                      // model metres the lips are drawn forward round the shaft (suction, on the way out)
        public float Ease = 20f;                // how quickly (per second) the lips take up a new fit
        public float Margin;                    // model metres the lips sit off the shaft (hides small misfits in motion)
        public float Roll;                      // 0..1: the lips swell and curl outward round the shaft (fuller, rounder)
        public Vector3[]? SurfaceNormals;       // their normals (model space): the lips collide with them, like Climax's liquid
        public Vector3[]? Surface;              // the shaft's own skin near the mouth (model space): the lips stay outside it             // 0..1: how much the moved skin is relaxed (rounder, no pinches or spikes)
        public float Firmness = 0.7f;           // 0..1: how much the lip moves as a whole (holding its shape)
        public float Forward = 0.003f;          // how far the lips push out round the shaft (model metres)
        public float JawGap;                    // how far the jaw bone already drops the lower lip (model metres)
        public float OpenWidth = 1f, OpenHeight = 1f; // the opening against the shaft (1 = just round it)
        public float CheekPuff;                 // how far the cheeks fill out (model metres)
        public float Drag;                      // the lips pulled along the shaft by the stroke (+ = outward, model metres)
    }

    private static State? _state;
    private static volatile Frame? _frame;
    public static string Status = "";
    public static bool Running => _state != null;
    /// <summary>The mouth's opening map was made (the lips are shaped by it, not by the lip bones).</summary>
    public static bool HasShapes => _state is { } st && st.Meshes.Exists(m => m.Wrap != null);
    public static nint Owner => _state?.Address ?? 0;
    /// <summary>The face model file and draw object the live mesh is on (to notice a change of looks).</summary>
    public static string FaceFile => _state?.Target.File ?? "";
    public static nint DrawObject => _state?.DrawObject ?? 0;
    /// <summary>The bones the face model's lip points use (for the bone hook to read), or null.</summary>
    public static string[]? Bones => _state?.Bones;

    /// <summary>For the bench export: the face model (its game path and file) and the last frame handed over.</summary>
    public static (string File, byte[] Data)? FaceModel => _state is { } st ? (st.Target.File, st.FileData) : null;
    public static Frame? LastFrame => _frame ?? _state?.LastFrame as Frame;

    /// <summary>Called from the bone hook with this frame's matrices and shaft (null: nothing touching).</summary>
    public static void Hand(Frame? frame) => _frame = frame;

    // ---- Start / stop (UI thread)

    public static string Start(nint address, nint drawObject, Func<string, byte[]?> readFile)
    {
        Stop();
        var log = new List<string>();
        var found = LiveMesh.Probe(drawObject, log, IsFace);
        foreach(var target in NearestFirst(found.Where(f => f.IsVertex && IsFace(f.File)), readFile))
        {
            try
            {
                var state = Build(target, readFile);
                if(state == null)
                    continue;
                state.Address = address;
                state.DrawObject = drawObject;
                if(target.Desc.Usage == 1) // immutable: an identical writable buffer in its place
                {
                    state.Replacement = LiveMesh.Replace(target, state.Original);
                    if(state.Replacement == 0)
                        continue;
                }
                _state = state;
                _frame = null;
                var wrap = state.Meshes.FirstOrDefault(m => m.Wrap != null)?.Wrap;
                return Status = _baseStatus = $"Lips: live mesh on {state.Meshes.Sum(m => m.Points.Length)} points"
                    + (wrap != null ? $", lips found ({wrap.Inner.Length} touching points, {wrap.Half * 200f:0.0} cm across)." : ", couldn't find where the lips touch (fitting live instead).");
            }
            catch(Exception e)
            {
                Status = "Lips: " + e.Message;
            }
        }
        return Status = "Lips: couldn't find the face model's lips (the live mesh needs the face to be drawn).";
    }

    /// <summary>
    /// The face model's vertex buffers in the order to try them: its closest-up level of detail first (the one drawn
    /// near the camera). Each level has its own buffer; writing a far one shows nothing up close.
    /// </summary>
    /// <summary>
    /// Which of a model's levels of detail a vertex buffer of this size holds (-1: none). The game rounds a buffer up
    /// to whole 128 bytes, so a model whose block isn't (a modded one, written exactly) is matched that way too.
    /// </summary>
    internal static int LodOf(uint[] size, uint byteWidth)
    {
        int lod = Array.FindIndex(size, x => x == byteWidth);
        if(lod < 0)
            lod = Array.FindIndex(size, x => x > 0 && (x + 127) / 128 * 128 == byteWidth);
        return lod;
    }

    internal static List<LiveMesh.Found> NearestFirst(IEnumerable<LiveMesh.Found> found, Func<string, byte[]?> readFile)
    {
        var sizes = new Dictionary<string, uint[]>();
        int Lod(LiveMesh.Found f)
        {
            if(!sizes.TryGetValue(f.File, out var size))
            {
                try
                {
                    var data = readFile(f.File);
                    size = data == null ? [] : MdlRigger.Layout(data).Size;
                }
                catch
                {
                    size = [];
                }
                sizes[f.File] = size;
            }
            int lod = LodOf(size, f.Desc.ByteWidth);
            return lod < 0 ? 99 : lod;
        }
        return found.OrderBy(Lod).ToList();
    }

    public static void Stop()
    {
        var state = _state;
        _state = null;
        _frame = null;
        if(state == null)
            return;
        try
        {
            if(state.Replacement != 0)
                LiveMesh.Restore(state.Target, state.Replacement);
            else if(LiveMesh.StillHolds(state.Target, state.Target.Buffer))
                LiveMesh.Upload(state.Target.Buffer, state.Target.Desc, state.Original);
        }
        catch
        {
            // the model is gone already
        }
    }

    private static State? Build(LiveMesh.Found target, Func<string, byte[]?> readFile)
    {
        var data = readFile(target.File);
        if(data == null)
            return null;
        var (offset, size, layouts) = MdlRigger.Layout(data);
        int lod = LodOf(size, target.Desc.ByteWidth);
        if(lod < 0)
            return null;
        var original = data.AsSpan((int)offset[lod], (int)size[lod]).ToArray();
        if(original.Length < target.Desc.ByteWidth)
            Array.Resize(ref original, (int)target.Desc.ByteWidth); // (the game's buffer is rounded up)
        var skins = MdlRigger.Skin(data, lod);
        try
        {
            FaceMorphs.Prepare(target.File, data, lod);
        }
        catch
        {
            // (no morphs on this face)
        }
        var bones = new List<string>();
        int Slot(string name)
        {
            int i = bones.IndexOf(name);
            if(i >= 0)
                return i;
            bones.Add(name);
            return bones.Count - 1;
        }
        var meshes = new List<Mesh>();
        foreach(var layout in layouts.Where(l => l.Lod == lod))
        {
            var skin = skins.FirstOrDefault(s => s.Mesh == layout.Mesh);
            if(skin == null)
                continue;
            int count = layout.VertexCount;
            var lip = skin.Bones.Select(IsLipBone).ToArray();
            var upperBone = skin.Bones.Select(IsUpperLip).ToArray();
            var lowerBone = skin.Bones.Select(IsLowerLip).ToArray();
            var mouthInside = skin.Bones.Select(b => b.StartsWith("j_f_haguki", StringComparison.Ordinal) || b.StartsWith("j_f_bero", StringComparison.Ordinal)).ToArray();
            // Every vertex: where it is, and how much of it is lip / upper lip / lower lip / teeth and tongue.
            var pos = new Vector3[count];
            var lipW = new float[count];
            var upW = new float[count];
            var downW = new float[count];
            var insideW = new float[count];
            int valid = 0;
            for(int v = 0; v < count; v++)
            {
                int pa = layout.PositionAt + v * layout.PositionStride;
                if(pa + 12 > original.Length)
                    break;
                pos[v] = MdlRigger.ReadVector(original, pa, layout.PositionType);
                valid = v + 1;
                for(int k = 0; k < skin.Slots; k++)
                {
                    int slot = skin.Indices[v * 8 + k];
                    if(slot >= lip.Length)
                        continue;
                    float wk = skin.Weights[v * 8 + k];
                    if(lip[slot])
                        lipW[v] += wk;
                    if(upperBone[slot])
                        upW[v] += wk;
                    if(lowerBone[slot])
                        downW[v] += wk;
                    if(mouthInside[slot])
                        insideW[v] += wk;
                }
            }
            count = valid;
            // The triangles, and again with each shape key's replacement vertices in them (a face's chosen lips, nose,
            // cheeks are shape keys: the game draws those vertices instead, so they must be part of the mesh too).
            var t = WithShapes(skin.Triangles, data, lod, layout.Mesh);
            var keyOf = new (int, int, int)[count];
            var normalAt = new Dictionary<(int, int, int), Vector3>();
            for(int v = 0; v < count; v++)
                keyOf[v] = ((int)MathF.Round(pos[v].X * 20000f), (int)MathF.Round(pos[v].Y * 20000f), (int)MathF.Round(pos[v].Z * 20000f));
            for(int i = 0; i + 2 < t.Length; i += 3)
            {
                int a = t[i], b = t[i + 1], c = t[i + 2];
                if(a >= count || b >= count || c >= count)
                    continue;
                var face = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]);
                foreach(var v in new[] { a, b, c })
                    normalAt[keyOf[v]] = normalAt.GetValueOrDefault(keyOf[v]) + face;
            }
            Vector3 NormalOf(int vi)
            {
                var nv = normalAt.GetValueOrDefault(keyOf[vi]);
                return nv.LengthSquared() > 1e-20f ? Vector3.Normalize(nv) : Vector3.UnitZ;
            }
            int SideOf(int vi) => upW[vi] > downW[vi] + 0.05f ? 1 : downW[vi] > upW[vi] + 0.05f ? -1 : 0;

            // The mouth: the lips' middle, and the surfaces where the two lips touch (each facing the other lip).
            var centre = Vector3.Zero;
            int lips = 0;
            for(int v = 0; v < count; v++)
                if(upW[v] + downW[v] > 0.5f && insideW[v] < 0.5f)
                {
                    centre += pos[v];
                    lips++;
                }
            var inner = new bool[count];
            float half = 0f;
            int inners = 0;
            if(lips >= 10)
            {
                centre /= lips;
                for(int v = 0; v < count; v++)
                {
                    if(upW[v] + downW[v] <= 0.5f || insideW[v] >= 0.5f)
                        continue;
                    var nv = NormalOf(v);
                    int side = SideOf(v);
                    if(nv.Z < 0.45f && ((side > 0 && nv.Y < -0.5f) || (side < 0 && nv.Y > 0.5f)))
                    {
                        inner[v] = true;
                        inners++;
                        half = MathF.Max(half, MathF.Abs(pos[v].X - centre.X));
                    }
                }
            }
            bool wrap = inners >= 8 && half > 0.006f && half < 0.06f;
            // The area that moves with the lips: the lips and the skin round them (not the teeth or tongue); its
            // outer border stays where it is.
            float scale = wrap ? Math.Clamp(half / 0.023f, 0.6f, 1.8f) : 1f;
            var region = new bool[count];
            var collide = new bool[count];
            if(wrap)
                for(int v = 0; v < count; v++)
                {
                    var d = pos[v] - centre;
                    collide[v] = d.Length() < 0.09f * scale && d.Z > -0.1f * scale;
                }
            if(wrap)
                for(int v = 0; v < count; v++)
                {
                    var d = pos[v] - centre;
                    region[v] = insideW[v] < 0.5f && MathF.Abs(d.X) < 0.07f * scale && d.Y > -0.06f * scale && d.Y < 0.035f * scale
                                && d.Z > -0.07f * scale;
                }

            var points = new List<Point>();
            var members = new List<List<int>>();
            var pointOf = new int[count];
            Array.Fill(pointOf, -1);
            var byPosition = new Dictionary<(int, int, int), int>();
            var pointInner = new List<bool>();
            var pointRegion = new List<bool>();
            for(int v = 0; v < count; v++)
            {
                if(lipW[v] < 0.04f && !region[v] && !collide[v])
                    continue;
                int side = SideOf(v);
                // Upper or lower lip: where the lips meet, the two lips' vertices can be at the very same spot; they
                // must stay apart (they open different ways).
                var key = (keyOf[v].Item1 * 4 + side + 1, keyOf[v].Item2, keyOf[v].Item3);
                if(!byPosition.TryGetValue(key, out int g))
                {
                    g = points.Count;
                    byPosition[key] = g;
                    var b = new List<int>();
                    var wt = new List<float>();
                    for(int k = 0; k < skin.Slots; k++)
                    {
                        float wk = skin.Weights[v * 8 + k];
                        int slot = skin.Indices[v * 8 + k];
                        if(wk <= 0f || slot >= skin.Bones.Length)
                            continue;
                        b.Add(Slot(skin.Bones[slot]));
                        wt.Add(wk);
                    }
                    points.Add(new Point { Rest = pos[v], Bone = b.ToArray(), Weight = wt.ToArray(), Mask = Math.Min(1f, lipW[v] * 2.2f), Side = side });
                    members.Add(new List<int>());
                    pointInner.Add(false);
                    pointRegion.Add(false);
                }
                pointOf[v] = g;
                points[g].Inside = MathF.Max(points[g].Inside, Math.Clamp(insideW[v], 0f, 1f));
                members[g].Add(v);
                pointInner[g] |= inner[v];
                pointRegion[g] |= region[v];
            }
            if(points.Count < 12)
                continue;
            var links = new HashSet<(int, int)>();
            var tris = new List<int>();
            var normals = new Vector3[points.Count];
            var border = new bool[points.Count];
            for(int i = 0; i + 2 < t.Length; i += 3)
            {
                int va = t[i], vb = t[i + 1], vc = t[i + 2];
                if(va >= count || vb >= count || vc >= count)
                    continue;
                int a = pointOf[va], b = pointOf[vb], c = pointOf[vc];
                // A region point next to anything outside the region is on its border (held still).
                bool ra = a >= 0 && pointRegion[a], rb = b >= 0 && pointRegion[b], rc = c >= 0 && pointRegion[c];
                if(ra != rb || rb != rc)
                {
                    if(ra) border[a] = true;
                    if(rb) border[b] = true;
                    if(rc) border[c] = true;
                }
                foreach(var (x, y) in new[] { (a, b), (b, c), (c, a) })
                    if(x >= 0 && y >= 0 && x != y)
                        links.Add(x < y ? (x, y) : (y, x));
                if(a < 0 || b < 0 || c < 0 || a == b || b == c || a == c)
                    continue;
                tris.Add(a); tris.Add(b); tris.Add(c);
                var face = Vector3.Cross(points[b].Rest - points[a].Rest, points[c].Rest - points[a].Rest);
                normals[a] += face; normals[b] += face; normals[c] += face;
            }
            var near = points.Select(_ => new List<int>()).ToArray();
            foreach(var (x, y) in links)
            {
                near[x].Add(y);
                near[y].Add(x);
            }
            for(int g = 0; g < points.Count; g++)
            {
                points[g].Members = members[g].ToArray();
                points[g].Neighbours = near[g].ToArray();
                points[g].RestNormal = normals[g].LengthSquared() > 1e-20f ? Vector3.Normalize(normals[g]) : Vector3.UnitZ;
            }
            var built = new Mesh { Layout = layout, Points = points.ToArray(), Triangles = tris.ToArray() };
            if(wrap)
                built.Wrap = BuildWrap(built, centre, half, scale, pointInner, pointRegion, border);
            meshes.Add(built);
        }
        if(meshes.Count == 0)
            return null;
        return new State { Target = target, Original = original, Work = (byte[])original.Clone(), Meshes = meshes, Bones = bones.ToArray(), FileData = data, File = target.File, ByteWidth = (int)size[lod] };
    }

    private static ushort[] WithShapes(ushort[] triangles, byte[] data, int lod, int mesh)
    {
        List<(string Name, (int Index, int Vertex)[] Values)> shapes;
        try
        {
            shapes = MdlRigger.MeshShapes(data, lod, mesh);
        }
        catch
        {
            return triangles;
        }
        if(shapes.Count == 0)
            return triangles;
        var all = new List<ushort>(triangles);
        foreach(var (_, values) in shapes)
        {
            var swap = new Dictionary<int, int>();
            foreach(var (index, vertex) in values)
                swap[index] = vertex;
            var touched = new HashSet<int>();
            foreach(var index in swap.Keys)
                touched.Add(index / 3);
            foreach(int tri in touched)
            {
                if(tri * 3 + 2 >= triangles.Length)
                    continue;
                for(int k = 0; k < 3; k++)
                {
                    int at = tri * 3 + k;
                    all.Add((ushort)(swap.TryGetValue(at, out int v) ? v : triangles[at]));
                }
            }
        }
        return all.ToArray();
    }

    // ---- Every frame (render thread)

    public static void Update()
    {
        var state = _state;
        if(state == null)
            return;
        try
        {
            var buffer = state.Replacement != 0 ? state.Replacement : state.Target.Buffer;
            if(!LiveMesh.StillHolds(state.Target, buffer))
            {
                // Redrawn (new face, gear change...): let it go; Oral starts it again on the new model.
                _state = null;
                Status = "Lips: the face was redrawn; starting again...";
                return;
            }
            var frame = _frame;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            float dt = state.LastTicks == 0 ? 1f / 60f : Math.Clamp((float)((now - state.LastTicks) / (double)System.Diagnostics.Stopwatch.Frequency), 1f / 240f, 0.1f);
            state.LastTicks = now;
            if(frame == null)
            {
                // Nothing to fit to: ease back, then the model's own vertices once.
                if(!state.Clean)
                {
                    bool any = false;
                    foreach(var mesh in state.Meshes)
                        foreach(var p in mesh.Points)
                        {
                            p.Offset *= MathF.Max(0f, 1f - dt * 10f);
                            p.RestOffset *= MathF.Max(0f, 1f - dt * 10f);
                            any |= p.Offset.LengthSquared() > 1e-10f || p.RestOffset.LengthSquared() > 1e-10f;
                        }
                    if(!any)
                    {
                        foreach(var mesh in state.Meshes)
                            foreach(var p in mesh.Points)
                            {
                                p.Offset = Vector3.Zero;
                                p.RestOffset = Vector3.Zero;
                            }
                        WriteStill(state, buffer);
                        state.Clean = true;
                    }
                    else
                        Write(state, buffer, state.LastFrame as Frame);
                }
                else if(state.SculptVersion != (MeshSculpt.AppliesInOral(state.Address) ? MeshSculpt.Version : -1))
                    WriteStill(state, buffer);
                return;
            }
            if(ReferenceEquals(frame, state.LastFrame))
                return;
            state.LastFrame = frame;
            foreach(var mesh in state.Meshes)
            {
                if(mesh.Wrap != null)
                    FitWrap(mesh, frame, dt);
                else
                    Fit(mesh, frame, dt);
            }
            Write(state, buffer, frame);
            state.Clean = false;
        }
        catch(Exception e)
        {
            Status = "Lips: " + e.Message;
            Stop();
        }
    }

    // Where each lip point goes this frame: a cage fit (the way a lattice / shrinkwrap-with-offset rig does it by
    // hand). Round the shaft, in slices of angle, the lip's inner edge is found (its point nearest the shaft); the
    // move that puts that edge on the shaft's surface is worked out per slice, and every lip point in the slice
    // moves by it: the lip keeps its whole thickness (inner and outer edge go together) instead of being flattened
    // onto the surface, and the corners (where the mouth is wider) close in on their own. Faded out toward the
    // cheeks, chin and nose, and in front of / behind the lips.
    private const int Slices = 48;

    // ---- The lips wrapped onto the shaft

    /// <summary>
    /// Made once (rest pose: +Z out of the face, +Y up). The surfaces where the two lips touch when the mouth is
    /// closed are what will touch the shaft: each gets its place round it, the way a slit opens into a circle (across
    /// the mouth, corner to corner, becomes round the circle: the upper lip over the top, the lower lip under it,
    /// the corners at the sides). The rest of the lips and the skin round them (out to a border that stays put)
    /// follow by a smooth solve each frame: every point the average of its neighbours, so the lips keep their
    /// fullness and the skin stretches evenly instead of creasing.
    /// </summary>
    private static Wrap? BuildWrap(Mesh mesh, Vector3 centre, float half, float scale, List<bool> inner, List<bool> region, bool[] border)
    {
        var points = mesh.Points;
        int n = points.Length;
        var innerList = new List<int>();
        for(int g = 0; g < n; g++)
            if(inner[g] && region[g] && points[g].Side != 0)
                innerList.Add(g);
        if(innerList.Count < 8)
            return null;
        var w = new Wrap { Centre = centre, Half = half, Inner = innerList.ToArray() };
        w.Theta = new float[w.Inner.Length];
        w.Behind = new float[w.Inner.Length];
        // Each lip's front rim (the most forward touching point), across the mouth in bins: the rims all go on one
        // flat ring (from the side the mouth is a straight line across the shaft, not the face's curve).
        const int Bins = 10;
        var rim = new float[2, Bins];
        for(int s = 0; s < 2; s++)
            for(int b = 0; b < Bins; b++)
                rim[s, b] = float.NaN;
        int BinOf(float x) => Math.Clamp((int)((x - centre.X + half) / (2f * half) * Bins), 0, Bins - 1);
        float ringZ = float.MinValue;
        foreach(int g in w.Inner)
        {
            int s = points[g].Side > 0 ? 0 : 1, b = BinOf(points[g].Rest.X);
            float z = points[g].Rest.Z;
            rim[s, b] = float.IsNaN(rim[s, b]) ? z : MathF.Max(rim[s, b], z);
            ringZ = MathF.Max(ringZ, z);
        }
        w.RingZ = ringZ;
        for(int i = 0; i < w.Inner.Length; i++)
        {
            var p = points[w.Inner[i]];
            float x = Math.Clamp((p.Rest.X - centre.X) / (half * 1.05f), -1f, 1f);
            w.Theta[i] = MathF.Acos(x) * (p.Side > 0 ? 1f : -1f);
            float r = rim[p.Side > 0 ? 0 : 1, BinOf(p.Rest.X)];
            w.Behind[i] = float.IsNaN(r) ? 0f : p.Rest.Z - r;
        }
        // The points that follow: in the area, not on its border, not touching points.
        var innerIndex = new int[n];
        Array.Fill(innerIndex, -1);
        for(int i = 0; i < w.Inner.Length; i++)
            innerIndex[w.Inner[i]] = i;
        var freeIndex = new int[n];
        Array.Fill(freeIndex, -1);
        var free = new List<int>();
        for(int g = 0; g < n; g++)
            if(region[g] && !border[g] && innerIndex[g] < 0)
            {
                freeIndex[g] = free.Count;
                free.Add(g);
            }
        w.Free = free.ToArray();
        w.FreeNear = new int[free.Count][];
        w.InnerNear = new int[free.Count][];
        w.Degree = new float[free.Count];
        for(int i = 0; i < free.Count; i++)
        {
            var nb = points[free[i]].Neighbours;
            w.Degree[i] = nb.Length + 1e-4f;
            w.FreeNear[i] = nb.Where(o => freeIndex[o] >= 0).Select(o => freeIndex[o]).ToArray();
            w.InnerNear[i] = nb.Where(o => innerIndex[o] >= 0).Select(o => innerIndex[o]).ToArray();
        }
        w.Solved = new Vector3[free.Count];
        // The lips and the skin right round them push forward together (evenly, so the front stays flat).
        w.PoutWeight = new float[n];
        w.CheekWeight = new float[n];
        // Inside the mouth: behind the lips' front, facing in toward the mouth's middle. Inside the shaft there it
        // can't be seen (the shaft hides it); pushed out, it would show round the lips' rim as ragged bits.
        w.Interior = new bool[n];
        for(int g = 0; g < n; g++)
        {
            var p = points[g];
            var radial = new Vector3(p.Rest.X - centre.X, p.Rest.Y - centre.Y, 0f);
            if(radial.LengthSquared() < 1e-12f)
                continue;
            bool behind = p.Rest.Z < w.RingZ - 0.003f * scale;
            // (also anything behind the lips inside the mouth's own opening, whichever way it faces, and the teeth and
            // tongue: pushed out of the shaft as it moved, those came out round the lips as shards)
            float ex = (p.Rest.X - centre.X) / half, ey = (p.Rest.Y - centre.Y) / (half * 0.7f);
            // (but never the lips themselves or the skin of the corners: the lower lip and the corners sit a little
            // behind the upper lip on the face, and counted as "inside" they went into the shaft unchecked)
            float facing = Vector3.Dot(p.RestNormal, Vector3.Normalize(radial));
            w.Interior[g] = p.Inside >= 0.3f
                || (behind && p.Mask < 0.3f && (facing < -0.2f || (ex * ex + ey * ey < 0.8f && p.RestNormal.Z < 0.2f && facing < 0.3f)));
        }

        // The lip band: the lips themselves (mostly lip) carried round with their own lip's rim, interpolated between
        // the two nearest rim points: their offset from the rim turned with it (across the mouth -> along the ring,
        // up / down from the rim -> outward from the shaft, depth -> along the shaft), so each lip keeps its whole
        // thickness and shape round the shaft instead of being squeezed by the solve.
        var rims = new Dictionary<int, List<int>> { [1] = new(), [-1] = new() };
        foreach(int side in new[] { 1, -1 })
        {
            for(int b = 0; b < Bins; b++)
            {
                int bestI = -1;
                for(int i = 0; i < w.Inner.Length; i++)
                {
                    var p = points[w.Inner[i]];
                    if(p.Side != side || BinOf(p.Rest.X) != b)
                        continue;
                    if(bestI < 0 || p.Rest.Z > points[w.Inner[bestI]].Rest.Z)
                        bestI = i;
                }
                if(bestI >= 0)
                    rims[side].Add(bestI);
            }
            rims[side].Sort((a, b) => points[w.Inner[a]].Rest.X.CompareTo(points[w.Inner[b]].Rest.X));
        }
        var band = new List<int>();
        var bandRim = new List<(int, int, float)>();
        var bandSide = new List<int>();
        var isFree = new bool[n];
        foreach(int g in w.Free)
            isFree[g] = true;
        for(int g = 0; g < n; g++)
        {
            var p = points[g];
            if(!isFree[g] || p.Side == 0 || p.Mask < 0.9f)
                continue;
            var rs = rims[p.Side];
            if(rs.Count == 0)
                continue;
            int j = 1;
            while(j < rs.Count - 1 && points[w.Inner[rs[j]]].Rest.X < p.Rest.X)
                j++;
            int a = rs[Math.Max(0, j - 1)], c = rs[Math.Min(j, rs.Count - 1)];
            float xa = points[w.Inner[a]].Rest.X, xc = points[w.Inner[c]].Rest.X;
            float t = xc - xa > 1e-6f ? Math.Clamp((p.Rest.X - xa) / (xc - xa), 0f, 1f) : 0f;
            band.Add(g);
            bandRim.Add((a, c, t));
            bandSide.Add(p.Side);
        }
        w.Band = band.ToArray();
        w.BandRim = bandRim.ToArray();
        w.BandSide = bandSide.ToArray();
        if(w.Band.Length > 0)
        {
            // The band points are placed, not solved: the free points are the rest.
            var bandIndex = new int[n];
            Array.Fill(bandIndex, -1);
            for(int i = 0; i < w.Band.Length; i++)
                bandIndex[w.Band[i]] = i;
            var keep = w.Free.Where(g => bandIndex[g] < 0).ToArray();
            Array.Fill(freeIndex, -1);
            for(int i = 0; i < keep.Length; i++)
                freeIndex[keep[i]] = i;
            w.Free = keep;
            w.FreeNear = new int[keep.Length][];
            w.InnerNear = new int[keep.Length][];
            w.BandNear = new int[keep.Length][];
            w.Degree = new float[keep.Length];
            for(int i = 0; i < keep.Length; i++)
            {
                var nb = points[keep[i]].Neighbours;
                w.Degree[i] = nb.Length + 1e-4f;
                w.FreeNear[i] = nb.Where(o => freeIndex[o] >= 0).Select(o => freeIndex[o]).ToArray();
                w.InnerNear[i] = nb.Where(o => innerIndex[o] >= 0).Select(o => innerIndex[o]).ToArray();
                w.BandNear[i] = nb.Where(o => bandIndex[o] >= 0).Select(o => bandIndex[o]).ToArray();
            }
            w.Solved = new Vector3[keep.Length];
        }
        else
            w.BandNear = new int[w.Free.Length][].Select(_ => Array.Empty<int>()).ToArray();
        static float Bump(float x, float width) => MathF.Pow(Math.Clamp(1f - x * x / (width * width), 0f, 1f), 2f);
        for(int g = 0; g < n; g++)
        {
            if(!region[g] || border[g])
                continue;
            var d = points[g].Rest - centre;
            float rho = MathF.Sqrt(d.X * d.X + d.Y * d.Y * 2.56f) / scale;
            w.PoutWeight[g] = Math.Clamp(1f - (rho - 0.02f) / 0.025f, 0f, 1f) * Math.Clamp(points[g].Mask * 0.68f, 0f, 1f);
            // The cheeks: beside the mouth, a little below it (not the lips themselves).
            w.CheekWeight[g] = Bump(MathF.Abs(d.X) - 0.042f * scale, 0.022f * scale) * Bump(d.Y + 0.008f * scale, 0.028f * scale)
                               * (1f - Math.Clamp(points[g].Mask * 0.68f, 0f, 1f)) * (d.X < 0f ? -1f : 1f);
        }
        return w;
    }

    // Every frame: the touching points onto the shaft (round it, on one flat ring, as far as the shaft is in), the
    // rest by the smooth solve (a few steps from last frame's answer), pushed forward a little; in the rest space
    // (like a blend shape), eased in time.
    private static float _offMost, _tipMost = -1f, _bigMost;
    private static string _bigNote = "";
    [ThreadStatic] private static List<float>? _wrapNearT;
    private static List<float> _wrapNear => _wrapNearT ??= new List<float>();

    private static void FitWrap(Mesh mesh, Frame frame, float dt)
    {
        var points = mesh.Points;
        var w = mesh.Wrap!;
        int n = points.Length, m = w.Inner.Length;
        var posed = new Vector3[m];
        var toRest = new Matrix4x4[m];
        var average = new Matrix4x4();
        var mouth = Vector3.Zero;
        for(int i = 0; i < m; i++)
        {
            posed[i] = Skin(points[w.Inner[i]], frame.Skinning, out var b);
            average += b;
            mouth += posed[i];
            b.M41 = b.M42 = b.M43 = 0f;
            b.M44 = 1f;
            toRest[i] = Matrix4x4.Invert(b, out var inv) ? inv : Matrix4x4.Identity;
        }
        average *= 1f / m;
        mouth /= m;
        float open = 0f, radius = 0f, scale = 1f;
        var axisOut = Vector3.UnitZ;
        var core = mouth;
        if(frame.Shaft.Length >= 2 && Closest(frame.Shaft, frame.Radius, mouth, out core, out radius, out var along))
        {
            axisOut = -along; // out of the mouth, toward the base
            scale = MathF.Max(1e-3f, Vector3.TransformNormal(Vector3.UnitX, average).Length());
            float tipIn = -Vector3.Dot(frame.Shaft[^1] - mouth, axisOut);
            float inside = Math.Clamp(tipIn / 0.008f, 0f, 1f);
            float off = Vector3.Distance(mouth, core);
            _offMost = MathF.Max(_offMost, off / scale);
            _tipMost = MathF.Max(_tipMost, -tipIn / scale);
            float near = Math.Clamp(1f - (off - w.Half * scale) / (w.Half * scale), 0f, 1f);
            open = inside * near * Math.Clamp(radius / 0.006f, 0f, 1f);
        }
        float seal = Math.Clamp(frame.Seal, 0f, 1f);
        // Round the shaft: "side" is the face's own left-right, "up" square to it and the shaft.
        var sideRef = Vector3.TransformNormal(Vector3.UnitX, average);
        var ring = Vector3.Transform(new Vector3(w.Centre.X, w.Centre.Y, w.RingZ), average);
        float ringAlong = Vector3.Dot(ring - core, axisOut);
        var moveInner = new Vector3[m];
        // (each touching point's target and its frame round the shaft: the lip band rides on these)
        var target = new Vector3[m];
        var radialAt = new Vector3[m];
        var tangentAt = new Vector3[m];
        var axisAt = new Vector3[m];
        var upAt = new Vector3[m];
        float err = 0f;
        if(open > 0f)
            for(int i = 0; i < m; i++)
            {
                // (tucked a little way into the mouth, behind the outer lip: the lip's outside touches the shaft at the
                // front and the inside of the lip runs on along the shaft out of sight, never in it)
                // (the face's own stagger between the lips only half kept: the ring round the shaft stays square to it, a
                // straight O, not slanted with the upper lip ahead of the lower)
                // (the corners brought forward a little, toward the base: from the side the mouth is more even, not
                // sunk in at the corners behind the lips' middles)
                float cornerness = MathF.Pow(MathF.Abs(MathF.Cos(w.Theta[i])), 3f);
                float at = ringAlong + w.Behind[i] * 0.5f * scale - 0.0012f * scale + frame.Drag + frame.Suck
                    + frame.CornerForward * cornerness * scale;
                if(!Closest(frame.Shaft, frame.Radius, core + axisOut * at, out var c, out float r, out var a))
                    continue;
                var outward = -a;
                var side = sideRef - outward * Vector3.Dot(sideRef, outward);
                side = side.LengthSquared() > 1e-10f ? Vector3.Normalize(side) : Vector3.UnitX;
                var up = Vector3.Cross(outward, side);
                // On the shaft's surface (a hair inside it with Lip seal: sealed, no gap), at its own depth on the ring.
                var radial = MathF.Cos(w.Theta[i]) * frame.OpenWidth * side + MathF.Sin(w.Theta[i]) * frame.OpenHeight * up;
                // The touching surfaces (the inside of the lips) a hair inside the shaft's surface: hidden by it, so the
                // lips' outsides meet the shaft in a clean line. On the surface exactly, the inside of the lips showed
                // round the shaft in shards whenever the drawn shaft was a mm off the fit (in motion).
                float sink = -0.0003f * scale; // (a hair outside the surface)
                target[i] = c + radial * (r - sink + frame.Margin * scale);
                radialAt[i] = Vector3.Normalize(radial);
                upAt[i] = up;
                // Shrinkwrap onto the shaft's real skin (its own mesh, not a round tube): out to the furthest skin point
                // in this direction near this depth, plus a hair, so the lip lies on it and never cuts into it.
                if(frame.Surface is { Length: > 0 } surf)
                {
                    // (a high share of the skin points in this direction, not the single furthest: one stray point
                    // must not lift the lip off into a flap; and never more than a few mm past the round tube)
                    var dirOut = radialAt[i];
                    // (as an amount past the round tube, remembered per point: kept when no skin vertex is in reach this
                    // frame and changed gently, so the lip doesn't jump between the tube and the skin)
                    if(w.WallPast == null || w.WallPast.Length != m)
                    {
                        w.WallPast = new float[m];
                        Array.Fill(w.WallPast, float.NaN);
                    }
                    float soft = SoftWall(surf, c, a, dirOut, r);
                    float tubeOut = Vector3.Dot(target[i] - c, dirOut);
                    if(float.IsFinite(soft))
                    {
                        float past = Math.Clamp(soft - tubeOut, -0.03f * r, 0.12f * r);
                        w.WallPast[i] = float.IsFinite(w.WallPast[i]) ? w.WallPast[i] + (past - w.WallPast[i]) * 0.12f : past;
                    }
                    if(float.IsFinite(w.WallPast[i]))
                    {
                        float most = tubeOut + w.WallPast[i];
                        float nowOut = Vector3.Dot(target[i] - c, dirOut);
                        float wantOut = MathF.Min(most - sink, nowOut + r * 0.6f);
                        if(wantOut > nowOut)
                            target[i] += dirOut * (wantOut - nowOut);
                    }
                }
                // (along the ring the way "across the mouth" goes: to the face's right on both lips)
                tangentAt[i] = (w.Theta[i] >= 0f ? 1f : -1f) * (MathF.Sin(w.Theta[i]) * side - MathF.Cos(w.Theta[i]) * up);
                axisAt[i] = outward;
                var to = posed[i] + (target[i] - posed[i]) * open;
                moveInner[i] = Vector3.TransformNormal(to - posed[i], toRest[i]);
                err += MathF.Abs(Vector3.Distance(posed[i], c) - r) / m;
            }
        // The lip band: each lip point rides round on its rim (between the two nearest rim points), its offset from
        // the rim turned with it.
        var moveBand = new Vector3[w.Band.Length];
        if(open > 0f)
            for(int k = 0; k < w.Band.Length; k++)
            {
                int g = w.Band[k];
                var (ia, ib, t) = w.BandRim[k];
                var restAnchor = Vector3.Lerp(points[w.Inner[ia]].Rest, points[w.Inner[ib]].Rest, t);
                var anchor = Vector3.Lerp(target[ia], target[ib], t);
                var rad = Vector3.Lerp(radialAt[ia], radialAt[ib], t);
                var tan = Vector3.Lerp(tangentAt[ia], tangentAt[ib], t);
                var ax = Vector3.Lerp(axisAt[ia], axisAt[ib], t);
                if(rad.LengthSquared() < 1e-10f || tan.LengthSquared() < 1e-10f || ax.LengthSquared() < 1e-10f)
                    continue;
                rad = Vector3.Normalize(rad);
                tan = Vector3.Normalize(tan);
                ax = Vector3.Normalize(ax);
                var o = points[g].Rest - restAnchor;
                // (the lip's height off its rim goes out from the shaft at the top and bottom, but stays up and down at
                // the corners: turned out sideways there, with a thick shaft, the lip above a corner stuck out as a wing)
                var radOut = rad;
                var faceUp = Vector3.Lerp(upAt[ia], upAt[ib], t);
                if(faceUp.LengthSquared() > 1e-10f)
                {
                    faceUp = Vector3.Normalize(faceUp) * w.BandSide[k];
                    float topness = MathF.Abs(Vector3.Dot(rad, faceUp));
                    var heightDir = Vector3.Lerp(faceUp, rad, topness);
                    if(heightDir.LengthSquared() > 1e-10f)
                        rad = Vector3.Normalize(heightDir);
                }
                // (the lip curled forward round the shaft as well as out from it: part of its height off the rim goes
                // along the shaft, so the lips stand round it as a short tube — a round O, like lips sealed on it — not
                // flat out in the face's plane)
                // (the lower lip more: hanging out from the shaft as a flange it showed its inside, dark, under the shaft)
                float curl = (w.BandSide[k] < 0 ? 0.6f : 0.3f) * Math.Clamp(frame.Roll, 0f, 1.5f) * Math.Clamp(points[g].Mask, 0f, 1f);
                float height = o.Y * w.BandSide[k];
                // (and pressed toward the shaft near the rim: the lip squeezed on it, a tight ring, rather than standing
                // off with its inside showing between the rim and the lip's outside)
                float nearRim = Math.Clamp(o.Length() / 0.006f, 0f, 1f);
                float hugMin = w.BandSide[k] < 0 ? 0.3f : 0.55f;
                float hug = hugMin + (1f - hugMin) * nearRim * nearRim * (3f - 2f * nearRim);
                var goal = anchor + (tan * o.X + rad * (height * (1f - curl) * hug) + ax * (o.Z + MathF.Abs(height) * curl)) * scale;
                // Lip roll: the lip near the shaft swells out from it and curls outward (towards the base), most at the
                // rim and fading over the lip's width, so the lip looks full and round instead of pressed flat.
                if(frame.Roll > 0f)
                {
                    float fromRim = o.Length();
                    float near = MathF.Exp(-fromRim / 0.005f);
                    float roll = Math.Clamp(frame.Roll, 0f, 1.5f);
                    goal += (radOut * (0.0022f * roll * near) + ax * (0.003f * roll * near * MathF.Min(1f, fromRim / 0.0015f))) * scale;
                }
                var cur = SkinAt(points[g], points[g].Rest, frame.Skinning, out var bm);
                bm.M41 = bm.M42 = bm.M43 = 0f;
                bm.M44 = 1f;
                if(!Matrix4x4.Invert(bm, out var inv))
                    continue;
                moveBand[k] = Vector3.TransformNormal((goal - cur) * open, inv);
            }

        // The smooth solve (conjugate gradients on the mesh's own neighbour average), from last frame's answer.
        int f = w.Free.Length;
        var x = w.Solved;
        var rhs = new Vector3[f];
        for(int i = 0; i < f; i++)
        {
            foreach(int k in w.InnerNear[i])
                rhs[i] += moveInner[k];
            foreach(int k in w.BandNear[i])
                rhs[i] += moveBand[k];
        }
        Vector3 Apply(Vector3[] v, int i)
        {
            var sum = v[i] * w.Degree[i];
            foreach(int o in w.FreeNear[i])
                sum -= v[o];
            return sum;
        }
        var res = new Vector3[f];
        var dir = new Vector3[f];
        var ad = new Vector3[f];
        var rr = Vector3.Zero;
        for(int i = 0; i < f; i++)
        {
            res[i] = rhs[i] - Apply(x, i);
            dir[i] = res[i];
            rr += res[i] * res[i];
        }
        for(int iteration = 0; iteration < 60 && MathF.Max(rr.X, MathF.Max(rr.Y, rr.Z)) > 1e-14f; iteration++)
        {
            var dAd = Vector3.Zero;
            for(int i = 0; i < f; i++)
            {
                ad[i] = Apply(dir, i);
                dAd += dir[i] * ad[i];
            }
            var alpha = new Vector3(dAd.X > 1e-20f ? rr.X / dAd.X : 0f, dAd.Y > 1e-20f ? rr.Y / dAd.Y : 0f, dAd.Z > 1e-20f ? rr.Z / dAd.Z : 0f);
            var next = Vector3.Zero;
            for(int i = 0; i < f; i++)
            {
                x[i] += alpha * dir[i];
                res[i] -= alpha * ad[i];
                next += res[i] * res[i];
            }
            var beta = new Vector3(rr.X > 1e-30f ? next.X / rr.X : 0f, rr.Y > 1e-30f ? next.Y / rr.Y : 0f, rr.Z > 1e-30f ? next.Z / rr.Z : 0f);
            for(int i = 0; i < f; i++)
                dir[i] = res[i] + beta * dir[i];
            rr = next;
        }
        var want = new Vector3[n];
        for(int i = 0; i < m; i++)
            want[w.Inner[i]] = moveInner[i];
        for(int i = 0; i < f; i++)
            want[w.Free[i]] = MathUtil.IsFinite(x[i]) ? x[i] : Vector3.Zero;
        for(int k = 0; k < w.Band.Length; k++)
            want[w.Band[k]] = MathUtil.IsFinite(moveBand[k]) ? moveBand[k] : Vector3.Zero;
        for(int i = 0; i < f; i++)
            if(!MathUtil.IsFinite(x[i]))
                x[i] = Vector3.Zero;
        // Pushed forward with the lips; cheeks filled out.
        float pout = (frame.Forward + frame.Suck * 0.8f) * 1.6f * open;
        for(int g = 0; g < n; g++)
        {
            float cheek = frame.CheekPuff * open * w.CheekWeight[g];
            want[g] += new Vector3(cheek, 0f, pout * w.PoutWeight[g] + 0.4f * MathF.Abs(cheek));
        }
        // Teeth and tongue never show: wherever the shaft is in the mouth they're drawn in to inside it (hidden by it),
        // and never further out than just behind the lips. (Fading in with the mouth's opening.)
        var tucked = new bool[n];
        if(open > 0f && frame.Shaft.Length >= 2)
        {
            var tip = frame.Shaft[^1];
            var tipDir = frame.Shaft[^1] - frame.Shaft[^2];
            tipDir = tipDir.LengthSquared() > 1e-12f ? Vector3.Normalize(tipDir) : -axisOut;
            for(int g = 0; g < n; g++)
            {
                var p = points[g];
                if(p.Inside < 0.5f)
                    continue;
                var at = SkinAt(p, p.Rest + want[g], frame.Skinning, out var b);
                if(!Closest(frame.Shaft, frame.Radius, at, out var c, out float r, out var a))
                    continue;
                var goal = at;
                // (behind the lips: the ring is at "ringAlong" along axisOut from the mouth's core)
                float alongOut = Vector3.Dot(goal - core, axisOut);
                float most = ringAlong - 0.004f * scale;
                if(alongOut > most)
                    goal -= axisOut * (alongOut - most);
                if(Vector3.Dot(goal - tip, tipDir) < -0.002f * scale)
                {
                    Closest(frame.Shaft, frame.Radius, goal, out c, out r, out a);
                    var v = goal - c;
                    var across = v - a * Vector3.Dot(v, a);
                    // (only the front teeth, the ones that could show between the lips: the back ones stay where they
                    // are, behind the cheeks; drawn all the way in they pulled long shards across the mouth)
                    float len = across.Length(), keep = r * 0.8f, reach = r * 1.8f;
                    if(len > keep && len < reach)
                        goal -= across * ((1f - keep / len) * Math.Clamp((reach - len) / (reach - r * 1.3f), 0f, 1f));
                }
                b.M41 = b.M42 = b.M43 = 0f;
                b.M44 = 1f;
                if(!Matrix4x4.Invert(b, out var inv))
                    continue;
                var add = Vector3.TransformNormal((goal - at) * open * Math.Clamp((p.Inside - 0.5f) * 4f, 0f, 1f), inv);
                if(MathUtil.IsFinite(add) && add.LengthSquared() < 0.04f * 0.04f)
                {
                    want[g] += add;
                    tucked[g] = true;
                }
            }
        }
        // No clipping: anything of the face (nose, chin, cheeks, the inside of the mouth) that would end up inside the
        // shaft is pushed out onto its surface, and the push spread a little onto its neighbours (a smooth dent or
        // bulge, no spikes). Twice, as a push can move a neighbour in.
        if(open > 0f && frame.Shaft.Length >= 2)
        {
            var isInner = new bool[n];
            foreach(int g in w.Inner)
                isInner[g] = true;
            var push = new Vector3[n];
            var hit = new bool[n];
            for(int round = 0; round < 2; round++)
            {
                Array.Clear(push);
                Array.Clear(hit);
                bool anyHit = false;
                for(int g = 0; g < n; g++)
                {
                    if(isInner[g] || w.Interior[g] || tucked[g])
                        continue;
                    var p = points[g];
                    var at = SkinAt(p, p.Rest + want[g], frame.Skinning, out var b);
                    if(!Closest(frame.Shaft, frame.Radius, at, out var c, out float r, out _))
                        continue;
                    var away = at - c;
                    // (just inside the surface, like the lips' own edge: no step between them)
                    float dist = away.Length(), limit = r * 0.985f;
                    if(dist >= limit)
                        continue;
                    var outward = dist > 1e-6f ? away / dist : axisOut;
                    b.M41 = b.M42 = b.M43 = 0f;
                    b.M44 = 1f;
                    if(!Matrix4x4.Invert(b, out var inv))
                        continue;
                    push[g] = Vector3.TransformNormal(outward * (limit - dist), inv);
                    hit[g] = anyHit = true;
                }
                if(!anyHit)
                    break;
                var spread = new Vector3[n];
                for(int pass = 0; pass < 3; pass++)
                {
                    Array.Copy(push, spread, n);
                    for(int g = 0; g < n; g++)
                    {
                        if(hit[g] || isInner[g] || w.Interior[g] || tucked[g])
                            continue;
                        var nb = points[g].Neighbours;
                        if(nb.Length == 0)
                            continue;
                        var mean = Vector3.Zero;
                        foreach(int o in nb)
                            mean += push[o];
                        mean *= 0.6f / nb.Length;
                        if(mean.LengthSquared() > push[g].LengthSquared())
                            spread[g] = mean;
                    }
                    (push, spread) = (spread, push);
                }
                for(int g = 0; g < n; g++)
                    if(MathUtil.IsFinite(push[g]) && push[g].LengthSquared() < 0.04f * 0.04f)
                        want[g] += push[g];
            }
        }
        float ease = MathF.Min(1f, dt * MathF.Max(1f, frame.Ease));
        for(int g = 0; g < n; g++)
        {
            var o = points[g].RestOffset + (want[g] - points[g].RestOffset) * ease;
            points[g].RestOffset = MathUtil.IsFinite(o) && o.LengthSquared() < 0.05f * 0.05f ? o : Vector3.Zero;
            points[g].Offset = Vector3.Zero;
        }
        // (what moved furthest, for the status: where the ragged bits come from)
        for(int g = 0; g < n; g++)
        {
            float len = points[g].RestOffset.Length();
            if(len > _bigMost)
            {
                _bigMost = len;
                var d = points[g].Rest - w.Centre;
                string kind = Array.IndexOf(w.Inner, g) >= 0 ? "touching" : Array.IndexOf(w.Band, g) >= 0 ? "lip band" : w.Interior[g] ? "inside" : "free";
                _bigNote = $"{len * 1000f:0.0} mm, {kind}, lip {points[g].Mask:0.00}, teeth {points[g].Inside:0.00}, at {d.X * 1000f:0} {d.Y * 1000f:0} {d.Z * 1000f:0} mm from the mouth";
            }
        }
        w.Open = open;
        w.Radius = radius / scale;
        w.Error = err;
        long now = Environment.TickCount64;
        if(now >= _nextStatus)
        {
            _nextStatus = now + 400;
            Status = _baseStatus + (open > 0.05f
                ? $" Now: shaft {w.Radius * 200f:0.0} cm thick, opened {open * 100f:0}%, mouth off the shaft up to {_offMost * 1000f:0.0} mm, tip in {-_tipMost * 1000f:0} mm at least; moved most: {_bigNote}; kept out of the shaft: {LastPushed} points ({LastPushedUpper} upper lip, {LastPushedLower} lower lip); {GapNote}; {LastNote}; chin brought down {ChinDrop * 1000f:0.0} mm; {Jitter}."
                : " Now: closed (no shaft in the mouth).");
            _offMost = 0f; _tipMost = -1f; _bigMost = 0f;
        }
    }

    private static void Fit(Mesh mesh, Frame frame, float dt)
    {
        var points = mesh.Points;
        int n = points.Length;
        if(n == 0 || frame.Shaft.Length < 2)
            return;
        var posed = new Vector3[n];
        var core = new Vector3[n];
        var dir = new Vector3[n];
        var gap = new float[n];  // how far the point is outside the shaft's surface (negative: inside it)
        var valid = new bool[n];
        const float Margin = 0.0008f;
        // The mouth's middle (by how much of each point is lip), and the shaft there.
        var centre = Vector3.Zero;
        float weight = 0f;
        for(int g = 0; g < n; g++)
        {
            posed[g] = Skin(points[g], frame.Skinning, out _);
            centre += posed[g] * points[g].Mask;
            weight += points[g].Mask;
        }
        if(weight <= 0f)
            return;
        centre /= weight;
        if(!Closest(frame.Shaft, frame.Radius, centre, out var middle, out _, out var axis))
            return;
        // Angles round the shaft: from a fixed "up" across it.
        var u = Vector3.UnitY - axis * Vector3.Dot(Vector3.UnitY, axis);
        if(u.LengthSquared() < 1e-6f)
            u = Vector3.UnitX - axis * Vector3.Dot(Vector3.UnitX, axis);
        u = Vector3.Normalize(u);
        var v = Vector3.Cross(axis, u);

        float near = 0.004f + 0.02f * Math.Clamp(frame.Seal, 0f, 1f); // how far an inner edge may be pulled in
        var inner = new float[Slices];
        Array.Fill(inner, float.NaN);
        var slice = new float[n];
        var along = new float[n];
        for(int g = 0; g < n; g++)
        {
            if(!Closest(frame.Shaft, frame.Radius, posed[g], out var c, out float radius, out _))
                continue;
            var away = posed[g] - c;
            float dist = away.Length();
            if(dist < 1e-6f)
                continue;
            core[g] = c;
            dir[g] = away / dist;
            gap[g] = dist - (radius + Margin);
            valid[g] = true;
            var fromMiddle = posed[g] - middle;
            along[g] = Vector3.Dot(fromMiddle, axis);
            float angle = MathF.Atan2(Vector3.Dot(fromMiddle, v), Vector3.Dot(fromMiddle, u));
            slice[g] = (angle / (MathF.PI * 2f) + 1f) % 1f * Slices;
            // The inner edge: the lip's own points (mostly lip), near the lips' plane.
            if(points[g].Mask > 0.5f && MathF.Abs(along[g]) < 0.015f)
            {
                int s = (int)slice[g] % Slices;
                if(float.IsNaN(inner[s]) || gap[g] < inner[s])
                    inner[s] = gap[g];
            }
        }
        // Slices with no lip point: from their neighbours (round the circle).
        bool any = false;
        foreach(var x in inner)
            any |= !float.IsNaN(x);
        if(!any)
            return;
        for(int pass = 0; pass < Slices; pass++)
        {
            bool filled = true;
            for(int s = 0; s < Slices; s++)
            {
                if(!float.IsNaN(inner[s]))
                    continue;
                float a = inner[(s + Slices - 1) % Slices], b = inner[(s + 1) % Slices];
                if(!float.IsNaN(a) || !float.IsNaN(b))
                    inner[s] = float.IsNaN(a) ? b : float.IsNaN(b) ? a : (a + b) * 0.5f;
                else
                    filled = false;
            }
            if(filled)
                break;
        }
        // Each slice's move: its inner edge onto the surface (in, where there's a gap, as far as the seal reaches;
        // out, where the shaft would go through the lip). Smoothed round the circle so there are no steps.
        var move = new float[Slices];
        for(int s = 0; s < Slices; s++)
        {
            float g0 = inner[s];
            move[s] = g0 < 0f ? -g0 : g0 <= near ? -g0 : -near * (1f - Math.Clamp((g0 - near) / 0.02f, 0f, 1f));
        }
        var smooth = new float[Slices];
        for(int pass = 0; pass < 2; pass++)
        {
            for(int s = 0; s < Slices; s++)
                smooth[s] = move[(s + Slices - 1) % Slices] * 0.25f + move[s] * 0.5f + move[(s + 1) % Slices] * 0.25f;
            (move, smooth) = (smooth, move);
        }
        // Every point by its slice's move (blended between slices), faded by how much of it is lip and how far it is
        // from the lips' plane; never left inside the shaft.
        var want = new Vector3[n];
        for(int g = 0; g < n; g++)
        {
            if(!valid[g])
                continue;
            float at = slice[g] - 0.5f;
            int s0 = ((int)MathF.Floor(at) % Slices + Slices) % Slices, s1 = (s0 + 1) % Slices;
            float t = at - MathF.Floor(at);
            float m = move[s0] + (move[s1] - move[s0]) * t;
            float lip = Math.Clamp(points[g].Mask, 0f, 1f);
            lip = lip * lip * (3f - 2f * lip);
            float plane = Math.Clamp(1f - (MathF.Abs(along[g]) - 0.012f) / 0.015f, 0f, 1f);
            float d = m * lip * plane;
            if(gap[g] + d < 0f)
                d = -gap[g]; // out onto the surface, at least
            want[g] = dir[g] * d;
        }
        float ease = MathF.Min(1f, dt * 25f);
        for(int g = 0; g < n; g++)
        {
            var o = points[g].Offset + (want[g] - points[g].Offset) * ease;
            points[g].Offset = MathUtil.IsFinite(o) && o.LengthSquared() < 0.03f * 0.03f ? o : Vector3.Zero;
        }
    }

    private static Vector3 Skin(Point p, Matrix4x4[] m, out Matrix4x4 blended) => SkinAt(p, p.Rest, m, out blended);

    private static Vector3 SkinAt(Point p, Vector3 rest, Matrix4x4[] m, out Matrix4x4 blended)
    {
        var q = Vector3.Zero;
        float total = 0f;
        blended = default;
        for(int b = 0; b < p.Bone.Length; b++)
        {
            if(p.Bone[b] >= m.Length)
                continue;
            q += Vector3.Transform(rest, m[p.Bone[b]]) * p.Weight[b];
            blended += m[p.Bone[b]] * p.Weight[b];
            total += p.Weight[b];
        }
        if(total <= 0f)
        {
            blended = Matrix4x4.Identity;
            return rest;
        }
        blended *= 1f / total;
        return q / total;
    }

    // The nearest point on the shaft's middle line, its thickness there and the line's direction there.
    private static bool Closest(Vector3[] line, float[] radius, Vector3 x, out Vector3 core, out float r, out Vector3 along)
    {
        core = default;
        r = 0f;
        along = Vector3.UnitZ;
        float best = float.MaxValue;
        for(int i = 1; i < line.Length; i++)
        {
            var a = line[i - 1];
            var d = line[i] - a;
            float len2 = d.LengthSquared();
            float t = len2 > 1e-12f ? Math.Clamp(Vector3.Dot(x - a, d) / len2, 0f, 1f) : 0f;
            var c = a + d * t;
            float dist = Vector3.DistanceSquared(x, c);
            if(dist < best)
            {
                best = dist;
                core = c;
                r = radius[i - 1] + (radius[i] - radius[i - 1]) * t;
                if(len2 > 1e-12f)
                    along = d / MathF.Sqrt(len2);
            }
        }
        return best < float.MaxValue;
    }

    // The moved skin relaxed (like Blender's Corrective Smooth after a Shrinkwrap): first any point far out from its
    // neighbours (a spike or a pinch) is pulled back towards them, then a few passes of each moved point towards its
    // neighbours' average. The points touching the shaft move least, so the lips stay on it.
    private static void Relax(Point[] points, Vector3[] local, Wrap? wrap, float amount)
    {
        amount = Math.Clamp(amount, 0f, 1f);
        if(amount <= 0f)
            return;
        int n = points.Length;
        var touching = new bool[n];
        if(wrap != null)
            foreach(int g in wrap.Inner)
                touching[g] = true;
        var next = new Vector3[n];
        // Spikes and pinches: at most this far (model metres) from the neighbours' average.
        const float MostApart = 0.0025f;
        for(int g = 0; g < n; g++)
        {
            next[g] = local[g];
            var nb = points[g].Neighbours;
            if(nb.Length == 0 || local[g].LengthSquared() < 1e-12f)
                continue;
            var avg = Vector3.Zero;
            foreach(int k in nb)
                avg += local[k];
            avg /= nb.Length;
            var d = local[g] - avg;
            if(d.Length() > MostApart)
                next[g] = avg + Vector3.Normalize(d) * MostApart;
        }
        Array.Copy(next, local, n);
        // (only the skin the wrap moved is relaxed: spreading the move onto points it didn't touch crept out over the
        // face and flattened the nose)
        var wasMoved = new bool[n];
        for(int g = 0; g < n; g++)
            wasMoved[g] = local[g].LengthSquared() > 1e-12f && points[g].Mask > 0f;
        int passes = 1 + (int)MathF.Round(amount * 5f);
        for(int pass = 0; pass < passes; pass++)
        {
            for(int g = 0; g < n; g++)
            {
                next[g] = local[g];
                var nb = points[g].Neighbours;
                if(nb.Length == 0 || !wasMoved[g])
                    continue;
                if(touching[g])
                    continue; // (the lips on the shaft stay on it: relaxing a ring pulls it in, into the shaft)
                // Settled back toward the face's own shape (the moved lip skin keeps a share of its move, the more
                // the smoother): carried whole, the lips stood out round the shaft as a long funnel. Whatever this
                // leaves inside the shaft is put back on its surface afterwards (Write).
                // (only the move forward, along the face: the opening itself, the lower lip down round the shaft, is
                // kept whole; settled too, the lower lip was pulled back up into the middle of the shaft)
                // (the lips themselves keep most of their forward move, so they stay full and pouted round the shaft;
                // settled as much as the skin round them, the upper lip lay flat and slanted into the mouth)
                float w = 0.6f * amount * (1f - 0.8f * Math.Clamp(points[g].Mask, 0f, 1f));
                next[g] = new Vector3(local[g].X, local[g].Y, local[g].Z * (1f - w));
            }
            Array.Copy(next, local, n);
        }
    }

    // The lips (not the inside of the mouth) never left inside the shaft after settling: put back on its surface.
    private static void KeepOutOfShaft(Point[] points, Vector3[] local, Wrap? wrap, Frame frame)
    {
        if(wrap == null || wrap.Open <= 0.05f || frame.Shaft.Length < 2)
            return;
        var touching = new bool[points.Length];
        foreach(int g in wrap.Inner)
            touching[g] = true;
        // Pushed out, then lone spikes smoothed, then pushed out again (the smoothing can pull a point back in).
        PushOut(points, local, wrap, frame, touching);
        var next = (Vector3[])local.Clone();
        for(int g = 0; g < points.Length; g++)
        {
            var nb = points[g].Neighbours;
            if(touching[g] || nb.Length < 2 || points[g].Mask <= 0f || local[g].LengthSquared() < 1e-12f)
                continue;
            var avg = Vector3.Zero;
            foreach(int k in nb)
                avg += local[k];
            avg /= nb.Length;
            var d = local[g] - avg;
            const float MostApart = 0.0018f;
            if(d.Length() > MostApart)
                next[g] = avg + Vector3.Normalize(d) * MostApart;
        }
        Array.Copy(next, local, local.Length);
        PushOut(points, local, wrap, frame, touching, firstPass: false);
    }

    private static float wallGuess(float r) => r;

    // Stutter meter: each lip point's shape offset this frame against the straight line through its last two (the
    // second difference: 0 for a steady glide, a step shows as a spike), over the lip; the worst and the average over
    // the last half second, for the status line.
    private static void MeasureJitter(Mesh mesh, Vector3[] local)
    {
        int n = local.Length;
        if(mesh.Prev1 == null || mesh.Prev1.Length != n)
        {
            mesh.Prev1 = (Vector3[])local.Clone();
            mesh.Prev2 = (Vector3[])local.Clone();
            return;
        }
        float worst = 0f, total = 0f;
        int count = 0;
        for(int g = 0; g < n; g++)
        {
            if(mesh.Points[g].Mask < 0.5f)
                continue;
            float j = (local[g] - 2f * mesh.Prev1[g] + mesh.Prev2![g]).Length();
            if(j > worst && j > _jitWorst && mesh.Wrap is { } wj)
            {
                var d = mesh.Points[g].Rest - wj.Centre;
                bool inner = Array.IndexOf(wj.Inner, g) >= 0, band = Array.IndexOf(wj.Band, g) >= 0;
                _jitWho = $"{(inner ? "touching" : band ? "lip band" : "free")}, side {mesh.Points[g].Side}, at {d.X * 1000f:0} {d.Y * 1000f:0} {d.Z * 1000f:0} mm, offsets {mesh.Prev2[g].Y * 1000f:0.0} {mesh.Prev1[g].Y * 1000f:0.0} {local[g].Y * 1000f:0.0} (y)";
            }
            worst = MathF.Max(worst, j);
            total += j;
            count++;
        }
        (mesh.Prev2, mesh.Prev1) = (mesh.Prev1, mesh.Prev2!);
        Array.Copy(local, mesh.Prev1, n);
        if(count == 0)
            return;
        _jitWorst = MathF.Max(_jitWorst, worst);
        _jitSum += total / count;
        _jitFrames++;
        long now = Environment.TickCount64;
        if(now - _jitSince > 500)
        {
            Jitter = $"lip stutter (mm per frame², last 0.5 s): worst {_jitWorst * 1000f:0.00}, average {_jitSum / Math.Max(1, _jitFrames) * 1000f:0.000} over {_jitFrames} frames; worst point: {_jitWho}";
            _jitWorst = 0f; _jitSum = 0f; _jitFrames = 0; _jitSince = now;
        }
    }

    private static float _jitWorst, _jitSum;
    private static int _jitFrames;
    private static long _jitSince;
    public static string Jitter = "";
    private static string _jitWho = "";

    // How far out the shaft's own skin is from the middle at c, in direction dir (square to the shaft's line a): a
    // smooth blend of the skin vertices near there, weighted by how near they are along the shaft and round it and
    // leaning toward the furthest (a soft maximum). Smooth as the lips slide along: a hard window let 7 mm-apart
    // vertices pop in and out, and the lips stepped. NaN when there's no skin near.
    private static float SoftWall(Vector3[] surf, Vector3 c, Vector3 a, Vector3 dir, float r)
    {
        const float Along = 0.008f;   // m: weight falls off along the shaft (wide: the lips glide over veins, not into each)
        const float Round = 0.06f;    // 1 - cos: weight falls off round it (~20°)
        const float Lean = 1f / 0.004f;  // leaning toward the furthest only gently (a sharp soft maximum followed lone outlying vertices)
        double sum = 0, sumD = 0;
        float most = float.NegativeInfinity;
        // (first the furthest, so the soft maximum's exponent stays small)
        foreach(var q in surf)
        {
            var v = q - c;
            float ax = Vector3.Dot(v, a);
            if(MathF.Abs(ax) > 3f * Along)
                continue;
            var across = v - a * ax;
            float len = across.Length();
            if(len < 1e-5f || len > r * 1.45f)
                continue;
            float cos = Vector3.Dot(across, dir) / len;
            if(cos < 1f - 3f * Round)
                continue;
            most = MathF.Max(most, len * cos);
        }
        if(float.IsNegativeInfinity(most))
            return float.NaN;
        foreach(var q in surf)
        {
            var v = q - c;
            float ax = Vector3.Dot(v, a);
            if(MathF.Abs(ax) > 3f * Along)
                continue;
            var across = v - a * ax;
            float len = across.Length();
            if(len < 1e-5f || len > r * 1.45f)
                continue;
            float cos = Vector3.Dot(across, dir) / len;
            if(cos < 1f - 3f * Round)
                continue;
            float out_ = len * cos;
            double w = Math.Exp(-(ax / Along) * (ax / Along) - ((1f - cos) / Round) * ((1f - cos) / Round) + (out_ - most) * Lean);
            sum += w;
            sumD += w * out_;
        }
        return sum > 1e-12 ? (float)(sumD / sum) : float.NaN;
    }
    public static volatile float ChinDrop;
    public static int LastPushed, LastPushedLower, LastPushedUpper;
    public static string LastNote = "";
    public static string GapNote = "";
    private static int _watch = -1;
    private static float _watchBefore;
    private static string _watchWhy = "";
    public static readonly System.Collections.Concurrent.ConcurrentQueue<string> _watchLog = new();
    public static string WatchLog => string.Join(" | ", _watchLog);
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _trace = new();
    public static string Trace => string.Join(" ", _trace) + "\n  fit trace: " + string.Join(" ", _fitTrace);
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _fitTrace = new();
    /// <summary>Model metres the lower lip was pushed down out of the shaft (average over the lip), and when.</summary>
    public static volatile float LowerLipPush;
    public static long LowerLipPushAt;
    [ThreadStatic] private static List<float>? _pushNearT;

    // Every face point (but the inside of the mouth) out of the shaft, onto its own skin: in the point's direction
    // round the shaft, the skin's own distance from the middle there (its vertices near that spot, as Climax's liquid
    // reads them), and the point out to it if it's nearer the middle than that. Deep inside counts too (a point near
    // the middle is far from any skin vertex, and the nearest-vertex test let it be).
    private static void PushOut(Point[] points, Vector3[] local, Wrap wrap, Frame frame, bool[] touching, bool firstPass = true)
    {
        var near = _pushNearT ??= new List<float>();
        var surf = frame.Surface;
        int pushed = 0, lower = 0, upper = 0, skInterior = 0, skTeeth = 0, skTip = 0, skFar = 0;
        float gapUp = 0f, gapDown = 0f;
        int nUp = 0, nDown = 0;
        var pushArr = new Vector3[points.Length];
        var hitArr = new bool[points.Length];
        float mostLower = 0f, sumLower = 0f;
        const float Hair = 0.0004f;
        for(int g = 0; g < points.Length; g++)
        {
            var p = points[g];
            // (the lips' touching edge too: the underside of the shaft bulges past the round tube they're fitted to,
            // and the lower lip's edge was left inside it)
            bool lowLip = p.Side < 0 && p.Mask > 0.05f;
            if(p.Inside >= 0.3f) { if(lowLip) skTeeth++; continue; }
            // (inside the mouth is left inside the shaft, hidden by it, except at the corners: there the mouth's inside
            // stretched round a thick shaft comes to the surface beside it, and the shaft showed through as a dark wedge)
            bool cornerSide = MathF.Abs(p.Rest.X - wrap.Centre.X) > wrap.Half * 0.6f;
            if(wrap.Interior.Length > g && wrap.Interior[g] && !cornerSide) { if(lowLip) skInterior++; continue; }
            var at = SkinAt(p, p.Rest + local[g], frame.Skinning, out var b);
            if(!Closest(frame.Shaft, frame.Radius, at, out var c, out float r, out var a))
                continue;
            // (only round the shaft's side, not past its tip)
            if(Vector3.Dot(at - frame.Shaft[^1], frame.Shaft[^1] - frame.Shaft[^2]) > 0f) { if(lowLip) skTip++; continue; }
            var away = at - c;
            away -= a * Vector3.Dot(away, a);
            float dist = away.Length();
            if(dist > r * 1.7f) { if(lowLip) skFar++; continue; }
            var dir = dist > 1e-6f ? away / dist : Vector3.Normalize(Vector3.Cross(a, Vector3.UnitX));
            // (a lip point well inside goes out on its own lip's side: the lower lip down under the shaft, the upper
            // lip up over it; pushed out whichever way it happened to lie, the lower lip was stretched across the shaft)
            // (only toward the middle of the mouth: a corner point sent up or down through the shaft stuck out above or
            // below the corner as a wing; at the sides they go straight out)
            float middleness = 1f - Math.Clamp((MathF.Abs(p.Rest.X - wrap.Centre.X) / MathF.Max(1e-4f, wrap.Half) - 0.35f) / 0.4f, 0f, 1f);
            if(p.Side != 0 && middleness > 0f && dist < wallGuess(r) * 0.7f)
            {
                var faceUp = Vector3.TransformNormal(Vector3.UnitY, b);
                var side = faceUp - a * Vector3.Dot(faceUp, a);
                if(side.LengthSquared() > 1e-10f)
                {
                    side = Vector3.Normalize(side) * p.Side;
                    // (blended toward it the deeper the point is)
                    float deep = (1f - dist / (wallGuess(r) * 0.7f)) * middleness;
                    var blend = Vector3.Normalize(dir * (1f - deep) + side * deep);
                    if(Vector3.Dot(blend, side) > 0f)
                    {
                        dir = blend;
                        dist = MathF.Max(0f, Vector3.Dot(away, dir));
                    }
                }
            }
            // (how far the skin stands past the round tube here, remembered per point and changed gently)
            if(wrap.PushPast == null || wrap.PushPast.Length != points.Length)
            {
                wrap.PushPast = new float[points.Length];
                Array.Fill(wrap.PushPast, float.NaN);
            }
            if(surf is { Length: > 0 } && firstPass)
            {
                float soft = SoftWall(surf, c, a, dir, r);
                if(float.IsFinite(soft))
                {
                    // (never read as nearer the middle than the round tube, less a hair: where the skin's vertices are
                    // sparse, at the sides, the blend came out short and the corners of the mouth went into the shaft)
                    float past = Math.Clamp(soft - r, -0.03f * r, 0.12f * r);
                    wrap.PushPast[g] = float.IsFinite(wrap.PushPast[g]) ? wrap.PushPast[g] + (past - wrap.PushPast[g]) * 0.12f : past;
                }
            }
            float wall = r + (float.IsFinite(wrap.PushPast[g]) ? wrap.PushPast[g] : 0f);
            if(firstPass && touching[g] && p.Side != 0)
            {
                if(p.Side > 0) { gapUp += dist - wall; nUp++; } else { gapDown += dist - wall; nDown++; }
            }
            // (the lips' touching edge is drawn onto the shaft too, not only out of it: on some faces the upper lip's
            // edge stood ~2 mm off it and the lip floated; within a few mm only, so an open mouth isn't dragged shut)
            // (top and bottom of the lips only: pulled in at the corners too, the corner was drawn tight to the shaft's
            // side while the skin round it stayed, and showed as a little pointed dip)
            bool seal = touching[g] && middleness > 0.5f && dist > wall + Hair && dist < wall + 0.014f * Math.Clamp(frame.Seal, 0f, 1f);
            if(dist >= wall + Hair && !seal)
                continue;
            b.M41 = b.M42 = b.M43 = 0f;
            b.M44 = 1f;
            if(!Matrix4x4.Invert(b, out var inv))
                continue;
            var add = Vector3.TransformNormal(dir * (wall + Hair - dist), inv);
            if(MathUtil.IsFinite(add) && add.LengthSquared() < 0.025f * 0.025f)
            {
                pushArr[g] = add;
                hitArr[g] = true;
                pushed++;
                if(p.Side < 0) { lower++; mostLower = MathF.Max(mostLower, wall + Hair - dist); if(p.Mask > 0.5f) sumLower += wall + Hair - dist; }
                else if(p.Side > 0) upper++;
            }
        }
        // The lip itself goes with its touching edge when that's drawn down onto the shaft: each lip point rides on its
        // own lip's edge (between the two nearest edge points), so the whole upper lip comes down onto the shaft and
        // doesn't arch over it with a gap under it.
        if(firstPass && wrap.Band.Length > 0)
            for(int k = 0; k < wrap.Band.Length; k++)
            {
                int g = wrap.Band[k];
                if(hitArr[g] || g >= points.Length)
                    continue;
                var (ia, ib, t) = wrap.BandRim[k];
                if(ia >= wrap.Inner.Length || ib >= wrap.Inner.Length)
                    continue;
                var carry = Vector3.Lerp(pushArr[wrap.Inner[ia]], pushArr[wrap.Inner[ib]], t);
                if(carry.LengthSquared() > 1e-12f)
                {
                    pushArr[g] = carry;
                    hitArr[g] = true;
                }
            }
        // The push spread onto the skin round what was pushed (a smooth dent, falling off over a few rings of
        // neighbours), so a big shaft stretches the corners and cheeks out round it instead of pushing single points
        // out into flaps and wings.
        if(firstPass)
        {
            var spread = new Vector3[points.Length];
            for(int pass = 0; pass < 4; pass++)
            {
                Array.Copy(pushArr, spread, points.Length);
                for(int g = 0; g < points.Length; g++)
                {
                    if(hitArr[g] || points[g].Inside >= 0.3f || (wrap.Interior.Length > g && wrap.Interior[g]))
                        continue;
                    var nb = points[g].Neighbours;
                    if(nb.Length == 0)
                        continue;
                    var mean = Vector3.Zero;
                    foreach(int o in nb)
                        mean += pushArr[o];
                    mean *= 0.65f / nb.Length;
                    if(mean.LengthSquared() > spread[g].LengthSquared())
                        spread[g] = mean;
                }
                (pushArr, spread) = (spread, pushArr);
            }
        }
        // (the first pass's pushes eased per point over a couple of frames: a push switching on and off as a point
        // hovered at the surface, the seal's pull with it, made the lips flicker)
        if(firstPass)
        {
            if(wrap.PushMem == null || wrap.PushMem.Length != points.Length)
                wrap.PushMem = new Vector3[points.Length];
            for(int g = 0; g < points.Length; g++)
            {
                var want = MathUtil.IsFinite(pushArr[g]) ? pushArr[g] : Vector3.Zero;
                // (out of the shaft at once when it's more than a mm; easing only the small comings and goings)
                float k = (want - wrap.PushMem[g]).LengthSquared() > 0.0015f * 0.0015f && want.LengthSquared() > wrap.PushMem[g].LengthSquared() ? 0.7f : 0.35f;
                wrap.PushMem[g] += (want - wrap.PushMem[g]) * k;
                pushArr[g] = wrap.PushMem[g];
            }
        }
        for(int g = 0; g < points.Length; g++)
            if(pushArr[g] != Vector3.Zero && MathUtil.IsFinite(pushArr[g]))
                local[g] += pushArr[g];
        // (one point watched: the lower lip's middle touching point; what each pass does to it)
        if(_watch < 0 || _watch >= points.Length)
        {
            float bx = float.MaxValue;
            foreach(int g in wrap.Inner)
                if(points[g].Side < 0 && MathF.Abs(points[g].Rest.X - wrap.Centre.X) < bx)
                {
                    bx = MathF.Abs(points[g].Rest.X - wrap.Centre.X);
                    _watch = g;
                }
        }
        if(firstPass && nUp + nDown > 0)
            GapNote = $"touching edge off the shaft: upper lip {gapUp / Math.Max(1, nUp) * 1000f:0.0} mm, lower lip {gapDown / Math.Max(1, nDown) * 1000f:0.0} mm";
        LastPushed = pushed;
        // (how far the lower lip itself had to be pushed down, on average: Oral opens the jaw by it)
        int lipCount = 0;
        for(int g = 0; g < points.Length; g++)
            if(points[g].Side < 0 && points[g].Mask > 0.5f)
                lipCount++;
        // (and how far the lip mesh stretches the lower lip down from where the jaw carries it: the rest-space
        // offset's downward part, averaged over the lip; Oral opens the jaw by it so the chin comes down with it)
        float down = 0f;
        for(int g = 0; g < points.Length; g++)
            if(points[g].Side < 0 && points[g].Mask > 0.5f)
                down += -local[g].Y;
        LowerLipPush = lipCount > 0 ? down / lipCount : 0f;
        LowerLipPushAt = Environment.TickCount64;
        LastNote = $"lower lip: pushed up to {mostLower * 1000f:0.0} mm; skipped {skInterior} as inside the mouth, {skTeeth} as teeth, {skTip} past the tip, {skFar} far off";
        LastPushedLower = lower;
        LastPushedUpper = upper;
    }

    // The offsets back into the model's rest space (what the vertex buffer holds), normals turned to match.
    private static void Write(State state, nint buffer, Frame? frame)
    {
        if(frame == null)
            return;
        Buffer.BlockCopy(state.Original, 0, state.Work, 0, state.Original.Length);
        // (the face morphs first: the lips' own moves go on top of them)
        bool morphs = FaceMorphs.Active && FaceMorphs.Wanted == state.Address && FaceMorphs.ApplyTo(state.Work, state.File, state.ByteWidth);
        foreach(var mesh in state.Meshes)
        {
            var layout = mesh.Layout;
            var points = mesh.Points;
            var local = new Vector3[points.Length];
            bool any = false;
            for(int g = 0; g < points.Length; g++)
            {
                var p = points[g];
                if(p.RestOffset.LengthSquared() > 1e-12f)
                    local[g] = p.RestOffset; // an open-mouth shape: already in rest space, like a blend shape
                else
                {
                    if(p.Offset.LengthSquared() < 1e-12f)
                        continue;
                    Skin(p, frame.Skinning, out var blended);
                    blended.M41 = blended.M42 = blended.M43 = 0f;
                    blended.M44 = 1f;
                    if(!Matrix4x4.Invert(blended, out var inverse))
                        inverse = Matrix4x4.Identity;
                    local[g] = Vector3.TransformNormal(p.Offset, inverse);
                }
                any = true;
            }
            if(any)
                Relax(points, local, mesh.Wrap, frame.Smooth);
            // The nose isn't reshaped: above the upper lip the skin's moves fade out (gone by the nose's base), so the
            // nose keeps its shape and only moves with the head.
            if(any && mesh.Wrap is { } wrapNow)
            {
                float scaleRest = MathF.Max(0.5f, wrapNow.Half / 0.016f);
                float from = wrapNow.Centre.Y + 0.008f * scaleRest, to = wrapNow.Centre.Y + 0.013f * scaleRest;
                // (and the chin the same way below the lower lip: it moves with the jaw, it isn't drawn to a point)
                float chinFrom = wrapNow.Centre.Y - 0.013f * scaleRest, chinTo = wrapNow.Centre.Y - 0.022f * scaleRest;
                for(int g = 0; g < points.Length; g++)
                {
                    float y = points[g].Rest.Y;
                    if(local[g].LengthSquared() < 1e-12f)
                        continue;
                    if(y > from)
                    {
                        float keep = Math.Clamp((to - y) / (to - from), 0f, 1f);
                        local[g] *= keep * keep * (3f - 2f * keep);
                    }
                    else if(y < chinFrom && points[g].Mask <= 0.05f)
                    {
                        float keep = Math.Clamp((y - chinTo) / (chinFrom - chinTo), 0f, 1f);
                        local[g] *= keep * keep * (3f - 2f * keep);
                    }
                }
                // The chin comes down with the lower lip, as a whole (like the jaw opening further): the lower lip's own
                // average move down is carried by the skin below it, all of it under the lip and fading out toward the
                // jaw's line and its sides. Otherwise the lip, stretched down round the shaft, hung over a chin that
                // stayed where it was.
                var lipMove = Vector3.Zero;
                int lipN = 0;
                for(int g = 0; g < points.Length; g++)
                    if(points[g].Side < 0 && points[g].Mask > 0.5f)
                    {
                        lipMove += local[g];
                        lipN++;
                    }
                // (at most 14 mm, and four fifths of the lip's own drop: the whole of it, ~20 mm, read as a jutting jaw)
                float drop = lipN > 0 ? MathF.Max(MathF.Min(0f, lipMove.Y / lipN) * 0.8f, -0.014f * scaleRest) : 0f;
                ChinDrop = -drop;
                if(drop < -1e-4f)
                {
                    float under = wrapNow.Centre.Y - 0.006f * scaleRest;
                    float full = wrapNow.Centre.Y - 0.032f * scaleRest, gone = wrapNow.Centre.Y - 0.058f * scaleRest;
                    float wide = 0.028f * scaleRest, widest = 0.05f * scaleRest;
                    var touchingNow = new bool[points.Length];
                    foreach(int g in wrapNow.Inner)
                        touchingNow[g] = true;
                    for(int g = 0; g < points.Length; g++)
                    {
                        var p = points[g];
                        if(touchingNow[g] || p.Inside >= 0.3f || p.Side > 0 || p.Rest.Y > under || p.Mask > 0.5f)
                            continue;
                        if(wrapNow.Interior.Length > g && wrapNow.Interior[g])
                            continue;
                        // (from the lip down to the chin's point all of it, then fading to the jaw line; and across)
                        float down = p.Rest.Y >= full ? 1f : Math.Clamp((p.Rest.Y - gone) / (full - gone), 0f, 1f);
                        float across = Math.Clamp((widest - MathF.Abs(p.Rest.X - wrapNow.Centre.X)) / (widest - wide), 0f, 1f);
                        float carry = down * down * (3f - 2f * down) * across * across * (3f - 2f * across);
                        if(carry <= 0f)
                            continue;
                        // (the lip's own skin just under it keeps whichever goes further down; and the chin swings back as it
                        // drops, as a jaw opening does round its hinge, instead of sliding straight down and jutting out)
                        float want = drop * carry;
                        if(want < local[g].Y)
                            local[g].Y = want;
                        float back = drop * carry * 0.5f;
                        if(p.Mask <= 0.05f && back < local[g].Z)
                            local[g].Z = back;
                    }
                }
            }
            // (after the nose and chin fades: those mustn't pull a point back into the shaft)
            if(any)
                KeepOutOfShaft(points, local, mesh.Wrap, frame);
            // The final shape eased over a few hundredths of a second: the fit can step by a few mm from one frame to
            // the next (a skin vertex coming into reach, the wrap's push switching on), and the lips stuttered with it.
            if(any)
            {
                long tick = Environment.TickCount64;
                float sdt = mesh.LastWrite > 0 ? Math.Clamp((tick - mesh.LastWrite) / 1000f, 0.001f, 0.1f) : 1f;
                mesh.LastWrite = tick;
                float keepNew = 1f - MathF.Exp(-sdt / 0.07f);
                if(mesh.Shown == null || mesh.Shown.Length != local.Length)
                    mesh.Shown = (Vector3[])local.Clone();
                for(int g = 0; g < local.Length; g++)
                {
                    var eased = mesh.Shown[g] + (local[g] - mesh.Shown[g]) * keepNew;
                    // (a big jump, like the shaft first coming in, isn't held back for long)
                    if((local[g] - mesh.Shown[g]).LengthSquared() > 0.02f * 0.02f)
                        eased = local[g];
                    mesh.Shown[g] = eased;
                    local[g] = eased;
                }
                MeasureJitter(mesh, local);
            }
            for(int g = 0; g < points.Length; g++)
            {
                if(local[g].LengthSquared() < 1e-12f)
                    continue;
                var at = points[g].Rest + local[g];
                foreach(var v in points[g].Members)
                {
                    int pa = layout.PositionAt + v * layout.PositionStride;
                    if(pa + 12 <= state.Work.Length)
                        MdlRigger.WriteVector(state.Work, pa, layout.PositionType,
                            morphs ? at + FaceMorphs.Delta(state.File, state.ByteWidth, layout.Mesh, v) : at);
                }
            }
            if(!any || layout.NormalAt < 0 || layout.NormalType is not (2 or 3 or 14))
                continue;
            var turned = new Vector3[points.Length];
            var t = mesh.Triangles;
            for(int i = 0; i + 2 < t.Length; i += 3)
            {
                int a = t[i], b = t[i + 1], c = t[i + 2];
                var face = Vector3.Cross(points[b].Rest + local[b] - points[a].Rest - local[a], points[c].Rest + local[c] - points[a].Rest - local[a]);
                turned[a] += face; turned[b] += face; turned[c] += face;
            }
            // (the moved skin's normals averaged with their neighbours': rounder shading, no facets)
            if(frame.Smooth > 0f)
            {
                var soft = new Vector3[points.Length];
                for(int pass = 0; pass < 2; pass++)
                {
                    for(int g = 0; g < points.Length; g++)
                    {
                        var sum = turned[g].LengthSquared() > 1e-20f ? Vector3.Normalize(turned[g]) : Vector3.Zero;
                        foreach(int nb in points[g].Neighbours)
                            if(turned[nb].LengthSquared() > 1e-20f)
                                sum += Vector3.Normalize(turned[nb]) * frame.Smooth;
                        soft[g] = sum;
                    }
                    (turned, soft) = (soft, turned);
                }
            }
            for(int g = 0; g < points.Length; g++)
            {
                if(local[g].LengthSquared() < 1e-12f || turned[g].LengthSquared() < 1e-20f)
                    continue;
                var rot = MathUtil.FromTo(points[g].RestNormal, Vector3.Normalize(turned[g]));
                foreach(var v in points[g].Members)
                {
                    int na = layout.NormalAt + v * layout.NormalStride;
                    if(na + 12 > state.Work.Length)
                        continue;
                    var normal = MdlRigger.ReadVector(state.Original, na, layout.NormalType);
                    if(normal.LengthSquared() < 1e-12f)
                        continue;
                    MdlRigger.WriteVector(state.Work, na, layout.NormalType, Vector3.Transform(normal, rot));
                }
            }
        }
        MeshSculpt.ApplyTo(state.Work, state.File, state.ByteWidth, state.Address, oral: true);
        state.SculptVersion = -2; // (the lips moving: written again once they're still)
        LiveMesh.Upload(buffer, state.Target.Desc, state.Work);
    }

    // The lips still (nothing touching): the face as it is, with the morphs and the mesh sculpt's edits.
    private static void WriteStill(State state, nint buffer)
    {
        bool sculpt = MeshSculpt.AppliesInOral(state.Address);
        bool morphs = FaceMorphs.Active && FaceMorphs.Wanted == state.Address;
        state.SculptVersion = sculpt ? MeshSculpt.Version : -1;
        if(!sculpt && !morphs)
        {
            LiveMesh.Upload(buffer, state.Target.Desc, state.Original);
            return;
        }
        Buffer.BlockCopy(state.Original, 0, state.Work, 0, state.Original.Length);
        if(morphs)
            FaceMorphs.ApplyTo(state.Work, state.File, state.ByteWidth);
        if(sculpt)
            MeshSculpt.ApplyTo(state.Work, state.File, state.ByteWidth, state.Address, oral: true);
        LiveMesh.Upload(buffer, state.Target.Desc, state.Work);
    }
}
