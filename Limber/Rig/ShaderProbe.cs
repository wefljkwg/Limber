using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Limber.Rig;

/// <summary>
/// The research console's "shaders" command: lets a test change a character's appearance the ways a player does (gear,
/// customize, a redraw, a mod or mod option switched, a Glamourer design) and see what the Shaders page's material
/// copies did about it. The character's look can be kept first and put back after.
/// </summary>
public static class ShaderProbe
{
    private static AppearanceData? _kept;
    private static string? _glamKept;
    private static List<ShaderLook>? _saved;
    private static (bool Own, Guid Id)? _collBefore;

    private static T Ipc<T>(Func<T> call) => call();

    public static string Run(string[] a, Dalamud.Plugin.Services.IObjectTable objects, Shaders shaders)
    {
        string what = a.Length > 0 ? a[0].ToLowerInvariant() : "";
        string rest = a.Length > 1 ? string.Join(' ', a.Skip(1)) : "";
        var me = objects[0];
        if (me == null)
            return "  no character";
        nint address = me.Address;
        ushort index = me.ObjectIndex;
        var pi = Plugin.PluginInterface;
        try
        {
            switch (what)
            {
                case "":
                    return shaders.Describe();
                case "check":
                    Shaders.CheckOn = !rest.Equals("off", StringComparison.OrdinalIgnoreCase);
                    return $"  check {(Shaders.CheckOn ? "on" : "OFF (as before the fix)")}";
                case "save":
                    _saved = shaders.Looks.Select(l => l.Clone()).ToList();
                    return $"  {_saved.Count} looks saved";
                case "restore":
                {
                    if (_saved == null)
                        return "  nothing saved";
                    var list = shaders.Looks;
                    list.Clear();
                    list.AddRange(_saved.Select(l => l.Clone()));
                    return $"  {list.Count} looks put back";
                }
                case "reset":
                {
                    // Look 0 (made for this character if there's none): everything at its default, on, Part All.
                    var list = shaders.Looks;
                    while (list.Count > 1)
                        list.RemoveAt(list.Count - 1);
                    if (list.Count == 0)
                        list.Add(new ShaderLook());
                    list[0] = new ShaderLook { Character = me.Name.TextValue, Enabled = true, Part = "All" };
                    return "  look 0 reset (defaults, on, All)";
                }
                case "drop":
                {
                    // shaders drop N: remove look N
                    var list = shaders.Looks;
                    int n = int.Parse(rest);
                    if (n < 0 || n >= list.Count)
                        return $"  no look {n}";
                    list.RemoveAt(n);
                    return $"  look {n} removed ({list.Count} left)";
                }
                case "add":
                {
                    // A second look for this character for one part: shaders add PART
                    var list = shaders.Looks;
                    list.Add(new ShaderLook { Character = me.Name.TextValue, Enabled = true, Part = rest.Length > 0 ? rest : "Skin" });
                    return $"  look {list.Count - 1} added for {list[^1].Part}";
                }
                case "set":
                {
                    // shaders set [N:]FIELD VALUE [VALUE...]  (colours: 3 or 4 numbers)
                    if (a.Length < 3)
                        return "  shaders set [N:]FIELD VALUE...";
                    var list = shaders.Looks;
                    int n = 0;
                    string field = a[1];
                    int colon = field.IndexOf(':');
                    if (colon > 0)
                    {
                        n = int.Parse(field[..colon]);
                        field = field[(colon + 1)..];
                    }
                    if (n >= list.Count)
                        return $"  no look {n}";
                    var prop = typeof(ShaderLook).GetProperty(field, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
                    if (prop == null)
                        return "  fields: " + string.Join(", ", typeof(ShaderLook).GetProperties().Select(x => x.Name));
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    object value = prop.PropertyType == typeof(float[]) ? a.Skip(2).Select(x => float.Parse(x, inv)).ToArray()
                        : prop.PropertyType == typeof(float) ? float.Parse(a[2], inv)
                        : prop.PropertyType == typeof(bool) ? bool.Parse(a[2])
                        : prop.PropertyType == typeof(string) ? (a[2] == "-" ? "" : string.Join(' ', a.Skip(2)))
                        : throw new InvalidOperationException("can't set a " + prop.PropertyType.Name);
                    prop.SetValue(list[n], value);
                    return $"  look {n}: {prop.Name} = {(value is float[] f ? string.Join(",", f) : value)}";
                }
                case "detail":
                {
                    // shaders detail N on|off | N add FILE [STRENGTH] | N clear | N FIELD VALUE | N maps: look N's skin detail
                    var list = shaders.Looks;
                    if (a.Length < 3 || !int.TryParse(a[1], out int dn) || dn >= list.Count)
                        return "  " + SkinDetailBaker.Status + "\n  " + SkinDetailBaker.Describe();
                    var det = list[dn].Detail ??= new SkinDetail();
                    if (a[2] is "on" or "off")
                        det.On = a[2] == "on";
                    else if (a[2] == "maps")
                        return "  " + string.Join("\n  ", SkinDetailBaker.MapsFor(list[dn].Character ?? ""));
                    else if (a[2] == "clear")
                        det.Layers.Clear();
                    else if (a[2] == "add" && a.Length > 3)
                    {
                        bool has = a.Length > 4 && float.TryParse(a[^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float st);
                        det.Layers.Add(new SkinDetailLayer { File = string.Join(' ', a[3..(has ? ^1 : ^0)]), Strength = has ? float.Parse(a[^1], System.Globalization.CultureInfo.InvariantCulture) : 1f });
                    }
                    else if (a.Length > 3 && typeof(SkinDetail).GetProperty(a[2], System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase) is { } dp && dp.PropertyType == typeof(float))
                        dp.SetValue(det, float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture));
                    return $"  look {dn} detail: {det.Key()} {det.Stamp()}; {SkinDetailBaker.Status}";
                }
                case "fx":
                {
                    // shaders fx [N:]add NAME | [N:]clear | list
                    var list = shaders.Looks;
                    string sub = a.Length > 1 ? a[1] : "list";
                    int n = 0;
                    int colon = sub.IndexOf(':');
                    if (colon > 0)
                    {
                        n = int.Parse(sub[..colon]);
                        sub = sub[(colon + 1)..];
                    }
                    if (sub == "list")
                        return "  " + string.Join(", ", MaterialFx.Defs.Select(d => d.Name));
                    if (n >= list.Count)
                        return $"  no look {n}";
                    if (sub == "clear")
                    {
                        list[n].Fx = new();
                        return $"  look {n}: material effects cleared";
                    }
                    string name = a.Length > 2 ? string.Join(' ', a.Skip(2)) : "";
                    if (name.StartsWith('#'))
                    {
                        (list[n].Fx ??= new()).Add(new MaterialFx { Kind = name });
                        return $"  look {n}: test effect {name} added";
                    }
                    var def = MaterialFx.Defs.FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                              ?? MaterialFx.Defs.FirstOrDefault(d => d.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase));
                    if (def == null)
                        return $"  no material effect \"{name}\"";
                    (list[n].Fx ??= new()).Add(MaterialFx.New(def));
                    return $"  look {n}: {def.Name} added ({list[n].Fx.Count} on it)";
                }
                case "coll":
                {
                    // shaders coll: the collections and this character's; shaders coll NAME: set as the Appearance page
                    // does (then drawn again the game's way); shaders coll back: as it was before the first change.
                    var all = pi.GetIpcSubscriber<Dictionary<Guid, string>>("Penumbra.GetCollections.V5").InvokeFunc();
                    var (_, individual, effective) = pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
                    if (rest.Length == 0)
                        return $"  now: {effective.Item2}{(individual ? " (its own)" : " (not its own)")}; collections: " + string.Join(", ", all.Values.OrderBy(v => v));
                    var set = pi.GetIpcSubscriber<int, Guid?, bool, bool, (int, (Guid, string)?)>("Penumbra.SetCollectionForObject.V5");
                    Guid? to;
                    if (rest.Equals("back", StringComparison.OrdinalIgnoreCase))
                    {
                        if (_collBefore == null)
                            return "  nothing to go back to";
                        to = _collBefore.Value.Own ? _collBefore.Value.Id : null;
                        _collBefore = null;
                    }
                    else
                    {
                        var hit = all.Where(c => c.Value.Equals(rest, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (hit.Count != 1)
                            return $"  {hit.Count} collections named \"{rest}\"";
                        _collBefore ??= (individual, effective.Item1);
                        to = hit[0].Key;
                    }
                    var (ec, _) = set.InvokeFunc(index, to, true, true);
                    Appearance.RedrawNative(index);
                    return $"  collection {(to == null ? "(its own taken off)" : all[to.Value])}: result {ec}; drawn again";
                }
                case "views":
                    Limber.Gpu.EffectRenderer.CheckViews = !rest.Equals("off", StringComparison.OrdinalIgnoreCase);
                    return $"  effects' view check {(Limber.Gpu.EffectRenderer.CheckViews ? "on" : "OFF (as before the fix)")}";
                case "outfit":
                    return "  " + Appearance.PutOn(address, index, rest.ToLowerInvariant() switch
                    {
                        "npc" => Appearance.Outfit.NpcSmallclothes,
                        "emperors" or "emperor" => Appearance.Outfit.Emperors,
                        _ => Appearance.Outfit.Smallclothes,
                    });
                case "spoil":
                    return $"  {Shaders.Spoil()} copies marked as made from another file";
                case "resolve":
                {
                    var sb = new StringBuilder();
                    void Try(string label, Func<string> f)
                    {
                        try { sb.AppendLine($"    {label}: {f()}"); }
                        catch (Exception e) { sb.AppendLine($"    {label}: {e.GetType().Name}: {e.Message}"); }
                    }
                    Try("object", () => pi.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath").InvokeFunc(rest, index));
                    Try("player", () => pi.GetIpcSubscriber<string, string>("Penumbra.ResolvePlayerPath").InvokeFunc(rest));
                    Try("default", () => pi.GetIpcSubscriber<string, string>("Penumbra.ResolveDefaultPath").InvokeFunc(rest));
                    return sb.ToString().TrimEnd();
                }
                case "redraw":
                    Appearance.RedrawNative(index);
                    return "  drawn again";
                case "keep":
                    _kept = Appearance.Read(address, index);
                    return _kept == null ? "  couldn't read the look" : "  look kept (gear " + string.Join(" ", _kept.Gear.Select(g => (g & 0xFFFF).ToString())) + ")";
                case "back":
                    return _kept == null ? "  nothing kept" : "  " + Appearance.Apply(address, index, _kept);
                case "gear":
                {
                    var look = Appearance.Read(address, index);
                    if (look == null)
                        return "  couldn't read the look";
                    if (a.Length < 3)
                    {
                        var sb = new StringBuilder();
                        for (int i = 0; i < 10; i++)
                            sb.AppendLine($"  {i} {Appearance.GearSlots[i],-11} model {look.Gear[i] & 0xFFFF} variant {(look.Gear[i] >> 16) & 0xFF} dyes {(look.Gear[i] >> 24) & 0xFF} {(look.Gear[i] >> 32) & 0xFF}");
                        return sb.ToString().TrimEnd();
                    }
                    int slot = int.Parse(a[1]);
                    ulong was = look.Gear[slot];
                    byte B(int i, int shift) => a.Length > i ? byte.Parse(a[i]) : (byte)((was >> shift) & 0xFF);
                    Appearance.SetGear(address, index, slot, ushort.Parse(a[2]), a.Length > 3 ? byte.Parse(a[3]) : (byte)1, B(4, 24), B(5, 32));
                    return $"  {Appearance.GearSlots[slot]}: model {was & 0xFFFF} -> {a[2]}";
                }
                case "custom":
                {
                    var look = Appearance.Read(address, index);
                    if (look == null)
                        return "  couldn't read the look";
                    if (a.Length < 3)
                        return "  " + string.Join(" ", look.Customize.Select((v, i) => $"{i}:{v}"))
                               + "\n  (" + string.Join(", ", Appearance.CustomizeFields.Select(f => $"{f.Index} {f.Name}")) + ")";
                    // (pairs: INDEX VALUE [INDEX VALUE...], put on together, as the page does: race and clan go together)
                    var said = new List<string>();
                    for (int k = 1; k + 1 < a.Length; k += 2)
                    {
                        int at = int.Parse(a[k]);
                        said.Add($"{at}: {look.Customize[at]} -> {a[k + 1]}");
                        look.Customize[at] = byte.Parse(a[k + 1]);
                    }
                    return $"  customize {string.Join(", ", said)}; " + Appearance.Apply(address, index, look, true, false, false);
                }
                case "mtrl":
                {
                    // What the character draws now: each material's game path and the file behind it.
                    var got = pi.GetIpcSubscriber<ushort[], Dictionary<string, HashSet<string>>?[]>("Penumbra.GetGameObjectResourcePaths.V5").InvokeFunc([index]);
                    var sb = new StringBuilder();
                    int mods = 0, game = 0;
                    if (got.Length > 0 && got[0] != null)
                        foreach (var (real, paths) in got[0]!.OrderBy(g => g.Key))
                            foreach (var path in paths.Where(p => p.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)))
                            {
                                bool mod = System.IO.Path.IsPathRooted(real);
                                if (mod) mods++; else game++;
                                if (mod || rest == "all")
                                    sb.AppendLine($"    {path} <- {(mod ? real : "game")}");
                            }
                    sb.Append($"  {mods} materials from mods, {game} from the game{(rest == "all" ? "" : " (\"shaders mtrl all\" lists those too)")}");
                    return sb.ToString();
                }
                case "mods":
                {
                    // Mods by folder name (TEXT narrows the list), and whether each is on in this character's collection.
                    var list = pi.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList").InvokeFunc();
                    var (_, _, collection) = pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
                    var sb = new StringBuilder($"  collection: {collection.Item2}; {list.Count} mods\n");
                    int shown = 0;
                    foreach (var (dir, name) in list.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        if (rest.Length > 0 && !dir.Contains(rest, StringComparison.OrdinalIgnoreCase) && !name.Contains(rest, StringComparison.OrdinalIgnoreCase))
                            continue;
                        string state = "?";
                        try
                        {
                            var (ec, settings) = pi.GetIpcSubscriber<Guid, string, string, bool, (int, (bool, int, Dictionary<string, List<string>>, bool)?)>("Penumbra.GetCurrentModSettings.V5")
                                .InvokeFunc(collection.Item1, dir, "", false);
                            state = settings is { } st ? (st.Item1 ? "ON " : "off") + (st.Item3.Count > 0 ? " [" + string.Join("; ", st.Item3.Select(o => o.Key + " = " + string.Join("+", o.Value))) + "]" : "") : "unset";
                        }
                        catch (Exception e)
                        {
                            state = "? (" + e.Message + ")";
                        }
                        if (++shown <= 60)
                            sb.AppendLine($"    {dir}  ({name})  {state}");
                    }
                    sb.Append($"  {shown} shown{(shown > 60 ? " (first 60 listed: narrow with text)" : "")}");
                    return sb.ToString();
                }
                case "mod":
                {
                    // shaders mod on|off FOLDER
                    bool on = a.Length > 1 && a[1].Equals("on", StringComparison.OrdinalIgnoreCase);
                    string dir = a.Length > 2 ? string.Join(' ', a.Skip(2)) : "";
                    var (_, _, collection) = pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
                    int ec = pi.GetIpcSubscriber<Guid, string, string, bool, int>("Penumbra.TrySetMod.V5").InvokeFunc(collection.Item1, dir, "", on);
                    return $"  {dir} {(on ? "on" : "off")} in {collection.Item2}: result {ec} (0 = done, 1 = already so)";
                }
                case "reload":
                {
                    // shaders reload FOLDER: the mod read again from its folder (new options, changed files)
                    string dir = string.Join(' ', a.Skip(1));
                    int ec = pi.GetIpcSubscriber<string, string, int>("Penumbra.ReloadMod.V5").InvokeFunc(dir, "");
                    return $"  {dir} reloaded: result {ec} (0 = done)";
                }
                case "opt":
                {
                    // shaders opt FOLDER | GROUP | OPTION
                    var p = rest.Split('|').Select(x => x.Trim()).ToArray();
                    if (p.Length == 1 && p[0].Length > 0)
                    {
                        var avail = pi.GetIpcSubscriber<string, string, IReadOnlyDictionary<string, (string[], int)>?>("Penumbra.GetAvailableModSettings.V5").InvokeFunc(p[0], "");
                        return avail == null ? "  no such mod" : string.Join("\n", avail.Select(g => $"    {g.Key}: {string.Join(" / ", g.Value.Item1)}"));
                    }
                    if (p.Length < 3)
                        return "  shaders opt FOLDER | GROUP | OPTION   (FOLDER alone lists its groups)";
                    var (_, _, collection) = pi.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5").InvokeFunc(index);
                    int ec = pi.GetIpcSubscriber<Guid, string, string, string, string, int>("Penumbra.TrySetModSetting.V5").InvokeFunc(collection.Item1, p[0], "", p[1], p[2]);
                    return $"  {p[0]}: {p[1]} = {p[2]}: result {ec} (0 = done, 1 = already so)";
                }
                case "glam":
                {
                    string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "";
                    string arg = a.Length > 2 ? string.Join(' ', a.Skip(2)) : "";
                    switch (sub)
                    {
                        case "":
                        case "list":
                        {
                            var designs = pi.GetIpcSubscriber<Dictionary<Guid, string>>("Glamourer.GetDesignList.V2").InvokeFunc();
                            return $"  {designs.Count} designs: " + string.Join(", ", designs.Values.OrderBy(v => v).Where(v => arg.Length == 0 || v.Contains(arg, StringComparison.OrdinalIgnoreCase)).Take(80));
                        }
                        case "version":
                        {
                            var sb = new StringBuilder();
                            try { sb.Append("  ApiVersion.V2: " + pi.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersion.V2").InvokeFunc()); }
                            catch (Exception e) { sb.Append("  ApiVersion.V2: " + e.Message); }
                            try { sb.Append("\n  ApiVersions: " + pi.GetIpcSubscriber<(int, int)>("Glamourer.ApiVersions").InvokeFunc()); }
                            catch (Exception e) { sb.Append("\n  ApiVersions: " + e.Message); }
                            sb.Append("\n  loaded: " + string.Join(", ", pi.InstalledPlugins.Where(x => x.IsLoaded && (x.InternalName.Contains("lamour") || x.InternalName.Contains("enumbra"))).Select(x => x.InternalName + " " + x.Version)));
                            return sb.ToString();
                        }
                        case "save":
                        {
                            var (ec, state) = pi.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64").InvokeFunc(index, 0);
                            _glamKept = state;
                            return $"  state kept: result {ec}, {(state?.Length ?? 0)} characters";
                        }
                        case "restore":
                        {
                            if (_glamKept == null)
                                return "  nothing kept";
                            int ec = pi.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState").InvokeFunc(_glamKept, index, 0, 7);
                            return $"  state put back: result {ec}";
                        }
                        case "apply":
                        {
                            var designs = pi.GetIpcSubscriber<Dictionary<Guid, string>>("Glamourer.GetDesignList.V2").InvokeFunc();
                            var hit = designs.Where(d => d.Value.Equals(arg, StringComparison.OrdinalIgnoreCase)).ToList();
                            if (hit.Count == 0)
                                hit = designs.Where(d => d.Value.Contains(arg, StringComparison.OrdinalIgnoreCase)).ToList();
                            if (hit.Count != 1)
                                return $"  {hit.Count} designs match \"{arg}\": " + string.Join(", ", hit.Select(h => h.Value).Take(20));
                            int ec = pi.GetIpcSubscriber<Guid, int, uint, ulong, int>("Glamourer.ApplyDesign").InvokeFunc(hit[0].Key, index, 0, 7);
                            return $"  design \"{hit[0].Value}\" put on: result {ec}";
                        }
                        case "revert":
                        {
                            int ec = pi.GetIpcSubscriber<int, uint, ulong, int>("Glamourer.RevertToAutomation").InvokeFunc(index, 0, 7);
                            return $"  back to automation: result {ec}";
                        }
                    }
                    return "  shaders glam [list TEXT | save | restore | apply NAME | revert]";
                }
            }
        }
        catch (Exception e)
        {
            return $"  {what}: {e.GetType().Name}: {e.Message}";
        }
        return "  shaders [check on|off | spoil | redraw | keep | back | gear [SLOT MODEL [VARIANT DYE DYE]] | custom [INDEX VALUE] | mtrl [all] | mods [TEXT] | mod on|off FOLDER | opt FOLDER [| GROUP | OPTION] | glam ...]";
    }
}
