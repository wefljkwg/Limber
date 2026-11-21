using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Limber.Gpu;

namespace Limber.UI;

/// <summary>
/// The Screen shaders page (Scene): the whole picture's look, as GPosers' ReShade presets do it, with ready-made looks
/// and your own saved ones.
/// </summary>
public sealed class ScreenShadersTab
{
    private readonly RigSettings _config;
    private string _name = "";
    private string _status = "";

    public ScreenShadersTab(RigSettings config) => _config = config;

    private static void Tooltip(string text)
    {
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    // A slider; saved when let go of.
    private void Slider(string label, float value, Action<float> set, float min, float max, string tip, string format = "%.2f")
    {
        ImGui.SetNextItemWidth(Fit.Label(200f * ImGuiHelpers.GlobalScale));
        if(ImGui.SliderFloat(label, ref value, min, max, format))
            set(value);
        if(ImGui.IsItemDeactivatedAfterEdit())
            _config.Save();
        Tooltip(tip + " Ctrl+click to type a value.");
    }

    private void Check(string label, bool value, Action<bool> set, string tip)
    {
        if(ImGui.Checkbox(label, ref value))
        {
            set(value);
            _config.Save();
        }
        Tooltip(tip);
    }

    private void Colour(string label, float[]? value, Vector3 fallback, Action<float[]> set, string tip)
    {
        var c = value is { Length: >= 3 } ? new Vector3(value[0], value[1], value[2]) : fallback;
        if(ImGui.ColorEdit3(label, ref c, ImGuiColorEditFlags.NoInputs))
            set([c.X, c.Y, c.Z]);
        if(ImGui.IsItemDeactivatedAfterEdit())
            _config.Save();
        Tooltip(tip);
    }

    public void Draw()
    {
        var s = _config.ScreenFx ??= new ScreenFxSettings();
        ImGui.TextWrapped("The whole picture's look, the way GPosers' ReShade presets do it: colour grading, bloom, depth of field, "
            + "ambient occlusion, vignette, grain and more. Only on your screen. It works on the finished picture, so the game's own "
            + "UI takes it too: hide the UI for shots (or keep it to GPose, below).");
        Check("Screen shaders on###scr_on", s.On, v => s.On = v, "Turns the whole look on or off.");
        ImGui.SameLine();
        Check("Only in GPose###scr_gpose", s.OnlyInGPose, v => s.OnlyInGPose = v, "Only while you're in GPose (where the UI is usually hidden). Off: always.");
        if(EffectRenderer.ScreenError.Length > 0)
        {
            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.4f, 1f), "Can't draw them: " + EffectRenderer.ScreenError);
            ImGui.SameLine();
            if(ImGui.SmallButton("Try again###scr_retry"))
                EffectRenderer.ScreenRetry();
        }
        else if(s.On && EffectRenderer.ScreenNote.Length > 0)
            ImGui.TextDisabled(EffectRenderer.ScreenNote);

        // Looks: ready-made, then yours.
        if(ImGui.CollapsingHeader("Looks###scr_looks", ImGuiTreeNodeFlags.DefaultOpen))
        {
            foreach(var p in ScreenFxSettings.BuiltIn())
            {
                if(ImGui.Button($"{p.Name}###scr_b_{p.Name}"))
                {
                    s.TakeLook(p);
                    s.On = true;
                    _config.Save();
                    _status = $"\"{p.Name}\" on.";
                }
                ImGui.SameLine();
                if(ImGui.GetContentRegionAvail().X < 140f * ImGuiHelpers.GlobalScale)
                    ImGui.NewLine();
            }
            ImGui.NewLine();
            var mine = _config.ScreenFxPresets ??= new();
            if(mine.Count > 0)
            {
                ImGui.TextDisabled("Yours:");
                foreach(var p in mine.ToList())
                {
                    using var id = ImRaii.PushId("scr_m_" + p.Name);
                    if(ImGui.Button(p.Name))
                    {
                        s.TakeLook(p);
                        s.On = true;
                        _config.Save();
                        _status = $"\"{p.Name}\" on.";
                    }
                    ImGui.SameLine();
                    if(ImGui.SmallButton("x"))
                    {
                        mine.Remove(p);
                        _config.Save();
                    }
                    Tooltip("Delete this look.");
                    ImGui.SameLine();
                    if(ImGui.GetContentRegionAvail().X < 160f * ImGuiHelpers.GlobalScale)
                        ImGui.NewLine();
                }
                ImGui.NewLine();
            }
            ImGui.SetNextItemWidth(Fit.Fixed(200f * ImGuiHelpers.GlobalScale));
            ImGui.InputTextWithHint("###scr_name", "Name for this look", ref _name, 64);
            ImGui.SameLine();
            using(ImRaii.Disabled(_name.Trim().Length == 0))
                if(ImGui.Button("Save it###scr_save"))
                {
                    var copy = s.Clone();
                    copy.Name = _name.Trim();
                    mine.RemoveAll(p => p.Name.Equals(copy.Name, StringComparison.OrdinalIgnoreCase));
                    mine.Add(copy);
                    _config.Save();
                    _status = $"Saved \"{copy.Name}\".";
                    _name = "";
                }
            if(_status.Length > 0)
                ImGui.TextDisabled(_status);
        }

        if(ImGui.CollapsingHeader("Colour###scr_colour", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Exposure###scr_exp", s.Exposure, v => s.Exposure = v, -2f, 2f, "Brighter or darker, in stops (0: as the game draws it).");
            Slider("Contrast###scr_con", s.Contrast, v => s.Contrast = v, 0.5f, 1.8f, "Darks darker and lights lighter (1: as it is).");
            Slider("Film curve###scr_curve", s.FilmCurve, v => s.FilmCurve = v, 0f, 1f, "A filmic S-curve: richer midtones, gentler highlights and shadows.");
            Slider("Saturation###scr_sat", s.Saturation, v => s.Saturation = v, 0f, 2f, "How colourful (0: grey, 1: as it is).");
            Slider("Vibrance###scr_vib", s.Vibrance, v => s.Vibrance = v, -1f, 1f, "Colour added to the dull colours only (skin and bright colours kept).");
            Slider("Temperature###scr_temp", s.Temperature, v => s.Temperature = v, -1f, 1f, "Cooler (blue) or warmer (orange).");
            Slider("Tint###scr_tint", s.Tint, v => s.Tint = v, -1f, 1f, "Greener or more magenta.");
            Colour("Shadows###scr_sh", s.Shadows, new Vector3(0.5f), v => s.Shadows = v, "The colour the shadows are tinted toward (grey: none).");
            ImGui.SameLine();
            Colour("Highlights###scr_hi", s.Highlights, new Vector3(0.5f), v => s.Highlights = v, "The colour the highlights are tinted toward (grey: none).");
            ImGui.SameLine();
            Slider("Split toning###scr_split", s.SplitStrength, v => s.SplitStrength = v, 0f, 1f, "How strongly the shadows and highlights take their colours.");
            Slider("Fade###scr_fade", s.Fade, v => s.Fade = v, 0f, 0.3f, "The blacks lifted to grey, like old or matte film.");
            Slider("Black and white###scr_mono", s.Mono, v => s.Mono = v, 0f, 1f, "How much of the colour is taken out.");
            Slider("Sepia###scr_sepia", s.Sepia, v => s.Sepia = v, 0f, 1f, "Old-photo brown.");
        }

        if(ImGui.CollapsingHeader("Light###scr_light", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Bloom###scr_bloom", s.Bloom, v => s.Bloom = v, 0f, 2f, "Bright parts glow softly round their edges (0: off).");
            using(ImRaii.Disabled(s.Bloom <= 0f))
            {
                Slider("Bloom threshold###scr_bt", s.BloomThreshold, v => s.BloomThreshold = v, 0f, 0.95f, "How bright something must be to glow (lower: more glows).");
                Slider("Bloom size###scr_br", s.BloomRadius, v => s.BloomRadius = v, 0.25f, 4f, "How far the glow spreads.");
            }
            Slider("Ambient occlusion###scr_ao", s.Ao, v => s.Ao = v, 0f, 1.5f, "Soft shadow where surfaces meet and in creases (from the game's depth; 0: off).");
            using(ImRaii.Disabled(s.Ao <= 0f))
                Slider("Occlusion size (m)###scr_aor", s.AoRadius, v => s.AoRadius = v, 0.05f, 1.5f, "How far round each point it looks for surfaces that shade it.");
        }

        if(ImGui.CollapsingHeader("Depth of field###scr_dof", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("Depth of field###scr_dof_on", s.Dof, v => s.Dof = v, "What's nearer or further than the focus is blurred, like a camera lens.");
            using(ImRaii.Disabled(!s.Dof))
            {
                string[] modes = ["A distance", "The screen's middle", "The chosen character", "Tilt-shift (a band across)"];
                int mode = Math.Clamp(s.FocusMode, 0, modes.Length - 1);
                ImGui.SetNextItemWidth(Fit.Label(200f * ImGuiHelpers.GlobalScale));
                if(ImGui.Combo("Focus on###scr_fm", ref mode, modes, modes.Length))
                {
                    s.FocusMode = mode;
                    _config.Save();
                }
                Tooltip("What stays sharp: a set distance, whatever is at the middle of the screen, the character chosen at the top of the window, or a band across the picture (a miniature look).");
                if(s.FocusMode == 0)
                    Slider("Focus distance (m)###scr_fd", s.FocusDistance, v => s.FocusDistance = v, 0.2f, 50f, "How far from the camera it's sharp.", "%.1f");
                if(s.FocusMode == 3)
                {
                    Slider("Band middle###scr_tc", s.TiltCentre, v => s.TiltCentre = v, 0f, 1f, "Where the sharp band is (0 top, 1 bottom).");
                    Slider("Band width###scr_tw", s.TiltWidth, v => s.TiltWidth = v, 0f, 0.5f, "How tall the sharp band is.");
                }
                else
                {
                    Slider("In focus range###scr_fr", s.FocusRange, v => s.FocusRange = v, 0f, 1f, "How much in front of and behind the focus stays sharp (a share of its distance).");
                    Check("Blur what's nearer too###scr_near", s.NearBlur, v => s.NearBlur = v, "Off: only what's behind the focus is blurred.");
                }
                Slider("Blur###scr_blur", s.Blur, v => s.Blur = v, 0f, 24f, "The most blur (pixels, at 1080p).", "%.1f");
            }
        }

        if(ImGui.CollapsingHeader("Lens and finish###scr_lens", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Vignette###scr_vig", s.Vignette, v => s.Vignette = v, 0f, 1f, "The corners darkened (or tinted).");
            using(ImRaii.Disabled(s.Vignette <= 0f))
            {
                Slider("Vignette size###scr_vs", s.VignetteSize, v => s.VignetteSize = v, 0f, 1.5f, "Where it starts (1: at the corners).");
                Slider("Vignette softness###scr_vsoft", s.VignetteSoftness, v => s.VignetteSoftness = v, 0.05f, 1.5f, "How gradually it fades in.");
                Colour("Vignette colour###scr_vc", s.VignetteColour, Vector3.Zero, v => s.VignetteColour = v, "Its colour (black: darkened).");
            }
            Slider("Sharpen###scr_sharp", s.Sharpen, v => s.Sharpen = v, 0f, 1.5f, "Fine detail crisper.");
            Slider("Chromatic aberration###scr_ca", s.Aberration, v => s.Aberration = v, 0f, 2f, "Red and blue fringes toward the edges, like a cheap lens.");
            Slider("Film grain###scr_grain", s.Grain, v => s.Grain = v, 0f, 0.3f, "Moving film grain (strongest in the darks).");
            using(ImRaii.Disabled(s.Grain <= 0f))
                Slider("Grain size###scr_gs", s.GrainSize, v => s.GrainSize = v, 1f, 4f, "How coarse the grain is.", "%.1f");
            float[] shapes = [0f, 2.39f, 2f, 1.85f, 1.5f, 1f, 0.8f, 0.5625f];
            string[] names = ["Off", "2.39 : 1 (cinema)", "2 : 1", "1.85 : 1", "3 : 2", "1 : 1 (square)", "4 : 5 (portrait)", "9 : 16 (phone)"];
            int at = Array.FindIndex(shapes, x => MathF.Abs(x - s.Letterbox) < 0.01f);
            ImGui.SetNextItemWidth(Fit.Label(200f * ImGuiHelpers.GlobalScale));
            if(ImGui.Combo("Letterbox###scr_box", ref at, names, names.Length) && at >= 0)
            {
                s.Letterbox = shapes[at];
                _config.Save();
            }
            Tooltip("Bars that crop the picture to this shape.");
            if(s.Letterbox > 0f)
            {
                ImGui.SameLine();
                Colour("###scr_boxc", s.LetterboxColour, Vector3.Zero, v => s.LetterboxColour = v, "The bars' colour.");
            }
        }
        if(ImGui.Button("Reset everything###scr_reset"))
        {
            s.TakeLook(new ScreenFxSettings());
            _config.Save();
        }
        Tooltip("Every setting back to nothing (the switches are kept).");
    }
}
