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

namespace Limber.Gpu;

/// <summary>
/// Research: the world made bigger or smaller around the characters (who stay as they are). Not a camera trick: the
/// scene's own objects (furniture and buildings, terrain, lights, decals) are moved and scaled about a point (the
/// player's feet), so the game draws, shadows and lights a world that really is that size.
///
/// Research console:
///   scene                     what the scene holds (counts by kind, a few of each)
///   wscale K [types=...]      everything of those kinds scaled K times about the player (K = 1: put back)
///                             types: bg, terrain, light, decal, vfx, env, cull, other (default bg,terrain,light,decal)
/// </summary>
public static unsafe class WorldScale
{
    private sealed class Saved
    {
        public ObjectType Type;
        public Vector3 Position, Scale;
        public float Range, ShadowFar;
        public Vector3 RangeMin, RangeMax;
    }

    private static readonly Dictionary<nint, Saved> Originals = new();
    private static Vector3 _pivot;
    public static float Current = 1f;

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

    private static string V3(Vector3 v) => string.Create(CultureInfo.InvariantCulture, $"({v.X:0.##} {v.Y:0.##} {v.Z:0.##})");

    public static string Describe()
    {
        var all = Walk();
        var sb = new StringBuilder($"  {all.Count} scene objects (characters left out); scaled now: {Current:0.###} ({Originals.Count} moved)\n");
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
        return sb.ToString();
    }

    /// <summary>Console: "wscale K [types=bg,terrain,...]".</summary>
    public static string Apply(string[] args)
    {
        if(args.Length < 1 || !float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float k) || k < 0.01f || k > 100f)
            return "wscale needs a scale (0.01..100)";
        var kinds = new HashSet<string> { "bg", "terrain", "light", "decal" };
        foreach(var a in args.Skip(1))
            if(a.StartsWith("types=", StringComparison.OrdinalIgnoreCase))
                kinds = a[6..].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.ToLowerInvariant()).ToHashSet();
        var all = Walk();
        var alive = all.ToHashSet();
        // forget what's gone (a zone change): never touch a freed object
        foreach(var gone in Originals.Keys.Where(a => !alive.Contains(a)).ToList())
            Originals.Remove(gone);
        if(Originals.Count == 0)
        {
            var me = Limber.Core.ActorSkeleton.GetObject(0);
            if(me == null)
                return "no player";
            _pivot = new Vector3(me->Position.X, me->Position.Y, me->Position.Z);
        }
        int moved = 0, restored = 0;
        foreach(var a in all)
        {
            var o = (SceneObject*)a;
            var type = o->GetObjectType();
            bool wanted = kinds.Contains(Kind(type)) && MathF.Abs(k - 1f) > 1e-4f;
            if(!Originals.TryGetValue(a, out var s))
            {
                if(!wanted)
                    continue;
                s = new Saved { Type = type, Position = o->Position, Scale = o->Scale };
                var rl = type == ObjectType.Light ? ((SceneLight*)a)->RenderLight : null;
                if(rl != null)
                {
                    s.Range = rl->Range;
                    s.ShadowFar = rl->ShadowPlaneFar;
                    s.RangeMin = rl->MaxRange.Min;
                    s.RangeMax = rl->MaxRange.Max;
                }
                Originals[a] = s;
            }
            float f = wanted ? k : 1f;
            o->Position = _pivot + (s.Position - _pivot) * f;
            o->Scale = s.Scale * f;
            var l = type == ObjectType.Light ? ((SceneLight*)a)->RenderLight : null;
            if(l != null && s.Range > 0f)
            {
                l->Range = s.Range * f;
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
            var d = (SceneDraw*)a;
            d->UpdateTransforms(false);
            d->UpdateCulling();
            if(wanted)
                moved++;
            else
            {
                Originals.Remove(a);
                restored++;
            }
        }
        Current = Originals.Count > 0 ? k : 1f;
        return string.Create(CultureInfo.InvariantCulture, $"  scaled {moved} objects {k:0.###}x about {V3(_pivot)}, put back {restored} ({string.Join(",", kinds)})");
    }

    /// <summary>Everything put back (plugin unload).</summary>
    public static void Reset()
    {
        if(Originals.Count > 0)
            try
            {
                Apply(["1"]);
            }
            catch
            {
            }
    }
}
