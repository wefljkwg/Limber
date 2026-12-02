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

    public bool Active => On && Strength > 1e-3f;

    public SkinDetail Clone() => (SkinDetail)MemberwiseClone();

    public string Key() => Active
        ? FormattableString.Invariant($"d{Source}|{Strength:0.##}|{HipLines:0.##}|{BellyFold:0.##}|{UpperBelly:0.##}|{Abs:0.##}|{Thighs:0.##}|{Knees:0.##}|{Shins:0.##}|{ButtCrease:0.##}|{Back:0.##}")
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
            string pre = Hash(normReal + Stamp(normReal) + "|" + d.Key() + (FlipGreen ? "|f" : "") + "|" + suffix + "|v5");
            var who = (index, pre);
            // (which models it wears is only known once it's drawn: asked a little later, see Tick)
            Waiting[who] = new Request(index, pre, normReal, suffix, d.Clone(), Environment.TickCount64 + 400, 0);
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

    private sealed record Request(ushort Index, string Pre, string NormReal, string Suffix, SkinDetail Detail, long At, int Tries);

    private static readonly ConcurrentDictionary<(ushort, string), Request> Waiting = new();
    private static readonly ConcurrentDictionary<(ushort, string), string> Known = new();

    private static string DiskOf(string id) => Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders", $"detail_{id}.tex");
    private static string GameOf(string id) => $"chara/limber/shaders/detail_{id}.tex";

    /// <summary>Each update (the game's thread): the characters whose detail was asked for, once their models are known.</summary>
    public static void Tick()
    {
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
            Waiting.TryRemove(who, out _);
            models.Sort(StringComparer.Ordinal);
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
                h -= 0.0022f * d.HipLines * G(Seg(ax, y, hw * 1.6f, hy + 0.09f, hw * 0.10f, hy - 0.06f), 0.011f) * front;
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

        var dx = new float[W * H];
        var dy = new float[W * H];
        var covered = new byte[W * H];
        const float Eps = 0.0015f;
        foreach (var (s, _) in meshes)
        {
            if (Suffix(s.Material) != suffix)
                continue; // (another of the body's skins: its own texture)
            var tris = s.Triangles;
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
                        float gx = (Height(b, d, p + T * Eps, n) - Height(b, d, p - T * Eps, n)) / (2f * Eps);
                        float gy = (Height(b, d, p + B * Eps, n) - Height(b, d, p - B * Eps, n)) / (2f * Eps);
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
