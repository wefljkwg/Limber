using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Limber.Rig;

namespace Limber.UI;

/// <summary>The Shaders page (Scene): a character's materials drawn with another of the game's shaders and other
/// settings, on that character only (players, NPCs and actors), and saved as presets to put on anyone.</summary>
public sealed class ShadersTab
{
    private readonly Selection _selection;
    private readonly RigSettings _config;
    private readonly Shaders _shaders;
    private string _presetName = "";
    private string _status = "";

    public ShadersTab(Selection selection, RigSettings config, Shaders shaders)
    {
        _selection = selection;
        _config = config;
        _shaders = shaders;
    }

    private static void Tooltip(string text)
    {
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    public void Draw()
    {
        var looks = _config.ShaderLooks ??= new();
        var presets = _config.ShaderPresets ??= new();
        ImGui.TextWrapped("Change a character's materials: their colour, brightness and glow (gear and hair). "
                          + "Only that character changes (players, NPCs, actors), and only on your screen. "
                          + "Each change draws them again once to take it (a moment after you stop dragging). "
                          + "The drawn effects (light, rim, outline, see through walls) are Limber's own: they work on any part, skin too, and show at once.");

        // Add someone.
        var around = _selection.ListCharacters().Where(c => !string.IsNullOrEmpty(c.Name)).ToList();
        var labels = ActorNames.Of(around);
        ImGui.SetNextItemWidth(Fit.Fixed(260f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("###sh_add", "Add someone around you..."))
        {
            if(combo.Success)
            {
                var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var c in around)
                {
                    if(!done.Add(c.Name!))
                        continue;
                    string label = (labels.TryGetValue(c.Address, out var l) ? l : c.Name!) + ActorNames.Distance(c);
                    if(ImGui.Selectable($"{label}###sh_near_{c.Address}"))
                    {
                        looks.Add(new ShaderLook { Character = c.Name! });
                        _config.Save();
                    }
                }
                // Placed props (Scene > Props, Koikatsu props): the drawn effects work on them too.
                if(Limber.Koi.Props.KoiPropRuntime.Housing is { } housing)
                    foreach(var p in housing.Spawned)
                    {
                        string name = Shaders.PropName(p);
                        if(!done.Add(name))
                            continue;
                        if(ImGui.Selectable($"{name}###sh_prop_{p.Id}"))
                        {
                            // (a prop has no material of its own to change here: its effects are on by default)
                            looks.Add(new ShaderLook { Character = name, Part = "All", EffectBody = true, EffectOutfit = true });
                            _config.Save();
                        }
                    }
            }
        }
        if(_selection.Actor.IsSet && !string.IsNullOrEmpty(_selection.Actor.Name))
        {
            ImGui.SameLine();
            if(ImGui.Button($"Add {_selection.Actor.Name}###sh_add_sel"))
            {
                looks.Add(new ShaderLook { Character = _selection.Actor.Name });
                _config.Save();
            }
        }
        if(Limber.Gpu.EffectRenderer.PropStatus.Length > 0)
            ImGui.TextDisabled(Limber.Gpu.EffectRenderer.PropStatus);
        if(_shaders.Status.Length > 0 || _status.Length > 0)
            ImGui.TextDisabled(_status.Length > 0 ? _status : _shaders.Status);

        if(looks.Count == 0)
        {
            ImGui.TextDisabled("Nobody has a shader look yet.");
            DrawPresets(null, presets);
            return;
        }

        ShaderLook? remove = null;
        ShaderLook? chosen = null;
        foreach(var group in looks.GroupBy(l => l.Character, StringComparer.OrdinalIgnoreCase).ToList())
        {
            ImGui.Separator();
            ImGui.TextUnformatted(group.Key);
            ImGui.SameLine();
            if(ImGui.SmallButton($"+ Part###sh_addpart_{group.Key}"))
            {
                var used = group.Select(l => l.Part).ToHashSet(StringComparer.OrdinalIgnoreCase);
                looks.Add(new ShaderLook { Character = group.Key, Part = Shaders.Parts.FirstOrDefault(p => !used.Contains(p)) ?? "All" });
                _config.Save();
            }
            Tooltip("Another look on the same character for one part (skin, hair, face or gear): a part's own look wins over All.");
            ImGui.SameLine();
            if(ImGui.SmallButton($"Draw again###sh_redraw_{group.Key}"))
                _shaders.Redraw(group.Key);
            Tooltip("Draws them again (if a change didn't show).");
            foreach(var look in group)
            {
                using var id = ImRaii.PushId($"sh_{looks.IndexOf(look)}");
                if(DrawLook(look, ref remove))
                    _config.Save();
                if(ImGui.SmallButton("Use for presets###sh_pick"))
                    chosen = look;
                Tooltip("Save this look as a preset below, or load a preset onto it.");
                ImGui.Spacing();
            }
        }
        if(remove != null)
        {
            looks.Remove(remove);
            _config.Save();
        }
        if(chosen != null)
            _picked = chosen;
        if(_picked != null && !looks.Contains(_picked))
            _picked = null;
        DrawPresets(_picked, presets);
    }

    private ShaderLook? _picked;

    // One look's settings. True when something changed.
    private bool DrawLook(ShaderLook look, ref ShaderLook? remove)
    {
        bool changed = false;
        bool on = look.Enabled;
        if(ImGui.Checkbox("On###sh_on", ref on)) { look.Enabled = on; changed = true; }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Fit.Fixed(110f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("Part###sh_part", look.Part))
        {
            if(combo.Success)
                foreach(var p in Shaders.Parts)
                    if(ImGui.Selectable(p, p == look.Part)) { look.Part = p; changed = true; }
        }
        Tooltip("Which of their materials: All, Skin (the body's and face's skin), Hair (with ears and tail), Face (eyes, the rest of the face) or Gear (clothes, accessories, weapons).");
        ImGui.SameLine();
        if(ImGui.SmallButton("Remove###sh_rm"))
            remove = look;


        // where the material changes go
        ImGui.TextDisabled("Materials on:");
        ImGui.SameLine();
        bool mb = look.MaterialBody, mo = look.MaterialOutfit;
        if(ImGui.Checkbox("Body###sh_mat_body", ref mb)) { look.MaterialBody = mb; changed = true; }
        Tooltip("The colour, brightness and glow below go on their body: skin, face, eyes, hair, ears and tail.");
        ImGui.SameLine();
        if(ImGui.Checkbox("Outfit###sh_mat_outfit", ref mo)) { look.MaterialOutfit = mo; changed = true; }
        Tooltip("The colour, brightness and glow below go on what they wear: clothes, accessories, weapons.");
        changed |= Colour("Colour###sh_tint", look.Tint, Vector3.One, v => look.Tint = v, "Multiplies their colour (white: as it is).");
        ImGui.SameLine();
        changed |= Slider("Brightness###sh_bright", look.Brightness, v => look.Brightness = v, 0f, 3f, "Darker (below 1) or brighter (above).");
        changed |= Colour("Glow###sh_glowc", look.Glow, Vector3.One, v => look.Glow = v, "The colour they glow with. Gear and hair glow through their material; skin can't (the game's skin shader has no glow), so Limber draws the skin's glow itself.");
        ImGui.SameLine();
        changed |= Slider("Glow strength###sh_glow", look.GlowStrength, v => look.GlowStrength = v, 0f, 3f, "How much they glow on their own, even in the dark (0: none).");

        // Limber's own drawn effects (no redraw: they show straight away)
        ImGui.TextDisabled("Drawn effects (Limber's own: any part, skin too; show straight away)");
        ImGui.TextDisabled("Effects on:");
        ImGui.SameLine();
        bool eb = look.EffectBody, eo = look.EffectOutfit;
        if(ImGui.Checkbox("Body###sh_fx_body", ref eb)) { look.EffectBody = eb; changed = true; }
        Tooltip("The drawn and material effects below go on their body: skin, face, eyes, hair, ears and tail.");
        ImGui.SameLine();
        if(ImGui.Checkbox("Outfit###sh_fx_outfit", ref eo)) { look.EffectOutfit = eo; changed = true; }
        Tooltip("The drawn and material effects below go on what they wear: clothes, accessories, weapons.");
        changed |= Colour("Light###sh_fx_light", look.Light, new Vector3(1f, 0.55f, 0.85f), v => look.Light = v, "The colour the surface lights up with.");
        ImGui.SameLine();
        changed |= Slider("Light up###sh_fx_lights", look.LightStrength, v => look.LightStrength = v, 0f, 2f, "Lights the whole surface up with that colour, skin included (0: none).");
        changed |= Slider("Pulse###sh_fx_pulse", look.Pulse, v => look.Pulse = v, 0f, 4f, "The light and rim breathe in and out, this many times a second (0: steady).");
        changed |= Colour("Rim###sh_fx_rim", look.Rim, new Vector3(0.55f, 0.8f, 1f), v => look.Rim = v, "The colour of the light round their edges.");
        ImGui.SameLine();
        changed |= Slider("Rim light###sh_fx_rims", look.RimStrength, v => look.RimStrength = v, 0f, 3f, "A light round their edges, as if lit from behind (0: none).");
        changed |= Slider("Rim tightness###sh_fx_rimt", look.RimTightness, v => look.RimTightness = v, 0.5f, 10f, "How close to the edges the rim stays (higher: a thinner line).");
        changed |= Slider("Roundness (cm)###sh_fx_round", look.Roundness, v => look.Roundness = v, 0f, 4f, "How smooth the body looks to the effects that shade by its surface (rim light, metal, glass, stone, ice, X-ray, cel shading, slime...): they read which way the skin faces across this far, so its triangles blend into curves. 0: every triangle shows flat (polygonal). Too high rounds off small shapes too (eyes, lips, fingers): about 0.75 suits most bodies.");
        changed |= Colour("Outline###sh_fx_out", look.Outline, Vector3.Zero, v => look.Outline = v, "The outline's colour.");
        ImGui.SameLine();
        changed |= Slider("Outline width###sh_fx_outw", look.OutlineWidth, v => look.OutlineWidth = v, 0f, 20f, "A cartoon outline round them, this many pixels thick (0: none).");
        changed |= Slider("Pixelate###sh_fx_pix", look.Pixelate, v => look.Pixelate = v, 0f, 40f, "The censor mosaic: they're drawn in square blocks this many pixels wide (0: off).");
        ImGui.SameLine();
        bool gb = look.GameBoy;
        // (it colours the mosaic: nothing to colour without Pixelate)
        ImGui.BeginDisabled(look.Pixelate < 1f);
        if(ImGui.Checkbox("Game Boy colours###sh_fx_gb", ref gb)) { look.GameBoy = gb; changed = true; }
        ImGui.EndDisabled();
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(look.Pixelate < 1f ? "The mosaic in the Game Boy's four shades of green: turn Pixelate up first." : "The mosaic in the Game Boy's four shades of green.");
        bool see = look.SeeThrough;
        if(ImGui.Checkbox("See through walls###sh_fx_see", ref see)) { look.SeeThrough = see; changed = true; }
        Tooltip("Where something's in front of them, a faint silhouette in the rim's colour still shows.");
        bool hide = look.HideBody;
        if(ImGui.Checkbox("Hide their body (effects only)###sh_fx_hide", ref hide)) { look.HideBody = hide; changed = true; }
        Tooltip("Their body (this part) isn't drawn, only the effects on it: the material effects then work on what's behind them, so Glass and Slime show the room through them, Heat haze bends it, and so on. Their shadow stays.");
        changed |= DrawSkinDetail(look);
        changed |= DrawFx(look);
        if(look.HasEffects() && look.Enabled)
            ImGui.TextDisabled($"Marking {Limber.Gpu.EffectRenderer.Drawn} of the game's draws ({Limber.Gpu.EffectRenderer.Views} bone buffers found)");
        if(Limber.Gpu.EffectRenderer.Error.Length > 0)
        {
            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.4f, 1f), "Can't draw the effects: " + Limber.Gpu.EffectRenderer.Error);
            ImGui.SameLine();
            if(ImGui.SmallButton("Try again###sh_fx_retry"))
                Limber.Gpu.EffectRenderer.Retry();
        }

        if(ImGui.SmallButton("Reset###sh_reset"))
        {
            var fresh = new ShaderLook { Character = look.Character, Part = look.Part, Enabled = look.Enabled };
            look.Tint = fresh.Tint; look.Brightness = 1f; look.Glow = fresh.Glow; look.GlowStrength = 0f;
            look.Shine = 1f; look.Reflection = 1f; look.Bumps = 1f; look.Shader = "";
            look.Light = fresh.Light; look.LightStrength = 0f; look.Pulse = 0f; look.Rim = fresh.Rim; look.RimStrength = 0f;
            look.Roundness = fresh.Roundness;
            look.RimTightness = fresh.RimTightness; look.Outline = fresh.Outline; look.OutlineWidth = 0f; look.SeeThrough = false;
            look.Pixelate = 0f; look.GameBoy = false; look.Fx = new(); look.HideBody = false;
            look.MaterialBody = look.MaterialOutfit = look.EffectBody = look.EffectOutfit = true;
            changed = true;
        }
        return changed;
    }

    private static readonly HashSet<string> DetailOffered = new(StringComparer.OrdinalIgnoreCase);

    // Skin detail: muscle and fold definition from other bump maps made for the same body, blended into the skin live.
    private bool DrawSkinDetail(ShaderLook look)
    {
        if(!look.Part.Equals("Skin", StringComparison.OrdinalIgnoreCase) && !look.Part.Equals("All", StringComparison.OrdinalIgnoreCase))
            return false;
        bool changed = false;
        var d = look.Detail ??= new SkinDetail();
        d.Layers ??= new();
        bool on = d.On;
        if(ImGui.Checkbox("Skin detail (muscle and fold definition, from bump maps made for this body)###sh_detail_on", ref on))
        {
            d.On = on;
            changed = true;
        }
        Tooltip("Blends other bump maps made for the same body (the \"buff\", \"extra tummy\" and similar versions most body mods ship) into this character's own copy "
            + "of its skin, as much or as little of each as you like, by body region. The game's own skin shader lights it. The character is drawn again once, "
            + "when this is turned on; the sliders then change the skin as you drag. On the body only (not the face).");
        if(!d.On)
            return changed;
        using var indent = ImRaii.PushIndent();
        string who = look.Character ?? "";
        var maps = SkinDetailBaker.MapsFor(who);
        // (the first time: the body mod's own other maps offered, off, ready to turn up)
        if(d.Layers.Count == 0 && maps.Count > 0 && DetailOffered.Add(who))
        {
            // (nothing in it yet: the body mod's own other maps put in, so the sliders do something straight away)
            d.Suggested = true;
            foreach(var m in maps)
                d.Layers.Add(new SkinDetailLayer { File = m, Strength = 1f });
            changed = true;
        }
        float width = Fit.Label(160f * ImGuiHelpers.GlobalScale);
        bool Slide(string label, float value, Action<float> set, float min, float max, string tip)
        {
            float v = value;
            ImGui.SetNextItemWidth(width);
            bool moved = ImGui.SliderFloat(label, ref v, min, max, "%.2f");
            if(moved)
                set(v);
            Tooltip(tip + " Ctrl+click to type a value.");
            return moved;
        }
        if(d.Layers.Count == 0)
            ImGui.TextWrapped(!SkinDetailBaker.Known(who) ? "Looking at this character's skin..."
                : maps.Count > 0 ? "No maps are in yet, so the sliders below change nothing. Add one:"
                : $"No other bump maps were found beside this body's own ({SkinDetailBaker.FolderFor(who)}), so the sliders below change nothing. Add one with \"Add a map\" (a .tex made for the same body).");
        // maps found beside the body's own that aren't in yet: one press each
        foreach(var m in maps)
        {
            if(d.Layers.Any(l => l.File.Equals(m, StringComparison.OrdinalIgnoreCase)))
                continue;
            if(ImGui.SmallButton($"+ {System.IO.Path.GetFileNameWithoutExtension(m)}###sh_detail_found{m}"))
            {
                d.Layers.Add(new SkinDetailLayer { File = m, Strength = 1f });
                changed = true;
            }
            Tooltip($"Blend this map in.\n{m}");
            ImGui.SameLine();
        }
        ImGui.NewLine();
        int remove = -1;
        for(int i = 0; i < d.Layers.Count; i++)
        {
            var layer = d.Layers[i];
            using var id = ImRaii.PushId($"sh_detail_layer{i}");
            string name = layer.File.Length == 0 ? "(choose a map)" : System.IO.Path.GetFileNameWithoutExtension(layer.File);
            changed |= Slide($"{name}###strength", layer.Strength, v => layer.Strength = v, -1f, 3f,
                $"How much of this map goes into the skin: 0 none, 1 the map as its maker made it, more than 1 exaggerated, below 0 the opposite.\n{layer.File}");
            ImGui.SameLine();
            if(ImGui.SmallButton("File"))
                ImGui.OpenPopup("file");
            Tooltip("Choose which bump map this is.");
            ImGui.SameLine();
            if(ImGui.SmallButton("Remove"))
                remove = i;
            using var popup = ImRaii.Popup("file");
            if(popup)
            {
                foreach(var m in maps)
                    if(ImGui.Selectable(System.IO.Path.GetFileName(m), m.Equals(layer.File, StringComparison.OrdinalIgnoreCase)))
                    {
                        layer.File = m;
                        changed = true;
                    }
                string path = layer.File;
                ImGui.SetNextItemWidth(420f * ImGuiHelpers.GlobalScale);
                if(ImGui.InputTextWithHint("###path", "or paste the full path of a .tex bump map made for this body", ref path, 520))
                {
                    layer.File = path.Trim().Trim('"');
                    changed = true;
                }
            }
        }
        if(remove >= 0)
        {
            d.Layers.RemoveAt(remove);
            changed = true;
        }
        if(ImGui.SmallButton("Add a map###sh_detail_add"))
        {
            d.Layers.Add(new SkinDetailLayer { Strength = 1f });
            changed = true;
        }
        Tooltip("Another bump map to blend in: any .tex made for the same body (same layout as its skin).");
        changed |= Slide("All of it###sh_detail_all", d.Strength, v => d.Strength = v, 0f, 3f, "Every map together.");
        changed |= Slide("Belly and chest###sh_detail_front", d.Front, v => d.Front = v, 0f, 2f, "How much of the detail shows on the front of the torso.");
        changed |= Slide("Back###sh_detail_back", d.Back, v => d.Back = v, 0f, 2f, "How much shows on the back.");
        changed |= Slide("Hips and butt###sh_detail_hips", d.Hips, v => d.Hips = v, 0f, 2f, "How much shows around the hips, groin and butt.");
        changed |= Slide("Thighs###sh_detail_thighs", d.Thighs, v => d.Thighs = v, 0f, 2f, "How much shows on the thighs.");
        changed |= Slide("Knees and lower legs###sh_detail_lower", d.Lower, v => d.Lower = v, 0f, 2f, "How much shows on the knees, shins and calves.");
        changed |= Slide("Arms###sh_detail_arms", d.Arms, v => d.Arms = v, 0f, 2f, "How much shows on the arms and hands.");
        if(SkinDetailBaker.Status.Length > 0)
            ImGui.TextDisabled(SkinDetailBaker.Status);
        return changed;
    }

    // The look's material effects: added from a list by group, each with its own colours and settings, in order.
    private bool DrawFx(ShaderLook look)
    {
        bool changed = false;
        var list = look.Fx ??= new();
        {
            // The Koikatsu-style skin effects: their own switches here (their settings show in the list below once on).
            foreach(var (Koi, label, tip) in new[]
            {
                ("Body definition", "Body definition (creases, contact shadows, muscle detail)",
                    "Brings out the body's own shape: shadow in the creases and where parts rest on each other, light on the ridges, stronger muscle detail. "
                    + "Its colours and sliders appear just below once it's ticked. On a look whose Part is All it covers the face and body together."),
                ("Koikatsu skin shading", "Koikatsu skin shading (soft tinted shadows, shine, rim)",
                    "Shades this look's part like Koikatsu does skin: a warm shadow following the body's curves, a glossy shine and a rim of light. "
                    + "Its colours and sliders appear just below once it's ticked."),
            })
            {
            int at = list.FindIndex(f => f.Kind == Koi);
            bool has = at >= 0 && list[at].On;
            if(ImGui.Checkbox($"{label}###sh_koi_{Koi}", ref has))
            {
                if(!has && at >= 0)
                    list.RemoveAt(at);
                else if(has && at >= 0)
                    list[at].On = true;
                else if(has && list.Count < 8 && MaterialFx.DefOf(Koi) is { } kd)
                    list.Add(MaterialFx.New(kd));
                if(has && Koi == "Koikatsu skin shading")
                    look.Roundness = MathF.Max(look.Roundness, 2.5f); // (soft shading shows every flat triangle otherwise)
                changed = true;
            }
            Tooltip(tip);
            }
        }
        ImGui.TextDisabled($"Material effects ({list.Count}/8, applied top to bottom)");
        ImGui.SetNextItemWidth(Fit.Fixed(240f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("###sh_fx_add", "Add a material effect..."))
        {
            if(combo.Success)
                foreach(var group in MaterialFx.Defs.GroupBy(d => d.Group))
                {
                    ImGui.TextDisabled(group.Key);
                    foreach(var d in group)
                    {
                        if(ImGui.Selectable($"  {d.Name}###sh_fx_new_{d.Id}") && list.Count < 8)
                        {
                            list.Add(MaterialFx.New(d));
                            // (soft shading shows every flat triangle unless the surface reads round)
                            if(d.Id == 52)
                                look.Roundness = MathF.Max(look.Roundness, 2.5f);
                            changed = true;
                        }
                        Tooltip(d.Tip);
                    }
                }
        }
        int remove = -1, up = -1;
        for(int i = 0; i < list.Count; i++)
        {
            var f = list[i];
            var d = MaterialFx.DefOf(f.Kind);
            using var id = ImRaii.PushId($"fx{i}");
            bool on = f.On;
            if(ImGui.Checkbox($"{(d?.Name ?? f.Kind)}###on", ref on)) { f.On = on; changed = true; }
            if(d != null)
                Tooltip(d.Tip);
            ImGui.SameLine();
            if(i > 0 && ImGui.SmallButton("Up###up"))
                up = i;
            if(i > 0)
                ImGui.SameLine();
            if(ImGui.SmallButton("Remove###rm"))
                remove = i;
            if(!f.On || d == null)
                continue;
            using var indent = ImRaii.PushIndent();
            changed |= Slider("Amount###amt", f.Strength, v => f.Strength = v, 0f, 1f, "How much of the effect (0: none, 1: all of it).");
            if(d.Moves)
                changed |= Slider("Speed###spd", f.Speed, v => f.Speed = v, -5f, 5f, "How fast it moves (negative: backwards, 0: still).");
            if(d.ALabel != null)
                changed |= Colour($"{d.ALabel}###ca", f.A, d.ADefault, v => f.A = v, d.ALabel);
            if(d.BLabel != null)
            {
                if(d.ALabel != null)
                    ImGui.SameLine();
                changed |= Colour($"{d.BLabel}###cb", f.B, d.BDefault, v => f.B = v, d.BLabel);
            }
            f.P ??= [0f, 0f, 0f, 0f];
            if(f.P.Length < 8)
            {
                // (settings added since this effect was made start at their defaults)
                var grown = MaterialFx.New(d).P;
                Array.Copy(f.P, grown, f.P.Length);
                f.P = grown;
            }
            for(int k = 0; k < d.Params.Length && k < 8; k++)
            {
                var p = d.Params[k];
                int at = k;
                changed |= Slider($"{p.Label}###p{k}", f.P[k], v => f.P[at] = v, p.Min, p.Max, p.Tip.Length > 0 ? p.Tip : p.Label + ".");
            }
            if(ImGui.SmallButton("Defaults###def"))
            {
                var fresh = MaterialFx.New(d);
                f.A = fresh.A; f.B = fresh.B; f.P = fresh.P; f.Strength = 1f; f.Speed = 1f;
                changed = true;
            }
        }
        if(remove >= 0)
        {
            list.RemoveAt(remove);
            changed = true;
        }
        else if(up > 0)
        {
            (list[up - 1], list[up]) = (list[up], list[up - 1]);
            changed = true;
        }
        return changed;
    }

    private static bool Colour(string label, float[]? value, Vector3 fallback, Action<float[]> set, string tip)
    {
        // (with its opacity: the fourth value, 1 when it has none)
        var c = value is { Length: >= 3 } ? new Vector4(value[0], value[1], value[2], value.Length >= 4 ? value[3] : 1f) : new Vector4(fallback, 1f);
        bool moved = ImGui.ColorEdit4(label, ref c, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf);
        if(moved)
            set([c.X, c.Y, c.Z, c.W]);
        Tooltip(tip + " (Opacity: how much of this colour.)");
        return moved;
    }

    private static bool Slider(string label, float value, Action<float> set, float min, float max, string tip)
    {
        ImGui.SetNextItemWidth(Fit.Label(160f * ImGuiHelpers.GlobalScale));
        bool moved = ImGui.SliderFloat(label, ref value, min, max, "%.2f");
        if(moved)
            set(value);
        Tooltip(tip + " Ctrl+click to type a value.");
        return moved;
    }

    private void DrawPresets(ShaderLook? picked, List<ShaderPreset> presets)
    {
        ImGui.Separator();
        ImGui.TextUnformatted("Presets");
        ImGui.TextDisabled(picked == null ? "Press \"Use for presets\" on a look to save it or load one onto it."
            : $"Look: {picked.Character}, {picked.Part}");
        ImGui.SetNextItemWidth(Fit.Fixed(200f * ImGuiHelpers.GlobalScale));
        ImGui.InputTextWithHint("###sh_preset_name", "Preset name", ref _presetName, 64);
        ImGui.SameLine();
        using(ImRaii.Disabled(picked == null || _presetName.Trim().Length == 0))
        {
            if(ImGui.Button("Save###sh_preset_save") && picked != null)
            {
                var name = _presetName.Trim();
                var copy = picked.Clone();
                copy.Character = "";
                presets.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                presets.Add(new ShaderPreset { Name = name, Look = copy });
                _config.Save();
                _status = $"Saved \"{name}\".";
            }
        }
        ShaderPreset? drop = null;
        foreach(var p in presets)
        {
            using var id = ImRaii.PushId($"shp_{p.Name}");
            using(ImRaii.Disabled(picked == null))
            {
                if(ImGui.SmallButton("Load") && picked != null)
                {
                    var l = p.Look.Clone();
                    picked.Tint = l.Tint; picked.Brightness = l.Brightness; picked.Glow = l.Glow; picked.GlowStrength = l.GlowStrength;
                    picked.Shine = l.Shine; picked.Reflection = l.Reflection; picked.Bumps = l.Bumps; picked.Shader = l.Shader;
                    picked.Light = l.Light; picked.LightStrength = l.LightStrength; picked.Pulse = l.Pulse; picked.Rim = l.Rim;
                    picked.Roundness = l.Roundness;
                    picked.RimStrength = l.RimStrength; picked.RimTightness = l.RimTightness; picked.Outline = l.Outline;
                    picked.OutlineWidth = l.OutlineWidth; picked.SeeThrough = l.SeeThrough; picked.Pixelate = l.Pixelate; picked.GameBoy = l.GameBoy; picked.Fx = l.Fx; picked.HideBody = l.HideBody;
                    picked.MaterialBody = l.MaterialBody; picked.MaterialOutfit = l.MaterialOutfit; picked.EffectBody = l.EffectBody; picked.EffectOutfit = l.EffectOutfit;
                    _config.Save();
                    _status = $"Loaded \"{p.Name}\" onto {picked.Character}.";
                }
            }
            ImGui.SameLine();
            if(ImGui.SmallButton("Delete"))
                drop = p;
            ImGui.SameLine();
            ImGui.TextUnformatted(p.Name);
        }
        if(drop != null)
        {
            presets.Remove(drop);
            _config.Save();
        }
    }
}
