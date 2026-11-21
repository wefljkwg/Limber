using System;

namespace Limber.Gpu;

/// <summary>
/// Scene > Ray tracing: light traced through what's on screen (as ReShade's RTGI does it): bounce light, ray-traced
/// occlusion, reflections and contact shadows. Only on your screen.
/// </summary>
[Serializable]
public sealed class RayFxSettings
{
    public bool On { get; set; }
    public bool OnlyInGPose { get; set; } = true;
    public bool HalfSize { get; set; } = true;      // traced at half size (much faster), sharpened back up
    public bool Settle { get; set; } = true;        // frames blended together over time (less grain)

    // Global illumination: light bounced off what's near
    public float Gi { get; set; } = 1f;
    public float GiRadius { get; set; } = 1.5f;     // metres
    public int GiRays { get; set; } = 2;            // per pixel each frame
    public float GiSaturation { get; set; } = 1f;   // how colourful the bounce is

    // Ray-traced occlusion
    public float Ao { get; set; } = 0.8f;

    // Reflections
    public float Reflections { get; set; }
    public bool ReflectFloorsOnly { get; set; } = true;
    public float Roughness { get; set; } = 0.15f;

    // Contact shadows
    public float Shadows { get; set; }
    public float ShadowLength { get; set; } = 0.3f; // metres
    public bool LightFromCamera { get; set; } = true;
    public float LightYaw { get; set; } = 30f;      // degrees: round from the camera's left (or the world's north)
    public float LightPitch { get; set; } = 50f;    // degrees above the horizon

    // Rain: falling drops (hidden behind what's nearer), splashes and rings on what faces up, wet surfaces, puddles
    // that mirror and ripple, drops on the lens and haze; sheltered places (something above them on screen) stay dry.
    public bool Rain { get; set; }
    public float RainAmount { get; set; } = 0.6f;     // 0 drizzle .. 1 downpour
    public float RainDropLength { get; set; } = 0.35f; // metres (a falling drop's streak)
    public float RainSpeed { get; set; } = 9f;        // metres a second
    public float Wind { get; set; } = 1f;             // metres a second sideways
    public float WindAngle { get; set; } = 30f;       // degrees, round from north
    public float RainBrightness { get; set; } = 1f;
    public float Splashes { get; set; } = 0.7f;
    public float Wetness { get; set; } = 0.7f;
    public float Puddles { get; set; } = 0.4f;
    public float LensDrops { get; set; }
    public float RainHaze { get; set; } = 0.3f;
    public bool Sheltered { get; set; } = true;
    public bool GameRain { get; set; }

    // Wind: things blowing past (their own speed and way: the Wind and Wind from sliders, which the rain follows too)
    public bool WindOn { get; set; }
    public int WindKind { get; set; } = 1;          // 0 dust, 1 leaves, 2 petals, 3 snow
    public float WindAmount { get; set; } = 0.5f;
    public float WindSize { get; set; } = 1f;
    public float Gusts { get; set; } = 0.5f;
    public float DustHaze { get; set; } = 0.2f;

    // Heat wave: shimmer rising off hot ground, a mirage on far flat ground, warm haze
    public bool Heat { get; set; }
    public float HeatShimmer { get; set; } = 0.6f;
    public float HeatMirage { get; set; } = 0.5f;
    public float HeatHaze { get; set; } = 0.4f;
    public float HeatTint { get; set; } = 0.4f;

    // Snow: falling (and blown by the wind), settling white on what faces up, breath showing in the cold
    public bool Snow { get; set; }
    public float SnowAmount { get; set; } = 0.6f;
    public float SnowSettle { get; set; } = 0.6f;
    public float SnowSize { get; set; } = 1f;
    public bool Breath { get; set; } = true;          // (with snow, or on its own below)
    public bool BreathAlways { get; set; }
    public float BreathAmount { get; set; } = 0.6f;

    // Light shafts (god rays) from the light (Contact shadows' light direction)
    public float GodRays { get; set; }
    public float GodRayLength { get; set; } = 0.6f;
    public float[] GodRayColour { get; set; } = [1f, 0.92f, 0.75f];

    // Fog banks: low fog drifting along the ground, thicker in hollows
    public float Fog { get; set; }
    public float FogHeight { get; set; } = 1.2f;      // metres above where the chosen character stands
    public float[] FogColour { get; set; } = [0.78f, 0.8f, 0.84f];

    // Thunderstorm: lightning flashes lighting the scene, bolts in the sky
    public bool Lightning { get; set; }
    public float LightningRate { get; set; } = 4f;    // flashes a minute
    public float LightningBrightness { get; set; } = 1f;

    // Glowing particles: fireflies, embers, magic motes
    public bool Glow { get; set; }
    public int GlowKind { get; set; }                 // 0 fireflies, 1 embers, 2 magic
    public float GlowAmount { get; set; } = 0.5f;
    public float GlowSize { get; set; } = 1f;

    // Underwater: wavering, caustics, deep colour fog, specks drifting and bubbles rising
    public bool Underwater { get; set; }
    public float[] WaterColour { get; set; } = [0.1f, 0.45f, 0.55f];
    public float WaterClarity { get; set; } = 25f;    // metres you can see
    public float Caustics { get; set; } = 0.6f;
    public float Waves { get; set; } = 0.5f;
    public float Bubbles { get; set; } = 0.4f;

    // Wet characters: rain or sweat, drops running down
    public bool Wet { get; set; }
    public bool WetSweat { get; set; }
    public bool WetEveryone { get; set; }
    public float WetDrops { get; set; } = 0.5f;
    public float WetGloss { get; set; } = 0.9f;
    public float WetDarken { get; set; } = 0.3f;
    public float WetDropSize { get; set; } = 1f;

    public RayFxSettings Clone() => (RayFxSettings)MemberwiseClone();

    /// <summary>Anything on this page that draws over the picture.</summary>
    public bool AnyDrawn => On || Rain || WindOn || Heat || Snow || (Breath && BreathAlways) || GodRays > 0 || Fog > 0 || Lightning || Glow || Underwater;
}
