using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Windowing;
using Limber.Core;
using Limber.Koi;
using Limber.Koi.Posing;

namespace Limber.UI;

public sealed class MainWindow : Window
{
    private static readonly Vector4 Good = new(0.45f, 0.85f, 0.45f, 1f);
    private static readonly Vector4 Warn = new(0.95f, 0.75f, 0.30f, 1f);
    private static readonly Vector4 Bad = new(0.95f, 0.40f, 0.40f, 1f);
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);

    private readonly KoiLink _plugin;
    private readonly BoneUpdateHook _hook;
    private readonly LimberTab _limberTab;
    private readonly VideoTab _videoTab;
    private readonly LiveTab _liveTab;
    private readonly PropsTab _propsTab;
    private readonly HousingPropsTab _housingTab;
    private readonly RendererTab _rendererTab;
    /// <summary>The Body Shape tab (set by the plugin).</summary>
    public BodyShapeTab? BodyShapeTab { get; set; }
    /// <summary>The Oral page (set by the plugin).</summary>
    public OralTab? OralTab { get; set; }
    public FaceMorphsTab? FaceMorphsTab { get; set; }
    public MeshSculptTab? MeshSculptTab { get; set; }
    public AnimationsTab? AnimationsTab { get; set; }
    public PairedAnimationsTab? PairedAnimationsTab { get; set; }
    public DynamicBonesTab? DynamicBonesTab { get; set; }

    public FkPosingTab? FkPosingTab { get; set; }
    public FacePosingTab? FacePosingTab { get; set; }

    public LimberAnimationsTab? LimberAnimationsTab { get; set; }
    public BustShapeTab? BustShapeTab { get; set; }
    public HousingPropsTab? WorldPropsTab { get; set; }
    public EffectsTab? EffectsTab { get; set; }
    public ClimaxTab? ClimaxTab { get; set; }
    public SkinEffectsTab? SkinEffectsTab { get; set; }
    public ShadersTab? ShadersTab { get; set; }
    public ScreenShadersTab? ScreenShadersTab { get; set; }
    public RayTracingTab? RayTracingTab { get; set; }
    public EngineLayerTab? EngineLayerTab { get; set; }
    public LimberPosesTab? LimberPosesTab { get; set; }
    public EntitiesTab? EntitiesTab { get; set; }
    public KoiImportTab? KoiImportTab { get; set; }
    public KoiAnimTab? KoiAnimTab { get; set; }
    public HousingPropsTab? KoiPropsTab { get; set; }
    public LookAtTab? LookAtTab { get; set; }
    public MeasureTab? MeasureTab { get; set; }
    public TimelineTab? TimelineTab { get; set; }
    public AppearanceTab? AppearanceTab { get; set; }
    public CameraTab? CameraTab { get; set; }
    public SkyTab? SkyTab { get; set; }
    public VoiceTab? VoiceTab { get; set; }
    public GlobalPresetsTab? GlobalPresetsTab { get; set; }
    public ExtrasTab? ExtrasTab { get; set; }
    public BodySwapTab? BodySwapTab { get; set; }
    private int _portEdit;
    private string _newPresetName = "";
    /// <summary>Which link the Face tab captures from / shows presets for.</summary>
    private Guid _faceLink;

    private Configuration Cfg => _plugin.Config;

    private readonly SyncTab _syncTab;

    public void DisposeTabs() => _syncTab.Dispose();

    public MainWindow(KoiLink plugin, BoneUpdateHook hook, LimberTab limberTab, VideoTab videoTab, LiveTab liveTab, SyncHelpWindow syncHelp, PropsTab propsTab, RendererTab rendererTab, HousingPropsTab housingTab)
        : base($"Limber {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}###limber_main_window")
    {
        _plugin = plugin;
        _hook = hook;
        _limberTab = limberTab;
        _videoTab = videoTab;
        _liveTab = liveTab;
        _propsTab = propsTab;
        _housingTab = housingTab;
        _rendererTab = rendererTab;
        _syncTab = new SyncTab(plugin, syncHelp);
        _portEdit = plugin.Config.Port;
        // Game keys (WASD, arrows) never reach Limber's sliders.
        Flags |= ImGuiWindowFlags.NoNavInputs;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(560, 400),
            MaximumSize = new Vector2(1200, 2000),
        };
    }

    // ---- Layout: a bar on top (Limber on, which character), a list of pages on the left, the page on the right.

    private sealed record Page(string Id, string Group, string Title, string Blurb, Action Draw, Func<bool>? Shown = null);

    private Page[]? _pages;

    private Page[] Pages => _pages ??=
    [
        new("start", "", "Getting started", "What Limber does and where to begin.", DrawStartPage),
        new("globalpresets", "", "Global presets", "Everything a character has, saved as one preset: put it on anyone, edit it, and have it go on by itself when a player or actor comes into the scene.", () => GlobalPresetsTab?.Draw(), () => GlobalPresetsTab != null),
        new("extras", "", "Extras", "One-press fun: Ragdoll mode (the chosen character goes limp and falls where they stand), extra minions that follow you, hidden mounts, ready-made Limber Poses.", () => { ExtrasTab?.Draw(); DrawLimberPosesInExtras(); }, () => ExtrasTab != null),

        new("settings", "Settings", "Posing settings", "How the dots look and behave; resetting things.", () => _limberTab.DrawPosingSettingsPage()),
        new("hotkeys", "Settings", "Hotkeys", "Undo / redo keys.", () => _limberTab.DrawHotkeysTab()),
        new("advanced", "Settings", "Advanced", "Running outside GPose, unfinished pages.", DrawMainAdvanced),

        new("actors", "Posing", "Actors", "Add GPose actors (copies of a character) and remove them again.", () => _limberTab.DrawActorsPage()),
        new("pose", "Posing", "IK Posing", "Grab the dots on the character and drag them to pose: the limbs bend to reach. Pin bones so they stay put.", () => _limberTab.DrawPosePage()),
        new("fk", "Posing", "FK Posing", "Turn each bone directly with rings or numbers. Works together with IK posing.", () => FkPosingTab?.Draw(), () => FkPosingTab != null),
        new("face", "Posing", "Face Posing", "Move, turn and scale each face bone (brows, eyelids, eyes, cheeks, lips, jaw, tongue) on a face map or right on the face.", () => FacePosingTab?.Draw(), () => FacePosingTab != null),
        new("facemorphs", "Posing", "Face morphs", "Experimental: pose the face with blend shapes (lips stretched or in a tube, vacuum cheeks, nose, jaw, eyes), from Limber or imported from Virt-a-Mate and Koikatsu. Works on its own; Oral can drive them too (adult characters).", () => FaceMorphsTab?.Draw(), () => FaceMorphsTab != null && Cfg.ShowFaceMorphsTab),
        new("sculpt", "Posing", "Mesh morphing", "Experimental: reshape the face's own mesh with brushes (grab, push / pull, pinch, smooth) or picked points, right on the face or on a shaded face map in its own window. Soft falloff along the skin, mirror, undo. The edits follow the face and go on top of Oral's lips.", () => MeshSculptTab?.Draw(), () => MeshSculptTab != null),
        new("lookat", "Posing", "Look at", "The head and eyes follow another character (their face or any bone), one of their own bones, or the camera.", () => LookAtTab?.Draw(), () => LookAtTab != null),
        new("hands", "Posing", "Hands", "Preset finger poses (fist, open, point...) for one hand or both.", () => _limberTab.DrawHandsPage()),
        new("measure", "Posing", "Measure", "The distance from any bone to any other bone, on one character or between two, in yalms, inches, centimetres or feet and inches.", () => MeasureTab?.Draw(), () => MeasureTab != null),
        new("scale", "Posing", "Bone scale", "Make any bone bigger or smaller, with control over the bones around it.", () => _limberTab.DrawBoneScalePage()),
        new("attach", "Posing", "Attach", "Hold a bone on to another character (hands on shoulders, holding hands...).", () => _limberTab.DrawAttachPage()),
        new("move", "Posing", "Move character", "Move, turn and resize the whole character.", () => _limberTab.DrawMovePage()),
        new("paired", "Posing", "Paired Animations", "Two characters lined up with each other (face to face, behind, side by side...), an animation for each, started together on the same frame.", () => PairedAnimationsTab?.Draw(), () => PairedAnimationsTab != null),
        new("animations", "Posing", "Animations", "Play any of the game's animations on the character (emotes, poses...), also other races' versions.", () => AnimationsTab?.Draw(), () => AnimationsTab != null),

        new("rig", "Body", "Body physics", "Soft, jiggling breasts, butt and more: one click sets it up from your body mod.", () => _limberTab.DrawRiggingTab()),
        new("collide", "Body", "Physics collisions", "What pushes the soft breasts, butt, testicles and belly (arms, hands, thighs, the floor, props) and how they give way.", () => _limberTab.DrawCollisionsTab()),
        new("dynamic", "Body", "Dynamic Bones", "Penis hardness: holds the pose exactly, hangs flaccid and swings with the body, or anything between.", () => DynamicBonesTab?.Draw(), () => DynamicBonesTab != null),
        new("bust", "Body", "Breast size", "Breast size for tops made with size shapes: flat at 0 to huge at 100, from the Bust slider or set here.", () => BustShapeTab?.Draw(), () => BustShapeTab != null && Cfg.ShowBustTab),
        new("bodyswap", "Body", "Body swap", "The character becomes another race: whole (full skeleton, physics, every model, keeping its height), or the body only (head, face and hair kept).", () => BodySwapTab?.Draw(), () => BodySwapTab != null),
        new("shape", "Body", "Body shape", "Sliders for the body's shape, live or built into your models.", () => BodyShapeTab?.Draw(), () => BodyShapeTab != null),

        new("appearance", "Scene", "Appearance & gear", "Change a character's race, clan, face, colours and every customize value, and its gear, weapons and dyes.", () => AppearanceTab?.Draw(), () => AppearanceTab != null),
        new("entities", "Scene", "Entity spawning", "Any creature from the game as an actor: minions, mounts, monsters, beast tribes. Pose it with FK / IK and key it on the Timeline.", () => EntitiesTab?.DrawSpawn(), () => EntitiesTab != null),
        new("costume", "Scene", "Costume", "The chosen character is drawn as any creature instead of itself, until you take the costume off.", () => EntitiesTab?.DrawCostume(), () => EntitiesTab != null),
        new("voice", "Scene", "Voice Switcher", "Give any character, each actor on its own, any player voice: from the game's list, another character's, or by number.", () => VoiceTab?.Draw(), () => VoiceTab != null),
        new("camera", "Scene", "Camera", "The game camera's distance, field of view, angles and tilt; unlock its limits; save shots.", () => CameraTab?.Draw(), () => CameraTab != null),
        new("sky", "Scene", "Weather & time", "The time of day and the weather on your own screen: set them, and freeze them.", () => SkyTab?.Draw(), () => SkyTab != null),
        new("sync", "Scene", "Sync", "Sync with another player: everything that moves your characters (posing, Limber Animations, Oral, the Koikatsu link, the game's animations) shows on both screens, over your own encrypted relay.", () => _syncTab.Draw()),
        new("timeline", "Scene", "Timeline", "Make animations from anything Limber does: FK / IK posing, moving characters, bone scale, body shape and every Limber feature's settings, with keyframes and curves.", () => TimelineTab?.Draw(), () => TimelineTab != null),
        new("limberanims", "Scene", "Limber Animations", "Animations Limber plays by itself (adult characters): penis and testicle throbbing, twerking, an ahegao face and expansion (breasts, butt, penis, a pregnant belly), with many patterns, styles and types.", () => LimberAnimationsTab?.Draw(), () => LimberAnimationsTab != null),
        new("oral", "Scene", "Oral", "A character's mouth follows a partner's shaft: head, jaw and lips (adult characters).", () => OralTab?.Draw(), () => OralTab != null && Cfg.ShowOralTab),
        new("devices", "Scene", "Devices", "Props that touch the body (colliders, toys) and move the soft bodies.", () => _propsTab.Draw()),
        new("props", "Scene", "Housing props", "Place housing furniture around you in GPose, in sections by type.", () => _housingTab.Draw()),
        new("worldprops", "Scene", "World props", "Every prop the game world is built from (event objects, field objects, each region's props), in sections, to place around you.", () => WorldPropsTab?.Draw(), () => WorldPropsTab != null),
        new("effects", "Scene", "Effects", "Every visual effect in the game (spells, auras, markers, tethers, sparkles...), in groups by type, to place around you or put on a character's bone.", () => EffectsTab?.Draw(), () => EffectsTab != null),
        new("climax", "Scene", "Climax", "Invisible emitters that shoot a thick, sticky liquid in spurts, from a character's bone or anywhere: it sticks to bodies, runs, drips and pools (adult characters).", () => ClimaxTab?.Draw(), () => ClimaxTab != null && Cfg.ShowClimaxTab),
        new("skin", "Scene", "Skin effects", "A wet, sweaty sheen (or wet up to a water line), a flush and wet eyes on a character, fading in and out (adult characters).", () => SkinEffectsTab?.Draw(), () => SkinEffectsTab != null),
        new("shaders", "Scene", "Shaders", "Change a character's materials (colour, brightness, glow) and draw effects on them (light, rim, outline, see through walls): that character only, with presets.", () => ShadersTab?.Draw(), () => ShadersTab != null),
        new("screen", "Scene", "Screen shaders", "The whole picture's look, like GPosers' ReShade presets: colour grading, bloom, depth of field, ambient occlusion, vignette, grain, letterbox, with ready-made looks.", () => ScreenShadersTab?.Draw(), () => ScreenShadersTab != null),
        new("ray", "Scene", "Ray tracing", "Light traced through what's on screen (like ReShade's RTGI): bounce light and colour bleeding, occlusion, reflections and contact shadows.", () => RayTracingTab?.Draw(), () => RayTracingTab != null),
        new("renderer", "Scene", "Renderer", "Extra models and bones drawn on the character.", () => _rendererTab.Draw()),

        new("link", "Koikatsu", "Koikatsu link", "Pose FFXIV characters live from Koikatsu / KoiPose.", DrawKoikatsuPage),
        new("koiimport", "Koikatsu", "Import props", "Koikatsu's studio items converted into game models in a mod, to place in the scene.", () => KoiImportTab?.Draw(), () => KoiImportTab != null),
        new("koianims", "Koikatsu", "Import animations", "Koikatsu's character animations converted into clips that play on a character here.", () => KoiAnimTab?.Draw(), () => KoiAnimTab != null),
        new("koiprops", "Koikatsu", "Props", "Place the Koikatsu props you converted: move, turn, size, or attach them to a bone.", () => KoiPropsTab?.Draw(), () => KoiPropsTab != null),

        new("video", "Experimental", "Video", "Motion capture from a video file.", () => _videoTab.Draw(), () => Cfg.ShowVideoTab),
        new("enginelayer", "Experimental", "Engine animation layer", "Untested: a small Limber motion (the hips) played through the game's own animation system, mixed with the emote playing, with a readout of the character's animation layers.", () => EngineLayerTab?.Draw(), () => EngineLayerTab != null && Cfg.ShowEngineLayerTab),
        new("vlc", "Experimental", "VLC Live", "Your character follows the video VLC is playing, live (built-in tracker, or NLF for accurate 3D).", () => _liveTab.Draw(), () => Cfg.ShowVlcTab),

        new("research", "Research", "Research", "Lets Claude run tests in your game: collision tests, the camera screens' research and the world scale experiments.", () => _limberTab.DrawResearchTab()),
    ];

    // ---- Each page: "Move to a new window", your own presets (where the page has settings), then the page itself

    private void DrawPageContents(Page page, bool inWindow)
    {
        bool popped = Cfg.PoppedPages.Contains(page.Id);
        if (ImGui.Checkbox($"Move to a new window###limber_pop_{page.Id}", ref popped))
        {
            if (popped)
                Cfg.PoppedPages.Add(page.Id);
            else
                Cfg.PoppedPages.Remove(page.Id);
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(inWindow ? "Untick to put this page back in the main window." : "This page in a window of its own (move and size it anywhere). Untick to put it back.");
        ImGui.Separator();
        if (PresetParts(page.Id, Cfg) is { } parts)
            PresetBar.Draw(Cfg.Ik, page.Id, parts, () => PresetParts(page.Id, new Configuration())?.Invoke());
        ImGui.Spacing();
        // (all text wraps at the window's edge, however narrow it is)
        ImGui.PushTextWrapPos(0f);
        try
        {
            page.Draw();
        }
        finally
        {
            ImGui.PopTextWrapPos();
        }
    }

    // Limber Poses (on the Extras page since 2026-11-12).
    private void DrawLimberPosesInExtras()
    {
        if (LimberPosesTab == null)
            return;
        ImGui.Spacing();
        ImGui.Separator();
        if (ImGui.CollapsingHeader("Limber Poses###extras_limberposes"))
        {
            using var id = Dalamud.Interface.Utility.Raii.ImRaii.PushId("extras_lposes");
            LimberPosesTab.Draw();
        }
    }

    private static T For<T>(Dictionary<string, T> all, string name) where T : new()
    {
        if (!all.TryGetValue(name, out var s))
            all[name] = s = new T();
        return s;
    }

    // What each page's presets hold (the chosen character's settings for the pages that keep them per character).
    // Pages that already save their own (looks, body shapes, hands, pose files, camera shots) aren't here.
    // <paramref name="cfg"/>: the settings they're read from and written to (a fresh one: the defaults, for Reset to
    // default).
    private Func<Dictionary<string, object>?>? PresetParts(string page, Configuration cfg)
    {
        var ik = cfg.Ik;
        string Name() => _limberTab.ChosenActor.IsSet ? _limberTab.ChosenActor.Name ?? "" : "";
        Func<Dictionary<string, object>?> PerCharacter(Func<string, Dictionary<string, object>> make)
            => () => Name() is { Length: > 0 } n ? make(n) : null;
        return page switch
        {
            "limberanims" => PerCharacter(n => new()
            {
                ["Throb"] = For(ik.Throb ??= new(), n),
                ["BallThrob"] = For(ik.BallThrob ??= new(), n),
                ["Twerk"] = For(ik.Twerk ??= new(), n),
                ["Ahegao"] = For(ik.Ahegao ??= new(), n),
                ["Expansion"] = For(ik.Expansion ??= new(), n),
            }),
            "dynamic" => PerCharacter(n => new() { ["DynamicBones"] = For(ik.DynamicBones ??= new(), n) }),
            "lookat" => PerCharacter(n => new() { ["LookAt"] = For(ik.LookAt ??= new(), n) }),
            "face" => PerCharacter(n => new() { ["Face"] = For(ik.FacePoses ??= new(), n) }),
            "fk" => PerCharacter(n => new() { ["Fk"] = For(ik.FkPoses ??= new(), n) }),
            "scale" => PerCharacter(n => new() { ["BoneScale"] = For(ik.BoneScales ??= new(), n) }),
            "rig" => () => new()
            {
                ["Breasts"] = ik.SoftBody ??= new(),
                ["Testicles"] = ik.SoftBodyTesticles ??= Limber.BodyRig.SoftBodySettings.TesticleDefaults(),
                ["Butt"] = ik.SoftBodyButt ??= Limber.BodyRig.SoftBodySettings.ButtDefaults(),
                ["Belly"] = ik.SoftBodyBelly ??= Limber.BodyRig.SoftBodySettings.BellyDefaults(),
                ["LiveMesh"] = ik.LiveMesh ??= new(),
                ["GamePhysics"] = ik.GamePhysics ??= new(),
            },
            "collide" => () => new()
            {
                ["Breasts"] = (ik.SoftBody ??= new()).Collide ??= new(),
                ["Testicles"] = (ik.SoftBodyTesticles ??= Limber.BodyRig.SoftBodySettings.TesticleDefaults()).Collide ??= Limber.BodyRig.CollisionSettings.TesticleDefaults(),
                ["Butt"] = (ik.SoftBodyButt ??= Limber.BodyRig.SoftBodySettings.ButtDefaults()).Collide ??= Limber.BodyRig.CollisionSettings.ButtDefaults(),
                ["Belly"] = (ik.SoftBodyBelly ??= Limber.BodyRig.SoftBodySettings.BellyDefaults()).Collide ??= Limber.BodyRig.CollisionSettings.BellyDefaults(),
            },
            "oral" => () => new() { ["Oral"] = ik.Oral ??= new() },

            // Every other page with settings (2026-11-09: "everything in Limber has presets").
            "bodyswap" => BodySwapTab is not { } swap ? null : () => new()
            {
                ["BodySwap"] = new PresetValues()
                    .Add("Race", () => swap.Race, v => swap.Race = v)
                    .Add("Clan", () => swap.Clan, v => swap.Clan = v)
                    .Add("KeepHeight", () => swap.KeepHeight, v => swap.KeepHeight = v)
                    .Add("BodyOnly", () => swap.BodyOnly, v => swap.BodyOnly = v).Default(false)
                    .Add("Gender", () => swap.Gender, v => swap.Gender = v).Default(0),
            },
            "facemorphs" => PerCharacter(n => new() { ["FaceMorphs"] = For(ik.FaceMorphs ??= new(), n) }),
            "bust" => PerCharacter(n => new() { ["BustShape"] = For(ik.BustShapes ??= new(), n) }),
            "shape" => PerCharacter(n => new()
            {
                ["Shape"] = For(ik.BodyShapes ??= new(), n),
                ["Options"] = new PresetValues()
                    .Add("Preview", () => ik.BodyShapePreview, v => ik.BodyShapePreview = v)
                    .Add("KeepFeet", () => ik.BodyShapeKeepFeet, v => ik.BodyShapeKeepFeet = v)
                    .Add("AutoBuild", () => ik.BodyShapeAutoBuild, v => ik.BodyShapeAutoBuild = v),
            }),
            "limberposes" => PerCharacter(n => new()
            {
                ["Fk"] = For(ik.FkPoses ??= new(), n),
                ["Options"] = new PresetValues().Add("Freeze", () => ik.LimberPoseFreeze, v => ik.LimberPoseFreeze = v),
            }),
            "animations" => AnimationsTab is not { } anim ? null : () => new()
            {
                ["Animations"] = new PresetValues()
                    .Add("Speed", () => anim.Speed, v => anim.Speed = v)
                    .Add("StartFrozen", () => anim.StartFrozen, v => anim.StartFrozen = v)
                    .Add("Race", () => anim.Race, v => anim.Race = v)
                    .Add("Group", () => anim.Group, v => anim.Group = v)
                    .Add("Kind", () => anim.Kind, v => anim.Kind = v)
                    .Add("FavouritesOnly", () => anim.FavouritesOnly, v => anim.FavouritesOnly = v)
                    .Add("Search", () => anim.Search, v => anim.Search = v),
            },
            "move" => () => _limberTab.ChosenActor is { IsSet: true } a && _limberTab.Actors is { } moves ? new()
            {
                ["Move"] = new PresetValues()
                    .Add("Move", () => moves.GetOrAdd(a.Address, a.ObjectIndex).Move, v => { lock(moves.Sync) moves.GetOrAdd(a.Address, a.ObjectIndex).Move = v; }).Default(System.Numerics.Vector3.Zero)
                    .Add("Turn", () => moves.GetOrAdd(a.Address, a.ObjectIndex).Turn, v => { lock(moves.Sync) moves.GetOrAdd(a.Address, a.ObjectIndex).Turn = v; }).Default(System.Numerics.Vector3.Zero)
                    .Add("Facing", () => moves.GetOrAdd(a.Address, a.ObjectIndex).Facing, v => { lock(moves.Sync) moves.GetOrAdd(a.Address, a.ObjectIndex).Facing = v; })
                    .Add("Scale", () => moves.GetOrAdd(a.Address, a.ObjectIndex).Scale, v => { lock(moves.Sync) moves.GetOrAdd(a.Address, a.ObjectIndex).Scale = Math.Clamp(v, Limber.Rig.ActorTransforms.MinScale, Limber.Rig.ActorTransforms.MaxScale); }).Default(1f)
                    .Add("KeepWhileMoving", () => moves.GetOrAdd(a.Address, a.ObjectIndex).KeepWhileMoving, v => { lock(moves.Sync) moves.GetOrAdd(a.Address, a.ObjectIndex).KeepWhileMoving = v; }),
            } : null,
            "voice" => () => _limberTab.ChosenActor is { IsSet: true } a ? new()
            {
                ["Voice"] = new PresetValues().Add("Voice", () => Limber.Rig.VoiceSwitcher.Current(a.Address, a.ObjectIndex), v => Limber.Rig.VoiceSwitcher.Set(a.Address, a.ObjectIndex, v)),
            } : null,
            "extras" => () => new()
            {
                ["Ragdoll"] = new PresetValues()
                    .Add("Bounce", () => Limber.Rig.RagdollService.Bounce, v => Limber.Rig.RagdollService.Bounce = Math.Clamp(v, 0f, 0.95f))
                    .Add("Slide", () => Limber.Rig.RagdollService.Slide, v => Limber.Rig.RagdollService.Slide = Math.Clamp(v, 0f, 0.995f))
                    .Add("Substeps", () => Limber.Rig.RagdollService.Substeps, v => Limber.Rig.RagdollService.Substeps = Math.Clamp(v, 1, 8)),
                ["WorldCollision"] = ik.WorldCollision ??= new(),
                ["Minions"] = new PresetValues()
                    .Add("On", () => ik.FollowersOn, v => ik.FollowersOn = v)
                    .Add("Spacing", () => ik.FollowerSpacing, v => ik.FollowerSpacing = v),
                ["MinionList"] = ik.Followers ??= new(),
                ["Mounts"] = new PresetValues()
                    .Add("Hide", () => ik.HideMounts, v => ik.HideMounts = v)
                    .Add("OnlyTicked", () => ik.HideMountsOnlyTicked, v => ik.HideMountsOnlyTicked = v)
                    .Add("Characters", () => ik.HideMountsCharacters ?? new(), v => ik.HideMountsCharacters = v),
                ["LimberPoses"] = new PresetValues().Add("Freeze", () => ik.LimberPoseFreeze, v => ik.LimberPoseFreeze = v),
            },
            "entities" => () => new()
            {
                ["Minions"] = new PresetValues()
                    .Add("On", () => ik.FollowersOn, v => ik.FollowersOn = v)
                    .Add("Spacing", () => ik.FollowerSpacing, v => ik.FollowerSpacing = v),
                ["MinionList"] = ik.Followers ??= new(),
            },
            "appearance" => () => new()
            {
                ["Options"] = new PresetValues()
                    .Add("Live", () => ik.AppearanceLive, v => ik.AppearanceLive = v)
                    .Add("Keep", () => ik.AppearanceKeep, v => ik.AppearanceKeep = v),
            },
            "camera" => () => new()
            {
                ["Camera"] = new PresetValues()
                    .Add("Unlock", () => ik.CameraUnlock, v => ik.CameraUnlock = v)
                    .Add("MinDistance", () => ik.CameraMinDistance, v => ik.CameraMinDistance = v)
                    .Add("MaxDistance", () => ik.CameraMaxDistance, v => ik.CameraMaxDistance = v)
                    .Add("MinFoV", () => ik.CameraMinFoV, v => ik.CameraMinFoV = v)
                    .Add("MaxFoV", () => ik.CameraMaxFoV, v => ik.CameraMaxFoV = v)
                    .Add("MinPitch", () => ik.CameraMinPitch, v => ik.CameraMinPitch = v)
                    .Add("MaxPitch", () => ik.CameraMaxPitch, v => ik.CameraMaxPitch = v)
                    .Add("NoCollide", () => ik.CameraNoCollide, v => ik.CameraNoCollide = v)
                    .Add("Offset", () => ik.CameraOffset, v => ik.CameraOffset = v),
            },
            "skin" => PerCharacter(n => new()
            {
                ["SkinEffects"] = For(ik.SkinEffects ??= new(), n),
                ["Options"] = new PresetValues().Add("StrongerWetness", () => ik.SkinEffectsHook, v => ik.SkinEffectsHook = v),
            }),
            "enginelayer" => () => new() { ["EngineLayer"] = ik.EngineLayer ??= new() },
            "climax" => () => new()
            {
                ["Emitters"] = ik.ClimaxEmitters ??= new(),
                ["Look"] = ik.ClimaxLook ??= new(),
            },
            "devices" => () => new()
            {
                ["Props"] = ik.Props ??= new(),
                ["Motions"] = ik.Motions ??= new(),
                ["Options"] = new PresetValues()
                    .Add("BoneStrength", () => ik.PropBoneStrength, v => ik.PropBoneStrength = v)
                    .Add("HandColliderSize", () => ik.HandColliderSize, v => ik.HandColliderSize = v)
                    .Add("WiresShown", () => ik.PropWiresShown, v => ik.PropWiresShown = v)
                    .Add("WiresAlways", () => ik.PropWiresAlways, v => ik.PropWiresAlways = v)
                    .Add("ShowBodyColliders", () => ik.ShowBodyColliders, v => ik.ShowBodyColliders = v)
                    .Add("Gizmo", () => ik.PropGizmo, v => ik.PropGizmo = v)
                    .Add("GizmoMove", () => ik.PropGizmoMove, v => ik.PropGizmoMove = v)
                    .Add("GizmoWorldAxes", () => ik.PropGizmoWorldAxes, v => ik.PropGizmoWorldAxes = v),
            },
            "koiimport" => () => new()
            {
                ["Import"] = new PresetValues()
                    .Add("Folder", () => ik.KoikatsuFolder ?? "", v => ik.KoikatsuFolder = v)
                    .Add("MaxTexture", () => ik.KoiPropsMaxTexture, v => ik.KoiPropsMaxTexture = v),
            },
            "pose" or "settings" => () => new()
            {
                ["Posing"] = new PresetValues()
                    .Add("ShowHandles", () => ik.ShowHandles, v => ik.ShowHandles = v)
                    .Add("HandleMode", () => ik.HandleMode, v => ik.HandleMode = v)
                    .Add("HandleSize", () => ik.HandleSize, v => ik.HandleSize = v)
                    .Add("ShowAllBones", () => ik.ShowAllBones, v => ik.ShowAllBones = v)
                    .Add("ShowFaceBones", () => ik.ShowFaceBones, v => ik.ShowFaceBones = v)
                    .Add("ShowRigBones", () => ik.ShowRigBones, v => { ik.ShowRigBones = v; Limber.Rig.HandleCatalog.ShowRigBones = v; })
                    .Add("ShowRotationGizmo", () => ik.ShowRotationGizmo, v => ik.ShowRotationGizmo = v)
                    .Add("HideHandlesWithGameUi", () => ik.HideHandlesWithGameUi, v => ik.HideHandlesWithGameUi = v)
                    .Add("GizmoScale", () => ik.GizmoScale, v => ik.GizmoScale = v)
                    .Add("GizmoMove", () => ik.GizmoMove, v => ik.GizmoMove = v)
                    .Add("GizmoWorldAxes", () => ik.GizmoWorldAxes, v => ik.GizmoWorldAxes = v)
                    .Add("FkOnlyThisBone", () => ik.FkOnlyThisBone, v => ik.FkOnlyThisBone = v)
                    .Add("HipsMoveAlone", () => ik.HipsMoveAlone, v => ik.HipsMoveAlone = v)
                    .Add("BoneScaleMirror", () => ik.BoneScaleMirror, v => ik.BoneScaleMirror = v),
            },
            "hotkeys" => () => new()
            {
                ["Hotkeys"] = new PresetValues()
                    .Add("UndoHotkeys", () => ik.UndoHotkeys, v => ik.UndoHotkeys = v)
                    .Add("Undo", () => ik.UndoKey, v => ik.UndoKey = v)
                    .Add("Redo", () => ik.RedoKey, v => ik.RedoKey = v)
                    .Add("Open", () => ik.OpenKey, v => ik.OpenKey = v),
            },
            "advanced" => () => new()
            {
                ["Advanced"] = new PresetValues()
                    .Add("WorkOutsideGPose", () => ik.WorkOutsideGPose, v => ik.WorkOutsideGPose = v)
                    .Add("ShowBust", () => cfg.ShowBustTab, v => cfg.ShowBustTab = v)
                    .Add("ShowVideo", () => cfg.ShowVideoTab, v => cfg.ShowVideoTab = v)
                    .Add("ShowOral", () => cfg.ShowOralTab, v => cfg.ShowOralTab = v)
                    .Add("ShowClimax", () => cfg.ShowClimaxTab, v => cfg.ShowClimaxTab = v)
                    .Add("ShowVlc", () => cfg.ShowVlcTab, v => cfg.ShowVlcTab = v)
                    .Add("HideWindowWithGameUi", () => cfg.HideWindowWithGameUi, v => cfg.HideWindowWithGameUi = v),
            },
            "link" => () => new()
            {
                ["Link"] = new PresetValues()
                    .Add("DriveTorso", () => cfg.DriveTorso, v => cfg.DriveTorso = v)
                    .Add("DriveHead", () => cfg.DriveHead, v => cfg.DriveHead = v)
                    .Add("DriveArms", () => cfg.DriveArms, v => cfg.DriveArms = v)
                    .Add("DriveHands", () => cfg.DriveHands, v => cfg.DriveHands = v)
                    .Add("DriveLegs", () => cfg.DriveLegs, v => cfg.DriveLegs = v)
                    .Add("DriveGenitals", () => cfg.DriveGenitals, v => cfg.DriveGenitals = v)
                    .Add("DriveBreasts", () => cfg.DriveBreasts, v => cfg.DriveBreasts = v)
                    .Add("BreastStrength", () => cfg.BreastStrength, v => cfg.BreastStrength = v)
                    .Add("DriveFace", () => cfg.DriveFace, v => cfg.DriveFace = v)
                    .Add("ExpressionMode", () => cfg.ExpressionMode, v => cfg.ExpressionMode = v)
                    .Add("ApplyRootHeight", () => cfg.ApplyRootHeight, v => cfg.ApplyRootHeight = v)
                    .Add("ApplyRootHorizontal", () => cfg.ApplyRootHorizontal, v => cfg.ApplyRootHorizontal = v)
                    .Add("MirrorLeftRight", () => cfg.MirrorLeftRight, v => cfg.MirrorLeftRight = v)
                    .Add("FlipFacing", () => cfg.FlipFacing, v => cfg.FlipFacing = v)
                    .Add("Smoothing", () => cfg.Smoothing, v => cfg.Smoothing = v)
                    .Add("HeadPitchOffset", () => cfg.HeadPitchOffset, v => cfg.HeadPitchOffset = v)
                    .Add("Interpolate", () => cfg.Interpolate, v => cfg.Interpolate = v)
                    .Add("TimeoutSeconds", () => cfg.TimeoutSeconds, v => cfg.TimeoutSeconds = v),
            },
            "video" => () => new()
            {
                ["Video"] = new PresetValues()
                    .Add("TrackFingers", () => cfg.VideoTrackFingers, v => cfg.VideoTrackFingers = v)
                    .Add("GuessHiddenLimbs", () => cfg.VideoGuessHiddenLimbs, v => cfg.VideoGuessHiddenLimbs = v)
                    .Add("MaxFps", () => cfg.VideoMaxFps, v => cfg.VideoMaxFps = v)
                    .Add("Smoothing", () => cfg.VideoSmoothing, v => cfg.VideoSmoothing = v)
                    .Add("People", () => cfg.VideoPeople, v => cfg.VideoPeople = v)
                    .Add("SwapSides", () => cfg.VideoSwapSides, v => cfg.VideoSwapSides = v)
                    .Add("Mirror", () => cfg.VideoMirror, v => cfg.VideoMirror = v)
                    .Add("Loop", () => cfg.VideoLoop, v => cfg.VideoLoop = v)
                    .Add("Speed", () => cfg.VideoSpeed, v => cfg.VideoSpeed = v)
                    .Add("LoopBlend", () => cfg.VideoLoopBlend, v => cfg.VideoLoopBlend = v)
                    .Add("StaticCamera", () => cfg.GvhmrStaticCamera, v => cfg.GvhmrStaticCamera = v),
            },
            "vlc" => () => new()
            {
                ["Live"] = new PresetValues()
                    .Add("Nlf", () => cfg.LiveNlf, v => cfg.LiveNlf = v)
                    .Add("People", () => cfg.LivePeople, v => cfg.LivePeople = v)
                    .Add("SwapSides", () => cfg.LiveSwapSides, v => cfg.LiveSwapSides = v)
                    .Add("Fingers", () => cfg.LiveFingers, v => cfg.LiveFingers = v)
                    .Add("GuessHiddenLimbs", () => cfg.LiveGuessHiddenLimbs, v => cfg.LiveGuessHiddenLimbs = v)
                    .Add("Mirror", () => cfg.LiveMirror, v => cfg.LiveMirror = v)
                    .Add("Smoothing", () => cfg.LiveSmoothing, v => cfg.LiveSmoothing = v),
            },
            _ => null,
        };
    }

    /// <summary>A window for each page, shown while that page is moved out of the main window.</summary>
    public IEnumerable<Window> PageWindows()
    {
        // (the Timeline's old window switch becomes this one)
        if (Cfg.Ik.TimelineOwnWindow)
        {
            Cfg.PoppedPages.Add("timeline");
            Cfg.Ik.TimelineOwnWindow = false;
        }
        foreach (var page in Pages)
            if (page.Id != "start")
                yield return new PageWindow(this, page);
    }

    private sealed class PageWindow : Window
    {
        private readonly MainWindow _main;
        private readonly Page _page;

        public PageWindow(MainWindow main, Page page) : base($"Limber - {page.Title}###LimberPage_{page.Id}")
        {
            _main = main;
            _page = page;
            Size = new Vector2(720, 520);
            SizeCondition = ImGuiCond.FirstUseEver;
        }

        // (its X: see ActorListWindow - closed since last frame means the X was used)
        private bool _wasOpen;

        public override void PreOpenCheck()
        {
            if (_wasOpen && !IsOpen)
                OnClose();
            IsOpen = _main.Cfg.PoppedPages.Contains(_page.Id) && (_page.Shown?.Invoke() ?? true);
            _wasOpen = IsOpen;
        }

        // (closing it with its X puts the page back in the main window)
        public override void OnClose()
        {
            if (_main.Cfg.PoppedPages.Remove(_page.Id))
                _main.SaveLocked();
        }

        public override void Draw()
        {
            using var id = Dalamud.Interface.Utility.Raii.ImRaii.PushId("popped_" + _page.Id);
            _main.DrawPageContents(_page, inWindow: true);
        }
    }

    internal string CurrentPage
    {
        get => Cfg.Ik.UiPage ?? "start";
        set
        {
            if (Cfg.Ik.UiPage == value)
                return;
            Cfg.Ik.UiPage = value;
            SaveLocked();
        }
    }

    public override void Draw()
    {
        if (!_hook.IsHooked)
        {
            ImGui.TextColored(Bad, _hook.Status);
            ImGui.Separator();
        }

        // Whole plugin on / off, and the character everything works on (shared by every page).
        var pluginOn = Cfg.PluginEnabled;
        if (ImGui.Checkbox("Limber on###limber_plugin_on", ref pluginOn))
        {
            Cfg.PluginEnabled = pluginOn;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Turns all of Limber on or off (/limber1 on|off). Your setup is kept.");
        // (each control goes on this line if it fits, else onto the next: the bar wraps in a narrow window)
        _limberTab.DrawShowHandles();
        _limberTab.DrawFreezeToggle();
        _limberTab.DrawUndoRedo();
        // The game's HUD off and on again (for clean screenshots); Limber's own windows stay.
        bool hudOn = Limber.Rig.CameraRig.HudVisible();
        Fit.Next(Fit.Check("Hide HUD"));
        bool hideHud = !hudOn;
        if (ImGui.Checkbox("Hide HUD###limber_hide_hud", ref hideHud))
            Limber.Rig.CameraRig.SetHud(!hideHud);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Hides the game's HUD (hotbars, chat, nameplates...) for clean pictures. Limber's windows stay.");
        ImGui.PushTextWrapPos(0f);
        if (!Cfg.PluginEnabled)
            ImGui.TextColored(Warn, "Limber is off: nothing is posed, simulated or linked.");
        else if (!Plugin.ClientState.IsGPosing && !(Cfg.AllowOutsideGPose && _limberTab.WorkOutsideGPose))
            ImGui.TextColored(Warn, "Enter GPose to use Limber (or turn on \"Also run outside GPose\" in Advanced).");
        ImGui.PopTextWrapPos();
        _limberTab.DrawActorPicker();
        // (the Actor list switch next to Reset to defaults, under the character drop-down)
        _limberTab.DrawResetCharacter(() =>
        {
            bool actorList = Cfg.Ik.ShowActorList;
            Fit.Next(Fit.Check("Actor list"));
            if (ImGui.Checkbox("Actor list###limber_actor_list_toggle", ref actorList))
            {
                Cfg.Ik.ShowActorList = actorList;
                SaveLocked();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("A small window listing every character: click to choose one, hide or show them, remove Limber's actors.");
        });
        ImGui.Separator();

        var pages = Pages.Where(p => p.Shown?.Invoke() ?? true).ToArray();
        if (CurrentPage == "limberposes")
            CurrentPage = "extras"; // (Limber Poses moved into Extras)
        var current = pages.FirstOrDefault(p => p.Id == CurrentPage) ?? pages[0];

        float navWidth = 150f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        using (var nav = Dalamud.Interface.Utility.Raii.ImRaii.Child("###limber_nav", new Vector2(navWidth, -1), true))
        {
            if (nav.Success)
            {
                string group = "";
                bool open = true;
                foreach (var page in pages)
                {
                    if (page.Group != group)
                    {
                        group = page.Group;
                        // Each section folds away (open to start with; ImGui remembers how you left it).
                        open = group.Length == 0 || ImGui.CollapsingHeader($"{group}###limber_nav_group_{group}", ImGuiTreeNodeFlags.DefaultOpen);
                    }
                    if (!open)
                        continue;
                    if (ImGui.Selectable($"{page.Title}###limber_nav_{page.Id}", page == current))
                        CurrentPage = page.Id;
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(page.Blurb);
                }
            }
        }
        ImGui.SameLine();
        using (var body = Dalamud.Interface.Utility.Raii.ImRaii.Child("###limber_page", new Vector2(-1, -1), false))
        {
            if (body.Success)
            {
                using var id = Dalamud.Interface.Utility.Raii.ImRaii.PushId("page_" + current.Id);
                ImGui.TextColored(Good, current.Title);
                using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, Dim))
                    ImGui.TextWrapped(current.Blurb);
                if (Cfg.PoppedPages.Contains(current.Id))
                {
                    ImGui.Separator();
                    ImGui.TextDisabled("This page is in a window of its own.");
                    if (ImGui.Button("Put it back here###limber_page_back"))
                    {
                        Cfg.PoppedPages.Remove(current.Id);
                        SaveLocked();
                    }
                }
                else
                    DrawPageContents(current, inWindow: false);
            }
        }

        _videoTab.DrawDialogs();
        _limberTab.DrawDialogs();
    }

    // The first page: a checklist of what has to be right, and where to go for what.
    private void DrawStartPage()
    {
        ImGui.TextWrapped("Limber poses characters in GPose by dragging dots on their bones, gives bodies soft-body physics, " +
                          "and shapes and scales them. Everything it does is only on your screen.");
        ImGui.Spacing();
        ImGui.TextColored(new System.Numerics.Vector4(1f, 0.75f, 0.3f, 1f),
            "This plugin is not to be used for the depiction of minors or minor-appearing individuals.");
        ImGui.Spacing();
        ImGui.Text("Checklist");
        Check(Cfg.PluginEnabled, "Limber is on", "Tick \"Limber on\" at the top.");
        Check(_hook.IsHooked && _limberTab.PosingHookReady, "Limber can reach the game's bones", "Limber needs an update for this game version.");
        bool here = Plugin.ClientState.IsGPosing || (Cfg.AllowOutsideGPose && _limberTab.WorkOutsideGPose);
        Check(here, Plugin.ClientState.IsGPosing ? "In GPose" : "Running outside GPose", "Enter GPose (or turn on \"Also run outside GPose\" in Advanced).");
        Check(_limberTab.HasCharacter, "A character is chosen", "Pick one under Character at the top, or tick \"Follow my target\".");
        Check(_limberTab.PosingOn, "Posing is on", "Tick \"Posing on\" on the IK Posing page.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Text("What do you want to do?");
        ImGui.Spacing();
        Jump("Pose a character (IK)", "pose", "Drag the dots. Right-click a dot to pin it; middle-click to let go. Ctrl+Z undoes.");
        Jump("Turn bones one by one (FK)", "fk", "Rings or numbers on any bone. Works with IK.");
        Jump("Pose the hands", "hands", "Fists, open hands, pointing...");
        Jump("Make a bone bigger or smaller", "scale", "Any bone, with or without the bones below it.");
        Jump("Hold on to another character", "attach", "A hand on a shoulder, holding hands...");
        Jump("Add or remove actors", "actors", "Extra GPose actors, copies of any character.");
        Jump("Add body physics", "rig", "One click rigs your body mod for soft breasts and butt.");
        if (BodyShapeTab != null)
            Jump("Change the body's shape", "shape", "Sliders for every part of the body.");
        Jump("Place props or colliders", "devices", "Things the body can touch and press against.");
        Jump("Link Koikatsu", "link", "Pose from Koikatsu / KoiPose live.");
        ImGui.Spacing();
        ImGui.TextColored(Dim, "Hover a page's name on the left to see what it's for.");
    }

    private void Check(bool ok, string text, string fix)
    {
        ImGui.TextColored(ok ? Good : Warn, ok ? "  Done " : "  To do");
        ImGui.SameLine();
        ImGui.TextUnformatted(text);
        if (!ok)
        {
            ImGui.SameLine();
            ImGui.TextColored(Dim, "- " + fix);
        }
    }

    private void Jump(string label, string page, string tip)
    {
        if (ImGui.Button($"{label}###limber_jump_{page}", new Vector2(MathF.Min(260f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X), 0)))
            CurrentPage = page;
        ImGui.SameLine();
        ImGui.TextColored(Dim, tip);
    }

    private void DrawKoikatsuPage()
    {
        DrawStatus();
        DrawLinkTab();
        ImGui.Spacing();
        if (ImGui.CollapsingHeader("Play a clip (converted Koikatsu animations, tracked videos)###limber_kk_clips"))
        {
            using (Dalamud.Interface.Utility.Raii.ImRaii.PushId("kk_clips"))
            {
                ImGui.TextDisabled("Clips play on a character through a link channel, as if Koikatsu were sending the pose. Convert Koikatsu's animations on Koikatsu > Import animations.");
                _videoTab.RefreshClipListNow();
                _videoTab.DrawClipPlayer();
            }
        }
        if (ImGui.CollapsingHeader("Body###limber_kk_body"))
        {
            using (Dalamud.Interface.Utility.Raii.ImRaii.PushId("kk_body"))
                DrawBodyTab();
        }
        if (ImGui.CollapsingHeader("Face (Buggy)###limber_kk_face"))
        {
            using (Dalamud.Interface.Utility.Raii.ImRaii.PushId("kk_face"))
                DrawFaceTab();
        }
        ImGui.TextDisabled("Sync (with another player) is its own page now: Scene > Sync.");
        if (ImGui.CollapsingHeader("Advanced###limber_kk_advanced"))
        {
            using (Dalamud.Interface.Utility.Raii.ImRaii.PushId("kk_advanced"))
                DrawLinkAdvanced();
        }
    }

    // ----------------------------------------------------------------------------------------

    private void DrawStatus()
    {
        var receiver = _plugin.Receiver;

        var enabled = Cfg.Enabled;
        if (ImGui.Checkbox("All Koikatsu links enabled", ref enabled))
            Cfg.Enabled = enabled;
        ImGui.SameLine();
        ImGui.TextColored(Dim, "(/koilink on|off)");

        // Pause / resume Koikatsu's animations from here (same as Ctrl+F8 in Koikatsu).
        ImGui.SameLine();
        // With a live channel we know the state; otherwise just toggle.
        var kkLive = _plugin.KoikatsuLive;
        var paused = _plugin.KoikatsuAnimationPaused;
        var label = !kkLive ? "Pause / resume Koikatsu animation" : paused ? "Resume Koikatsu animation" : "Pause Koikatsu animation";
        if (ImGui.Button(label + "###limber_anim_pause"))
            _plugin.SendAnimationCommand(!kkLive ? Protocol.Wire.CmdToggle : paused ? Protocol.Wire.CmdResume : Protocol.Wire.CmdPause);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Freezes (or restarts) every character's animation in Koikatsu.\n" +
                             "Same as Ctrl+F8 in Koikatsu, or /limber1 pause.");

        if (receiver.LastError != null)
        {
            ImGui.TextColored(Bad, receiver.LastError);
            ImGui.Separator();
            return;
        }

        var live = new List<string>();
        for (int ch = 0; ch < Protocol.Wire.MaxChannels; ch++)
        {
            var f = receiver.GetLatest(ch);
            if (f != null && f.AgeSeconds <= Cfg.TimeoutSeconds)
                live.Add($"{ch + 1}: {f.Name}");
        }
        if (live.Count == 0)
            ImGui.TextColored(Warn, "No data from Koikatsu");
        else
            ImGui.TextColored(Good, "Koikatsu channels  " + string.Join("   ", live));
        ImGui.Separator();
    }

    private static string ChannelLabel(int ch, Limber.Koi.Net.PoseReceiver receiver, float timeout)
    {
        var f = receiver.GetLatest(ch);
        var name = f != null && f.AgeSeconds <= timeout ? f.Name : "no data";
        return $"Channel {ch + 1}  ({name})";
    }

    private void DrawLinkTab()
    {

        LinkConfig? remove = null;
        for (int i = 0; i < Cfg.Links.Count; i++)
        {
            var link = Cfg.Links[i];
            ImGui.PushID(link.Id.ToString());

            var on = link.Enabled;
            if (ImGui.Checkbox("##on", ref on))
            {
                link.Enabled = on;
                SaveLocked();
            }
            ImGui.SameLine();
            ImGui.Text($"Link {i + 1}");
            ImGui.SameLine();

            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(170f));
            if (ImGui.BeginCombo("##ch", ChannelLabel(link.Channel, _plugin.Receiver, Cfg.TimeoutSeconds)))
            {
                for (int ch = 0; ch < Protocol.Wire.MaxChannels; ch++)
                {
                    if (ImGui.Selectable(ChannelLabel(ch, _plugin.Receiver, Cfg.TimeoutSeconds), link.Channel == ch))
                    {
                        link.Channel = ch;
                        SaveLocked();
                    }
                }
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            ImGui.Text("->");
            ImGui.SameLine();

            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
            var current = link.TargetObjectIndex switch
            {
                0 => "Current GPose target",
                KoiLink.MyCharacter => "My character",
                _ => DescribeObject(link.TargetObjectIndex),
            };
            if (ImGui.BeginCombo("##actor", current))
            {
                if (ImGui.Selectable("Current GPose target", link.TargetObjectIndex == 0))
                    SetTarget(link, 0);
                if (ImGui.Selectable("My character", link.TargetObjectIndex == KoiLink.MyCharacter))
                    SetTarget(link, KoiLink.MyCharacter);

                if (Plugin.ClientState.IsGPosing)
                {
                    // Only client-only GPose actors are offered (and accepted).
                    for (int idx = Safety.ClientObjectStart; idx < Math.Min(Safety.ClientObjectEnd, Plugin.ObjectTable.Length); idx++)
                    {
                        if (Plugin.ObjectTable[idx] is not ICharacter c)
                            continue;
                        if (ImGui.Selectable($"{c.Name.TextValue}  [#{idx}]", link.TargetObjectIndex == idx))
                            SetTarget(link, idx);
                    }
                }
                ImGui.EndCombo();
            }

            if (Cfg.Links.Count > 1)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Remove"))
                    remove = link;
            }

            var rt = _plugin.Applier.GetRuntime(link.Id);
            var status = rt.Status;
            var color = status.StartsWith("Driving") ? Good : status.StartsWith("Error") ? Bad : Warn;
            _plugin.LinkViews.TryGetValue(link.Id, out var view);
            var who = view != null && !string.IsNullOrEmpty(view.ActorName) ? $"{view.ActorName}: " : "";
            ImGui.Indent(28);
            ImGui.TextColored(color, who + status);
            ImGui.Unindent(28);

            ImGui.PopID();
        }

        if (remove != null)
        {
            Cfg.Links.Remove(remove);
            _plugin.Applier.ForgetLink(remove.Id);
            SaveLocked();
        }

        if (Cfg.Links.Count < KoiLink.MaxLinks && ImGui.Button("Add link"))
        {
            // Next unused channel, and a specific actor so it doesn't collide with link 1's GPose target.
            var used = Cfg.Links.Select(l => l.Channel).ToHashSet();
            var ch = Enumerable.Range(0, Protocol.Wire.MaxChannels).FirstOrDefault(c => !used.Contains(c));
            Cfg.Links.Add(new LinkConfig { Channel = ch, TargetObjectIndex = NextUnusedActor() });
            SaveLocked();
        }
        ImGui.TextColored(Dim, "Two links can share a channel (one Koikatsu character driving several actors), " +
                               "but each actor can only be driven by one link.");

    }

    // Koikatsu Link > Advanced: the port, the release time and in-between frames.
    private void DrawLinkAdvanced()
    {
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(120f));
        ImGui.InputInt("UDP port", ref _portEdit);
        ImGui.SameLine();
        if (ImGui.Button("Apply port"))
        {
            Cfg.Port = Math.Clamp(_portEdit, 1024, 65535);
            _portEdit = Cfg.Port;
            _plugin.RestartReceiver();
            SaveLocked();
        }

        var timeout = Cfg.TimeoutSeconds;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
        if (ImGui.SliderFloat("Release after (s)", ref timeout, 0.2f, 5f, "%.1f"))
        {
            Cfg.TimeoutSeconds = timeout;
            SaveLocked();
        }
        ImGui.TextColored(Dim, "When a channel stops sending, its actor returns to its own animation.");

        ImGui.Spacing();
        var interp = Cfg.Interpolate;
        if (ImGui.Checkbox("Fill in frames between Koikatsu updates (smoother)", ref interp))
        {
            Cfg.Interpolate = interp;
            SaveLocked();
        }
        ImGui.TextColored(Dim, "Blends between Koikatsu poses so motion is smooth when FFXIV runs at a higher frame rate. " +
                               "Adds about one Koikatsu frame of delay. With this on, Body -> Smoothing can be lowered.");
        for (int ch = 0; ch < Protocol.Wire.MaxChannels; ch++)
        {
            var f = _plugin.Receiver.GetLatest(ch);
            if (f == null || f.AgeSeconds > Cfg.TimeoutSeconds)
                continue;
            var rate = _plugin.Receiver.GetRate(ch);
            var delayMs = Cfg.Interpolate ? _plugin.Receiver.GetInterpolationDelay(ch) * 1000 : 0;
            ImGui.TextColored(Dim, $"Channel {ch + 1}: Koikatsu sending {rate:0} fps" +
                                   (Cfg.Interpolate ? $", {delayMs:0} ms behind live" : ""));
        }

        var r = _plugin.Receiver;
        ImGui.TextColored(Dim, $"Packets: {r.PacketsReceived} received, {r.PacketsRejected} rejected");
    }

    /// <summary>First GPose actor not already used by a link, or 0 (GPose target) if none.</summary>
    private int NextUnusedActor()
    {
        if (!Plugin.ClientState.IsGPosing)
            return 0;
        var used = Cfg.Links.Select(l => l.TargetObjectIndex).ToHashSet();
        foreach (var v in _plugin.LinkViews.Values)
            used.Add(v.ObjectIndex);
        for (int idx = Safety.ClientObjectStart; idx < Math.Min(Safety.ClientObjectEnd, Plugin.ObjectTable.Length); idx++)
        {
            if (Plugin.ObjectTable[idx] is ICharacter && !used.Contains(idx))
                return idx;
        }
        return 0;
    }

    private void SetTarget(LinkConfig link, int index)
    {
        link.TargetObjectIndex = index == KoiLink.MyCharacter || Safety.IsClientOnlyIndex(index) ? index : 0;
        SaveLocked();
    }

    private static string DescribeObject(int index)
    {
        if (index >= Plugin.ObjectTable.Length)
            return $"#{index}";
        var go = Plugin.ObjectTable[index];
        return go == null ? $"#{index} (not in scene)" : $"{go.Name.TextValue}  [#{index}]";
    }

    private void DrawBodyTab()
    {
        var changed = false;
        changed |= Toggle("Torso", () => Cfg.DriveTorso, v => Cfg.DriveTorso = v);
        ImGui.SameLine();
        changed |= Toggle("Neck & head", () => Cfg.DriveHead, v => Cfg.DriveHead = v);
        ImGui.SameLine();
        changed |= Toggle("Arms", () => Cfg.DriveArms, v => Cfg.DriveArms = v);
        changed |= Toggle("Hands & fingers", () => Cfg.DriveHands, v => Cfg.DriveHands = v);
        ImGui.SameLine();
        changed |= Toggle("Legs & feet", () => Cfg.DriveLegs, v => Cfg.DriveLegs = v);
        changed |= Toggle("Genitals (YAS / IVCS skeletons)", () => Cfg.DriveGenitals, v => Cfg.DriveGenitals = v);
        changed |= Toggle("Breast physics", () => Cfg.DriveBreasts, v => Cfg.DriveBreasts = v);
        if (Cfg.DriveBreasts)
        {
            ImGui.SameLine();
            var bs = Cfg.BreastStrength;
            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(140f));
            if (ImGui.SliderFloat("Bounce strength", ref bs, 0f, 2f, "%.2f")) { Cfg.BreastStrength = bs; changed = true; }
        }

        ImGui.Spacing();
        changed |= Toggle("Follow hip height (sitting, crouching, lying)", () => Cfg.ApplyRootHeight, v => Cfg.ApplyRootHeight = v);
        changed |= Toggle("Follow hip movement across the floor", () => Cfg.ApplyRootHorizontal, v => Cfg.ApplyRootHorizontal = v);

        ImGui.Spacing();
        var smoothing = Cfg.Smoothing;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(220f));
        if (ImGui.SliderFloat("Smoothing", ref smoothing, 0f, 0.9f, "%.2f"))
        {
            Cfg.Smoothing = smoothing;
            changed = true;
        }

        var pitch = Cfg.HeadPitchOffset;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(220f));
        if (ImGui.SliderFloat("Head pitch offset", ref pitch, -30f, 30f, "%.1f°"))
        {
            Cfg.HeadPitchOffset = pitch;
            changed = true;
        }
        ImGui.TextColored(Dim, "Nudge if the head looks slightly up or down compared to Koikatsu.");

        ImGui.Spacing();
        changed |= Toggle("Mirror left/right", () => Cfg.MirrorLeftRight, v => Cfg.MirrorLeftRight = v);
        ImGui.SameLine();
        changed |= Toggle("Flip facing", () => Cfg.FlipFacing, v => Cfg.FlipFacing = v);

        if (changed)
            SaveLocked();
    }

    private static readonly string[] ModeNames = ["Off (leave the actor's own face)", "Automatic (mirror Koikatsu)", "Captured presets"];

    private void DrawFaceTab()
    {
        var changed = false;

        changed |= Toggle("Track face from Koikatsu", () => Cfg.DriveFace, v => Cfg.DriveFace = v);
        ImGui.TextColored(Dim, "Turn off to use in-game facial expressions or pose the face yourself (Face Posing). " +
                               "The head still follows Koikatsu.");
        if (!Cfg.DriveFace)
        {
            if (changed)
                SaveLocked();
            return;
        }
        ImGui.Separator();

        // Expression mode
        var mode = (int)Cfg.ExpressionMode;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(260f));
        if (ImGui.Combo("Facial expressions", ref mode, ModeNames, ModeNames.Length))
        {
            Cfg.ExpressionMode = (ExpressionMode)mode;
            changed = true;
        }

        if (Cfg.ExpressionMode == ExpressionMode.Automatic)
        {
            var strength = Cfg.ExpressionStrength;
            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
            if (ImGui.SliderFloat("Expression strength", ref strength, 0f, 2f, "%.2f")) { Cfg.ExpressionStrength = strength; changed = true; }
            changed |= Toggle("Eyelids / blinking", () => Cfg.ExpressionEyelids, v => Cfg.ExpressionEyelids = v);
            ImGui.SameLine();
            changed |= Toggle("Brows", () => Cfg.ExpressionBrows, v => Cfg.ExpressionBrows = v);
            ImGui.SameLine();
            changed |= Toggle("Mouth / lips", () => Cfg.ExpressionMouth, v => Cfg.ExpressionMouth = v);
            ImGui.SameLine();
            changed |= Toggle("Cheeks", () => Cfg.ExpressionCheeks, v => Cfg.ExpressionCheeks = v);

            if (Cfg.ExpressionEyelids)
            {
                var lid = Cfg.EyelidStrength;
                ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
                if (ImGui.SliderFloat("Eyelid strength", ref lid, 0f, 2f, "%.2f")) { Cfg.EyelidStrength = lid; changed = true; }
                var gap = Cfg.EyelidClearance;
                ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
                if (ImGui.SliderFloat("Eyelid clearance", ref gap, 0f, 0.3f, "%.2f")) { Cfg.EyelidClearance = gap; changed = true; }
                ImGui.SameLine();
                ImGui.TextColored(Dim, "(raise if lids still touch the eyes)");
            }
        }

        ImGui.Spacing();
        changed |= Toggle("Eyes follow Koikatsu gaze", () => Cfg.DriveGaze, v => Cfg.DriveGaze = v);
        var gaze = Cfg.GazeMaxAngle;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
        if (ImGui.SliderFloat("Max eye angle", ref gaze, 5f, 45f, "%.0f°")) { Cfg.GazeMaxAngle = gaze; changed = true; }

        if (Cfg.ExpressionMode != ExpressionMode.Off)
        {
            changed |= Toggle("Open the jaw with the mouth", () => Cfg.DriveJaw, v => Cfg.DriveJaw = v);
            var jaw = Cfg.JawMaxAngle;
            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
            if (ImGui.SliderFloat("Max jaw angle", ref jaw, 0f, 35f, "%.0f°")) { Cfg.JawMaxAngle = jaw; changed = true; }
        }

        if (Cfg.ExpressionMode == ExpressionMode.CapturedPresets)
        {
            changed |= Toggle("Invert Koikatsu eye openness", () => Cfg.InvertEyeOpen, v => Cfg.InvertEyeOpen = v);
            var speed = Cfg.ExpressionBlendSpeed;
            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(200f));
            if (ImGui.SliderFloat("Expression blend speed", ref speed, 1f, 30f, "%.0f")) { Cfg.ExpressionBlendSpeed = speed; changed = true; }
        }

        if (changed)
            SaveLocked();

        // Per-link tools: which link (and therefore which actor's face) they work on.
        ImGui.Separator();
        var link = Cfg.Links.FirstOrDefault(l => l.Id == _faceLink) ?? Cfg.Links.FirstOrDefault();
        if (link == null)
            return;
        _faceLink = link.Id;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(260f));
        if (ImGui.BeginCombo("Face of", DescribeLink(link)))
        {
            foreach (var l in Cfg.Links)
                if (ImGui.Selectable(DescribeLink(l), l.Id == _faceLink))
                    _faceLink = l.Id;
            ImGui.EndCombo();
        }

        DrawLiveFace(link);

        if (Cfg.ExpressionMode == ExpressionMode.Automatic)
            DrawNeutral(link);
        else if (Cfg.ExpressionMode == ExpressionMode.CapturedPresets)
            DrawPresets(link);
    }

    private void DrawNeutral(LinkConfig link)
    {
        var frame = _plugin.Receiver.GetLatest(link.Channel);
        var hasFace = frame?.RegionDisp != null;
        ImGui.Spacing();
        if (!hasFace)
        {
            ImGui.TextColored(Warn, "No face data on this channel. Make sure \"Send facial expressions\" is on in the " +
                                    "Koikatsu plugin's settings (F1) and the character has a normal face.");
            return;
        }

        ImGui.TextWrapped("If the FFXIV face looks slightly off when the Koikatsu character has a relaxed face, set " +
                          "Koikatsu to its default expression and press this:");
        if (ImGui.Button("Use current Koikatsu face as neutral"))
        {
            var disp = frame!.RegionDisp!;
            var arr = new float[disp.Length * 3];
            for (int k = 0; k < disp.Length; k++)
            {
                arr[k * 3] = disp[k].X;
                arr[k * 3 + 1] = disp[k].Y;
                arr[k * 3 + 2] = disp[k].Z;
            }
            link.FaceNeutral = arr; // replaced, never mutated
            SaveLocked();
        }
        if (link.FaceNeutral != null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Clear neutral"))
            {
                link.FaceNeutral = null;
                SaveLocked();
            }
        }
    }

    private string DescribeLink(LinkConfig link)
    {
        var i = Cfg.Links.IndexOf(link) + 1;
        _plugin.LinkViews.TryGetValue(link.Id, out var view);
        var actor = view != null && !string.IsNullOrEmpty(view.ActorName) ? view.ActorName : "no actor";
        return $"Link {i}: channel {link.Channel + 1} -> {actor}";
    }

    private void DrawLiveFace(LinkConfig link)
    {
        var f = _plugin.Receiver.GetLatest(link.Channel);
        ImGui.Spacing();
        if (f == null)
        {
            ImGui.TextColored(Dim, "No Koikatsu face data yet.");
            return;
        }
        ImGui.TextColored(Dim,
            $"Koikatsu now: eyes #{f.EyesPattern}  mouth #{f.MouthPattern}  brows #{f.EyebrowPattern}  " +
            $"eye open {(f.HasEyeOpen ? f.EyeOpen.ToString("0.00") : "?")}  mouth {(f.HasMouthOpen ? f.MouthOpen.ToString("0.00") : "?")}");
    }

    private void DrawPresets(LinkConfig link)
    {
        _plugin.LinkViews.TryGetValue(link.Id, out var view);
        if (view == null || string.IsNullOrEmpty(view.ActorName))
        {
            ImGui.TextColored(Dim, "This link has no actor right now (enter GPose and pick one on the Koikatsu link page).");
            return;
        }
        var raceKey = view.RaceKey;
        var runtime = _plugin.Applier.GetRuntime(link.Id);
        ImGui.Spacing();
        if (!ImGui.CollapsingHeader($"Expression presets for {view.ActorName}'s face ({raceKey})", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        ImGui.TextWrapped("Set the actor's face in game (an expression emote, or Face Posing), pause the link, " +
                          "then capture. 'blink' is driven by eye openness, 'mouth_open' by mouth openness; any other " +
                          "preset can be assigned to a Koikatsu pattern number below.");

        if (ImGui.Button($"Capture as '{FaceDriver.BlinkPreset}'"))
            runtime.PendingCapture = FaceDriver.BlinkPreset;
        ImGui.SameLine();
        if (ImGui.Button($"Capture as '{FaceDriver.MouthOpenPreset}'"))
            runtime.PendingCapture = FaceDriver.MouthOpenPreset;

        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(180f));
        ImGui.InputText("##newpreset", ref _newPresetName, 32);
        ImGui.SameLine();
        if (ImGui.Button("Capture as new preset") && !string.IsNullOrWhiteSpace(_newPresetName))
        {
            runtime.PendingCapture = _newPresetName.Trim();
            _newPresetName = "";
        }
        if (runtime.CaptureResult is { } captured)
            ImGui.TextColored(captured.StartsWith("Captured") ? Good : Bad, captured);

        Dictionary<string, FacePreset>? presets;
        string[] names;
        int presetCount;
        lock (FaceDriver.PresetLock)
        {
            if (!Cfg.FacePresets.TryGetValue(raceKey, out presets))
                presets = null;
            names = presets?.Keys.Where(k => k != FaceDriver.BlinkPreset && k != FaceDriver.MouthOpenPreset)
                .OrderBy(k => k).ToArray() ?? [];
            presetCount = presets?.Count ?? 0;
        }

        if (presets == null || presetCount == 0)
        {
            ImGui.TextColored(Dim, "No presets captured for this face yet. Gaze and jaw still work without them.");
            return;
        }

        var weights = runtime.Driver.FaceWeights;
        string? delete = null;
        KeyValuePair<string, FacePreset>[] snapshot;
        lock (FaceDriver.PresetLock)
            snapshot = presets.OrderBy(p => p.Key).ToArray();
        foreach (var (name, preset) in snapshot)
        {
            weights.TryGetValue(name, out var w);
            ImGui.ProgressBar(w, new Vector2(80, 0), "");
            ImGui.SameLine();
            ImGui.Text($"{name}  ({preset.Bones.Count} bones)");
            ImGui.SameLine();
            if (ImGui.SmallButton($"Delete##{name}"))
                delete = name;
        }
        if (delete != null)
        {
            lock (FaceDriver.PresetLock)
                presets.Remove(delete);
            SaveLocked();
        }

        ImGui.Spacing();
        var live = _plugin.Receiver.GetLatest(link.Channel);
        DrawPatternMap("Eye patterns", Cfg.EyesPatternMap, live?.EyesPattern, names);
        DrawPatternMap("Mouth patterns", Cfg.MouthPatternMap, live?.MouthPattern, names);
        DrawPatternMap("Eyebrow patterns", Cfg.EyebrowPatternMap, live?.EyebrowPattern, names);
    }

    private void DrawPatternMap(string title, Dictionary<int, string> map, int? livePattern, string[] presetNames)
    {
        if (!ImGui.TreeNode(title))
            return;

        KeyValuePair<int, string>[] entries;
        lock (FaceDriver.PresetLock)
            entries = map.OrderBy(m => m.Key).ToArray();

        if (livePattern is int p)
        {
            string? assigned;
            lock (FaceDriver.PresetLock)
                map.TryGetValue(p, out assigned);
            ImGui.Text($"Current Koikatsu pattern #{p} ->");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(160f));
            if (ImGui.BeginCombo($"##assign_{title}", string.IsNullOrEmpty(assigned) ? "(none)" : assigned))
            {
                if (ImGui.Selectable("(none)", string.IsNullOrEmpty(assigned)))
                {
                    lock (FaceDriver.PresetLock)
                        map.Remove(p);
                    SaveLocked();
                }
                foreach (var n in presetNames)
                {
                    if (ImGui.Selectable(n, n == assigned))
                    {
                        lock (FaceDriver.PresetLock)
                            map[p] = n;
                        SaveLocked();
                    }
                }
                ImGui.EndCombo();
            }
        }

        int? remove = null;
        foreach (var (pattern, preset) in entries)
        {
            ImGui.TextColored(Dim, $"#{pattern} -> {preset}");
            ImGui.SameLine();
            if (ImGui.SmallButton($"x##{title}{pattern}"))
                remove = pattern;
        }
        if (remove is int rm)
        {
            lock (FaceDriver.PresetLock)
                map.Remove(rm);
            SaveLocked();
        }

        ImGui.TreePop();
    }

    // Hitches: which part of Limber was slow, and how often (to find a stutter that comes and goes).
    private void DrawPerformance()
    {
        if (!ImGui.CollapsingHeader("Performance (stutters)###limber_perf"))
            return;
        ImGui.TextColored(Dim, $"Every part of Limber that took longer than {Limber.Core.Perf.SlowMs:0} ms in a frame. A stutter that comes back every few seconds shows up here as the same part again and again.");
        if (ImGui.SmallButton("Clear###limber_perf_clear"))
            Limber.Core.Perf.Clear();
        var summary = Limber.Core.Perf.Summary();
        if (summary.Length == 0)
        {
            ImGui.TextColored(Dim, "Nothing slow so far.");
            return;
        }
        using (var table = Dalamud.Interface.Utility.Raii.ImRaii.Table("###limber_perf_table", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            if (table.Success)
            {
                ImGui.TableSetupColumn("Part");
                ImGui.TableSetupColumn("Times", ImGuiTableColumnFlags.WidthFixed, 50 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
                ImGui.TableSetupColumn("Worst", ImGuiTableColumnFlags.WidthFixed, 70 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
                ImGui.TableHeadersRow();
                foreach (var (where, count, worst) in summary.Take(20))
                {
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(where);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(count.ToString());
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{worst:0.0} ms");
                }
            }
        }
        var recent = Limber.Core.Perf.Recent();
        if (recent.Length > 0 && ImGui.TreeNode("Latest###limber_perf_recent"))
        {
            foreach (var spike in recent.Take(15))
                ImGui.TextUnformatted($"{spike.At:HH:mm:ss.f}  {spike.Ms,6:0.0} ms  {spike.Where}");
            ImGui.TreePop();
        }
    }

    // Main Advanced tab: settings for the whole plugin.
    // Research: the game's final per-mesh skinning matrices (Gpu/JointReadout). Read only.
    private double _jointWatchAt;
    private unsafe void DrawJointReadout()
    {
        ImGui.Text("Research: final skinning matrices");
        ImGui.TextDisabled("Reads the matrices the game hands the graphics card for the chosen character (changes nothing).");
        if (!Limber.Gpu.JointReadout.Running)
        {
            if (ImGui.Button("Start reading###limber_joint_start"))
                Limber.Gpu.JointReadout.Start();
            if (Limber.Gpu.JointReadout.Problem.Length > 0)
                ImGui.TextColored(Warn, Limber.Gpu.JointReadout.Problem);
            return;
        }
        if (ImGui.Button("Stop###limber_joint_stop"))
        {
            Limber.Gpu.JointReadout.Stop();
            return;
        }
        var actor = _limberTab.ChosenActor;
        if (ImGui.GetTime() >= _jointWatchAt)
        {
            _jointWatchAt = ImGui.GetTime() + 1.0;
            nint draw = 0;
            if (actor.IsSet)
            {
                var go = Limber.Core.ActorSkeleton.GetObject(actor.ObjectIndex);
                if (go != null && (nint)go == actor.Address)
                    draw = (nint)go->DrawObject;
            }
            Limber.Gpu.JointReadout.Watch(draw);
        }
        ImGui.SameLine();
        if (ImGui.Button("Copy to clipboard###limber_joint_copy"))
        {
            var text = new System.Text.StringBuilder();
            foreach (var t in Limber.Gpu.JointReadout.Snapshot())
            {
                text.AppendLine($"{t.Model} slot {t.Slot} table {t.Index}: {t.Count} bones, ring {t.Ring}, frames {t.Frames}");
                for (int b = 0; b < t.Count && b * 12 + 11 < t.Matrices.Length; b++)
                {
                    var m = t.Matrices;
                    int o = b * 12;
                    ushort r = b < t.Refs.Length ? t.Refs[b] : (ushort)0;
                    text.AppendLine($"  {b} (partial {r >> 12}, bone {r & 0xFFF}): " + string.Join(" ", System.Linq.Enumerable.Range(o, 12).Select(k => m[k].ToString("0.####"))));
                }
            }
            ImGui.SetClipboardText(text.ToString());
        }
        foreach (var t in Limber.Gpu.JointReadout.Snapshot())
        {
            ImGui.TextDisabled($"{t.Model} (slot {t.Slot}, table {t.Index}): {t.Count} bones, ring slot {t.Ring}, read {t.Frames} times");
            int shown = Math.Min(3, t.Count);
            for (int b = 0; b < shown && b * 12 + 11 < t.Matrices.Length; b++)
            {
                var m = t.Matrices;
                int o = b * 12;
                ImGui.TextDisabled($"   bone {b}: last 3 = ({m[o + 9]:0.###}, {m[o + 10]:0.###}, {m[o + 11]:0.###})  first 3 = ({m[o]:0.###}, {m[o + 1]:0.###}, {m[o + 2]:0.###})");
            }
        }
    }

    private void DrawMainAdvanced()
    {
        var outside = Cfg.AllowOutsideGPose && _limberTab.WorkOutsideGPose;
        if (ImGui.Checkbox("Also run outside GPose###limber_outside_gpose", ref outside))
        {
            Cfg.AllowOutsideGPose = outside;
            _limberTab.WorkOutsideGPose = outside;
            SaveLocked();
        }
        ImGui.TextColored(Dim, "Posing, the soft bodies and the link (\"My character\" links) also work in the open world. " +
                               "Only you see it: it changes your screen's render skeleton and is never sent to the game server. " +
                               "Paused during cutscenes.");

        ImGui.Spacing();
        var keepDrawn = Cfg.KeepCharactersDrawn;
        if (ImGui.Checkbox("Keep characters drawn###limber_keep_drawn", ref keepDrawn))
        {
            Cfg.KeepCharactersDrawn = keepDrawn;
            SaveLocked();
        }
        ImGui.TextColored(Dim, "Characters don't fade out when the camera is right up against them, and stay drawn when they're out of view. " +
                               "Characters you hide on purpose stay hidden.");

        ImGui.Spacing();
        var hideWindow = Cfg.HideWindowWithGameUi;
        if (ImGui.Checkbox("Hide Limber window when UI is hidden###limber_hide_window_ui", ref hideWindow))
        {
            Cfg.HideWindowWithGameUi = hideWindow;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Limber's window disappears while the game UI is hidden (in GPose too) and comes back with it.\n"
                + "The handles on the character have their own setting (Posing settings > Hide with the game UI).");

        ImGui.Spacing();
        ImGui.Separator();
        DiagnosticsPanel.Draw(Cfg);

        ImGui.Spacing();
        ImGui.Separator();
        DrawPerformance();

        ImGui.Spacing();
        ImGui.Separator();
        DrawJointReadout();

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Text("Unfinished pages");
        ImGui.SetWindowFontScale(1.5f);
        ImGui.TextColored(new Vector4(1f, 0.25f, 0.25f, 1f), "(NOT WORKING / EXPERIMENTAL / UNFINISHED)");
        ImGui.SetWindowFontScale(1f);
        var bust = Cfg.ShowBustTab;
        if (ImGui.Checkbox("Show the Breast size page###limber_show_bust", ref bust))
        {
            Cfg.ShowBustTab = bust;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The Body > Breast size page, for tops made with breast size shapes. Off: the page is hidden and the size shapes don't run.");
        var video = Cfg.ShowVideoTab;
        if (ImGui.Checkbox("Show the Video page###limber_show_video", ref video))
        {
            Cfg.ShowVideoTab = video;
            SaveLocked();
        }
        var oral = Cfg.ShowOralTab;
        if (ImGui.Checkbox("Show the Oral page###limber_show_oral", ref oral))
        {
            Cfg.ShowOralTab = oral;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Scene > Oral. Off: the page is hidden and nothing on it runs.");
        var climax = Cfg.ShowClimaxTab;
        if (ImGui.Checkbox("Show the Climax page###limber_show_climax", ref climax))
        {
            Cfg.ShowClimaxTab = climax;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Scene > Climax. Off: the page is hidden and nothing on it runs.");
        var vlc = Cfg.ShowVlcTab;
        if (ImGui.Checkbox("Show the VLC Live page###limber_show_vlc", ref vlc))
        {
            Cfg.ShowVlcTab = vlc;
            SaveLocked();
        }
        var faceMorphs = Cfg.ShowFaceMorphsTab;
        if (ImGui.Checkbox("Show the Face morphs page###limber_show_facemorphs", ref faceMorphs))
        {
            Cfg.ShowFaceMorphsTab = faceMorphs;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Posing > Face morphs. Off: the page is hidden and the face morphs don't run.");
        var twerk = Cfg.ShowTwerk;
        if (ImGui.Checkbox("Show Twerking (Limber Animations)###limber_show_twerk", ref twerk))
        {
            Cfg.ShowTwerk = twerk;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The Twerking section of Scene > Limber Animations. Off: hidden, and twerking doesn't run.");
        var engine = Cfg.ShowEngineLayerTab;
        if (ImGui.Checkbox("Show the Engine animation layer page###limber_show_enginelayer", ref engine))
        {
            Cfg.ShowEngineLayerTab = engine;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Experimental > Engine animation layer. Off: the page is hidden and it doesn't run.");
        var dataset = Cfg.ShowDatasetCapture;
        if (ImGui.Checkbox("Show Dataset capture (Extras)###limber_show_dataset", ref dataset))
        {
            Cfg.ShowDatasetCapture = dataset;
            SaveLocked();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("The Dataset capture section of Extras. Off: hidden, and a capture that's running stops.");
    }

    private void SaveLocked()
    {
        lock (FaceDriver.PresetLock)
            Cfg.Save();
    }

    private static bool Toggle(string label, Func<bool> get, Action<bool> set)
    {
        var v = get();
        if (!ImGui.Checkbox(label, ref v))
            return false;
        set(v);
        return true;
    }
}
