using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Limber.Rig;

/// <summary>
/// The files a mod-manager collection puts in place, read from its mods' own folders: each enabled mod (its priority,
/// its chosen options, inherited settings included) and what its default files and chosen options redirect. Only the
/// files a filter wants (for an added actor's own collection: animations and their effects, which the actor loads only
/// when they play, so the list of what it was drawn with didn't have them).
/// </summary>
public static class ModFiles
{
    public static Dictionary<string, string> Effective(Guid collection, Func<string, bool> want, out string note)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        note = "";
        var pi = Plugin.PluginInterface;
        string root = pi.GetIpcSubscriber<string>("Penumbra.GetModDirectory").InvokeFunc();
        var mods = pi.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList").InvokeFunc();
        var settings = pi.GetIpcSubscriber<Guid, string, string, bool, (int, (bool, int, Dictionary<string, List<string>>, bool)?)>("Penumbra.GetCurrentModSettings.V5");
        var on = new List<(int Priority, string Dir, Dictionary<string, List<string>> Options)>();
        foreach (var (dir, name) in mods)
        {
            try
            {
                var (ec, s) = settings.InvokeFunc(collection, dir, name, false);
                if (ec != 0 || s is not { } st || !st.Item1)
                    continue;
                on.Add((st.Item2, dir, st.Item3 ?? new()));
            }
            catch
            {
            }
        }
        int files = 0, failed = 0;
        // (lowest priority first: a higher one's file put over it)
        foreach (var (_, dir, options) in on.OrderBy(m => m.Priority))
        {
            try
            {
                foreach (var (game, target) in OfMod(Path.Combine(root, dir), options, want))
                {
                    result[game] = target;
                    files++;
                }
            }
            catch
            {
                failed++;
            }
        }
        note = $"{on.Count} mods on, {result.Count} files{(failed > 0 ? $", {failed} mods unreadable" : "")}";
        return result;
    }

    private static IEnumerable<(string Game, string Target)> OfMod(string modDir, Dictionary<string, List<string>> chosen, Func<string, bool> want)
    {
        var parts = new List<(int Priority, JsonElement Container)>();
        var docs = new List<JsonDocument>();
        try
        {
            // (two ways a mod keeps its options: everything in meta.json, as the mod manager now writes them, or a
            // default_mod.json and a group_*.json per group, as it used to)
            var groups = new List<JsonElement>();
            string meta = Path.Combine(modDir, "meta.json");
            if (File.Exists(meta))
            {
                var d = JsonDocument.Parse(File.ReadAllText(meta));
                docs.Add(d);
                if (d.RootElement.TryGetProperty("DefaultData", out var dd) && dd.ValueKind == JsonValueKind.Object)
                    parts.Add((int.MinValue, dd));
                if (d.RootElement.TryGetProperty("Groups", out var gs) && gs.ValueKind == JsonValueKind.Array)
                    groups.AddRange(gs.EnumerateArray());
            }
            string def = Path.Combine(modDir, "default_mod.json");
            if (File.Exists(def))
            {
                var d = JsonDocument.Parse(File.ReadAllText(def));
                docs.Add(d);
                parts.Add((int.MinValue, d.RootElement));
            }
            foreach (var file in Directory.GetFiles(modDir, "group_*.json"))
            {
                var d = JsonDocument.Parse(File.ReadAllText(file));
                docs.Add(d);
                groups.Add(d.RootElement);
            }
            foreach (var g in groups)
            {
                string name = g.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                if (!chosen.TryGetValue(name, out var picked) || picked.Count == 0)
                    continue;
                int gp = g.TryGetProperty("Priority", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                if (!g.TryGetProperty("Options", out var opts) || opts.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var o in opts.EnumerateArray())
                {
                    string on = o.TryGetProperty("Name", out var on0) ? on0.GetString() ?? "" : "";
                    if (!picked.Contains(on))
                        continue;
                    int op = o.TryGetProperty("Priority", out var p2) && p2.ValueKind == JsonValueKind.Number ? p2.GetInt32() : 0;
                    parts.Add((gp * 1000 + op, o));
                }
            }
            var list = new List<(string, string)>();
            foreach (var (_, c) in parts.OrderBy(x => x.Priority))
            {
                if (c.TryGetProperty("Files", out var fs) && fs.ValueKind == JsonValueKind.Object)
                    foreach (var f in fs.EnumerateObject())
                    {
                        string rel = f.Value.GetString() ?? "";
                        if (rel.Length == 0 || !want(f.Name))
                            continue;
                        list.Add((f.Name.Replace('\\', '/'), Path.Combine(modDir, rel.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar))));
                    }
                if (c.TryGetProperty("FileSwaps", out var sw) && sw.ValueKind == JsonValueKind.Object)
                    foreach (var f in sw.EnumerateObject())
                    {
                        string to = f.Value.GetString() ?? "";
                        if (to.Length == 0 || !want(f.Name))
                            continue;
                        list.Add((f.Name.Replace('\\', '/'), to.Replace('\\', '/')));
                    }
            }
            return list;
        }
        finally
        {
            foreach (var d in docs)
                d.Dispose();
        }
    }

    /// <summary>Files an actor loads only when it plays something: animations, their timelines, effects and sounds.</summary>
    public static bool Played(string gamePath)
    {
        string ext = Path.GetExtension(gamePath).ToLowerInvariant();
        return ext is ".pap" or ".tmb" or ".avfx" or ".atex" or ".scd" or ".atch";
    }
}
