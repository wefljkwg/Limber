using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Limber.Core;

namespace Limber.Rig;

/// <summary>One measurement (the Measure page): from a bone of a character to a bone of the same or another one.</summary>
[Serializable]
public sealed class MeasureLine
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string FromCharacter { get; set; } = "";
    public string FromBone { get; set; } = "j_kao";
    public string ToCharacter { get; set; } = "";
    public string ToBone { get; set; } = MeasureService.Root;
    /// <summary>Its line is drawn in the game.</summary>
    public bool Show { get; set; } = true;
}

/// <summary>
/// The Measure page's numbers: where each measurement's two bones are in the world this frame (read on the framework
/// thread, shown by the page and drawn as lines over the game).
/// </summary>
public sealed class MeasureService
{
    /// <summary>Instead of a bone: where the character stands (its feet, on the ground).</summary>
    public const string Root = "(root)";

    public readonly record struct Result(Vector3 A, Vector3 B, bool Ok, string Why);

    private readonly SkeletonInfoCache _cache = new();
    private readonly ConcurrentDictionary<Guid, Result> _results = new();
    private readonly ConcurrentDictionary<string, string[]> _bones = new(StringComparer.Ordinal);
    private int _frame;

    public Result Of(Guid id) => _results.TryGetValue(id, out var r) ? r : new Result(default, default, false, "not measured yet");

    /// <summary>Every bone of a character seen by a measurement (body, face, hair and worn skeletons), by its name.</summary>
    public string[] BonesOf(string character) => _bones.TryGetValue(character, out var b) ? b : Array.Empty<string>();

    /// <summary>Characters whose bone lists are wanted (the page asks for the ones in its lists).</summary>
    public readonly ConcurrentDictionary<string, byte> Wanted = new(StringComparer.Ordinal);

    /// <summary>Framework thread.</summary>
    public void Update(IObjectTable objects, List<MeasureLine>? lines)
    {
        if ((lines == null || lines.Count == 0) && Wanted.IsEmpty)
        {
            if (!_results.IsEmpty)
                _results.Clear();
            return;
        }
        _frame++;
        var found = new Dictionary<string, IGameObject>(StringComparer.Ordinal);
        IGameObject? Find(string name)
        {
            if (name.Length == 0)
                return null;
            if (found.TryGetValue(name, out var o))
                return o;
            foreach (var obj in objects)
                if (obj is ICharacter && obj.Address != 0 && obj.Name.TextValue == name)
                {
                    found[name] = obj;
                    return obj;
                }
            return null;
        }
        (Vector3, string?) Where(string character, string bone)
        {
            var obj = Find(character);
            if (obj == null)
                return (default, $"{(character.Length == 0 ? "no character chosen" : character + " isn't here")}");
            if (!ActorSkeleton.TryGet(obj.Address, obj.ObjectIndex, _cache, out var sk))
                return (default, $"{character} isn't drawn yet");
            if (bone == Root)
                return (sk.RootPosition, null);
            if (!sk.TryGetDrawnWorldFrame(bone, _cache, out var f) || !MathUtil.IsFinite(f.Position))
                return (default, $"{character} has no bone \"{bone}\"");
            return (f.Position, null);
        }
        var live = new HashSet<Guid>();
        if (lines != null)
            foreach (var line in lines.ToArray())
            {
                live.Add(line.Id);
                var (a, whyA) = Where(line.FromCharacter, line.FromBone);
                var (b, whyB) = Where(line.ToCharacter, line.ToBone);
                _results[line.Id] = new Result(a, b, whyA == null && whyB == null, whyA ?? whyB ?? "");
                Wanted[line.FromCharacter] = 0;
                Wanted[line.ToCharacter] = 0;
            }
        foreach (var id in _results.Keys)
            if (!live.Contains(id))
                _results.TryRemove(id, out _);
        // (the bone lists: now and then, they only change with what's worn)
        if (_frame % 30 == 1)
            foreach (var name in Wanted.Keys)
            {
                var obj = Find(name);
                if (obj != null && ActorSkeleton.TryGet(obj.Address, obj.ObjectIndex, _cache, out var sk))
                {
                    var names = sk.AllBoneNames(_cache);
                    Array.Sort(names, StringComparer.Ordinal);
                    _bones[name] = names;
                }
            }
    }
}
