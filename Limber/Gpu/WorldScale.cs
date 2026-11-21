using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using ObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using SceneTerrain = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Terrain;
using SceneDraw = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;
using SceneBg = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;

namespace Limber.Gpu;

/// <summary>
/// World scale (Camera page): the world made bigger or smaller around the characters, who stay as they are. Not a
/// camera trick: the scene's own objects (furniture and buildings, terrain, lights, decals, effects) are moved and
/// scaled about a point (where the player stood when it was turned on), so the game draws, shadows and lights a world
/// that really is that size. Only on this screen; the game's own collision doesn't change (characters stand where the
/// floor was). Everything is put back at 1, on a zone change (the objects are gone then) and when Limber unloads.
///
/// Research console:
///   scene                     what the scene holds (counts by kind, a few of each)
///   wscale K [types=...]      the scale set to K (1: put back), for those kinds
///                             types: bg, terrain, light, decal, vfx, env, cull, other (default bg,terrain,light,decal,vfx)
/// </summary>
public static unsafe class WorldScale
{
    private sealed class Saved
    {
        public ObjectType Type;
        public Vector3 Position, Scale;
        public float Range, ShadowFar, Intensity;
        public Vector3 RangeMin, RangeMax;
        // what was written last (to see when someone else has placed it since)
        public Vector3 SetPosition, SetScale;
        public float SetK;
        public int Resets;
    }

    private static readonly Dictionary<nint, Saved> Originals = new();
    // Objects something else places all the time (Limber's props on a bone, say): left alone.
    private static readonly HashSet<nint> Exempt = new();
    private static HashSet<string> _kinds = ["bg", "terrain", "light", "decal", "vfx"];
    private static Vector3 _pivot;
    private static ushort _territory;
    private static int _tick;
    private static bool _recentre;

    /// <summary>The scale asked for (the Camera page's slider): 1 = the world as it is.</summary>
    public static float Wanted = 1f;
    /// <summary>The scale the scene has now.</summary>
    public static float Current = 1f;
    public static int Count => Originals.Count;
    /// <summary>Other characters (everyone but the player) scale with the world too (the plugin does it, through the
    /// Move character machinery, from <see cref="Current"/> and <see cref="Pivot"/>).</summary>
    public static bool Characters;
    public static Vector3 Pivot => _pivot;

    // A background object the game has finished setting up: its model loaded and it's in the scene. (Asking one that
    // isn't to update its culling crashes the game: objects still streaming in as you move.)
    private static bool Ready(SceneObject* o, ObjectType type)
    {
        if(type != ObjectType.BgObject)
            return true;
        if((o->ObjectFlags & 1) == 0)
            return false;
        var handle = ((SceneBg*)o)->ModelResourceHandle;
        return handle != null && ((FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ResourceHandle*)handle)->LoadState == 7;
    }

    /// <summary>The pivot moved to where the player stands now (the world put back first).</summary>
    public static void Recentre() => _recentre = true;

    /// <summary>Once a frame (framework thread).</summary>
    public static void Update()
    {
        // The scene is brought to scale in the game's render function, just before it draws: after everything the
        // game moves by itself each frame (scenery on a path, things that turn), which would otherwise be drawn where
        // the game last put it. (Until that hook is there, or if it can't be made: here.)
        try
        {
            if(MathF.Abs(Wanted - 1f) > 1e-3f || Originals.Count > 0)
                ViewExperiment.EnsureRenderHook();
        }
        catch
        {
        }
        _viaRender = ViewExperiment.RenderHooked;
        _frame++;
        if(!_viaRender)
            UpdateScene();
        // the terrain: scaled where it's drawn (it has no place of its own to change)
        try
        {
            TerrainScale.Set(Current, _pivot, MathF.Abs(Current - 1f) > 1e-3f ? _tileWidth : 0f);
            // (which plates the game draws: all of them while scaled; looked up afresh now and then)
            if(TerrainScale.On ? ++_terrainTick >= 30 || _terrainWas == 0 : _terrainWas != 0)
            {
                _terrainTick = 0;
                _terrainWas = TerrainScale.On ? FindTerrain() : 0;
                TerrainScale.SetTerrain(_terrainWas);
            }
        }
        catch
        {
        }
    }

    private static int _terrainTick;
    private static nint _terrainWas;
    private static volatile bool _viaRender;
    private static int _frame;
    // Objects the game placed again since the last look (it moves them itself): while there are any, every frame.
    private static int _driven;

    /// <summary>The game's render function, before it draws (see <see cref="Update"/>).</summary>
    public static void OnRender()
    {
        if(_viaRender)
            UpdateScene();
    }

    // Objects Limber itself places every frame (a prop on a bone, the backdrop): never scaled. Marked by whoever places
    // them, each time; forgotten a couple of seconds after the last time.
    private static readonly Dictionary<nint, int> MineSeen = new();

    public static void Mine(nint sceneObject)
    {
        if(sceneObject == 0)
            return;
        lock(MineSeen)
            MineSeen[sceneObject] = _frame;
    }

    private static bool IsMine(nint sceneObject)
    {
        lock(MineSeen)
            return MineSeen.TryGetValue(sceneObject, out int at) && _frame - at < 120;
    }

    // The terrain plates' width here (0: no terrain), found on the scene walk.
    private static float _tileWidth;

    private static void UpdateScene()
    {
        try
        {
            ushort territory = (ushort)Limber.Plugin.ClientState.TerritoryType;
            if(territory != _territory)
            {
                // a new zone: the old objects are gone (never touched again), and so is the place it was centred on
                _territory = territory;
                Originals.Clear();
                Exempt.Clear();
                OccludersOff.Clear();
                Wanted = 1f;
                Current = 1f;
                _tileWidth = 0f;
                return;
            }
            float k = Math.Clamp(Wanted, 0.01f, 100f);
            bool on = MathF.Abs(k - 1f) > 1e-3f;
            if(!on && Originals.Count == 0)
            {
                Current = 1f;
                _recentre = false;
                if(Exempt.Count > 0)
                    Exempt.Clear();
                return;
            }
            if(_recentre)
            {
                _recentre = false;
                Sync(1f);
            }
            // every frame while it changes; otherwise now and then (objects that load in, or get placed again)
            bool changed = MathF.Abs(k - Current) > 1e-4f || (on && Originals.Count == 0);
            if(!changed && _driven == 0 && ++_tick < 20)
                return;
            _tick = 0;
            Sync(on ? k : 1f);
        }
        catch
        {
        }
    }

    // Everything under the scene's root, except characters (and what hangs on them: weapons, ornaments).
    private static List<nint> Walk()
    {
        var list = new List<nint>();
        var world = SceneWorld.Instance();
        if(world == null)
            return list;
        var stack = new Stack<(nint, int)>();
        stack.Push(((nint)world, 0));
        while(stack.Count > 0 && list.Count < 40000)
        {
            var (at, depth) = stack.Pop();
            var o = (SceneObject*)at;
            var first = o->ChildObject;
            var child = first;
            for(int n = 0; child != null && n < 40000; n++)
            {
                var type = child->GetObjectType();
                if(type != ObjectType.CharacterBase)
                {
                    list.Add((nint)child);
                    if(depth < 6 && child->ChildObject != null)
                        stack.Push(((nint)child, depth + 1));
                }
                child = child->NextSiblingObject;
                if(child == first)
                    break;
            }
        }
        return list;
    }

    // ---- Occlusion
    //
    // The game hides what it works out to be behind walls and buildings (its "occluders": it draws them into a small
    // depth picture on the CPU and tests everything's bounds against it). It does that from where the occluders'
    // meshes really are, so in a scaled world it hides things behind walls that are no longer there: objects
    // vanishing as the camera turns. While the world is scaled the occluders are taken off its list (with none, the
    // game skips the test), and put back at 1x.

    private static readonly List<nint> OccludersOff = new();
    public static int OccludersHeld => OccludersOff.Count;

    private static void Occlusion(bool scaled, HashSet<nint> alive)
    {
        var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager.Instance();
        if(cm == null)
            return;
        if(scaled)
        {
            if(cm->Occluders.Count == 0)
                return;
            foreach(var o in cm->Occluders.ToArray())
            {
                nint a = (nint)o.Value;
                if(a == 0)
                    continue;
                cm->RemoveOccluder((SceneDraw*)a);
                OccludersOff.Add(a);
            }
        }
        else if(OccludersOff.Count > 0)
        {
            // (only what's still in the scene: never hand the game a freed object)
            foreach(var a in OccludersOff)
                if(alive.Contains(a))
                    cm->AddOccluder((SceneDraw*)a);
            OccludersOff.Clear();
        }
    }

    /// <summary>Console "cull": where the game keeps what it needs to decide what's in view (research).</summary>
    public static string DescribeCulling()
    {
        var sb = new StringBuilder();
        var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Culling.CullingManager.Instance();
        if(cm == null)
            return "  no culling manager";
        nint objects = (nint)cm->Objects, mask = (nint)cm->ObjectSlotMask, visibility = (nint)cm->Visibility, grid = (nint)cm->CullingGrid;
        sb.Append($"  culling manager 0x{(nint)cm:X}: objects 0x{objects:X}, slot mask 0x{mask:X}, visibility 0x{visibility:X}, grid 0x{grid:X}\n");
        sb.Append($"  occluders now {cm->Occluders.Count} (held off by Limber: {OccludersOff.Count}); last frame: {cm->OccluderCount} drawn, {cm->OcclusionTestCount} tests, {cm->OccludedCount} hidden\n");
        if(grid != 0)
            sb.Append($"  grid: {*(ushort*)grid} cells at 0x{*(nint*)(grid + 8):X}, {*(byte*)(grid + 0x28)} levels\n");
        nint terrain = FindTerrain();
        if(terrain == 0)
            return sb.Append("  no terrain here\n").ToString();
        uint plates = *(uint*)(terrain + 0xA4);
        nint handles = *(nint*)(terrain + 0xC8);
        nint* list = *(nint**)(terrain + 0xB0);
        sb.Append($"  terrain 0x{terrain:X}: {plates} plates, their culling handles at 0x{handles:X}\n");
        for(int i = 0; handles != 0 && i < Math.Min(plates, 8u); i++)
        {
            ulong handle = *(ulong*)(handles + i * 16);
            nint plate = *(nint*)(handles + i * 16 + 8);
            uint slot = (uint)(handle & 0xFFFF);
            sb.Append($"    plate {i} 0x{plate:X}: handle 0x{handle:X16}, slot {slot}");
            if(objects != 0 && slot < 40960)
            {
                sb.Append($", object [{*(ulong*)(objects + slot * 16):X16} {*(ulong*)(objects + slot * 16 + 8):X16}]");
                if(visibility != 0)
                    sb.Append($", visibility [{*(uint*)(visibility + slot * 16):X8} {*(uint*)(visibility + slot * 16 + 4):X8} {*(uint*)(visibility + slot * 16 + 8):X8} {*(uint*)(visibility + slot * 16 + 12):X8}]");
            }
            if(plate != 0)
                sb.Append(string.Create(CultureInfo.InvariantCulture, $", centre ({*(float*)(plate + 0x20):0.#} {*(float*)(plate + 0x24):0.#} {*(float*)(plate + 0x28):0.#})"));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The scene's terrain object (0: none here).</summary>
    internal static nint FindTerrain()
    {
        foreach(var a in Walk())
            if(((SceneObject*)a)->GetObjectType() == ObjectType.Terrain)
                return a;
        return 0;
    }

    private static string Kind(ObjectType t) => t switch
    {
        ObjectType.BgObject => "bg",
        ObjectType.Terrain => "terrain",
        ObjectType.Light => "light",
        ObjectType.Decal => "decal",
        ObjectType.VfxObject => "vfx",
        ObjectType.EnvSpace or ObjectType.EnvLocation => "env",
        ObjectType.CullingBox => "cull",
        _ => "other",
    };

    private static bool Same(Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b) <= 1e-6f * (1f + b.LengthSquared());

    // The scene brought to scale k about the pivot (1: everything put back and forgotten).
    private static (int Moved, int Restored) Sync(float k)
    {
        bool on = MathF.Abs(k - 1f) > 1e-3f;
        var all = Walk();
        var alive = all.ToHashSet();
        // forget what's gone: never touch a freed object
        if(Originals.Count > 0)
            foreach(var gone in Originals.Keys.Where(a => !alive.Contains(a)).ToList())
                Originals.Remove(gone);
        if(Exempt.Count > 0)
            Exempt.RemoveWhere(a => !alive.Contains(a));
        if(Originals.Count == 0 && on)
        {
            var me = Limber.Core.ActorSkeleton.GetObject(0);
            if(me == null)
                return (0, 0);
            _pivot = new Vector3(me->Position.X, me->Position.Y, me->Position.Z);
        }
        int moved = 0, restored = 0, driven = 0;
        float tile = 0f;
        foreach(var a in all)
        {
            if(Exempt.Contains(a))
                continue;
            var o = (SceneObject*)a;
            var type = o->GetObjectType();
            if(type == ObjectType.Terrain && tile == 0f)
            {
                // (its first plate's width: +0xA4 how many plates, +0xB0 the list; a plate's width at +0x38)
                uint plates = *(uint*)(a + 0xA4);
                nint* list = *(nint**)(a + 0xB0);
                if(plates > 0 && list != null && list[0] != 0)
                    tile = *(ushort*)(list[0] + 0x38);
            }
            bool wanted = on && _kinds.Contains(Kind(type));
            bool ready = Ready(o, type);
            Vector3 position = o->Position, scale = o->Scale;
            if(!Originals.TryGetValue(a, out var s))
            {
                // (not ready yet: next time round; Limber's own, placed every frame: never)
                if(!wanted || !ready || IsMine(a))
                    continue;
                s = new Saved { Type = type, Position = position, Scale = scale, SetK = 1f, SetPosition = position, SetScale = scale };
                var rl = type == ObjectType.Light ? ((SceneLight*)a)->RenderLight : null;
                if(rl != null)
                {
                    s.Range = rl->Range;
                    s.Intensity = *(float*)((nint)rl + 0x34);
                    s.ShadowFar = rl->ShadowPlaneFar;
                    s.RangeMin = rl->MaxRange.Min;
                    s.RangeMax = rl->MaxRange.Max;
                }
                Originals[a] = s;
            }
            else if(!Same(position, s.SetPosition) || !Same(scale, s.SetScale))
            {
                // Someone placed it since. Limber's own (a prop just put on a bone): left where Limber has it. Else the
                // game (scenery it moves each frame, furniture moved in housing): where it is now is its real place.
                if(IsMine(a))
                {
                    Originals.Remove(a);
                    continue;
                }
                // (only the part that was changed: the part left alone still holds what was set, and taking that for its
                // real size would scale it again every time)
                driven++;
                if(!Same(position, s.SetPosition))
                    s.Position = position;
                if(!Same(scale, s.SetScale))
                    s.Scale = scale;
            }
            else
            {
                s.Resets = 0;
                if(wanted && MathF.Abs(s.SetK - k) < 1e-5f)
                    continue; // already there
            }
            float f = wanted ? k : 1f;
            o->Position = _pivot + (s.Position - _pivot) * f;
            o->Scale = s.Scale * f;
            var l = type == ObjectType.Light ? ((SceneLight*)a)->RenderLight : null;
            if(l != null && s.Range > 0f)
            {
                l->Range = s.Range * f;
                // (its brightness, the fourth number of its colour: a light k times nearer everything it lights is
                // 1 / k^2 as bright there, so the whole scene went glaring when scaled right down and dim scaled up)
                *(float*)((nint)l + 0x34) = s.Intensity * f * f;
                l->ShadowPlaneFar = s.ShadowFar * f;
                // (the game's "no limit" box stays as it is)
                if(s.RangeMax.X < 9999f)
                {
                    l->MaxRange.Min = s.RangeMin * f;
                    l->MaxRange.Max = s.RangeMax * f;
                }
            }
            // (transform changed; only where that field is known to be the flags: lights and effects keep something
            // else there)
            if(type == ObjectType.BgObject)
                o->ObjectFlags |= 2;
            if(ready)
            {
                var d = (SceneDraw*)a;
                d->UpdateTransforms(false);
                d->UpdateCulling();
            }
            s.SetPosition = o->Position;
            s.SetScale = o->Scale;
            s.SetK = f;
            if(wanted)
                moved++;
            else
            {
                Originals.Remove(a);
                restored++;
            }
        }
        _tileWidth = tile;
        _driven = driven;
        try
        {
            Occlusion(on, alive);
        }
        catch
        {
        }
        Current = Originals.Count > 0 ? k : 1f;
        return (moved, restored);
    }

    private static string V3(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"({v.X:0.##} {v.Y:0.##} {v.Z:0.##})");

    public static string Describe()
    {
        var all = Walk();
        var sb = new StringBuilder($"  {all.Count} scene objects (characters left out); scaled now: {Current:0.###} ({Originals.Count} moved, {Exempt.Count} left alone)\n");
        foreach(var g in all.GroupBy(a => ((SceneObject*)a)->GetObjectType()).OrderBy(g => g.Key))
        {
            sb.Append($"  {g.Key} ({Kind(g.Key)}): {g.Count()}\n");
            foreach(var a in g.Take(3))
            {
                var o = (SceneObject*)a;
                sb.Append($"    0x{a:X} at {V3(o->Position)} scale {V3(o->Scale)} flags 0x{o->ObjectFlags:X}");
                if(g.Key == ObjectType.Terrain)
                {
                    var t = (SceneTerrain*)a;
                    sb.Append($" plates {t->TerrainPlateCount} water {t->WaterPlateCount}");
                }
                if(g.Key == ObjectType.Light)
                {
                    var l = ((SceneLight*)a)->RenderLight;
                    if(l != null)
                        sb.Append(string.Create(CultureInfo.InvariantCulture, $" shape {l->LightShape} range {l->Range:0.##} maxrange {V3(l->MaxRange.Min)}..{V3(l->MaxRange.Max)}"));
                }
                sb.Append('\n');
            }
        }
        sb.Append($"  {_driven} moved by the game since the last look; {(_viaRender ? "kept up in the render function" : "kept up in the framework update")}\n");
        return sb.ToString();
    }

    /// <summary>Console: "wscale K [types=bg,terrain,...]".</summary>
    public static string Apply(string[] args)
    {
        if(args.Length < 1 || !float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float k) || k < 0.01f || k > 100f)
            return "  wscale needs a scale (0.01..100)";
        foreach(var a in args.Skip(1))
            if(a.StartsWith("types=", StringComparison.OrdinalIgnoreCase))
            {
                // other kinds: put back first
                Sync(1f);
                _kinds = a[6..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.ToLowerInvariant()).ToHashSet();
            }
        Wanted = k;
        var (moved, restored) = Sync(k);
        return string.Create(CultureInfo.InvariantCulture, $"  scaled {moved} objects {k:0.###}x about {V3(_pivot)}, put back {restored}, {Exempt.Count} left alone ({string.Join(",", _kinds)})");
    }

    /// <summary>Everything put back (plugin unload).</summary>
    public static void Reset()
    {
        Wanted = 1f;
        try
        {
            TerrainScale.Set(1f, _pivot, 0f);
        }
        catch
        {
        }
        if(Originals.Count > 0)
            try
            {
                Sync(1f);
            }
            catch
            {
            }
    }
}
