using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Limber.Rig;

/// <summary>One character's shader look on one part: the game's own shader swapped and its settings changed.</summary>
[Serializable]
public sealed class ShaderLook
{
    public bool Enabled { get; set; } = true;
    public string Character { get; set; } = "";   // name ("" in a preset)
    public string Part { get; set; } = "All";      // All, Skin, Hair, Face, Gear (see Shaders.Parts)
    public float[] Tint { get; set; } = [1f, 1f, 1f];
    public float Brightness { get; set; } = 1f;
    public float[] Glow { get; set; } = [1f, 1f, 1f];
    public float GlowStrength { get; set; }
    public float Shine { get; set; } = 1f;
    public float Reflection { get; set; } = 1f;
    public float Bumps { get; set; } = 1f;
    public string Shader { get; set; } = "";       // "" keeps the material's own (see Shaders.ShaderChoices)

    // Limber's own drawn effects (Gpu/EffectRenderer: any material, skin included; no redraw)
    public float[] Light { get; set; } = [1f, 0.55f, 0.85f];
    public float LightStrength { get; set; }
    public float Pulse { get; set; }                // per second (0: steady)
    public float[] Rim { get; set; } = [0.55f, 0.8f, 1f];
    public float RimStrength { get; set; }
    public float RimTightness { get; set; } = 3f;
    public float Roundness { get; set; } = 0.75f;      // cm: how far round the effects read the body's surface (0: every triangle flat)
    public float[] Outline { get; set; } = [0f, 0f, 0f];
    public float OutlineWidth { get; set; }         // mm
    public bool SeeThrough { get; set; }
    public float Pixelate { get; set; }             // mosaic block size, pixels (0: off)
    public bool GameBoy { get; set; }               // the mosaic in the Game Boy's four greens
    public List<MaterialFx> Fx { get; set; } = new(); // material effects, applied in order
    // Where each half applies: the material changes (colour, brightness, glow) and the drawn effects, each on the body
    // (skin, face, hair) and / or the outfit (gear).
    public bool MaterialBody { get; set; } = true;
    public bool MaterialOutfit { get; set; } = true;
    public bool EffectBody { get; set; } = true;
    public bool EffectOutfit { get; set; } = true;

    public bool MaterialOn(string part) => part.Equals("Gear", StringComparison.OrdinalIgnoreCase) ? MaterialOutfit : MaterialBody;
    public bool EffectOn(string part) => part.Equals("Gear", StringComparison.OrdinalIgnoreCase) ? EffectOutfit : EffectBody;

    public bool HideBody { get; set; }              // their body not drawn, only the effects (glass, slime... show what's behind)
    public SkinDetail? Detail { get; set; }         // creases and muscle lines in the body's own bump map (Skin looks)
    public bool PenisToo { get; set; }              // a penis model worn as gear takes this skin look too (Skin and All looks)

    public bool ChangesMaterial()
    {
        var t = Tint ?? [1f, 1f, 1f];
        float ta = Shaders.Alpha(t);
        return ta > 1e-3f && (MathF.Abs(t[0] - 1f) > 1e-3f || MathF.Abs(t[1] - 1f) > 1e-3f || MathF.Abs(t[2] - 1f) > 1e-3f)
               || MathF.Abs(Brightness - 1f) > 1e-3f || GlowStrength * Shaders.Alpha(Glow) > 1e-3f || Detail is { Active: true };
    }

    public bool HasEffects() => LightStrength > 0f || RimStrength > 0f || OutlineWidth > 0f || SeeThrough || Pixelate >= 1f || HideBody || (Fx?.Any(f => f.On) ?? false)
                                || GlowStrength > 0f; // (the skin's glow is drawn: its shader can't glow)

    public ShaderLook Clone()
    {
        var c = (ShaderLook)MemberwiseClone();
        c.Tint = (float[])(Tint ?? [1f, 1f, 1f]).Clone();
        c.Glow = (float[])(Glow ?? [1f, 1f, 1f]).Clone();
        c.Light = (float[])(Light ?? [1f, 0.55f, 0.85f]).Clone();
        c.Rim = (float[])(Rim ?? [0.55f, 0.8f, 1f]).Clone();
        c.Outline = (float[])(Outline ?? [0f, 0f, 0f]).Clone();
        c.Fx = (Fx ?? new()).Select(f => f.Clone()).ToList();
        c.Detail = Detail?.Clone();
        return c;
    }

    /// <summary>Everything that changes the material, as text (a changed look makes new copies).</summary>
    public string Key()
    {
        var t = Tint ?? [1f, 1f, 1f];
        var g = Glow ?? [1f, 1f, 1f];
        return FormattableString.Invariant(
            $"{Part}|{(MaterialBody ? "b" : "")}{(MaterialOutfit ? "o" : "")}|{t[0]:0.###},{t[1]:0.###},{t[2]:0.###},{Shaders.Alpha(t):0.###}|{Brightness:0.###}|{g[0]:0.###},{g[1]:0.###},{g[2]:0.###},{Shaders.Alpha(g):0.###}|{GlowStrength:0.###}|{Shine:0.###}|{Reflection:0.###}|{Bumps:0.###}") + (Detail?.Key() ?? "") + (PenisToo ? "|p" : "");
    }
}

/// <summary>A saved shader look (no character), to put on anyone.</summary>
[Serializable]
public sealed class ShaderPreset
{
    public string Name { get; set; } = "";
    public ShaderLook Look { get; set; } = new();
}

/// <summary>
/// Scene > Shaders: a character's materials drawn with another of the game's shaders and other settings (colour,
/// brightness, glow, shine, reflections, bumps), on that character only. A loaded material is shared by everything
/// that uses the same file, so it isn't changed in place: the character's own material lookups are answered with
/// private copies (made from the file it really draws, its mods included) with the changes in them, the way the body
/// swap's skin tint works, and the character redrawn once to take them.
/// </summary>
public sealed unsafe class Shaders : IDisposable
{
    public static readonly string[] Parts = ["All", "Skin", "Hair", "Face", "Gear"];

    /// <summary>The game's character shaders a material can be switched to: (file, label, what it does).</summary>
    public static readonly (string File, string Label, string Tip)[] ShaderChoices =
    [
        ("", "Its own", "The material's own shader, unchanged."),
        ("characterglass.shpk", "Glass", "Clear and shiny, like glass or liquid (the game's glass shader)."),
        ("charactertransparency.shpk", "See-through", "Drawn see-through where its texture is (the game's transparent shader)."),
        ("character.shpk", "Plain", "The game's ordinary gear shader (skin and hair lose their own shading)."),
        ("characterlegacy.shpk", "Old style", "The game's older gear shader."),
        ("skin.shpk", "Skin", "The game's skin shader (on gear: its colours shaded like skin)."),
    ];

    // The game's names for the settings changed (CRCs of the constants' names).
    private const uint DiffuseColor = 0x2C2A34DD;   // g_DiffuseColor
    private const uint EmissiveColor = 0x38A64362;  // g_EmissiveColor
    private const uint SpecularColor = 0x141722D5;  // g_SpecularColor
    private const uint EnvMapPower = 0xEEF5665F;    // g_EnvMapPower
    private const uint NormalScale = 0xB5545FBB;    // g_NormalScale

    private readonly Dalamud.Plugin.Services.IObjectTable _objects;
    private readonly Func<List<ShaderLook>> _looks;
    /// <summary>The saved looks (the research console's tests change and put them back).</summary>
    public List<ShaderLook> Looks => _looks() ?? new();

    // Draw object -> the character it's for (index, name): kept up to date on the framework thread, read by the hook.
    private static readonly ConcurrentDictionary<nint, (ushort Index, string Name)> Draws = new();
    // Game object -> (index, name), for draw objects being made (the hook asks before the character points at it).
    private static readonly ConcurrentDictionary<nint, (ushort Index, string Name)> Characters = new();
    // Each character's looks right now (by name), read by the hook.
    /// <summary>A character with drawn effects on (for the renderer).</summary>
    public sealed record EffectTarget(nint Address, ushort Index, ShaderLook[] Looks);

    /// <summary>Who has drawn effects on right now (framework thread writes, render thread reads).</summary>
    public static volatile IReadOnlyList<EffectTarget> EffectTargets = Array.Empty<EffectTarget>();

    private static volatile Dictionary<string, ShaderLook[]> _active = new(StringComparer.OrdinalIgnoreCase);
    // (character index, the material asked for, the look's key) -> the private copy's path
    private static readonly ConcurrentDictionary<(ushort Index, string Path, string Key), Copy> Made = new();

    /// <summary>
    /// A private copy: where it is, and what it was made from (the file its character really drew then, and that
    /// file's stamp), so a copy from an appearance the character no longer has is found and made again.
    /// </summary>
    private sealed record Copy(string Game, string Name, string Real, long Stamp, ShaderLook Look, string Part);

    private static int _copies;   // (each copy its own path: the game keeps a file it has loaded, by its path)
    private long _checked;
    // Materials asked for that have no copy yet (made on the framework thread).
    private static readonly ConcurrentDictionary<(ushort Index, string Path, string Key, string Part), ShaderLook> Wanted = new();
    private static readonly List<string> Files = new();
    private readonly Dictionary<string, (string Key, long Since)> _lastKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _applied = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What happened last (for the page).</summary>
    public string Status { get; private set; } = "";

    public Shaders(Dalamud.Plugin.Services.IObjectTable objects, Func<List<ShaderLook>> looks)
    {
        _objects = objects;
        _looks = looks;
        // (copies left by an earlier run: nothing draws them now)
        try
        {
            var dir = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders");
            if (System.IO.Directory.Exists(dir))
                foreach (var f in System.IO.Directory.GetFiles(dir, "i*_*.mtrl"))
                    try { System.IO.File.Delete(f); } catch { }
        }
        catch
        {
        }
    }

    // ---- Framework thread

    public int UpdateCount;
    private long _lastUpdate;

    public void Update(bool here)
    {
        UpdateCount++;
        _lastUpdate = Environment.TickCount64;
        var looks = _looks() ?? new();
        var byName = new Dictionary<string, ShaderLook[]>(StringComparer.OrdinalIgnoreCase);
        // (drawn effects only: no material copies, no redraw)
        var effectsByName = new Dictionary<string, ShaderLook[]>(StringComparer.OrdinalIgnoreCase);
        if (here)
            foreach (var g in looks.Where(l => l.Enabled && l.Character.Length > 0 && l.HasEffects()).GroupBy(l => l.Character, StringComparer.OrdinalIgnoreCase))
                effectsByName[g.Key] = g.Select(l => l.Clone()).ToArray();
        // Wet characters (Scene > Ray tracing): the wet effect added to their looks (a look of its own if they have none)
        if (here && Wet?.Invoke() is { } wet)
        {
            var names = new List<string>();
            if (wet.Everyone)
            {
                var me = Plugin.ObjectTable.LocalPlayer;
                foreach (var o in _objects)
                    if (o is Dalamud.Game.ClientState.Objects.Types.ICharacter && o.Name.TextValue.Length > 0
                        && (me == null || System.Numerics.Vector3.Distance(o.Position, me.Position) < 40f))
                        names.Add(o.Name.TextValue);
            }
            else if (wet.Name.Length > 0)
                names.Add(wet.Name);
            var def = MaterialFx.Defs.First(d => d.Id == 51);
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var fx = MaterialFx.New(def);
                fx.P = [wet.Sweat, wet.Drops, wet.Gloss, wet.Darken, wet.Size, 0f, 0f, 0f];
                if (effectsByName.TryGetValue(name, out var have))
                {
                    var all = have.FirstOrDefault(l => l.Part.Equals("All", StringComparison.OrdinalIgnoreCase));
                    if (all != null)
                    {
                        (all.Fx ??= new()).Add(fx);
                        all.EffectBody = all.EffectOutfit = true;
                        all.Roundness = Math.Max(all.Roundness, 3f); // (a wet shine shows every flat triangle unless the surface reads round)
                    }
                    else
                        effectsByName[name] = have.Append(new ShaderLook { Character = name, Part = "All", EffectBody = true, EffectOutfit = true, Roundness = 3f, Fx = [fx] }).ToArray();
                }
                else
                    effectsByName[name] = [new ShaderLook { Character = name, Part = "All", EffectBody = true, EffectOutfit = true, Roundness = 3f, Fx = [fx] }];
            }
        }
        if (here)
            foreach (var g in looks.Where(l => l.Enabled && l.Character.Length > 0).GroupBy(l => l.Character, StringComparer.OrdinalIgnoreCase))
                if (g.Any(l => l.ChangesMaterial()))
                    byName[g.Key] = g.Select(l => l.Clone()).ToArray();
        _active = byName;

        // Who's around (and their draw objects), for the hook.
        var draws = new HashSet<nint>();
        var chars = new HashSet<nint>();
        long now = Environment.TickCount64;
        var redraw = new HashSet<ushort>();
        var effects = new List<EffectTarget>();
        foreach (var obj in _objects)
        {
            if (obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                continue;
            string name = obj.Name.TextValue;
            if (name.Length == 0)
                continue;
            bool mine = byName.ContainsKey(name);
            if (mine || effectsByName.ContainsKey(name) || name == Watching)
                ScanPenis(name, obj.ObjectIndex, Environment.TickCount64);
            SkinDetailBaker.Live(name, obj.ObjectIndex, mine ? byName[name].FirstOrDefault(l => l.Detail is { Active: true })?.Detail : null);
            if (effectsByName.TryGetValue(name, out var fx))
                effects.Add(new EffectTarget(obj.Address, obj.ObjectIndex, fx));
            string key = mine ? string.Join(";", byName[name].Select(l => l.Key())) : "";
            bool had = _applied.TryGetValue(name, out var was);
            if (!mine && !had)
                continue;
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)obj.Address;
            chars.Add(obj.Address);
            Characters[obj.Address] = (obj.ObjectIndex, name);
            if (native->DrawObject != null)
            {
                draws.Add((nint)native->DrawObject);
                Draws[(nint)native->DrawObject] = (obj.ObjectIndex, name);
                if (mine)
                    BodySwap.EnsureHooks((nint)native->DrawObject);
            }
            // A changed look (held still a moment, not every step of a slider being dragged), or one taken off:
            // drawn again with it.
            if (!_lastKeys.TryGetValue(name, out var last) || last.Key != key)
            {
                _lastKeys[name] = (key, now);
                continue;
            }
            if ((had ? was : "") != key && now - last.Since > 400)
            {
                if (key.Length == 0)
                    _applied.Remove(name);
                else
                    _applied[name] = key;
                redraw.Add(obj.ObjectIndex);
            }
        }
        EffectTargets = effects;
        // Placed props with a look ("Prop: " and the item's name): their drawn effects.
        var props = new List<Limber.Gpu.EffectRenderer.PropTarget>();
        if (here && Limber.Koi.Props.KoiPropRuntime.Housing is { } housing)
            foreach (var p in housing.Spawned)
                if (p.Visible && p.Objects.Length > 0 && effectsByName.TryGetValue(PropName(p), out var pfx))
                {
                    var objects = new nint[p.Objects.Length];
                    for (int i = 0; i < objects.Length; i++)
                        objects[i] = (nint)p.Objects[i];
                    props.Add(new Limber.Gpu.EffectRenderer.PropTarget(objects, p.Parts.Select(x => x.Path).ToArray(), p.Position, pfx));
                }
        Limber.Gpu.EffectRenderer.PropTargets = props;
        foreach (var k in Draws.Keys)
            if (!draws.Contains(k))
                Draws.TryRemove(k, out _);
        foreach (var k in Characters.Keys)
            if (!chars.Contains(k))
                Characters.TryRemove(k, out _);

        if (CheckOn && now - _checked > 1000)
        {
            _checked = now;
            CheckCopies(redraw);
        }
        SkinDetailBaker.Tick();
        while (SkinDetailBaker.Redraw.TryDequeue(out ushort baked))
            redraw.Add(baked);
        MakeCopies(redraw);
        foreach (var index in redraw)
            Appearance.RedrawNative(index);
        Redraws += redraw.Count;
    }

    // ---- For the research console's tests

    /// <summary>The once-a-second check of the copies (off: as it was before, to see the fault it mends).</summary>
    public static bool CheckOn = true;
    public static int Remade, Redraws;

    /// <summary>Every copy marked as made from another file (the check then makes them all again).</summary>
    public static int Spoil()
    {
        int n = 0;
        foreach (var (at, copy) in Made.ToList())
        {
            Made[at] = copy with { Stamp = copy.Stamp ^ 0x5555 };
            n++;
        }
        return n;
    }

    /// <summary>The looks in force and every copy: what it was made from, and whether its character still draws that.</summary>
    public string Describe()
    {
        var sb = new System.Text.StringBuilder();
        var active = _active;
        sb.AppendLine($"  check {(CheckOn ? "on" : "OFF")}; {Made.Count} copies, {Wanted.Count} waiting, made again {Remade}, redraws {Redraws}; \"{Status}\"");
        foreach (var (name, looks) in active)
            sb.AppendLine($"  look on {name}: " + string.Join(" | ", looks.Select(l => $"{l.Part} tint {string.Join(",", (l.Tint ?? []).Select(v => v.ToString("0.##")))} bright {l.Brightness:0.##} glow {l.GlowStrength:0.##} body {l.MaterialBody} outfit {l.MaterialOutfit}")));
        var keys = active.ToDictionary(a => a.Key, a => a.Value.Select(l => l.Key()).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        int stale = 0, old = 0;
        foreach (var (at, copy) in Made.OrderBy(m => m.Key.Index).ThenBy(m => m.Key.Path))
        {
            bool current = keys.TryGetValue(copy.Name, out var k) && k.Contains(at.Key);
            if (!current)
            {
                old++;
                continue;
            }
            var (real, stamp) = Source(at.Path, at.Index);
            bool same = real.Equals(copy.Real, StringComparison.OrdinalIgnoreCase) && stamp == copy.Stamp;
            if (!same)
                stale++;
            string from = System.IO.Path.IsPathRooted(copy.Real) ? "mod " + Short(copy.Real) : "game";
            sb.AppendLine($"    {at.Index} {copy.Name} {copy.Part,-4} {at.Path} <- {from} [{copy.Real}]{(same ? "" : "  STALE: now " + (System.IO.Path.IsPathRooted(real) ? Short(real) : "game " + real))}");
        }
        sb.Append($"  {stale} stale; {old} for looks no longer on");
        sb.Append($"\n  effects: {EffectTargets.Count} characters, {Limber.Gpu.EffectRenderer.Views} views marked, {Limber.Gpu.EffectRenderer.Drawn} draws marked last frame, {Limber.Gpu.EffectRenderer.CachedTables} bone tables known, {Limber.Gpu.EffectRenderer.Rescans} found again; view check {(Limber.Gpu.EffectRenderer.CheckViews ? "on" : "OFF")}{(Limber.Gpu.EffectRenderer.Error.Length > 0 ? "; ERROR: " + Limber.Gpu.EffectRenderer.Error : "")}");
        long nowT = Environment.TickCount64;
        foreach (var (n, k) in _lastKeys)
            sb.Append($"\n  {n}: key held {nowT - k.Since} ms, applied {(_applied.TryGetValue(n, out var ap) ? (ap == k.Key ? "the same" : "another") : "none")}, key {(k.Key.Length == 0 ? "(none)" : k.Key)}");
        sb.Append($"\n  updates {UpdateCount}, last {nowT - _lastUpdate} ms ago");
        foreach (var line in Appearance.RedrawLog.ToArray())
            sb.Append("\n  redraw " + line);
        return sb.ToString();
    }

    private static string Short(string path)
    {
        var parts = path.Replace('\\', '/').Split('/');
        return parts.Length <= 3 ? path : ".../" + string.Join("/", parts[^3..]);
    }

    // The copies the hook asked for, made from the file each character really draws; they're drawn again to take them.
    private void MakeCopies(HashSet<ushort> redraw)
    {
        if (Wanted.IsEmpty)
            return;
        bool any = false;
        foreach (var (want, look) in Wanted.ToList())
        {
            Wanted.TryRemove(want, out _);
            if (Made.ContainsKey((want.Index, want.Path, want.Key)))
                continue;
            if (Make(want.Index, want.Path, want.Key, want.Part, look))
            {
                redraw.Add(want.Index);
                any = true;
            }
        }
        if (any)
            Limber.Koi.Props.KoiProps.Register();
    }

    /// <summary>The file a character really draws for a material path (its mods included), and that file's stamp.</summary>
    private static (string Real, long Stamp) Source(string path, ushort index)
    {
        string real = path;
        try
        {
            real = Plugin.PluginInterface.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath").InvokeFunc(path, index);
        }
        catch
        {
        }
        long stamp = 0;
        try
        {
            if (System.IO.Path.IsPathRooted(real))
            {
                var info = new System.IO.FileInfo(real);
                if (info.Exists)
                    stamp = info.LastWriteTimeUtc.Ticks ^ info.Length;
            }
        }
        catch
        {
        }
        return (real, stamp);
    }

    private bool Make(ushort index, string path, string key, string part, ShaderLook look)
    {
        try
        {
            var (real, stamp) = Source(path, index);
            byte[]? data = System.IO.Path.IsPathRooted(real) && System.IO.File.Exists(real)
                ? System.IO.File.ReadAllBytes(real)
                : Plugin.DataManager.GetFile(real)?.Data ?? Plugin.DataManager.GetFile(path)?.Data;
            if (data == null)
                return false;
            var changed = Apply(data, look);
            if (part == "Skin" && look.Detail is { Active: true } detail && SkinDetailBaker.IsBodySkin(path))
            {
                changed = SkinDetailBaker.Apply(changed, path, index, detail, out bool pending);
                if (pending)
                    return false; // (its map is being made: drawn again when it's ready)
            }
            string who = Characters.TryGetValue(AddressOf(index), out var c) ? c.Name : "";
            string tag = $"i{index}_{System.Threading.Interlocked.Increment(ref _copies):x4}";
            string name = System.IO.Path.GetFileName(path);
            string game = $"chara/limber/shaders/{tag}/{name}";
            var dir = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "shaders");
            System.IO.Directory.CreateDirectory(dir);
            string disk = System.IO.Path.Combine(dir, $"{tag}_{name}");
            System.IO.File.WriteAllBytes(disk, changed);
            Limber.Koi.Props.KoiProps.Extra[game] = disk;
            lock (Files)
                Files.Add(game);
            Made[(index, path, key)] = new Copy(game, who, real, stamp, look, part);
            Status = $"Made {Made.Count} material cop{(Made.Count == 1 ? "y" : "ies")}.";
            return true;
        }
        catch (Exception e)
        {
            Status = $"Couldn't change a material ({System.IO.Path.GetFileName(path)}: {e.Message}).";
            Plugin.Log.Warning(e, "Limber shaders: couldn't make a material copy");
            return false;
        }
    }

    private nint AddressOf(ushort index)
    {
        foreach (var (address, who) in Characters)
            if (who.Index == index)
                return address;
        return 0;
    }

    /// <summary>
    /// The copies checked against what their characters draw now. A changed appearance (another outfit's mod, a mod
    /// option, another body or skin, a mod collection) can put a different file behind the same material path: the
    /// copy made from the old one kept being drawn until Limber was started again. Such a copy is made again from
    /// the new file and the character drawn with it; one whose character left (or whose look is gone) is dropped.
    /// </summary>
    private void CheckCopies(HashSet<ushort> redraw)
    {
        if (Made.IsEmpty)
            return;
        var here = new Dictionary<ushort, string>();
        foreach (var (_, who) in Characters)
            here[who.Index] = who.Name;
        var active = _active;
        bool any = false;
        foreach (var (at, copy) in Made.ToList())
        {
            bool present = here.TryGetValue(at.Index, out var name);
            bool wanted = present && name!.Equals(copy.Name, StringComparison.OrdinalIgnoreCase)
                          && active.TryGetValue(name, out var looks) && looks.Any(l => l.Key() == at.Key);
            if (!wanted)
            {
                // (someone else in that place now, or the look changed or was taken off: nothing draws it)
                if (!present || !name!.Equals(copy.Name, StringComparison.OrdinalIgnoreCase))
                    Drop(at, copy);
                continue;
            }
            var (real, stamp) = Source(at.Path, at.Index);
            if (real.Equals(copy.Real, StringComparison.OrdinalIgnoreCase) && stamp == copy.Stamp)
                continue;
            Drop(at, copy);
            if (Make(at.Index, at.Path, at.Key, copy.Part, copy.Look))
            {
                Remade++;
                redraw.Add(at.Index);
                any = true;
                Status = $"{copy.Name}'s appearance changed: their material copies made again.";
            }
        }
        if (any)
            Limber.Koi.Props.KoiProps.Register();
    }

    private static void Drop((ushort Index, string Path, string Key) at, Copy copy)
    {
        Made.TryRemove(at, out _);
        Limber.Koi.Props.KoiProps.Extra.Remove(copy.Game, out _);
        lock (Files)
            Files.Remove(copy.Game);
    }

    /// <summary>The material with the look on it: its settings changed.</summary>
    public static byte[] Apply(byte[] mtrl, ShaderLook look)
    {
        var b = mtrl;
        // (No switching to another of the game's shaders: each wants its own textures, keys and colour table, so a
        // material made for one came out black under the others, and skin's crashed the game. Glass, see-through and
        // the like come as Limber's own effects instead.)
        var t = look.Tint ?? [1f, 1f, 1f];
        float bright = Math.Clamp(look.Brightness, 0f, 10f);
        // (a colour's opacity: how much of it; the tint at 0 leaves the colour as it is)
        float ta = Alpha(t);
        var colour = new[] { (1f + (t[0] - 1f) * ta) * bright, (1f + (t[1] - 1f) * ta) * bright, (1f + (t[2] - 1f) * ta) * bright };
        if (colour.Any(c => MathF.Abs(c - 1f) > 1e-4f))
            b = Scale(b, DiffuseColor, colour, 1f);
        var glowColour = look.Glow ?? [1f, 1f, 1f];
        float glow = Math.Clamp(look.GlowStrength * Alpha(glowColour), 0f, 20f);
        float shine = 1f; // (Shine, Reflections and Bumps: none of the character shaders took them this way; off)
        // Gear (the character shaders) takes its shine and glow from its colour table, row by row, not from the
        // material's settings: changed there. The others (hair, skin, eyes...) from their settings.
        bool table = ColourTable(b, out int at, out int rows, out int stride);
        if (table)
        {
            b = (byte[])b.Clone();
            for (int r = 0; r < rows; r++)
            {
                int row = at + r * stride * 2;
                if (MathF.Abs(shine - 1f) > 1e-4f)
                    for (int k = 4; k < 7; k++)
                        PutHalf(b, row + k * 2, GetHalf(b, row + k * 2) * shine);
                if (glow > 1e-4f)
                    for (int k = 8; k < 11; k++)
                        PutHalf(b, row + k * 2, GetHalf(b, row + k * 2) + glowColour[k - 8] * glow);
            }
        }
        else
        {
            if (glow > 1e-4f)
                b = Limber.Koi.Props.MtrlBuilder.SetConstant(b, EmissiveColor, [glowColour[0] * glow, glowColour[1] * glow, glowColour[2] * glow]);
            if (MathF.Abs(shine - 1f) > 1e-4f)
                b = Scale(b, SpecularColor, [shine, shine, shine], 1f);
        }
        return b;
    }

    // The material's colour table: where it starts, how many rows, how many half floats a row (Dawntrail's 32 rows of 32,
    // the older 16 of 16). False if it has none.
    private static bool ColourTable(byte[] b, out int at, out int rows, out int stride)
    {
        at = rows = stride = 0;
        if (b.Length < 16)
            return false;
        int texCount = b[12], uv = b[13], cs = b[14], additional = b[15];
        int dataSet = BitConverter.ToUInt16(b, 6), stringSize = BitConverter.ToUInt16(b, 8);
        at = 16 + 4 * (texCount + uv + cs) + stringSize + additional;
        if (dataSet >= 2048)
            (rows, stride) = (32, 32);
        else if (dataSet >= 512)
            (rows, stride) = (16, 16);
        else
            return false;
        return at + rows * stride * 2 <= b.Length;
    }

    private static float GetHalf(byte[] b, int at) => (float)BitConverter.ToHalf(b, at);

    private static void PutHalf(byte[] b, int at, float value)
    {
        if (float.IsFinite(value))
            BitConverter.TryWriteBytes(b.AsSpan(at, 2), (Half)Math.Clamp(value, -60000f, 60000f));
    }

    // A constant multiplied by the factors (set to them times the default when the material hasn't got it).
    private static byte[] Scale(byte[] b, uint id, float[] by, float fallback)
    {
        var have = Limber.Koi.Props.MtrlBuilder.Constants(b).FirstOrDefault(c => c.Id == id).Values;
        var values = new float[by.Length];
        for (int k = 0; k < by.Length; k++)
            values[k] = (have != null && k < have.Length ? have[k] : fallback) * by[k];
        return Limber.Koi.Props.MtrlBuilder.SetConstant(b, id, values);
    }

    /// <summary>The material with another shader package named (its name added to the strings).</summary>
    public static byte[] SetShader(byte[] b, string shader)
    {
        int texCount = b[12], uv = b[13], cs = b[14];
        int stringSize = BitConverter.ToUInt16(b, 8);
        int stringsAt = 16 + 4 * (texCount + uv + cs);
        if (stringsAt + stringSize > b.Length)
            return b;
        var name = System.Text.Encoding.UTF8.GetBytes(shader);
        int add = name.Length + 1;
        int pad = (4 - (stringSize + add) % 4) % 4;   // (the strings stay a multiple of 4 long)
        var o = new System.IO.MemoryStream();
        o.Write(b, 0, stringsAt + stringSize);
        o.Write(name);
        o.WriteByte(0);
        for (int k = 0; k < pad; k++)
            o.WriteByte(0);
        o.Write(b, stringsAt + stringSize, b.Length - stringsAt - stringSize);
        var file = o.ToArray();
        BitConverter.TryWriteBytes(file.AsSpan(8), (ushort)(stringSize + add + pad));
        BitConverter.TryWriteBytes(file.AsSpan(10), (ushort)stringSize);
        BitConverter.TryWriteBytes(file.AsSpan(4), (ushort)Math.Min(file.Length, 0xFFFF));
        return file;
    }

    // ---- The material lookup (the body swap's hook calls this; any thread)

    /// <summary>
    /// A character's material path, answered with its private copy when one of its looks covers it (else noted, for a
    /// copy to be made and the character drawn again).
    /// </summary>
    public static nint Redirect(nint human, nint buffer, nuint size, uint slot, bool skin, nint path)
    {
        if (path == 0 || _active.Count == 0)
            return path;
        try
        {
            if (!Draws.TryGetValue(human, out var who))
            {
                nint creating = BodySwap.CreatingFor;
                if (creating == 0 || !Characters.TryGetValue(creating, out who))
                    return path;
            }
            if (!_active.TryGetValue(who.Name, out var looks))
                return path;
            string got = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(path) ?? "";
            if (got.Length == 0 || !got.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) || got.StartsWith("chara/limber/shaders/", StringComparison.OrdinalIgnoreCase))
                return path;
            string part = PartOf(got, slot, skin);
            // (a penis model worn as gear: the skin's look, where that look asks for it)
            if (part == "Gear" && PenisOf.TryGetValue(who.Name, out var penis) && penis.Contains(System.IO.Path.GetFileName(got))
                && (looks.FirstOrDefault(l => l.Part.Equals("Skin", StringComparison.OrdinalIgnoreCase))
                    ?? looks.FirstOrDefault(l => l.Part.Equals("All", StringComparison.OrdinalIgnoreCase))) is { PenisToo: true })
                part = "Skin";
            // (the most specific look: one for this part, else one for everything)
            var look = looks.FirstOrDefault(l => l.Part.Equals(part, StringComparison.OrdinalIgnoreCase))
                       ?? looks.FirstOrDefault(l => l.Part.Equals("All", StringComparison.OrdinalIgnoreCase));
            if (look == null || !look.MaterialOn(part))
                return path;
            string key = look.Key();
            if (Made.TryGetValue((who.Index, got, key), out var mine))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(mine.Game);
                if ((nuint)bytes.Length + 1 > size)
                    return path;
                System.Runtime.InteropServices.Marshal.Copy(bytes, 0, buffer, bytes.Length);
                *((byte*)buffer + bytes.Length) = 0;
                return buffer;
            }
            Wanted.TryAdd((who.Index, got, key, part), look);
        }
        catch
        {
        }
        return path;
    }

    // ---- Penis models worn as gear (an accessory or a piece of clothing skinned to the shaft's bones)

    // Their materials' file names, by character.
    private static readonly ConcurrentDictionary<string, HashSet<string>> PenisOf = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string[]> PenisModels = new(StringComparer.OrdinalIgnoreCase); // by model file and its date
    private static readonly Dictionary<string, (long At, string Seen, string Done)> PenisScans = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The character the Shaders page is showing (looked through for a penis model even with no look on yet).</summary>
    public static volatile string Watching = "";

    /// <summary>Whether this character wears a penis model as gear (so its skin look can go on it too).</summary>
    public static bool HasPenisModel(string name) => PenisOf.TryGetValue(name, out var s) && s.Count > 0;

    /// <summary>Whether a model is a penis: a good part of it follows the shaft's bones.</summary>
    public static bool IsPenisModel(byte[] mdl)
    {
        try
        {
            int all = 0, shaft = 0;
            foreach (var k in Limber.BodyRig.MdlRigger.Skin(mdl, 0))
            {
                var isShaft = k.Bones.Select(b => b.StartsWith("iv_ochinko", StringComparison.Ordinal)).ToArray();
                int n = k.Weights.Length / 8;
                all += n;
                for (int v = 0; v < n; v++)
                {
                    float best = 0f;
                    int bone = -1;
                    for (int j = 0; j < 8; j++)
                        if (k.Weights[v * 8 + j] > best)
                        {
                            best = k.Weights[v * 8 + j];
                            bone = k.Indices[v * 8 + j];
                        }
                    if (bone >= 0 && bone < isShaft.Length && isShaft[bone])
                        shaft++;
                }
            }
            return all > 0 && shaft >= all * 0.25f;
        }
        catch
        {
            return false;
        }
    }

    // A character's worn models looked through for penis models (the game's thread; the reading on a worker).
    private static void ScanPenis(string name, ushort index, long now)
    {
        PenisScans.TryGetValue(name, out var scan);
        if (now < scan.At)
            return;
        var models = new List<string>();
        try
        {
            var got = Plugin.PluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([index]);
            if (got.Length > 0 && got[0] != null)
                foreach (var (real, games) in got[0]!)
                    if (real.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
                        && games.Any(g => g.Contains("/equipment/", StringComparison.OrdinalIgnoreCase) || g.Contains("/accessory/", StringComparison.OrdinalIgnoreCase)))
                        models.Add(real);
        }
        catch
        {
        }
        models.Sort(StringComparer.Ordinal);
        string seen = string.Join("|", models);
        // (only once the list is the same twice running: it's partial while they load)
        if (seen != scan.Seen || seen == scan.Done)
        {
            PenisScans[name] = (now + 1000, seen, scan.Done);
            return;
        }
        PenisScans[name] = (now + 1000, seen, seen);
        System.Threading.Tasks.Task.Run(() =>
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in models)
            {
                try
                {
                    string key = model;
                    try { key += "|" + new System.IO.FileInfo(model).LastWriteTimeUtc.Ticks; } catch { }
                    if (!PenisModels.TryGetValue(key, out var materials))
                    {
                        var data = Limber.UI.LimberTab.ReadModelFile(model);
                        materials = data != null && IsPenisModel(data)
                            ? Limber.BodyRig.MdlRigger.MeshRanges(data, 0).Select(m => m.Material).Where(m => !Limber.BodyRig.MdlRigger.IsSkinMaterial(m) && !m.Contains("cum", StringComparison.OrdinalIgnoreCase))
                                .Select(m => System.IO.Path.GetFileName(m.Replace('\\', '/'))).Distinct().ToArray()
                            : [];
                        PenisModels[key] = materials;
                    }
                    foreach (var m in materials)
                        names.Add(m);
                }
                catch
                {
                }
            }
            bool had = PenisOf.TryGetValue(name, out var before);
            PenisOf[name] = names;
            // (newly found, with a look waiting for it: drawn again to take it)
            if ((!had || !before!.SetEquals(names)) && names.Count > 0 && _active.TryGetValue(name, out var looks) && looks.Any(l => l.PenisToo))
                SkinDetailBaker.Redraw.Enqueue(index);
        });
    }

    /// <summary>A colour's opacity (its fourth value; 1 when it has none).</summary>
    public static float Alpha(float[]? c) => c is { Length: >= 4 } ? Math.Clamp(c[3], 0f, 1f) : 1f;

    /// <summary>Which part a material is: skin, hair, face or gear.</summary>
    public static string PartOf(string path, uint slot, bool skin)
    {
        var p = path.Replace('\\', '/').ToLowerInvariant();
        // (a creature's own materials: its body; anything it carries, gear)
        if (p.StartsWith("chara/monster/") || p.StartsWith("chara/demihuman/"))
            return "Skin";
        if (skin || p.Contains("/skin/") || System.Text.RegularExpressions.Regex.IsMatch(p, @"mt_c\d{4}b\d{4}"))
            return "Skin";
        if (p.Contains("/hair/") || p.Contains("_hir") || p.Contains("/zear/") || p.Contains("_zer") || p.Contains("/tail/") || p.Contains("_til"))
            return "Hair";
        if (p.Contains("/face/") || p.Contains("_fac") || p.Contains("_iri") || p.Contains("_etc"))
            return "Face";
        return "Gear";
    }

    /// <summary>Wet characters (Scene > Ray tracing): who, and how (the plugin sets it; null: off).</summary>
    public sealed record WetRequest(bool Everyone, string Name, float Sweat, float Drops, float Gloss, float Darken, float Size);
    public static Func<WetRequest?>? Wet;

    /// <summary>The name a look is given for a placed prop (every prop of that item takes it).</summary>
    public static string PropName(Limber.BodyRig.SpawnedProp p) => "Prop: " + p.Item.Name;

    /// <summary>A character drawn again (to take a look, or lose it).</summary>
    public void Redraw(string name)
    {
        foreach (var obj in _objects)
            if (obj is Dalamud.Game.ClientState.Objects.Types.ICharacter && obj.Name.TextValue.Equals(name, StringComparison.OrdinalIgnoreCase))
                Appearance.RedrawNative(obj.ObjectIndex);
    }

    public void Dispose()
    {
        _active = new(StringComparer.OrdinalIgnoreCase);
        var names = _applied.Keys.ToList();
        _applied.Clear();
        foreach (var n in names)
            try
            {
                Redraw(n);
            }
            catch
            {
            }
    }
}
