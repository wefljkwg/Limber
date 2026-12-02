using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Limber.BodyRig;
using Limber.Koi.Props;

namespace Limber.Rig;

/// <summary>One bump map blended into a character's skin: a file made for the same body (a "buff" or "extra tummy" version of its skin, say).</summary>
[Serializable]
public sealed class SkinDetailLayer
{
    public string File { get; set; } = "";
    public float Strength { get; set; } = 1f;
}

/// <summary>
/// Scene > Shaders, a Skin look's "Skin detail": muscle and fold definition from bump maps an artist made for the same
/// body (the other versions of its skin most body mods ship), blended into this character's own copy of its bump map,
/// more or less of each, by body region. The game's own skin shader lights it. The character is drawn again once, when
/// it's turned on; after that every change goes straight into the texture it's wearing.
/// </summary>
[Serializable]
public sealed class SkinDetail
{
    public bool On { get; set; }
    public float Strength { get; set; } = 1f;
    public List<SkinDetailLayer> Layers { get; set; } = new();
    public bool Suggested { get; set; }        // the body mod's other maps have been offered once
    public float Front { get; set; } = 1f;     // belly and chest
    public float Back { get; set; } = 1f;
    public float Hips { get; set; } = 1f;      // hips, groin and butt
    public float Thighs { get; set; } = 1f;
    public float Lower { get; set; } = 1f;     // knees, shins and calves
    public float Arms { get; set; } = 1f;

    public bool Active => On;

    public SkinDetail Clone()
    {
        var c = (SkinDetail)MemberwiseClone();
        c.Layers = (Layers ?? new()).Select(l => new SkinDetailLayer { File = l.File, Strength = l.Strength }).ToList();
        return c;
    }

    /// <summary>What the material depends on: only that it's on (nothing else needs the character drawn again).</summary>
    public string Key() => On ? "d1" : "";

    /// <summary>Everything the texture depends on.</summary>
    public string Stamp() => FormattableString.Invariant($"{Strength:0.###}|{Front:0.###}|{Back:0.###}|{Hips:0.###}|{Thighs:0.###}|{Lower:0.###}|{Arms:0.###}|")
        + string.Join("|", (Layers ?? new()).Select(l => FormattableString.Invariant($"{l.File}*{l.Strength:0.###}")));
}

public static unsafe class SkinDetailBaker
{
    /// <summary>What it's doing, for the page.</summary>
    public static volatile string Status = "";
    /// <summary>Characters to draw again: their own copy of the bump map is ready (taken by the Shaders update).</summary>
    public static readonly ConcurrentQueue<ushort> Redraw = new();

    private sealed class State
    {
        public string Name = "", Id = "", NormReal = "", Suffix = "";
        public ushort Index;
        public SkinDetail? Detail;
        public int W, H;
        public byte[]? Base;                 // the body's own bump map (BGRA)
        public byte[]? Regions;              // six weights a texel (half size), null: not known yet
        public int RW, RH;
        public List<string> Models = new();
        public string Seen = "";
        public long ModelsAt;
        public bool Busy, FileReady, FileMaking;
        public string Blended = "", Uploaded = "", Saved = "";
        public long ChangedAt;
        public byte[][]? Pending;            // the blended map and its smaller copies, waiting to go to the graphics card
        public string PendingStamp = "";
        public byte[]? Latest;               // the last blended map (to save)
        public long Seenat;
    }

    private static readonly ConcurrentDictionary<string, State> States = new();          // by "name|suffix"
    private static readonly ConcurrentDictionary<ushort, string> Names = new();
    private static readonly ConcurrentDictionary<string, SkinDetail> Wanted = new();     // by name
    private static readonly ConcurrentDictionary<string, (long Stamp, int W, int H, byte[] Bgra)> Files = new();

    private static string Plain(string path)
    {
        if (path.StartsWith('|'))
        {
            int end = path.IndexOf('|', 1);
            if (end > 0)
                return path[(end + 1)..];
        }
        return path;
    }

    private static string Hash(string text)
    {
        using var sha = System.Security.Cryptography.SHA1.Create();
        return Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    /// <summary>Whether this is the body's own skin material (not nails, body hair and the like, which have their own textures).</summary>
    public static bool IsBodySkin(string materialPath)
        => Suffix(materialPath) is { Length: > 0 } s
           && !System.Text.RegularExpressions.Regex.IsMatch(s, "pube|finger|toe|nail|hair|pierc|tattoo|fur", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // What follows the body's number in a skin material's name ("a", "bibo", "gen3"...): which of the body's skins it is.
    private static string Suffix(string materialPath)
    {
        var m = System.Text.RegularExpressions.Regex.Match(materialPath, @"mt_c\d{4}b\d{4}_([a-z0-9]+)\.mtrl$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
    }

    private static string DiskOf(string id) => Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders", $"detail_{id}.tex");
    private static string GameOf(string id) => $"chara/limber/shaders/detail_{id}.tex";

    /// <summary>Each update (the game's thread): who has skin detail on, and with what settings.</summary>
    public static void Live(string name, ushort index, SkinDetail? detail)
    {
        Names[index] = name;
        if (detail is { Active: true })
            Wanted[name] = detail;
        else
            Wanted.TryRemove(name, out _);
    }

    /// <summary>The other bump maps in the same folder as the one this character's body wears (most body mods keep their versions together).</summary>
    public static List<string> MapsFor(string name)
    {
        var found = new List<string>();
        // (beside the body's own map, its biggest: not the hands' and feet's)
        long Size(State st)
        {
            try { return Path.IsPathRooted(Plain(st.NormReal)) ? new FileInfo(Plain(st.NormReal)).Length : 0; } catch { return 0; }
        }
        var mine = States.Values.Where(st => st.Name == name && st.NormReal.Length > 0).OrderByDescending(Size).Take(1);
        foreach (var s in mine)
        {
            try
            {
                string real = Plain(s.NormReal);
                if (!Path.IsPathRooted(real))
                    continue;
                foreach (var f in Directory.GetFiles(Path.GetDirectoryName(real)!, "*.tex"))
                    if (!f.Equals(real, StringComparison.OrdinalIgnoreCase) && new FileInfo(f).Length == new FileInfo(real).Length && !found.Contains(f))
                        found.Add(f);
            }
            catch
            {
            }
        }
        return found;
    }

    /// <summary>(research) What's known of each skin being handled.</summary>
    public static string Describe()
        => string.Join("\n  ", States.Values.Select(s => $"{s.Name} #{s.Index} {s.Suffix}: {s.NormReal} {s.W}x{s.H} file {s.FileReady} regions {(s.Regions == null ? "none" : s.Regions.Length.ToString())} blended [{s.Blended}] uploaded [{s.Uploaded}] pending {s.Pending != null} tex {Find(s.Index, s.Id):X}"));

    /// <summary>Where the body's own bump map is (the folder its other versions are looked for in).</summary>
    public static string FolderFor(string name)
    {
        long Size(State st)
        {
            try { return Path.IsPathRooted(Plain(st.NormReal)) ? new FileInfo(Plain(st.NormReal)).Length : 0; } catch { return 0; }
        }
        var s = States.Values.Where(st => st.Name == name && st.NormReal.Length > 0).OrderByDescending(Size).FirstOrDefault();
        return s == null ? "" : Plain(s.NormReal);
    }

    /// <summary>Whether this character's skin has been looked at yet (so its other maps can be listed).</summary>
    public static bool Known(string name) => States.Values.Any(s => s.Name == name && s.NormReal.Length > 0);

    /// <summary>
    /// The skin material pointed at this character's own copy of its bump map (the game's thread). While that copy is
    /// still being written <paramref name="pending"/> is true and the material comes back as it was: the character is
    /// drawn again when it's ready.
    /// </summary>
    public static byte[] Apply(byte[] mtrl, string materialPath, ushort index, SkinDetail d, out bool pending)
    {
        pending = false;
        try
        {
            var textures = MtrlBuilder.Textures(mtrl);
            int at = textures.FindIndex(t => t.Contains("_norm", StringComparison.OrdinalIgnoreCase) || t.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase));
            if (at < 0 || !Names.TryGetValue(index, out var name))
                return mtrl;
            string normGame = textures[at], normReal = normGame;
            try { normReal = Plugin.PluginInterface.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath").InvokeFunc(normGame, index); } catch { }
            string suffix = Suffix(materialPath);
            var s = States.GetOrAdd(name + "|" + suffix, _ => new State { Name = name, Suffix = suffix });
            string id = Hash(name + "|" + suffix + "|" + normReal);
            if (s.Id != id)
            {
                // (another skin under it now: everything about the old one forgotten)
                s.Id = id;
                s.NormReal = normReal;
                s.Base = null;
                s.Regions = null;
                s.Blended = s.Uploaded = s.Saved = s.Seen = "";
                s.Pending = null;
                s.Latest = null;
                s.FileReady = File.Exists(DiskOf(id));
            }
            s.Index = index;
            if (s.FileReady)
            {
                string game = GameOf(id);
                KoiProps.Extra[game] = DiskOf(id);
                textures[at] = game;
                s.Uploaded = "";  // (a fresh texture: filled again)
                return MtrlBuilder.With(mtrl, textures);
            }
            pending = true;
            if (!s.FileMaking)
            {
                s.FileMaking = true;
                Status = "Skin detail: copying the body's bump map...";
                Task.Run(() =>
                {
                    try
                    {
                        LoadBase(s);
                        Save(DiskOf(id), s.Base!, s.W, s.H);
                        s.FileReady = true;
                        Status = "";
                        Redraw.Enqueue(index);
                    }
                    catch (Exception e)
                    {
                        Status = "Skin detail: the body's bump map couldn't be read (" + e.Message + ")";
                        Plugin.Log.Warning(e, "Limber: skin detail");
                    }
                    finally
                    {
                        s.FileMaking = false;
                    }
                });
            }
        }
        catch (Exception e)
        {
            Status = "Skin detail: " + e.Message;
        }
        return mtrl;
    }

    private static (int W, int H, byte[] Bgra) ReadTex(string path)
    {
        string real = Plain(path);
        long stamp = 0;
        if (Path.IsPathRooted(real))
        {
            var info = new FileInfo(real);
            if (!info.Exists)
                throw new FileNotFoundException("not found", real);
            stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
        }
        if (Files.TryGetValue(real, out var have) && have.Stamp == stamp)
            return (have.W, have.H, have.Bgra);
        Lumina.Data.Files.TexFile? tex = Path.IsPathRooted(real)
            ? Plugin.DataManager.GameData.GetFileFromDisk<Lumina.Data.Files.TexFile>(real)
            : Plugin.DataManager.GetFile<Lumina.Data.Files.TexFile>(real);
        if (tex == null)
            throw new InvalidOperationException(Path.GetFileName(real) + " couldn't be read");
        int w = tex.Header.Width, h = tex.Header.Height;
        var bgra = tex.ImageData;
        if (bgra == null || bgra.Length < w * h * 4)
            throw new InvalidOperationException(Path.GetFileName(real) + " couldn't be decoded");
        if (bgra.Length != w * h * 4)
            bgra = bgra.AsSpan(0, w * h * 4).ToArray();
        Files[real] = (stamp, w, h, bgra);
        return (w, h, bgra);
    }

    private static void LoadBase(State s)
    {
        if (s.Base != null)
            return;
        var (w, h, bgra) = ReadTex(s.NormReal);
        s.W = w;
        s.H = h;
        s.Base = bgra;
    }

    private static void Save(string disk, byte[] bgra, int w, int h)
    {
        var rgba = new byte[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = bgra[i + 3];
        }
        Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
        string temp = disk + ".new";
        File.WriteAllBytes(temp, TexWriter.Bgra(rgba, w, h));
        File.Move(temp, disk, true);
    }

    private static bool _tidied;

    // Maps nobody has used for a while: gone (they're big).
    private static void Tidy()
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders"));
            if (!dir.Exists)
                return;
            var files = dir.GetFiles("detail_*.tex").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            for (int i = 0; i < files.Count; i++)
                if (i >= 12 || (DateTime.UtcNow - files[i].LastWriteTimeUtc).TotalDays > 14)
                    try { files[i].Delete(); } catch { }
        }
        catch
        {
        }
    }

    /// <summary>Each update (the game's thread): changed settings blended again, on a worker.</summary>
    public static void Tick()
    {
        if (!_tidied)
        {
            _tidied = true;
            Task.Run(Tidy);
        }
        long now = Environment.TickCount64;
        foreach (var s in States.Values)
        {
            if (!s.FileReady || !Wanted.TryGetValue(s.Name, out var d))
                continue;
            s.Detail = d;
            // which models it wears (for the body regions): once the list has settled
            if (s.Regions == null && now >= s.ModelsAt && !s.Busy)
            {
                s.ModelsAt = now + 500;
                var models = new List<string>();
                try
                {
                    var got = Plugin.PluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([s.Index]);
                    if (got.Length > 0 && got[0] != null)
                        foreach (var k in got[0]!.Keys)
                            if (k.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                                models.Add(k);
                }
                catch
                {
                }
                models.Sort(StringComparer.Ordinal);
                string seen = string.Join("|", models);
                if (models.Count > 0 && seen == s.Seen)
                    s.Models = models;
                s.Seen = seen;
            }
            string stamp = d.Stamp() + (s.Regions != null ? "|r" : s.Models.Count > 0 ? "|m" : "");
            if (s.Busy || stamp == s.Blended)
            {
                // settled for a moment: the file on disk brought up to date (what a later redraw loads)
                if (!s.Busy && s.Saved != s.Blended && s.Latest != null && now - s.ChangedAt > 1500)
                {
                    s.Busy = true;
                    var latest = s.Latest;
                    string saved = s.Blended, id = s.Id;
                    int w = s.W, h = s.H;
                    Task.Run(() =>
                    {
                        try { Save(DiskOf(id), latest, w, h); s.Saved = saved; }
                        catch (Exception e) { Plugin.Log.Warning(e, "Limber: skin detail save"); s.Saved = saved; }
                        finally { s.Busy = false; }
                    });
                }
                continue;
            }
            s.Busy = true;
            s.ChangedAt = now;
            var settings = d.Clone();
            var worn = s.Models.ToList();
            Task.Run(() =>
            {
                try
                {
                    LoadBase(s);
                    if (s.Regions == null && worn.Count > 0)
                    {
                        try { MakeRegions(s, worn); }
                        catch (Exception e) { Plugin.Log.Warning(e, "Limber: skin detail regions"); s.Regions = []; }
                    }
                    var blended = Blend(s, settings, out string note);
                    s.Latest = blended;
                    s.PendingStamp = stamp;
                    s.Pending = Mips(blended, s.W, s.H);
                    s.Blended = stamp;
                    Status = note;
                }
                catch (Exception e)
                {
                    s.Blended = stamp;
                    Status = "Skin detail: " + e.Message;
                }
                finally
                {
                    s.Busy = false;
                }
            });
        }
    }

    private static float S(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    // The body's bump map with each layer's difference from it added, as much as its strength and the region's say.
    private static byte[] Blend(State s, SkinDetail d, out string note)
    {
        int W = s.W, H = s.H;
        var b = s.Base!;
        var o = (byte[])b.Clone();
        note = "";
        var layers = new List<(byte[] Bgra, float Strength)>();
        foreach (var l in d.Layers)
        {
            if (string.IsNullOrWhiteSpace(l.File) || MathF.Abs(l.Strength) < 1e-3f)
                continue;
            try
            {
                var (w, h, bgra) = ReadTex(l.File.Trim().Trim('"'));
                if (w != W || h != H)
                    continue; // (made for another of the body's textures: the hands' and feet's isn't the body's)
                layers.Add((bgra, l.Strength * d.Strength));
            }
            catch (Exception e)
            {
                note = "Skin detail: " + e.Message;
            }
        }
        if (layers.Count == 0)
            return o;
        var reg = s.Regions is { Length: > 0 } ? s.Regions : null;
        int rw = s.RW, rh = s.RH;
        float[] by = [d.Front, d.Back, d.Hips, d.Thighs, d.Lower, d.Arms];
        Parallel.For(0, H, y =>
        {
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                float f = 1f;
                if (reg != null)
                {
                    int r = (Math.Min(y * rh / H, rh - 1) * rw + Math.Min(x * rw / W, rw - 1)) * 6;
                    f = (reg[r] * by[0] + reg[r + 1] * by[1] + reg[r + 2] * by[2] + reg[r + 3] * by[3] + reg[r + 4] * by[4] + reg[r + 5] * by[5]) / 255f;
                }
                float dg = 0f, dr = 0f;
                foreach (var (l, strength) in layers)
                {
                    dg += (l[i + 1] - b[i + 1]) * strength;
                    dr += (l[i + 2] - b[i + 2]) * strength;
                }
                if (dg == 0f && dr == 0f)
                    continue;
                o[i + 1] = (byte)Math.Clamp(MathF.Round(b[i + 1] + dg * f), 0f, 255f);
                o[i + 2] = (byte)Math.Clamp(MathF.Round(b[i + 2] + dr * f), 0f, 255f);
            }
        });
        return o;
    }

    private static byte[] Resize(byte[] src, int w, int h, int W, int H)
    {
        var o = new byte[W * H * 4];
        Parallel.For(0, H, y =>
        {
            float fy = (y + 0.5f) * h / H - 0.5f;
            int y0 = Math.Clamp((int)MathF.Floor(fy), 0, h - 1), y1 = Math.Min(y0 + 1, h - 1);
            float ay = Math.Clamp(fy - y0, 0f, 1f);
            for (int x = 0; x < W; x++)
            {
                float fx = (x + 0.5f) * w / W - 0.5f;
                int x0 = Math.Clamp((int)MathF.Floor(fx), 0, w - 1), x1 = Math.Min(x0 + 1, w - 1);
                float ax = Math.Clamp(fx - x0, 0f, 1f);
                for (int c = 0; c < 4; c++)
                {
                    float top = src[(y0 * w + x0) * 4 + c] * (1 - ax) + src[(y0 * w + x1) * 4 + c] * ax;
                    float bottom = src[(y1 * w + x0) * 4 + c] * (1 - ax) + src[(y1 * w + x1) * 4 + c] * ax;
                    o[(y * W + x) * 4 + c] = (byte)MathF.Round(top * (1 - ay) + bottom * ay);
                }
            }
        });
        return o;
    }

    private static byte[][] Mips(byte[] top, int w, int h)
    {
        var list = new List<byte[]> { top };
        var cur = top;
        while (w > 1 || h > 1)
        {
            int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2);
            var next = new byte[nw * nh * 4];
            int cw = w, ch = h;
            var from = cur;
            Parallel.For(0, nh, y =>
            {
                int y0 = Math.Min(y * 2, ch - 1), y1 = Math.Min(y * 2 + 1, ch - 1);
                for (int x = 0; x < nw; x++)
                {
                    int x0 = Math.Min(x * 2, cw - 1), x1 = Math.Min(x * 2 + 1, cw - 1);
                    for (int c = 0; c < 4; c++)
                        next[(y * nw + x) * 4 + c] = (byte)((from[(y0 * cw + x0) * 4 + c] + from[(y0 * cw + x1) * 4 + c] + from[(y1 * cw + x0) * 4 + c] + from[(y1 * cw + x1) * 4 + c] + 2) >> 2);
                }
            });
            list.Add(next);
            cur = next;
            w = nw;
            h = nh;
        }
        return list.ToArray();
    }

    // ---- Which part of the body each texel is on

    private static Vector3? Joint(List<(MdlRigger.MeshSurface S, MdlRigger.MeshSkin K)> meshes, string a, string b)
    {
        var sum = Vector3.Zero;
        double total = 0;
        foreach (var (s, k) in meshes)
        {
            int ia = Array.IndexOf(k.Bones, a), ib = Array.IndexOf(k.Bones, b);
            if (ia < 0 || ib < 0)
                continue;
            for (int v = 0; v < s.P.Length; v++)
            {
                float wa = 0f, wb = 0f;
                for (int j = 0; j < 8; j++)
                {
                    float w = k.Weights[v * 8 + j];
                    if (w <= 0f)
                        continue;
                    int bone = k.Indices[v * 8 + j];
                    if (bone == ia) wa += w;
                    else if (bone == ib) wb += w;
                }
                float share = wa * wb;
                if (share > 0f)
                {
                    sum += s.P[v] * share;
                    total += share;
                }
            }
        }
        return total > 1e-4 ? sum / (float)total : null;
    }

    private static readonly System.Text.RegularExpressions.Regex ArmBone = new("ude|j_te_|hito|naka|kusu|j_ko_|oya|n_hte|buki", System.Text.RegularExpressions.RegexOptions.Compiled);

    // How much of each vertex is an arm or a hand.
    private static float[] ArmShare(MdlRigger.MeshSurface s, MdlRigger.MeshSkin k)
    {
        var arm = k.Bones.Select(b => ArmBone.IsMatch(b)).ToArray();
        var share = new float[s.P.Length];
        for (int v = 0; v < share.Length; v++)
        {
            float a = 0f, all = 0f;
            for (int j = 0; j < 8; j++)
            {
                int at = v * 8 + j;
                if (at >= k.Weights.Length)
                    break;
                float w = k.Weights[at];
                if (w <= 0f)
                    continue;
                all += w;
                int bone = k.Indices[at];
                if (bone < arm.Length && arm[bone])
                    a += w;
            }
            share[v] = all > 1e-5f ? a / all : 0f;
        }
        return share;
    }

    // Six weights a texel (front of the torso, back, hips and butt, thighs, lower legs, arms), at half the map's size.
    private static void MakeRegions(State s, List<string> models)
    {
        var meshes = new List<(MdlRigger.MeshSurface S, MdlRigger.MeshSkin K)>();
        foreach (var model in models)
        {
            var data = Limber.UI.LimberTab.ReadModelFile(model);
            if (data == null)
                continue;
            try
            {
                var skins = MdlRigger.Skin(data, 0).ToDictionary(k => k.Mesh);
                foreach (var surface in MdlRigger.Surfaces(data))
                    if (IsBodySkin(surface.Material) && skins.TryGetValue(surface.Mesh, out var k))
                        meshes.Add((surface, k));
            }
            catch
            {
            }
        }
        var hipL = Joint(meshes, "j_kosi", "j_asi_a_l");
        var hipR = Joint(meshes, "j_kosi", "j_asi_a_r");
        if (hipL == null || hipR == null)
        {
            s.Regions = [];
            return;
        }
        float hipY = (hipL.Value.Y + hipR.Value.Y) * 0.5f;
        float kneeY = ((Joint(meshes, "j_asi_a_l", "j_asi_b_l") ?? hipL.Value - new Vector3(0f, 0.36f, 0f)).Y
                       + (Joint(meshes, "j_asi_a_r", "j_asi_b_r") ?? hipR.Value - new Vector3(0f, 0.36f, 0f)).Y) * 0.5f;
        int W = Math.Max(1, s.W / 2), H = Math.Max(1, s.H / 2);
        var reg = new byte[W * H * 6];
        var covered = new byte[W * H];
        foreach (var (surface, k) in meshes)
        {
            if (Suffix(surface.Material) != s.Suffix)
                continue; // (another of the body's skins: its own texture)
            var arm = ArmShare(surface, k);
            var tris = surface.Triangles;
            Parallel.For(0, tris.Length / 3, ti =>
            {
                int i0 = tris[ti * 3], i1 = tris[ti * 3 + 1], i2 = tris[ti * 3 + 2];
                if (i0 >= surface.P.Length || i1 >= surface.P.Length || i2 >= surface.P.Length)
                    return;
                Vector2 u0 = surface.UV[i0], u1 = surface.UV[i1], u2 = surface.UV[i2];
                var shift = new Vector2(MathF.Floor(MathF.Min(u0.X, MathF.Min(u1.X, u2.X))), MathF.Floor(MathF.Min(u0.Y, MathF.Min(u1.Y, u2.Y))));
                u0 -= shift; u1 -= shift; u2 -= shift;
                float x0 = u0.X * W, y0 = u0.Y * H, x1 = u1.X * W, y1 = u1.Y * H, x2 = u2.X * W, y2 = u2.Y * H;
                float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
                if (MathF.Abs(area) < 1e-9f)
                    return;
                int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2)))), maxX = Math.Min(W - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
                int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2)))), maxY = Math.Min(H - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
                for (int py = minY; py <= maxY; py++)
                    for (int px = minX; px <= maxX; px++)
                    {
                        float fx = px + 0.5f, fy = py + 0.5f;
                        float w0 = ((x1 - fx) * (y2 - fy) - (x2 - fx) * (y1 - fy)) / area;
                        float w1 = ((x2 - fx) * (y0 - fy) - (x0 - fx) * (y2 - fy)) / area;
                        float w2 = 1f - w0 - w1;
                        if (w0 < -0.05f || w1 < -0.05f || w2 < -0.05f)
                            continue;
                        float y = surface.P[i0].Y * w0 + surface.P[i1].Y * w1 + surface.P[i2].Y * w2;
                        float nz = surface.N[i0].Z * w0 + surface.N[i1].Z * w1 + surface.N[i2].Z * w2;
                        float wArm = Math.Clamp(arm[i0] * w0 + arm[i1] * w1 + arm[i2] * w2, 0f, 1f);
                        float a = S((y - (kneeY + 0.06f)) / 0.06f), b = S((y - (hipY - 0.10f)) / 0.08f), c = S((y - (hipY + 0.08f)) / 0.06f);
                        float front = S((nz + 0.3f) / 0.6f), body = 1f - wArm;
                        int at = (py * W + px) * 6;
                        reg[at] = (byte)(255f * body * a * b * c * front);
                        reg[at + 1] = (byte)(255f * body * a * b * c * (1f - front));
                        reg[at + 2] = (byte)(255f * body * a * b * (1f - c));
                        reg[at + 3] = (byte)(255f * body * a * (1f - b));
                        reg[at + 4] = (byte)(255f * body * (1f - a));
                        reg[at + 5] = (byte)(255f * wArm);
                        covered[py * W + px] = 1;
                    }
            });
        }
        // (past each piece's edge: its edge's weights, so nothing shows at the seams)
        for (int pass = 0; pass < 8; pass++)
        {
            var was = (byte[])covered.Clone();
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int at = y * W + x;
                    if (was[at] != 0)
                        continue;
                    int from = x > 0 && was[at - 1] != 0 ? at - 1 : x < W - 1 && was[at + 1] != 0 ? at + 1
                        : y > 0 && was[at - W] != 0 ? at - W : y < H - 1 && was[at + W] != 0 ? at + W : -1;
                    if (from < 0)
                        continue;
                    Buffer.BlockCopy(reg, from * 6, reg, at * 6, 6);
                    covered[at] = 1;
                }
        }
        s.RW = W;
        s.RH = H;
        s.Regions = reg;
    }

    // ---- Into the texture the character is wearing (the drawing thread)

    private struct TexDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    private static nint V(nint obj, int index) => ((nint*)*(nint*)obj)[index];

    // The character's loaded texture whose file is this one.
    private static nint Find(ushort index, string id)
    {
        var obj = Plugin.ObjectTable[index];
        if (obj == null || obj.Address == 0)
            return 0;
        var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
        var cb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)native->DrawObject;
        if (cb == null || cb->Models == null)
            return 0;
        string want = "detail_" + id;
        for (int m = 0; m < cb->SlotCount && m < 64; m++)
        {
            var model = cb->Models[m];
            if (model == null || model->Materials == null)
                continue;
            for (int k = 0; k < model->MaterialCount && k < 32; k++)
            {
                var material = model->Materials[k];
                if (material == null || material->Textures == null)
                    continue;
                for (int t = 0; t < material->TextureCount && t < 16; t++)
                {
                    var handle = material->Textures[t].Texture;
                    if (handle == null || handle->Texture == null)
                        continue;
                    if (handle->FileName.ToString().Contains(want, StringComparison.OrdinalIgnoreCase))
                        return (nint)handle->Texture->D3D11Texture2D;
                }
            }
        }
        return 0;
    }

    /// <summary>Each frame, on the drawing thread: blended maps written into the textures being worn.</summary>
    public static void Upload()
    {
        if (States.IsEmpty)
            return;
        foreach (var s in States.Values)
        {
            var pending = s.Pending;
            string stamp = s.PendingStamp;
            if (pending == null || !s.FileReady || s.Uploaded == stamp)
                continue;
            try
            {
                nint tex = Find(s.Index, s.Id);
                if (tex == 0)
                    continue; // (not loaded yet: next frame)
                TexDesc desc;
                ((delegate* unmanaged[Stdcall]<nint, TexDesc*, void>)V(tex, 10))(tex, &desc);
                if (desc.Width != s.W || desc.Height != s.H)
                    continue;
                var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
                nint c = device == null ? 0 : (nint)device->D3D11DeviceContext;
                if (c == 0)
                    continue;
                int w = s.W, h = s.H;
                for (int mip = 0; mip < pending.Length && mip < desc.MipLevels; mip++)
                {
                    fixed (byte* p = pending[mip])
                        ((delegate* unmanaged[Stdcall]<nint, nint, uint, void*, void*, uint, uint, void>)V(c, 48))(c, tex, (uint)mip, null, p, (uint)(w * 4), 0);
                    w = Math.Max(1, w / 2);
                    h = Math.Max(1, h / 2);
                }
                s.Uploaded = stamp;
                if (s.Pending == pending)
                    s.Pending = null;
            }
            catch (Exception e)
            {
                s.Uploaded = stamp;
                Plugin.Log.Warning(e, "Limber: skin detail upload");
            }
        }
    }
}
