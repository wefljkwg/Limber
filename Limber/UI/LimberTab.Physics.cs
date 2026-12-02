using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Limber.UI;

// The Body physics and Physics collisions pages: tabs instead of sections that fold open, every part's switches in one
// table, and each character's own part switches.
public sealed partial class LimberTab
{
    /// <summary>Opens the Body physics guide window.</summary>
    public Action? ShowPhysicsHelp { get; set; }

    private int _partSection; // the chosen part's settings shown: 0 motion, 1 shape, 2 blend shapes, 3 bone placement

    // A part's bit in each character's part switches (RigSettings.PartsOff; the same bits the skin physics uses).
    private static int PartBit(string key) => key switch { "breasts" => 1, "butt" => 2, "testicles" => 4, "belly" => 8, "thighs" => 16, _ => 0 };

    public void DrawRiggingTab()
    {
        bool physicsOn = _config.BodyPhysicsOn;
        if(ImGui.Checkbox("Body physics on###lmb_physics_on", ref physicsOn))
        {
            _config.BodyPhysicsOn = physicsOn;
            _config.Save();
        }
        Tooltip("Turns all body physics on or off: the soft breasts, butt, testicles and belly, and the skin physics (off whenever Limber starts).");
        if(ShowPhysicsHelp != null)
        {
            ImGui.SameLine();
            if(ImGui.SmallButton("How to use this###lmb_physics_help"))
                ShowPhysicsHelp();
            Tooltip("Opens a guide: what Body physics does, what you need, setting it up, the sliders, and what to do if it doesn't work.");
        }
        {
            ImGui.SameLine();
            int ticked = _config.PhysicsCharacters?.Count ?? 0, own = _config.PartsOff?.Count(p => p.Value != 0) ?? 0;
            ImGui.TextDisabled((_config.PhysicsOnlyTicked ? $"· on {ticked} ticked character(s)" : "· on everyone")
                + (own > 0 ? $", {own} with parts off" : "") + (_config.LiveRig ? " · live rig" : " · rigged models"));
        }
        using var bar = ImRaii.TabBar("###lmb_physics_tabs");
        if(!bar.Success)
            return;
        using(var tab = ImRaii.TabItem("Parts###lmb_pt_parts"))
            if(tab.Success)
                DrawPartsPage();
        using(var tab = ImRaii.TabItem("Characters###lmb_pt_who"))
            if(tab.Success)
                DrawPhysicsCharacters();
        using(var tab = ImRaii.TabItem("Skin###lmb_pt_skin"))
            if(tab.Success)
            {
                DrawSkinPhysics();
                DrawLiveMesh(1);
            }
        using(var tab = ImRaii.TabItem("Setup###lmb_pt_setup"))
            if(tab.Success)
                DrawPhysicsSetup();
        using(var tab = ImRaii.TabItem("Game physics###lmb_pt_game"))
            if(tab.Success)
                GamePhysicsSection.Draw(_config, _selection.Actor, header: false);
        using(var tab = ImRaii.TabItem("Advanced###lmb_pt_adv"))
            if(tab.Success)
            {
                ImGui.TextWrapped("Starting the skin physics by hand, and what it's doing. Nothing here is needed normally.");
                DrawLiveMesh(0);
            }
    }

    // Every part's switches (physics, collisions, skin) and what it's doing, in one table.
    private void DrawPartsTable(bool status)
    {
        if(!ImGui.BeginTable("###lmb_parts_table", status ? 5 : 4, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
            return;
        ImGui.TableSetupColumn("Part", ImGuiTableColumnFlags.WidthFixed, 90f * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Physics");
        ImGui.TableSetupColumn("Collisions");
        ImGui.TableSetupColumn("Skin");
        if(status)
            ImGui.TableSetupColumn("Now", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        void Centre()
        {
            ImGui.TableNextColumn();
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetColumnWidth() - ImGui.GetFrameHeight()) * 0.5f));
        }
        foreach(var part in Limber.BodyRig.RigParts.All)
        {
            using var rowId = ImRaii.PushId("pt_" + part.Key);
            var soft = SoftFor(part);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(part.Label);
            Centre();
            bool enabled = soft.Enabled;
            if(ImGui.Checkbox("###pt_on", ref enabled))
            {
                soft.Enabled = enabled;
                _config.Save();
            }
            Tooltip($"Soft {part.Label.ToLowerInvariant()}: the part swings, bounces and jiggles. Off: it stays as the body mod has it.");
            Centre();
            bool collide = soft.Collisions;
            using(ImRaii.Disabled(!enabled))
                if(ImGui.Checkbox("###pt_collide", ref collide))
                {
                    soft.Collisions = collide;
                    _config.Save();
                }
            Tooltip("Arms, hands, thighs and the floor push it (which ones, and how: Body > Physics collisions).");
            Centre();
            DrawSkinSwitch(part.Key, part.Label, true);
            if(status)
            {
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                DrawSoftStatus(part);
            }
        }
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Thighs");
        Tooltip("The thighs have no physics bones of their own: only their skin gives (dents under a hand, a cheek resting on them).");
        ImGui.TableNextColumn();
        ImGui.TableNextColumn();
        Centre();
        DrawSkinSwitch("thighs", "Thighs", true);
        if(status)
        {
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("skin only");
        }
        ImGui.EndTable();
    }

    // The Parts tab: the table, then one part's settings (the part and the kind of setting chosen with tabs and buttons).
    private void DrawPartsPage()
    {
        DrawPartsTable(true);
        ImGui.TextDisabled("These switches are for everyone. One character's own: the Characters tab.");
        ImGui.Spacing();
        using var bar = ImRaii.TabBar("###lmb_part_tabs");
        if(!bar.Success)
            return;
        foreach(var part in Limber.BodyRig.RigParts.All)
        {
            using var item = ImRaii.TabItem($"{part.Label}###lmb_part_{part.Key}");
            if(!item.Success)
                continue;
            using var id = ImRaii.PushId(part.Key);
            string[] sections = ["Motion", "Shape", "Blend shapes", "Bone placement"];
            for(int k = 0; k < sections.Length; k++)
            {
                if(k > 0)
                    ImGui.SameLine();
                if(ImGui.RadioButton($"{sections[k]}###lmb_part_section_{k}", _partSection == k))
                    _partSection = k;
            }
            ImGui.Separator();
            if(_partSection == 3)
                DrawBonePlacement(part);
            else
            {
                if(_partSection == 0 && part == Limber.BodyRig.RigParts.Belly)
                    DrawPregnancy();
                DrawSoftBody(part, _partSection);
            }
        }
    }

    // The Characters tab: who has physics at all, and each character's own part switches.
    private void DrawPhysicsCharacters()
    {
        bool changed = false;
        bool only = _config.PhysicsOnlyTicked;
        var ticked = _config.PhysicsCharacters ??= new();
        var off = _config.PartsOff ??= new();
        var chosen = _selection.Actor;
        if(ImGui.RadioButton("Everyone###lmb_who_all", !only))
        {
            _config.PhysicsOnlyTicked = only = false;
            changed = true;
        }
        Tooltip("Body physics works on every character it can.");
        ImGui.SameLine();
        if(ImGui.RadioButton("Only the characters ticked###lmb_who_some", only))
        {
            _config.PhysicsOnlyTicked = only = true;
            // (starting with the chosen character ticked, so turning it on doesn't switch everything off at once)
            if(ticked.Count == 0 && chosen.IsSet && !string.IsNullOrEmpty(chosen.Name))
                ticked.Add(chosen.Name);
            changed = true;
        }
        Tooltip("Body physics works only on the characters ticked under On below (kept by name); everyone else is left as they are.");
        var here = new List<string>();
        foreach(var a in _selection.ListCharacters())
            if(!string.IsNullOrEmpty(a.Name) && !here.Contains(a.Name))
                here.Add(a.Name);
        var names = here.Concat(ticked.Concat(off.Where(p => p.Value != 0).Select(p => p.Key)).Where(n => !here.Contains(n)).Distinct()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)).ToList();
        ImGui.TextWrapped("Each character's own parts: untick one and that part has no physics on that character (no swing, no collisions, no skin physics), "
            + "whatever the Parts tab says. A part switched off on the Parts tab is off for everyone.");
        (string Key, string Label)[] parts = [("breasts", "Breasts"), ("butt", "Butt"), ("testicles", "Testicles"), ("belly", "Belly"), ("thighs", "Thighs")];
        if(ImGui.BeginTable("###lmb_who_table", 2 + parts.Length, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            ImGui.TableSetupColumn("Character", ImGuiTableColumnFlags.WidthFixed,
                MathF.Max(120f * ImGuiHelpers.GlobalScale, names.Select(n => ImGui.CalcTextSize(n + " (not here)").X).DefaultIfEmpty(0f).Max()));
            ImGui.TableSetupColumn("On");
            foreach(var p in parts)
                ImGui.TableSetupColumn(p.Label);
            ImGui.TableHeadersRow();
            void Centre()
            {
                ImGui.TableNextColumn();
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetColumnWidth() - ImGui.GetFrameHeight()) * 0.5f));
            }
            foreach(var n in names)
            {
                using var rowId = ImRaii.PushId("who_" + n);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                bool present = here.Contains(n);
                if(chosen.IsSet && chosen.Name == n)
                    ImGui.TextUnformatted(n);
                else
                    ImGui.TextColored(present ? new Vector4(0.85f, 0.85f, 0.85f, 1f) : new Vector4(0.55f, 0.55f, 0.55f, 1f), present ? n : n + " (not here)");
                Centre();
                bool on = !only || ticked.Contains(n);
                using(ImRaii.Disabled(!only))
                    if(ImGui.Checkbox("###who_on", ref on))
                    {
                        if(on)
                            ticked.Add(n);
                        else
                            ticked.Remove(n);
                        changed = true;
                    }
                Tooltip(only ? $"Body physics on {n}." : "Everyone has body physics (choose \"Only the characters ticked\" above to pick).");
                int bits = off.TryGetValue(n, out int b) ? b : 0;
                foreach(var p in parts)
                {
                    Centre();
                    int bit = PartBit(p.Key);
                    bool partOn = (bits & bit) == 0;
                    using(ImRaii.Disabled(!on))
                        if(ImGui.Checkbox($"###who_{p.Key}", ref partOn))
                        {
                            bits = partOn ? bits & ~bit : bits | bit;
                            if(bits == 0)
                                off.Remove(n);
                            else
                                off[n] = bits;
                            changed = true;
                        }
                    Tooltip(p.Key == "thighs" ? $"{n}'s thighs: their skin's own physics." : $"{n}'s {p.Label.ToLowerInvariant()}: physics, collisions and skin physics.");
                }
            }
            ImGui.EndTable();
        }
        if(names.Count == 0)
            ImGui.TextDisabled("Nobody here yet.");
        if(only && here.Count > 0)
        {
            if(ImGui.SmallButton("Tick everyone here###lmb_who_tick_all"))
            {
                foreach(var n in here)
                    ticked.Add(n);
                changed = true;
            }
            ImGui.SameLine();
            if(ImGui.SmallButton("Untick all###lmb_who_untick"))
            {
                ticked.Clear();
                changed = true;
            }
            ImGui.SameLine();
        }
        if(off.Count > 0 && ImGui.SmallButton("All parts on for everyone###lmb_who_parts_all"))
        {
            off.Clear();
            changed = true;
        }
        if(changed)
            _config.Save();
    }

    // The Setup tab: how the parts get their bones (the live rig, or rigged into the models).
    private void DrawPhysicsSetup()
    {
        SeparatorText("Live rig");
        bool liveRig = _config.LiveRig;
        if(ImGui.Checkbox("Live rig (no rigging, no redraw)###lmb_live_rig", ref liveRig))
        {
            _config.LiveRig = liveRig;
            _config.Save();
        }
        Tooltip("Physics works on the chosen character straight away: Limber keeps the extra bones itself and bends the worn "
            + "models on the graphics card, so nothing is rigged, built or redrawn. The Body shape page's detail sliders show "
            + "live too.\nOne character at a time per outfit (the game shares a model between everyone wearing it). "
            + "\"Rig everything\" below still works, and is lighter on the PC for several characters at once.");
        using(ImRaii.Disabled(!liveRig))
        {
            bool ownModels = _config.OwnModelCopies;
            if(ImGui.Checkbox("Added actors get their own models###lmb_own_models", ref ownModels))
            {
                _config.OwnModelCopies = ownModels;
                _config.Save();
            }
            Tooltip("An actor you added that wears the same body or outfit as another character with physics gets its own copy of "
                + "those models, so each has a soft body of its own (the game otherwise keeps one model for everyone wearing it, and "
                + "what touches one shows on all). Done through a temporary collection in the mod manager, with one redraw of the "
                + "actor; never on your own character. If you change what the actor wears it's redrawn a couple of times while its "
                + "copies are made again.");
            ImGui.SameLine();
            bool separate = _config.LiveRigSeparate;
            if(ImGui.Checkbox("Separate wobbles (experimental)###lmb_live_rig_separate", ref separate))
            {
                _config.LiveRigSeparate = separate;
                _config.Save();
            }
            Tooltip("Characters wearing the same outfit or body each wobble on their own: the chosen character and the three "
                + "nearest others with physics. Each gets its own copy of what it wears, and the game's draws of it are sent to "
                + "that copy. Off: only the chosen character moves on a shared outfit.");
            if(separate && Limber.Gpu.LiveRig.SeparateProblem.Length > 0)
                ImGui.TextColored(Warning, "Separate wobbles: " + Limber.Gpu.LiveRig.SeparateProblem);
        }
        if(liveRig)
        {
            if(Limber.Rig.OwnModels.Note.Length > 0)
                ImGui.TextDisabled(Limber.Rig.OwnModels.Note);
            var actor = _selection.Actor;
            var report = actor.IsSet ? Limber.Gpu.LiveRig.ReportFor(actor.Address) : "";
            if(report.Length > 0)
                ImGui.TextWrapped(report);
            if(Limber.Gpu.LiveRig.Status.Length > 0)
                ImGui.TextDisabled(Limber.Gpu.LiveRig.Status);
        }
        SeparatorText("Rigged into the models (instead of the live rig)");
        DrawOneClick();
        DrawModelCheck();
    }

    /// <summary>
    /// The Physics collisions page (Body): per soft part, what pushes it (its own arms, hands and thighs, other
    /// characters' hands, the floor, a grown belly, collider props) and how it reacts.
    /// </summary>
    public void DrawCollisionsTab()
    {
        if(!_config.BodyPhysicsOn)
            ImGui.TextColored(Warning, "Body physics is off (Body > Body physics).");
        else
            ImGui.TextDisabled("What pushes each soft part, and how it gives way.");
        using var bar = ImRaii.TabBar("###lmb_collide_tabs");
        if(!bar.Success)
            return;
        foreach(var part in Limber.BodyRig.RigParts.All)
        {
            var s = SoftFor(part);
            using var item = ImRaii.TabItem($"{part.Label}{(s.Enabled && s.Collisions ? "" : " (off)")}###lmb_collide_{part.Key}");
            if(!item.Success)
                continue;
            using var id = ImRaii.PushId(part.Key);
            DrawCollisions(part);
        }
    }

    private void DrawCollisions(Limber.BodyRig.RigPart part)
    {
        var soft = SoftFor(part);
        var col = soft.Collide ??= new();
        bool changed = false;
        float scale = ImGuiHelpers.GlobalScale;
        if(!soft.Enabled)
        {
            ImGui.TextColored(Warning, $"{part.Label} physics is off.");
            ImGui.SameLine();
            if(ImGui.SmallButton("Turn it on###c_part_on"))
            {
                soft.Enabled = true;
                changed = true;
            }
        }
        bool on = soft.Collisions;
        if(ImGui.Checkbox("Collisions on###c_on", ref on))
        {
            soft.Collisions = on;
            changed = true;
        }
        Tooltip("Off: nothing on the body pushes it (collider props with Bone collision still do, if ticked).");
        ImGui.SameLine();
        bool props = col.Props;
        if(ImGui.Checkbox("Collider props###c_props", ref props))
        {
            col.Props = props;
            changed = true;
        }
        Tooltip("Collider props with Bone collision on (Scene > Devices) push it.");
        ImGui.SameLine(0f, 24f * scale);
        if(ImGui.SmallButton("Defaults###c_defaults"))
        {
            soft.Collide = col = part == Limber.BodyRig.RigParts.Testicles ? Limber.BodyRig.CollisionSettings.TesticleDefaults()
                : part == Limber.BodyRig.RigParts.Butt ? Limber.BodyRig.CollisionSettings.ButtDefaults()
                : part == Limber.BodyRig.RigParts.Belly ? Limber.BodyRig.CollisionSettings.BellyDefaults()
                : new Limber.BodyRig.CollisionSettings();
            soft.Collisions = true;
            changed = true;
        }
        Tooltip($"The {part.Label.ToLowerInvariant()}' collisions as Limber sets them.");
        ImGui.SameLine();
        if(ImGui.SmallButton("Copy to the other parts###c_copy_all"))
        {
            foreach(var other in Limber.BodyRig.RigParts.All.Where(p => p != part))
            {
                var target = SoftFor(other);
                target.Collide = col.Clone();
                target.Collisions = soft.Collisions;
            }
            changed = true;
        }
        Tooltip("Every other part gets these same collision settings.");

        void Slider(string label, float value, Action<float> set, float min, float max, string tip, string format = "%.2f", float width = 170f)
        {
            ImGui.SetNextItemWidth(label.StartsWith("###") ? width * scale : Limber.UI.Fit.Fixed(width * scale));
            if(ImGui.SliderFloat(label, ref value, min, max, format))
            {
                set(value);
                changed = true;
            }
            Tooltip(tip + " Ctrl+click to type.");
        }
        // One thing that pushes it: its switch, and how big it is to the part on the same line.
        void Pusher(string label, bool value, Action<bool> set, string tip, Action? size = null)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if(ImGui.Checkbox(label, ref value))
            {
                set(value);
                changed = true;
            }
            Tooltip(tip);
            ImGui.TableNextColumn();
            if(size != null)
                using(ImRaii.Disabled(!value))
                    size();
        }
        bool wide = ImGui.GetContentRegionAvail().X > 640f * scale;
        bool table = wide && ImGui.BeginTable("###c_layout", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.BordersInnerV);
        if(table)
            ImGui.TableNextColumn();
        using(ImRaii.Disabled(!on))
        {
            SeparatorText("What pushes it");
            if(ImGui.BeginTable("###c_pushers", 2, ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("###c_what");
                ImGui.TableSetupColumn("###c_size", ImGuiTableColumnFlags.WidthFixed, 120f * scale);
                Pusher("Own upper arms###c_arms", col.OwnArms, v => col.OwnArms = v, "The character's own upper arms (squeezing the arms together pushes the breasts).",
                    () => Slider("###c_arm_size", col.ArmSize, v => col.ArmSize = v, 0.2f, 3f, "How thick the arms are to it (1 = Limber's estimate).", "size %.2f", 110f));
                Pusher("Own hands and forearms###c_own_hands", col.OwnHands, v => col.OwnHands = v, "The character's own hands pressing in dent it and push it aside.",
                    () => Slider("###c_hand_size", col.HandSize, v => col.HandSize = v, 0.2f, 3f, "How thick hands and forearms are to it, its own and other characters' (1 = Limber's estimate).", "size %.2f", 110f));
                Pusher("Others' hands and forearms###c_other_hands", col.OthersHands, v => col.OthersHands = v, "Anyone else nearby with Body physics: their hands push it. (Their size: the slider above.)");
                Pusher("Own thighs###c_thighs", col.Thighs, v => col.Thighs = v, "Hip to knee. Only pushes where it goes deeper into the thigh than it rests (so it never pushes all the time).",
                    () => Slider("###c_thigh_size", col.ThighSize, v => col.ThighSize = v, 0.2f, 3f, "How thick the thighs are to it (1 = Limber's estimate).", "size %.2f", 110f));
                Pusher("The floor###c_floor", col.Floor, v => col.Floor = v, "It flattens on the ground under the character instead of going through.",
                    () => Slider("###c_floor_h", col.FloorHeight, v => col.FloorHeight = v, -50f, 50f, "Moves the floor it meets up (+) or down (-) from the feet.", "%.1f cm", 110f));
                if(part != Limber.BodyRig.RigParts.Belly)
                    Pusher("A grown belly###c_belly", col.GrownBelly, v => col.GrownBelly = v, "A pregnant belly (Limber Animations) pushes it out of its way.");
                ImGui.EndTable();
            }
        }
        if(table)
            ImGui.TableNextColumn();
        using(ImRaii.Disabled(!on && !col.Props))
        {
            SeparatorText("How it reacts");
            Slider("Strength###c_strength", col.Strength, v => col.Strength = v, 0f, 1f, "1 = pushed fully out of what touches it; lower: it sinks in part way.");
            Slider("Margin (cm)###c_margin", col.Margin, v => col.Margin = v, 0f, 5f, "Space kept between it and the body's colliders.", "%.1f");
            Slider("Softness###c_soft", col.Softness, v => col.Softness = v, 0f, 1f, "0 = a hard edge; higher: light touches sink in a little and contact eases in (less jitter).");
            Slider("Friction###c_friction", col.Friction, v => col.Friction = v, 0f, 1f, "How much it's held from sliding along what touches it (higher: it's dragged along).");
            Slider("Rebound###c_rebound", col.Rebound, v => col.Rebound = v, 0f, 1f, "How much it bounces back off when it hits something (0: stops against it).");
            if(part == Limber.BodyRig.RigParts.Testicles)
                Slider("Sac slide###c_slide", col.SacSlide, v => col.SacSlide = v, 0f, 3f,
                    "How far the whole sac slides out of the way when squeezed (thighs together, hands, props), instead of being dented.");
            SeparatorText("Accuracy");
            float steps = col.Substeps;
            Slider("Steps a frame###c_substeps", steps, v => col.Substeps = (int)MathF.Round(v), 1f, 8f,
                "How many small physics steps it takes each frame (at 60 fps; the same number per second at any frame rate). "
                + "Collisions are worked out in every step, so fast arms and hands don't slip through. More: steadier, a little slower.", "%.0f");
            Slider("Top speed (m/s)###c_maxspeed", col.MaxSpeed, v => col.MaxSpeed = v, 1f, 30f,
                "The fastest it may wobble against the body (stops wild flicks after a hard hit).", "%.1f");
        }
        if(table)
            ImGui.EndTable();
        if(changed)
            _config.Save();
    }
}
