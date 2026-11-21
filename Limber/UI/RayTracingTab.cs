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
        if(ImGui.CollapsingHeader("Rain###rt_rain", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("Rain###rt_rain_on", s.Rain, v => s.Rain = v, "Falling rain, drops splashing and rings where they land, wet ground, puddles that mirror and ripple, and haze. Works with the rest of this page off too.");
            ImGui.SameLine();
            Check("The game's rain too###rt_game_rain", s.GameRain, v =>
            {
                s.GameRain = v;
                if(v)
                    Limber.Rig.SkyControl.SetWeather(7);
                else
                    Limber.Rig.SkyControl.WeatherOff();
            }, "The game's own rain weather as well (its clouds, light and sound), as Scene > Weather & time sets it.");
            using(ImRaii.Disabled(!s.Rain))
            {
                Slider("How hard###rt_rain_amt", s.RainAmount, v => s.RainAmount = v, 0f, 1f, "Drizzle (0) to downpour (1).");
                Slider("Drop length (m)###rt_rain_len", s.RainDropLength, v => s.RainDropLength = v, 0.05f, 1.5f, "How long a falling drop's streak is (longer: it looks faster).");
                Slider("Fall speed (m/s)###rt_rain_spd", s.RainSpeed, v => s.RainSpeed = v, 1f, 25f, "How fast it falls.", "%.1f");
                Slider("Brightness###rt_rain_b", s.RainBrightness, v => s.RainBrightness = v, 0f, 3f, "How bright the drops and splashes are.");
                Slider("Splashes###rt_splash", s.Splashes, v => s.Splashes = v, 0f, 1f, "Drops splashing and spreading in rings where they land on the ground (and rippling puddles).");
                Slider("Wetness###rt_wet", s.Wetness, v => s.Wetness = v, 0f, 1f, "Surfaces darkened and richer, the way wet ground and walls look.");
                Slider("Puddles###rt_pud", s.Puddles, v => s.Puddles = v, 0f, 1f, "Patches of standing water on the ground that mirror what's above them.");
                Slider("Drops on the lens###rt_lens", s.LensDrops, v => s.LensDrops = v, 0f, 1f, "Drops on the camera that bend what's behind them and run off.");
                Slider("Haze###rt_haze", s.RainHaze, v => s.RainHaze = v, 0f, 1f, "Grey rain mist over what's far away.");
                Check("Dry under cover###rt_shelter", s.Sheltered, v => s.Sheltered = v, "No wet ground, puddles or splashes under something (a roof, an awning, a tree) - as far as the picture shows what's above.");
            }
        }
        if(ImGui.CollapsingHeader("Wind###rt_windh", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Slider("Wind (m/s)###rt_wind", s.Wind, v => s.Wind = v, 0f, 15f, "How hard the wind blows: what it carries, and the rain's slant.", "%.1f");
            Slider("Wind from (°)###rt_wind_a", s.WindAngle, v => s.WindAngle = v, -180f, 180f, "Which way the wind blows (round from north).", "%.0f");
            Check("Things blowing past###rt_wind_on", s.WindOn, v => s.WindOn = v, "Dust, leaves, petals or snow carried on the wind, tumbling, in gusts.");
            using(ImRaii.Disabled(!s.WindOn))
            {
                string[] kinds = ["Dust", "Leaves", "Petals", "Snow"];
                int kind = Math.Clamp(s.WindKind, 0, 3);
                ImGui.SetNextItemWidth(Fit.Label(200f * ImGuiHelpers.GlobalScale));
                if(ImGui.Combo("Carrying###rt_wind_kind", ref kind, kinds, kinds.Length))
                {
                    s.WindKind = kind;
                    _config.Save();
                }
                Tooltip("What the wind carries.");
                Slider("How much###rt_wind_amt", s.WindAmount, v => s.WindAmount = v, 0f, 1f, "A few now and then (0) to a flurry (1).");
                Slider("Size###rt_wind_size", s.WindSize, v => s.WindSize = v, 0.25f, 3f, "How big each piece is.");
                Slider("Gusts###rt_gusts", s.Gusts, v => s.Gusts = v, 0f, 1f, "How much the wind comes and goes.");
                Slider("Blowing dust###rt_dusthaze", s.DustHaze, v => s.DustHaze = v, 0f, 1f, "Dusty haze drifting low along the ground.");
            }
        }
        if(ImGui.CollapsingHeader("Heat wave###rt_heat", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("Heat wave###rt_heat_on", s.Heat, v => s.Heat = v, "Heat shimmer rising off the ground, a mirage on far flat ground, warm haze.");
            using(ImRaii.Disabled(!s.Heat))
            {
                Slider("Shimmer###rt_shimmer", s.HeatShimmer, v => s.HeatShimmer = v, 0f, 2f, "The picture wavering as hot air rises (more far away and low down).");
                Slider("Mirage###rt_mirage", s.HeatMirage, v => s.HeatMirage = v, 0f, 1f, "Far flat ground showing the sky, as a hot road does.");
                Slider("Haze###rt_heathaze", s.HeatHaze, v => s.HeatHaze = v, 0f, 1f, "Bright, warm haze over what's far away.");
                Slider("Warmth###rt_heattint", s.HeatTint, v => s.HeatTint = v, 0f, 1f, "The whole picture warmer.");
            }
        }
        if(ImGui.CollapsingHeader("Ready-made weather###rt_presets", ImGuiTreeNodeFlags.DefaultOpen))
        {
            if(ImGui.Button("Sandstorm###rt_p_sand"))
            {
                s.WindOn = true; s.WindKind = 0; s.WindAmount = 1f; s.WindSize = 1.4f; s.Wind = 11f; s.Gusts = 0.8f; s.DustHaze = 1f;
                s.Heat = true; s.HeatShimmer = 0.4f; s.HeatMirage = 0f; s.HeatHaze = 0.8f; s.HeatTint = 0.6f;
                s.Rain = s.Snow = s.Underwater = false;
                _config.Save();
            }
            Tooltip("Sand and dust driven hard on the wind, thick warm haze.");
            ImGui.SameLine();
            if(ImGui.Button("Blizzard###rt_p_bliz"))
            {
                s.Snow = true; s.SnowAmount = 1f; s.SnowSettle = 0.85f; s.SnowSize = 1.2f; s.Wind = 9f; s.Gusts = 0.8f;
                s.WindOn = true; s.WindKind = 3; s.WindAmount = 0.8f; s.DustHaze = 0f;
                s.Fog = 0.8f; s.FogHeight = 6f; s.FogColour = [0.86f, 0.89f, 0.94f]; s.Breath = true;
                s.Rain = s.Heat = s.Underwater = false;
                _config.Save();
            }
            Tooltip("Thick driving snow, snow settled over everything, white-out fog, breath showing.");
            ImGui.SameLine();
            if(ImGui.Button("Thunderstorm###rt_p_storm"))
            {
                s.Rain = true; s.RainAmount = 0.9f; s.Wind = 5f; s.Lightning = true; s.LightningRate = 5f; s.Puddles = 0.6f; s.Wetness = 0.9f;
                s.Snow = s.Heat = s.Underwater = false;
                _config.Save();
            }
            Tooltip("Heavy rain, wind and lightning.");
            ImGui.SameLine();
            if(ImGui.Button("Clear all weather###rt_p_clear"))
            {
                s.Rain = s.WindOn = s.Heat = s.Snow = s.Lightning = s.Glow = s.Underwater = s.Wet = false;
                s.GodRays = 0f;
                s.Fog = 0f;
                _config.Save();
            }
            Tooltip("Every weather and atmosphere effect on this page off (the ray tracing itself stays as it is).");
        }
        if(ImGui.CollapsingHeader("Snow###rt_snow"))
        {
            Check("Snow###rt_snow_on", s.Snow, v => s.Snow = v, "Snow falling (and blown on the wind), settling white on what faces up.");
            using(ImRaii.Disabled(!s.Snow))
            {
                Slider("How heavy###rt_snow_amt", s.SnowAmount, v => s.SnowAmount = v, 0f, 1f, "A few flakes (0) to a heavy fall (1).");
                Slider("Settled snow###rt_snow_settle", s.SnowSettle, v => s.SnowSettle = v, 0f, 1f, "How much has settled on the ground and everything facing up (not under cover).");
                Slider("Flake size###rt_snow_size", s.SnowSize, v => s.SnowSize = v, 0.3f, 3f, "How big the flakes are.");
            }
            Check("Breath showing###rt_breath", s.Breath, v => s.Breath = v, "The chosen character's breath shows in puffs (with snow on, or always below).");
            ImGui.SameLine();
            Check("Without snow too###rt_breath_always", s.BreathAlways, v => s.BreathAlways = v, "Their breath shows whatever the weather (a cold morning).");
            Slider("Breath###rt_breath_amt", s.BreathAmount, v => s.BreathAmount = v, 0f, 1f, "How thick the puffs are.");
        }
        if(ImGui.CollapsingHeader("Light shafts###rt_rays"))
        {
            Slider("Light shafts###rt_gr", s.GodRays, v => s.GodRays = v, 0f, 3f, "Beams of light through gaps (trees, windows, clouds) from the light set under Contact shadows (0: off).");
            using(ImRaii.Disabled(s.GodRays <= 0f))
            {
                Slider("Length###rt_gr_len", s.GodRayLength, v => s.GodRayLength = v, 0.1f, 1f, "How far the beams reach across the picture.");
                Colour("Colour###rt_gr_col", s.GodRayColour, new Vector3(1f, 0.92f, 0.75f), v => s.GodRayColour = v, "The beams' colour.");
            }
            ImGui.TextDisabled("(The light's direction: Contact shadows > Light round / height.)");
        }
        if(ImGui.CollapsingHeader("Fog banks###rt_fog"))
        {
            Slider("Fog###rt_fog_amt", s.Fog, v => s.Fog = v, 0f, 2f, "Low fog drifting along the ground, thicker in hollows (0: off).");
            using(ImRaii.Disabled(s.Fog <= 0f))
            {
                Slider("Fog height (m)###rt_fog_h", s.FogHeight, v => s.FogHeight = v, 0.1f, 20f, "How high it reaches above where the chosen character stands.", "%.1f");
                Colour("Fog colour###rt_fog_c", s.FogColour, new Vector3(0.78f, 0.8f, 0.84f), v => s.FogColour = v, "Its colour.");
            }
        }
        if(ImGui.CollapsingHeader("Thunderstorm###rt_thunder"))
        {
            Check("Lightning###rt_light_on", s.Lightning, v => s.Lightning = v, "Flashes that light the whole scene, with bolts in the sky.");
            using(ImRaii.Disabled(!s.Lightning))
            {
                Slider("Flashes a minute###rt_light_rate", s.LightningRate, v => s.LightningRate = v, 0.5f, 30f, "How often (on average).", "%.1f");
                Slider("Brightness###rt_light_b", s.LightningBrightness, v => s.LightningBrightness = v, 0.2f, 3f, "How bright a flash is.");
            }
        }
        if(ImGui.CollapsingHeader("Glowing things###rt_glow"))
        {
            Check("Glowing things###rt_glow_on", s.Glow, v => s.Glow = v, "Fireflies, embers or magic motes drifting in the air.");
            using(ImRaii.Disabled(!s.Glow))
            {
                string[] kinds = ["Fireflies", "Embers", "Magic motes"];
                int kind = Math.Clamp(s.GlowKind, 0, 2);
                ImGui.SetNextItemWidth(Fit.Label(200f * ImGuiHelpers.GlobalScale));
                if(ImGui.Combo("Kind###rt_glow_kind", ref kind, kinds, kinds.Length))
                {
                    s.GlowKind = kind;
                    _config.Save();
                }
                Slider("How many###rt_glow_amt", s.GlowAmount, v => s.GlowAmount = v, 0f, 1f, "A few (0) to swarms (1).");
                Slider("Size###rt_glow_size", s.GlowSize, v => s.GlowSize = v, 0.3f, 3f, "How big each glow is.");
            }
        }
        if(ImGui.CollapsingHeader("Underwater###rt_water"))
        {
            Check("Underwater###rt_water_on", s.Underwater, v => s.Underwater = v, "As if under water: the picture wavering, light patterns rippling over everything, deep colour in the distance, specks drifting and bubbles rising.");
            using(ImRaii.Disabled(!s.Underwater))
            {
                Colour("Water colour###rt_water_c", s.WaterColour, new Vector3(0.1f, 0.45f, 0.55f), v => s.WaterColour = v, "The water's colour in the distance.");
                Slider("Clearness (m)###rt_water_clear", s.WaterClarity, v => s.WaterClarity = v, 2f, 150f, "How far you can see through it.", "%.0f");
                Slider("Light patterns###rt_caustics", s.Caustics, v => s.Caustics = v, 0f, 2f, "Rippling light from the surface over everything (caustics).");
                Slider("Wavering###rt_waves", s.Waves, v => s.Waves = v, 0f, 2f, "The picture bending as through moving water.");
                Slider("Bubbles###rt_bubbles", s.Bubbles, v => s.Bubbles = v, 0f, 1f, "Bubbles rising.");
            }
        }
        if(ImGui.CollapsingHeader("Wet characters###rt_wet"))
        {
            Check("Wet###rt_wet_on", s.Wet, v => s.Wet = v, "Characters wet through: darker, glistening, with drops running down them (works with the rest of this page off).");
            using(ImRaii.Disabled(!s.Wet))
            {
                int mode = s.WetSweat ? 1 : 0;
                if(ImGui.RadioButton("Rain###rt_wet_rain", ref mode, 0))
                {
                    s.WetSweat = false;
                    _config.Save();
                }
                Tooltip("Many drops running quickly, streaks behind them.");
                ImGui.SameLine();
                if(ImGui.RadioButton("Sweat###rt_wet_sweat", ref mode, 1))
                {
                    s.WetSweat = true;
                    _config.Save();
                }
                Tooltip("Beads that gather and slowly run.");
                ImGui.SameLine();
                Check("Everyone nearby###rt_wet_all", s.WetEveryone, v => s.WetEveryone = v, "Everyone within 40 m. Off: the character chosen at the top of the window.");
                Slider("Drops###rt_wet_drops", s.WetDrops, v => s.WetDrops = v, 0f, 1f, "How many drops.");
                Slider("Drop size###rt_wet_size", s.WetDropSize, v => s.WetDropSize = v, 0.3f, 3f, "How big they are.");
                Slider("Gloss###rt_wet_gloss", s.WetGloss, v => s.WetGloss = v, 0f, 2f, "How shiny they are.");
                Slider("Darken###rt_wet_dark", s.WetDarken, v => s.WetDarken = v, 0f, 1f, "Wet hair, skin and clothes look darker.");
            }
        }
        if(ImGui.CollapsingHeader("Quality###rt_q"))
        {
            Check("Half size###rt_half", s.HalfSize, v => s.HalfSize = v, "Traced at half the picture's size (about four times faster), then put over it smoothly.");
            Check("Settle over frames###rt_settle", s.Settle, v => s.Settle = v, "Each frame blended with the last ones where the picture hasn't changed: much less grain, a short trail when things move fast.");
        }
    }
}
