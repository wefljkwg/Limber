using System.Collections.Generic;
using System;

namespace Limber;

// Settings for the Limber tab (IK posing). Stored inside the main Configuration as "Ik".
[Serializable]
public sealed class RigSettings
{
    // Master switch: when off, nothing is changed on any character (goals are kept).
    public bool Enabled { get; set; } = true;

    // Keep posing characters outside GPose too.
    public bool WorkOutsideGPose { get; set; } = true;

    public bool ShowHandles { get; set; } = true;
    /// <summary>What the handles do: 0 = as the open page says (FK on the FK Posing page, IK otherwise), 1 = IK, 2 = FK.</summary>
    public int HandleMode { get; set; }
    /// <summary>The handle gizmo sizes the bone (bone scale) instead of turning or moving it.</summary>
    public bool GizmoScale { get; set; }
    public bool ShowAllBones { get; set; } = false;
    public bool ShowFaceBones { get; set; } = false;
    /// <summary>Dots / list entries for the physics rig's bones (breast, butt, testicle lattices); off by default.</summary>
    public bool ShowRigBones { get; set; } = false;
    public bool ShowRotationGizmo { get; set; } = true;
    public bool HideHandlesWithGameUi { get; set; } = false;
    public float HandleSize { get; set; } = 10f;

    // Gizmo on the selected handle: move (arrows) instead of rotate (rings), and world axes instead of the bone's own.
    public bool GizmoMove { get; set; } = false;
    public bool GizmoWorldAxes { get; set; } = false;
    /// <summary>FK Posing: turning or moving a bone leaves every other bone where it is (each bone adjusted on its own).</summary>
    public bool FkOnlyThisBone { get; set; }

    // Undo / redo posing changes with the hotkeys below (Hotkeys tab).
    public bool UndoHotkeys { get; set; } = true;
    public Hotkey UndoKey { get; set; } = new() { Key = 0x5A, Ctrl = true }; // Ctrl+Z
    public Hotkey RedoKey { get; set; } = new() { Key = 0x59, Ctrl = true }; // Ctrl+Y
    /// <summary>Opens / closes Limber's window (another way in besides /limber1 and Dalamud's plugin list).</summary>
    public Hotkey OpenKey { get; set; } = new() { Key = 0x4C, Ctrl = true, Shift = true }; // Ctrl+Shift+L

    // Moving the hips keeps the chest and feet where they are (off: the hips carry the whole body).
    public bool HipsMoveAlone { get; set; } = true;

    // Pose whichever character is targeted (GPose target in GPose), instead of a fixed pick.
    public bool FollowTarget { get; set; } = true;

    // Breast rig (extra bones for the soft body): grid shape, and whether to preview it on the selected character.
    public Limber.BodyRig.BreastRigShape BreastRig { get; set; } = new();
    public bool PreviewBreastRig { get; set; } = false;
    public Limber.BodyRig.SoftBodySettings SoftBody { get; set; } = new();
    public Limber.BodyRig.BreastRigShape TesticleRig { get; set; } = Limber.BodyRig.RigParts.LegacyTesticles.DefaultShape();
    // Lattice rigs (what's moved now). BreastRig / TesticleRig above are the old grids, still built as they were.
    public Limber.BodyRig.BreastRigShape? BreastLattice { get; set; }
    public Limber.BodyRig.BreastRigShape? TesticleLattice { get; set; }
    public Limber.BodyRig.SoftBodySettings SoftBodyTesticles { get; set; } = Limber.BodyRig.SoftBodySettings.TesticleDefaults();
    public Limber.BodyRig.BreastRigShape? ButtLattice { get; set; }
    // The body shape grids' placement (by part key), fitted when rigging.
    public System.Collections.Generic.Dictionary<string, Limber.BodyRig.BreastRigShape> ShapeLattices { get; set; } = new();
    public Limber.BodyRig.SoftBodySettings SoftBodyButt { get; set; } = Limber.BodyRig.SoftBodySettings.ButtDefaults();
    // The belly rig: its box's placement (fitted when rigging) and the soft belly.
    public Limber.BodyRig.BreastRigShape? BellyLattice { get; set; }
    public Limber.BodyRig.SoftBodySettings SoftBodyBelly { get; set; } = Limber.BodyRig.SoftBodySettings.BellyDefaults();
    // Props tab: pill-shaped colliders the soft bodies always collide with.
    public System.Collections.Generic.List<Limber.BodyRig.PropCollider> Props { get; set; } = new();
    // How hard props push the soft body bones (Props tab), 0..1.
    public float PropBoneStrength { get; set; } = 1f;
    // Devices tab: size of every hand collider at once.
    public float HandColliderSize { get; set; } = 1f;
    // Props tab: motion props (piston, wheel, cycle) that move a bone on a loop.
    public System.Collections.Generic.List<Limber.Rig.MotionProp> Motions { get; set; } = new();
    // Master switch for the wireframes (collisions stay on either way).
    public bool PropWiresShown { get; set; } = true;
    // One-click rig: fit each part's box to the worn models first.
    public bool RigAutoFit { get; set; } = true;
    // Baked into the rigged models (when rigging): how round the part is made, and how much the middle crease is filled.
    public float TesticleRoundness { get; set; } = 0f;
    public float TesticleFill { get; set; } = 0f;
    // Draw every visible prop's wireframe all the time (otherwise only while the Props tab is open).
    public bool PropWiresAlways { get; set; } = false;
    public bool ShowBodyColliders { get; set; } = false;
    public Limber.Gpu.LiveMeshSettings? LiveMesh { get; set; }
    public bool PropGizmo { get; set; } = true;
    public bool PropGizmoMove { get; set; } = true;
    public bool PropGizmoWorldAxes { get; set; } = false;

    // Body Shape tab: each character's slider values (by character name), the shape last built into its models,
    // saved presets, and whether the shape shows live.
    public System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<string, float>> BodyShapes { get; set; } = new();
    public System.Collections.Generic.Dictionary<string, System.Collections.Generic.Dictionary<string, float>> BodyShapeBuilt { get; set; } = new();
    public System.Collections.Generic.List<Limber.BodyShape.BodyPreset> BodyPresets { get; set; } = new();
    public bool BodyShapePreview { get; set; } = true;
    /// <summary>Body shape and body physics switched on (each its own switch on its page; off whenever Limber starts).</summary>
    public bool BodyShapeOn { get; set; }

    /// <summary>Characters affected: only the ones ticked (by name), for Body physics and for Body shape.</summary>
    public bool PhysicsOnlyTicked { get; set; }

    /// <summary>Hide mounts (Extras): riders look like they're floating; everyone, or only the characters ticked.</summary>
    public bool HideMounts { get; set; }
    /// <summary>Walking round the character select screen with W / A / S / D (Extras).</summary>
    public bool LobbyWalk { get; set; }
    public float LobbyRunSpeed { get; set; } = 6f;
    public float LobbyWalkSpeed { get; set; } = 2.4f;
    public bool LobbyCameraFollow { get; set; } = true;
    /// <summary>Steam / musk hidden behind what's in front of it (the game's depth).</summary>
    public bool SteamHideBehind { get; set; } = true;
    /// <summary>Move character: the place and turn shown as where they are in the world (else: from their starting place).</summary>
    public bool MoveInWorld { get; set; }
    /// <summary>Stomach bulge (Body shape), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.BulgeSettings> Bulges { get; set; } = new();
    public bool HideMountsOnlyTicked { get; set; }
    public System.Collections.Generic.HashSet<string> HideMountsCharacters { get; set; } = new();
    public System.Collections.Generic.HashSet<string> PhysicsCharacters { get; set; } = new();
    /// <summary>Characters (by name) with no belly physics at all (a slim character's belly stays still), whatever the Belly switches say.</summary>
    public System.Collections.Generic.HashSet<string> NoBellyOn { get; set; } = new();
    /// <summary>Per character (by name): the parts with no physics at all on them, whatever the parts' own switches say,
    /// as bits (1 breasts, 2 butt, 4 testicles, 8 belly, 16 thighs' skin). Body physics > Characters.</summary>
    public System.Collections.Generic.Dictionary<string, int> PartsOff { get; set; } = new();
    // The Measure page: its measurements, the unit (0 yalms, 1 inches, 2 cm, 3 feet and inches), lines drawn in the game.
    public System.Collections.Generic.List<Limber.Rig.MeasureLine> Measures { get; set; } = new();
    public int MeasureUnit { get; set; } = 2;
    public bool MeasureLines { get; set; } = true;
    public bool BodyShapeOnlyTicked { get; set; }
    public System.Collections.Generic.HashSet<string> BodyShapeCharacters { get; set; } = new();
    public bool BodyPhysicsOn { get; set; }
    /// <summary>Soft bodies and detail sliders with no rig mod and no redraw (Limber's own lattice bones, the models'
    /// vertices moved on the GPU).</summary>
    public bool LiveRig { get; set; } = true;
    /// <summary>Separate wobbles: characters in the same outfit each get their own copy of it (experimental).</summary>
    public bool LiveRigSeparate { get; set; } = true;
    /// <summary>Added actors that share a model with another character with physics get their own copy of it (a
    /// temporary collection in the mod manager), so each has a soft body of its own.</summary>
    public bool OwnModelCopies { get; set; } = true;
    /// <summary>Bone scale page: a left or right bone's scale goes on its other side too.</summary>
    public bool BoneScaleMirror { get; set; } = true;

    // Oral page.
    public Limber.Rig.OralSettings Oral { get; set; } = new();

    // Dynamic Bones page: per character (by name).
    public System.Collections.Generic.Dictionary<string, Limber.Rig.DynamicBoneSettings> DynamicBones { get; set; } = new();

    /// <summary>FK poses (FK Posing page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.FkPoseSettings> FkPoses { get; set; } = new();
    /// <summary>Limber Poses: put on as a still pose (the posed bones stop animating) instead of on top of the animation.</summary>
    public bool LimberPoseFreeze { get; set; }

    /// <summary>Throbbing (Limber Animations page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.ThrobSettings> Throb { get; set; } = new();

    /// <summary>Twerking (Limber Animations page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.TwerkSettings> Twerk { get; set; } = new();

    /// <summary>Ahegao face (Limber Animations page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.AhegaoSettings> Ahegao { get; set; } = new();

    /// <summary>Face morphs (experimental, Face morphs page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.FaceMorphSettings> FaceMorphs { get; set; } = new();
    /// <summary>Virt-a-Mate's folder (the one with VaM.exe), for importing its morphs.</summary>
    public string? VamFolder { get; set; }

    /// <summary>Expansion (Limber Animations page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.ExpansionSettings> Expansion { get; set; } = new();

    /// <summary>Breast size for tops with size shapes (Breast size page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.BustShapeSettings> BustShapes { get; set; } = new();

    /// <summary>Testicle throbbing (Limber Animations page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.BallThrobSettings> BallThrob { get; set; } = new();

    /// <summary>Height growth / shrinking (Limber Animations page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.SizeChangeSettings> SizeChange { get; set; } = new();

    /// <summary>Climax (Scene): the emitters, and how the liquid looks.</summary>
    public System.Collections.Generic.List<Limber.Rig.ClimaxEmitter> ClimaxEmitters { get; set; } = new();
    public Limber.Rig.ClimaxLook ClimaxLook { get; set; } = new();

    /// <summary>Which animations "Start all selected" starts (Limber Animations page).</summary>
    public System.Collections.Generic.HashSet<string> AnimationsSelected { get; set; } = new();

    /// <summary>Face Posing: each face bone's offset, per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.FacePoseSettings> FacePoses { get; set; } = new();

    /// <summary>Live symmetry (IK and FK posing pages), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.SymmetrySettings> Symmetry { get; set; } = new();

    /// <summary>Appearance &amp; gear page: saved looks, and whether changes go on as they're made.</summary>
    public System.Collections.Generic.List<Limber.Rig.AppearanceData> AppearancePresets { get; set; } = new();
    public bool AppearanceLive { get; set; } = true;
    /// <summary>Appearance &amp; gear: the last 10 looks put on there (newest first).</summary>
    public System.Collections.Generic.List<Limber.Rig.AppearanceHistoryEntry> AppearanceHistory { get; set; } = new();
    /// <summary>Extras: a flat-coloured backdrop round the chosen character.</summary>
    public Limber.Rig.BackdropSettings Backdrop { get; set; } = new();
    /// <summary>Extras: dataset capture (pictures of a character for training an image model).</summary>
    public Limber.Rig.DatasetSettings Dataset { get; set; } = new();
    /// <summary>Appearance & gear: a look put on stays on when the character is redrawn (body physics, other plugins).</summary>
    public bool AppearanceKeep { get; set; } = true;
    /// <summary>Extras: extra minions (any creature) that follow your character.</summary>
    public System.Collections.Generic.List<Limber.Rig.FollowerSettings> Followers { get; set; } = new();
    public bool FollowersOn { get; set; }
    public float FollowerSpacing { get; set; } = 1f;
    /// <summary>Koikatsu > Import props: Koikatsu's folder, and the biggest texture size made.</summary>
    public string KoikatsuFolder { get; set; } = "";
    public int KoiPropsMaxTexture { get; set; } = 1024;

    /// <summary>Camera page: saved shots, and the unlocked limits.</summary>
    public System.Collections.Generic.List<Limber.Rig.CameraShot> CameraShots { get; set; } = new();
    public bool CameraUnlock { get; set; }
    public float CameraMaxDistance { get; set; } = 60f;
    /// <summary>The rest of the unlocked limits: closest, the field of view's range, how far up and down (degrees).</summary>
    public float CameraMinDistance { get; set; } = 0.1f;
    public float CameraMinFoV { get; set; } = 0.05f;
    public float CameraMaxFoV { get; set; } = 1.6f;
    public float CameraMinPitch { get; set; } = -89f;
    public float CameraMaxPitch { get; set; } = 89f;
    /// <summary>The camera goes through floors and walls instead of bumping into them.</summary>
    public bool CameraNoCollide { get; set; }
    /// <summary>The Timeline shown in a window of its own instead of on its page.</summary>
    public bool TimelineOwnWindow { get; set; }
    /// <summary>Your own presets: page -> preset name -> the page's settings (saved with the preset bar).</summary>
    public Dictionary<string, Dictionary<string, string>> Presets { get; set; } = new();
    /// <summary>Global presets (everything for one character) and the rules that put them on characters by themselves.</summary>
    public List<Limber.Rig.GlobalPreset> GlobalPresets { get; set; } = new();
    public List<Limber.Rig.GlobalPresetRule> GlobalPresetRules { get; set; } = new();
    /// <summary>Scene > Shaders: each character's shader looks, and saved ones.</summary>
    public List<Limber.Rig.ShaderLook> ShaderLooks { get; set; } = new();
    public List<Limber.Rig.ShaderPreset> ShaderPresets { get; set; } = new();
    /// <summary>Scene > Screen shaders: the whole picture's look, and the looks saved.</summary>
    public Limber.Gpu.ScreenFxSettings ScreenFx { get; set; } = new();
    public List<Limber.Gpu.ScreenFxSettings> ScreenFxPresets { get; set; } = new();
    /// <summary>Scene > Ray tracing: light traced through what's on screen.</summary>
    public Limber.Gpu.RayFxSettings RayFx { get; set; } = new();
    /// <summary>Favourites: list (housing, world, animations) -> the items' keys.</summary>
    public Dictionary<string, HashSet<string>> Favorites { get; set; } = new();
    /// <summary>The camera moved off its place: sideways (+ right), up, forward (metres, the way it looks).</summary>
    public System.Numerics.Vector3 CameraOffset { get; set; }

    /// <summary>Camera props and monitors (Camera page).</summary>
    public List<Limber.Rig.CameraProp> CameraProps { get; set; } = new();
    public List<Limber.Rig.MonitorProp> Monitors { get; set; } = new();
    public bool MonitorsOn { get; set; } = true;
    public float MonitorRefresh { get; set; } = 6f;      // pictures a second, per camera
    public int MonitorDelay { get; set; } = 1;
    public bool MonitorHideHud { get; set; } = true;     // the game's HUD kept off the screens' pictures           // frames between the camera being moved and that picture on screen
    public bool MonitorLiveCharacters { get; set; } = true;  // the room taken once, the characters drawn live over it
    public float MonitorRoomEvery { get; set; }
    public float MonitorCharacterBrightness { get; set; } = 1.5f; // the live characters' brightness on the screens
    public float MonitorCharacterAmbient { get; set; } = 0.55f;   // how much light their shadowed side still gets              // seconds between room pictures (0: only when needed)
    public bool ShowCameraProps { get; set; } = true;
    public bool ShowCameraPropsAlways { get; set; }

    /// <summary>The Timeline page's animations, which one is open, and its options.</summary>
    public System.Collections.Generic.List<Limber.Rig.TimelineClip> Timelines { get; set; } = new();
    /// <summary>Saved paired animations (Posing &gt; Paired Animations).</summary>
    public System.Collections.Generic.List<Limber.Rig.PairedAnimation> PairedAnimations { get; set; } = new();
    public int TimelineIndex { get; set; }
    public bool TimelineAutoKey { get; set; }
    public float TimelineSnap { get; set; } = 1f / 30f;

    /// <summary>Head / eye tracking (Look at page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.LookAtSettings> LookAt { get; set; } = new();

    // Renderer page: bones marked as breast / butt / testicle bones (pattern with "{side}" -> part key, or "none").
    public Dictionary<string, string> SoftBoneMarks { get; set; } = new();

    // Bone scale page: per character (by name), per bone.
    public Dictionary<string, Dictionary<string, Limber.BodyShape.BoneScaleEntry>> BoneScales { get; set; } = new();

    /// <summary>Real floors for the ragdoll (Extras): the game's world collision and its filter.</summary>
    public Limber.Rig.WorldCollisionSettings WorldCollision { get; set; } = new();
    /// <summary>Skin effects (wet sheen, flush, wet eyes; Skin effects page), per character name.</summary>
    public System.Collections.Generic.Dictionary<string, Limber.Rig.SkinEffectSettings> SkinEffects { get; set; } = new();
    /// <summary>Skin effects: the stronger wetness (hooks the game's wetness function).</summary>
    public bool SkinEffectsHook { get; set; }
    /// <summary>Engine animation layer (experimental page).</summary>
    public Limber.Rig.EngineLayerSettings EngineLayer { get; set; } = new();

    // The page the main window shows (its left-hand list).
    public string UiPage { get; set; } = "start";
    /// <summary>The actor list window is open.</summary>
    public bool ShowActorList { get; set; }
    public bool BodyShapeKeepFeet { get; set; } = true;
    // Body Shape tab: build again by itself a moment after a detail slider is let go.
    public bool BodyShapeAutoBuild { get; set; }

    /// <summary>Body physics page: improvements to the game's own physics (hair, clothes, body-mod bones).</summary>
    public Limber.Rig.GamePhysicsSettings GamePhysics { get; set; } = new();

    // Which part the Body rig tab shows ("breasts" / "testicles" / "butt").
    public string RigPartKey { get; set; } = "breasts";

    [NonSerialized]
    private Action? _save;

    public void Initialize(Action save) => _save = save;

    public void Save() => _save?.Invoke();

    /// <summary>
    /// Limber Animations (throbbing, testicle throbbing, twerking, ahegao, expansion growth) never start by themselves:
    /// switched off when Limber loads, whatever they were when it closed. Their settings are kept.
    /// </summary>
    public void StopLimberAnimations()
    {
        foreach(var s in (Throb ??= new()).Values)
            s.Enabled = false;
        foreach(var s in (BallThrob ??= new()).Values)
            s.Enabled = false;
        foreach(var s in (Twerk ??= new()).Values)
            s.Enabled = false;
        foreach(var s in (Ahegao ??= new()).Values)
            s.Enabled = false;
        foreach(var s in (Expansion ??= new()).Values)
        {
            s.Breasts.Enabled = false;
            s.Butt.Enabled = false;
            s.Penis.Enabled = false;
            s.Belly.Enabled = false;
        }
    }
}
