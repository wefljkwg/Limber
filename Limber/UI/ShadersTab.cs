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

    private string _who = "";                       // the character being edited
    private readonly Dictionary<string, string> _partOf = new(StringComparer.OrdinalIgnoreCase); // its part being edited

    public void Draw()
    {
        var looks = _config.ShaderLooks ??= new();
        var presets = _config.ShaderPresets ??= new();
        var names = looks.Select(l => l.Character ?? "").Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if(!names.Contains(_who, StringComparer.OrdinalIgnoreCase))
            _who = names.FirstOrDefault(n => _selection.Actor.IsSet && n.Equals(_selection.Actor.Name, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault() ?? "";

        // ---- Who: the characters with a look, and adding someone
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Character");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Fit.Fixed(220f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("###sh_who", _who.Length > 0 ? _who : "(nobody yet)"))
        {
            if(combo.Success)
                foreach(var n in names)
                    if(ImGui.Selectable($"{n}###sh_who_{n}", n.Equals(_who, StringComparison.OrdinalIgnoreCase)))
                        _who = n;
        }
        Tooltip("Whose look you're changing. Only that character changes (players, NPCs, actors, placed props), and only on your screen.");
        ImGui.SameLine();
        var around = _selection.ListCharacters().Where(c => !string.IsNullOrEmpty(c.Name)).ToList();
        var labels = ActorNames.Of(around);
        ImGui.SetNextItemWidth(Fit.Fixed(150f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("###sh_add", "Add someone..."))
        {
            if(combo.Success)
            {
                var done = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                foreach(var c in around)
                {
                    if(!done.Add(c.Name!))
                        continue;
                    string label = (labels.TryGetValue(c.Address, out var l) ? l : c.Name!) + ActorNames.Distance(c);
                    if(ImGui.Selectable($"{label}###sh_near_{c.Address}"))
                    {
                        looks.Add(new ShaderLook { Character = c.Name! });
                        _who = c.Name!;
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
                            _who = name;
                            _config.Save();
                        }
                    }
            }
        }
        Tooltip("Someone around you (or a placed prop) who has no look yet.");
        if(_selection.Actor.IsSet && !string.IsNullOrEmpty(_selection.Actor.Name) && !names.Contains(_selection.Actor.Name, StringComparer.OrdinalIgnoreCase))
        {
            ImGui.SameLine();
            if(ImGui.Button($"Add {_selection.Actor.Name}###sh_add_sel"))
            {
                looks.Add(new ShaderLook { Character = _selection.Actor.Name });
                _who = _selection.Actor.Name;
                _config.Save();
            }
        }
        if(_who.Length == 0)
        {
            ImGui.TextDisabled("Nobody has a shader look yet. Add someone above.");
            return;
        }
        Shaders.Watching = _who;
        ImGui.SameLine();
        if(ImGui.Button("Draw again###sh_redraw"))
            _shaders.Redraw(_who);
        Tooltip("Draws them again (if a change didn't show).");
        ImGui.SameLine();
        if(ImGui.Button("Remove them###sh_rm_who"))
            ImGui.OpenPopup("sh_rm_who_ask");
        Tooltip("Takes every look off this character.");
        using(var ask = ImRaii.Popup("sh_rm_who_ask"))
        {
            if(ask)
            {
                ImGui.TextUnformatted($"Take every look off {_who}?");
                if(ImGui.Button("Yes, remove###sh_rm_who_yes"))
                {
                    looks.RemoveAll(l => _who.Equals(l.Character, StringComparison.OrdinalIgnoreCase));
                    _config.Save();
                    ImGui.CloseCurrentPopup();
                    return;
                }
            }
        }

        // ---- Which part of them: one look each (a part's own look wins over All)
        var mine = looks.Where(l => _who.Equals(l.Character, StringComparison.OrdinalIgnoreCase)).ToList();
        _partOf.TryGetValue(_who, out var part);
        if(!mine.Any(l => l.Part.Equals(part, StringComparison.OrdinalIgnoreCase)))
            part = mine[0].Part;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Part");
        Tooltip("Each part of them can have its own look: All (everything), Skin (the body's and face's skin), Hair (with ears and tail), "
                + "Face (eyes, the rest of the face) or Gear (clothes, accessories, weapons). A part's own look wins over All.");
        foreach(var p in Shaders.Parts)
        {
            var have = mine.FirstOrDefault(l => l.Part.Equals(p, StringComparison.OrdinalIgnoreCase));
            ImGui.SameLine();
            if(have != null)
            {
                bool current = p.Equals(part, StringComparison.OrdinalIgnoreCase);
                using var colour = ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive), current);
                if(ImGui.Button($"{p}{(have.Enabled ? "" : " (off)")}###sh_part_{p}"))
                    part = p;
            }
            else
            {
                if(ImGui.Button($"+ {p}###sh_part_{p}"))
                {
                    looks.Add(new ShaderLook { Character = _who, Part = p });
                    part = p;
                    _config.Save();
                }
                Tooltip($"Give their {p.ToLowerInvariant()} a look of its own.");
            }
        }
        _partOf[_who] = part ?? "All";
        var look = looks.FirstOrDefault(l => _who.Equals(l.Character, StringComparison.OrdinalIgnoreCase) && l.Part.Equals(part, StringComparison.OrdinalIgnoreCase));
        if(look == null)
            return;
        ImGui.Separator();
        using var id = ImRaii.PushId($"sh_{looks.IndexOf(look)}");
        bool changed = false;
        bool on = look.Enabled;
        if(ImGui.Checkbox($"{look.Part} look on###sh_on", ref on)) { look.Enabled = on; changed = true; }
        ImGui.SameLine();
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
            if(look.Detail != null)
                look.Detail.On = false;
            look.PenisToo = false;
            changed = true;
        }
        Tooltip("Everything on this part's look back to nothing.");
        ImGui.SameLine();
        if(ImGui.SmallButton("Remove this part's look###sh_rm"))
        {
            looks.Remove(look);
            _config.Save();
            return;
        }

        bool skinPart = look.Part.Equals("Skin", StringComparison.OrdinalIgnoreCase) || look.Part.Equals("All", StringComparison.OrdinalIgnoreCase);
        using(var tabs = ImRaii.TabBar("###sh_sections"))
        {
            if(tabs)
            {
                using(var tab = ImRaii.TabItem("Colour and glow###sh_t_colour"))
                    if(tab)
                        changed |= DrawColour(look);
                if(skinPart)
                    using(var tab = ImRaii.TabItem("Skin###sh_t_skin"))
                        if(tab)
                            changed |= DrawSkin(look);
                using(var tab = ImRaii.TabItem("Light and outline###sh_t_light"))
                    if(tab)
                        changed |= DrawLight(look);
                using(var tab = ImRaii.TabItem($"Effects ({(look.Fx ?? new()).Count(f => f.On)})###sh_t_fx"))
                    if(tab)
                        changed |= DrawEffects(look);
                using(var tab = ImRaii.TabItem("Presets###sh_t_presets"))
                    if(tab)
                        DrawPresets(look, presets);
            }
        }
        if(changed)
            _config.Save();

        // ---- What's happening
        if(Limber.Gpu.EffectRenderer.Error.Length > 0)
        {
            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.4f, 1f), "Can't draw the effects: " + Limber.Gpu.EffectRenderer.Error);
            ImGui.SameLine();
            if(ImGui.SmallButton("Try again###sh_fx_retry"))
                Limber.Gpu.EffectRenderer.Retry();
        }
        if(Limber.Gpu.EffectRenderer.PropStatus.Length > 0)
            ImGui.TextDisabled(Limber.Gpu.EffectRenderer.PropStatus);
        if(_status.Length > 0)
            ImGui.TextDisabled(_status);
    }

    // Where a look's two halves go, for a look on everything (a part's own look is only ever on that part).
    private bool DrawWhere(ShaderLook look, bool effects)
    {
        bool body = effects ? look.EffectBody : look.MaterialBody, outfit = effects ? look.EffectOutfit : look.MaterialOutfit;
        bool gear = look.Part.Equals("Gear", StringComparison.OrdinalIgnoreCase), all = look.Part.Equals("All", StringComparison.OrdinalIgnoreCase);
        // (shown when it matters: a look on everything, or one that's been turned off for its own part)
        if(!all && (gear ? outfit : body))
            return false;
        bool changed = false;
        ImGui.TextDisabled("On their:");
        ImGui.SameLine();
        if(all || !gear)
        {
            if(ImGui.Checkbox($"Body###sh_where_b{effects}", ref body))
            {
                if(effects) look.EffectBody = body; else look.MaterialBody = body;
                changed = true;
            }
            Tooltip("Their body: skin, face, eyes, hair, ears and tail.");
            ImGui.SameLine();
        }
        if(all || gear)
        {
            if(ImGui.Checkbox($"Outfit###sh_where_o{effects}", ref outfit))
            {
                if(effects) look.EffectOutfit = outfit; else look.MaterialOutfit = outfit;
                changed = true;
            }
            Tooltip("What they wear: clothes, accessories, weapons.");
        }
        else
            ImGui.NewLine();
        return changed;
    }

    // The material's own colour, brightness and glow (the character is drawn again a moment after a change).
    private bool DrawColour(ShaderLook look)
    {
        bool changed = DrawWhere(look, false);
        changed |= Colour("Colour###sh_tint", look.Tint, Vector3.One, v => look.Tint = v, "Multiplies their colour (white: as it is).");
        ImGui.SameLine();
        changed |= Slider("Brightness###sh_bright", look.Brightness, v => look.Brightness = v, 0f, 3f, "Darker (below 1) or brighter (above).");
        changed |= Colour("Glow###sh_glowc", look.Glow, Vector3.One, v => look.Glow = v, "The colour they glow with. Gear and hair glow through their material; skin can't (the game's skin shader has no glow), so Limber draws the skin's glow itself.");
        ImGui.SameLine();
        changed |= Slider("Glow strength###sh_glow", look.GlowStrength, v => look.GlowStrength = v, 0f, 3f, "How much they glow on their own, even in the dark (0: none).");
        ImGui.TextDisabled("These change the material itself: the character is drawn again once, a moment after you stop dragging.");
        return changed;
    }

    // Everything that's about skin: its detail, the Koikatsu-style shading, and a penis model taking the same look.
    private bool DrawSkin(ShaderLook look)
    {
        bool changed = false;
        string who = look.Character ?? "";
        if(Shaders.HasPenisModel(who))
        {
            bool penis = look.PenisToo;
            if(ImGui.Checkbox("Also on their penis model###sh_penis", ref penis)) { look.PenisToo = penis; changed = true; }
            Tooltip("They're wearing a penis model as gear (an accessory or clothing that follows the shaft's bones). On: it takes this skin look too, "
                    + "its colour, glow and effects, instead of being treated as gear. The character is drawn again once.");
        }
        else if(look.PenisToo)
        {
            bool penis = true;
            if(ImGui.Checkbox("Also on their penis model (none worn right now)###sh_penis", ref penis)) { look.PenisToo = penis; changed = true; }
        }
        changed |= DrawSkinDetail(look);
        var list = look.Fx ??= new();
        // The Koikatsu-style skin effects: their own switches here, their settings just under each once on.
        foreach(var (kind, label, tip) in new[]
        {
            ("Body definition", "Body definition (creases, contact shadows, muscle detail)",
                "Brings out the body's own shape: shadow in the creases and where parts rest on each other, light on the ridges, stronger muscle detail. "
                + "On a look whose Part is All it covers the face and body together."),
            ("Koikatsu skin shading", "Koikatsu skin shading (soft tinted shadows, shine, rim)",
                "Shades this look's part like Koikatsu does skin: a warm shadow following the body's curves, a glossy shine and a rim of light."),
        })
        {
            int at = list.FindIndex(f => f.Kind == kind);
            bool has = at >= 0 && list[at].On;
            if(ImGui.Checkbox($"{label}###sh_koi_{kind}", ref has))
            {
                if(!has && at >= 0)
                    list.RemoveAt(at);
                else if(has && at >= 0)
                    list[at].On = true;
                else if(has && list.Count < 8 && MaterialFx.DefOf(kind) is { } kd)
                    list.Add(MaterialFx.New(kd));
                if(has && kind == "Koikatsu skin shading")
                    look.Roundness = MathF.Max(look.Roundness, 2.5f); // (soft shading shows every flat triangle otherwise)
                changed = true;
            }
            Tooltip(tip);
            at = list.FindIndex(f => f.Kind == kind);
            if(at >= 0 && list[at].On)
            {
                using var fxId = ImRaii.PushId($"skinfx{kind}");
                using var indent = ImRaii.PushIndent();
                changed |= DrawFxSettings(list[at]);
            }
        }
        return changed;
    }

    // Limber's own drawn light, rim and outline (no redraw: they show straight away).
    private bool DrawLight(ShaderLook look)
    {
        bool changed = DrawWhere(look, true);
        changed |= Colour("Light###sh_fx_light", look.Light, new Vector3(1f, 0.55f, 0.85f), v => look.Light = v, "The colour the surface lights up with.");
        ImGui.SameLine();
        changed |= Slider("Light up###sh_fx_lights", look.LightStrength, v => look.LightStrength = v, 0f, 2f, "Lights the whole surface up with that colour, skin included (0: none).");
        changed |= Colour("Rim###sh_fx_rim", look.Rim, new Vector3(0.55f, 0.8f, 1f), v => look.Rim = v, "The colour of the light round their edges.");
        ImGui.SameLine();
        changed |= Slider("Rim light###sh_fx_rims", look.RimStrength, v => look.RimStrength = v, 0f, 3f, "A light round their edges, as if lit from behind (0: none).");
        changed |= Slider("Rim tightness###sh_fx_rimt", look.RimTightness, v => look.RimTightness = v, 0.5f, 10f, "How close to the edges the rim stays (higher: a thinner line).");
        changed |= Slider("Pulse###sh_fx_pulse", look.Pulse, v => look.Pulse = v, 0f, 4f, "The light and rim breathe in and out, this many times a second (0: steady).");
        changed |= Colour("Outline###sh_fx_out", look.Outline, Vector3.Zero, v => look.Outline = v, "The outline's colour.");
        ImGui.SameLine();
        changed |= Slider("Outline width###sh_fx_outw", look.OutlineWidth, v => look.OutlineWidth = v, 0f, 20f, "A cartoon outline round them, this many pixels thick (0: none).");
        bool see = look.SeeThrough;
        if(ImGui.Checkbox("See through walls###sh_fx_see", ref see)) { look.SeeThrough = see; changed = true; }
        Tooltip("Where something's in front of them, a faint silhouette in the rim's colour still shows.");
        return changed;
    }

    // The material effects (metal, glass, slime...), the mosaic, and the settings they share.
    private bool DrawEffects(ShaderLook look)
    {
        bool changed = DrawWhere(look, true);
        changed |= DrawFx(look);
        ImGui.Separator();
        changed |= Slider("Roundness (cm)###sh_fx_round", look.Roundness, v => look.Roundness = v, 0f, 4f, "How smooth the body looks to the effects that shade by its surface (rim light, metal, glass, stone, ice, X-ray, cel shading...): 0 shows every triangle flat, higher reads the surface over a wider patch.");
        changed |= Slider("Pixelate###sh_fx_pix", look.Pixelate, v => look.Pixelate = v, 0f, 40f, "The censor mosaic: they're drawn in square blocks this many pixels wide (0: off).");
        ImGui.SameLine();
        bool gb = look.GameBoy;
        // (it colours the mosaic: nothing to colour without Pixelate)
        ImGui.BeginDisabled(look.Pixelate < 1f);
        if(ImGui.Checkbox("Game Boy colours###sh_fx_gb", ref gb)) { look.GameBoy = gb; changed = true; }
        ImGui.EndDisabled();
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(look.Pixelate < 1f ? "The mosaic in the Game Boy's four shades of green: turn Pixelate up first." : "The mosaic in the Game Boy's four shades of green.");
        bool hide = look.HideBody;
        if(ImGui.Checkbox("Hide their body (effects only)###sh_fx_hide", ref hide)) { look.HideBody = hide; changed = true; }
        Tooltip("Their body (this part) isn't drawn, only the effects on it: the material effects then work on what's behind them, so Glass and Slime show the room through them, Heat haze bends it, and so on. Their shadow stays.");
        if(look.HasEffects() && look.Enabled)
            ImGui.TextDisabled($"Marking {Limber.Gpu.EffectRenderer.Drawn} of the game's draws ({Limber.Gpu.EffectRenderer.Views} bone buffers found)");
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
        // (room kept on the right for the longest label and a map's two buttons)
        float width = MathF.Max(120f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - 270f * ImGuiHelpers.GlobalScale);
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
        bool offered = false;
        foreach(var m in maps)
        {
            if(d.Layers.Any(l => l.File.Equals(m, StringComparison.OrdinalIgnoreCase)))
                continue;
            offered = true;
            if(ImGui.SmallButton($"+ {System.IO.Path.GetFileNameWithoutExtension(m)}###sh_detail_found{m}"))
            {
                d.Layers.Add(new SkinDetailLayer { File = m, Strength = 1f });
                changed = true;
            }
            Tooltip($"Blend this map in.\n{m}");
            ImGui.SameLine();
        }
        if(offered)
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
        ImGui.SetNextItemWidth(Fit.Fixed(240f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("###sh_fx_add", $"Add an effect... ({list.Count}/8)"))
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
        Tooltip("Metal, glass, slime, stone and the rest: up to eight, applied top to bottom.");
        int remove = -1, up = -1;
        for(int i = 0; i < list.Count; i++)
        {
            var f = list[i];
            var d = MaterialFx.DefOf(f.Kind);
            using var id = ImRaii.PushId($"fx{i}");
            bool on = f.On;
            if(ImGui.Checkbox("###on", ref on)) { f.On = on; changed = true; }
            Tooltip("On or off, keeping its settings.");
            ImGui.SameLine();
            bool open = ImGui.TreeNodeEx($"{(d?.Name ?? f.Kind)}###node", ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.AllowItemOverlap);
            if(d != null)
                Tooltip(d.Tip);
            ImGui.SameLine(ImGui.GetContentRegionMax().X - 110f * ImGuiHelpers.GlobalScale);
            if(i > 0)
            {
                if(ImGui.SmallButton("Up###up"))
                    up = i;
                ImGui.SameLine();
            }
            if(ImGui.SmallButton("Remove###rm"))
                remove = i;
            if(!open)
                continue;
            if(d != null)
                changed |= DrawFxSettings(f);
            ImGui.TreePop();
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

    // One material effect's own settings.
    private static bool DrawFxSettings(MaterialFx f)
    {
        var d = MaterialFx.DefOf(f.Kind);
        if(d == null)
            return false;
        bool changed = false;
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
        ImGui.TextDisabled(picked == null ? "" : $"Save {picked.Character}'s {picked.Part} look to put on anyone, or load a saved one onto it.");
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
