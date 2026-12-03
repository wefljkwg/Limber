using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Limber.Core;
using Limber.Koi;
using Limber.Koi.Posing;
using Limber.Rig;
using Limber.UI;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Limber;

// Limber: IK posing (the "Limber" tab) with the Koikatsu live link (formerly KoiPoseLink) packed in.
public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/limber1";
    private const string KoiCommand = "/koilink";
    private const string ShortCommand = "/lmb";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IKeyState KeyState { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;

    private readonly Configuration _config;
    private readonly BoneUpdateHook _hook;
    private readonly RigService _rigs;
    private readonly Selection _selection;
    private readonly HandleOverlay _overlay;
    private readonly KoiLink _koi;
    private readonly Limber.Rig.PoseSync _poseSync;
    private readonly VideoTab _video;
    private readonly Limber.Koi.KoiClipPlay _clipPlay;
    private readonly LiveTab _live;
    private readonly Limber.BodyRig.SoftBody _softBody = new(Limber.BodyRig.RigParts.Breasts);
    private readonly Limber.BodyRig.SoftBody _softBodyTesticles = new(Limber.BodyRig.RigParts.Testicles);
    private readonly Limber.BodyRig.SoftBody _softBodyButt = new(Limber.BodyRig.RigParts.Butt);
    private readonly Limber.BodyRig.SoftBody _softBodyBelly = new(Limber.BodyRig.RigParts.Belly);
    private readonly Limber.BodyShape.BodyShapeLive _bodyShape = new();
    private List<System.Numerics.Vector3[]> _grabFrom = new();
    private (System.Numerics.Vector3[], System.Numerics.Vector3[]) _grabMerged = ([], []);
    private int _softBodyTick;
    private readonly Limber.BodyRig.PropService _props;
    private readonly MotionService _motions;
    private readonly OralService _oral;
    private readonly DynamicBoneService _dynamicBones;
    private readonly FkService _fk;
    private readonly ThrobService _throb;
    private readonly LookAtService _lookAt;
    private readonly TwerkService _twerk;
    private readonly ExpansionService _expansion;
    private readonly SizeChangeService _sizeChange;
    private readonly Limber.Rig.HideMounts _hideMounts = new();
    private readonly Limber.Rig.ClimaxService _climax;
    private readonly Limber.Rig.SkinEffectsService _skinEffects;
    private readonly Limber.Rig.Shaders _shaders;
    private readonly Limber.Rig.SteamService _steam;
    private readonly Limber.Rig.EngineLayerService _engineLayer;
    private readonly Limber.Rig.LimberPoses _limberPoses = new();
    private readonly BustShapeService _bust;
    private readonly BallThrobService _ballThrob;
    private readonly SymmetryService _symmetry;
    private readonly RagdollService _ragdoll = new();
    private Limber.Rig.GamePhysics? _gamePhysics;
    private readonly FacePosingService _facePosing;
    private GlobalPresetService? _globalPresets;
    private FacePosingTab? _faceTab;
    private readonly AhegaoService _ahegao;
    private readonly FaceMorphService _faceMorphs;
    private TimelineService? _timeline;
    private FkPosingTab? _fkTab;
    private readonly Limber.BodyRig.HousingProps _housing;
    private readonly Limber.Rig.BackdropService _backdrop;
    private readonly Limber.Rig.DatasetCapture _dataset = new();
    private readonly Limber.BodyRig.Effects _effects;
    private readonly Limber.Rig.ActorTransforms _actors = new();
    private readonly Limber.Rig.MotionFreeze _freeze = new();
    private readonly Limber.Rig.ActorSpawner _spawner = new();
    private readonly Limber.Rig.MeasureService _measure = new();
    private int _ownModelsTick;
    private readonly Limber.Rig.AnimationRetarget _retarget;
    private Limber.Rig.Followers? _followers;
    private readonly PropOverlay _propOverlay;
    private readonly MainWindow _mainWindow;
    private readonly WindowSystem _windows = new("Limber");

    public Plugin()
    {
        _retarget = new Limber.Rig.AnimationRetarget(_spawner);
        // (Limber's latest log lines also kept in memory, for Settings > Advanced > Copy diagnostics)
        Log = new LimberLog(Log);
        _config = LoadConfig();
        _config.Ik ??= new RigSettings();
        _config.Ik.StopLimberAnimations(); // (Limber Animations never start by themselves)
        HandleCatalog.ShowRigBones = _config.Ik.ShowRigBones;
        Limber.Rig.CameraRig.Config = _config.Ik;
        Limber.Gpu.LiveCharacters.Config = _config.Ik;
        // Hotkeys saved by 0.36 (ImGui key numbers): back to the defaults.
        if(_config.Ik.UndoKey is { } uk && uk.Key >= 256) { uk.Key = 0x5A; uk.Ctrl = true; uk.Shift = false; uk.Alt = false; }
        if(_config.Ik.RedoKey is { } rk && rk.Key >= 256) { rk.Key = 0x59; rk.Ctrl = true; rk.Shift = false; rk.Alt = false; }

        // One "Also run outside GPose" for the whole plugin (it used to be separate for posing and the link).
        if(!_config.OutsideGPoseUnified)
        {
            _config.OutsideGPoseUnified = true;
            (_config.Ik ??= new RigSettings()).WorkOutsideGPose = _config.AllowOutsideGPose;
        }
        _config.Ik ??= new RigSettings();
        _config.Ik.Initialize(SaveConfig);

        // One hook on the game's bone update for everything: the Koikatsu link poses first, then Limber's
        // goals (held, pinned and attached bones) are applied on top.
        _hook = new BoneUpdateHook(GameInterop, SigScanner, Framework, Log);
        try
        {
            _rigs = new RigService(_hook, Framework, ClientState, Log, _config.Ik);
            _selection = new Selection(ObjectTable, TargetManager, ClientState, _config.Ik);
            _overlay = new HandleOverlay(_rigs, _selection, _config.Ik, GameGui);
            _koi = new KoiLink(_config);
            _clipPlay = new Limber.Koi.KoiClipPlay(_config, ObjectTable, Log);
            _poseSync = new Limber.Rig.PoseSync(_koi);
            _softBody.Settings = () => _config.Ik.SoftBody ??= new Limber.BodyRig.SoftBodySettings();
            _softBodyTesticles.Settings = () => _config.Ik.SoftBodyTesticles ??= Limber.BodyRig.SoftBodySettings.TesticleDefaults();
            _softBodyButt.Settings = () => _config.Ik.SoftBodyButt ??= Limber.BodyRig.SoftBodySettings.ButtDefaults();
            _softBodyBelly.Settings = () => _config.Ik.SoftBodyBelly ??= Limber.BodyRig.SoftBodySettings.BellyDefaults();
            _props = new Limber.BodyRig.PropService(ObjectTable, ClientState, () => _config.Ik.Props);
            _props.HandSize = () => _config.Ik.HandColliderSize;
            _housing = new Limber.BodyRig.HousingProps(DataManager, Log);
            _backdrop = new Limber.Rig.BackdropService(() => _config.Ik.Backdrop ??= new(), () => (_selection.Actor.Address, _selection.Actor.ObjectIndex), _actors);
            _effects = new Limber.BodyRig.Effects(DataManager, SigScanner, GameInterop, Log);
            _climax = new Limber.Rig.ClimaxService(ObjectTable, _config.Ik);
            // Skin effects and the engine animation layer: never on by themselves (off whenever Limber starts).
            foreach(var s in (_config.Ik.SkinEffects ??= new()).Values) s.Enabled = false;
            (_config.Ik.EngineLayer ??= new()).Enabled = false;
            _skinEffects = new Limber.Rig.SkinEffectsService(ObjectTable, () => _config.Ik.SkinEffects ??= new(), () => _config.PluginEnabled && _config.Ik.SkinEffectsHook);
            _shaders = new Limber.Rig.Shaders(ObjectTable, () => _config.Ik.ShaderLooks ??= new());
            _steam = new Limber.Rig.SteamService(ObjectTable, () => _config.Ik.SkinEffects ??= new());
            _engineLayer = new Limber.Rig.EngineLayerService(() => _config.Ik.EngineLayer ??= new());
            Limber.Rig.WorldCollision.Settings = () => _config.Ik.WorldCollision ??= new();
            _motions = new MotionService(_rigs, ObjectTable, ClientState, GameGui, () => _config.Ik.Motions ??= new());
            _rigs.MotionFor = _motions.For;
            _oral = new OralService(_rigs, ObjectTable, ClientState, () => _config.Ik.Oral ??= new());
            _throb = new ThrobService(ObjectTable, () => _config.Ik.Throb ??= new()) { InOral = a => _oral.IsPartner(a) };
            _fk = new FkService(ObjectTable, () => _config.Ik.FkPoses ??= new());
            _twerk = new TwerkService(ObjectTable, () => _config.Ik.Twerk ??= new());
            _expansion = new ExpansionService(ObjectTable, () => _config.Ik.Expansion ??= new());
            _sizeChange = new SizeChangeService(ObjectTable, () => _config.Ik.SizeChange ??= new(), _actors);
            _bust = new BustShapeService(ObjectTable, () => _config.Ik.BustShapes ??= new());
            _symmetry = new SymmetryService(ObjectTable, () => _config.Ik.Symmetry ??= new());
            _facePosing = new FacePosingService(ObjectTable, () => _config.Ik.FacePoses ??= new());
            _ballThrob = new BallThrobService(ObjectTable, () => _config.Ik.BallThrob ??= new()) { PenisBeat = a => _throb.LevelOf(a) };
            // (Oral's mouth rig has the face while it's on; with it off, Ahegao shapes the face during Oral too)
            _ahegao = new AhegaoService(ObjectTable, () => _config.Ik.Ahegao ??= new()) { Skip = a => _oral.Follows(a) != 0 && (_config.Ik.Oral?.MouthRig ?? true) };
            _faceMorphs = new FaceMorphService(ObjectTable, () => _config.Ik.FaceMorphs ??= new(), _oral, _ahegao, () => _config.Ik.Ahegao ??= new())
            {
                Selected = () => (_selection.Actor.Address, _selection.Actor.Name),
            };
            _lookAt = new LookAtService(ObjectTable, () => _config.Ik.LookAt ??= new()) { Skip = a => _oral.Follows(a) != 0 };
            _dynamicBones = new DynamicBoneService(ObjectTable, () => _config.Ik.DynamicBones ??= new()) { Skip = a => _oral.IsPartner(a) };
            _oral.Allowed = () => _config.PluginEnabled && _config.ShowOralTab && (ClientState.IsGPosing || _config.Ik.WorkOutsideGPose);
            _rigs.TargetOverride = _oral.HeadTarget;
            _rigs.FollowsActor = _oral.Follows;
            _oral.ReadFile = LimberTab.ReadModelFile;
            // Oral is never on by itself: off at start (not saved), and off whenever an actor is added.
            (_config.Ik.Oral ??= new()).Enabled = false;
            // Nothing else starts by itself either: Limber Animations, body shape and body physics are off whenever
            // Limber starts (turned on on their pages).
            foreach(var s in (_config.Ik.Throb ??= new()).Values) s.Enabled = false;
            foreach(var s in (_config.Ik.BallThrob ??= new()).Values) s.Enabled = false;
            foreach(var s in (_config.Ik.Twerk ??= new()).Values) s.Enabled = false;
            foreach(var s in (_config.Ik.Ahegao ??= new()).Values) s.Enabled = false;
            foreach(var s in (_config.Ik.Expansion ??= new()).Values)
                s.Breasts.Enabled = s.Butt.Enabled = s.Penis.Enabled = s.Belly.Enabled = false;
            // The soft belly: how grown each character's is (a held pregnancy and Limber Animations' growth).
            _softBodyBelly.Growth = _expansion.BellyOf;
            _softBodyBelly.Growing = () => _expansion.AnyBelly;
            _config.Ik.BodyShapeOn = false;
            _config.Ik.BodyPhysicsOn = false;
            Limber.BodyRig.SoftBody.On = () => _config.Ik.BodyPhysicsOn;
            _spawner.AllowedOutside = () => _config.Ik.WorkOutsideGPose;
            // (an effect's "Move it": a hidden copy of its character to play on)
            _effects.SpawnHelper = address => ObjectTable.CreateObjectReference(address) is Dalamud.Game.ClientState.Objects.Types.ICharacter c ? _spawner.SpawnHelper(c) : -1;
            _effects.DespawnHelper = index => _spawner.Despawn(index);
            _effects.HelperError = () => _spawner.LastError;
            _effects.HelperStillOurs = index => _spawner.StillOurs(index) && _spawner.IsHelper(index);
            _spawner.Added = () => { if(_config.Ik.Oral != null) _config.Ik.Oral.Enabled = false; };
            // Global presets: put on by their rules as characters come into the scene, and on actors added with a look
            // that has one attached.
            _globalPresets = new GlobalPresetService(_config.Ik, ObjectTable)
            {
                PutOnLook = (address, index, lookName) =>
                {
                    var look = (_config.Ik.AppearancePresets ?? new()).Find(l => l.Name == lookName);
                    if(look != null)
                        Appearance.Apply(address, index, look.Copy());
                },
            };
            _spawner.Spawned = (index, name, look) =>
            {
                if(look != null && !string.IsNullOrEmpty(look.GlobalPreset))
                    _globalPresets.Apply(look.GlobalPreset, name);
            };
            _motions.AlsoStop = _oral.StopFor;
            _rigs.AddUndoPart(new RigService.UndoPart
            {
                Capture = () => Newtonsoft.Json.JsonConvert.SerializeObject(_config.Ik.Motions ?? new()),
                Restore = state =>
                {
                    _config.Ik.Motions = Newtonsoft.Json.JsonConvert.DeserializeObject<System.Collections.Generic.List<MotionProp>>(state) ?? new();
                    SaveConfig();
                },
            });
            // Undo / redo also covers every other setting: sliders, switches, each feature on or off (noticed like
            // the parts below; the props and motions have their own parts, the page shown isn't undone).
            _rigs.AddUndoPart(new RigService.UndoPart { Capture = CaptureSettings, Restore = RestoreSettings, Fresh = () => _settingsShot = "" });
            // Undo / redo also covers the Actor tab and the props (changes there are noticed, no checkpoints needed).
            _rigs.AddUndoPart(new RigService.UndoPart { Capture = _actors.CaptureState, Restore = _actors.RestoreState });
            _rigs.AddUndoPart(new RigService.UndoPart
            {
                Capture = () => Newtonsoft.Json.JsonConvert.SerializeObject(_config.Ik.Props ?? new()),
                Restore = state =>
                {
                    _config.Ik.Props = Newtonsoft.Json.JsonConvert.DeserializeObject<System.Collections.Generic.List<Limber.BodyRig.PropCollider>>(state) ?? new();
                    SaveConfig();
                },
            });
            // (with the collision tests' probe while one runs: Gpu/CollisionLab)
            _softBody.Props = () => Limber.Gpu.CollisionLab.With(_props.World);
            _softBodyTesticles.Props = () => Limber.Gpu.CollisionLab.With(_props.World);
            _softBodyButt.Props = () => Limber.Gpu.CollisionLab.With(_props.World);
            _softBodyBelly.Props = () => Limber.Gpu.CollisionLab.With(_props.World);
            Limber.Gpu.LiveSoftBody.Props = () => Limber.Gpu.CollisionLab.With(_props.World);
            Limber.Gpu.LiveRig.Props = () => Limber.Gpu.CollisionLab.With(_props.World);
            Limber.Gpu.LiveRig.BoneStrength = () => _config.Ik.PropBoneStrength;
            Limber.Gpu.CollisionLab.Bodies = [("breasts", _softBody), ("butt", _softBodyButt), ("belly", _softBodyBelly), ("testicles", _softBodyTesticles)];
            Limber.Gpu.LiveSoftBody.Settings = () => _config.Ik.LiveMesh ??= new Limber.Gpu.LiveMeshSettings();
            Limber.BodyRig.SoftBoneMarks.Source = () => _config.Ik.SoftBoneMarks ??= new();
            // Grab: the skin the fingers wrap onto (the live mesh breasts when it runs, else the soft body bones' resting surface).
            _rigs.Grab.Surface = () =>
            {
                // The breasts' skin with their shape but without what moves it (steady to hold onto): the live mesh's
                // when it runs, else the soft body bones' resting surface.
                var live = Limber.Gpu.LiveSoftBody.Grab;
                if (live.Points.Length > 0 && live.Points.Length == live.Normals.Length)
                    return (live.Points, live.Normals);
                // (merged only when what's in it changes: the grab keeps its lookup grid while the arrays are the same)
                var parts = new List<(System.Numerics.Vector3[] P, System.Numerics.Vector3[] N)>();
                foreach (var soft in new[] { _softBody, _softBodyTesticles, _softBodyButt, _softBodyBelly })
                {
                    var (p, n) = (soft.GrabSurface, soft.GrabNormals);
                    if (p.Length > 0 && p.Length == n.Length)
                        parts.Add((p, n));
                }
                if (parts.Count == 0)
                    return ([], []);
                if (parts.Count == 1)
                    return (parts[0].P, parts[0].N);
                bool same = _grabFrom.Count == parts.Count;
                for (int i = 0; same && i < parts.Count; i++)
                    same = ReferenceEquals(_grabFrom[i], parts[i].P);
                if (!same)
                {
                    _grabFrom = parts.Select(x => x.P).ToList();
                    _grabMerged = (parts.SelectMany(x => x.P).ToArray(), parts.SelectMany(x => x.N).ToArray());
                }
                return _grabMerged;
            };
            // What the soft body bones' physics moved each bone by (taken back out of the grab surface).
            Limber.Gpu.LiveSoftBody.LatticeShift = address =>
            {
                Dictionary<string, System.Numerics.Vector3>? found = null;
                foreach (var soft in new[] { _softBody, _softBodyTesticles, _softBodyButt, _softBodyBelly })
                {
                    if (!soft.Shifts.TryGetValue(address, out var shifts))
                        continue;
                    if (found == null)
                        found = new Dictionary<string, System.Numerics.Vector3>(shifts);
                    else
                        foreach (var (k, v) in shifts)
                            found[k] = v;
                }
                return found;
            };
            // A grabbing hand's colliders only dent the skin; pushing the bones too, its fingers would chase the breast.
            bool SkipGrabbing(Limber.BodyRig.PropWorld p)
            {
                if (p.HandSide < 0 || p.Owner == 0)
                    return false;
                lock (_rigs.Sync)
                    return _rigs.Grab.IsGrabbing(p.Owner, p.HandSide);
            }
            _softBody.Skip = SkipGrabbing;
            _softBodyTesticles.Skip = SkipGrabbing;
            _softBodyButt.Skip = SkipGrabbing;
            _softBodyBelly.Skip = SkipGrabbing;
            // Lock: where the locked hands are this frame (the soft body bones near them follow).
            var lockCache = new SkeletonInfoCache();
            (nint, int, Frame, float, bool)[] LockedHands()
            {
                List<(nint, int, Frame, float, bool)>? found = null;
                lock (_rigs.Sync)
                {
                    foreach (var (address, hand) in _rigs.Grab.Hands)
                    {
                        if (!hand.LockLeft && !hand.LockRight)
                            continue;
                        if (!ActorSkeleton.TryGet(address, hand.Index, lockCache, out var sk))
                            continue;
                        for (int side = 0; side < 2; side++)
                        {
                            if (side == 0 ? !hand.LockLeft : !hand.LockRight)
                                continue;
                            int bone = sk.Info.IndexOf(side == 0 ? "j_te_l" : "j_te_r");
                            if (bone >= 0)
                                (found ??= new()).Add((address, side, sk.GetWorldFrame(bone), hand.LockStrength, hand.LockWhole));
                        }
                    }
                }
                return found?.ToArray() ?? [];
            }
            _softBody.LockedHands = LockedHands;
            _softBodyTesticles.LockedHands = LockedHands;
            _softBodyButt.LockedHands = LockedHands;
            _softBodyBelly.LockedHands = LockedHands;
            Limber.Gpu.LiveSoftBody.Grabbing = SkipGrabbing;
            Limber.Gpu.LiveSoftBody.GrabFinger = () => FingerGrab.VisibleFinger * Math.Clamp(_config.Ik.HandColliderSize, 0.1f, 10f);
            _rigs.Grab.FingerRadius = () => FingerGrab.VisibleFinger * Math.Clamp(_config.Ik.HandColliderSize, 0.1f, 10f);
            Limber.Gpu.LiveSoftBody.Allowed = () => ClientState.IsGPosing || _config.Ik.WorkOutsideGPose;
            // The live rig: soft bodies and detail sliders with no rig mod and no redraw.
            Limber.Gpu.LiveRig.On = () => _config.PluginEnabled && _config.Ik.LiveRig && (ClientState.IsGPosing || _config.Ik.WorkOutsideGPose);
            Limber.Gpu.LiveRig.AutoFit = () => _config.Ik.RigAutoFit;
            Limber.Gpu.LiveRig.Separate = () => _config.Ik.LiveRigSeparate;
            Limber.Gpu.LiveRig.ReadFile = LimberTab.ReadModelFile;
            Limber.Rig.OwnModels.CleanUp();
            Limber.Gpu.LiveRig.Placements = () => new Dictionary<string, Limber.BodyRig.BreastRigShape>
            {
                [Limber.BodyRig.RigParts.Breasts.Key] = _config.Ik.BreastLattice ?? Limber.BodyRig.RigParts.Breasts.DefaultShape(),
                [Limber.BodyRig.RigParts.Testicles.Key] = _config.Ik.TesticleLattice ?? Limber.BodyRig.RigParts.Testicles.DefaultShape(),
                [Limber.BodyRig.RigParts.Butt.Key] = _config.Ik.ButtLattice ?? Limber.BodyRig.RigParts.Butt.DefaultShape(),
                [Limber.BodyRig.RigParts.Belly.Key] = _config.Ik.BellyLattice ?? Limber.BodyRig.RigParts.Belly.DefaultShape(),
            };
            // (the belly's box only while the soft belly or a grown belly wants it: else its vertices aren't moved at all)
            Limber.Gpu.LiveRig.PartWanted = key => key != Limber.BodyRig.RigParts.Belly.Key
                || (_config.Ik.SoftBodyBelly?.Enabled ?? false) || _expansion.AnyBelly || Limber.Rig.Bulge.AnyOn;
            Limber.Gpu.LiveMeshSettings.BellyWanted = () => (_config.Ik.SoftBodyBelly?.Enabled ?? false) || _expansion.AnyBelly;
            Limber.Gpu.LiveMeshSettings.PartsWanted = () => ~7
                | ((_config.Ik.SoftBody?.Enabled ?? true) ? 1 : 0) | ((_config.Ik.SoftBodyButt?.Enabled ?? true) ? 2 : 0) | ((_config.Ik.SoftBodyTesticles?.Enabled ?? true) ? 4 : 0);
            // (the older "no belly physics on" list: now one of each character's part switches)
            if(_config.Ik.NoBellyOn is { Count: > 0 } oldNoBelly)
            {
                var off = _config.Ik.PartsOff ??= new();
                foreach(var n in oldNoBelly)
                    off[n] = (off.TryGetValue(n, out int b) ? b : 0) | 8;
                oldNoBelly.Clear();
                _config.Ik.Save();
            }
            Limber.Gpu.LiveRig.PartsFor = address =>
            {
                var none = _config.Ik.PartsOff;
                if(none == null || none.Count == 0)
                    return -1;
                foreach(var o in ObjectTable)
                    if(o != null && o.Address == address)
                        return none.TryGetValue(o.Name.TextValue, out int bits) ? ~bits : -1;
                return -1;
            };
            _softBody.BoneStrength = () => _config.Ik.PropBoneStrength;
            _softBodyTesticles.BoneStrength = () => _config.Ik.PropBoneStrength;
            _softBodyButt.BoneStrength = () => _config.Ik.PropBoneStrength;
            _softBodyBelly.BoneStrength = () => _config.Ik.PropBoneStrength;
            _propOverlay = new PropOverlay(_props, _config.Ik, GameGui) { BodyColliders = [_softBody, _softBodyTesticles, _softBodyButt, _softBodyBelly] };
            _overlay.SuppressGizmo = () => _propOverlay.GizmoWanted || Limber.Koi.Props.KoiPropNodes.GizmoWanted;
            _overlay.MouseTakenElsewhere = () => Limber.Rig.CameraRig.OwnsMouse || _propOverlay.OwnsMouse || _motions.OwnsMouse || Limber.Koi.Props.KoiPropNodes.OwnsMouse;
            _motions.Changed = () => _config.Ik.Save();
            _overlay.Motions = _motions;
            _hook.Running = () => _config.PluginEnabled;
            _actors.Allowed = () => ClientState.IsGPosing || _config.Ik.WorkOutsideGPose;
            _actors.StartPriority(GameInterop);
            Limber.Rig.PlayerLook.Start(GameInterop);
            _freeze.Allowed = () => ClientState.IsGPosing || _config.Ik.WorkOutsideGPose;
            Limber.BodyShape.BodyShapeBuild.SetWorkDir(PluginInterface.ConfigDirectory.FullName);
            _bodyShape.KeepFeet = () => _config.Ik.BodyShapeKeepFeet;
            _gamePhysics = new Limber.Rig.GamePhysics(SigScanner, Log, () => _config.Ik.GamePhysics ??= new Limber.Rig.GamePhysicsSettings());
            _gamePhysics.LimberOn = () => _hook.BeforeRunning && (ClientState.IsGPosing || _config.Ik.WorkOutsideGPose);
            _hook.AddBefore("Limber game physics (before the game's physics)", _gamePhysics.BeforePhysics);
            _hook.AddFirst("Limber game physics (pose back after the game's physics)", _gamePhysics.AfterPhysics);
            _hook.AddLast("Limber game physics (end of frame)", _gamePhysics.EndOfFrame);
            _hook.AddLast("Camera props (a monitor's frame drawn from its camera)", Limber.Rig.CameraRig.ApplyView);
            _hook.Start(("Limber freeze motion", _freeze.RestoreFrame), ("Limber height growth", _sizeChange.UpdateFrame), ("Limber actors", _actors.UpdateFrame), ("Limber animation from another skeleton", _retarget.UpdateFrame), ("Limber breast size", _bust.UpdateFrame), ("Limber body shape", _bodyShape.UpdateFrame), ("the Koikatsu link", _koi.Applier.RunFrame), ("Koikatsu animations", _clipPlay.RunFrame), ("Limber oral (partner)", _oral.UpdatePartner), ("Limber poses", _limberPoses.UpdateFrame), ("Limber FK posing", _fk.UpdateFrame), ("Limber posing", _rigs.UpdateFrame), ("Limber keep characters drawn", KeepCharactersDrawn), ("Limber symmetry", _symmetry.UpdateFrame), ("Limber ragdoll", _ragdoll.UpdateFrame), ("Limber twerk", () => { if(_config.ShowTwerk) _twerk.UpdateFrame(); }), ("Limber expansion", _expansion.UpdateFrame), ("Limber stomach bulge (breasts)", Limber.Rig.Bulge.UpdateBreasts), ("Limber dynamic bones", _dynamicBones.UpdateFrame), ("Limber throbbing", _throb.UpdateFrame), ("Limber testicle throbbing", _ballThrob.UpdateFrame), ("Limber look at", _lookAt.UpdateFrame), ("Limber face posing", _facePosing.UpdateFrame), ("Limber ahegao", _ahegao.UpdateFrame), ("Limber oral", _oral.UpdateMouth), ("Limber face morphs (throat)", () => { if(_config.ShowFaceMorphsTab) _faceMorphs.UpdateBones(); }), ("Limber face posing (after Limber Animations)", _facePosing.UpdateFrameAfter),
                ("Limber props", _props.UpdateFrame),
                ("Limber soft body", _softBody.UpdateFrame), ("Limber soft body (testicles)", _softBodyTesticles.UpdateFrame),
                ("Limber soft body (butt)", _softBodyButt.UpdateFrame), ("Limber soft body (belly)", _softBodyBelly.UpdateFrame), ("Limber handle positions", _rigs.SnapshotWatched),
                ("Limber sync (whole poses)", _poseSync.UpdateFrame), ("Limber live mesh", Limber.Gpu.LiveSoftBody.Capture), ("Limber live rig", Limber.Gpu.LiveRig.Capture), ("Limber attached props", _housing.CaptureBones), ("Limber attached effects", _effects.CaptureBones), ("Limber effect helpers", _effects.CopyPoses), ("Limber climax", _climax.UpdateFrame), ("Limber hide mounts", _hideMounts.UpdateFrame), ("Limber body shape (end of frame)", _bodyShape.AfterFrame),
                ("Limber freeze motion (end of frame)", _freeze.CaptureFrame));

            // Which game functions were found (Settings > Advanced): checked once, in the background.
            Signatures.Link("Posing", () => _hook.Status, () => _hook.IsHooked);
            Signatures.Link("Effects", () => _effects.Status, () => _effects.Ready);
            Signatures.Link("Character effects", () => "", () => _effects.ActorReady);
            Signatures.StartCheck();
            Limber.Gpu.EffectRenderer.WarmUp();

            var pluginDir = PluginInterface.AssemblyLocation.DirectoryName ?? ".";
            _video = new VideoTab(_koi, pluginDir, PluginInterface.ConfigDirectory.FullName);
            _live = new LiveTab(_koi, pluginDir);
            Framework.Update += OnFrameworkUpdate;

            var syncHelp = new SyncHelpWindow();
            var limberTab = new LimberTab(_rigs, _selection, _overlay, _config.Ik) { SoftBreasts = _softBody, SoftTesticles = _softBodyTesticles, SoftButt = _softBodyButt, SoftBelly = _softBodyBelly, Expansion = _expansion, PropService = _props, Actors = _actors, Freeze = _freeze, Spawner = _spawner, Motions = _motions };
            _mainWindow = new MainWindow(_koi, _hook, limberTab, _video, _live, syncHelp,
                new PropsTab(_props, _propOverlay, _selection, _config.Ik) { Motions = _motions },
                new RendererTab(_rigs, _selection, _config.Ik, limberTab) { PropService = _props },
                new HousingPropsTab(_housing, _selection));
            _mainWindow.BodyShapeTab = new BodyShapeTab(_selection, _config.Ik) { RigEverything = limberTab.RigEverything };
            _mainWindow.OralTab = new OralTab(_oral, _selection, _config.Ik);
            _mainWindow.FaceMorphsTab = new FaceMorphsTab(_faceMorphs, _selection, _config.Ik);
            _mainWindow.MeshSculptTab = new MeshSculptTab(_selection);
            _mainWindow.AnimationsTab = new AnimationsTab(_selection, _retarget);
            _mainWindow.PairedAnimationsTab = new PairedAnimationsTab(_selection, _actors, _rigs, _config.Ik);
            Favorites.Settings = _config.Ik;
            _mainWindow.DynamicBonesTab = new DynamicBonesTab(_selection, _config.Ik);
            _fkTab = new FkPosingTab(_selection, _rigs, _fk, _config.Ik) { Motions = _motions };
            limberTab.Fk = _fkTab;
            _faceTab = new FacePosingTab(_selection, _facePosing, _config.Ik);
            _mainWindow.FacePosingTab = _faceTab;
            HandleOverlay.FacePageOpen = () => _faceTab?.Showing == true;
            _mainWindow.FkPosingTab = _fkTab;
            _overlay.FkEditor = _fkTab;
            _fkTab.Overlay = _overlay;
            _mainWindow.LimberAnimationsTab = new LimberAnimationsTab(_selection, _config.Ik, _throb, _twerk, _ahegao, _expansion) { SizeChange = _sizeChange, TwerkShown = () => _config.ShowTwerk };
            _mainWindow.BustShapeTab = new BustShapeTab(_selection, _config.Ik, _bust);
            _mainWindow.WorldPropsTab = new HousingPropsTab(_housing, _selection, world: true);
            _mainWindow.KoiImportTab = new KoiImportTab(_config.Ik);
            Limber.Koi.KoiAnims.Folder = () => _config.Ik.KoikatsuFolder ?? "";
            Limber.Koi.KoiAnims.ClipDir = System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "Clips");
            Limber.Koi.KoiAnims.PlayTest = (name, index) =>
            {
                string file = System.IO.Path.Combine(Limber.Koi.KoiAnims.ClipDir, name + Limber.Video.MotionClip.Extension);
                if(!System.IO.File.Exists(file))
                    return "no such clip";
                var clip = Limber.Video.MotionClip.Load(file);
                _clipPlay.Player.Stop();
                _clipPlay.Player.Load(clip);
                _clipPlay.File = file;
                for(int person = 0; person < 2; person++)
                    _clipPlay.Who[person] = ObjectTable[index + person] is { } who && person < clip.People ? (who.Name.TextValue, index + person) : ("", -1);
                _clipPlay.Play();
                return $"playing on #{index}{(clip.People > 1 ? $" and #{index + 1}" : "")}";
            };
            Limber.Koi.KoiAnims.StatusTest = () => $"{_clipPlay.Status(0)} | {_clipPlay.Status(1)}; playing {_clipPlay.Player.Playing}, at {_clipPlay.Player.Time:0.00} s";
            Limber.Koi.KoiAnims.StopTest = () =>
            {
                _clipPlay.Player.Stop();
                return $"stopped ({_clipPlay.Status(0)})";
            };
            _mainWindow.KoiAnimTab = new KoiAnimTab(_config.Ik, _clipPlay, _selection, System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "Clips"));
            _mainWindow.KoiPropsTab = new HousingPropsTab(_housing, _selection, source: () => Limber.Koi.Props.KoiProps.AsHousingItems(), what: "Koikatsu props")
            {
                Extra = Limber.Koi.Props.KoiPropRuntime.DrawEditor,
            };
            Limber.Koi.Props.KoiPropRuntime.Housing = _housing;
            Limber.Koi.Props.KoiPropRuntime.Start();
            try
            {
                Limber.Koi.Props.KoiProps.LoadImported();
                Limber.Koi.Props.KoiProps.Register();
            }
            catch(Exception e)
            {
                Log.Debug(e, "Limber: Koikatsu props");
            }
            _mainWindow.EffectsTab = new EffectsTab(_effects, _selection);
            _mainWindow.ClimaxTab = new ClimaxTab(_climax, _selection, _config.Ik) { Housing = _housing };
            _mainWindow.SkinEffectsTab = new SkinEffectsTab(_selection, _config.Ik, _skinEffects);
            _mainWindow.ShadersTab = new ShadersTab(_selection, _config.Ik, _shaders);
            _mainWindow.ScreenShadersTab = new ScreenShadersTab(_config.Ik);
            _mainWindow.RayTracingTab = new RayTracingTab(_config.Ik);
            Limber.Gpu.EffectRenderer.RaySettings = () => _config.Ik.RayFx;
            Limber.Gpu.EffectRenderer.RayActor = RayActorNow;
            Limber.Rig.Shaders.Wet = () =>
            {
                var r = _config.Ik.RayFx;
                if(r == null || !r.Wet)
                    return null;
                return new Limber.Rig.Shaders.WetRequest(r.WetEveryone, _selection.Actor.IsSet && !string.IsNullOrEmpty(_selection.Actor.Name) ? _selection.Actor.Name! : ObjectTable.LocalPlayer?.Name.TextValue ?? "", r.WetSweat ? 1f : 0f,
                    r.WetDrops, r.WetGloss, r.WetDarken, r.WetDropSize);
            };
            Limber.Gpu.EffectRenderer.ScreenSettings = () => _config.Ik.ScreenFx;
            Limber.Gpu.EffectRenderer.ScreenFocus = ScreenFocusPoint;
            _mainWindow.EngineLayerTab = new EngineLayerTab(_selection, _config.Ik, _engineLayer);
            _mainWindow.LimberAnimationsTab.BallThrob = _ballThrob;
            _mainWindow.LookAtTab = new LookAtTab(_selection, _config.Ik, _lookAt);
            _mainWindow.MeasureTab = new MeasureTab(_selection, _config.Ik, _measure);
            _mainWindow.LimberPosesTab = new LimberPosesTab(_selection, _config.Ik, _limberPoses, _actors) { Rigs = _rigs };
            _timeline = new TimelineService(ObjectTable, _config.Ik, _rigs, _actors);
            // (the research console: Timeline clips loaded from a file and played, and where bones are, so a marked
            // reference clip can be put on the character's own hands and tried without the window)
            {
                var clipCache = new SkeletonInfoCache();
                // (and a page of the window opened, to be looked at in a picture)
                Limber.Gpu.ResearchConsole.Page = page =>
                {
                    _mainWindow.IsOpen = page.Length > 0;
                    if (page.Length > 0)
                        _mainWindow.CurrentPage = page;
                };
                Limber.Gpu.ResearchConsole.Actor = args => ActorProbe(args);
                Limber.Gpu.ResearchConsole.Climax = args => ClimaxProbe(args);
                Limber.Gpu.ResearchConsole.Prop = args => PropProbe(args);
                Limber.Gpu.ResearchConsole.Screen = args =>
                {
                    var fx = _config.Ik.ScreenFx ??= new();
                    string what = args.Length > 0 ? args[0].ToLowerInvariant() : "";
                    string rest = string.Join(' ', args.Skip(1));
                    if(what == "look")
                    {
                        var p = Limber.Gpu.ScreenFxSettings.BuiltIn().Concat(_config.Ik.ScreenFxPresets ?? new())
                            .FirstOrDefault(x => x.Name.StartsWith(rest, StringComparison.OrdinalIgnoreCase));
                        if(p == null)
                            return "  looks: " + string.Join(", ", Limber.Gpu.ScreenFxSettings.BuiltIn().Select(x => x.Name));
                        fx.TakeLook(p);
                        fx.On = true;
                        return $"  \"{p.Name}\" on";
                    }
                    if(what is "on" or "off")
                        fx.On = what == "on";
                    if(what == "retry")
                    {
                        Limber.Gpu.EffectRenderer.ScreenRetry();
                        Limber.Gpu.EffectRenderer.RayRetry();
                    }
                    if(what is "ray" or "rayon" or "rayoff")
                    {
                        var rt = _config.Ik.RayFx ??= new();
                        if(what != "ray")
                            rt.On = what == "rayon";
                        var who = RayActorNow();
                        return $"  ray tracing {(rt.On ? "on" : "off")}; {Limber.Gpu.EffectRenderer.RayNote}{(who is { } wh ? $"; mouth at {wh.Mouth.X:0.00} {wh.Mouth.Y:0.00} {wh.Mouth.Z:0.00}, facing {MathF.Atan2(wh.Forward.X, wh.Forward.Z) * 180f / MathF.PI:0}°" : "")}{(Limber.Gpu.EffectRenderer.RayError.Length > 0 ? "; ERROR: " + Limber.Gpu.EffectRenderer.RayError : "")}";
                    }
                    return $"  {(fx.On ? "on" : "off")}{(fx.OnlyInGPose ? ", only in GPose" : "")}; drew: {Limber.Gpu.EffectRenderer.ScreenNote}{(Limber.Gpu.EffectRenderer.ScreenError.Length > 0 ? "; ERROR: " + Limber.Gpu.EffectRenderer.ScreenError : "")}";
                };
                Limber.Gpu.ResearchConsole.Minion = args => _followers?.Probe(args) ?? "  no followers";
                Limber.Gpu.ResearchConsole.Shaders = args =>
                {
                    var result = Limber.Rig.ShaderProbe.Run(args, ObjectTable, _shaders);
                    // (what the test changed or put back is what's saved: a reload must not bring back a test's looks)
                    SaveConfig();
                    return result;
                };
                Limber.Gpu.ResearchConsole.Clip = args =>
                {
                    var timeline = _timeline;
                    if (timeline == null)
                        return "  no timeline";
                    string what = args.Length > 0 ? args[0].ToLowerInvariant() : "";
                    var all = _config.Ik.Timelines ??= new();
                    switch (what)
                    {
                        case "bones":
                        {
                            // (clip bones [#INDEX] [NAMES]: another character's, e.g. #201 for an added actor)
                            var whoArgs = args.Skip(1).ToList();
                            int whoIndex = 0;
                            if (whoArgs.Count > 0 && whoArgs[0].StartsWith('#') && int.TryParse(whoArgs[0][1..], out int wi))
                            {
                                whoIndex = wi;
                                whoArgs.RemoveAt(0);
                            }
                            var me = ObjectTable[whoIndex];
                            if (me == null)
                                return $"  nobody at #{whoIndex}";
                            if (!ActorSkeleton.TryGet(me.Address, me.ObjectIndex, clipCache, out var sk))
                                return $"  no skeleton for {me.Name} (#{me.ObjectIndex}; drawn yet?)";
                            var sb = new System.Text.StringBuilder($"  {me.Name}: bones relative to the root (cm; turn x y z w)\n");
                            foreach (string name in whoArgs.Count > 0 ? whoArgs.ToArray() : new[] { "j_te_l", "j_te_r", "j_ude_b_l", "j_ude_b_r", "j_naka_a_l", "j_naka_a_r", "j_oya_a_l", "j_ko_a_l", "j_mune_l", "j_mune_r", "j_sebo_c", "j_kubi" })
                            {
                                int bone = sk.Info.IndexOf(name);
                                if (bone < 0)
                                {
                                    sb.Append($"    {name}: none\n");
                                    continue;
                                }
                                var f = sk.GetModelFrame(bone);
                                sb.Append(System.FormattableString.Invariant($"    {name}: {f.Position.X * 100f:0.0} {f.Position.Y * 100f:0.0} {f.Position.Z * 100f:0.0}; {f.Rotation.X:0.0000} {f.Rotation.Y:0.0000} {f.Rotation.Z:0.0000} {f.Rotation.W:0.0000}\n"));
                            }
                            return sb.ToString().TrimEnd();
                        }
                        case "load":
                        {
                            if (args.Length < 2)
                                return "  clip load FILE";
                            string path = System.IO.Path.Combine(Limber.Gpu.ResearchConsole.Folder, System.IO.Path.GetFileName(args[1]));
                            var clip = Newtonsoft.Json.JsonConvert.DeserializeObject<TimelineClip>(System.IO.File.ReadAllText(path));
                            if (clip == null)
                                return "  nothing in the file";
                            var me = ObjectTable[0];
                            foreach (var track in clip.Tracks)
                                if (track.Character is "" or "@me" && me != null)
                                    track.Character = me.Name.TextValue;
                            int at = all.FindIndex(c => c.Name == clip.Name);
                            if (at >= 0)
                                all[at] = clip;
                            else
                            {
                                all.Add(clip);
                                at = all.Count - 1;
                            }
                            timeline.Stop();
                            _config.Ik.TimelineIndex = at;
                            // (a hand that's keyed holds the turn it's keyed with: its goal's "lock rotation" is on)
                            // (any character it names: the player, or an added actor such as "Limber Two")
                            lock (_rigs.Sync)
                                foreach (var track in clip.Tracks)
                                    if (track.Kind == "ik" && ObjectTable.FirstOrDefault(o => o != null && o.Name.TextValue == track.Character) is { } who)
                                        _rigs.GetOrCreateRig(who.Address, who.ObjectIndex, track.Character).GetOrAdd(track.Target).LockRotation = true;
                            timeline.Refresh();
                            SaveConfig();
                            return $"  \"{clip.Name}\": {clip.Tracks.Count} tracks, {clip.Length:0.00} s (clip {at + 1} of {all.Count}; saved)";
                        }
                        case "play":
                            timeline.Play();
                            return $"  playing \"{timeline.Clip?.Name}\"";
                        case "stop":
                            timeline.Stop();
                            return "  stopped";
                        case "release":
                        {
                            // (the clip's hands and feet let go: the goals it keyed are turned off, so the character is as the game poses it again)
                            timeline.Stop();
                            var me = ObjectTable[0];
                            int freed = 0;
                            if (me != null && timeline.Clip is { } current)
                                lock (_rigs.Sync)
                                    foreach (var track in current.Tracks)
                                        if (track.Kind == "ik" && _rigs.GetRig(me.Address)?.Find(track.Target) is { } goal)
                                        {
                                            goal.Enabled = false;
                                            freed++;
                                        }
                            return $"  stopped, {freed} goal(s) let go";
                        }
                        case "seek":
                            timeline.Pause();
                            timeline.Seek(args.Length > 1 ? float.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture) : 0f);
                            return $"  at {timeline.Time:0.00} s";
                        case "remove":
                        {
                            int at = args.Length > 1 ? all.FindIndex(c => c.Name == string.Join(' ', args.Skip(1))) : -1;
                            if (at < 0)
                                return "  no such clip";
                            timeline.Stop();
                            all.RemoveAt(at);
                            _config.Ik.TimelineIndex = Math.Clamp(_config.Ik.TimelineIndex, 0, Math.Max(all.Count - 1, 0));
                            return "  removed";
                        }
                        default:
                            return "  clips: " + string.Join(", ", all.Select((c, i) => $"{(i == _config.Ik.TimelineIndex ? "*" : "")}{c.Name} ({c.Tracks.Count} tracks, {c.Length:0.0} s)"))
                                + $"; {(timeline.Playing ? "playing" : "stopped")} at {timeline.Time:0.00} s\n  clip bones [NAMES] | load FILE | play | stop | release | seek T | remove NAME";
                    }
                };
            }
            var limberAnimations = _mainWindow.LimberAnimationsTab!;
            _timeline.LimberAnimationOn = (n, k) => limberAnimations.IsOn(n, k);
            _timeline.SetLimberAnimation = (n, k, on, address, index) => limberAnimations.SetOn(n, k, on, new ActorRef(address, index, n));
            _mainWindow.TimelineTab = new TimelineTab(_selection, _config.Ik, _timeline);
            _mainWindow.AppearanceTab = new AppearanceTab(_selection, _config.Ik);
            _mainWindow.SkyTab = new SkyTab();
            _mainWindow.CameraTab = new CameraTab(_config.Ik) { CharacterYaw = () => _selection.Actor.IsSet && ObjectTable[_selection.Actor.ObjectIndex] is { } o ? (float?)o.Rotation : null };
            _mainWindow.VoiceTab = new VoiceTab(_selection);
            _mainWindow.GlobalPresetsTab = new GlobalPresetsTab(_selection, _config.Ik, _globalPresets!);
            _followers = new Limber.Rig.Followers(_spawner, _config.Ik);
            _mainWindow.EntitiesTab = new EntitiesTab(_selection, _config.Ik, _spawner, _followers);
            _mainWindow.BodySwapTab = new BodySwapTab(_selection, _actors);
            _mainWindow.ExtrasTab = new ExtrasTab(_selection, _ragdoll, _config.Ik) { Entities = _mainWindow.EntitiesTab, Backdrop = _backdrop, Dataset = _dataset, DatasetShown = () => _config.ShowDatasetCapture };
            limberTab.SyncLink = _koi;
            _windows.AddWindow(_mainWindow);
            foreach(var pageWindow in _mainWindow.PageWindows())
                _windows.AddWindow(pageWindow);
            _windows.AddWindow(syncHelp);
            _windows.AddWindow(new ActorListWindow(_selection, _config.Ik, _spawner));
            var physicsHelp = new BodyPhysicsHelpWindow();
            _windows.AddWindow(physicsHelp);
            limberTab.ShowPhysicsHelp = () => physicsHelp.IsOpen = true;
            _windows.AddWindow(new SyncPromptWindow(_koi));
            if(!_config.HasShownWindow)
            {
                _mainWindow.IsOpen = true;
                _config.HasShownWindow = true;
                SaveConfig();
            }

            bool registered = CommandManager.AddHandler(Command, new CommandInfo(OnCommand)
            {
                HelpMessage = "Open Limber. '/limber1 on' / '/limber1 off' turn the whole plugin on or off; '/limber1 close' closes the window; '/limber1 undo' / '/limber1 redo'; '/limber1 reset' puts moved / scaled characters back.",
            });
            CommandManager.AddHandler(KoiCommand, new CommandInfo(OnKoiCommand)
            {
                HelpMessage = "Koikatsu link: '/koilink on' / '/koilink off' start or stop all links; '/koilink pause' pauses or resumes Koikatsu's animation.",
            });
            // A short alias too (also a way in if another plugin has taken /limber1).
            bool shortRegistered = CommandManager.AddHandler(ShortCommand, new CommandInfo(OnCommand) { HelpMessage = "Same as /limber1.", ShowInHelp = false });
            Log.Information($"Limber: commands registered: /limber1 {registered}, /lmb {shortRegistered}");
            if(!registered)
            {
                Log.Warning("Limber: /limber1 is already used by another plugin; use /lmb instead.");
                ChatGui.PrintError("Limber: another plugin already uses /limber1. Use /lmb to open Limber.");
            }

            // Dalamud hides plugin windows in GPose, in cutscenes and whenever the game UI is hidden. Limber is a
            // GPose tool, so keep its window and handles visible in all of them (the window still only opens when
            // you open it; "Hide handles when the game UI is hidden" is in the Limber tab's settings).
            PluginInterface.UiBuilder.DisableGposeUiHide = true;
            PluginInterface.UiBuilder.DisableUserUiHide = true;
            PluginInterface.UiBuilder.DisableAutomaticUiHide = true;

            PluginInterface.UiBuilder.Draw += OnDraw;
            PluginInterface.UiBuilder.OpenMainUi += ToggleWindow;
            PluginInterface.UiBuilder.OpenConfigUi += ToggleWindow;
        }
        catch
        {
            // Dalamud won't call Dispose if loading fails, so undo whatever was already set up.
            PluginInterface.UiBuilder.Draw -= OnDraw;
            PluginInterface.UiBuilder.OpenMainUi -= ToggleWindow;
            PluginInterface.UiBuilder.OpenConfigUi -= ToggleWindow;
            CommandManager.RemoveHandler(Command);
            CommandManager.RemoveHandler(KoiCommand);
            CommandManager.RemoveHandler(ShortCommand);
            _hook.Dispose();
            Framework.Update -= OnFrameworkUpdate;
            _video?.Dispose();
            _live?.Dispose();
            _mainWindow?.DisposeTabs();
            _windows.RemoveAllWindows();
            _rigs?.Dispose();
            _koi?.Dispose();
            throw;
        }
    }

    // The stomach bulge: who has one on (their settings, for the live rig), and for those following, the partner's
    // penis tip (another character's, the nearest one near their pelvis).
    private void UpdateBulges(bool here)
    {
        var all = _config.Ik.Bulges;
        if(!here || !_config.PluginEnabled || all == null || all.Count == 0 || !_config.Ik.LiveRig)
        {
            Limber.Rig.Bulge.Wanted.Clear();
            Limber.Rig.Bulge.Tips.Clear();
            Limber.Rig.Bulge.BreastPush.Clear();
            return;
        }
        var seen = new HashSet<nint>();
        List<nint>? want = null;
        foreach(var obj in ObjectTable)
        {
            if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                continue;
            var name = obj.Name.TextValue;
            if(name.Length == 0 || !all.TryGetValue(name, out var s) || !s.Enabled)
                continue;
            Limber.Rig.Bulge.Wanted[obj.Address] = s.Copy();
            seen.Add(obj.Address);
            if(s.Follow)
                (want ??= new()).Add(obj.Address);
        }
        foreach(var key in Limber.Rig.Bulge.Wanted.Keys)
            if(!seen.Contains(key))
                Limber.Rig.Bulge.Wanted.TryRemove(key, out _);
        // The tips: every character with penis bones, then the nearest to each follower's pelvis.
        var tipsSeen = new HashSet<nint>();
        if(want != null)
        {
            var tips = new List<(nint Address, System.Numerics.Vector3 Tip, System.Numerics.Vector3 Back)>();
            foreach(var obj in ObjectTable)
            {
                if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                    continue;
                if(!Limber.Core.ActorSkeleton.TryGet(obj.Address, obj.ObjectIndex, _bulgeCache, out var sk))
                    continue;
                System.Numerics.Vector3? tip = null, back = null;
                foreach(var bone in Limber.Rig.DynamicBoneService.PenisBones)
                    if(sk.TryGetDrawnWorldFrame(bone, _bulgeCache, out var f) && Limber.Core.MathUtil.IsFinite(f.Position))
                    {
                        back = tip ?? f.Position;
                        tip = f.Position;
                    }
                if(tip is { } t)
                    tips.Add((obj.Address, t, back ?? t));
            }
            for(int k = 0; k < want.Count; k++)
            {
                var address = want[k];
                var objNow = ObjectTable.FirstOrDefault(o => o.Address == address);
                if(objNow == null || !Limber.Core.ActorSkeleton.TryGet(address, objNow.ObjectIndex, _bulgeCache, out var me)
                   || !me.TryGetDrawnWorldFrame("j_kosi", _bulgeCache, out var pelvis))
                    continue;
                float best = 0.7f * MathF.Max(me.RootScale.Y, 0.3f);
                (System.Numerics.Vector3, System.Numerics.Vector3)? found = null;
                foreach(var (other, tip, back) in tips)
                {
                    if(other == address)
                        continue;
                    float d = System.Numerics.Vector3.Distance(tip, pelvis.Position);
                    if(d < best)
                    {
                        best = d;
                        found = (tip, back);
                    }
                }
                if(found is { } f2)
                {
                    Limber.Rig.Bulge.Tips[address] = f2;
                    tipsSeen.Add(address);
                }
            }
        }
        foreach(var key in Limber.Rig.Bulge.Tips.Keys)
            if(!tipsSeen.Contains(key))
                Limber.Rig.Bulge.Tips.TryRemove(key, out _);
    }

    private readonly Limber.Core.SkeletonInfoCache _bulgeCache = new();

    // The live rig: the chosen character (soft bodies and detail sliders), and up to three more with detail sliders set.
    // World scale with "other characters too": everyone but the player (and, in GPose, the player's GPose copy) is
    // moved and sized with the world, through the Move character machinery.
    private bool _worldScaleCharacters;

    private void UpdateWorldScaleCharacters()
    {
        float k = Limber.Gpu.WorldScale.Characters ? Limber.Gpu.WorldScale.Current : 1f;
        bool on = MathF.Abs(k - 1f) > 1e-3f;
        if(!on && !_worldScaleCharacters)
            return;
        _worldScaleCharacters = on;
        var pivot = Limber.Gpu.WorldScale.Pivot;
        bool gpose = ClientState.IsGPosing;
        foreach(var obj in ObjectTable)
        {
            if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                continue;
            bool self = obj.ObjectIndex == 0 || (gpose && obj.ObjectIndex == 201);
            _actors.SetWorldScale(obj.Address, obj.ObjectIndex, on && !self ? k : 1f, pivot);
        }
    }

    private void UpdateLiveRigTargets(bool here)
    {
        if(!here || !_config.Ik.LiveRig)
        {
            if(Limber.Gpu.LiveRig.Wanted.Length > 0)
                Limber.Gpu.LiveRig.Wanted = [];
            return;
        }
        // (a grown belly needs the belly's box too, physics on or not; so does a stomach bulge)
        bool physics = _config.Ik.BodyPhysicsOn || _expansion.AnyBelly || Limber.Rig.Bulge.AnyOn;
        bool preview = _config.Ik.BodyShapePreview && _config.Ik.BodyShapeOn;
        var shapes = _config.Ik.BodyShapes;
        var builtAll = _config.Ik.BodyShapeBuilt;
        static bool Sculpts(Dictionary<string, float>? values)
            => values != null && values.Any(kv => kv.Value != 0f && Limber.BodyShape.BodySliders.ByKey.TryGetValue(kv.Key, out var s) && s.Morphs.Length > 0);
        var list = new List<Limber.Gpu.LiveRig.Want>();
        nint main = _selection.Actor.IsSet ? _selection.Actor.Address : 0;
        // Separate wobbles: the nearest few others with soft bodies get the live rig too (each its own copy of what it wears).
        var alsoPhysics = new HashSet<nint>();
        if(physics && _config.Ik.LiveRigSeparate)
            foreach(var (address, _) in _softBody.Candidates)
                if(address != main && alsoPhysics.Count < 3)
                    alsoPhysics.Add(address);
        foreach(var obj in ObjectTable)
        {
            if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                continue;
            bool isMain = obj.Address == main;
            var name = obj.Name.TextValue;
            Dictionary<string, float>? values = null, built = null;
            if(preview)
                shapes?.TryGetValue(name, out values);
            builtAll?.TryGetValue(name, out built);
            // (Characters affected: one not ticked for body shape has only what's built; for physics, none)
            if(values != null && !Limber.UI.CharacterFilter.Allows(_config.Ik.BodyShapeOnlyTicked, _config.Ik.BodyShapeCharacters, name))
                values = built != null ? new Dictionary<string, float>(built) : null;
            bool physicsHere = physics && Limber.UI.CharacterFilter.Allows(_config.Ik.PhysicsOnlyTicked, _config.Ik.PhysicsCharacters, name);
            // (Body shape off or not previewing: what's built stays as it is, nothing sculpted live)
            bool sculpt = preview && (Sculpts(values) || Sculpts(built));
            if(!preview)
                values = built;
            bool otherPhysics = alsoPhysics.Contains(obj.Address);
            bool bulge = Limber.Rig.Bulge.Wanted.ContainsKey(obj.Address);
            if(bulge)
            {
                physicsHere = true;
                otherPhysics = true;
            }
            if(!isMain && !otherPhysics && (!sculpt || list.Count(w => !w.Main) >= 3))
                continue;
            // (the chosen character keeps it while a detail slider is there at all, even at 0: dragging it back up needs
            // no new plan)
            bool detailKeys = preview && values != null && values.Keys.Any(k => Limber.BodyShape.BodySliders.ByKey.TryGetValue(k, out var ds) && ds.Morphs.Length > 0);
            if(isMain && !physicsHere && !sculpt && !detailKeys)
                continue;
            if(!Limber.Koi.Safety.AdultAllowed(obj.Address))
                continue;
            list.Add(new Limber.Gpu.LiveRig.Want(obj.Address, obj.ObjectIndex, isMain, physicsHere && (isMain || otherPhysics),
                values != null ? new Dictionary<string, float>(values) : null, built != null ? new Dictionary<string, float>(built) : null));
        }
        Limber.Gpu.LiveRig.Wanted = list.ToArray();
    }

    // The Body Shape tab's live preview: every character on screen that has slider values (or a built shape).
    private void UpdateBodyShapeTargets(bool here)
    {
        var shapes = _config.Ik.BodyShapes;
        var builtAll = _config.Ik.BodyShapeBuilt;
        var bonesAll = _config.Ik.BoneScales;
        if(!here || ((shapes == null || shapes.Count == 0) && (builtAll == null || builtAll.Count == 0) && (bonesAll == null || bonesAll.Count == 0)))
        {
            if(_bodyShape.Targets.Length > 0)
                _bodyShape.Targets = [];
            return;
        }
        // (Body shape off: only what's built into the models, nothing live on top)
        bool preview = _config.Ik.BodyShapePreview && _config.Ik.BodyShapeOn;
        var list = new List<Limber.BodyShape.BodyShapeLive.Target>();
        foreach(var obj in ObjectTable)
        {
            if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                continue;
            var name = obj.Name.TextValue;
            Dictionary<string, float>? values = null, built = null;
            Dictionary<string, Limber.BodyShape.BoneScaleEntry>? bones = null;
            shapes?.TryGetValue(name, out values);
            builtAll?.TryGetValue(name, out built);
            bonesAll?.TryGetValue(name, out bones);
            // (not ticked under Characters affected: only what's built into the models, nothing live on top; still
            // listed, so a shape that was on is taken off)
            if(values != null && !Limber.UI.CharacterFilter.Allows(_config.Ik.BodyShapeOnlyTicked, _config.Ik.BodyShapeCharacters, name))
                values = built ?? new Dictionary<string, float>();
            // (kept on with no values too, so a shape just set back to 0 is taken off a paused pose)
            if(values == null && built == null && bones == null)
                continue;
            // (copies: the bone update reads them while the tab may be changing them)
            var live = preview ? new Dictionary<string, float>(values ?? new()) : new Dictionary<string, float>(built ?? new());
            Dictionary<string, Limber.BodyShape.BoneScaleEntry>? boneCopy = null;
            if(bones != null)
                lock(bones)
                    boneCopy = bones.ToDictionary(kv => kv.Key, kv => kv.Value.Copy());
            list.Add(new(obj.Address, obj.ObjectIndex, live, built != null ? new Dictionary<string, float>(built) : null, boneCopy));
        }
        _bodyShape.Targets = list.ToArray();
    }

    // ---- Added actors kept through a reload of Limber: written as Limber unloads (name, look, place, turn, its own
    // collection), put back when it's loaded again in the same zone within 10 minutes (and in GPose if they were).
    private sealed class KeptActor
    {
        public string Name { get; set; } = "";
        public Limber.Rig.AppearanceData? Look { get; set; }
        public float X { get; set; } = float.NaN;
        public float Y { get; set; }
        public float Z { get; set; }
        public float Rotation { get; set; }
        public Guid? Collection { get; set; }
        public string CollectionName { get; set; } = "";
        // (the scene too: the animation it was playing, Move character's offset, and Oral on it)
        public ushort Anim { get; set; }
        public bool AnimFrozen { get; set; }
        public float[]? Move { get; set; }      // move xyz, turn xyz, scale, facing (1/0)
        public bool OralGiver { get; set; }
        public bool OralReceiver { get; set; }
    }
    private sealed class KeptActors
    {
        public DateTime At { get; set; }
        public uint Zone { get; set; }
        public bool GPose { get; set; }
        public System.Collections.Generic.List<KeptActor> Actors { get; set; } = new();
    }
    // ---- IK poses (held, pinned and attached bones) kept through a plugin reload, by character name
    // (FK poses are kept in the settings already; added actors come back by name, so their poses are found by name too)

    private sealed class KeptRig
    {
        public string Name { get; set; } = "";
        public int Index { get; set; }
        public System.Collections.Generic.List<Limber.Rig.SavedGoal> Goals { get; set; } = new();
        /// <summary>Per goal: the parent character's name for attached goals (found again by name).</summary>
        public System.Collections.Generic.List<string> Parents { get; set; } = new();
    }
    private sealed class KeptPoses
    {
        public DateTime At { get; set; }
        public System.Collections.Generic.List<KeptRig> Rigs { get; set; } = new();
    }
    // Characters the camera is right up against don't fade out, and characters out of view stay drawn (their pose,
    // physics and effects keep going, and they're there the moment the camera turns back). Only characters that are
    // meant to be seen (nothing hidden on purpose).
    private const int CameraTooClose = 0x8;

    private unsafe void KeepCharactersDrawn()
    {
        if(!_config.KeepCharactersDrawn || !_config.PluginEnabled)
            return;
        foreach(var o in ObjectTable)
        {
            if(o is not Dalamud.Game.ClientState.Objects.Types.ICharacter || o.Address == 0)
                continue;
            var c = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)o.Address;
            if(c->GameObject.DrawObject == null || Limber.Rig.ActorVisibility.IsHidden(o.Address))
                continue;
            // (the game hides a character the camera is inside or right up against with render flag 0x8; anything else
            // set means it's hidden on purpose)
            int flags = *(int*)&c->GameObject.RenderFlags;
            if((flags & ~CameraTooClose) != 0)
                continue;
            if((flags & CameraTooClose) != 0)
                *(int*)&c->GameObject.RenderFlags = flags & ~CameraTooClose;
            if(c->Alpha < 1f)
                c->Alpha = 1f;
            if(!c->GameObject.DrawObject->IsVisible)
                c->GameObject.DrawObject->IsVisible = true;
        }
    }

    private static string KeptPosesPath => System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "poses-on-reload.json");
    private int _posesStage;              // 0: not looked yet, 1: waiting for the characters, 2: done
    private KeptPoses? _posesToRestore;
    private DateTime _posesWaitUntil;

    private void SavePosesForReload()
    {
        var kept = new KeptPoses { At = DateTime.UtcNow };
        lock(_rigs.Sync)
        {
            foreach(var rig in _rigs.Rigs)
            {
                // (Oral's own goals aren't the user's pose: it takes hold again when it starts)
                var own = _oral.OwnGoals(rig.Address);
                var k = new KeptRig { Name = rig.Name, Index = rig.ObjectIndex };
                foreach(var g in rig.Goals)
                {
                    if(own.Contains(g.Bone))
                        continue;
                    if(Limber.Rig.SavedGoal.From(g, 0, 0) is not { } s)
                        continue;
                    s.ParentWho = -1;
                    k.Goals.Add(s);
                    k.Parents.Add(g.Space == Limber.Rig.GoalSpace.Attached ? g.ParentActorName ?? "" : "");
                }
                if(k.Goals.Count > 0 && k.Name.Length > 0)
                    kept.Rigs.Add(k);
            }
        }
        if(kept.Rigs.Count > 0)
            System.IO.File.WriteAllText(KeptPosesPath, Newtonsoft.Json.JsonConvert.SerializeObject(kept, Newtonsoft.Json.Formatting.Indented));
    }

    private Dalamud.Game.ClientState.Objects.Types.IGameObject? FindByName(string name, int hint)
    {
        var o = hint >= 0 && hint < ObjectTable.Length ? ObjectTable[hint] : null;
        if(o != null && o.Name.TextValue == name)
            return o;
        foreach(var c in ObjectTable)
            if(c is Dalamud.Game.ClientState.Objects.Types.ICharacter && c.Name.TextValue == name)
                return c;
        return null;
    }

    private unsafe void RestorePosesAfterReload()
    {
        if(_posesStage == 2)
            return;
        if(_posesStage == 0)
        {
            _posesStage = 2;
            if(!System.IO.File.Exists(KeptPosesPath))
                return;
            var kept = Newtonsoft.Json.JsonConvert.DeserializeObject<KeptPoses>(System.IO.File.ReadAllText(KeptPosesPath));
            // (kept as the last one, in case it's wanted again)
            System.IO.File.Copy(KeptPosesPath, KeptPosesPath + ".last", true);
            System.IO.File.Delete(KeptPosesPath);
            if(kept == null || kept.Rigs.Count == 0 || DateTime.UtcNow - kept.At > TimeSpan.FromMinutes(10))
                return;
            _posesToRestore = kept;
            _posesWaitUntil = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            _posesStage = 1;
        }
        var wait = _posesToRestore!;
        // Everyone back first (added actors are spawned again a moment after the reload), at most half a minute.
        bool all = wait.Rigs.All(r => FindByName(r.Name, r.Index) is { } o && o.Address != 0
            && ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address)->DrawObject != null
            && r.Parents.All(p => p.Length == 0 || FindByName(p, -1) != null));
        if(!all && DateTime.UtcNow < _posesWaitUntil)
            return;
        int put = 0;
        lock(_rigs.Sync)
        {
            foreach(var r in wait.Rigs)
            {
                if(FindByName(r.Name, r.Index) is not { } who)
                    continue;
                var rig = _rigs.GetOrCreateRig(who.Address, who.ObjectIndex, r.Name);
                for(int i = 0; i < r.Goals.Count; i++)
                {
                    string parentName = i < r.Parents.Count ? r.Parents[i] : "";
                    var g = r.Goals[i].ToGoal(_ =>
                        parentName.Length > 0 && FindByName(parentName, -1) is { } p ? (p.Address, p.ObjectIndex, parentName) : null);
                    rig.Remove(g.Bone);
                    rig.Goals.Add(g);
                }
                put++;
            }
        }
        Log.Information($"Limber: the poses of {put} character(s) put back after the reload");
        _posesToRestore = null;
        _posesStage = 2;
    }

    private static string KeptActorsPath => System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName, "actors-on-reload.json");
    private readonly System.Collections.Generic.List<(ushort Index, KeptActor Actor, int Frames)> _sceneLater = new();
    private int _restoreStage;                       // 0: not looked yet, 1: waiting to put them back, 2: done
    private KeptActors? _toRestore;
    private readonly System.Collections.Generic.List<(ushort Index, string Name, Guid Id, int Frames, int Tries)> _collectionLater = new();

    private void SaveActorsForReload()
    {
        var kept = new KeptActors { At = DateTime.UtcNow, Zone = ClientState.TerritoryType, GPose = ClientState.IsGPosing };
        foreach(var index in _spawner.Made)
        {
            var o = ObjectTable[index];
            if(o == null)
                continue;
            var look = Limber.Rig.Appearance.Read(o.Address, index);
            if(look == null)
                continue;
            Guid? collection = null;
            if(_spawner.HasOwnIdentity(index))
                try
                {
                    var r = PluginInterface.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
                    if(r.Item2)
                        collection = r.Item3.Item1;
                }
                catch { }
            var ka = new KeptActor { Name = o.Name.TextValue, Look = look, X = o.Position.X, Y = o.Position.Y, Z = o.Position.Z, Rotation = o.Rotation, Collection = collection };
            ka.Anim = Limber.Rig.Animations.PlayedId(o.Address);
            ka.AnimFrozen = Limber.Rig.Animations.IsPaused(o.Address);
            lock(_actors.Sync)
                if(_actors.Get(o.Address) is { } off && !off.IsIdentity)
                    ka.Move = [off.Move.X, off.Move.Y, off.Move.Z, off.Turn.X, off.Turn.Y, off.Turn.Z, off.Scale, off.Facing ? 1f : 0f];
            var os = _config.Ik.Oral;
            if(os != null && os.Enabled)
            {
                ka.OralGiver = os.Giver == ka.Name;
                ka.OralReceiver = os.Receiver == ka.Name;
            }
            kept.Actors.Add(ka);
        }
        if(kept.Actors.Count > 0)
            System.IO.File.WriteAllText(KeptActorsPath, Newtonsoft.Json.JsonConvert.SerializeObject(kept, Newtonsoft.Json.Formatting.Indented));
    }

    private void RestoreActorsAfterReload()
    {
        if(_restoreStage == 0)
        {
            _restoreStage = 2;
            try
            {
                if(System.IO.File.Exists(KeptActorsPath))
                {
                    var kept = Newtonsoft.Json.JsonConvert.DeserializeObject<KeptActors>(System.IO.File.ReadAllText(KeptActorsPath));
                    System.IO.File.Delete(KeptActorsPath);
                    if(kept != null && kept.Actors.Count > 0 && DateTime.UtcNow - kept.At < TimeSpan.FromMinutes(10))
                    {
                        _toRestore = kept;
                        _restoreStage = 1;
                    }
                }
            }
            catch(Exception e)
            {
                Log.Debug(e, "Limber: actors kept through the reload");
            }
        }
        if(_restoreStage == 1 && _toRestore != null)
        {
            var me = ObjectTable.LocalPlayer;
            if(me == null)
                return;
            if((_toRestore.Zone != 0 && ClientState.TerritoryType != _toRestore.Zone) || (_toRestore.GPose && !ClientState.IsGPosing) || !_spawner.CanAdd)
            {
                _restoreStage = 2;
                return;
            }
            System.Collections.Generic.Dictionary<Guid, string>? collections = null;
            foreach(var a in _toRestore.Actors)
            {
                if(a.Look == null)
                    continue;
                int index = _spawner.SpawnRestored(me, a.Look, a.Name, new System.Numerics.Vector3(a.X, a.Y, a.Z), a.Rotation);
                if(index < 0)
                {
                    Log.Information($"Limber: couldn't put {a.Name} back: {_spawner.LastError}");
                    continue;
                }
                Guid? id = a.Collection;
                if(id == null && a.CollectionName.Length > 0)
                {
                    try { collections ??= PluginInterface.GetIpcSubscriber<System.Collections.Generic.Dictionary<Guid, string>>("Penumbra.GetCollections.V5").InvokeFunc(); } catch { }
                    var hit = collections?.FirstOrDefault(c => c.Value.Equals(a.CollectionName, StringComparison.OrdinalIgnoreCase)).Key;
                    if(hit is { } g && g != Guid.Empty)
                        id = g;
                }
                var name = ObjectTable[index]?.Name.TextValue ?? a.Name;
                if(id != null)
                    _collectionLater.Add(((ushort)index, name, id.Value, 30, 0));
                _sceneLater.Add(((ushort)index, a, 45));
                Log.Information($"Limber: {name} put back after the reload (#{index})");
            }
            _toRestore = null;
            _restoreStage = 2;
        }
        // (the scene once they're drawn: placed exactly, their animation, Move character, Oral)
        for(int i = _sceneLater.Count - 1; i >= 0; i--)
        {
            var (index, a, frames) = _sceneLater[i];
            if(frames > 0)
            {
                _sceneLater[i] = (index, a, frames - 1);
                continue;
            }
            _sceneLater.RemoveAt(i);
            var o = ObjectTable[index];
            if(o == null)
                continue;
            if(!float.IsNaN(a.X))
                _spawner.Place(index, new System.Numerics.Vector3(a.X, a.Y, a.Z), a.Rotation);
            if(a.Anim != 0)
                Limber.Rig.Animations.PlayFrom(o.Address, index, a.Anim, a.AnimFrozen, 1f);
            if(a.Move is { Length: >= 8 } m)
                lock(_actors.Sync)
                {
                    var off = _actors.GetOrAdd(o.Address, index);
                    off.Move = new System.Numerics.Vector3(m[0], m[1], m[2]);
                    off.Turn = new System.Numerics.Vector3(m[3], m[4], m[5]);
                    off.Scale = m[6];
                    off.Facing = m[7] > 0.5f;
                }
            var os = _config.Ik.Oral ??= new Limber.Rig.OralSettings();
            if(a.OralGiver)
            {
                os.Giver = o.Name.TextValue;
                os.GiverIndex = index;
            }
            if(a.OralReceiver)
            {
                os.Receiver = o.Name.TextValue;
                os.ReceiverIndex = index;
            }
            if(a.OralGiver || a.OralReceiver)
                os.Enabled = true;
        }
        // (their collections once they're drawn)
        for(int i = _collectionLater.Count - 1; i >= 0; i--)
        {
            var c = _collectionLater[i];
            if(--c.Frames > 0)
            {
                _collectionLater[i] = c;
                continue;
            }
            _collectionLater.RemoveAt(i);
            var o = ObjectTable[c.Index];
            if(o == null || _mainWindow.AppearanceTab == null || !_spawner.Made.Contains(c.Index))
            {
                if(c.Tries < 5)
                    _collectionLater.Add((c.Index, c.Name, c.Id, 60, c.Tries + 1));
                continue;
            }
            _mainWindow.AppearanceTab.SetCollectionForTest(new Limber.UI.ActorRef(o.Address, c.Index, c.Name), c.Id);
        }
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            var perf = new Limber.Core.Perf.Clock("framework");
            lock(FaceDriver.PresetLock)
                _config.SaveIfDue();
            Limber.Rig.Animations.Tick();
            Limber.Rig.ActorVisibility.Update();
            Limber.Rig.BodySwap.Tick();
            _props.ApplyResults();
            perf.Mark("prop results");
            _actors.CheckPriorityHook();
            perf.Mark("actor hook check");
            _spawner.Update();
            RestoreActorsAfterReload();
            try { RestorePosesAfterReload(); } catch(Exception e) { Log.Debug(e, "Limber: poses kept through the reload"); _posesStage = 2; }
            try { _measure.Update(ObjectTable, _config.Ik.Measures); } catch(Exception e) { Log.Debug(e, "Limber: measure"); }
            // (own model copies for added actors that share a model with someone: looked at twice a second)
            if(++_ownModelsTick % 30 == 0)
                try
                {
                    bool wantOwn = _config.PluginEnabled && _config.Ik.OwnModelCopies && _config.Ik.BodyPhysicsOn && _config.Ik.LiveRig;
                    var withPhysics = new List<Dalamud.Game.ClientState.Objects.Types.IGameObject>();
                    if(wantOwn)
                        foreach(var (address, index) in _softBody.Candidates)
                            if(ObjectTable[index] is { } po && po.Address == address && withPhysics.Count < 6)
                                withPhysics.Add(po);
                    // (not a body-swapped actor: the swap refits its models to the other race's skeleton, and its own copies came out on the wrong bones)
                    var ownFor = _spawner.Made.Where(i => ObjectTable[i] is not { } so || !(Limber.Rig.BodySwap.IsSwapped(so.Address) || Limber.Rig.BodySwap.IsBodySwapped(so.Address) || Limber.Rig.BodySwap.Reswapping(so.Address))).ToList();
                    withPhysics.RemoveAll(o => Limber.Rig.BodySwap.IsSwapped(o.Address) || Limber.Rig.BodySwap.IsBodySwapped(o.Address) || Limber.Rig.BodySwap.Reswapping(o.Address));
                    Limber.Rig.OwnModels.Update(wantOwn, ownFor, withPhysics, i => ObjectTable[i], LimberTab.ReadModelFile);
                }
                catch(Exception e)
                {
                    Log.Debug(e, "Limber: own models");
                }
            try
            {
                Limber.Rig.LobbyWalk.Update(_config.PluginEnabled && _config.Ik.LobbyWalk, _config.Ik.LobbyCameraFollow, ClientState.IsLoggedIn, KeyState,
                    _typing || LimberTab.CapturingHotkey, (float)framework.UpdateDelta.TotalSeconds, _config.Ik.LobbyWalkSpeed, _config.Ik.LobbyRunSpeed);
            }
            catch(Exception e)
            {
                Log.Debug(e, "Limber: walking on the character select screen");
            }
            _poseSync.Tick();
            _retarget.Update();
            _gamePhysics?.Refresh();
            try
            {
                _followers?.Update((float)Math.Min(framework.UpdateDelta.TotalSeconds, 0.1));
            }
            catch(Exception e)
            {
                Log.Debug(e, "Limber: followers");
            }
            Limber.Rig.Appearance.KeepThroughRedraws = _config.Ik.AppearanceKeep;
            Limber.Rig.Appearance.Tick();
            perf.Mark("spawner");
            bool here = _config.PluginEnabled && (ClientState.IsGPosing || _config.Ik.WorkOutsideGPose);
            if(here)
                _motions.Update(framework.UpdateDelta.TotalSeconds);
            perf.Mark("motions");
            _oral.Update(framework.UpdateDelta.TotalSeconds);
            if(_config.ShowFaceMorphsTab)
                _faceMorphs.Update(framework.UpdateDelta.TotalSeconds);
            perf.Mark("oral");
            // Placed housing props: only while Limber runs here (removed when you leave GPose or turn it off).
            _housing.Update(here);
            try
            {
                _backdrop.Update(here);
            }
            catch(Exception e)
            {
                Log.Debug(e, "Limber: backdrop");
            }
            perf.Mark("housing props");
            _effects.Update(here);
            _climax.Update(here && _config.PluginEnabled && _config.ShowClimaxTab);
            try
            {
                _skinEffects.Update(here, framework.UpdateDelta.TotalSeconds);
                _shaders.Update(here && _config.PluginEnabled);
                Limber.Rig.CameraRig.Update(here && _config.PluginEnabled, framework.UpdateDelta.TotalSeconds);
                Limber.Gpu.CollisionLab.Update();
                Limber.Gpu.WorldScale.Update();
                UpdateWorldScaleCharacters();
                _steam.Update(here && _config.PluginEnabled, framework.UpdateDelta.TotalSeconds);
                _engineLayer.Update(here && _config.ShowEngineLayerTab, framework.UpdateDelta.TotalSeconds, _selection.Actor.IsSet ? _selection.Actor.Address : 0);
            }
            catch(Exception e)
            {
                Log.Debug(e, "Limber: skin effects / engine layer");
            }
            // (the liquid drawn by the game: its carrier placed where the liquid is)
            var look = _config.Ik.ClimaxLook ??= new();
            bool liquid = here && _config.PluginEnabled && _climax.Centre != null;
            Limber.Gpu.GameLiquid.Tick(_housing, liquid || (_config.Ik.ClimaxEmitters?.Count ?? 0) > 0);
            Limber.Gpu.EffectRenderer.LiquidSource = _climax;
            Limber.Gpu.EffectRenderer.LiquidLook = () => _config.Ik.ClimaxLook;
            Limber.Gpu.EffectRenderer.LiquidTargets = here && _config.PluginEnabled && look.Drawer == 2 ? _climax.Bodies() : new();
            // (the carriers: the ones picked, else the biggest found, remembered; picked again when the way they're picked changes)
            if(look.GameCarriersPicked != Limber.Gpu.GameLiquid.PickVersion)
            {
                look.GameCarriers = new();
                look.GameCarriersPicked = Limber.Gpu.GameLiquid.PickVersion;
            }
            if(look.GameCarriers.Count == 0 && Limber.Gpu.GameLiquid.Candidates.Count > 0)
            {
                look.GameCarriers = Limber.Gpu.GameLiquid.Candidates.Take(Math.Clamp(look.GameCarrierCount, 1, 12)).Select(c => c.Path).ToList();
                SaveConfig();
            }
            if(liquid && look.GameCarriers.Count > 0 && look.Drawer == 0)
            {
                var tint = System.Numerics.Vector3.Lerp(look.Color, new System.Numerics.Vector3(0.95f, 0.86f, 0.45f), Math.Clamp(look.Yellow, 0f, 1f));
                Limber.Gpu.GameLiquid.SetColour(tint, look.GameGloss);
                Limber.Gpu.GameLiquid.SetMaterial(look.GameShineMap, look.GameRipples);
                Limber.Gpu.GameLiquid.Use(look.GameCarriers);
                Limber.Gpu.GameLiquid.Place(_climax.Centre!.Value);
            }
            else if(Limber.Gpu.GameLiquid.On)
                Limber.Gpu.GameLiquid.Use([]);
            perf.Mark("effects");
            _mainWindow?.LimberPosesTab?.TakeResults();
            _hideMounts.Update(here, _config.Ik.HideMounts,
                name => Limber.UI.CharacterFilter.Allows(_config.Ik.HideMountsOnlyTicked, _config.Ik.HideMountsCharacters, name));
            perf.Mark("hide mounts");
            _props.UpdateWorld();
            perf.Mark("devices");
            HandleUndoKeys();
            UpdateSoftBodyCandidates();
            perf.Mark("soft body candidates");
            UpdateBodyShapeTargets(here);
            perf.Mark("body shape targets");
            UpdateBulges(here);
            UpdateLiveRigTargets(here);
            perf.Mark("live rig targets");
        }
        catch (Exception e)
        {
            // (logged once in a while, with the part it happened after; Settings > Advanced lists it)
            StageGuard.For("framework", "Limber's frame update", canStop: false).Failed(e, "after " + Limber.Core.Perf.LastMark);
        }

        foreach (var update in new Action[] { _video.Update, _live.Update, _clipPlay.Update })
        {
            try
            {
                update();
            }
            catch (Exception e)
            {
                StageGuard.For("framework", "video motion", canStop: false).Failed(e);
            }
        }
    }

    // Save from any thread: the face presets in the config are also read inside the bone-update hook.
    private void SaveConfig()
    {
        lock(FaceDriver.PresetLock)
            _config.Save();
    }

    /// <summary>
    /// Loads Limber's settings. On the first run of this combined build, carries over the settings of an
    /// earlier separate KoiPoseLink install (links, face presets, sync relay) and of an earlier standalone
    /// Limber install (handle options), so nothing has to be set up again. Never fails: worst case, defaults.
    /// </summary>
    private static Configuration LoadConfig()
    {
        Configuration? config = null;
        try
        {
            config = PluginInterface.GetPluginConfig() as Configuration;
        }
        catch(Exception e)
        {
            Log.Warning(e, "Limber: couldn't read the settings file; starting with defaults.");
        }

        try
        {
            var file = PluginInterface.ConfigFile;

            // A standalone Limber kept its options at the top level of this same file (as an older Version).
            RigSettings? standaloneIk = null;
            if(config != null && config.Version < Configuration.CurrentVersion && file.Exists)
            {
                var json = JObject.Parse(File.ReadAllText(file.FullName));
                if(json["Ik"] == null && json["ShowHandles"] != null)
                {
                    StripTypeNames(json);
                    standaloneIk = json.ToObject<RigSettings>();
                }
            }

            // First run of the combined build: bring over the separate KoiPoseLink install's settings.
            if(config == null || standaloneIk != null)
            {
                var old = file.DirectoryName == null ? null : Path.Combine(file.DirectoryName, "KoiPoseLink.json");
                if(old != null && File.Exists(old))
                {
                    var json = JObject.Parse(File.ReadAllText(old));
                    StripTypeNames(json);
                    var koi = json.ToObject<Configuration>();
                    if(koi != null)
                    {
                        config = koi;
                        Log.Information("Limber: carried over your KoiPoseLink settings.");
                    }
                }
            }

            if(config != null && standaloneIk != null)
                config.Ik = standaloneIk;
        }
        catch(Exception e)
        {
            Log.Warning(e, "Limber: couldn't carry over older settings; using defaults for those.");
        }

        return config ?? new Configuration();
    }

    // Dalamud saves type names ("$type") into settings files; the old ones name classes that no longer exist.
    private static void StripTypeNames(JToken token)
    {
        if(token is JObject obj)
        {
            obj.Remove("$type");
            foreach(var property in obj.Properties())
                StripTypeNames(property.Value);
        }
        else if(token is JArray array)
        {
            foreach(var item in array)
                StripTypeNames(item);
        }
    }

    private void OnCommand(string command, string arguments)
    {
        Log.Information($"Limber: got {command} {arguments}".TrimEnd());
        switch(arguments.Trim().ToLowerInvariant())
        {
            case "on":
                _config.PluginEnabled = true;
                SaveConfig();
                ChatGui.Print("Limber is on.");
                break;
            case "off":
                _config.PluginEnabled = false;
                SaveConfig();
                ChatGui.Print("Limber is off.");
                break;
            case "close":
                _mainWindow.IsOpen = false;
                break;
            case "pause":
                _koi.SendAnimationCommand(Protocol.Wire.CmdToggle);
                break;
            case "undo":
                _rigs.Undo();
                break;
            case "redo":
                _rigs.Redo();
                break;
            case "reset":
                // Way back if a character was moved or scaled somewhere you can't reach it.
                _actors.ResetAll();
                ChatGui.Print("Limber: characters back where the game has them.");
                break;
            default:
                OpenWindow();
                Log.Information($"Limber: opening the window ({command})");
                if(!_saidOpen)
                {
                    // Once per session, so it's clear the command arrived (and the window should be up).
                    _saidOpen = true;
                    ChatGui.Print($"Limber: window opened ({command}).");
                }
                break;
        }
    }

    private bool _saidOpen;

    private void OnKoiCommand(string command, string arguments)
    {
        switch(arguments.Trim().ToLowerInvariant())
        {
            case "on":
                _config.Enabled = true;
                SaveConfig();
                ChatGui.Print("Koikatsu link on.");
                break;
            case "off":
                _config.Enabled = false;
                SaveConfig();
                ChatGui.Print("Koikatsu link off.");
                break;
            case "pause":
                _koi.SendAnimationCommand(Protocol.Wire.CmdToggle);
                break;
            default:
                OpenWindow();
                break;
        }
    }

    // Open (and bring to the front), so /limber1 always shows the window rather than toggling it shut.
    private void OpenWindow()
    {
        _mainWindow.IsOpen = true;
        _mainWindow.BringToFront();
    }

    private void ToggleWindow() => _mainWindow.Toggle();

    // Drawing (which also moves models on the GPU) and unloading never overlap: Dalamud can unload the plugin (a
    // rebuild, an update) while a frame is being drawn, and then the models' memory being let go of under the live
    // rig would crash the game.
    private readonly object _drawLock = new();
    private volatile bool _disposed;

    private void OnDraw()
    {
        if(_disposed)
            return;
        Limber.Rig.SkinDetailBaker.Upload();
        lock(_drawLock)
        {
            if(_disposed)
                return;
            DrawFrame();
        }
    }

    private void DrawFrame()
    {
        var perf = new Limber.Core.Perf.Clock("draw");
        Limber.Core.FrameObjects.NewFrame(); // (perf: the object table is read once this frame, see FrameObjects)
        try
        {
            _selection.Update();

            lock(_rigs.Sync)
                _rigs.SetWatched(_selection.Watched());
            // (a playing timeline changes settings by itself: not undo steps)
            _rigs.WatchParts(ImGui.IsAnyItemActive() || ImGui.IsMouseDown(ImGuiMouseButton.Left) || (_timeline?.Playing ?? false));

            bool here = ClientState.IsGPosing || _config.Ik.WorkOutsideGPose;
            // The camera works in GPose and out of it (whenever Limber is on).
            UpdateCamera(_config.PluginEnabled);
            // Dataset pictures: taken here, before anything (Limber's or other plugins') is drawn into the picture.
            if(_config.PluginEnabled && _config.ShowDatasetCapture)
                _dataset.Step();
            else if(_dataset.Running)
                _dataset.Stop(_config.PluginEnabled ? "Stopped: Dataset capture was turned off (Advanced)." : "Stopped: Limber was turned off.");
            perf.Mark("selection and camera");
            if(_config.PluginEnabled)
            {
                VoiceSwitcher.Update();
                _globalPresets?.Update();
            }
            else
                VoiceSwitcher.ResetAll();
            perf.Mark("voices and global presets");
            if(_config.PluginEnabled && here)
            {
                _overlay.Draw();
                _faceTab?.DrawScene();
                _mainWindow?.MeshSculptTab?.DrawScene();
                _propOverlay.Draw();
                Limber.Rig.CameraRig.Draw();
                Limber.Koi.Props.KoiPropNodes.Draw(GameGui);
                _motions.Draw();
                _oral.DrawGuide(GameGui);
                _mainWindow?.ClimaxTab?.DrawOverlay(GameGui);
                _mainWindow?.MeasureTab?.DrawOverlay(GameGui);
                perf.Mark("handles and overlays");
                Limber.Gpu.LiveMesh.Update(); // render thread, before the frame is presented
                perf.Mark("live mesh");
                Limber.Gpu.LiveSoftBody.Update();
                perf.Mark("live soft body");
                Limber.Gpu.LiveRig.Update();
                perf.Mark("live rig (vertices to the GPU)");
                var liquidLook = _config.Ik.ClimaxLook ??= new();
                Limber.Gpu.GameLiquid.SetLook(liquidLook);
                _climax.CaptureDrawn();
                Limber.Gpu.EffectRenderer.LiquidFrame();
                if(liquidLook.Drawer == 0)
                    Limber.Gpu.GameLiquid.Render(_climax);
                else if(liquidLook.Drawer == 1)
                    Limber.Gpu.FluidRenderer.Draw(_climax, liquidLook);
                perf.Mark("climax liquid");
                Limber.Gpu.SteamRenderer.Draw(_steam, _config.Ik.SteamHideBehind);
                perf.Mark("steam");
                Limber.Gpu.EffectRenderer.Draw(Limber.Rig.Shaders.EffectTargets);
                perf.Mark("shader looks (effects)");
                Limber.Gpu.EffectRenderer.DrawRay();
                Limber.Gpu.EffectRenderer.DrawScreen();
                perf.Mark("ray and screen effects");
                Limber.Gpu.MonitorRenderer.Draw(_config.Ik.MonitorDelay);
                perf.Mark("monitors");
                Limber.Gpu.ResearchConsole.Frame();
                perf.Mark("research console");
                Limber.Gpu.CollisionLab.Frame();
                Limber.Gpu.ViewExperiment.Frame();
                Limber.Gpu.WorldPass.Frame();
                perf.Mark("collision lab, view experiment, world pass");
                Limber.Koi.Props.KoiPropRuntime.Update();
                perf.Mark("Koikatsu props");
                _timeline?.Update(ImGui.GetIO().DeltaTime); // (first: the features below read what it writes)
                perf.Mark("timeline");
                _dynamicBones.Refresh();
                _throb.Refresh();
                _lookAt.Refresh();
                _twerk.Refresh();
                _ahegao.Refresh();
                _expansion.Refresh();
                _sizeChange.Refresh();
                if(_config.ShowBustTab)
                    _bust.Refresh();
                else
                    _bust.Clear();
                _ballThrob.Refresh();
                _symmetry.Refresh();
                _facePosing.Refresh();
                perf.Mark("animations (looking for their characters)");
                bool mirrored = _fk.Refresh();
                _fkTab?.AfterMirror(mirrored);
                if(mirrored)
                    _config.Ik.Save();
                perf.Mark("FK");
                if(!_config.Ik.BodyPhysicsOn && (Limber.Gpu.LiveSoftBody.Running || Limber.Gpu.LiveSoftBody.Preparing || Limber.Gpu.LiveSoftBody.Resuming))
                    Limber.Gpu.LiveSoftBody.Stop();
                // (the live rig moves the chosen character's models: the experimental GPU soft body only starts by itself without it)
                if(_selection.Actor.IsSet && _config.Ik.BodyPhysicsOn && !_config.Ik.LiveRig
                    && Limber.UI.CharacterFilter.Allows(_config.Ik.PhysicsOnlyTicked, _config.Ik.PhysicsCharacters, _selection.Actor.Name))
                    Limber.Gpu.LiveSoftBody.AutoTick(_selection.Actor.Address, _selection.Actor.ObjectIndex, LimberTab.ReadModelFile, LimberTab.LivePartOf);
                perf.Mark("live soft body (starting)");
                _oral.UpdateLipMesh();
                perf.Mark("lips");
                _ahegao.UpdateFaceRig(LimberTab.ReadModelFile);
                perf.Mark("face rig");
                if(_config.ShowBustTab)
                    _bust.UpdateMeshes(LimberTab.ReadModelFile);
                else if(Limber.Gpu.BustShapes.Count > 0)
                    Limber.Gpu.BustShapes.Stop();
                perf.Mark("breast size meshes");
            }
            else
            {
                _fk.Clear();
                _throb.Clear();
                _lookAt.Clear();
                _twerk.Clear();
                _ahegao.Clear();
                _expansion.Clear();
                _sizeChange.Clear();
                _bust.Clear();
                _ballThrob.Clear();
                _symmetry.Clear();
                _ragdoll.StopAll();
                _facePosing.Clear();
            }
            if(!(_config.PluginEnabled && here && _config.Ik.LiveRig) && Limber.Gpu.LiveRig.Active)
                Limber.Gpu.LiveRig.Stop();
            if(!(_config.PluginEnabled && here) && (Limber.Gpu.LiveSoftBody.Running || Limber.Gpu.LiveMesh.Wobbling || Limber.Gpu.LipMesh.Running || Limber.Gpu.FaceRig.Running || Limber.Gpu.BustShapes.Count > 0))
            {
                // Turned off (or left GPose without "Also run outside GPose"): the models' own vertices back.
                Limber.Gpu.LiveSoftBody.Stop();
                Limber.Gpu.LiveMesh.StopWobble();
                Limber.Gpu.LipMesh.Stop();
                Limber.Gpu.FaceRig.Stop();
                Limber.Gpu.FaceMorphs.Clear();
                Limber.Gpu.BustShapes.Stop();
            }
            _typing = ImGui.GetIO().WantTextInput;
        }
        catch(Exception e)
        {
            // (logged once in a while, with the part it happened after; Settings > Advanced lists it)
            StageGuard.For("draw", "handles, overlays and live meshes", canStop: false).Failed(e, "after " + Limber.Core.Perf.LastMark);
        }

        // ("Hide Limber window when UI is hidden": the windows wait; the handles follow their own setting)
        perf.Mark("the rest");
        if(!(_config.HideWindowWithGameUi && GameGui.GameUiHidden))
            _windows.Draw();
        perf.Mark("Limber's windows (the page shown)");
    }

    // Undo / redo with the player's hotkeys (Hotkeys tab): from the game's key state on the framework thread, so
    // they work whether or not a Limber window has focus (not while typing in one of its text boxes).
    private volatile bool _typing;

    // ---- Camera (in GPose and out)

    private bool _noCollideOn;

    private void UpdateCamera(bool on)
    {
        try
        {
            var ik = _config.Ik;
            const float deg = MathF.PI / 180f;
            SkyControl.Update(_config.PluginEnabled);
            // (unlocked while dataset pictures are taken too: close-ups need the camera nearer than the game allows)
            CameraControl.Update(on && (ik.CameraUnlock || _dataset.Running), new CameraControl.CameraLimits(
                Math.Clamp(ik.CameraMinDistance, 0.05f, 10f), Math.Clamp(ik.CameraMaxDistance, 5f, 500f),
                Math.Clamp(MathF.Min(ik.CameraMinFoV, ik.CameraMaxFoV), 0.01f, 3f), Math.Clamp(MathF.Max(ik.CameraMinFoV, ik.CameraMaxFoV), 0.01f, 3f),
                Math.Clamp(ik.CameraMinPitch, -89.5f, 0f) * deg, Math.Clamp(ik.CameraMaxPitch, 0f, 89.5f) * deg));
            CameraControl.SetOffset(on ? _config.Ik.CameraOffset : System.Numerics.Vector3.Zero);
            // (the free camera works outside GPose too; only Limber switched off ends it)
            if(!_config.PluginEnabled && CameraControl.Free)
                CameraControl.SetFree(false);
            CameraControl.FlyFree(KeyState, _typing || LimberTab.CapturingHotkey);
            bool noCollide = on && _config.Ik.CameraNoCollide;
            if(noCollide != _noCollideOn && CameraControl.SetNoCollision(noCollide))
                _noCollideOn = noCollide;
            else if(noCollide != _noCollideOn)
                _noCollideOn = noCollide; // (not found: don't keep trying every frame)
        }
        catch(Exception e)
        {
            Log.Debug(e, "Limber: camera update failed");
        }
    }

    // ---- Undo / redo of the settings

    // Left out: the page shown (not a change to undo), and the props and motions (their own undo parts).
    private sealed class UndoSettingsResolver : Newtonsoft.Json.Serialization.DefaultContractResolver
    {
        private static readonly HashSet<string> Skip = ["UiPage", "Motions", "Props"];

        protected override IList<Newtonsoft.Json.Serialization.JsonProperty> CreateProperties(Type type, Newtonsoft.Json.MemberSerialization memberSerialization)
        {
            var list = base.CreateProperties(type, memberSerialization);
            return type == typeof(RigSettings) ? list.Where(p => p.PropertyName == null || !Skip.Contains(p.PropertyName)).ToList() : list;
        }
    }

    private static readonly Newtonsoft.Json.JsonSerializerSettings UndoJson = new()
    {
        ContractResolver = new UndoSettingsResolver(),
        ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace,
        ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore,
    };

    private string _settingsShot = "";
    private long _settingsShotAt;
    private bool _mouseWasDown;
    private long _settingsShotChanges = -1;

    // The settings as text, read again a few times a second and whenever the mouse is let go (all of them each frame
    // would cost frames).
    private string CaptureSettings()
    {
        long now = Environment.TickCount64;
        bool down = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool released = _mouseWasDown && !down;
        _mouseWasDown = down;
        // (and only when something was changed since: nothing to compare otherwise)
        if(_settingsShot.Length == 0 || ((released || now - _settingsShotAt > 300) && _config.Changes != _settingsShotChanges))
        {
            _settingsShot = Newtonsoft.Json.JsonConvert.SerializeObject(_config.Ik, UndoJson);
            _settingsShotAt = now;
            _settingsShotChanges = _config.Changes;
        }
        return _settingsShot;
    }

    private void RestoreSettings(string state)
    {
        Newtonsoft.Json.JsonConvert.PopulateObject(state, _config.Ik, UndoJson);
        _settingsShot = ""; // (read fresh next time)
        SaveConfig();
    }

    private void HandleUndoKeys()
    {
        var open = _config.Ik.OpenKey ??= new();
        if(open.PressedNow(KeyState) && !LimberTab.CapturingHotkey && !_typing)
        {
            _mainWindow.Toggle();
            Log.Information("Limber: window toggled by its hotkey");
        }
        var undo = _config.Ik.UndoKey ??= new();
        var redo = _config.Ik.RedoKey ??= new();
        bool undoPressed = undo.PressedNow(KeyState), redoPressed = redo.PressedNow(KeyState);
        if(!_config.PluginEnabled || !_config.Ik.UndoHotkeys || !_rigs.IsActive || LimberTab.CapturingHotkey || _typing)
            return;
        if(undoPressed)
            _rigs.Undo();
        else if(redoPressed)
            _rigs.Redo();
    }

    /// <summary>Characters near you (up to 12), a few times a second, for the soft body (it skips any without the rig).</summary>
    private void UpdateSoftBodyCandidates()
    {
        if(++_softBodyTick % 10 != 0)
            return;
        _props.Refresh(); // props follow their characters as they come and go

        bool Wanted(Limber.BodyRig.SoftBodySettings? s) => s != null && (s.Enabled || !s.ShapeIsDefault);
        // Outside GPose only with "Also run outside GPose" (main Advanced tab).
        bool allowedHere = ClientState.IsGPosing || _config.Ik.WorkOutsideGPose;
        if(!allowedHere || (!Wanted(_config.Ik.SoftBody) && !Wanted(_config.Ik.SoftBodyTesticles) && !Wanted(_config.Ik.SoftBodyButt)
            && !Wanted(_config.Ik.SoftBodyBelly) && !_expansion.AnyBelly))
        {
            _softBody.Candidates = [];
            _softBodyTesticles.Candidates = [];
            _softBodyButt.Candidates = [];
            _softBodyBelly.Candidates = [];
            return;
        }
        var me = ObjectTable.Length > 0 ? ObjectTable[0] : null;
        var centre = me?.Position ?? System.Numerics.Vector3.Zero;
        var list = new List<(nint, ushort, float)>();
        foreach(var obj in ObjectTable)
        {
            if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == 0)
                continue;
            // (Characters affected: only the ones ticked)
            if(!Limber.UI.CharacterFilter.Allows(_config.Ik.PhysicsOnlyTicked, _config.Ik.PhysicsCharacters, obj.Name.TextValue))
                continue;
            float distance = System.Numerics.Vector3.DistanceSquared(obj.Position, centre);
            if(distance > 40f * 40f)
                continue;
            list.Add((obj.Address, obj.ObjectIndex, distance));
        }
        list.Sort((a, b) => a.Item3.CompareTo(b.Item3));
        var candidates = list.Take(12).Select(c => (c.Item1, c.Item2)).ToArray();
        // (each character's own part switches: a part ticked off on someone isn't simulated on them)
        var partsOff = _config.Ik.PartsOff;
        (nint, ushort)[] For(int bit) => partsOff == null || partsOff.Count == 0 ? candidates
            : list.Where(c => ObjectTable[c.Item2] is not { } o || !partsOff.TryGetValue(o.Name.TextValue, out int bits) || (bits & bit) == 0)
                .Take(12).Select(c => (c.Item1, c.Item2)).ToArray();
        _softBody.Candidates = For(1);
        _softBodyButt.Candidates = For(2);
        _softBodyTesticles.Candidates = For(4);
        _softBodyBelly.Candidates = For(8);
    }

    // The chosen character for the ray tracing page's fog (where they stand) and breath (their mouth, which way they face).
    private readonly Limber.Core.SkeletonInfoCache _rayCache = new();
    private unsafe (System.Numerics.Vector3 Feet, System.Numerics.Vector3 Mouth, System.Numerics.Vector3 Forward)? RayActorNow()
    {
        var actor = _selection.Actor;
        if(!actor.IsSet)
            return null;
        var obj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
        if(obj == null || obj->DrawObject == null)
            return null;
        var feet = (System.Numerics.Vector3)obj->DrawObject->Object.Position;
        float yaw = obj->Rotation;
        var forward = new System.Numerics.Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
        var mouth = feet + new System.Numerics.Vector3(0f, 1.45f * obj->DrawObject->Object.Scale.Y, 0f);
        try
        {
            if(Limber.Core.ActorSkeleton.TryGet(actor.Address, actor.ObjectIndex, _rayCache, out var sk) && sk.TryGetDrawnWorldFrame("j_kao", _rayCache, out var head))
            {
                // (the head bone sits at the head's base: the mouth a little above it, in proportion to their height)
                float up = head.Position.Y - feet.Y;
                mouth = new System.Numerics.Vector3(head.Position.X, feet.Y + up * 0.965f, head.Position.Z) + forward * (0.045f * up);
            }
        }
        catch
        {
        }
        return (feet, mouth, forward);
    }

    // Where the chosen character is, for the screen shaders' depth of field: the soft body's middle when it's there (the
    // chest), else a little above where they stand.
    private unsafe System.Numerics.Vector3? ScreenFocusPoint()
    {
        var actor = _selection.Actor;
        if(!actor.IsSet)
            return null;
        var (centre, _, ticks) = Limber.Gpu.LiveRig.FleshWorld;
        var obj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor.Address;
        if(obj == null || obj->DrawObject == null)
            return null;
        var at = (System.Numerics.Vector3)obj->DrawObject->Object.Position;
        if(Environment.TickCount64 - ticks < 1000 && System.Numerics.Vector3.Distance(centre, at) < 3f)
            return centre + new System.Numerics.Vector3(0f, 0.15f, 0f);
        return at + new System.Numerics.Vector3(0f, 1.3f * obj->DrawObject->Object.Scale.Y, 0f);
    }

    // The research console's "prop" command: housing props placed and removed, for tests (Shaders on props).
    private unsafe string PropProbe(string[] a)
    {
        var housing = Limber.Koi.Props.KoiPropRuntime.Housing;
        if(housing == null)
            return "  no props";
        string what = a.Length > 0 ? a[0].ToLowerInvariant() : "list";
        string rest = string.Join(' ', a.Skip(1));
        switch(what)
        {
            case "place":
            {
                var me = ObjectTable.LocalPlayer;
                var catalog = housing.Catalog;
                if(me == null || catalog == null)
                    return "  the catalogue is still loading: try again";
                var item = catalog.FirstOrDefault(i => i.Name.Equals(rest, StringComparison.OrdinalIgnoreCase))
                           ?? catalog.FirstOrDefault(i => i.Name.Contains(rest, StringComparison.OrdinalIgnoreCase));
                if(item == null)
                    return $"  no item \"{rest}\"";
                float yaw = me.Rotation;
                var at = me.Position + new System.Numerics.Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw)) * 1.5f;
                housing.Spawn(item, at, yaw * 180f / MathF.PI);
                return $"  {item.Name} placed 1.5 m in front of you ({at.X:0.00} {at.Y:0.00} {at.Z:0.00})";
            }
            case "clear":
            {
                int n = housing.Spawned.Count;
                housing.RemoveAll();
                return $"  {n} removed";
            }
        }
        return string.Join("\n", housing.Spawned.Select(p => $"  {Limber.Rig.Shaders.PropName(p)} at {p.Position.X:0.00} {p.Position.Y:0.00} {p.Position.Z:0.00}, {p.Objects.Length} part(s)").DefaultIfEmpty("  none placed"))
               + "\n  " + Limber.Gpu.EffectRenderer.PropStatus;
    }

    // The research console's "climax" command: emitters made, set, fired and cleared without the page, and what the
    // liquid is doing (to work on it from outside the game).
    private string ClimaxProbe(string[] a)
    {
        var list = _config.Ik.ClimaxEmitters ??= new();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        static object Parse(Type t, string v)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if(t == typeof(float)) return float.Parse(v, inv);
            if(t == typeof(int)) return int.Parse(v, inv);
            if(t == typeof(bool)) return bool.Parse(v);
            if(t == typeof(string)) return v == "-" ? "" : v.Replace('_', ' ');
            if(t.IsEnum) return Enum.Parse(t, v, true);
            if(t == typeof(System.Numerics.Vector3))
            {
                var f = v.Split(',').Select(x => float.Parse(x, inv)).ToArray();
                return new System.Numerics.Vector3(f[0], f[1], f[2]);
            }
            throw new Exception("can't set a " + t.Name);
        }
        string what = a.Length > 0 ? a[0] : "";
        Limber.Rig.ClimaxEmitter? Find(string name) => list.FindLast(e => e.Name.Replace(' ', '_') == name);
        switch(what)
        {
            case "add":
            {
                // climax add NAME CHARACTER BONE [TARGET TARGETBONE]: names with _ for spaces
                var e = new Limber.Rig.ClimaxEmitter { Name = a[1].Replace('_', ' '), Character = a[2].Replace('_', ' '), Bone = a[3] };
                if(a.Length > 5)
                {
                    e.Aim = Limber.Rig.ClimaxAim.AtTarget;
                    e.Target = a[4].Replace('_', ' ');
                    e.TargetBone = a[5];
                }
                list.Add(e);
                return $"  added {e.Name}";
            }
            case "world":
            {
                // climax world NAME X Y Z YAW PITCH: an emitter in the world, shooting a fixed way
                var e = new Limber.Rig.ClimaxEmitter
                {
                    Name = a[1].Replace('_', ' '), Character = "", Aim = Limber.Rig.ClimaxAim.World,
                    WorldPosition = new(float.Parse(a[2], inv), float.Parse(a[3], inv), float.Parse(a[4], inv)),
                    Yaw = float.Parse(a[5], inv), Pitch = float.Parse(a[6], inv),
                };
                list.Add(e);
                return $"  added {e.Name}";
            }
            case "remove":
            {
                var e = Find(a[1]);
                if(e == null)
                    return "  no such emitter";
                list.Remove(e);
                return $"  removed {e.Name}";
            }
            case "set":
            {
                // climax set NAME FIELD VALUE (a Vector3 as x,y,z)
                var e = Find(a[1]);
                var pr = typeof(Limber.Rig.ClimaxEmitter).GetProperty(a[2]);
                if(e == null || pr == null)
                    return "  no such emitter or setting";
                pr.SetValue(e, pr.Name is "Bone" or "TargetBone" ? a[3] : Parse(pr.PropertyType, pr.PropertyType == typeof(string) ? string.Join(" ", a.Skip(3)) : a[3]));
                return $"  {e.Name}.{pr.Name} = {pr.GetValue(e)}";
            }
            case "look":
            {
                // climax look [FIELD VALUE]
                var look = _config.Ik.ClimaxLook ??= new();
                if(a.Length < 3)
                    return "  " + string.Join(", ", typeof(Limber.Rig.ClimaxLook).GetProperties().Where(p => p.PropertyType.IsPrimitive || p.PropertyType == typeof(System.Numerics.Vector3))
                        .Select(p => $"{p.Name} {p.GetValue(look)}"));
                var pr = typeof(Limber.Rig.ClimaxLook).GetProperty(a[1]);
                if(pr == null)
                    return "  no such setting";
                pr.SetValue(look, Parse(pr.PropertyType, a[2]));
                SaveConfig();
                return $"  look.{pr.Name} = {pr.GetValue(look)}";
            }
            case "fire":
            case "stop":
            {
                int n = 0;
                foreach(var e in list)
                    if(a.Length < 2 || e.Name.Replace(' ', '_') == a[1])
                    {
                        _climax.Shoot(e, what == "fire");
                        n++;
                    }
                return $"  {what}: {n} emitter(s)";
            }
            case "skin":
                // climax skin RADIUS X Y Z: the collision skin near there as dots (0: off)
                Limber.Rig.ClimaxService.ShowSkin = a.Length > 1 ? float.Parse(a[1], inv) : 0f;
                if(a.Length > 4)
                    Limber.Rig.ClimaxService.ShowSkinAt = new(float.Parse(a[2], inv), float.Parse(a[3], inv), float.Parse(a[4], inv));
                Limber.Rig.ClimaxService.ShowSkinOut = a.Length > 7 ? float.Parse(a[7], inv) : 0f;
                Limber.Rig.ClimaxService.ShowSkinFile = a.Length > 5 ? int.Parse(a[5]) : -1;
                Limber.Rig.ClimaxService.ShowSkinMesh = a.Length > 6 ? int.Parse(a[6]) : -1;
                return $"  skin dots within {Limber.Rig.ClimaxService.ShowSkin} m; files: {_climax.SkinFiles}";
            case "reset":
            {
                var re = Find(a[1]);
                if(re == null)
                    return "  no such emitter";
                re.ResetSettings();
                return $"  {re.Name}: settings back to the defaults";
            }
            case "modfiles":
            {
                // climax modfiles INDEX [EXT]: what the character's collection's mods put in place (all, or of one kind)
                int oi = int.Parse(a[1]);
                var (valid, _, (cid, cname)) = PluginInterface.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(oi);
                string ext = a.Length > 2 ? a[2] : "";
                var got = Limber.Rig.ModFiles.Effective(cid, p => ext.Length == 0 || p.EndsWith(ext, StringComparison.OrdinalIgnoreCase), out var mnote);
                var byExt = got.Keys.GroupBy(k => System.IO.Path.GetExtension(k).ToLowerInvariant()).OrderByDescending(g => g.Count()).Take(12).Select(g => $"{g.Key} {g.Count()}");
                return $"  {cname} ({valid}): {mnote}; " + string.Join(", ", byExt) + "\n  " + string.Join("\n  ", got.Take(8).Select(kv => kv.Key + " -> " + kv.Value));
            }
            case "ownrace":
            {
                // climax ownrace: every character back on its own race's animations (and the player drawn again)
                Limber.Rig.Animations.ClearRace();
                var me = ObjectTable.LocalPlayer;
                if(me != null)
                    Limber.Rig.Appearance.RedrawNative(me.ObjectIndex);
                return "  every character back on its own race's animations";
            }
            case "drawnmode":
                // climax drawnmode N [LAG]: bones for the liquid (0 bone update, 1 last drawn, 2 corrected) and which hand-over is drawn (0 latest, 1 the one before)
                Limber.Rig.ClimaxSurface.DrawnMode = int.Parse(a[1]);
                if(a.Length > 2) Limber.Rig.ClimaxService.DrawLag = int.Parse(a[2]);
                return $"  bones mode {Limber.Rig.ClimaxSurface.DrawnMode}, drawn lag {Limber.Rig.ClimaxService.DrawLag}";
            case "drawnbones":
                Limber.Rig.ClimaxSurface.UseDrawn = a.Length < 2 || a[1] != "off";
                return $"  bones as drawn: {Limber.Rig.ClimaxSurface.UseDrawn}";
            case "fit":
                Limber.Rig.ClimaxSurface.FitVariant = int.Parse(a[1]);
                return $"  refit variant {Limber.Rig.ClimaxSurface.FitVariant} (takes a change of outfit or a reload of the skin to show)";
            case "consistency":
            {
                var ce = Find(a[1]);
                if(ce == null)
                    return "  no such emitter";
                ce.SetConsistency(int.Parse(a[2]));
                return $"  {ce.Name}: {Limber.Rig.ClimaxEmitter.Consistencies[ce.Consistency]}";
            }
            case "layer":
                // climax layer [format N | whiten X | kernel X | debug N | retry]
                if(a.Length > 2 && a[1] == "format") Limber.Gpu.EffectRenderer.LiquidFormat = int.Parse(a[2]);
                if(a.Length > 2 && a[1] == "whiten") Limber.Gpu.EffectRenderer.LiquidWhiten = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "kernel") Limber.Gpu.EffectRenderer.LiquidKernel = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "debug") Limber.Gpu.EffectRenderer.LiquidDebug = int.Parse(a[2]);
                if(a.Length > 2 && a[1] == "relief") Limber.Gpu.EffectRenderer.LiquidRelief = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "glint") Limber.Gpu.EffectRenderer.LiquidGlint = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "sheen") Limber.Gpu.EffectRenderer.LiquidSheen = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "body") Limber.Gpu.EffectRenderer.LiquidVolumeOn = a[2] == "on";
                if(a.Length > 2 && a[1] == "iso") Limber.Gpu.EffectRenderer.VolIso = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "sink") Limber.Gpu.EffectRenderer.VolSink = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "coat") Limber.Gpu.EffectRenderer.VolCoat = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "air") Limber.Gpu.EffectRenderer.VolAir = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "gamma") Limber.Gpu.EffectRenderer.VolGamma = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "shade") Limber.Gpu.EffectRenderer.VolShade = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "ratio") Limber.Gpu.EffectRenderer.VolRatioMax = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "chroma") Limber.Gpu.EffectRenderer.VolChroma = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "smooth") Limber.Gpu.EffectRenderer.VolSmooth = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "gain") Limber.Gpu.EffectRenderer.VolGain = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "link") Limber.Gpu.EffectRenderer.VolLink = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "soft") Limber.Gpu.EffectRenderer.VolSoft = a[2] == "on";
                if(a.Length > 2 && a[1] == "string") Limber.Gpu.EffectRenderer.VolString = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "leaveat") Limber.Gpu.EffectRenderer.VolLeaveAt = int.Parse(a[2]);
                if(a.Length > 1 && a[1] == "leaves") { Limber.Gpu.EffectRenderer.VolProbe = 3; }
                if(a.Length > 1 && a[1] == "left") return "  " + Limber.Gpu.EffectRenderer.VolLeaves;
                if(a.Length > 2 && a[1] == "vglint") Limber.Gpu.EffectRenderer.VolGlint = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "merge") Limber.Gpu.EffectRenderer.VolMerge = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "heap") Limber.Gpu.EffectRenderer.VolSinkHeap = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "film") Limber.Gpu.EffectRenderer.VolFilm = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "grow") Limber.Gpu.EffectRenderer.VolGrow = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "flat") Limber.Gpu.EffectRenderer.VolFlat = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "flatheap") Limber.Gpu.EffectRenderer.VolFlatHeap = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "heapat") Limber.Gpu.EffectRenderer.VolHeapAt = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "milkmax") Limber.Gpu.EffectRenderer.VolMilkMax = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "milkat") Limber.Gpu.EffectRenderer.VolMilkAt = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "hangbead") Limber.Rig.ClimaxService.HangBead = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "substep") Limber.Rig.ClimaxService.SubStep = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "airgain") Limber.Gpu.EffectRenderer.VolAirGain = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "airstep") Limber.Gpu.EffectRenderer.VolAirStep = float.Parse(a[2], inv);
                if(a.Length > 1 && a[1] == "camprobe") { Limber.Gpu.CbProbe.Ready = false; Limber.Gpu.CbProbe.Asked = true; Limber.Gpu.EffectRenderer.LiquidCamProbe = true; }
                if(a.Length > 1 && a[1] == "camprobed") return Limber.Gpu.CbProbe.Result;
                if(a.Length > 2 && a[1] == "gamecam") Limber.Gpu.EffectRenderer.VolGameCam = a[2] == "on";
                if(a.Length > 2 && a[1] == "airdark") Limber.Gpu.EffectRenderer.VolAirDark = float.Parse(a[2], inv);
                if(a.Length > 3 && a[1] == "floor") { Limber.Rig.ClimaxService.FloorSplat = float.Parse(a[2], inv); Limber.Rig.ClimaxService.FloorStick = float.Parse(a[3], inv); }
                if(a.Length > 2 && a[1] == "moving") Limber.Rig.ClimaxService.MovingBodies = a[2] == "on";
                if(a.Length > 2 && a[1] == "airmerge") Limber.Gpu.EffectRenderer.VolAirMerge = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "cellmost") Limber.Gpu.EffectRenderer.VolCellMost = int.Parse(a[2]);
                if(a.Length > 2 && a[1] == "hangroot") Limber.Rig.ClimaxService.HangRoot = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "milkrim") Limber.Gpu.EffectRenderer.VolMilkRim = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "milkglint") Limber.Gpu.EffectRenderer.VolMilkGlint = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "milkbright") Limber.Gpu.EffectRenderer.VolMilkBright = float.Parse(a[2], inv);
                if(a.Length > 1 && a[1] == "layers") return "  " + Limber.Gpu.EffectRenderer.VolLayerPointers;
                if(a.Length > 2 && a[1] == "decal") Limber.Gpu.EffectRenderer.VolDecal = a[2] == "on";
                if(a.Length > 5 && a[1] == "mat") { Limber.Gpu.EffectRenderer.VolMatR = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolMatG = float.Parse(a[3], inv); Limber.Gpu.EffectRenderer.VolMatB = float.Parse(a[4], inv); Limber.Gpu.EffectRenderer.VolMatMask = uint.Parse(a[5]); }
                if(a.Length > 6 && a[1] == "rim") { Limber.Gpu.EffectRenderer.VolMid = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolRim = float.Parse(a[3], inv); Limber.Gpu.EffectRenderer.VolRimIn = float.Parse(a[4], inv); Limber.Gpu.EffectRenderer.VolRimBand = float.Parse(a[5], inv); Limber.Gpu.EffectRenderer.VolPool = float.Parse(a[6], inv); }
                if(a.Length > 3 && a[1] == "bead") { Limber.Gpu.EffectRenderer.VolBeadFlat = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolBeadSize = float.Parse(a[3], inv); }
                if(a.Length > 2 && a[1] == "laplacetimes") Limber.Gpu.EffectRenderer.VolLaplaceTimes = int.Parse(a[2]);
                if(a.Length > 5 && a[1] == "high") { Limber.Gpu.EffectRenderer.VolRaiseA = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolRaiseB = float.Parse(a[3], inv); Limber.Gpu.EffectRenderer.VolRaiseHigh = float.Parse(a[4], inv); Limber.Gpu.EffectRenderer.VolRaiseBump = float.Parse(a[5], inv); }
                if(a.Length > 4 && a[1] == "weigh") { Limber.Gpu.EffectRenderer.VolWeighPow = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolWeighMost = float.Parse(a[3], inv); Limber.Gpu.EffectRenderer.VolBeadWeight = float.Parse(a[4], inv); }
                if(a.Length > 4 && a[1] == "raise") { Limber.Gpu.EffectRenderer.VolRaiseFrom = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolRaiseFlat = float.Parse(a[3], inv); Limber.Gpu.EffectRenderer.VolRaiseAt = float.Parse(a[4], inv); }
                if(a.Length > 2 && a[1] == "laplace") Limber.Gpu.EffectRenderer.VolLaplace = float.Parse(a[2], inv);
                if(a.Length > 5 && a[1] == "meta") { Limber.Gpu.EffectRenderer.VolMetaWide = float.Parse(a[2], inv); Limber.Gpu.EffectRenderer.VolMetaLevel = float.Parse(a[3], inv); Limber.Gpu.EffectRenderer.VolPoolFrom = float.Parse(a[4], inv); Limber.Gpu.EffectRenderer.VolPoolTo = float.Parse(a[5], inv); }
                if(a.Length > 5 && a[1] == "flow") { Limber.Rig.ClimaxService.FlowFrom = float.Parse(a[2], inv); Limber.Rig.ClimaxService.FlowFull = float.Parse(a[3], inv); Limber.Rig.ClimaxService.FlowSpeed = float.Parse(a[4], inv); Limber.Rig.ClimaxService.FlowSpread = float.Parse(a[5], inv); }
                if(a.Length > 2 && a[1] == "albedo") Limber.Gpu.EffectRenderer.VolAlbedo = int.Parse(a[2]);
                if(a.Length > 2 && a[1] == "vdebug") Limber.Gpu.EffectRenderer.VolDebug = int.Parse(a[2]);
                if(a.Length > 2 && a[1] == "lit") Limber.Gpu.EffectRenderer.LiquidLit = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "keepshine") Limber.Gpu.EffectRenderer.LiquidKeepShine = float.Parse(a[2], inv);
                if(a.Length > 1 && a[1] == "probe") { lock(Limber.Gpu.EffectRenderer.LiquidProbeSeen) Limber.Gpu.EffectRenderer.LiquidProbeSeen.Clear(); Limber.Gpu.EffectRenderer.LiquidProbeLeft = 200; }
                if(a.Length > 1 && a[1] == "probed") { var pb = new System.Text.StringBuilder(); lock(Limber.Gpu.EffectRenderer.LiquidProbeSeen) foreach(var kv in Limber.Gpu.EffectRenderer.LiquidProbeSeen) pb.Append($"  shader {kv.Key:X}:{kv.Value}\n"); return pb.ToString(); }
                if(a.Length > 2 && a[1] == "exposure") Limber.Gpu.FluidRenderer.AirExposure = float.Parse(a[2], inv);
                if(a.Length > 2 && a[1] == "exposurefixed") Limber.Gpu.FluidRenderer.AirExposureFixed = float.Parse(a[2], inv);
                if(a.Length > 1 && a[1] == "retry") Limber.Gpu.EffectRenderer.LiquidRetry();
                return "  " + Limber.Gpu.EffectRenderer.LiquidInfo + "\n  " + Limber.Gpu.EffectRenderer.VolInfo;
            case "times":
            {
                // climax times: the longest frame and the longest step of the liquid since last asked
                string t = $"  longest frame {Limber.Gpu.EffectRenderer.LqWorstMs:0.0} ms; liquid step {Limber.Rig.ClimaxService.StepMs:0.00} ms lately, longest {Limber.Rig.ClimaxService.StepWorstMs:0.0} ms; flying {_climax.Flying}, landed {_climax.Landed}";
                t += $"\n  frames {Limber.Gpu.EffectRenderer.VolFrames}, not in the layers {Limber.Gpu.EffectRenderer.VolMissG}, not drawn after lighting {Limber.Gpu.EffectRenderer.VolMissC}; cameras apart by up to {Limber.Gpu.EffectRenderer.VolShift:0.0} px";
                Limber.Gpu.EffectRenderer.VolFrames = Limber.Gpu.EffectRenderer.VolMissG = Limber.Gpu.EffectRenderer.VolMissC = 0;
                Limber.Gpu.EffectRenderer.VolShift = 0;
                var ah = Limber.Gpu.EffectRenderer.LqAhead;
                t += $"\n  liquid taken 0/1/2/3+ bone updates after the last picture: {ah[0]}/{ah[1]}/{ah[2]}/{ah[3]}; threads: bone update {Limber.Rig.ClimaxService.PublishThread}, picture end {Limber.Gpu.EffectRenderer.LqPresentThread}, drawing {Limber.Gpu.EffectRenderer.LqDrawThread}";
                Array.Clear(ah);
                t += "\n  slow frames:" + Limber.Gpu.EffectRenderer.LqSlow;
                t += $"\n  drops used again {Limber.Rig.ClimaxService.RecycledCount}";
                Limber.Rig.ClimaxService.RecycledCount = 0;
                t += "\n  slow steps:" + Limber.Rig.ClimaxService.SlowSteps;
                Limber.Rig.ClimaxService.SlowSteps = "";
                var pm = Limber.Rig.ClimaxService.PartMs;
                t += $"\n  bodies {pm[0]:0.0} ms, simulation {pm[1]:0.0} ms, drawing list {pm[2]:0.0} ms";
                Limber.Gpu.EffectRenderer.LqSlow = "";
                Limber.Gpu.EffectRenderer.LqWorstMs = 0;
                Limber.Rig.ClimaxService.StepWorstMs = 0;
                return t;
            }
            case "view":
                Limber.Gpu.FluidRenderer.DebugView = a.Length > 1 ? int.Parse(a[1]) : 0;
                return $"  view {Limber.Gpu.FluidRenderer.DebugView}";
            case "clear":
                _climax.Clear();
                return "  cleared";
            case "get":
            {
                var e = Find(a[1]);
                if(e == null)
                    return "  no such emitter";
                return "  " + string.Join(", ", typeof(Limber.Rig.ClimaxEmitter).GetProperties().Where(p => p.PropertyType.IsPrimitive || p.PropertyType.IsEnum || p.PropertyType == typeof(string) || p.PropertyType == typeof(System.Numerics.Vector3))
                    .Select(p => $"{p.Name} {p.GetValue(e)}"));
            }
        }
        return $"  {list.Count} emitter(s): " + string.Join("; ", list.Select(e => $"{e.Name.Replace(' ', '_')} on {(e.Character.Length > 0 ? e.Character + "/" + e.Bone : "the world")} {e.Aim}{(e.Shooting ? " SHOOTING" : "")}"))
            + $"\n  flying {_climax.Flying}, landed {_climax.Landed}; {_climax.Status}\n  {_climax.Debug}"
            + $"\n  drawn: {Limber.Gpu.FluidRenderer.Info}"
            + $"\n  {Limber.Gpu.EffectRenderer.LiquidInfo}"
            + $"\n  floor: {Limber.Rig.WorldCollision.Problem} casts {Limber.Rig.WorldCollision.CastsLastFrame} last frame"
            + $"\n  game: {Limber.Gpu.GameLiquid.Status} {Limber.Gpu.GameLiquid.LookStatus}"
            + "\n  climax add NAME CHARACTER BONE [TARGET TARGETBONE] | world NAME X Y Z YAW PITCH | set NAME FIELD VALUE | get NAME | look [FIELD VALUE] | fire [NAME] | stop | clear | remove NAME";
    }

    // The research console's "actor" command: actors added as the Actors page does, and their collection set as the
    // Appearance page's picker does, to test it.
    private readonly SkeletonInfoCache _fkProbeCache = new();

    private unsafe string ActorProbe(string[] a)
    {
        string what = a.Length > 0 ? a[0].ToLowerInvariant() : "";
        var me = ObjectTable.LocalPlayer;
        if(me == null)
            return "  no character";
        var pi = PluginInterface;
        string Info(ushort index)
        {
            var o = ObjectTable[index];
            if(o == null)
                return $"  #{index}: not there";
            var (valid, own, coll) = pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
            var at = System.FormattableString.Invariant($" at {o.Position.X:0.00} {o.Position.Y:0.00} {o.Position.Z:0.00}, facing {o.Rotation * 180f / MathF.PI:0}°");
            int parent = -2;
            try { parent = pi.GetIpcSubscriber<int, int>("Penumbra.GetCutsceneParentIndex.V5").InvokeFunc(index); } catch { }
            int mods = 0;
            string modNames = "";
            try
            {
                var got = pi.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([index]);
                if(got.Length > 0 && got[0] != null)
                {
                    var files = got[0]!.Keys.Select(k => k.TrimStart('|').Split('|').Last()).Where(System.IO.Path.IsPathRooted).ToList();
                    mods = files.Count;
                    // (which mods: the folder under the mod library's)
                    modNames = string.Join(", ", files.Select(f => { var parts = f.Replace('\\', '/').Split('/'); int u = Array.FindIndex(parts, x => x.Equals("Unsorted", StringComparison.OrdinalIgnoreCase)); return u >= 0 && u + 1 < parts.Length ? parts[u + 1] : parts.Length > 4 ? parts[4] : f; }).Distinct().OrderBy(x => x));
                }
            }
            catch { }
            return $"  #{index} {o.Name.TextValue}{at}: collection {coll.Item2} ({(own ? "its own" : "not its own")}, valid {valid}), parent {parent}, own identity {_spawner.HasOwnIdentity(index)}, {mods} files from mods: {modNames}";
        }
        switch(what)
        {
            case "spawn":
            {
                int index = _spawner.Spawn(me, false);
                return index < 0 ? "  " + _spawner.LastError : $"  added #{index}";
            }
            case "list":
                return string.Join("\n", _spawner.Made.Select(i => Info(i)).DefaultIfEmpty("  none"));
            case "collider":
            {
                // actor collider NAME FIELD VALUE: one of a collider's settings (Y, MeshStrength, BoneCollision, ...)
                var prop = (_config.Ik.Props ?? new()).FindLast(p => p.Name == a[1]);
                if(prop == null)
                    return $"  no collider named {a[1]}";
                if(a[2] == "remove")
                {
                    _config.Ik.Props!.Remove(prop);
                    SaveConfig();
                    return $"  removed {prop.Name}";
                }
                var pr = typeof(Limber.BodyRig.PropCollider).GetProperty(a[2]);
                if(pr == null)
                    return $"  no setting {a[2]}";
                object v = pr.PropertyType == typeof(bool) ? bool.Parse(a[3]) : pr.PropertyType == typeof(float) ? float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture) : pr.PropertyType == typeof(int) ? int.Parse(a[3]) : a[3];
                pr.SetValue(prop, v);
                return $"  {prop.Name}.{a[2]} = {pr.GetValue(prop)}";
            }
            case "measure":
            {
                // actor measure [FROMINDEX BONE TOINDEX BONE | clear]: adds a measurement (Measure page); alone: lists them
                var ms = _config.Ik.Measures ??= new();
                if(a.Length > 1 && a[1] == "clear")
                {
                    ms.Clear();
                    return "  none";
                }
                if(a.Length > 4)
                {
                    var from = ObjectTable[int.Parse(a[1])];
                    var to = ObjectTable[int.Parse(a[3])];
                    if(from == null || to == null)
                        return "  not there";
                    ms.Add(new Limber.Rig.MeasureLine { FromCharacter = from.Name.TextValue, FromBone = a[2], ToCharacter = to.Name.TextValue, ToBone = a[4] });
                    return "  added (ask again for its length)";
                }
                return string.Join("\n", ms.Select(m =>
                {
                    var r = _measure.Of(m.Id);
                    float d = System.Numerics.Vector3.Distance(r.A, r.B);
                    return $"  {m.FromCharacter} {m.FromBone} -> {m.ToCharacter} {m.ToBone}: " + (r.Ok
                        ? string.Join(" | ", Enumerable.Range(0, 4).Select(u => Limber.UI.MeasureTab.Format(d, u))) : r.Why);
                }).DefaultIfEmpty("  none"));
            }
            case "clone":
            {
                // actor clone INDEX: another actor that looks like that one (its look now), a step in front of it
                var src = ObjectTable[int.Parse(a[1])] as Dalamud.Game.ClientState.Objects.Types.ICharacter;
                if(src == null)
                    return "  not there";
                var look = Limber.Rig.Appearance.Read(src.Address, src.ObjectIndex);
                int made = _spawner.Spawn(src, false, look);
                return made < 0 ? "  " + _spawner.LastError : $"  added #{made}";
            }
            case "npc":
            {
                // actor npc NAME: the NPC looks by that name. actor npc add ID: an actor with that one's look.
                // actor npc look INDEX: that character's look now.
                static string Show(Limber.Rig.AppearanceData l) => "customize " + string.Join(" ", l.Customize.Select(x => x.ToString())) + "; gear " + string.Join(" ", l.Gear.Select(g => g.ToString("X")));
                if(a.Length > 2 && a[1] == "look")
                {
                    var who = ObjectTable[int.Parse(a[2])];
                    return who != null && Limber.Rig.Appearance.Read(who.Address, who.ObjectIndex) is { } now ? "  " + Show(now) : "  not there";
                }
                if(!Limber.Rig.Appearance.NpcsReady)
                {
                    _ = Limber.Rig.Appearance.Npcs;
                    return "  reading the NPCs, ask again";
                }
                if(a.Length > 2 && a[1] == "add")
                {
                    var npc = Limber.Rig.Appearance.Npcs.FirstOrDefault(n => n.Id == uint.Parse(a[2]));
                    if(npc == null || ObjectTable.LocalPlayer is not { } npcBy)
                        return "  no such NPC";
                    int made = _spawner.Spawn(npcBy, false, npc.Look.Copy());
                    return made < 0 ? "  " + _spawner.LastError : $"  added #{made}";
                }
                string q = string.Join(' ', a.Skip(1));
                var hits = Limber.Rig.Appearance.Npcs.Where(n => n.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(40).ToList();
                return hits.Count == 0 ? "  none" : string.Join("\n", hits.Select(n => $"  #{n.Id} {n.Name}: {Show(n.Look)}"));
            }
            case "where":
            {
                // actor where INDEX BONE: where that bone is in the world now
                var who = ObjectTable[int.Parse(a[1])];
                if(who == null || !Limber.Core.ActorSkeleton.TryGet(who.Address, who.ObjectIndex, _bulgeCache, out var wsk))
                    return "  not there";
                if(!wsk.TryGetDrawnWorldFrame(a[2], _bulgeCache, out var wf))
                    return "  no such bone";
                return System.FormattableString.Invariant($"  {who.Name} {a[2]} at {wf.Position.X:0.000} {wf.Position.Y:0.000} {wf.Position.Z:0.000}; root {wsk.RootPosition.X:0.000} {wsk.RootPosition.Y:0.000} {wsk.RootPosition.Z:0.000}; address {who.Address:X}");
            }
            case "shape":
            {
                // actor shape INDEX [KEY VALUE ... | clear]: a character's Body shape sliders (1 = 100%); not saved by this
                // actor shape on|off: the Body shape page's own switch (not saved by this)
                if(a.Length > 1 && a[1] is "on" or "off")
                {
                    _config.Ik.BodyShapeOn = a[1] == "on";
                    return $"  body shape on {_config.Ik.BodyShapeOn}";
                }
                var so = ObjectTable[int.Parse(a[1])];
                if(so == null)
                    return "  not there";
                var allShapes = _config.Ik.BodyShapes ??= new();
                string sn = so.Name.TextValue;
                if(a.Length > 2 && a[2] == "clear")
                    allShapes.Remove(sn);
                else
                {
                    if(!allShapes.TryGetValue(sn, out var sv))
                        allShapes[sn] = sv = new Dictionary<string, float>();
                    for(int k = 2; k + 1 < a.Length; k += 2)
                    {
                        if(!Limber.BodyShape.BodySliders.ByKey.ContainsKey(a[k]))
                            return $"  no slider {a[k]}";
                        sv[a[k]] = float.Parse(a[k + 1], System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                return $"  {sn}: " + (allShapes.TryGetValue(sn, out var now) ? string.Join(", ", now.Select(kv => $"{kv.Key} {kv.Value:0.##}")) : "nothing")
                    + $"; body shape on {_config.Ik.BodyShapeOn}, preview {_config.Ik.BodyShapePreview}, live rig {_config.Ik.LiveRig}; {Limber.Gpu.LiveRig.ReportFor(so.Address)}";
            }
            case "files":
            {
                // actor files INDEX [TEXT]: what the character is drawn with now (game path -> file), those containing TEXT
                var got = pi.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([ushort.Parse(a[1])]);
                string ft = a.Length > 2 ? string.Join(' ', a.Skip(2)) : "";
                if(got.Length == 0 || got[0] == null)
                    return "  nothing";
                return string.Join("\n", got[0]!.SelectMany(kv => kv.Value.Select(g => (g, kv.Key))).Where(x => ft.Length == 0 || x.g.Contains(ft, StringComparison.OrdinalIgnoreCase) || x.Key.Contains(ft, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x.g).Take(80).Select(x => $"  {x.g} -> {x.Key}"));
            }
            case "own":
            {
                // actor own [INDEX | drop INDEX]: its own copies of its model files (alone: who has them)
                if(a.Length > 3 && a[1] == "extra")
                {
                    // actor own extra INDEX LISTFILE|none: files to try on it (lines "game/path = C:\\file"), in its own collection
                    ushort ei = ushort.Parse(a[2]);
                    if(!_spawner.Made.Contains(ei))
                        return "  not an actor Limber added";
                    string lf = string.Join(' ', a.Skip(3));
                    if(lf == "none")
                    {
                        Limber.Rig.OwnModels.Extra.Remove(ei);
                        Limber.Rig.OwnModels.ExtraManips.Remove(ei);
                    }
                    else
                    {
                        var lines = System.IO.File.ReadAllLines(lf);
                        // (a line "#manips BASE64": meta changes to go with the files)
                        Limber.Rig.OwnModels.ExtraManips[ei] = lines.Where(l => l.StartsWith("#manips ")).Select(l => l[8..].Trim()).FirstOrDefault() ?? "";
                        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach(var p in lines.Where(l => !l.StartsWith('#')).Select(l => l.Split('=', 2)).Where(p => p.Length == 2))
                            map[p[0].Trim()] = p[1].Trim();
                        Limber.Rig.OwnModels.Extra[ei] = map;
                    }
                    Limber.Rig.OwnModels.Drop(ei, false);
                    if(ObjectTable[ei] is { } eo)
                        return $"  {Limber.Rig.OwnModels.Make(eo, LimberTab.ReadModelFile)}: {Limber.Rig.OwnModels.Note}";
                    return "  not there";
                }
                if(a.Length > 2 && a[1] == "drop")
                {
                    Limber.Rig.OwnModels.Drop(ushort.Parse(a[2]), true);
                    return "  dropped";
                }
                if(a.Length > 1 && ObjectTable[int.Parse(a[1])] is { } oa)
                    return $"  {Limber.Rig.OwnModels.Make(oa, LimberTab.ReadModelFile)}: {Limber.Rig.OwnModels.Note}";
                return $"  (mods looked at in {Limber.Rig.OwnModels.LastLookMs:0.0} ms) {Limber.Rig.OwnModels.Count} actor(s) with their own models: {string.Join(", ", _spawner.Made.Where(Limber.Rig.OwnModels.Has).Select(i => "#" + i))}; {Limber.Rig.OwnModels.Note}";
            }
            case "board":
            {
                // actor board X Y Z WIDTH HEIGHT DEPTH [YAW°]: a box collider standing in the world (cm for the size),
                // added to the colliders list like one made on the page (moved, resized or removed there)
                float F(int i) => float.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture);
                var board = new Limber.BodyRig.PropCollider
                {
                    Name = "Board", Box = true, X = F(1), Y = F(2), Z = F(3), Width = F(4) / 100f, Height = F(5) / 100f, Depth = F(6) / 100f,
                    Yaw = a.Length > 7 ? F(7) : 0f, ScaleWithCharacter = false, BoneCollision = true, MeshCollision = true,
                };
                (_config.Ik.Props ??= new()).Add(board);
                SaveConfig();
                return System.FormattableString.Invariant($"  added \"Board\" {F(4):0} x {F(5):0} x {F(6):0} cm at {board.X:0.00} {board.Y:0.00} {board.Z:0.00}");
            }
            case "camthrough":
                // actor camthrough on|off: the camera goes through bodies and the floor (no collision), for shots from below
                _config.Ik.CameraNoCollide = a.Length > 1 && a[1] == "on";
                return $"  camera through things {_config.Ik.CameraNoCollide}";
            case "camunlock":
                // actor camunlock on|off: the camera's limits unlocked (close-ups)
                _config.Ik.CameraUnlock = a[1] == "on";
                return $"  camera unlock {_config.Ik.CameraUnlock}";
            case "gear":
            {
                // actor gear INDEX SLOT VALUE [SLOT VALUE...]: slots 0 head .. 7 wrists, 8 right ring, 9 left ring; value in hex (id + variant << 16)
                var go = ObjectTable[int.Parse(a[1])];
                if(go == null)
                    return "  not there";
                var look = Appearance.Read(go.Address, go.ObjectIndex);
                if(look == null)
                    return "  can't read its look";
                for(int k = 2; k + 1 < a.Length; k += 2)
                    look.Gear[int.Parse(a[k])] = ulong.Parse(a[k + 1], System.Globalization.NumberStyles.HexNumber);
                return "  " + Appearance.Apply(go.Address, go.ObjectIndex, look, customize: false, gear: true, weapons: false);
            }
            case "anim":
            {
                // actor anim INDEX ID|TEXT [frozen] | actor anim INDEX stop | actor anim find TEXT
                if(a[1] == "find")
                {
                    string q = string.Join(' ', a.Skip(2));
                    return "  " + string.Join("; ", Animations.All.Where(e => e.Id.ToString() == q || e.Key.Contains(q, StringComparison.OrdinalIgnoreCase) || e.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(25).Select(e => $"{e.Id} {e.Key} ({e.Name})"));
                }
                var ao = ObjectTable[int.Parse(a[1])];
                if(ao == null)
                    return "  not there";
                if(a[2] == "stop")
                    return "  " + Animations.Stop(ao.Address, ao.ObjectIndex);
                if(a[2] == "pause" || a[2] == "resume")
                {
                    Animations.SetSpeed(ao.Address, ao.ObjectIndex, a[2] == "pause" ? 0f : 1f);
                    return "  " + a[2] + "d";
                }
                ushort id;
                if(!ushort.TryParse(a[2], out id))
                {
                    var e = Animations.All.FirstOrDefault(x => x.Key.Contains(a[2], StringComparison.OrdinalIgnoreCase) || x.Name.Contains(a[2], StringComparison.OrdinalIgnoreCase));
                    if(e == null)
                        return "  none found";
                    id = e.Id;
                }
                return "  " + Animations.PlayFrom(ao.Address, ao.ObjectIndex, id, a.Length > 3 && a[3] == "frozen", 1f);
            }
            case "history":
            {
                // actor history [N]: the Appearance page's recent looks; with N, an actor with that one's look
                var hist = _config.Ik.AppearanceHistory ?? new();
                if(a.Length < 2)
                    return string.Join("\n", hist.Select((h, i) => $"  {i}: {h.From} on {h.Character} at {h.At:HH:mm}"));
                int hi = int.Parse(a[1]);
                if(hi < 0 || hi >= hist.Count || hist[hi].Look == null)
                    return "  no such entry";
                int madeH = _spawner.Spawn(me, false, hist[hi].Look!.Copy());
                return madeH < 0 ? "  " + _spawner.LastError : $"  added #{madeH} with {hist[hi].From}";
            }
            case "look":
            {
                // actor look NAME: an actor with that saved look (Appearance > Looks)
                string lookName = string.Join(' ', a.Skip(1));
                var look = (_config.Ik.AppearancePresets ?? new()).Find(l => string.Equals(l.Name, lookName, StringComparison.OrdinalIgnoreCase));
                if(look == null)
                    return "  no saved look by that name: " + string.Join(", ", (_config.Ik.AppearancePresets ?? new()).Select(l => l.Name));
                int made = _spawner.Spawn(me, false, look.Copy());
                return made < 0 ? "  " + _spawner.LastError : $"  added #{made} with the look {look.Name}";
            }
            case "oral":
            {
                // actor oral on GIVERINDEX RECEIVERINDEX | off | set FIELD VALUE | get | status
                var os = _config.Ik.Oral ??= new Limber.Rig.OralSettings();
                string w = a.Length > 1 ? a[1].ToLowerInvariant() : "status";
                if(w == "on")
                {
                    var g = ObjectTable[int.Parse(a[2])];
                    var r = ObjectTable[int.Parse(a[3])];
                    if(g == null || r == null)
                        return "  not there";
                    os.Giver = g.Name.TextValue; os.GiverIndex = g.ObjectIndex;
                    os.Receiver = r.Name.TextValue; os.ReceiverIndex = r.ObjectIndex;
                    os.Enabled = true;
                    // (the Oral page has to be on for it to run)
                    _config.ShowOralTab = true;
                }
                else if(w == "off")
                    os.Enabled = false;
                else if(w == "set")
                {
                    var pr = typeof(Limber.Rig.OralSettings).GetProperty(a[2]);
                    if(pr == null)
                        return "  no such setting";
                    object v = pr.PropertyType == typeof(bool) ? a[3] is "on" or "true" or "1"
                        : pr.PropertyType.IsEnum ? Enum.Parse(pr.PropertyType, a[3], true)
                        : pr.PropertyType == typeof(int) ? int.Parse(a[3])
                        : float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture);
                    pr.SetValue(os, v);
                    _config.Save(); // (kept like a change on the Oral page)
                }
                else if(w == "get")
                    return "  " + string.Join(", ", typeof(Limber.Rig.OralSettings).GetProperties().Where(p => p.PropertyType.IsPrimitive || p.PropertyType.IsEnum || p.PropertyType == typeof(string))
                        .Select(p => $"{p.Name} {p.GetValue(os)}"));
                if(w == "aim")
                    return $"  head sent to {_oral.HeadTargetWorld.X:0.000} {_oral.HeadTargetWorld.Y:0.000} {_oral.HeadTargetWorld.Z:0.000}; hips moved {_oral.HipsMoved.X:0.000} {_oral.HipsMoved.Y:0.000} {_oral.HipsMoved.Z:0.000}; neck fix {_oral.NeckFix.X:0.000} {_oral.NeckFix.Y:0.000} {_oral.NeckFix.Z:0.000}";
                return $"  oral {(os.Enabled ? "on" : "off")}: {os.Giver} (#{os.GiverIndex}) on {os.Receiver} (#{os.ReceiverIndex}); {_oral.Status}\n  shaft: {_oral.ShaftInfo} {_oral.GirthInfo}\n  mouth: {_oral.MouthBones}\n  lip mesh: {Limber.Gpu.LipMesh.Status}\n  lip bones: {Limber.Rig.OralService.LipBoneNote}; {_oral.ThroatNote}\n  measure: {_oral.MeasureNote}; body {_oral.BodyGap * 100f:0.0} cm from the tip";
            }
            case "hair":
                // actor hair on|off: the Oral giver's hair shown or shrunk away (research pictures of the mouth)
                Limber.Rig.OralService.HideHairForShots = a.Length > 1 && a[1] == "off";
                return "  hair " + (Limber.Rig.OralService.HideHairForShots ? "hidden" : "shown");
            case "drawn":
            {
                // actor drawn INDEX: what decides whether the character is drawn (alpha, render flags, visible, transparency)
                var o = ObjectTable[int.Parse(a[1])];
                if(o == null)
                    return "  not there";
                var c = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)o.Address;
                var d = c->GameObject.DrawObject;
                var cb = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)d;
                return $"  alpha {c->Alpha:0.000}, render flags 0x{(int)c->GameObject.RenderFlags:X}, visibility byte {c->GameObject.Visibility}, "
                    + (d == null ? "no draw object" : $"draw visible {d->IsVisible}, flags 0x{*(byte*)((byte*)d + 0x88):X2} 0x{*(byte*)((byte*)d + 0x89):X2}, transparency {cb->GetTransparency():0.000}");
            }
            case "fields":
            {
                // actor fields WORD: FFXIVClientStructs fields / methods with WORD in the name on the character and draw object types
                string word = a.Length > 1 ? a[1] : "Alpha";
                var types = new[] { typeof(FFXIVClientStructs.FFXIV.Client.Game.Character.Character), typeof(FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject),
                    typeof(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase), typeof(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject),
                    typeof(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object), typeof(FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Human) };
                var sb = new System.Text.StringBuilder();
                foreach(var t in types)
                    foreach(var m in t.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
                        if(m.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
                        {
                            string off = m is System.Reflection.FieldInfo fi && fi.GetCustomAttributes(typeof(System.Runtime.InteropServices.FieldOffsetAttribute), false) is { Length: > 0 } at
                                ? " @0x" + ((System.Runtime.InteropServices.FieldOffsetAttribute)at[0]).Value.ToString("X") + " " + fi.FieldType.Name : "";
                            sb.Append($"  {t.Name}.{m.Name} ({m.MemberType}){off}\n");
                        }
                return sb.Length == 0 ? "  none" : sb.ToString();
            }
            case "hud":
                // actor hud on|off: the game's HUD shown or hidden (for clean pictures)
                Limber.Rig.CameraRig.SetHud(a[1] != "off");
                return "  HUD " + (Limber.Rig.CameraRig.HudVisible() ? "shown" : "hidden");
            case "goal":
            {
                // actor goal INDEX BONE X Y Z: hold this bone of the character there (world), as if dragged on the Pose page
                var o = ObjectTable[int.Parse(a[1])];
                if(o == null)
                    return "  not there";
                float F(string t) => float.Parse(t, System.Globalization.CultureInfo.InvariantCulture);
                lock(_rigs.Sync)
                {
                    _rigs.Checkpoint();
                    var rig = _rigs.GetOrCreateRig(o.Address, o.ObjectIndex, o.Name.TextValue);
                    var g = rig.GetOrAdd(a[2]);
                    g.Enabled = true;
                    g.KeepPosition();
                    g.PendingWorldPosition = new System.Numerics.Vector3(F(a[3]), F(a[4]), F(a[5]));
                }
                return "  held";
            }
            case "fk":
            {
                // actor fk straight INDEX [PREFIX]: the bones whose names start so (iv_ochinko_b.. by default) held at their
                // rest turn against their parents (a straight shaft); actor fk clear INDEX
                var o = ObjectTable[int.Parse(a[2])];
                if(o == null)
                    return "  not there";
                var poses = _config.Ik.FkPoses ??= new();
                string who = o.Name.TextValue;
                if(a[1] == "clear")
                {
                    poses.Remove(who);
                    return "  cleared";
                }
                if(!ActorSkeleton.TryGet(o.Address, o.ObjectIndex, _fkProbeCache, out var sk))
                    return "  no skeleton";
                string prefix = a.Length > 3 ? a[3] : "iv_ochinko_";
                if(!poses.TryGetValue(who, out var pose))
                    poses[who] = pose = new Limber.Rig.FkPoseSettings();
                pose.Enabled = true;
                pose.Layered = false;
                int n = 0;
                for(int b = 0; b < sk.Info.Count; b++)
                {
                    string name = sk.Info.Names[b];
                    if(!name.StartsWith(prefix, StringComparison.Ordinal) || name == prefix + "a")
                        continue;
                    if(!sk.TryGetReferenceLocal(b, out _, out var rot))
                        continue;
                    pose.Bones[name] = new Limber.Rig.FkBoneSettings { Rotation = rot, Enabled = true };
                    n++;
                }
                // (and the first bone turned so the straightened shaft points straight ahead, level, not up)
                int ia = sk.Info.IndexOf(prefix + "a");
                string note = "";
                if(ia >= 0)
                {
                    var p = System.Numerics.Vector3.Zero;
                    var R = System.Numerics.Quaternion.Identity;
                    int cur = ia;
                    for(char ch = 'b'; ch <= 'f'; ch++)
                    {
                        int c = sk.Info.IndexOf(prefix + ch);
                        if(c < 0 || sk.Info.ParentOf(c) != cur || !sk.TryGetReferenceLocal(c, out var lp, out var lr))
                            break;
                        p += System.Numerics.Vector3.Transform(lp, R);
                        R = System.Numerics.Quaternion.Normalize(R * lr);
                        cur = c;
                    }
                    if(p.LengthSquared() > 1e-8f)
                    {
                        var dirA = System.Numerics.Vector3.Normalize(p);
                        var af = sk.GetModelFrame(ia);
                        int parent = sk.Info.ParentOf(ia);
                        var pf = parent >= 0 ? sk.GetModelFrame(parent).Rotation : System.Numerics.Quaternion.Identity;
                        var now = System.Numerics.Vector3.Transform(dirA, af.Rotation);
                        float pitch = a.Length > 4 ? float.Parse(a[4], System.Globalization.CultureInfo.InvariantCulture) * MathF.PI / 180f : 0f;
                        var want = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0, MathF.Sin(pitch), MathF.Cos(pitch)));
                        var axis = System.Numerics.Vector3.Cross(now, want);
                        float dot = Math.Clamp(System.Numerics.Vector3.Dot(now, want), -1f, 1f);
                        var delta = axis.LengthSquared() > 1e-10f ? System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.Normalize(axis), MathF.Acos(dot)) : System.Numerics.Quaternion.Identity;
                        var local = System.Numerics.Quaternion.Normalize(System.Numerics.Quaternion.Inverse(pf) * (delta * af.Rotation));
                        pose.Bones[prefix + "a"] = new Limber.Rig.FkBoneSettings { Rotation = local, Enabled = true };
                        note = $", the first turned {MathF.Acos(dot) * 180f / MathF.PI:0}° to point ahead";
                    }
                }
                // (no dynamic bones on it while it's posed)
                if(_config.Ik.DynamicBones != null && _config.Ik.DynamicBones.TryGetValue(who, out var dyn))
                    dyn.Enabled = false;
                return $"  {who}: {n} bones held straight{note}; dynamic bones off";
            }
            case "offset":
            {
                // actor offset INDEX X Y Z [YAW°]: the Move character page's move and turn (0 0 0 0 puts it back)
                ushort index = ushort.Parse(a[1]);
                var o = ObjectTable[index];
                if(o == null)
                    return "  not there";
                float F(int i) => float.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture);
                lock(_actors.Sync)
                {
                    var off = _actors.GetOrAdd(o.Address, index);
                    off.Move = new System.Numerics.Vector3(F(2), F(3), F(4));
                    off.Turn = new System.Numerics.Vector3(a.Length > 5 ? F(5) : 0f, 0f, 0f);
                    return $"  #{index} moved {off.Move}, turned {off.Turn.X}; kept while moving {off.KeepWhileMoving}";
                }
            }
            case "at":
            {
                // actor at INDEX X Y Z [FACING°]
                ushort index = ushort.Parse(a[1]);
                var o = ObjectTable[index];
                if(o == null)
                    return "  not there";
                float F(int i) => float.Parse(a[i], System.Globalization.CultureInfo.InvariantCulture);
                var to = new System.Numerics.Vector3(F(2), F(3), F(4));
                float facing = a.Length > 5 ? F(5) * MathF.PI / 180f : o.Rotation;
                return _spawner.Place(index, to, facing) ? Info(index) : "  not an actor Limber added";
            }
            case "coll":
            {
                // actor coll INDEX NAME|default
                ushort index = (a[1] == "last" ? (_spawner.Made.Count > 0 ? _spawner.Made.Max() : (ushort)0) : ushort.Parse(a[1]));
                string name = string.Join(' ', a.Skip(2));
                var o = ObjectTable[index];
                if(o == null || _mainWindow.AppearanceTab == null)
                    return "  not there";
                if(!_spawner.Made.Contains(index))
                    return "  not an actor Limber added (tests only change those)";
                Guid? id = null;
                if(!name.Equals("default", StringComparison.OrdinalIgnoreCase))
                {
                    var all = pi.GetIpcSubscriber<Dictionary<Guid, string>>("Penumbra.GetCollections.V5").InvokeFunc();
                    var hit = all.Where(c => c.Value.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                    if(hit.Count != 1)
                        return $"  {hit.Count} collections named {name}";
                    id = hit[0].Key;
                }
                _mainWindow.AppearanceTab.SetCollectionForTest(Limber.UI.ActorRef.From(o), id);
                return "  page says: " + _mainWindow.AppearanceTab.LastStatus;
            }
            case "info":
                return Info((a[1] == "last" ? (_spawner.Made.Count > 0 ? _spawner.Made.Max() : (ushort)0) : ushort.Parse(a[1])));
            case "despawn":
                return _spawner.Despawn((a[1] == "last" ? (_spawner.Made.Count > 0 ? _spawner.Made.Max() : (ushort)0) : ushort.Parse(a[1]))) ? "  removed" : "  not one of Limber's";
            case "select":
            {
                // actor select INDEX: chosen at the top of the window (0: you)
                ushort index = a.Length > 1 ? ushort.Parse(a[1]) : (ushort)0;
                var o = ObjectTable[index];
                if(o == null)
                    return "  not there";
                _selection.Select(Limber.UI.ActorRef.From(o));
                return $"  {o.Name.TextValue} chosen";
            }
            case "gpose":
                unsafe
                {
                    var ui = FFXIVClientStructs.FFXIV.Client.UI.UIModule.Instance();
                    if(ui == null)
                        return "  no UI module";
                    bool on = !(a.Length > 1 && a[1] == "off");
                    bool ok = true;
                    if(on)
                        ok = ui->EnterGPose();
                    else
                        ui->ExitGPose();
                    return $"  {(on ? "entering" : "leaving")} GPose: {ok}";
                }
        }
        return "  actor spawn | list | coll INDEX NAME|default | info INDEX | despawn INDEX";
    }

    public void Dispose()
    {
        // The scene kept for after the reload first, while everything is still as it was (animations, Move character, Oral).
        // (own model copies dropped before: with its temporary collection gone the actor's own collection is what's kept)
        try { Limber.Rig.OwnModels.DropAll(false); } catch { }
        try { SaveActorsForReload(); } catch(Exception e) { Log.Warning(e, "Limber: couldn't keep the actors through the reload"); }
        try { SavePosesForReload(); } catch(Exception e) { Log.Warning(e, "Limber: couldn't keep the poses through the reload"); }
        try
        {
            _config.WaitForSave(); // (a write still going on a worker thread finishes first)
            lock(FaceDriver.PresetLock)
                _config.SaveNow();
        }
        catch(Exception e)
        {
            Log.Warning(e, "Limber: couldn't save the settings");
        }
        // (waits for a frame being drawn to finish; none starts after this)
        lock(_drawLock)
            _disposed = true;
        PluginInterface.UiBuilder.Draw -= OnDraw;
        try { _hook.Running = () => false; } catch { } // (no more bone stages either)
        CameraControl.Dispose();
        SkyControl.Dispose();
        try { VoiceSwitcher.ResetAll(); } catch { }
        try { _engineLayer.Detach(); } catch { } // (off the character's animation list before Limber goes)
        try { _shaders.Dispose(); } catch { }
        try { Limber.Rig.CollectionWatch.Dispose(); } catch { } // (everyone with a shader look drawn again without it)
        try { _skinEffects.Dispose(); } catch { } // (skin colour and eyes put back; the wetness hook removed)
        try { ActorVisibility.ShowAll(); } catch { } // (nobody stays invisible after Limber goes)
        try { BodySwap.ClearBodySwaps(); } catch { } // (the body-only swaps taken out of the mod manager)
        try { BodySwap.DisposeDeformer(); } catch { }
        try { Limber.Gpu.JointReadout.Dispose(); } catch { }
        PluginInterface.UiBuilder.Draw -= OnDraw;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleWindow;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleWindow;
        CommandManager.RemoveHandler(Command);
        CommandManager.RemoveHandler(KoiCommand);
        CommandManager.RemoveHandler(ShortCommand);

        Limber.Gpu.LiveMesh.StopWobble();
        Limber.Gpu.LiveSoftBody.Stop();
        Limber.Gpu.LiveRig.Stop();
        Limber.Gpu.LiveRigInstances.Dispose();
        Limber.Gpu.LipMesh.Stop();
        Limber.Gpu.FaceRig.Stop();
        Limber.Gpu.FaceMorphs.Clear();
        Limber.Gpu.MeshSculpt.Save();
        Limber.Gpu.MeshSculpt.Stop();
        Limber.Rig.Animations.ClearRace();
        Limber.Gpu.BustShapes.Stop();
        Limber.Gpu.SkinCapture.Dispose();
        // Unhook first so nothing runs against the parts being torn down.
        _hook.Dispose();
        try { _gamePhysics?.Dispose(); } catch { } // (the game's physics values put back)
        _actors.Dispose();
        _followers?.RemoveAll();
        Limber.Koi.Props.KoiPropRuntime.Stop();
        Limber.Koi.Props.KoiProps.Unregister();
        _retarget.Stop();
        // (first: with its temporary collection gone the actor's own collection is what's read and kept)
        try { Limber.Rig.OwnModels.DropAll(false); } catch { }
        _spawner.Dispose();
        Framework.Update -= OnFrameworkUpdate;
        _dataset.Stop();
        _backdrop.Dispose();
        _housing.Dispose();
        _effects.Dispose();
        Limber.Gpu.FluidRenderer.Dispose();
        try { Limber.Gpu.SteamRenderer.Dispose(); } catch { }
        try { Limber.Gpu.EffectRenderer.Dispose(); } catch { }
        try { Limber.Gpu.WorldPass.Dispose(); } catch { }
        try { Limber.Gpu.WorldScale.Reset(); } catch { }
        try { Limber.Gpu.OtherDraws.Dispose(); } catch { }
        try { Limber.Gpu.CullScan.Dispose(); } catch { }
        try { Limber.Gpu.TerrainScale.Dispose(); } catch { }
        try { Limber.Gpu.LiveCharacters.Dispose(); } catch { }
        try { Limber.Gpu.ViewExperiment.Dispose(); } catch { }
        try { Limber.Gpu.MonitorRenderer.Dispose(); Limber.Rig.CameraControl.SetGrab(null, 0f); } catch { }
        Limber.Gpu.GameLiquid.Stop();
        Limber.Rig.PlayerLook.Dispose();
        _video.Dispose();
        _clipPlay.Dispose();
        _live.Dispose();
        _mainWindow.DisposeTabs();
        _windows.RemoveAllWindows();
        _rigs.Dispose();
        _koi.Dispose();
    }
}
