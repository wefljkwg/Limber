using System;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Limber.BodyRig;
using Limber.Core;

namespace Limber.Rig;

/// <summary>
/// A character's real skin for the Climax liquid to land on: the vertices of every model it has on (whatever they are:
/// the game's own or a mod's, as the game loaded them), a point every few millimetres, moved with its bones each frame.
/// Read once per outfit (in the background), skinned each bone update. Only adult characters.
/// </summary>
public sealed class ClimaxSurface
{
    /// <summary>The points at rest (model space), with their normals and their (up to four) bones.</summary>
    private sealed class Rest
    {
        public required Vector3[] Pos, Nrm;
        public required int[] Bone;     // 4 per point: slots in Names (-1 none)
        public required float[] Weight; // 4 per point
        public required string[] Names;
        public required string Key;
        // Where each point comes from: its model (a slot in Files, short names), mesh and vertex, and its position's
        // place in the model's vertex block (to take it from what's really drawn, see Live).
        public required string[] Files;
        public required int[] SrcFile, SrcMesh, SrcVertex, SrcAt;
        public required byte[] SrcType;
        // The points laid between the vertices (Inner): each one's three corners (points) and its shares of them.
        public required int[] Corner, Inner;
        public required float[] Bary;
        public Dictionary<(int File, int Mesh, int Vertex), int>? Lookup;
        // Per model: how the game refits it to this character's body (a model made for another race's: most bodies and
        // gear are the Midlander's, reshaped bone by bone), null when it's made for this one.
        public Dictionary<string, Matrix4x4>?[] Fit = [];
        public string FitNote = "";
    }

    /// <summary>One character's skin this frame (world space), and a grid to find the points near a place.</summary>
    public sealed class Frame
    {
        public Vector3[] Pos = [], Nrm = [];
        public bool[] Valid = [];
        public int Count;
        /// <summary>Each point's model (a slot in Files) and mesh, for the research console.</summary>
        public int[] File = [], Mesh = [];
        public string[] Files = [];
        internal int[] CellStart = new int[TableSize + 1], CellIdx = [], Hash = [], Fill = new int[TableSize];
    }

    private const int TableSize = 1 << 16;
    private const float Cell = 0.02f;   // grid cell (m)
    private const float Spacing = 0.007f; // a point every this far (m)
    private const float Fill = 0.016f;    // across a big triangle: a point every this far (m)

    private sealed class Person
    {
        public string Key = "";
        public Task<Rest?>? Making;
        public Rest? Rest;
        public SkeletonInfo? RestInfo;
        public int[] Real = [];             // per slot: the body bone (or the head for a face bone), -1 none
        public Matrix4x4[] RestInverse = [];
        public Matrix4x4[][] FitOf = [];    // per model, per slot: its refit (identity: none)
        public bool AnyFit;
        public long NextLook;
        public Frame Frame = new();
        // The points as the live rig draws them (a body shape, a sculpt, the soft body's wobble and dents): Pos is Rest's
        // with those in; LiveToken the plan it was matched to; LiveMap, per drawn mesh, each of its vertices' point (-1 none).
        public Vector3[] Pos = [];
        // The bones as they were when the last frame was drawn (model space, per slot): see Capture.
        public Matrix4x4[]? DrawnMats;
        // (each bone at the bone update, and how the bones were changed after it before the picture was drawn: see Capture)
        public Matrix4x4[]? BuMats, Corr;
        public bool[]? DrawnOk;
        public long DrawnAt;
        public SkeletonInfo? DrawnInfo;
        public object? LiveToken;
        public Rest? LiveRest;
        public int[][] LiveMap = [];
        public int LivePoints;
    }

    /// <summary>Points taken from what the live rig draws, over everyone (for the research console).</summary>
    public int LivePoints { get; private set; }

    private readonly ConcurrentDictionary<nint, Person> _people = new();

    /// <summary>Points in use (for the page).</summary>
    public int Points { get; private set; }

    /// <summary>Bone update: the character's skin this frame, or null (not read yet, or no models).</summary>
    public unsafe Frame? Get(nint address, in ActorSkeleton sk, long now)
    {
        var person = _people.GetOrAdd(address, _ => new Person());
        // what it wears (looked at twice a second)
        if(now >= person.NextLook && person.Making == null)
        {
            person.NextLook = now + 500;
            var obj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address;
            if(obj != null && obj->DrawObject != null)
            {
                var files = Limber.Gpu.LiveMesh.ModelFiles((nint)obj->DrawObject).Select(f => f.File)
                    .Where(f => f.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList();
                ushort body = Animations.BodyOf(address, obj->ObjectIndex);
                string key = body + ";" + string.Join(";", files);
                if(key != person.Key && files.Count > 0)
                {
                    person.Key = key;
                    Plugin.Log.Information($"Limber: climax skin: reading {files.Count} models for {address:X}");
                    person.Making = Task.Run(() => Read(files, key, body));
                }
            }
        }
        if(person.Making is { IsCompleted: true } making)
        {
            try
            {
                if(making.Result is { } made && made.Key == person.Key)
                {
                    Plugin.Log.Information($"Limber: climax skin: ready for {address:X}");
                    person.Rest = made;
                    person.RestInfo = null;
                }
            }
            catch
            {
            }
            person.Making = null;
        }
        var rest = person.Rest;
        if(rest == null)
            return null;
        if(!ReferenceEquals(person.RestInfo, sk.Info))
            Bind(person, rest, sk);
        Live(person, rest, address);
        Skin(person, rest, sk);
        FitNote = rest.FitNote;
        return person.Frame;
    }

    private readonly ConditionalWeakTable<object, int[]> _weightedCache = new();

    /// <summary>The points (indices into this frame's Pos) mostly weighted to bones <paramref name="want"/> picks
    /// (e.g. a shaft's), for whoever was last read with <see cref="Get"/>; null until that character's skin is read.</summary>
    public int[]? PointsOn(nint address, Func<string, bool> want, float least = 0.5f)
    {
        if(!_people.TryGetValue(address, out var person) || person.Rest is not { } rest)
            return null;
        if(_weightedCache.TryGetValue(rest, out var cached))
            return cached;
        var takes = new bool[rest.Names.Length];
        for(int s = 0; s < takes.Length; s++)
            takes[s] = want(rest.Names[s]);
        var list = new List<int>();
        for(int i = 0; i < rest.Pos.Length; i++)
        {
            float w = 0f;
            for(int k = 0; k < 4; k++)
            {
                int b = rest.Bone[i * 4 + k];
                if(b >= 0 && takes[b])
                    w += rest.Weight[i * 4 + k];
            }
            if(w >= least)
                list.Add(i);
        }
        var result = list.ToArray();
        _weightedCache.Add(rest, result);
        return result;
    }

    /// <summary>Characters no longer around let go of.</summary>
    public void Keep(ICollection<nint> addresses)
    {
        foreach(var a in _people.Keys)
            if(!addresses.Contains(a))
                _people.TryRemove(a, out _);
    }

    // ---- The skin as it's really drawn

    private readonly List<Limber.Gpu.LiveRig.DrawnMesh> _drawn = new();
    private readonly List<(string File, byte[] Base)> _sculpted = new();

    // The model files give the body as it was made. With body physics on, the live rig draws it somewhere else: a
    // bigger breast or butt, a sculpted shape, the soft body's wobble. Liquid stuck to the file's skin then sat inside
    // the drawn one (hidden, showing only in torn patches where the two happened to meet). So each point is taken from
    // what the live rig last wrote for its vertex.
    private void Live(Person person, Rest rest, nint address)
    {
        if(person.Pos.Length != rest.Pos.Length || !ReferenceEquals(person.LiveRest, rest))
        {
            person.Pos = (Vector3[])rest.Pos.Clone();
            person.LiveRest = rest;
            person.LiveToken = null;
            person.LiveMap = [];
        }
        object? token;
        try
        {
            token = Limber.Gpu.LiveRig.DrawnOf(address, _drawn, _sculpted);
        }
        catch
        {
            return;
        }
        if(token == null)
        {
            if(person.LiveToken != null)
            {
                Array.Copy(rest.Pos, person.Pos, rest.Pos.Length);
                person.LiveToken = null;
                person.LiveMap = [];
                person.LivePoints = 0;
            }
            return;
        }
        if(!ReferenceEquals(token, person.LiveToken) || person.LiveMap.Length != _drawn.Count)
        {
            person.LiveToken = token;
            Array.Copy(rest.Pos, person.Pos, rest.Pos.Length);
            var lookup = rest.Lookup;
            if(lookup == null)
            {
                lookup = new Dictionary<(int, int, int), int>(rest.Pos.Length);
                for(int i = 0; i < rest.Pos.Length; i++)
                    if(rest.SrcVertex[i] >= 0)
                        lookup[(rest.SrcFile[i], rest.SrcMesh[i], rest.SrcVertex[i])] = i;
                rest.Lookup = lookup;
            }
            int FileOf(string name)
            {
                for(int f = 0; f < rest.Files.Length; f++)
                    if(string.Equals(rest.Files[f], name, StringComparison.OrdinalIgnoreCase))
                        return f;
                return -1;
            }
            // (sculpts: the whole model's points from its sculpted vertex block)
            foreach(var (file, block) in _sculpted)
            {
                int f = FileOf(file);
                if(f < 0)
                    continue;
                for(int i = 0; i < rest.Pos.Length; i++)
                    if(rest.SrcFile[i] == f && rest.SrcAt[i] >= 0 && rest.SrcAt[i] + 12 <= block.Length)
                    {
                        var q = MdlRigger.ReadVector(block, rest.SrcAt[i], rest.SrcType[i]);
                        if(MathUtil.IsFinite(q))
                            person.Pos[i] = q;
                    }
            }
            var maps = new int[_drawn.Count][];
            int matched = 0;
            for(int d = 0; d < _drawn.Count; d++)
            {
                var mesh = _drawn[d];
                int f = FileOf(mesh.File);
                var map = new int[mesh.Vertex.Length];
                for(int i = 0; i < map.Length; i++)
                {
                    map[i] = f >= 0 && lookup.TryGetValue((f, mesh.Mesh, mesh.Vertex[i]), out int point) ? point : -1;
                    if(map[i] >= 0)
                        matched++;
                }
                maps[d] = map;
            }
            person.LiveMap = maps;
            person.LivePoints = matched;
        }
        for(int d = 0; d < _drawn.Count && d < person.LiveMap.Length; d++)
        {
            var last = _drawn[d].Last;
            var map = person.LiveMap[d];
            int n = Math.Min(last.Length, map.Length);
            for(int i = 0; i < n; i++)
            {
                int point = map[i];
                if(point < 0)
                    continue;
                var q = last[i];
                if(q.X == q.X && MathF.Abs(q.X) < 100f && q.Y == q.Y && q.Z == q.Z)
                    person.Pos[point] = q;
            }
        }
        // (the points between the vertices go where their corners went)
        foreach(int i in rest.Inner)
        {
            var moved = Vector3.Zero;
            for(int c = 0; c < 3; c++)
            {
                int at = rest.Corner[i * 3 + c];
                if(at >= 0)
                    moved += (person.Pos[at] - rest.Pos[at]) * rest.Bary[i * 3 + c];
            }
            person.Pos[i] = rest.Pos[i] + moved;
        }
        LivePoints = person.LivePoints;
    }

    // ---- Reading the models (background)

    private static Rest? Read(List<string> files, string key, ushort body)
    {
        var readClock = System.Diagnostics.Stopwatch.StartNew();
        long readMs = 0;
        var names = new List<string>();
        string readNote = "";
        var slotOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var pos = new List<Vector3>();
        var nrm = new List<Vector3>();
        var bones = new List<int>();
        var weights = new List<float>();
        var seen = new Dictionary<(int, int, int), int>();
        var corner = new List<int>();
        var bary = new List<float>();
        int between = 0;
        Span<int> ms = stackalloc int[12];
        Span<float> mw = stackalloc float[12];
        var srcFile = new List<int>();
        var srcMesh = new List<int>();
        var srcVertex = new List<int>();
        var srcAt = new List<int>();
        var srcType = new List<byte>();
        var shortNames = files.Select(f => System.IO.Path.GetFileName(f.Split('|').Last())).ToArray();
        int fileIndex = -1;
        Span<int> bi = stackalloc int[4];
        Span<float> bw = stackalloc float[4];
        foreach(var file in files)
        {
            fileIndex++;
            byte[]? data;
            int before = pos.Count;
            try
            {
                data = Limber.UI.LimberTab.ReadModelFile(file);
            }
            catch(Exception e)
            {
                readNote += $"{shortNames[fileIndex]} unread ({e.Message}); ";
                continue;
            }
            if(data == null)
            {
                readNote += $"{shortNames[fileIndex]} not found; ";
                continue;
            }
            try
            {
                var (offset, size, layouts) = MdlRigger.Layout(data);
                if(size[0] == 0 || offset[0] + size[0] > data.Length)
                    continue;
                var block = data.AsSpan((int)offset[0], (int)size[0]).ToArray();
                var skins = MdlRigger.Skin(data, 0);
                foreach(var layout in layouts.Where(l => l.Lod == 0))
                {
                    var skin = skins.FirstOrDefault(k => k.Mesh == layout.Mesh);
                    if(skin == null)
                        continue;
                    bool normals = layout.NormalAt >= 0 && layout.NormalType is (2 or 3 or 14);
                    int vc = layout.VertexCount;
                    var vP = new Vector3[vc];
                    var vN = new Vector3[vc];
                    var vOk = new bool[vc];
                    var vB = new int[vc * 4];
                    var vW = new float[vc * 4];
                    var vPoint = new int[vc];
                    for(int v = 0; v < vc; v++)
                    {
                        vPoint[v] = -1;
                        int pa = layout.PositionAt + v * layout.PositionStride;
                        if(pa + 12 > block.Length)
                            break;
                        var p = MdlRigger.ReadVector(block, pa, layout.PositionType);
                        if(!MathUtil.IsFinite(p))
                            continue;
                        var n = Vector3.UnitY;
                        if(normals)
                        {
                            int na = layout.NormalAt + v * layout.NormalStride;
                            if(na + 4 <= block.Length)
                            {
                                var nn = MdlRigger.ReadVector(block, na, layout.NormalType);
                                if(MathUtil.IsFinite(nn) && nn.LengthSquared() > 1e-8f)
                                    n = Vector3.Normalize(nn);
                            }
                        }
                        // its four strongest bones
                        bi.Fill(-1);
                        bw.Clear();
                        for(int k = 0; k < skin.Slots; k++)
                        {
                            float w = skin.Weights[v * 8 + k];
                            if(w <= 0f)
                                continue;
                            int local = skin.Indices[v * 8 + k];
                            if(local >= skin.Bones.Length)
                                continue;
                            string bone = skin.Bones[local];
                            if(!slotOf.TryGetValue(bone, out int slot))
                            {
                                slot = names.Count;
                                names.Add(bone);
                                slotOf[bone] = slot;
                            }
                            // (into the four, replacing the weakest)
                            int weakest = 0;
                            for(int q = 1; q < 4; q++)
                                if(bw[q] < bw[weakest])
                                    weakest = q;
                            if(w > bw[weakest])
                            {
                                bw[weakest] = w;
                                bi[weakest] = slot;
                            }
                        }
                        float total = bw[0] + bw[1] + bw[2] + bw[3];
                        if(total <= 1e-4f)
                            continue;
                        vP[v] = p;
                        vN[v] = n;
                        vOk[v] = true;
                        for(int q = 0; q < 4; q++)
                        {
                            vB[v * 4 + q] = bi[q];
                            vW[v * 4 + q] = bw[q] / total;
                        }
                        // (a point every few millimetres: one per little cube)
                        var cellKey = ((int)MathF.Floor(p.X / Spacing), (int)MathF.Floor(p.Y / Spacing), (int)MathF.Floor(p.Z / Spacing));
                        if(seen.TryGetValue(cellKey, out int owner))
                        {
                            vPoint[v] = owner;
                            continue;
                        }
                        seen[cellKey] = pos.Count;
                        vPoint[v] = pos.Count;
                        pos.Add(p);
                        nrm.Add(n);
                        srcFile.Add(fileIndex);
                        srcMesh.Add(layout.Mesh);
                        srcVertex.Add(v);
                        srcAt.Add(pa);
                        srcType.Add(layout.PositionType);
                        for(int q = 0; q < 4; q++)
                        {
                            bones.Add(vB[v * 4 + q]);
                            weights.Add(vW[v * 4 + q]);
                        }
                        corner.Add(-1); corner.Add(-1); corner.Add(-1);
                        bary.Add(0f); bary.Add(0f); bary.Add(0f);
                    }
                    // Between the vertices: a big triangle (cloth, a robe's skirt, a sleeve: corners centimetres apart)
                    // has nothing for a drop to land on in its middle, so liquid went through clothes to the body under
                    // them. Points are laid across each triangle too, each one moving with its three corners.
                    var tri = MdlRigger.MeshIndices(data, 0, layout.Mesh);
                    for(int t = 0; t + 2 < tri.Length; t += 3)
                    {
                        int ia = tri[t], ib = tri[t + 1], ic = tri[t + 2];
                        if(ia >= vc || ib >= vc || ic >= vc || !vOk[ia] || !vOk[ib] || !vOk[ic])
                            continue;
                        Vector3 A = vP[ia], B = vP[ib], C = vP[ic];
                        float longest = MathF.Max(Vector3.Distance(A, B), MathF.Max(Vector3.Distance(B, C), Vector3.Distance(C, A)));
                        if(longest < Fill * 1.6f)
                            continue;
                        int steps = Math.Min((int)MathF.Ceiling(longest / Fill), 24);
                        var face = Vector3.Cross(B - A, C - A);
                        for(int i = 0; i <= steps; i++)
                            for(int j = 0; j + i <= steps; j++)
                            {
                                int k = steps - i - j;
                                if(i == steps || j == steps || k == steps)
                                    continue;
                                float wa = i / (float)steps, wb = j / (float)steps, wc = k / (float)steps;
                                var p = A * wa + B * wb + C * wc;
                                var cellKey = ((int)MathF.Floor(p.X / Spacing), (int)MathF.Floor(p.Y / Spacing), (int)MathF.Floor(p.Z / Spacing));
                                if(!seen.TryAdd(cellKey, pos.Count))
                                    continue;
                                var n = vN[ia] * wa + vN[ib] * wb + vN[ic] * wc;
                                if(n.LengthSquared() < 1e-6f)
                                    n = face;
                                n = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
                                // (its bones: its corners' shares of theirs, the four strongest)
                                int have = 0;
                                for(int cnr = 0; cnr < 3; cnr++)
                                {
                                    int vtx = cnr == 0 ? ia : cnr == 1 ? ib : ic;
                                    float share = cnr == 0 ? wa : cnr == 1 ? wb : wc;
                                    for(int q = 0; q < 4; q++)
                                    {
                                        int slot = vB[vtx * 4 + q];
                                        float w = vW[vtx * 4 + q] * share;
                                        if(slot < 0 || w <= 0f)
                                            continue;
                                        int at = -1;
                                        for(int e = 0; e < have; e++)
                                            if(ms[e] == slot)
                                                at = e;
                                        if(at < 0)
                                        {
                                            at = have++;
                                            ms[at] = slot;
                                            mw[at] = 0f;
                                        }
                                        mw[at] += w;
                                    }
                                }
                                bi.Fill(-1);
                                bw.Clear();
                                for(int e = 0; e < have; e++)
                                {
                                    int weakest = 0;
                                    for(int q = 1; q < 4; q++)
                                        if(bw[q] < bw[weakest])
                                            weakest = q;
                                    if(mw[e] > bw[weakest])
                                    {
                                        bw[weakest] = mw[e];
                                        bi[weakest] = ms[e];
                                    }
                                }
                                float total = bw[0] + bw[1] + bw[2] + bw[3];
                                if(total <= 1e-4f)
                                {
                                    seen.Remove(cellKey);
                                    continue;
                                }
                                pos.Add(p);
                                nrm.Add(n);
                                srcFile.Add(fileIndex);
                                srcMesh.Add(layout.Mesh);
                                srcVertex.Add(-1);
                                srcAt.Add(-1);
                                srcType.Add(0);
                                for(int q = 0; q < 4; q++)
                                {
                                    bones.Add(bi[q]);
                                    weights.Add(bw[q] / total);
                                }
                                corner.Add(vPoint[ia]); corner.Add(vPoint[ib]); corner.Add(vPoint[ic]);
                                bary.Add(wa); bary.Add(wb); bary.Add(wc);
                                between++;
                            }
                    }
                }
            }
            catch(Exception e)
            {
                // (a model it can't read is left out)
                readNote += $"{shortNames[fileIndex]} failed ({e.Message}); ";
            }
            readNote += $"{shortNames[fileIndex]} {pos.Count - before}; ";
        }
        Plugin.Log.Information($"Limber: climax skin models: {readNote}");
        if(pos.Count == 0)
            return null;
        readMs = readClock.ElapsedMilliseconds;
        // each model's refit to this body
        var fit = new Dictionary<string, Matrix4x4>?[files.Count];
        string fitNote = "";
        try
        {
            byte[]? pbd = null;
            for(int f = 0; f < files.Count; f++)
            {
                ushort made = Deformers.BodyOf(files[f]);
                if(made == 0 || body == 0 || made == body)
                    continue;
                pbd ??= RigBuilder.ReadActive(Deformers.GamePath, out _);
                if(pbd == null)
                    break;
                fit[f] = Deformers.Fitting(pbd, made, body, FitVariant);
                fitNote += $"{shortNames[f]} c{made:D4}->c{body:D4} {(fit[f] is { } ff ? ff.Count + " bones" : "no refit")}; ";
            }
        }
        catch(Exception e)
        {
            fitNote += "refit failed: " + e.Message;
        }
        Plugin.Log.Information($"Limber: climax skin read: {files.Count} models, {pos.Count} points ({between} between the vertices), reading {readMs} ms, refit {readClock.ElapsedMilliseconds - readMs} ms");
        return new Rest
        {
            Fit = fit, FitNote = fitNote,
            Pos = pos.ToArray(), Nrm = nrm.ToArray(), Bone = bones.ToArray(), Weight = weights.ToArray(), Names = names.ToArray(), Key = key,
            Files = shortNames, SrcFile = srcFile.ToArray(), SrcMesh = srcMesh.ToArray(), SrcVertex = srcVertex.ToArray(), SrcAt = srcAt.ToArray(), SrcType = srcType.ToArray(),
            Corner = corner.ToArray(), Bary = bary.ToArray(), Inner = Enumerable.Range(0, pos.Count).Where(i => srcVertex[i] < 0).ToArray(),
        };
    }

    // ---- Matching the bones to the skeleton (once per skeleton)

    private static unsafe void Bind(Person person, Rest rest, in ActorSkeleton sk)
    {
        var info = sk.Info;
        // the skeleton at rest (model space), parent by parent
        int n = info.Count;
        var restM = new Matrix4x4[n];
        var reference = sk.Pose->Skeleton->ReferencePose;
        var pos = new Vector3[n];
        var rot = new Quaternion[n];
        var scl = new Vector3[n];
        for(int i = 0; i < n; i++)
        {
            Vector3 lp = Vector3.Zero, ls = Vector3.One;
            var lq = Quaternion.Identity;
            if(i < reference.Length)
            {
                var t = reference[i];
                lp = *(Vector3*)&t.Translation;
                lq = Quaternion.Normalize(*(Quaternion*)&t.Rotation);
                ls = *(Vector3*)&t.Scale;
            }
            int parent = info.ParentOf(i);
            if(parent >= 0 && parent < i)
            {
                pos[i] = pos[parent] + Vector3.Transform(scl[parent] * lp, rot[parent]);
                rot[i] = Quaternion.Normalize(rot[parent] * lq);
                scl[i] = scl[parent] * ls;
            }
            else
            {
                pos[i] = lp;
                rot[i] = lq;
                scl[i] = ls;
            }
            restM[i] = Matrix4x4.CreateScale(scl[i]) * Matrix4x4.CreateFromQuaternion(rot[i]) * Matrix4x4.CreateTranslation(pos[i]);
        }
        int head = info.IndexOf("j_kao");
        var real = new int[rest.Names.Length];
        var inv = new Matrix4x4[rest.Names.Length];
        for(int s = 0; s < real.Length; s++)
        {
            string name = rest.Names[s];
            int b = info.IndexOf(name);
            // (a bone the body skeleton hasn't got: the face's and the hair's own bones go with the head; anything else is left out)
            if(b < 0 && (name.StartsWith("j_f_", StringComparison.Ordinal) || name.StartsWith("j_ago", StringComparison.Ordinal) || name.StartsWith("j_ex_h", StringComparison.Ordinal)))
                b = head;
            real[s] = b;
            if(b < 0 || !Matrix4x4.Invert(restM[b], out inv[s]))
                inv[s] = Matrix4x4.Identity;
        }
        person.Real = real;
        person.RestInverse = inv;
        person.RestInfo = info;
        // Each model's refit per bone: the bone's own, or the nearest one above it that has one.
        var fitOf = new Matrix4x4[rest.Fit.Length][];
        bool any = false;
        for(int f = 0; f < fitOf.Length; f++)
        {
            if(rest.Fit[f] is not { Count: > 0 } table || FitVariant < 0)
                continue;
            var row = new Matrix4x4[real.Length];
            for(int s = 0; s < real.Length; s++)
            {
                row[s] = Matrix4x4.Identity;
                string? name = rest.Names[s];
                int bone = info.IndexOf(name);
                if(bone < 0)
                    bone = real[s];
                for(int guard = 0; name != null && guard < 64; guard++)
                {
                    if(table.TryGetValue(name, out var m))
                    {
                        row[s] = m;
                        break;
                    }
                    bone = bone >= 0 ? info.ParentOf(bone) : -1;
                    name = bone >= 0 ? info.Names[bone] : null;
                }
            }
            fitOf[f] = row;
            any = true;
        }
        person.FitOf = fitOf;
        person.AnyFit = any;
        var missing = new List<string>();
        for(int sl = 0; sl < real.Length; sl++)
            if(real[sl] < 0)
                missing.Add(rest.Names[sl]);
        BindNote = $"{real.Length} bones used, {missing.Count} not in the skeleton ({info.Count} bones): " + string.Join(" ", missing.Take(40));
    }

    // ---- Each frame: every point where the body has it now

    /// <summary>
    /// The bones as the frame just drawn had them (called when the picture is finished). Other plugins change bones
    /// after Limber's bone update, just before the game draws (Customize+ scales them then: bigger breasts, thinner
    /// arms, smaller hands), so the skin worked out in the bone update wasn't the skin on screen, and liquid landed
    /// on a body that wasn't quite the one shown. The skin is worked out from these instead (the character's place and
    /// facing still from this frame), while they're fresh.
    /// </summary>
    public void Capture(nint address, in ActorSkeleton sk)
    {
        if(!_people.TryGetValue(address, out var person) || person.Rest == null || !ReferenceEquals(person.RestInfo, sk.Info))
            return;
        var real = person.Real;
        var mats = new Matrix4x4[real.Length];
        var ok = new bool[real.Length];
        for(int s = 0; s < real.Length; s++)
        {
            int b = real[s];
            if(b < 0)
                continue;
            var f = sk.GetModelFrame(b);
            var sc = sk.GetModelScale(b);
            var srt = Matrix4x4.CreateScale(sc) * Matrix4x4.CreateFromQuaternion(f.Rotation) * Matrix4x4.CreateTranslation(f.Position);
            mats[s] = person.RestInverse[s] * srt;
            ok[s] = MathUtil.IsFinite(mats[s].Translation);
            // (how this bone was changed after the bone update: kept, and put on the next bone update's, which has
            // the pose of the frame it's drawn in. The bones as drawn are the last frame's pose: on a running body
            // the liquid sat where she was a frame ago)
            if(person.BuMats is { } bu && bu.Length == real.Length && Matrix4x4.Invert(bu[s], out var buInv))
            {
                person.Corr ??= new Matrix4x4[real.Length];
                if(person.Corr.Length != real.Length)
                    person.Corr = new Matrix4x4[real.Length];
                var cr = srt * buInv;
                person.Corr[s] = MathUtil.IsFinite(cr.Translation) ? cr : Matrix4x4.Identity;
            }
        }
        person.DrawnOk = ok;
        person.DrawnMats = mats;
        person.DrawnInfo = sk.Info;
        person.DrawnAt = Environment.TickCount64;
    }

    /// <summary>Which way the refit file's numbers are read (as Oral's: 0 is what the game does); -1: no refit.</summary>
    public static int FitVariant;
    public string FitNote { get; private set; } = "";
    public static string BindNote = "";

    /// <summary>Use the bones as last drawn (see Capture); off: as the bone update has them.</summary>
    public static bool UseDrawn = true;
    /// <summary>How the bones for the liquid are had: 0 the bone update's, 1 the last drawn (a frame old), 2 the bone update's with the changes made after it (default).</summary>
    public static int DrawnMode = 2;

    private static void Skin(Person person, Rest rest, in ActorSkeleton sk)
    {
        var real = person.Real;
        var mats = new Matrix4x4[real.Length];
        var ok = new bool[real.Length];
        var toWorld = sk.ModelToWorld;
        var drawn = UseDrawn && person.DrawnMats is { } dm && dm.Length == real.Length && person.DrawnOk is { } && ReferenceEquals(person.DrawnInfo, sk.Info)
            && Environment.TickCount64 - person.DrawnAt < 250 ? person.DrawnMats : null;
        if(person.BuMats == null || person.BuMats.Length != real.Length)
            person.BuMats = new Matrix4x4[real.Length];
        var corr = DrawnMode == 2 && drawn != null && person.Corr is { } cc && cc.Length == real.Length ? cc : null;
        for(int s = 0; s < real.Length; s++)
        {
            int b = real[s];
            if(b < 0)
                continue;
            {
                var f0 = sk.GetModelFrame(b);
                var sc0 = sk.GetModelScale(b);
                person.BuMats[s] = Matrix4x4.CreateScale(sc0) * Matrix4x4.CreateFromQuaternion(f0.Rotation) * Matrix4x4.CreateTranslation(f0.Position);
            }
            if(corr != null)
            {
                mats[s] = person.RestInverse[s] * corr[s] * person.BuMats[s] * toWorld;
                ok[s] = person.DrawnOk![s] && MathUtil.IsFinite(mats[s].Translation);
                continue;
            }
            if(drawn != null && DrawnMode == 1)
            {
                mats[s] = drawn[s] * toWorld;
                ok[s] = person.DrawnOk![s] && MathUtil.IsFinite(mats[s].Translation);
                continue;
            }
            var f = sk.GetModelFrame(b);
            var sc = sk.GetModelScale(b);
            mats[s] = person.RestInverse[s] * (Matrix4x4.CreateScale(sc) * Matrix4x4.CreateFromQuaternion(f.Rotation) * Matrix4x4.CreateTranslation(f.Position)) * toWorld;
            ok[s] = MathUtil.IsFinite(mats[s].Translation);
        }
        var frame = person.Frame;
        int n = rest.Pos.Length;
        var from = person.Pos.Length == n ? person.Pos : rest.Pos;
        if(frame.Pos.Length != n)
        {
            frame.Pos = new Vector3[n];
            frame.Nrm = new Vector3[n];
            frame.Valid = new bool[n];
            frame.CellIdx = new int[n];
            frame.Hash = new int[n];
        }
        var fitOf = person.AnyFit ? person.FitOf : null;
        frame.Count = n;
        frame.File = rest.SrcFile;
        frame.Mesh = rest.SrcMesh;
        frame.Files = rest.Files;
        Parallel.For(0, n, i =>
        {
            var p = Vector3.Zero;
            var nn = Vector3.Zero;
            float used = 0f;
            for(int q = 0; q < 4; q++)
            {
                int s = rest.Bone[i * 4 + q];
                if(s < 0 || !ok[s])
                    continue;
                float w = rest.Weight[i * 4 + q];
                var at = from[i];
                var facing = rest.Nrm[i];
                // (refitted to this body first, as the game does it: by this bone's refit)
                if(fitOf != null && fitOf[rest.SrcFile[i]] is { } row)
                {
                    at = Vector3.Transform(at, row[s]);
                    facing = Vector3.TransformNormal(facing, row[s]);
                }
                p += Vector3.Transform(at, mats[s]) * w;
                nn += Vector3.TransformNormal(facing, mats[s]) * w;
                used += w;
            }
            if(used < 0.5f)
            {
                frame.Valid[i] = false;
                return;
            }
            frame.Pos[i] = p / used;
            frame.Nrm[i] = nn.LengthSquared() > 1e-12f ? Vector3.Normalize(nn) : Vector3.UnitY;
            frame.Valid[i] = true;
        });
        // the grid
        Array.Clear(frame.CellStart);
        for(int i = 0; i < n; i++)
        {
            int h = frame.Valid[i] ? HashOf(frame.Pos[i]) : TableSize - 1;
            frame.Hash[i] = h;
            frame.CellStart[h + 1]++;
        }
        for(int k = 0; k < TableSize; k++)
            frame.CellStart[k + 1] += frame.CellStart[k];
        Array.Copy(frame.CellStart, frame.Fill, TableSize);
        for(int i = 0; i < n; i++)
            frame.CellIdx[frame.Fill[frame.Hash[i]]++] = i;
    }

    private static int HashOf(Vector3 p) => HashOf((int)MathF.Floor(p.X / Cell), (int)MathF.Floor(p.Y / Cell), (int)MathF.Floor(p.Z / Cell));

    private static int HashOf(int x, int y, int z) => (int)(((uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(z * 83492791)) % (TableSize - 1));

    /// <summary>
    /// The skin point nearest this place within <paramref name="reach"/> (-1 if none), and how far out from the skin it is
    /// (along that point's normal: negative is inside).
    /// </summary>
    public static int Nearest(Frame f, Vector3 at, float reach, out float outward)
    {
        outward = 0f;
        int cx = (int)MathF.Floor(at.X / Cell), cy = (int)MathF.Floor(at.Y / Cell), cz = (int)MathF.Floor(at.Z / Cell);
        int cells = Math.Clamp((int)MathF.Ceiling(reach / Cell), 1, 2);
        float best = reach * reach;
        int found = -1;
        for(int a = -cells; a <= cells; a++)
            for(int b = -cells; b <= cells; b++)
                for(int c = -cells; c <= cells; c++)
                {
                    int h = HashOf(cx + a, cy + b, cz + c);
                    for(int k = f.CellStart[h]; k < f.CellStart[h + 1]; k++)
                    {
                        int i = f.CellIdx[k];
                        if(!f.Valid[i])
                            continue;
                        float d2 = Vector3.DistanceSquared(at, f.Pos[i]);
                        if(d2 < best)
                        {
                            best = d2;
                            found = i;
                        }
                    }
                }
        if(found >= 0)
            outward = Vector3.Dot(at - f.Pos[found], f.Nrm[found]);
        return found;
    }
}
