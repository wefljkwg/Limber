using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;

namespace Limber.Rig;

/// <summary>
/// An added actor's own copies of its model files. The game keeps one model in memory for everyone wearing the same
/// file, so two actors in the same body share one skin: what the soft body does to one shows on both. Here an actor
/// Limber added gets a temporary collection of its own in the mod manager, holding everything it's drawn with now,
/// with each model file pointed at a copy only it uses: the game loads those as separate models, and nothing is shared.
/// Only actors Limber added (never the player's own character); the collection is taken away again when the actor
/// goes, when Limber unloads, and when what the actor wears changes (then made again from what it wears).
/// </summary>
public static class OwnModels
{
    private sealed class State
    {
        public Guid Collection;
        public string Dir = "";
        public string Name = "";
        public long Made;
        public nint Draw;        // its draw object once it's been drawn with its own models (0: not settled yet)
        public int Models;
        public Guid Real;        // its own (real) collection, whose mods' animations it was given
        public string PlayedKey = ""; // those animations as they were then (to notice a mod turned on or off)
    }

    private static long _nextModLook;
    public static double LastLookMs;
    private static System.Threading.Tasks.Task<Dictionary<ushort, string>>? _modLook;

    // What a collection's mods put in place for animations and effects, as one string (sorted), to compare.
    private static string PlayedKeyOf(Guid collection)
    {
        var map = ModFiles.Effective(collection, ModFiles.Played, out _);
        return string.Join("\n", map.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => kv.Key + "=" + kv.Value));
    }

    // Every few seconds (in the background): has a mod been turned on or off (or changed) in an actor's own collection
    // since its copies were made? Then they're made again, so it plays the animations its mods give it now.
    private static void LookForModChanges(long now)
    {
        if (_modLook is { IsCompleted: true } done)
        {
            _modLook = null;
            try
            {
                foreach (var (index, key) in done.Result)
                    if (Own.TryGetValue(index, out var s) && key != s.PlayedKey)
                    {
                        Plugin.Log.Information($"Limber: own models: {s.Name}'s mods changed: made again");
                        Drop(index, true);
                    }
            }
            catch { }
        }
        if (_modLook != null || now < _nextModLook || Own.Count == 0)
            return;
        _nextModLook = now + 4000;
        // (the mod manager is asked here, on the game's thread; only reading the mods' files goes on in the background)
        var look = Own.Where(kv => kv.Value.Real != Guid.Empty).Select(kv => (kv.Key, kv.Value.Real)).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var keys = new Dictionary<ushort, string>();
        foreach (var (index, real) in look)
            try { keys[index] = PlayedKeyOf(real); } catch { }
        LastLookMs = sw.Elapsed.TotalMilliseconds;
        _modLook = System.Threading.Tasks.Task.FromResult(keys);
    }

    private static readonly Dictionary<ushort, State> Own = new();
    private static readonly Dictionary<ushort, long> NotBefore = new();
    private const string Tag = "LimberOwnModels";

    public static string Note { get; private set; } = "";
    public static bool Has(ushort index) => Own.ContainsKey(index);
    /// <summary>Files to try on an actor (game path -> file), put in its own collection over what it's drawn with
    /// (console: actor own extra INDEX LISTFILE). Only for actors Limber added.</summary>
    public static readonly Dictionary<ushort, Dictionary<string, string>> Extra = new();
    /// <summary>Meta changes to try with them (the mod manager's compressed form), as a second temporary mod.</summary>
    public static readonly Dictionary<ushort, string> ExtraManips = new();
    public static int Count => Own.Count;

    private static string Root => Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "own_models");

    private static string Real(string key) => key.TrimStart('|').Split('|').Last();

    /// <summary>The model files (as the game loads them) each of these characters is drawn with now.</summary>
    public static Dictionary<ushort, HashSet<string>> ModelsOf(ushort[] indices)
    {
        var result = new Dictionary<ushort, HashSet<string>>();
        if (indices.Length == 0)
            return result;
        var got = Plugin.PluginInterface.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc(indices);
        for (int i = 0; i < indices.Length && i < got.Length; i++)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (got[i] != null)
                foreach (var (actual, games) in got[i]!)
                {
                    string real = Real(actual);
                    if (real.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                        set.Add(real);
                }
            result[indices[i]] = set;
        }
        return result;
    }

    /// <summary>Gives the actor its own copies of its models (a redraw). False: see <see cref="Note"/>.</summary>
    public static bool Make(IGameObject actor, Func<string, byte[]?> readGameFile)
    {
        ushort index = actor.ObjectIndex;
        if (Own.ContainsKey(index))
            return true;
        try
        {
            var pi = Plugin.PluginInterface;
            var got = pi.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([index]);
            if (got.Length == 0 || got[0] == null || got[0]!.Count == 0)
            {
                Note = $"{actor.Name}: the mod manager doesn't know what it's drawn with yet.";
                return false;
            }
            string manips = "";
            try { manips = pi.GetIpcSubscriber<int, string>("Penumbra.GetMetaManipulations.V5").InvokeFunc(index); } catch { }
            string dir = Path.Combine(Root, $"{index}_{Environment.TickCount64}");
            Directory.CreateDirectory(dir);
            var redirects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int models = 0;
            foreach (var (actual, games) in got[0]!)
            {
                string real = Real(actual);
                bool rooted = Path.IsPathRooted(real);
                string target = real;
                if (real.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                {
                    // (its own copy: from the mod's file, or the game's own model written out)
                    string copy = Path.Combine(dir, $"{models:00}_{Path.GetFileName(real.Replace('/', Path.DirectorySeparatorChar))}");
                    if (rooted && File.Exists(real))
                        File.Copy(real, copy, true);
                    else
                    {
                        var bytes = rooted ? null : readGameFile(real);
                        if (bytes == null || bytes.Length == 0)
                            continue;
                        File.WriteAllBytes(copy, bytes);
                    }
                    target = copy;
                    models++;
                }
                else if (!rooted)
                    continue; // (the game's own file: nothing to say about it)
                foreach (var game in games)
                    redirects[game] = target;
            }
            if (Extra.TryGetValue(index, out var extra))
                foreach (var (game, file) in extra)
                    redirects[game] = file;
            // (and the animations its collection's mods put in place: those are loaded only when one plays, so the
            // list of what it was drawn with doesn't have them, and with its own collection it played the game's own:
            // modded emotes and paired animations came out as the originals)
            string played = "";
            Guid realOf = Guid.Empty;
            string playedKey = "";
            try
            {
                var (valid, _, (realCollection, _)) = pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
                if (valid && realCollection != Guid.Empty)
                {
                    realOf = realCollection;
                    try { playedKey = PlayedKeyOf(realCollection); } catch { }
                    int more = 0;
                    foreach (var (game, target) in ModFiles.Effective(realCollection, ModFiles.Played, out played))
                        if (redirects.TryAdd(game, target))
                            more++;
                    played = $"; {more} animation and effect files from its mods ({played})";
                }
            }
            catch (Exception e)
            {
                played = "; its mods' animations couldn't be read: " + e.Message;
            }
            if (models == 0)
            {
                Note = $"{actor.Name}: no model files found to copy.";
                try { Directory.Delete(dir, true); } catch { }
                return false;
            }
            Guid collection = CreateCollection($"Limber own models {index}");
            if (collection == Guid.Empty)
            {
                Note = "The mod manager wouldn't make a temporary collection.";
                try { Directory.Delete(dir, true); } catch { }
                return false;
            }
            int added = pi.GetIpcSubscriber<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5")
                .InvokeFunc(Tag, collection, redirects, manips ?? "", 0);
            if (ExtraManips.TryGetValue(index, out var em) && em.Length > 0)
            {
                int ex = pi.GetIpcSubscriber<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5")
                    .InvokeFunc(Tag + "Extra", collection, new Dictionary<string, string>(), em, 1);
                played += $"; extra meta changes: {ex} (0 = taken)";
            }
            int assigned = pi.GetIpcSubscriber<Guid, int, bool, int>("Penumbra.AssignTemporaryCollection.V5").InvokeFunc(collection, index, true);
            if (added != 0 || assigned != 0)
            {
                Note = $"{actor.Name}: the mod manager refused (files {added}, assigning {assigned}).";
                DeleteCollection(collection);
                try { Directory.Delete(dir, true); } catch { }
                return false;
            }
            Own[index] = new State { Collection = collection, Dir = dir, Name = actor.Name.TextValue, Made = Environment.TickCount64, Models = models, Real = realOf, PlayedKey = playedKey };
            Appearance.Redraw(index);
            Note = $"{actor.Name}: {models} model file(s) of its own ({redirects.Count} files in all{played}).";
            Plugin.Log.Information("Limber: own models: " + Note);
            return true;
        }
        catch (Exception e)
        {
            Note = "Own models: " + e.Message;
            Plugin.Log.Information(e, "Limber: own models");
            return false;
        }
    }

    private static Guid CreateCollection(string name)
    {
        var pi = Plugin.PluginInterface;
        try
        {
            var (ec, id) = pi.GetIpcSubscriber<string, string, (int, Guid)>("Penumbra.CreateTemporaryCollection.V6").InvokeFunc("Limber", name);
            if (ec == 0 && id != Guid.Empty)
                return id;
        }
        catch
        {
        }
        try
        {
            return pi.GetIpcSubscriber<string, Guid>("Penumbra.CreateTemporaryCollection.V5").InvokeFunc(name);
        }
        catch (Exception e)
        {
            Plugin.Log.Information(e, "Limber: own models: temporary collection");
            return Guid.Empty;
        }
    }

    private static void DeleteCollection(Guid id)
    {
        try { Plugin.PluginInterface.GetIpcSubscriber<Guid, int>("Penumbra.DeleteTemporaryCollection.V5").InvokeFunc(id); } catch { }
    }

    /// <summary>The actor back on the models everyone shares (a redraw, unless it's going anyway).</summary>
    public static void Drop(ushort index, bool redraw)
    {
        if (!Own.Remove(index, out var s))
            return;
        DeleteCollection(s.Collection);
        if (redraw)
            try { Appearance.Redraw(index); } catch { }
        // (its files: the game may still have them open for a moment; tried now, and whatever is left when Limber starts)
        try { Directory.Delete(s.Dir, true); } catch { }
        NotBefore[index] = Environment.TickCount64 + 3000;
    }

    public static void DropAll(bool redraw)
    {
        foreach (var index in Own.Keys.ToList())
            Drop(index, redraw);
    }

    /// <summary>Old copies left from before (Limber closed while they were in use).</summary>
    public static void CleanUp()
    {
        try
        {
            if (Directory.Exists(Root))
                foreach (var dir in Directory.GetDirectories(Root))
                    try { Directory.Delete(dir, true); } catch { }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Now and then (framework thread): actors Limber added that share a model file with another character with
    /// physics get their own; ones that are gone, or wear something else now, lose theirs (and get them again from
    /// what they wear, next time round).
    /// </summary>
    public static void Update(bool wanted, IReadOnlyList<ushort> added, IReadOnlyList<IGameObject> physics, Func<ushort, IGameObject?> at, Func<string, byte[]?> readGameFile)
    {
        long now = Environment.TickCount64;
        if (wanted)
            LookForModChanges(now);
        unsafe
        {
            foreach (var (index, s) in Own.ToList())
            {
                var o = at(index);
                var native = o != null ? (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address : null;
                if ((!wanted && !Extra.ContainsKey(index)) || o == null || o.Name.TextValue != s.Name || !added.Contains(index))
                {
                    Drop(index, wanted == false && o != null);
                    continue;
                }
                nint draw = native != null ? (nint)native->DrawObject : 0;
                if (s.Draw == 0)
                {
                    if (draw != 0 && now - s.Made > 2500)
                        s.Draw = draw;
                }
                else if (draw != 0 && draw != s.Draw)
                {
                    // (drawn anew since: what it wears may have changed, and its collection only knows the old files)
                    Plugin.Log.Information($"Limber: own models: {s.Name} was drawn anew, made again from what it wears now");
                    Drop(index, true);
                }
            }
        }
        if (!wanted || added.Count == 0 || physics.Count < 2)
            return;
        var candidates = physics.Where(p => added.Contains(p.ObjectIndex) && !Own.ContainsKey(p.ObjectIndex)
            && (!NotBefore.TryGetValue(p.ObjectIndex, out var t) || now >= t)).ToList();
        if (candidates.Count == 0)
            return;
        Dictionary<ushort, HashSet<string>> models;
        try
        {
            models = ModelsOf(physics.Select(p => p.ObjectIndex).ToArray());
        }
        catch
        {
            return;
        }
        foreach (var c in candidates)
        {
            if (!models.TryGetValue(c.ObjectIndex, out var mine) || mine.Count == 0)
                continue;
            bool shared = physics.Any(p => p.ObjectIndex != c.ObjectIndex && models.TryGetValue(p.ObjectIndex, out var theirs) && theirs.Overlaps(mine));
            if (!shared)
                continue;
            NotBefore[c.ObjectIndex] = now + 5000;
            if (Make(c, readGameFile))
                models[c.ObjectIndex] = new HashSet<string>(); // (no longer shares anything)
        }
    }
}
