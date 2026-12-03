using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Limber.Koi.Props;
using Limber.Protocol;
using Limber.Video;

namespace Limber.Koi;

/// <summary>One of Koikatsu's character animations, as its studio lists it.</summary>
public sealed class KoiAnim
{
    public int Group, Category, Row;
    public string GroupName = "", CategoryName = "", Name = "", Original = "";
    public string Bundle = "", Controller = "", BaseBundle = "", BaseController = "", State = "";
    /// <summary>The other person's half (the man's, for an animation for two), if it has one.</summary>
    public KoiAnim? Partner;

    public string Key => $"{Group}|{Category}|{Row}|{Bundle}|{Controller}|{State}";

    /// <summary>The clip's name once converted.</summary>
    public string ClipName
    {
        get
        {
            string n = $"KK {(CategoryName.Length > 0 ? CategoryName + " - " : "")}{(Name.Length > 0 ? Name : State)}";
            return new string(n.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        }
    }
}

/// <summary>
/// Koikatsu > Import animations: Koikatsu's character animations (the ones its studio lists: poses, walking, sitting,
/// the scenes for two...) read from its files and converted into Limber clips, which play on a character the way
/// the Koikatsu link and tracked videos do. Each animation's curves are worked out on Koikatsu's own skeleton, frame
/// by frame, and the joints' places kept.
/// </summary>
public static class KoiAnims
{
    public static volatile List<KoiAnim>? Items;
    public static volatile string ScanStatus = "";
    public static volatile bool Scanning;
    /// <summary>(research) Koikatsu's folder and the clips folder, and the last conversion's log.</summary>
    public static Func<string> Folder = () => "";
    public static string ClipDir = "";
    public static Limber.BodyRig.OneClickRig.Progress? Last;
    /// <summary>(research) Plays a converted clip on a character by index, and stops it (the plugin sets these).</summary>
    public static Func<string, int, string>? PlayTest;
    public static Func<string>? StopTest;
    public static Func<string>? StatusTest;

    // ---- The list

    public static void Scan(string folder)
    {
        if(Scanning)
            return;
        Scanning = true;
        ScanStatus = "Reading Koikatsu's animation lists...";
        Task.Run(() =>
        {
            try
            {
                var items = ScanNow(folder.Trim().Trim('"'));
                Items = items;
                ScanStatus = items.Count == 0 ? "No animation lists were found (abdata/studio/info in Koikatsu's folder)."
                    : $"{items.Count} animations listed ({items.Count(i => i.Partner != null)} for two people).";
            }
            catch(Exception e)
            {
                ScanStatus = "Couldn't read the lists: " + e.Message;
                Plugin.Log.Warning(e, "Limber: Koikatsu animation lists");
            }
            finally
            {
                Scanning = false;
            }
        });
    }

    private static (SerializedFile File, Dictionary<string, byte[]> Files)? Open(string path)
    {
        var files = UnityFs.Open(File.ReadAllBytes(path));
        foreach(var (n, bytes) in files)
            if(!n.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && !n.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                return (new SerializedFile(bytes), files);
        return null;
    }

    // Koikatsu's names in English, from the translation packs the game's folder has (if any).
    private static Dictionary<string, string> Translations(string folder)
    {
        var map = new Dictionary<string, string>();
        try
        {
            string dir = Path.Combine(folder, "BepInEx", "Translation", "en", "RedirectedResources", "assets");
            if(!Directory.Exists(dir))
                return map;
            foreach(var zip in Directory.GetFiles(dir, "*.zip").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using var z = ZipFile.OpenRead(zip);
                    foreach(var e in z.Entries)
                    {
                        string n = e.FullName.Replace('\\', '/').ToLowerInvariant();
                        if(!n.Contains("abdata/studio/info/") || !n.EndsWith("translation.txt") || !n.Contains("anime"))
                            continue;
                        using var r = new StreamReader(e.Open(), Encoding.UTF8);
                        string? line;
                        while((line = r.ReadLine()) != null)
                        {
                            if(line.StartsWith("//"))
                                continue;
                            int eq = line.IndexOf('=');
                            if(eq > 0 && eq < line.Length - 1)
                                map[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                        }
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        return map;
    }

    private static List<KoiAnim> ScanNow(string folder)
    {
        string info = Path.Combine(folder, "abdata", "studio", "info");
        if(!Directory.Exists(info))
            throw new InvalidOperationException("abdata/studio/info wasn't found in Koikatsu's folder");
        var names = Translations(folder);
        string Tr(string s) => names.TryGetValue(s, out var t) && t.Length > 0 ? t : s;
        var groups = new Dictionary<int, string>();
        var categories = new Dictionary<(int, int), string>();
        var rows = new List<KoiAnim>();
        foreach(var file in Directory.GetFiles(info, "*.unity3d").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            (SerializedFile File, Dictionary<string, byte[]> Files)? opened;
            try { opened = Open(file); } catch { continue; }
            if(opened == null)
                continue;
            var sf = opened.Value.File;
            foreach(var (id, e) in sf.Objects)
            {
                if(e.ClassId != 114)
                    continue;
                Dictionary<string, object?>? o;
                try { o = sf.Read(id); } catch { continue; }
                string name = o.S("m_Name");
                bool anime = name.StartsWith("Anime_", StringComparison.Ordinal), h = name.StartsWith("HAnime_", StringComparison.Ordinal);
                bool group = name.StartsWith("AnimeGroup_", StringComparison.Ordinal), category = name.StartsWith("AnimeCategory_", StringComparison.Ordinal);
                if(!anime && !h && !group && !category)
                    continue;
                var parts = name.Split('_');
                var list = o.L("list");
                for(int r = 0; r < list.Count; r++)
                {
                    var c = list[r].L("list").Select(x => x as string ?? "").ToList();
                    if(c.Count < 2 || !int.TryParse(c[0], out int first))
                        continue; // (the title rows)
                    if(group)
                        groups[first] = Tr(c[1]);
                    else if(category && parts.Length >= 3 && int.TryParse(parts[^1], out int cg))
                        categories[(cg, first)] = Tr(c[1]);
                    else if(anime && c.Count >= 7 && int.TryParse(c[1], out int g) && int.TryParse(c[2], out int cat) && c[4].Length > 0)
                        rows.Add(new KoiAnim { Row = first, Group = g, Category = cat, Original = c[3], Name = Tr(c[3]), Bundle = c[4], Controller = c[5], State = c[6] });
                    else if(h && c.Count >= 9 && int.TryParse(c[1], out int hg) && int.TryParse(c[2], out int hcat) && c[6].Length > 0)
                        rows.Add(new KoiAnim { Row = first, Group = hg, Category = hcat, Original = c[3], Name = Tr(c[3]), BaseBundle = c[4], BaseController = c[5], Bundle = c[6], Controller = c[7], State = c[8] });
                }
            }
        }
        foreach(var a in rows)
        {
            a.GroupName = groups.TryGetValue(a.Group, out var gn) ? gn : $"Group {a.Group}";
            a.CategoryName = categories.TryGetValue((a.Group, a.Category), out var cn) ? cn : $"{a.Category}";
        }
        // the scenes for two: her half listed, his found by the same place in the next group (2 and 3, 4 and 5)
        var by = new Dictionary<(int, int, int), KoiAnim>();
        foreach(var a in rows)
            by.TryAdd((a.Group, a.Category, a.Row), a);
        var shown = new List<KoiAnim>();
        foreach(var a in rows)
        {
            if(a.Group is 3 or 5 && by.ContainsKey((a.Group - 1, a.Category, a.Row)))
                continue; // (his half: with hers)
            if(a.Group is 2 or 4 && by.TryGetValue((a.Group + 1, a.Category, a.Row), out var his))
                a.Partner = his;
            shown.Add(a);
        }
        return shown.OrderBy(a => a.Group).ThenBy(a => a.Category).ThenBy(a => a.Row).ToList();
    }

    // ---- Unity's name hash (CRC-32), for bone paths and state names

    private static readonly uint[] Crc = MakeCrc();

    private static uint[] MakeCrc()
    {
        var t = new uint[256];
        for(uint i = 0; i < 256; i++)
        {
            uint c = i;
            for(int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    private static uint Hash(string s)
    {
        uint c = 0xFFFFFFFFu;
        foreach(byte b in Encoding.UTF8.GetBytes(s))
            c = Crc[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    // ---- Koikatsu's skeleton, as it rests (from its body's bone prefab)

    private sealed class Skeleton
    {
        public string[] Names = [];
        public int[] Parent = [];
        public Vector3[] P = [], S = [];
        public Quaternion[] Q = [];
        public Dictionary<uint, int> ByPath = new();
        public Dictionary<string, int> ByName = new();
        public Vector3 EyeL = new(-0.03f, 0.05f, 0.08f), EyeR = new(0.03f, 0.05f, 0.08f); // in the head bone
    }

    private static Skeleton? _skeleton;

    private static Dictionary<string, object?>? D(object? o)
    {
        // (a pointer in the file: what it points at)
        var d = o as Dictionary<string, object?>;
        return d != null && d.Count == 1 && d.TryGetValue("data", out var inner) && inner is Dictionary<string, object?> x ? x : d;
    }

    private static Skeleton ReadSkeleton(string folder)
    {
        if(_skeleton != null)
            return _skeleton;
        string path = Path.Combine(folder, "abdata", "chara", "oo_base.unity3d");
        if(!File.Exists(path))
            throw new InvalidOperationException("Koikatsu's body (abdata/chara/oo_base.unity3d) wasn't found");
        var sf = Open(path)?.File ?? throw new InvalidOperationException("Koikatsu's body file couldn't be read");
        var gameObjects = new Dictionary<long, string>();
        var transforms = new Dictionary<long, Dictionary<string, object?>>();
        foreach(var (id, e) in sf.Objects)
        {
            if(e.ClassId == 1 && sf.Read(id) is { } g)
                gameObjects[id] = g.S("m_Name");
            else if(e.ClassId == 4 && sf.Read(id) is { } t)
                transforms[id] = t;
        }
        string NameOf(long t) => transforms.TryGetValue(t, out var tr) && gameObjects.TryGetValue(tr.Ptr("m_GameObject").Path, out var n) ? n : "";
        long Root(string name) => transforms.Where(t => t.Value.Ptr("m_Father").Path == 0 && NameOf(t.Key) == name).Select(t => t.Key).FirstOrDefault();
        long body = Root("p_cf_body_bone");
        if(body == 0)
            throw new InvalidOperationException("Koikatsu's skeleton (p_cf_body_bone) wasn't in its body file");
        var s = new Skeleton();
        var names = new List<string>();
        var parent = new List<int>();
        var p = new List<Vector3>();
        var q = new List<Quaternion>();
        var sc = new List<Vector3>();
        void Walk(long id, int up, string pathSoFar, bool root)
        {
            var t = transforms[id];
            string name = NameOf(id);
            int at = names.Count;
            names.Add(name);
            parent.Add(up);
            var r = t.D("m_LocalRotation");
            p.Add(root ? Vector3.Zero : t.V3("m_LocalPosition"));
            q.Add(root || r == null ? Quaternion.Identity : Quaternion.Normalize(new Quaternion(r.F("x"), r.F("y"), r.F("z"), r.F("w", 1f))));
            sc.Add(root ? Vector3.One : t.V3("m_LocalScale"));
            string path2 = root ? "" : pathSoFar.Length > 0 ? pathSoFar + "/" + name : name;
            if(!root)
            {
                s.ByPath.TryAdd(Hash(path2), at);
                s.ByName.TryAdd(name, at);
            }
            foreach(var c in t.L("m_Children"))
            {
                long child = c.Ptr("").Path;
                if(child == 0 && c is Dictionary<string, object?> cd)
                    child = cd.I("m_PathID");
                if(transforms.ContainsKey(child))
                    Walk(child, at, path2, false);
            }
        }
        Walk(body, -1, "", true);
        s.Names = names.ToArray();
        s.Parent = parent.ToArray();
        s.P = p.ToArray();
        s.Q = q.ToArray();
        s.S = sc.ToArray();
        // the eyes' centres in the head (its own prefab, which sits on the head bone)
        try
        {
            long head = Root("p_cf_head_bone");
            if(head != 0)
            {
                var found = new Dictionary<string, Vector3>();
                void Eyes(long id, Vector3 wp, Quaternion wq, Vector3 ws, bool root)
                {
                    var t = transforms[id];
                    var r = t.D("m_LocalRotation");
                    var lp = root ? Vector3.Zero : t.V3("m_LocalPosition");
                    var lq = root || r == null ? Quaternion.Identity : Quaternion.Normalize(new Quaternion(r.F("x"), r.F("y"), r.F("z"), r.F("w", 1f)));
                    var ls = root ? Vector3.One : t.V3("m_LocalScale");
                    var p2 = wp + Vector3.Transform(ws * lp, wq);
                    var q2 = wq * lq;
                    found.TryAdd(NameOf(id), p2);
                    foreach(var c in t.L("m_Children"))
                        if(c is Dictionary<string, object?> cd && transforms.ContainsKey(cd.I("m_PathID")))
                            Eyes(cd.I("m_PathID"), p2, q2, ws * ls, false);
                }
                Eyes(head, Vector3.Zero, Quaternion.Identity, Vector3.One, true);
                foreach(var n in new[] { "cf_J_Eye_t_L", "cf_J_Eye_tx_L", "cf_J_Eye_s_L", "cf_J_eye_rs_L", "cf_J_look_L" })
                    if(found.TryGetValue(n, out var e) && found.TryGetValue(n[..^1] + "R", out var e2))
                    {
                        s.EyeL = e;
                        s.EyeR = e2;
                        break;
                    }
            }
        }
        catch
        {
        }
        return _skeleton = s;
    }

    // Which of Koikatsu's bones each joint is (as Limber's Koikatsu plugin sends them).
    private static string[][] JointNames()
    {
        var n = new string[(int)Joint.Count][];
        n[(int)Joint.Hips] = ["cf_j_hips"];
        n[(int)Joint.Spine1] = ["cf_j_spine01"];
        n[(int)Joint.Spine2] = ["cf_j_spine02"];
        n[(int)Joint.Spine3] = ["cf_j_spine03"];
        n[(int)Joint.Neck] = ["cf_j_neck"];
        n[(int)Joint.Head] = ["cf_j_head"];
        void Side(string s, Joint shoulder, Joint thigh, Joint finger)
        {
            string[] arm = ["cf_j_shoulder_", "cf_j_arm00_", "cf_j_forearm01_", "cf_j_hand_"];
            for(int i = 0; i < arm.Length; i++)
                n[(int)shoulder + i] = [arm[i] + s];
            string[] leg = ["cf_j_thigh00_", "cf_j_leg01_", "cf_j_leg03_", "cf_j_foot_", "cf_j_toes_"];
            for(int i = 0; i < leg.Length; i++)
                n[(int)thigh + i] = [leg[i] + s];
            string[] fingers = ["thumb", "index", "middle", "ring", "little"];
            int at = (int)finger;
            foreach(var f in fingers)
                for(int k = 1; k <= 3; k++)
                    n[at++] = [$"cf_j_{f}0{k}_{s}"];
        }
        Side("L", Joint.ShoulderL, Joint.ThighL, Joint.ThumbL1);
        Side("R", Joint.ShoulderR, Joint.ThighR, Joint.ThumbR1);
        n[(int)Joint.BustRootL] = ["cf_d_bust01_L", "cf_s_bust01_L", "cf_j_bust01_L"];
        n[(int)Joint.BustRootR] = ["cf_d_bust01_R", "cf_s_bust01_R", "cf_j_bust01_R"];
        n[(int)Joint.BustTipL] = ["cf_d_bust03_L", "cf_d_bnip01_L", "cf_s_bust03_L", "cf_s_bnip02_L"];
        n[(int)Joint.BustTipR] = ["cf_d_bust03_R", "cf_d_bnip01_R", "cf_s_bust03_R", "cf_s_bnip02_R"];
        return n;
    }

    // ---- One animation's curves (Unity's packed clip: keyed, sampled and constant curves, one after another)

    private sealed class Curves
    {
        public float Start, Stop;
        private readonly int _streamedCount, _denseCount, _denseFrames;
        private readonly float _denseRate, _denseBegin;
        private readonly float[] _dense, _constant;
        private readonly List<(float Time, int First, int Count)> _frames = new();
        private readonly int[] _keyIndex;
        private readonly float[] _keyCoeff;     // four a key
        private readonly float[] _time, _c0, _c1, _c2, _v;
        private int _next;
        private float _last = float.NegativeInfinity;
        public readonly (int Bone, int Kind, int At)[] Bindings;   // which bone, 1 place / 2 turn / 3 size / 4 turn in degrees, where its values start
        public int Total => _streamedCount + _denseCount + _constant.Length;

        public Curves(Dictionary<string, object?> clip, Skeleton s)
        {
            var muscle = clip.D("m_MuscleClip") ?? throw new InvalidOperationException("no curves in it");
            Start = muscle.F("m_StartTime");
            Stop = muscle.F("m_StopTime");
            var c = D(muscle.Get("m_Clip")) ?? throw new InvalidOperationException("no curves in it");
            var streamed = c.D("m_StreamedClip");
            var dense = c.D("m_DenseClip");
            var constant = c.D("m_ConstantClip");
            _streamedCount = (int)streamed.I("curveCount");
            var words = streamed.L("data");
            var bytes = new byte[words.Count * 4];
            for(int i = 0; i < words.Count; i++)
                BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), (uint)(long)(words[i] ?? 0L));
            var index = new List<int>();
            var coeff = new List<float>();
            for(int at = 0; at + 8 <= bytes.Length;)
            {
                float time = BitConverter.ToSingle(bytes, at);
                int count = BitConverter.ToInt32(bytes, at + 4);
                at += 8;
                if(count < 0 || at + count * 20 > bytes.Length)
                    break;
                _frames.Add((time, index.Count, count));
                for(int k = 0; k < count; k++, at += 20)
                {
                    index.Add(BitConverter.ToInt32(bytes, at));
                    for(int j = 0; j < 4; j++)
                        coeff.Add(BitConverter.ToSingle(bytes, at + 4 + j * 4));
                }
            }
            _keyIndex = index.ToArray();
            _keyCoeff = coeff.ToArray();
            _time = new float[_streamedCount];
            _c0 = new float[_streamedCount];
            _c1 = new float[_streamedCount];
            _c2 = new float[_streamedCount];
            _v = new float[_streamedCount];
            _denseCount = (int)dense.I("m_CurveCount");
            _denseFrames = (int)dense.I("m_FrameCount");
            _denseRate = dense.F("m_SampleRate", 30f);
            _denseBegin = dense.F("m_BeginTime");
            _dense = dense.L("m_SampleArray").Select(x => Val.Num(x)).ToArray();
            _constant = constant.L("data").Select(x => Val.Num(x)).ToArray();
            var bindings = new List<(int, int, int)>();
            int where = 0;
            foreach(var b in clip.D("m_ClipBindingConstant").L("genericBindings"))
            {
                bool transform = b.I("typeID") == 4;
                int kind = (int)b.I("attribute");
                int size = !transform ? 1 : kind switch { 1 => 3, 2 => 4, 3 => 3, 4 => 3, _ => 1 };
                if(transform && kind is >= 1 and <= 4 && s.ByPath.TryGetValue((uint)b.I("path"), out int bone))
                    bindings.Add((bone, kind, where));
                where += size;
            }
            Bindings = bindings.ToArray();
            Used = where;
        }

        public readonly int Used;

        /// <summary>Every curve's value at a time (times asked in order are quickest).</summary>
        public void Sample(float t, float[] values)
        {
            if(t < _last)
            {
                _next = 0;
                Array.Clear(_time);
                Array.Clear(_c0); Array.Clear(_c1); Array.Clear(_c2); Array.Clear(_v);
            }
            _last = t;
            while(_next < _frames.Count && _frames[_next].Time <= t)
            {
                var (time, first, count) = _frames[_next++];
                for(int k = first; k < first + count; k++)
                {
                    int i = _keyIndex[k];
                    if(i < 0 || i >= _streamedCount)
                        continue;
                    _time[i] = time;
                    _c0[i] = _keyCoeff[k * 4];
                    _c1[i] = _keyCoeff[k * 4 + 1];
                    _c2[i] = _keyCoeff[k * 4 + 2];
                    _v[i] = _keyCoeff[k * 4 + 3];
                }
            }
            for(int i = 0; i < _streamedCount && i < values.Length; i++)
            {
                float x = float.IsFinite(_time[i]) ? t - _time[i] : 0f;
                float v = ((_c0[i] * x + _c1[i]) * x + _c2[i]) * x + _v[i];
                values[i] = float.IsFinite(v) ? v : _v[i];
            }
            int n = _streamedCount;
            if(_denseFrames > 0 && _denseCount > 0)
            {
                float f = (t - _denseBegin) * _denseRate;
                int f0 = Math.Clamp((int)MathF.Floor(f), 0, _denseFrames - 1), f1 = Math.Min(f0 + 1, _denseFrames - 1);
                float a = Math.Clamp(f - f0, 0f, 1f);
                for(int i = 0; i < _denseCount && n + i < values.Length; i++)
                {
                    int i0 = f0 * _denseCount + i, i1 = f1 * _denseCount + i;
                    if(i1 < _dense.Length)
                        values[n + i] = _dense[i0] * (1f - a) + _dense[i1] * a;
                }
            }
            n += _denseCount;
            for(int i = 0; i < _constant.Length && n + i < values.Length; i++)
                values[n + i] = _constant[i];
        }
    }

    // ---- Converting

    private sealed class Bundle
    {
        public SerializedFile File = null!;
        public Dictionary<string, long> Controllers = new(StringComparer.OrdinalIgnoreCase), Overrides = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<long, Dictionary<string, object?>> Read = new();

        public Dictionary<string, object?>? Get(long id)
        {
            if(Read.TryGetValue(id, out var have))
                return have;
            var o = File.Read(id);
            if(o != null)
                Read[id] = o;
            return o;
        }
    }

    private static Bundle OpenBundle(string folder, string bundle)
    {
        string path = Path.Combine(folder, "abdata", bundle.Replace('/', Path.DirectorySeparatorChar));
        if(!File.Exists(path))
            throw new InvalidOperationException($"abdata/{bundle} wasn't found");
        var b = new Bundle { File = Open(path)?.File ?? throw new InvalidOperationException($"abdata/{bundle} couldn't be read") };
        foreach(var (id, e) in b.File.Objects)
            if(e.ClassId is 91 or 221 && b.Get(id) is { } o)
                (e.ClassId == 91 ? b.Controllers : b.Overrides).TryAdd(o.S("m_Name"), id);
        return b;
    }

    // The clip a controller's state plays (its first, where it blends several).
    private static long ClipOf(Bundle b, string controller, string state, Bundle? baseBundle, string baseController)
    {
        Dictionary<string, object?>? ctrl = null;
        var replaced = new Dictionary<long, long>();
        var from = b;
        if(b.Controllers.TryGetValue(controller, out long cid))
            ctrl = b.Get(cid);
        else if(b.Overrides.TryGetValue(controller, out long oid) && b.Get(oid) is { } over)
        {
            // (an override: the base controller's states, with its own clips in place of theirs)
            foreach(var pair in over.L("m_Clips"))
            {
                long original = (pair as Dictionary<string, object?>).D("m_OriginalClip").I("m_PathID");
                long mine = (pair as Dictionary<string, object?>).D("m_OverrideClip").I("m_PathID");
                if(original != 0 && mine != 0)
                    replaced[original] = mine;
            }
            long baseId = over.D("m_Controller").I("m_PathID");
            if(over.D("m_Controller").I("m_FileID") == 0 && baseId != 0)
                ctrl = b.Get(baseId);
            else if(baseBundle != null && baseBundle.Controllers.TryGetValue(baseController, out long bid))
            {
                ctrl = baseBundle.Get(bid);
                from = baseBundle;
            }
            else if(b.Controllers.TryGetValue(baseController, out long bid2))
                ctrl = b.Get(bid2);
        }
        if(ctrl == null)
            throw new InvalidOperationException($"its controller \"{controller}\" wasn't in the file");
        var clips = ctrl.L("m_AnimationClips").Select(c => (c as Dictionary<string, object?>).I("m_PathID")).ToList();
        var controllerData = D(ctrl.Get("m_Controller"));
        // (the scenes keep a version of each state per body size, named M_, L_ and S_: the middle one first)
        // (and the loops have two versions, 1 and 2: the first)
        foreach(var named in new[] { state, "M_" + state, state + "1", "M_" + state + "1", "L_" + state, "L_" + state + "1", "S_" + state, "S_" + state + "1" })
        foreach(var machine in controllerData.L("m_StateMachineArray"))
            foreach(var st in D(machine).L("m_StateConstantArray"))
            {
                var sd = D(st);
                if((uint)sd.I("m_NameID") != Hash(named))
                    continue;
                foreach(var tree in sd.L("m_BlendTreeConstantArray"))
                    foreach(var node in D(tree).L("m_NodeArray"))
                    {
                        long ci = D(node).I("m_ClipID", 0xFFFFFFFFL);
                        if(ci < 0 || ci >= clips.Count || clips[(int)ci] == 0)
                            continue;
                        long clip = clips[(int)ci];
                        if(replaced.TryGetValue(clip, out long mine))
                            return mine;
                        // (a base controller's clip with no override, in the other file: can't be followed from here)
                        if(from != b)
                            continue;
                        return clip;
                    }
            }
        // (no such state: a clip of that very name, if there is one)
        foreach(var (id, e) in b.File.Objects)
            if(e.ClassId == 74 && b.Get(id) is { } o && o.S("m_Name") == state)
                return id;
        // (what it does have, to see why)
        var tos = new Dictionary<uint, string>();
        foreach(var pair in ctrl.L("m_TOS"))
            if(pair is KeyValuePair<object?, object?> kv)
                tos[(uint)(long)(kv.Key ?? 0L)] = kv.Value as string ?? "";
        var have = new List<string>();
        foreach(var machine in controllerData.L("m_StateMachineArray"))
            foreach(var st in D(machine).L("m_StateConstantArray"))
                have.Add((tos.TryGetValue((uint)D(st).I("m_NameID"), out var sn) ? sn : "?") + ":" + string.Join("/", D(st).L("m_BlendTreeConstantArray").SelectMany(t => D(t).L("m_NodeArray")).Select(nd => D(nd).I("m_ClipID", -1))));
        throw new InvalidOperationException($"\"{state}\" wasn't found in \"{controller}\" ({(b.Overrides.ContainsKey(controller) ? "an override" : "a controller")}, {clips.Count} clips, {replaced.Count} replaced; states: {string.Join(", ", have.Take(40))})");
    }

    private static List<MotionFrame> Frames(Skeleton s, Curves curves, string[][] joints, int count, float fps)
    {
        var values = new float[Math.Max(curves.Total, curves.Used)];
        int n = s.Names.Length;
        var lp = new Vector3[n];
        var ls = new Vector3[n];
        var lq = new Quaternion[n];
        var wp = new Vector3[n];
        var ws = new Vector3[n];
        var wq = new Quaternion[n];
        var bone = new int[(int)Joint.Count];
        for(int j = 0; j < bone.Length; j++)
        {
            bone[j] = -1;
            if(joints[j] != null)
                foreach(var name in joints[j])
                    if(s.ByName.TryGetValue(name, out int at))
                    {
                        bone[j] = at;
                        break;
                    }
        }
        int head = bone[(int)Joint.Head];
        var frames = new List<MotionFrame>(count);
        for(int f = 0; f < count; f++)
        {
            float t = MathF.Min(curves.Start + f / fps, curves.Stop);
            curves.Sample(t, values);
            Array.Copy(s.P, lp, n);
            Array.Copy(s.S, ls, n);
            Array.Copy(s.Q, lq, n);
            foreach(var (b, kind, at) in curves.Bindings)
            {
                switch(kind)
                {
                    case 1: lp[b] = new Vector3(values[at], values[at + 1], values[at + 2]); break;
                    case 2:
                    {
                        var q = new Quaternion(values[at], values[at + 1], values[at + 2], values[at + 3]);
                        if(q.LengthSquared() > 1e-8f)
                            lq[b] = Quaternion.Normalize(q);
                        break;
                    }
                    case 3: ls[b] = new Vector3(values[at], values[at + 1], values[at + 2]); break;
                    case 4:
                        lq[b] = Quaternion.CreateFromYawPitchRoll(values[at + 1] * MathF.PI / 180f, values[at] * MathF.PI / 180f, values[at + 2] * MathF.PI / 180f);
                        break;
                }
            }
            for(int i = 0; i < n; i++)
            {
                int up = s.Parent[i];
                if(up < 0)
                {
                    wp[i] = Vector3.Zero;
                    wq[i] = Quaternion.Identity;
                    ws[i] = Vector3.One;
                    continue;
                }
                wp[i] = wp[up] + Vector3.Transform(ws[up] * lp[i], wq[up]);
                wq[i] = wq[up] * lq[i];
                ws[i] = ws[up] * ls[i];
            }
            var frame = new MotionFrame();
            for(int j = 0; j < bone.Length; j++)
                if(bone[j] >= 0 && float.IsFinite(wp[bone[j]].X) && float.IsFinite(wp[bone[j]].Y) && float.IsFinite(wp[bone[j]].Z))
                {
                    frame.P[j] = wp[bone[j]];
                    frame.V[j] = true;
                }
            if(head >= 0)
            {
                frame.P[(int)Joint.EyeL] = wp[head] + Vector3.Transform(ws[head] * s.EyeL, wq[head]);
                frame.P[(int)Joint.EyeR] = wp[head] + Vector3.Transform(ws[head] * s.EyeR, wq[head]);
                frame.V[(int)Joint.EyeL] = frame.V[(int)Joint.EyeR] = true;
            }
            frames.Add(frame);
        }
        return frames;
    }

    private const float Fps = 30f;

    // One animation (both people's halves, for a scene for two) as a clip.
    private static MotionClip Build(KoiAnim a, Skeleton skeleton, string[][] joints, Func<KoiAnim, Curves> read, out string note)
    {
        var hers = read(a);
        Curves? his = null;
        string missing = "";
        if(a.Partner != null)
        {
            try { his = read(a.Partner); }
            catch(Exception e) { missing = $"; the other person's half couldn't be read ({e.Message})"; }
        }
        float length = MathF.Max(hers.Stop - hers.Start, his == null ? 0f : his.Stop - his.Start);
        int count = Math.Clamp((int)MathF.Round(length * Fps) + 1, 2, 30 * 60 * 10);
        var clip = new MotionClip { Name = a.ClipName, Fps = Fps };
        clip.Frames.AddRange(Frames(skeleton, hers, joints, count, Fps));
        clip.Tracked[0] = count;
        if(his != null)
        {
            clip.SetPeople(2);
            clip.Tracks[1].AddRange(Frames(skeleton, his, joints, count, Fps));
            clip.Tracked[1] = count;
        }
        note = $"{length:0.0} s{(his != null ? ", two people" : "")}, {hers.Bindings.Length} bone curves{missing}";
        return clip;
    }

    // ---- A look at one before converting it

    /// <summary>The animation being shown on the page (null: none), what's happening, and which one was asked for.</summary>
    public static volatile MotionClip? Preview;
    public static volatile string PreviewStatus = "";
    public static volatile KoiAnim? PreviewOf;
    private static readonly Dictionary<string, Bundle> PreviewBundles = new(StringComparer.OrdinalIgnoreCase);
    private static int _previewRun;

    /// <summary>Works an animation out for the page's skeleton view (its clip if it's been converted, else from Koikatsu's files).</summary>
    public static void ShowPreview(KoiAnim a, string folder, string clipDir)
    {
        PreviewOf = a;
        Preview = null;
        PreviewStatus = "Working it out...";
        int run = System.Threading.Interlocked.Increment(ref _previewRun);
        Task.Run(() =>
        {
            try
            {
                string file = Path.Combine(clipDir, a.ClipName + MotionClip.Extension);
                MotionClip clip;
                string note;
                if(File.Exists(file))
                {
                    clip = MotionClip.Load(file);
                    note = $"{clip.Duration:0.0} s{(clip.People > 1 ? ", two people" : "")} (converted)";
                }
                else
                {
                    folder = folder.Trim().Trim('"');
                    var skeleton = ReadSkeleton(folder);
                    Bundle Get(string bundle)
                    {
                        lock(PreviewBundles)
                        {
                            if(PreviewBundles.TryGetValue(bundle, out var have))
                                return have;
                            // (the last two files stay open, so looking through one category is quick)
                            if(PreviewBundles.Count >= 2)
                                PreviewBundles.Clear();
                            PreviewStatus = $"Opening abdata/{bundle} (the big ones take a minute or two)...";
                            return PreviewBundles[bundle] = OpenBundle(folder, bundle);
                        }
                    }
                    Curves Read(KoiAnim x)
                    {
                        var b = Get(x.Bundle);
                        var baseBundle = x.BaseBundle.Length > 0 && !x.BaseBundle.Equals(x.Bundle, StringComparison.OrdinalIgnoreCase) ? Get(x.BaseBundle) : null;
                        long id = ClipOf(b, x.Controller, x.State, baseBundle, x.BaseController);
                        return new Curves(b.Get(id) ?? throw new InvalidOperationException("its clip couldn't be read"), skeleton);
                    }
                    clip = Build(a, skeleton, JointNames(), Read, out note);
                }
                if(run != _previewRun)
                    return; // (another one was asked for meanwhile)
                Preview = clip;
                PreviewStatus = note;
            }
            catch(Exception e)
            {
                if(run == _previewRun)
                    PreviewStatus = "Couldn't show it: " + e.Message;
            }
        });
    }

    /// <summary>Lets go of the files kept open for looking through animations.</summary>
    public static void ClosePreview()
    {
        System.Threading.Interlocked.Increment(ref _previewRun);
        Preview = null;
        PreviewOf = null;
        PreviewStatus = "";
        lock(PreviewBundles)
            PreviewBundles.Clear();
    }

    /// <summary>Converts the chosen animations into clips in the clips folder (a worker thread).</summary>
    public static Task Import(List<KoiAnim> chosen, string folder, string clipDir, Limber.BodyRig.OneClickRig.Progress progress)
        => Task.Run(() =>
        {
            int made = 0;
            try
            {
                folder = folder.Trim().Trim('"');
                var skeleton = ReadSkeleton(folder);
                var joints = JointNames();
                Directory.CreateDirectory(clipDir);
                // (one file at a time: they're big)
                foreach(var group in chosen.GroupBy(a => a.Bundle, StringComparer.OrdinalIgnoreCase))
                {
                    var open = new Dictionary<string, Bundle>(StringComparer.OrdinalIgnoreCase);
                    Bundle Get(string bundle)
                    {
                        if(!open.TryGetValue(bundle, out var b))
                        {
                            progress.Add($"Opening abdata/{bundle}...");
                            open[bundle] = b = OpenBundle(folder, bundle);
                        }
                        return b;
                    }
                    Curves Read(KoiAnim a)
                    {
                        var b = Get(a.Bundle);
                        var baseBundle = a.BaseBundle.Length > 0 && !a.BaseBundle.Equals(a.Bundle, StringComparison.OrdinalIgnoreCase) ? Get(a.BaseBundle) : null;
                        long id = ClipOf(b, a.Controller, a.State, baseBundle, a.BaseController);
                        var clip = b.Get(id) ?? throw new InvalidOperationException("its clip couldn't be read");
                        return new Curves(clip, skeleton);
                    }
                    foreach(var a in group)
                    {
                        try
                        {
                            var clip = Build(a, skeleton, joints, Read, out string note);
                            clip.Save(Path.Combine(clipDir, a.ClipName + MotionClip.Extension));
                            made++;
                            progress.Add($"{a.ClipName}: {note}.");
                        }
                        catch(Exception e)
                        {
                            progress.Add($"{a.ClipName}: couldn't be converted ({e.Message}).");
                            Plugin.Log.Warning(e, "Limber: Koikatsu animation " + a.Key);
                        }
                    }
                }
                progress.Add($"Done: {made} of {chosen.Count} converted. Play them on the Play tab.");
            }
            catch(Exception e)
            {
                progress.Add("Stopped: " + e.Message);
                progress.Failed = true;
                Plugin.Log.Warning(e, "Limber: Koikatsu animations");
            }
            finally
            {
                progress.Done = true;
            }
        });
}
