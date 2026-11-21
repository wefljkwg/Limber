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

    public RayFxSettings Clone() => (RayFxSettings)MemberwiseClone();
}
