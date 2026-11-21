using System;
using System.Collections.Generic;

namespace Limber.Gpu;

/// <summary>
/// Scene > Screen shaders: the whole picture's look, the way GPosers' ReShade presets do it (colour grading, bloom,
/// depth of field, ambient occlusion, vignette, grain, lens fringes, sharpening, letterbox). Only on your screen.
/// </summary>
[Serializable]
public sealed class ScreenFxSettings
{
    public string Name { get; set; } = "";        // (a preset's name)
    public bool On { get; set; }
    public bool OnlyInGPose { get; set; } = true;  // (the game's own UI is in the picture outside GPose)

    // Colour
    public float Exposure { get; set; }            // stops
    public float Contrast { get; set; } = 1f;
    public float Saturation { get; set; } = 1f;
    public float Vibrance { get; set; }            // -1..1: the dull colours more (or less)
    public float Temperature { get; set; }         // -1 cool .. 1 warm
    public float Tint { get; set; }                // -1 green .. 1 magenta
    public float[] Shadows { get; set; } = [0.5f, 0.5f, 0.5f];     // their tint (grey: none)
    public float[] Highlights { get; set; } = [0.5f, 0.5f, 0.5f];
    public float SplitStrength { get; set; } = 0.5f;
    public float Fade { get; set; }                // the blacks lifted, like old film
    public float FilmCurve { get; set; }           // 0..1: a filmic S-curve
    public float Mono { get; set; }                // black and white
    public float Sepia { get; set; }

    // Bloom
    public float Bloom { get; set; }
    public float BloomThreshold { get; set; } = 0.7f;
    public float BloomRadius { get; set; } = 1f;

    // Depth of field
    public bool Dof { get; set; }
    public int FocusMode { get; set; } = 2;        // 0 a distance, 1 the screen's middle, 2 the chosen character, 3 tilt-shift
    public float FocusDistance { get; set; } = 3f; // metres
    public float Blur { get; set; } = 8f;          // the most a pixel is spread (pixels, at 1080 lines)
    public float FocusRange { get; set; } = 0.15f; // how much in front of and behind the focus stays sharp (share of its distance)
    public bool NearBlur { get; set; } = true;
    public float TiltCentre { get; set; } = 0.55f; // tilt-shift: the sharp band's middle (0 top .. 1 bottom)
    public float TiltWidth { get; set; } = 0.12f;

    // Ambient occlusion
    public float Ao { get; set; }
    public float AoRadius { get; set; } = 0.35f;   // metres

    // Lens and finish
    public float Vignette { get; set; }
    public float VignetteSize { get; set; } = 0.75f;
    public float VignetteSoftness { get; set; } = 0.5f;
    public float[] VignetteColour { get; set; } = [0f, 0f, 0f];
    public float Grain { get; set; }
    public float GrainSize { get; set; } = 1.5f;
    public float Aberration { get; set; }
    public float Sharpen { get; set; }
    public float Letterbox { get; set; }           // the picture's shape (2.39, 1.85, 1, 0.8...); 0: off
    public float[] LetterboxColour { get; set; } = [0f, 0f, 0f];

    public ScreenFxSettings Clone()
    {
        var c = (ScreenFxSettings)MemberwiseClone();
        c.Shadows = (float[])(Shadows ?? [0.5f, 0.5f, 0.5f]).Clone();
        c.Highlights = (float[])(Highlights ?? [0.5f, 0.5f, 0.5f]).Clone();
        c.VignetteColour = (float[])(VignetteColour ?? [0f, 0f, 0f]).Clone();
        c.LetterboxColour = (float[])(LetterboxColour ?? [0f, 0f, 0f]).Clone();
        return c;
    }

    /// <summary>Everything but the switches and the name copied from a preset.</summary>
    public void TakeLook(ScreenFxSettings p)
    {
        var c = p.Clone();
        Exposure = c.Exposure; Contrast = c.Contrast; Saturation = c.Saturation; Vibrance = c.Vibrance;
        Temperature = c.Temperature; Tint = c.Tint; Shadows = c.Shadows; Highlights = c.Highlights; SplitStrength = c.SplitStrength;
        Fade = c.Fade; FilmCurve = c.FilmCurve; Mono = c.Mono; Sepia = c.Sepia;
        Bloom = c.Bloom; BloomThreshold = c.BloomThreshold; BloomRadius = c.BloomRadius;
        Dof = c.Dof; FocusMode = c.FocusMode; FocusDistance = c.FocusDistance; Blur = c.Blur; FocusRange = c.FocusRange; NearBlur = c.NearBlur;
        TiltCentre = c.TiltCentre; TiltWidth = c.TiltWidth;
        Ao = c.Ao; AoRadius = c.AoRadius;
        Vignette = c.Vignette; VignetteSize = c.VignetteSize; VignetteSoftness = c.VignetteSoftness; VignetteColour = c.VignetteColour;
        Grain = c.Grain; GrainSize = c.GrainSize; Aberration = c.Aberration; Sharpen = c.Sharpen;
        Letterbox = c.Letterbox; LetterboxColour = c.LetterboxColour;
    }

    /// <summary>Ready-made looks.</summary>
    public static List<ScreenFxSettings> BuiltIn() =>
    [
        new() { Name = "Clear (nothing)" },
        new() { Name = "Soft portrait", Exposure = 0.1f, Contrast = 0.95f, Saturation = 1.05f, Vibrance = 0.15f, Temperature = 0.12f, Bloom = 0.35f, BloomThreshold = 0.6f, BloomRadius = 1.4f,
                Dof = true, FocusMode = 2, Blur = 7f, FocusRange = 0.12f, Ao = 0.5f, Vignette = 0.3f, VignetteSize = 0.8f, VignetteSoftness = 0.6f, Sharpen = 0.25f },
        new() { Name = "Cinematic", Contrast = 1.12f, Saturation = 0.9f, Temperature = -0.05f, Shadows = [0.35f, 0.5f, 0.6f], Highlights = [0.65f, 0.52f, 0.4f], SplitStrength = 0.6f,
                FilmCurve = 0.6f, Bloom = 0.2f, Dof = true, FocusMode = 2, Blur = 9f, Ao = 0.6f, Vignette = 0.4f, Grain = 0.06f, Aberration = 0.25f, Letterbox = 2.39f },
        new() { Name = "Film noir", Contrast = 1.35f, Mono = 1f, FilmCurve = 0.8f, Ao = 0.7f, Vignette = 0.65f, VignetteSize = 0.65f, Grain = 0.12f, GrainSize = 1.8f, Sharpen = 0.3f },
        new() { Name = "Vintage film", Exposure = 0.05f, Contrast = 0.9f, Saturation = 0.75f, Temperature = 0.25f, Fade = 0.12f, Sepia = 0.25f,
                Shadows = [0.45f, 0.5f, 0.6f], Highlights = [0.62f, 0.56f, 0.42f], SplitStrength = 0.5f, Vignette = 0.45f, Grain = 0.14f, GrainSize = 2f, Aberration = 0.4f },
        new() { Name = "Vivid", Contrast = 1.1f, Saturation = 1.2f, Vibrance = 0.35f, FilmCurve = 0.3f, Bloom = 0.15f, Ao = 0.5f, Sharpen = 0.45f, Vignette = 0.15f },
        new() { Name = "Dreamy glow", Exposure = 0.2f, Contrast = 0.88f, Saturation = 0.95f, Temperature = 0.1f, Tint = 0.12f, Fade = 0.06f,
                Bloom = 0.8f, BloomThreshold = 0.45f, BloomRadius = 2f, Dof = true, FocusMode = 2, Blur = 10f, Vignette = 0.25f, VignetteColour = [0.25f, 0.1f, 0.2f] },
        new() { Name = "Tilt-shift miniature", Saturation = 1.3f, Contrast = 1.1f, Dof = true, FocusMode = 3, Blur = 12f, TiltCentre = 0.55f, TiltWidth = 0.1f, Sharpen = 0.3f },
    ];
}
