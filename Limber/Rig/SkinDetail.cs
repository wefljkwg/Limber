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

/// <summary>
/// Scene > Shaders, a Skin look's "Skin detail": creases, folds and muscle lines put into the body's own bump map (a
/// private copy of it, on that character's private copy of its skin material), so the game's own skin shader lights
/// them, as Koikatsu's body detail maps do. Each feature has its own strength.
/// </summary>
[Serializable]
public sealed class SkinDetail
{
    public bool On { get; set; }
    public int Source { get; set; }            // 0: worked out from the body's own mesh; 1: from Koikatsu's detail map
    public float Strength { get; set; } = 1f;
    public float HipLines { get; set; } = 1f;
    public float BellyFold { get; set; } = 1f;
    public float UpperBelly { get; set; } = 0.6f;
    public float Abs { get; set; } = 0.4f;
    public float Thighs { get; set; } = 0.8f;
    public float Knees { get; set; } = 1f;
    public float Shins { get; set; } = 0.7f;
    public float ButtCrease { get; set; } = 0.8f;
    public float Back { get; set; } = 0.6f;
    public int Type { get; set; } = 2;         // Koikatsu's map: 1 muscular, 2 soft, 3 toned

    public bool Active => On && Strength > 1e-3f;

    public SkinDetail Clone() => (SkinDetail)MemberwiseClone();

    public string Key() => Active
        ? FormattableString.Invariant($"d{Source}.{Type}|{Strength:0.##}|{HipLines:0.##}|{BellyFold:0.##}|{UpperBelly:0.##}|{Abs:0.##}|{Thighs:0.##}|{Knees:0.##}|{Shins:0.##}|{ButtCrease:0.##}|{Back:0.##}")
        : "";
}

public static class SkinDetailBaker
{
    /// <summary>What it's doing, for the page.</summary>
    public static volatile string Status = "";
    /// <summary>(research) The bump map's green the other way up.</summary>
    public static bool FlipGreen;
    /// <summary>Characters to draw again: their detail has just been made (taken by the Shaders update).</summary>
    public static readonly ConcurrentQueue<ushort> Redraw = new();

    private static readonly ConcurrentDictionary<string, byte> Running = new(), Failed = new();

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

    private static string Stamp(string path)
    {
        try
        {
            string p = Plain(path);
            if (Path.IsPathRooted(p))
            {
                var info = new FileInfo(p);
                if (info.Exists)
                    return (info.LastWriteTimeUtc.Ticks ^ info.Length).ToString("x");
            }
        }
        catch
        {
        }
        return "0";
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

    /// <summary>
    /// The skin material with its bump map swapped for one with the detail in it (the game's thread). While that map is
    /// still being made <paramref name="pending"/> is true and the material comes back as it was: the character is drawn
    /// again when it's ready.
    /// </summary>
    public static byte[] Apply(byte[] mtrl, string materialPath, ushort index, SkinDetail d, out bool pending)
    {
        pending = false;
        try
        {
            var textures = MtrlBuilder.Textures(mtrl);
            int at = textures.FindIndex(t => t.Contains("_norm", StringComparison.OrdinalIgnoreCase) || t.EndsWith("_n.tex", StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                Status = "Skin detail: this skin material has no bump map.";
                return mtrl;
            }
            string normGame = textures[at], normReal = normGame;
            try { normReal = Plugin.PluginInterface.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath").InvokeFunc(normGame, index); } catch { }
            string suffix = Suffix(materialPath);
            string pre = Hash(normReal + Stamp(normReal) + "|" + d.Key() + (FlipGreen ? "|f" : "") + "|" + suffix + "|v7");
            var who = (index, pre);
            // (which models it wears is only known once it's drawn: asked a little later, see Tick)
            Waiting.TryAdd(who, new Request(index, pre, normReal, suffix, d.Clone(), Environment.TickCount64 + 400, 0));
            if (Known.TryGetValue(who, out var id))
            {
                string disk = DiskOf(id), game = GameOf(id);
                if (File.Exists(disk))
                {
                    KoiProps.Extra[game] = disk;
                    textures[at] = game;
                    return MtrlBuilder.With(mtrl, textures);
                }
            }
            if (!Failed.ContainsKey(index + pre))
                pending = true;
        }
        catch (Exception e)
        {
            Status = "Skin detail: " + e.Message;
        }
        return mtrl;
    }

    private sealed record Request(ushort Index, string Pre, string NormReal, string Suffix, SkinDetail Detail, long At, int Tries, string Seen = "");

    private static readonly ConcurrentDictionary<(ushort, string), Request> Waiting = new();
    private static readonly ConcurrentDictionary<(ushort, string), string> Known = new();

    private static string DiskOf(string id) => Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders", $"detail_{id}.tex");
    private static string GameOf(string id) => $"chara/limber/shaders/detail_{id}.tex";

    private static bool _tidied;

    // Old maps nobody has used for a while: gone (they're big), the newest few kept so nothing is made twice.
    private static void Tidy()
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders"));
            if (!dir.Exists)
                return;
            var files = dir.GetFiles("detail_*.tex").OrderByDescending(f => f.LastAccessTimeUtc > f.LastWriteTimeUtc ? f.LastAccessTimeUtc : f.LastWriteTimeUtc).ToList();
            for (int i = 0; i < files.Count; i++)
                if (i >= 12 || (DateTime.UtcNow - files[i].LastWriteTimeUtc).TotalDays > 14)
                    try { files[i].Delete(); } catch { }
        }
        catch
        {
        }
    }

    /// <summary>Each update (the game's thread): the characters whose detail was asked for, once their models are known.</summary>
    public static void Tick()
    {
        if (!_tidied)
        {
            _tidied = true;
            Task.Run(Tidy);
        }
        if (Waiting.IsEmpty)
            return;
        long now = Environment.TickCount64;
        foreach (var (who, r) in Waiting.ToArray())
        {
            if (now < r.At)
                continue;
            var models = new List<string>();
            try
            {
                var got = Plugin.PluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([r.Index]);
                if (got.Length > 0 && got[0] != null)
                    foreach (var k in got[0]!.Keys)
                        if (k.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                            models.Add(k);
            }
            catch
            {
            }
            if (models.Count == 0)
            {
                // (not drawn yet: asked again, for a while)
                if (r.Tries < 40)
                    Waiting[who] = r with { At = now + 500, Tries = r.Tries + 1 };
                else
                    Waiting.TryRemove(who, out _);
                continue;
            }
            models.Sort(StringComparer.Ordinal);
            string seen = string.Join("|", models);
            if (seen != r.Seen && r.Tries < 40)
            {
                // (still loading: only once it has the same models twice running)
                Waiting[who] = r with { At = now + 400, Tries = r.Tries + 1, Seen = seen };
                continue;
            }
            Waiting.TryRemove(who, out _);
            string id = Hash(r.Pre + "|" + string.Join("|", models.Select(m => Plain(m) + Stamp(m))));
            if (Known.TryGetValue(who, out var have) && have == id)
                continue;
            string disk = DiskOf(id);
            Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
            if (File.Exists(disk))
            {
                Known[who] = id;
                Redraw.Enqueue(r.Index);
                continue;
            }
            if (!Running.TryAdd(id, 0))
            {
                Waiting[who] = r with { At = now + 500 };
                continue;
            }
            Status = "Skin detail: working it out...";
            Task.Run(() =>
            {
                try
                {
                    string note = Bake(r.NormReal, models, r.Detail, disk, r.Suffix);
                    Known[who] = id;
                    Failed.TryRemove(r.Index + r.Pre, out _);
                    Status = "Skin detail: " + note;
                    Redraw.Enqueue(r.Index);
                }
                catch (Exception e)
                {
                    Failed[r.Index + r.Pre] = 0;
                    Status = "Skin detail couldn't be made: " + e.Message;
                    Plugin.Log.Warning(e, "Limber: skin detail");
                }
                finally
                {
                    Running.TryRemove(id, out _);
                }
            });
        }
    }


    // ---- The body's landmarks, from where its bones' weights meet

    private sealed class Body
    {
        public Vector3 HipL, HipR, KneeL, KneeR, AnkleL, AnkleR;
        public float WaistY, ChestY, NeckY;
        public float Cx, Hy, Hw;
    }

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

    private static float S(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    private static float G(float d, float w) => MathF.Exp(-(d * d) / (w * w));

    private static float Seg(float px, float py, float ax, float ay, float bx, float by)
    {
        float vx = bx - ax, vy = by - ay, wx = px - ax, wy = py - ay;
        float t = Math.Clamp((wx * vx + wy * vy) / MathF.Max(vx * vx + vy * vy, 1e-9f), 0f, 1f);
        float dx = wx - vx * t, dy = wy - vy * t;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    // The detail as a height over the skin (metres; below 0: a crease), at a point of the body at rest facing n.
    private static float Height(Body b, SkinDetail d, Vector3 p, Vector3 n)
    {
        float h = 0f;
        float front = S(n.Z / 0.45f), back = S(-n.Z / 0.45f);
        float x = p.X - b.Cx, y = p.Y, ax = MathF.Abs(x), hw = b.Hw, hy = b.Hy;
        if (front > 0f)
        {
            if (d.HipLines > 0f && y > hy - 0.10f && y < hy + 0.14f && ax < hw * 2.4f)
                {
                // (soft, and fading out towards the hip bone and towards the middle: not one hard V)
                float along = Math.Clamp((hw * 1.6f - ax) / (hw * 1.5f), 0f, 1f);
                h -= 0.0019f * d.HipLines * G(Seg(ax, y, hw * 1.6f, hy + 0.09f, hw * 0.10f, hy - 0.06f), 0.016f) * S(along / 0.25f) * S((1f - along) / 0.3f) * front;
            }
            if (d.BellyFold > 0f && ax < hw * 1.7f && y > hy && y < hy + 0.2f)
            {
                float q = ax / (hw * 1.4f);
                float yc = hy + 0.07f + 0.035f * q * q;
                float fade = S((hw * 1.6f - ax) / (hw * 0.5f));
                h -= 0.0018f * d.BellyFold * G(y - yc, 0.010f) * fade * front;
                float bx = ax / (hw * 1.2f), by = (y - (yc + 0.045f)) / 0.04f;
                h += 0.0020f * d.BellyFold * MathF.Exp(-(bx * bx + by * by)) * front;
            }
            if (d.UpperBelly > 0f && ax < hw * 1.3f && MathF.Abs(y - (b.WaistY + 0.05f)) < 0.08f)
            {
                float q = ax / hw;
                float yc = b.WaistY + 0.045f + 0.02f * q * q;
                h -= 0.0013f * d.UpperBelly * G(y - yc, 0.009f) * S((hw * 1.2f - ax) / (hw * 0.4f)) * front;
            }
            if (d.Abs > 0f && y > hy + 0.10f && y < b.ChestY + 0.07f && ax < hw * 1.2f)
            {
                float vf = S((y - (hy + 0.10f)) / 0.03f) * S((b.ChestY + 0.07f - y) / 0.03f);
                h -= 0.0012f * d.Abs * G(ax, 0.008f) * vf * front;
                h -= 0.0009f * d.Abs * G(ax - hw * 0.62f, 0.009f) * vf * front;
                for (int k = 0; k < 3; k++)
                {
                    float yk = b.WaistY + (b.ChestY + 0.03f - b.WaistY) * (k / 2f);
                    h -= 0.0008f * d.Abs * G(y - yk, 0.007f) * S((hw * 0.6f - ax) / 0.02f) * S((ax - 0.006f) / 0.01f) * front;
                }
            }
        }
        // the legs (each by its own side)
        bool left = (x >= 0f) == (b.HipL.X >= b.Cx);
        var hip = left ? b.HipL : b.HipR;
        var knee = left ? b.KneeL : b.KneeR;
        var ankle = left ? b.AnkleL : b.AnkleR;
        float s = hip.X >= b.Cx ? 1f : -1f;
        if (y < hip.Y + 0.02f && y > ankle.Y)
        {
            if (d.Thighs > 0f && front > 0f && y > knee.Y)
            {
                float t = (hip.Y - y) / MathF.Max(hip.Y - knee.Y, 0.05f);
                h -= 0.0012f * d.Thighs * G(Seg(p.X, y, hip.X + s * 0.035f, hip.Y - 0.02f, knee.X - s * 0.03f, knee.Y + 0.055f), 0.012f) * S(t / 0.2f) * front;
                float tx = (p.X - (knee.X - s * 0.028f)) / 0.03f, ty = (y - (knee.Y + 0.075f)) / 0.04f;
                h += 0.0016f * d.Thighs * MathF.Exp(-(tx * tx + ty * ty)) * front;
                float ox = (p.X - (knee.X + s * 0.03f)) / 0.03f, oy = (y - (knee.Y + 0.10f)) / 0.05f;
                h += 0.0012f * d.Thighs * MathF.Exp(-(ox * ox + oy * oy)) * front;
            }
            if (d.Knees > 0f && front > 0f && MathF.Abs(y - knee.Y) < 0.12f)
            {
                float dx = p.X - knee.X, dy = y - (knee.Y + 0.005f);
                float r2 = (dx * dx + dy * dy) / (0.028f * 0.028f);
                h += 0.0026f * d.Knees * (MathF.Exp(-r2) - 0.55f * MathF.Exp(-r2 / 3.2f)) * front;
                for (int sg = -1; sg <= 1; sg += 2)
                {
                    float ddx = p.X - (knee.X + sg * 0.02f), ddy = y - (knee.Y - 0.038f);
                    h -= 0.0010f * d.Knees * MathF.Exp(-(ddx * ddx + ddy * ddy) / (0.011f * 0.011f)) * front;
                }
            }
            if (d.Shins > 0f && y < knee.Y - 0.04f && y > ankle.Y + 0.03f)
            {
                if (front > 0f)
                {
                    float q = Seg(p.X, y, knee.X - s * 0.004f, knee.Y - 0.05f, ankle.X - s * 0.004f, ankle.Y + 0.04f) / 0.009f;
                    h += 0.0012f * d.Shins * (MathF.Exp(-q * q) - 0.5f * MathF.Exp(-q * q / 4f)) * front;
                }
                if (back > 0f)
                {
                    float vf = S((knee.Y - 0.05f - y) / 0.03f) * S((y - (knee.Y - 0.24f)) / 0.05f);
                    h -= 0.0011f * d.Shins * G(p.X - knee.X, 0.009f) * vf * back;
                }
            }
        }
        if (back > 0f)
        {
            if (d.ButtCrease > 0f && y < hy + 0.02f && y > hy - 0.16f)
            {
                float xc = hw * 0.95f;
                float yc = hy - 0.085f + 6f * (ax - xc) * (ax - xc);
                float fade = S((ax - 0.012f) / 0.02f) * S((hw * 2.0f - ax) / 0.04f);
                h -= 0.0022f * d.ButtCrease * G(y - yc, 0.011f) * fade * back;
            }
            if (d.Back > 0f)
            {
                if (y > hy + 0.06f && y < b.NeckY)
                    h -= 0.0016f * d.Back * G(ax, 0.013f) * S((y - (hy + 0.06f)) / 0.04f) * S((b.NeckY - y) / 0.05f) * back;
                float ddx = ax - hw * 0.42f, ddy = y - (hy + 0.085f);
                h -= 0.0013f * d.Back * MathF.Exp(-(ddx * ddx + ddy * ddy) / (0.012f * 0.012f)) * back;
            }
        }
        return h;
    }

    // ---- Koikatsu's own detail maps, carried over onto this body

    /// <summary>Koikatsu's folder (from the settings).</summary>
    public static Func<string> KoikatsuFolder = () => "";

    // A body measured the same way whichever game it's from: how far up it a point is (by its landmarks: floor, ankle,
    // knee, hip, waist, chest, neck) and how far across its torso or its leg.
    private sealed class Frame
    {
        public const int Bins = 128;
        public const float SMin = -0.2f, SMax = 6.4f;
        public readonly float[] L = new float[7];
        public float Cx;
        private readonly float[] _torso = new float[Bins];
        private readonly float[][] _lo = [new float[Bins], new float[Bins]], _hi = [new float[Bins], new float[Bins]];
        private readonly bool[] _torsoHas = new bool[Bins];
        private readonly bool[][] _legHas = [new bool[Bins], new bool[Bins]];

        public float S(float y)
        {
            for (int i = 0; i < 6; i++)
                if (y < L[i + 1] || i == 5)
                    return Math.Clamp(i + (y - L[i]) / MathF.Max(L[i + 1] - L[i], 1e-4f), SMin, SMax);
            return SMax;
        }

        private static float Bin(float s) => (s - SMin) / (SMax - SMin) * (Bins - 1);

        public void Add(Vector3 p)
        {
            float s = S(p.Y);
            int bin = Math.Clamp((int)MathF.Round(Bin(s)), 0, Bins - 1);
            if (s >= 3f)
            {
                _torso[bin] = MathF.Max(_torso[bin], MathF.Abs(p.X - Cx));
                _torsoHas[bin] = true;
            }
            else
            {
                int side = p.X > Cx ? 0 : 1;
                if (!_legHas[side][bin])
                {
                    _lo[side][bin] = _hi[side][bin] = p.X;
                    _legHas[side][bin] = true;
                }
                _lo[side][bin] = MathF.Min(_lo[side][bin], p.X);
                _hi[side][bin] = MathF.Max(_hi[side][bin], p.X);
            }
        }

        private static void Fill(float[] a, bool[] has)
        {
            int first = Array.IndexOf(has, true);
            if (first < 0)
                return;
            int last = Array.LastIndexOf(has, true);
            for (int i = 0; i < first; i++) a[i] = a[first];
            for (int i = last + 1; i < a.Length; i++) a[i] = a[last];
            int prev = first;
            for (int i = first + 1; i <= last; i++)
            {
                if (!has[i])
                    continue;
                for (int j = prev + 1; j < i; j++)
                    a[j] = a[prev] + (a[i] - a[prev]) * ((j - prev) / (float)(i - prev));
                prev = i;
            }
            for (int pass = 0; pass < 2; pass++)
            {
                var c = (float[])a.Clone();
                for (int i = 1; i < a.Length - 1; i++)
                    a[i] = (c[i - 1] + 2f * c[i] + c[i + 1]) * 0.25f;
            }
        }

        public void Finish()
        {
            // (legs are only legs below the hips, the torso only above)
            int hip = (int)MathF.Ceiling(Bin(3f));
            var th = (bool[])_torsoHas.Clone();
            for (int i = 0; i < hip && i < Bins; i++) th[i] = false;
            // (above the armpits the arms are in the way: as wide as just under them)
            int pit = (int)Bin(4.45f);
            for (int i = pit + 1; i < Bins; i++)
            {
                th[i] = true;
                _torso[i] = _torso[pit];
            }
            Fill(_torso, th);
            for (int side = 0; side < 2; side++)
            {
                var lh = (bool[])_legHas[side].Clone();
                for (int i = hip; i < Bins; i++) lh[i] = false;
                Fill(_lo[side], lh);
                Fill(_hi[side], lh);
            }
        }

        private static float At(float[] a, float s)
        {
            float f = Math.Clamp(Bin(s), 0f, Bins - 1.001f);
            int i = (int)f;
            return a[i] + (a[i + 1] - a[i]) * (f - i);
        }

        /// <summary>Which part a point is on (0 torso, 1 and 2 the legs) and how far across it (-1..1).</summary>
        public (int Region, float X) Rel(Vector3 p, float s, int region = -1)
        {
            if (region < 0)
                region = s >= 3f ? 0 : p.X > Cx ? 1 : 2;
            if (region == 0)
                return (0, (p.X - Cx) / MathF.Max(At(_torso, s), 0.01f));
            float lo = At(_lo[region - 1], s), hi = At(_hi[region - 1], s);
            return (region, (p.X - (lo + hi) * 0.5f) / MathF.Max((hi - lo) * 0.5f, 0.01f));
        }
    }

    private sealed class KoiDetail
    {
        private const int GW = 160, GH = 640;
        private const float XMax = 1.2f;
        private readonly float[] _u = new float[6 * GW * GH], _v = new float[6 * GW * GH], _z = new float[6 * GW * GH];
        private readonly Vector3[] _t = new Vector3[6 * GW * GH], _b = new Vector3[6 * GW * GH];
        private readonly byte[] _ok = new byte[6 * GW * GH];
        private readonly Texture _map;

        private static KoiDetail? _body;
        private static readonly Dictionary<int, Texture> Maps = new();
        private static (Vector3[] P, Vector2[] UV, int[] I)? _mesh;
        private static readonly object Gate = new();

        private static Dictionary<string, byte[]> Open(string name, out SerializedFile file)
        {
            string folder = KoikatsuFolder().Trim().Trim('"');
            if (folder.Length == 0)
                throw new InvalidOperationException("Koikatsu's folder isn't set (Koikatsu > Import props)");
            string path = Path.Combine(folder, "abdata", "chara", name);
            if (!File.Exists(path))
                throw new InvalidOperationException($"abdata/chara/{name} wasn't found in Koikatsu's folder");
            var files = UnityFs.Open(File.ReadAllBytes(path));
            foreach (var (n, bytes) in files)
                if (!n.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && !n.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                {
                    file = new SerializedFile(bytes);
                    return files;
                }
            throw new InvalidOperationException($"{name} couldn't be read");
        }

        public static KoiDetail Get(int type)
        {
            lock (Gate)
            {
                type = Math.Clamp(type, 1, 3);
                if (!Maps.TryGetValue(type, out var map))
                {
                    var files = Open("mt_body_detail_00.unity3d", out var sf);
                    foreach (var (id, e) in sf.Objects)
                    {
                        if (e.ClassId != 28)
                            continue;
                        var o = sf.Read(id);
                        if (o == null || o.S("m_Name") != $"cf_body_0{type}_n")
                            continue;
                        map = Texture.Decode(o, files);
                        break;
                    }
                    if (map == null)
                        throw new InvalidOperationException($"Koikatsu's detail map cf_body_0{type}_n couldn't be read");
                    Maps[type] = map;
                }
                if (_mesh == null)
                {
                    Open("oo_base.unity3d", out var sf);
                    MeshData? best = null;
                    foreach (var (id, e) in sf.Objects)
                    {
                        if (e.ClassId != 43)
                            continue;
                        var o = sf.Read(id);
                        if (o == null || o.S("m_Name") != "o_body_a")
                            continue;
                        var m = MeshData.Read(o);
                        if (m != null && m.UV.Length == m.P.Length && (best == null || m.P.Length > best.P.Length))
                            best = m;
                    }
                    if (best == null)
                        throw new InvalidOperationException("Koikatsu's body (o_body_a in oo_base) couldn't be read");
                    _mesh = (best.P, best.UV, best.Indices);
                }
                return new KoiDetail(map, _mesh.Value);
            }
        }

        private readonly Frame _frame = new();

        private KoiDetail(Texture map, (Vector3[] P, Vector2[] UV, int[] I) mesh)
        {
            _map = map;
            var (p, uv, ix) = mesh;
            // Koikatsu's female body's landmarks (it's always the same body), from its floor
            float floor = p.Min(v => v.Y);
            float[] rel = [0f, 0.063f, 0.523f, 0.915f, 1.115f, 1.193f, 1.4495f];
            for (int i = 0; i < 7; i++)
                _frame.L[i] = floor + rel[i];
            _frame.Cx = 0f;
            foreach (var v in p)
                if (MathF.Abs(v.X) < 0.24f) // (its arms are straight out: not the body's width)
                    _frame.Add(v);
            _frame.Finish();
            Array.Fill(_z, float.NaN);
            var gx = new float[3];
            var gy = new float[3];
            var pp = new Vector3[3];
            for (int t = 0; t + 2 < ix.Length; t += 3)
            {
                int i0 = ix[t], i1 = ix[t + 1], i2 = ix[t + 2];
                Vector3 p0 = p[i0], p1 = p[i1], p2 = p[i2];
                var c = (p0 + p1 + p2) / 3f;
                if (MathF.Abs(c.X) > 0.26f && c.Y > _frame.L[5])
                    continue; // (an arm)
                var normal = Vector3.Cross(p1 - p0, p2 - p0);
                if (normal.LengthSquared() < 1e-16f)
                    continue;
                // (which way round its triangles go: by which way the chest's faces face, see Winding)
                normal *= Winding(p, ix);
                int face = normal.Z >= 0f ? 0 : 1;
                Vector2 u0 = uv[i0], u1 = uv[i1], u2 = uv[i2];
                float du1 = u1.X - u0.X, dv1 = u1.Y - u0.Y, du2 = u2.X - u0.X, dv2 = u2.Y - u0.Y;
                float det = du1 * dv2 - du2 * dv1;
                if (MathF.Abs(det) < 1e-12f)
                    continue;
                var T = ((p1 - p0) * dv2 - (p2 - p0) * dv1) / det;
                var B = ((p2 - p0) * du1 - (p1 - p0) * du2) / det;
                if (T.LengthSquared() < 1e-14f || B.LengthSquared() < 1e-14f)
                    continue;
                T = Vector3.Normalize(T);
                B = Vector3.Normalize(B);
                float sc = _frame.S(c.Y);
                int region = _frame.Rel(c, sc).Region;
                pp[0] = p0; pp[1] = p1; pp[2] = p2;
                for (int k = 0; k < 3; k++)
                {
                    float s = _frame.S(pp[k].Y);
                    // (a corner over the hip line: measured as the part the triangle is on)
                    if (region == 0) s = MathF.Max(s, 3f); else s = MathF.Min(s, 2.9999f);
                    float rx = _frame.Rel(pp[k], s, region).X;
                    gx[k] = (rx + XMax) / (2f * XMax) * (GW - 1);
                    gy[k] = (s - Frame.SMin) / (Frame.SMax - Frame.SMin) * (GH - 1);
                }
                float area = (gx[1] - gx[0]) * (gy[2] - gy[0]) - (gx[2] - gx[0]) * (gy[1] - gy[0]);
                if (MathF.Abs(area) < 1e-9f)
                    continue;
                int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(gx[0], MathF.Min(gx[1], gx[2])))), maxX = Math.Min(GW - 1, (int)MathF.Ceiling(MathF.Max(gx[0], MathF.Max(gx[1], gx[2]))));
                int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(gy[0], MathF.Min(gy[1], gy[2])))), maxY = Math.Min(GH - 1, (int)MathF.Ceiling(MathF.Max(gy[0], MathF.Max(gy[1], gy[2]))));
                int layer = (region * 2 + face) * GW * GH;
                for (int y = minY; y <= maxY; y++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        float w0 = ((gx[1] - x) * (gy[2] - y) - (gx[2] - x) * (gy[1] - y)) / area;
                        float w1 = ((gx[2] - x) * (gy[0] - y) - (gx[0] - x) * (gy[2] - y)) / area;
                        float w2 = 1f - w0 - w1;
                        if (w0 < -0.05f || w1 < -0.05f || w2 < -0.05f)
                            continue;
                        float z = p0.Z * w0 + p1.Z * w1 + p2.Z * w2;
                        int at = layer + y * GW + x;
                        if (!float.IsNaN(_z[at]) && (face == 0 ? z <= _z[at] : z >= _z[at]))
                            continue;
                        _z[at] = z;
                        _u[at] = u0.X * w0 + u1.X * w1 + u2.X * w2;
                        _v[at] = u0.Y * w0 + u1.Y * w1 + u2.Y * w2;
                        _t[at] = T;
                        _b[at] = B;
                        _ok[at] = 1;
                    }
            }
            // (gaps between its pieces: from beside them)
            for (int l = 0; l < 6; l++)
                for (int pass = 0; pass < 6; pass++)
                {
                    var was = (byte[])_ok.Clone();
                    for (int y = 0; y < GH; y++)
                        for (int x = 0; x < GW; x++)
                        {
                            int at = l * GW * GH + y * GW + x;
                            if (was[at] != 0)
                                continue;
                            int from = x > 0 && was[at - 1] != 0 ? at - 1 : x < GW - 1 && was[at + 1] != 0 ? at + 1
                                : y > 0 && was[at - GW] != 0 ? at - GW : y < GH - 1 && was[at + GW] != 0 ? at + GW : -1;
                            if (from < 0)
                                continue;
                            _u[at] = _u[from]; _v[at] = _v[from]; _t[at] = _t[from]; _b[at] = _b[from];
                            _ok[at] = 1;
                        }
                }
        }

        private static float _winding;

        // +1 when the body's triangles face outwards counted one way round, -1 the other (the chest's must face forwards).
        private static float Winding(Vector3[] p, int[] ix)
        {
            if (_winding != 0f)
                return _winding;
            float sum = 0f;
            for (int t = 0; t + 2 < ix.Length; t += 3)
            {
                var n = Vector3.Cross(p[ix[t + 1]] - p[ix[t]], p[ix[t + 2]] - p[ix[t]]);
                var c = (p[ix[t]] + p[ix[t + 1]] + p[ix[t + 2]]) / 3f;
                // (outwards from the body's middle line, for everything near it)
                if (MathF.Abs(c.X) < 0.2f)
                    sum += n.Z * MathF.Sign(c.Z + 0.02f);
            }
            return _winding = sum >= 0f ? 1f : -1f;
        }

        /// <summary>The detail at a point of another body (measured by its own frame): which way the skin leans there.</summary>
        public Vector3 Sample(Frame f, Vector3 p, Vector3 n)
        {
            float s = f.S(p.Y);
            var (region, rx) = f.Rel(p, s);
            float fade = S((MathF.Abs(n.Z) - 0.05f) / 0.3f) * S((s - 0.6f) / 0.4f) * S((6.25f - s) / 0.3f) * S((1.2f - MathF.Abs(rx)) / 0.1f);
            if (fade <= 0f)
                return Vector3.Zero;
            rx = Math.Clamp(rx, -XMax, XMax);
            int face = n.Z >= 0f ? 0 : 1;
            float fx = (rx + XMax) / (2f * XMax) * (GW - 1), fy = (s - Frame.SMin) / (Frame.SMax - Frame.SMin) * (GH - 1);
            int x0 = Math.Clamp((int)fx, 0, GW - 2), y0 = Math.Clamp((int)fy, 0, GH - 2);
            float ax = fx - x0, ay = fy - y0;
            int layer = (region * 2 + face) * GW * GH, at = layer + y0 * GW + x0;
            float u, v;
            int near = at + (ay > 0.5f ? GW : 0) + (ax > 0.5f ? 1 : 0);
            if (_ok[at] != 0 && _ok[at + 1] != 0 && _ok[at + GW] != 0 && _ok[at + GW + 1] != 0
                && MathF.Abs(_u[at] - _u[at + GW + 1]) < 0.05f && MathF.Abs(_v[at] - _v[at + GW + 1]) < 0.05f)
            {
                u = (_u[at] * (1 - ax) + _u[at + 1] * ax) * (1 - ay) + (_u[at + GW] * (1 - ax) + _u[at + GW + 1] * ax) * ay;
                v = (_v[at] * (1 - ax) + _v[at + 1] * ax) * (1 - ay) + (_v[at + GW] * (1 - ax) + _v[at + GW + 1] * ax) * ay;
            }
            else if (_ok[near] != 0)
            {
                u = _u[near];
                v = _v[near];
            }
            else
                return Vector3.Zero;
            // the map: Unity's packed bump map (across in alpha, up in green), row 0 at v = 0
            float mx = u * _map.W - 0.5f, my = v * _map.H - 0.5f;
            int px = Math.Clamp((int)MathF.Floor(mx), 0, _map.W - 2), py = Math.Clamp((int)MathF.Floor(my), 0, _map.H - 2);
            float bx = Math.Clamp(mx - px, 0f, 1f), by = Math.Clamp(my - py, 0f, 1f);
            float Px(int x, int y, int ch) => _map.Rgba[(y * _map.W + x) * 4 + ch] / 255f * 2f - 1f;
            float Bi(int ch) => (Px(px, py, ch) * (1 - bx) + Px(px + 1, py, ch) * bx) * (1 - by) + (Px(px, py + 1, ch) * (1 - bx) + Px(px + 1, py + 1, ch) * bx) * by;
            float nx = Bi(3), ny = Bi(1);
            if (MathF.Abs(nx) < 0.012f) nx = 0f;
            if (MathF.Abs(ny) < 0.012f) ny = 0f;
            return (_t[near] * nx + _b[near] * ny) * fade;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex ArmBone = new("ude|j_te_|hito|naka|kusu|j_ko_|oya|n_hte|buki", System.Text.RegularExpressions.RegexOptions.Compiled);

    // How much of each vertex is the body itself and not an arm or a hand.
    private static float[] BodyShare(MdlRigger.MeshSurface s, MdlRigger.MeshSkin k)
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
            share[v] = all > 1e-5f ? 1f - a / all : 1f;
        }
        return share;
    }

    // ---- Making the map (a worker thread)

    private static string Bake(string normReal, List<string> models, SkinDetail d, string disk, string suffix)
    {
        Lumina.Data.Files.TexFile? tex = Path.IsPathRooted(normReal)
            ? Plugin.DataManager.GameData.GetFileFromDisk<Lumina.Data.Files.TexFile>(normReal)
            : Plugin.DataManager.GetFile<Lumina.Data.Files.TexFile>(normReal);
        if (tex == null)
            throw new InvalidOperationException("the bump map couldn't be read");
        int W = tex.Header.Width, H = tex.Header.Height;
        var bgra = tex.ImageData;
        if (bgra == null || bgra.Length < W * H * 4)
            throw new InvalidOperationException("the bump map couldn't be decoded");

        var meshes = new List<(MdlRigger.MeshSurface S, MdlRigger.MeshSkin K)>();
        int read = 0, surfaces = 0;
        string seen = "", wrong = "";
        foreach (var model in models)
        {
            var data = Limber.UI.LimberTab.ReadModelFile(model);
            if (data == null)
                continue;
            read++;
            try
            {
                var skins = MdlRigger.Skin(data, 0).ToDictionary(k => k.Mesh);
                foreach (var s in MdlRigger.Surfaces(data))
                {
                    surfaces++;
                    if (seen.Length < 200 && !seen.Contains(s.Material))
                        seen += s.Material + " ";
                    if (IsBodySkin(s.Material) && skins.TryGetValue(s.Mesh, out var k))
                        meshes.Add((s, k));
                }
            }
            catch (Exception e)
            {
                wrong = e.Message;
            }
        }
        if (meshes.Count == 0)
            throw new InvalidOperationException($"none of the worn models has the body's skin ({models.Count} models, {read} read, {surfaces} meshes: {seen}{wrong})");

        var hipL = Joint(meshes, "j_kosi", "j_asi_a_l");
        var hipR = Joint(meshes, "j_kosi", "j_asi_a_r");
        if (hipL == null || hipR == null)
            throw new InvalidOperationException("the hips couldn't be found on the worn models");
        Vector3 Leg(string a, string c, Vector3 from, float down) => Joint(meshes, a, c) ?? from - new Vector3(0f, down, 0f);
        var b = new Body { HipL = hipL.Value, HipR = hipR.Value };
        b.KneeL = Leg("j_asi_a_l", "j_asi_b_l", b.HipL, 0.36f);
        b.KneeR = Leg("j_asi_a_r", "j_asi_b_r", b.HipR, 0.36f);
        b.AnkleL = Joint(meshes, "j_asi_c_l", "j_asi_d_l") ?? Leg("j_asi_b_l", "j_asi_d_l", b.KneeL, 0.38f);
        b.AnkleR = Joint(meshes, "j_asi_c_r", "j_asi_d_r") ?? Leg("j_asi_b_r", "j_asi_d_r", b.KneeR, 0.38f);
        b.Cx = (b.HipL.X + b.HipR.X) * 0.5f;
        b.Hy = (b.HipL.Y + b.HipR.Y) * 0.5f;
        b.Hw = MathF.Max(0.04f, MathF.Abs(b.HipL.X - b.HipR.X) * 0.5f);
        b.WaistY = (Joint(meshes, "j_kosi", "j_sebo_a") ?? new Vector3(0f, b.Hy + 0.10f, 0f)).Y;
        b.ChestY = (Joint(meshes, "j_sebo_a", "j_sebo_b") ?? new Vector3(0f, b.WaistY + 0.12f, 0f)).Y;
        b.NeckY = (Joint(meshes, "j_sebo_c", "j_kubi") ?? new Vector3(0f, b.ChestY + 0.28f, 0f)).Y;

        // Koikatsu's map: both bodies measured the same way
        KoiDetail? koi = null;
        Frame? frame = null;
        var shares = new Dictionary<MdlRigger.MeshSurface, float[]>();
        if (d.Source == 1)
        {
            koi = KoiDetail.Get(d.Type);
            frame = new Frame { Cx = b.Cx };
            float floor = meshes.Min(m => m.S.P.Length > 0 ? m.S.P.Min(v => v.Y) : 0f);
            float[] marks = [floor, (b.AnkleL.Y + b.AnkleR.Y) * 0.5f, (b.KneeL.Y + b.KneeR.Y) * 0.5f, b.Hy, b.WaistY, b.ChestY, b.NeckY];
            for (int i = 0; i < 7; i++)
                frame.L[i] = i == 0 ? marks[0] : MathF.Max(marks[i], frame.L[i - 1] + 0.02f);
            foreach (var (s, k) in meshes)
            {
                var share = BodyShare(s, k);
                shares[s] = share;
                for (int v = 0; v < s.P.Length; v++)
                    if (share[v] > 0.5f)
                        frame.Add(s.P[v]);
            }
            frame.Finish();
        }

        var dx = new float[W * H];
        var dy = new float[W * H];
        var covered = new byte[W * H];
        const float Eps = 0.0015f;
        foreach (var (s, _) in meshes)
        {
            if (Suffix(s.Material) != suffix)
                continue; // (another of the body's skins: its own texture)
            var tris = s.Triangles;
            shares.TryGetValue(s, out var bodyShare);
            Parallel.For(0, tris.Length / 3, ti =>
            {
                int i0 = tris[ti * 3], i1 = tris[ti * 3 + 1], i2 = tris[ti * 3 + 2];
                if (i0 >= s.P.Length || i1 >= s.P.Length || i2 >= s.P.Length)
                    return;
                Vector3 p0 = s.P[i0], p1 = s.P[i1], p2 = s.P[i2];
                Vector2 u0 = s.UV[i0], u1 = s.UV[i1], u2 = s.UV[i2];
                // (a triangle outside 0..1: brought back by whole tiles)
                var shift = new Vector2(MathF.Floor(MathF.Min(u0.X, MathF.Min(u1.X, u2.X))), MathF.Floor(MathF.Min(u0.Y, MathF.Min(u1.Y, u2.Y))));
                u0 -= shift; u1 -= shift; u2 -= shift;
                float du1 = u1.X - u0.X, dv1 = u1.Y - u0.Y, du2 = u2.X - u0.X, dv2 = u2.Y - u0.Y;
                float det = du1 * dv2 - du2 * dv1;
                if (MathF.Abs(det) < 1e-12f)
                    return;
                var e1 = p1 - p0;
                var e2 = p2 - p0;
                var T = (e1 * dv2 - e2 * dv1) / det;
                var B = (e2 * du1 - e1 * du2) / det;
                if (T.LengthSquared() < 1e-14f || B.LengthSquared() < 1e-14f)
                    return;
                T = Vector3.Normalize(T);
                B = Vector3.Normalize(B);
                float x0 = u0.X * W, y0 = u0.Y * H, x1 = u1.X * W, y1 = u1.Y * H, x2 = u2.X * W, y2 = u2.Y * H;
                int minX = Math.Max(0, (int)MathF.Floor(MathF.Min(x0, MathF.Min(x1, x2)))), maxX = Math.Min(W - 1, (int)MathF.Ceiling(MathF.Max(x0, MathF.Max(x1, x2))));
                int minY = Math.Max(0, (int)MathF.Floor(MathF.Min(y0, MathF.Min(y1, y2)))), maxY = Math.Min(H - 1, (int)MathF.Ceiling(MathF.Max(y0, MathF.Max(y1, y2))));
                float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
                if (MathF.Abs(area) < 1e-9f)
                    return;
                for (int py = minY; py <= maxY; py++)
                    for (int px = minX; px <= maxX; px++)
                    {
                        float fx = px + 0.5f, fy = py + 0.5f;
                        float w0 = ((x1 - fx) * (y2 - fy) - (x2 - fx) * (y1 - fy)) / area;
                        float w1 = ((x2 - fx) * (y0 - fy) - (x0 - fx) * (y2 - fy)) / area;
                        float w2 = 1f - w0 - w1;
                        const float Edge = -0.02f;
                        if (w0 < Edge || w1 < Edge || w2 < Edge)
                            continue;
                        var p = p0 * w0 + p1 * w1 + p2 * w2;
                        var n = s.N[i0] * w0 + s.N[i1] * w1 + s.N[i2] * w2;
                        n = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitZ;
                        float gx, gy;
                        if (koi != null)
                        {
                            float share = bodyShare == null ? 1f : bodyShare[i0] * w0 + bodyShare[i1] * w1 + bodyShare[i2] * w2;
                            var lean = koi.Sample(frame!, p, n) * (S((share - 0.5f) / 0.4f) * 0.5f);
                            gx = -Vector3.Dot(lean, T);
                            gy = -Vector3.Dot(lean, B);
                        }
                        else
                        {
                            gx = (Height(b, d, p + T * Eps, n) - Height(b, d, p - T * Eps, n)) / (2f * Eps);
                            gy = (Height(b, d, p + B * Eps, n) - Height(b, d, p - B * Eps, n)) / (2f * Eps);
                        }
                        int at = py * W + px;
                        dx[at] = -gx;
                        dy[at] = -gy;
                        covered[at] = 1;
                    }
            });
        }
        // (a few texels past each piece's edge take its edge's values: nothing shows at the seams)
        for (int pass = 0; pass < 4; pass++)
        {
            var next = (byte[])covered.Clone();
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int at = y * W + x;
                    if (covered[at] != 0)
                        continue;
                    float sx = 0f, sy = 0f;
                    int count = 0;
                    if (x > 0 && covered[at - 1] != 0) { sx += dx[at - 1]; sy += dy[at - 1]; count++; }
                    if (x < W - 1 && covered[at + 1] != 0) { sx += dx[at + 1]; sy += dy[at + 1]; count++; }
                    if (y > 0 && covered[at - W] != 0) { sx += dx[at - W]; sy += dy[at - W]; count++; }
                    if (y < H - 1 && covered[at + W] != 0) { sx += dx[at + W]; sy += dy[at + W]; count++; }
                    if (count == 0)
                        continue;
                    dx[at] = sx / count;
                    dy[at] = sy / count;
                    next[at] = 1;
                }
            covered = next;
        }
        float gain = 3f * Math.Clamp(d.Strength, 0f, 5f);
        float green = FlipGreen ? -1f : 1f;
        var rgba = new byte[W * H * 4];
        int changed = 0;
        for (int i = 0; i < W * H; i++)
        {
            byte bl = bgra[i * 4], g = bgra[i * 4 + 1], r = bgra[i * 4 + 2], a = bgra[i * 4 + 3];
            if (covered[i] != 0 && (dx[i] != 0f || dy[i] != 0f))
            {
                float nx = r / 255f * 2f - 1f + dx[i] * gain, ny = g / 255f * 2f - 1f + dy[i] * gain * green;
                float len = MathF.Sqrt(nx * nx + ny * ny);
                if (len > 0.97f)
                {
                    nx *= 0.97f / len;
                    ny *= 0.97f / len;
                }
                r = (byte)Math.Clamp(MathF.Round((nx * 0.5f + 0.5f) * 255f), 0f, 255f);
                g = (byte)Math.Clamp(MathF.Round((ny * 0.5f + 0.5f) * 255f), 0f, 255f);
                changed++;
            }
            rgba[i * 4] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = bl;
            rgba[i * 4 + 3] = a;
        }
        File.WriteAllBytes(disk, TexWriter.Bgra(rgba, W, H));
        return $"made ({W} x {H}, {changed * 100L / Math.Max(1, W * H)}% of it touched; hips {b.Hy * 100f:0} cm up, {b.Hw * 200f:0} cm apart, knees {b.KneeL.Y * 100f:0} cm up).";
    }
}
