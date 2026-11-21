using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Limber.Gpu;

namespace Limber.UI;

/// <summary>The Ray tracing page (Scene): bounce light, ray-traced occlusion, reflections and contact shadows, traced
/// through what's on screen (as ReShade's RTGI does).</summary>
public sealed class RayTracingTab
{
    private readonly RigSettings _config;

    public RayTracingTab(RigSettings config) => _config = config;

    private static void Tooltip(string text)
    {
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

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

    public void Draw()
    {
        var s = _config.RayFx ??= new RayFxSettings();
        ImGui.TextWrapped("Light traced through what's on screen, the way ReShade's RTGI does it: light bouncing between surfaces "
            + "(colour bleeding onto skin and walls), occlusion, reflections and contact shadows. Only on your screen. "
            + "It can only trace what's in the picture: light from things off screen or hidden behind others isn't seen. "
            + "(True RTX ray tracing needs the game's whole scene on DirectX 12; FFXIV draws with DirectX 11.)");
        Check("Ray tracing on###rt_on", s.On, v => s.On = v, "Turns it all on or off.");
        ImGui.SameLine();
        Check("Only in GPose###rt_gpose", s.OnlyInGPose, v => s.OnlyInGPose = v, "Only while you're in GPose. Off: always (the game's UI takes it too).");
        if(EffectRenderer.RayError.Length > 0)
        {
            ImGui.TextColored(new Vector4(0.95f, 0.4f, 0.4f, 1f), "Can't draw it: " + EffectRenderer.RayError);
            ImGui.SameLine();
            if(ImGui.SmallButton("Try again###rt_retry"))
                EffectRenderer.RayRetry();
        }
        else if(s.On && EffectRenderer.RayNote.Length > 0)
            ImGui.TextDisabled(EffectRenderer.RayNote);

        if(ImGui.CollapsingHeader("Bounce light###rt_gi", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Bounce light###rt_gi_s", s.Gi, v => s.Gi = v, 0f, 3f, "How much light bounces off nearby surfaces onto others (colour bleeding; 0: off).");
            Slider("Bounce reach (m)###rt_gi_r", s.GiRadius, v => s.GiRadius = v, 0.2f, 5f, "How far the rays go looking for light.", "%.1f");
            int rays = s.GiRays;
            ImGui.SetNextItemWidth(Fit.Label(200f * ImGuiHelpers.GlobalScale));
            if(ImGui.SliderInt("Rays a pixel###rt_rays", ref rays, 1, 6))
                s.GiRays = rays;
            if(ImGui.IsItemDeactivatedAfterEdit())
                _config.Save();
            Tooltip("More rays: less grain, slower.");
            Slider("Bounce colour###rt_gi_c", s.GiSaturation, v => s.GiSaturation = v, 0f, 2f, "How colourful the bounced light is (0: white light only).");
            Slider("Occlusion###rt_ao", s.Ao, v => s.Ao = v, 0f, 1.5f, "Shade where surfaces meet and in creases, from the same rays.");
        }
        if(ImGui.CollapsingHeader("Reflections###rt_refl", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Reflections###rt_refl_s", s.Reflections, v => s.Reflections = v, 0f, 1.5f, "Mirror reflections of what's on screen (0: off).");
            using(ImRaii.Disabled(s.Reflections <= 0f))
            {
                Check("Floors and water only###rt_floor", s.ReflectFloorsOnly, v => s.ReflectFloorsOnly = v, "Only surfaces facing up (a wet or polished floor). Off: everything reflects, glancing angles most.");
                Slider("Roughness###rt_rough", s.Roughness, v => s.Roughness = v, 0f, 1f, "Sharp mirror (0) to blurry sheen (1).");
            }
        }
        if(ImGui.CollapsingHeader("Contact shadows###rt_sh", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Contact shadows###rt_sh_s", s.Shadows, v => s.Shadows = v, 0f, 1f, "Small, sharp shadows traced toward a light where things touch or nearly touch (0: off).");
            using(ImRaii.Disabled(s.Shadows <= 0f))
            {
                Slider("Shadow length (m)###rt_sh_l", s.ShadowLength, v => s.ShadowLength = v, 0.02f, 1.5f, "How far a ray goes toward the light looking for something in the way.");
                Check("Light comes from the camera's side###rt_cam", s.LightFromCamera, v => s.LightFromCamera = v, "The light turns with the camera. Off: fixed in the world (round from north).");
                Slider("Light round (°)###rt_yaw", s.LightYaw, v => s.LightYaw = v, -180f, 180f, "Where the light comes from, round.", "%.0f");
                Slider("Light height (°)###rt_pitch", s.LightPitch, v => s.LightPitch = v, 5f, 89f, "How high the light is.", "%.0f");
            }
        }
        if(ImGui.CollapsingHeader("Quality###rt_q"))
        {
            Check("Half size###rt_half", s.HalfSize, v => s.HalfSize = v, "Traced at half the picture's size (about four times faster), then put over it smoothly.");
            Check("Settle over frames###rt_settle", s.Settle, v => s.Settle = v, "Each frame blended with the last ones where the picture hasn't changed: much less grain, a short trail when things move fast.");
        }
    }
}
