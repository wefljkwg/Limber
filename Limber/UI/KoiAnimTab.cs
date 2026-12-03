using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Limber.Koi;
using Limber.Video;

namespace Limber.UI;

/// <summary>
/// Koikatsu > Import animations: Koikatsu's character animations listed from its studio's lists; the ones ticked are
/// converted into Limber clips, played on a character from the list at the bottom.
/// </summary>
public sealed class KoiAnimTab
{
    private readonly RigSettings _config;
    private readonly Limber.Koi.KoiClipPlay _play;
    private readonly Selection _selection;
    private readonly string _clipDir;
    private string _search = "";
    private int _group = -1;
    private readonly HashSet<KoiAnim> _ticked = new();
    private Limber.BodyRig.OneClickRig.Progress? _progress;
    private bool _refreshed = true;
    private bool _asked;
    private HashSet<string> _converted = new(StringComparer.OrdinalIgnoreCase);
    private long _convertedAt;

    public KoiAnimTab(RigSettings config, Limber.Koi.KoiClipPlay play, Selection selection, string clipDir)
    {
        _config = config;
        _play = play;
        _selection = selection;
        _clipDir = clipDir;
    }

    public void Draw()
    {
        using var tabs = ImRaii.TabBar("###koia_tabs");
        if(!tabs)
            return;
        using(var tab = ImRaii.TabItem("Import###koia_tab_import"))
            if(tab)
                DrawImport();
        using(var tab = ImRaii.TabItem("Play###koia_tab_play"))
            if(tab)
                DrawPlay();
    }

    private void DrawImport()
    {
        ImGui.TextWrapped("Koikatsu's character animations (the ones its studio lists: poses, walking, sitting, the scenes for two...) converted into clips "
            + "that play on a character here. Click a name to see it as a skeleton; tick the ones you want and convert them; play them on the Play tab.");
        string folder = _config.KoikatsuFolder ?? "";
        ImGui.SetNextItemWidth(Limber.UI.Fit.Label(120f * ImGuiHelpers.GlobalScale));
        if(ImGui.InputTextWithHint("###koia_folder", "Koikatsu's folder (the one with Koikatu.exe)", ref folder, 400))
        {
            _config.KoikatsuFolder = folder;
            _config.Save();
        }
        ImGui.SameLine();
        using(ImRaii.Disabled(folder.Trim().Length == 0 || KoiAnims.Scanning))
        {
            if(ImGui.Button(KoiAnims.Items == null ? "Read the list###koia_scan" : "Read again###koia_scan"))
            {
                _ticked.Clear();
                KoiAnims.Scan(folder);
            }
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Reads the game's own animation lists (abdata/studio/info), with their English names if the game has its translation pack. Animations added by mods aren't listed yet.");
        if(KoiAnims.ScanStatus.Length > 0)
            ImGui.TextDisabled(KoiAnims.ScanStatus);

        var items = KoiAnims.Items;
        // (the list read by itself the first time the page is opened, once the folder's known)
        if(items == null && !_asked && !KoiAnims.Scanning && folder.Trim().Length > 0)
        {
            _asked = true;
            KoiAnims.Scan(folder);
        }
        if(items != null && items.Count > 0)
            DrawList(items, folder);
        else if(!KoiAnims.Scanning)
            ImGui.TextDisabled("Not read yet. Put in Koikatsu's folder and press \"Read the list\".");
        DrawPreview(folder);
        DrawProgress();
    }
    // ---- Play: a converted animation on a character, nothing to do with the Koikatsu link

    private List<string> _clipFiles = new();
    private long _clipsAt;

    private void DrawPlay()
    {
        ImGui.TextWrapped("Plays a converted animation on a character here. It doesn't use the Koikatsu link: Koikatsu needn't be running and no link or channel is needed. "
            + "It works in GPose and out of it, on anyone (only on your screen).");
        long tick = Environment.TickCount64;
        if(tick - _clipsAt > 2000)
        {
            _clipsAt = tick;
            try
            {
                _clipFiles = Directory.Exists(_clipDir)
                    ? Directory.GetFiles(_clipDir, "*" + MotionClip.Extension).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                    : new();
            }
            catch
            {
            }
        }
        if(_clipFiles.Count == 0)
        {
            ImGui.TextDisabled("Nothing converted yet. Convert some on the Import tab.");
            return;
        }
        var player = _play.Player;
        string? delete = null;
        using(var child = ImRaii.Child("###koia_clips", new Vector2(-1, 150 * ImGuiHelpers.GlobalScale), true))
        {
            if(child.Success)
                foreach(var file in _clipFiles)
                {
                    using var id = ImRaii.PushId(file);
                    if(ImGui.SmallButton("Delete"))
                        delete = file;
                    ImGui.SameLine();
                    if(ImGui.Selectable(Path.GetFileNameWithoutExtension(file), file == _play.File))
                    {
                        try
                        {
                            player.Stop();
                            player.Load(MotionClip.Load(file));
                            _play.File = file;
                            _playNote = "";
                        }
                        catch(Exception e)
                        {
                            _playNote = "Couldn't open that clip: " + e.Message;
                        }
                    }
                }
        }
        if(delete != null)
        {
            try
            {
                if(delete == _play.File)
                {
                    player.Stop();
                    player.Load(null);
                    _play.File = "";
                }
                File.Delete(delete);
            }
            catch(Exception e)
            {
                _playNote = "Couldn't delete it: " + e.Message;
            }
            _clipsAt = 0;
        }
        if(_playNote.Length > 0)
            ImGui.TextDisabled(_playNote);
        var clip = player.Clip;
        if(clip == null)
        {
            ImGui.TextDisabled("Pick an animation above.");
            return;
        }
        ImGui.TextUnformatted(clip.Name);
        ImGui.SameLine();
        ImGui.TextDisabled($"{clip.Duration:0.0} s{(clip.People > 1 ? ", two people" : "")}");
        DrawSkeleton(clip, player.Time, "", "play");

        // Who plays it.
        var around = _selection.ListCharacters().Where(c => !string.IsNullOrEmpty(c.Name)).ToList();
        var labels = ActorNames.Of(around);
        for(int person = 0; person < Math.Min(2, clip.People); person++)
        {
            var (name, index) = _play.Who[person];
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(clip.People > 1 ? (person == 0 ? "Her part on" : "His part on") : "Plays on");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(260f * ImGuiHelpers.GlobalScale));
            using(var combo = ImRaii.Combo($"###koia_who{person}", name.Length > 0 ? $"{name}  #{index}" : "Choose a character"))
            {
                if(combo.Success)
                {
                    if(ImGui.Selectable("(nobody)", name.Length == 0))
                        _play.Who[person] = ("", -1);
                    foreach(var c in around)
                    {
                        string label = (labels.TryGetValue(c.Address, out var l) ? l : c.Name!) + ActorNames.Distance(c);
                        if(ImGui.Selectable($"{label}###koia_who{person}_{c.Address}", c.ObjectIndex == index && c.Name == name))
                            _play.Who[person] = (c.Name!, c.ObjectIndex);
                    }
                }
            }
            if(_selection.Actor.IsSet && !string.IsNullOrEmpty(_selection.Actor.Name))
            {
                ImGui.SameLine();
                if(ImGui.SmallButton($"{_selection.Actor.Name}###koia_who_sel{person}"))
                    _play.Who[person] = (_selection.Actor.Name, _selection.Actor.ObjectIndex);
                if(ImGui.IsItemHovered())
                    ImGui.SetTooltip("The character chosen at the top of the window.");
            }
            if(player.Playing && name.Length > 0)
            {
                ImGui.SameLine();
                ImGui.TextDisabled(_play.Status(person));
            }
        }
        if(clip.People > 1)
            ImGui.TextDisabled("A scene for two lines up when both characters stand on the same spot facing the same way (Posing > Move character).");

        float third = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3f;
        if(player.Playing)
        {
            if(ImGui.Button("Pause###koia_play", new Vector2(third, 0)))
                player.Pause();
        }
        else if(ImGui.Button("Play###koia_play", new Vector2(third, 0)))
            _play.Play();
        ImGui.SameLine();
        if(ImGui.Button("Stop###koia_stop", new Vector2(third, 0)))
            player.Stop();
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Stops it; the character goes back to its own animation.");
        ImGui.SameLine();
        bool loop = player.Loop;
        if(ImGui.Checkbox("Loop###koia_loop", ref loop))
            player.Loop = loop;
        float t = (float)player.Time;
        ImGui.SetNextItemWidth(-1);
        if(ImGui.SliderFloat("###koia_time", ref t, 0f, (float)Math.Max(clip.Duration, 0.01), "%.2f s"))
        {
            player.Pause();
            player.Seek(t);
        }
        float speed = player.Speed;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(160f * ImGuiHelpers.GlobalScale));
        if(ImGui.SliderFloat("Speed###koia_speed", ref speed, 0.1f, 3f, "%.2fx"))
            player.Speed = speed;
        ImGui.SameLine();
        float blend = player.LoopBlend;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(160f * ImGuiHelpers.GlobalScale));
        if(ImGui.SliderFloat("Smooth the loop###koia_blend", ref blend, 0f, 1f, "%.2f s"))
            player.LoopBlend = blend;
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Over this long before the end, the pose eases into the first pose, so the jump back to the start doesn't show.");
        ImGui.SameLine();
        bool mirror = player.Mirror;
        if(ImGui.Checkbox("Mirror###koia_mirror", ref mirror))
            player.Mirror = mirror;
        ImGui.TextDisabled("Which body parts follow, smoothing and hip height are the Koikatsu link page's Body settings. Held and pinned bones (IK Posing) go on top.");
    }

    private string _playNote = "";


    // ---- The skeleton view: the chosen animation as a stick figure, turning with the mouse

    private float _yaw = 0.6f, _pitch = 0.15f;
    private bool _paused;
    private double _time;
    private long _lastTick;

    private static readonly int[][] Chains = MakeChains();

    private static int[][] MakeChains()
    {
        int J(Limber.Protocol.Joint j) => (int)j;
        var list = new List<int[]>
        {
            new[] { J(Limber.Protocol.Joint.Hips), J(Limber.Protocol.Joint.Spine1), J(Limber.Protocol.Joint.Spine2), J(Limber.Protocol.Joint.Spine3), J(Limber.Protocol.Joint.Neck), J(Limber.Protocol.Joint.Head) },
            new[] { J(Limber.Protocol.Joint.Spine3), J(Limber.Protocol.Joint.ShoulderL), J(Limber.Protocol.Joint.UpperArmL), J(Limber.Protocol.Joint.ElbowL), J(Limber.Protocol.Joint.WristL) },
            new[] { J(Limber.Protocol.Joint.Spine3), J(Limber.Protocol.Joint.ShoulderR), J(Limber.Protocol.Joint.UpperArmR), J(Limber.Protocol.Joint.ElbowR), J(Limber.Protocol.Joint.WristR) },
            new[] { J(Limber.Protocol.Joint.Hips), J(Limber.Protocol.Joint.ThighL), J(Limber.Protocol.Joint.KneeL), J(Limber.Protocol.Joint.AnkleL), J(Limber.Protocol.Joint.FootL), J(Limber.Protocol.Joint.ToeL) },
            new[] { J(Limber.Protocol.Joint.Hips), J(Limber.Protocol.Joint.ThighR), J(Limber.Protocol.Joint.KneeR), J(Limber.Protocol.Joint.AnkleR), J(Limber.Protocol.Joint.FootR), J(Limber.Protocol.Joint.ToeR) },
            new[] { J(Limber.Protocol.Joint.Head), J(Limber.Protocol.Joint.EyeL), J(Limber.Protocol.Joint.EyeR), J(Limber.Protocol.Joint.Head) },
        };
        // the fingers: each from its wrist
        for(int side = 0; side < 2; side++)
        {
            int wrist = J(side == 0 ? Limber.Protocol.Joint.WristL : Limber.Protocol.Joint.WristR);
            int first = J(side == 0 ? Limber.Protocol.Joint.ThumbL1 : Limber.Protocol.Joint.ThumbR1);
            for(int f = 0; f < 5; f++)
                list.Add(new[] { wrist, first + f * 3, first + f * 3 + 1, first + f * 3 + 2 });
        }
        return list.ToArray();
    }

    // The skeleton view itself: a clip at a time, as stick figures on a floor ring; drag to turn.
    private void DrawSkeleton(MotionClip? clip, double time, string hint, string id)
    {
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 250f * ImGuiHelpers.GlobalScale);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton($"###koia_view{id}", size);
        if(ImGui.IsItemActive())
        {
            var d = ImGui.GetIO().MouseDelta;
            _yaw += d.X * 0.01f;
            _pitch = Math.Clamp(_pitch + d.Y * 0.01f, -1.4f, 1.4f);
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Drag to turn it.");
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + size, 0xFF181818);
        if(clip == null || clip.Frames.Count == 0)
        {
            var textSize = ImGui.CalcTextSize(hint);
            draw.AddText(origin + (size - textSize) * 0.5f, 0xFF808080, hint);
        }
        if(clip != null && clip.Frames.Count > 0)
        {
            int frame = Math.Clamp((int)(time * clip.Fps), 0, clip.Frames.Count - 1);
            // fitted to everywhere anyone goes in the whole animation, so it doesn't jump about
            Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
            foreach(var track in clip.Tracks)
                for(int f = 0; f < track.Count; f += Math.Max(1, track.Count / 40))
                    for(int j = 0; j <= (int)Limber.Protocol.Joint.ToeR; j++)
                        if(track[f].V[j])
                        {
                            lo = Vector3.Min(lo, track[f].P[j]);
                            hi = Vector3.Max(hi, track[f].P[j]);
                        }
            if(lo.X <= hi.X)
            {
                var middle = (lo + hi) * 0.5f;
                float radius = MathF.Max(0.3f, (hi - lo).Length() * 0.55f);
                float scale = MathF.Min(size.X, size.Y) * 0.5f / radius;
                float cy = MathF.Cos(_yaw), sy = MathF.Sin(_yaw), cp = MathF.Cos(_pitch), sp = MathF.Sin(_pitch);
                Vector2 Screen(Vector3 p)
                {
                    p -= middle;
                    float x = p.X * cy + p.Z * sy, z = -p.X * sy + p.Z * cy;
                    float y = p.Y * cp - z * sp;
                    return origin + size * 0.5f + new Vector2(x, -y) * scale;
                }
                // the floor: a ring at their feet's height
                const int ring = 32;
                float floor = 0f, r = radius * 0.9f;
                for(int i = 0; i < ring; i++)
                {
                    float a0 = i * MathF.Tau / ring, a1 = (i + 1) * MathF.Tau / ring;
                    draw.AddLine(Screen(new Vector3(middle.X + MathF.Cos(a0) * r, floor, middle.Z + MathF.Sin(a0) * r)),
                        Screen(new Vector3(middle.X + MathF.Cos(a1) * r, floor, middle.Z + MathF.Sin(a1) * r)), 0xFF404040);
                }
                uint[] colours = [0xFFFFB060, 0xFF60C0FF, 0xFF80FF80, 0xFFFF80FF];
                for(int t = 0; t < clip.Tracks.Count; t++)
                {
                    if(frame >= clip.Tracks[t].Count)
                        continue;
                    var f = clip.Tracks[t][frame];
                    uint colour = colours[t % colours.Length];
                    foreach(var chain in Chains)
                        for(int k = 1; k < chain.Length; k++)
                            if(f.V[chain[k - 1]] && f.V[chain[k]])
                                draw.AddLine(Screen(f.P[chain[k - 1]]), Screen(f.P[chain[k]]), colour, chain.Length == 4 && k > 0 && chain[0] != (int)Limber.Protocol.Joint.Head ? 1f : 2f);
                    int head = (int)Limber.Protocol.Joint.Head, neck = (int)Limber.Protocol.Joint.Neck;
                    if(f.V[head] && f.V[neck])
                    {
                        var up = f.P[head] - f.P[neck];
                        float len = MathF.Max(up.Length(), 0.03f);
                        draw.AddCircle(Screen(f.P[head] + Vector3.Normalize(up.LengthSquared() > 1e-8f ? up : Vector3.UnitY) * 0.09f), 0.1f * scale, colour, 20, 2f);
                    }
                }
            }
            draw.AddText(origin + new Vector2(6, 4), 0xFFA0A0A0, $"{time:0.0} / {clip.Duration:0.0} s");
        }
    }

    private void DrawPreview(string folder)
    {
        var of = KoiAnims.PreviewOf;
        ImGui.TextUnformatted(of == null ? "Skeleton view" : of.Name.Length > 0 ? of.Name : of.State);
        ImGui.SameLine();
        ImGui.TextDisabled(of == null ? "" : KoiAnims.PreviewStatus);
        var clip = KoiAnims.Preview;
        long now = Environment.TickCount64;
        double step = _lastTick == 0 ? 0 : Math.Min(0.1, (now - _lastTick) / 1000.0);
        _lastTick = now;
        if(clip != null && clip.Frames.Count > 0)
        {
            if(!_paused)
                _time += step;
            _time %= Math.Max(clip.Duration, 1.0 / clip.Fps);
        }
        DrawSkeleton(clip, _time, of == null ? "Click an animation's name in the list to see it here" : clip == null ? KoiAnims.PreviewStatus : "", "import");
        if(of == null)
            return;
        if(ImGui.SmallButton(_paused ? "Play###koia_view_play" : "Pause###koia_view_play"))
            _paused = !_paused;
        ImGui.SameLine();
        if(ImGui.SmallButton("Close###koia_view_close"))
            KoiAnims.ClosePreview();
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("Closes the view and lets go of the Koikatsu files it kept open.");
        if(clip != null && clip.People > 1)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.38f, 0.69f, 1f, 1f), "her");
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.38f, 1f), "him");
        }
    }

    private void DrawList(List<KoiAnim> items, string folder)
    {
        var groups = items.Select(i => (i.Group, i.GroupName)).Distinct().OrderBy(g => g.Group).ToList();
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(220f * ImGuiHelpers.GlobalScale));
        using(var combo = ImRaii.Combo("Group###koia_group", _group < 0 ? $"(all {groups.Count})" : groups.FirstOrDefault(g => g.Group == _group).GroupName ?? ""))
        {
            if(combo.Success)
            {
                if(ImGui.Selectable("(all)###koia_group_all", _group < 0))
                    _group = -1;
                foreach(var g in groups)
                    if(ImGui.Selectable($"{g.GroupName}###koia_group_{g.Group}", g.Group == _group))
                        _group = g.Group;
            }
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###koia_search", "Search by name or category", ref _search, 80);
        var words = _search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = items.Where(i => (_group < 0 || i.Group == _group)
            && words.All(w => i.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || i.CategoryName.Contains(w, StringComparison.OrdinalIgnoreCase)
                || i.GroupName.Contains(w, StringComparison.OrdinalIgnoreCase) || i.State.Contains(w, StringComparison.OrdinalIgnoreCase)
                || i.Original.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(3000).ToList();
        if(ImGui.SmallButton("Tick all shown###koia_tick_all"))
            foreach(var i in shown)
                _ticked.Add(i);
        ImGui.SameLine();
        if(ImGui.SmallButton("Untick all###koia_untick"))
            _ticked.Clear();
        ImGui.SameLine();
        ImGui.TextDisabled($"{shown.Count} shown, {_ticked.Count} ticked.");
        // (which are converted already: looked up every couple of seconds, not for every row every frame)
        long tick = Environment.TickCount64;
        if(tick - _convertedAt > 2000)
        {
            _convertedAt = tick;
            try
            {
                _converted = Directory.Exists(_clipDir)
                    ? Directory.GetFiles(_clipDir, "*" + MotionClip.Extension).Select(f => Path.GetFileNameWithoutExtension(f)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : new(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
            }
        }
        using(var child = ImRaii.Child("###koia_list", new Vector2(-1, 220 * ImGuiHelpers.GlobalScale), true))
        {
            if(child.Success)
            {
                string last = "";
                int n = 0;
                foreach(var i in shown)
                {
                    string head = $"{i.GroupName} > {i.CategoryName}";
                    if(head != last)
                    {
                        ImGui.TextDisabled(head);
                        last = head;
                    }
                    bool on = _ticked.Contains(i);
                    bool done = _converted.Contains(i.ClipName);
                    if(ImGui.Checkbox($"###koia_i_{n}", ref on))
                    {
                        if(on)
                            _ticked.Add(i);
                        else
                            _ticked.Remove(i);
                    }
                    ImGui.SameLine();
                    if(ImGui.Selectable($"{(i.Name.Length > 0 ? i.Name : i.State)}{(i.Partner != null ? "  (two people)" : "")}{(done ? "  (converted)" : "")}###koia_n_{n}", ReferenceEquals(KoiAnims.PreviewOf, i)))
                    {
                        _time = 0;
                        KoiAnims.ShowPreview(i, folder, _clipDir);
                    }
                    n++;
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip($"Click to see it as a skeleton below.\n{i.Original}\n{i.Bundle}: {i.Controller} > {i.State}");
                }
            }
        }
        bool busy = _progress != null && !_progress.Done;
        using(ImRaii.Disabled(_ticked.Count == 0 || busy))
        {
            if(ImGui.Button($"Convert {_ticked.Count} into clips###koia_import"))
            {
                _progress = new Limber.BodyRig.OneClickRig.Progress();
                _refreshed = false;
                _ = KoiAnims.Import(_ticked.ToList(), folder, _clipDir, _progress);
            }
        }
        if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Works each ticked animation out on Koikatsu's own skeleton, 30 times a second, and saves it as a clip (one converted before is made again). "
                + "A scene for two becomes one clip with both people in it. Where an animation blends several versions, its first is taken.");
    }

    private void DrawProgress()
    {
        if(_progress == null)
            return;
        if(_progress.Done && !_refreshed)
        {
            _refreshed = true;
            _clipsAt = _convertedAt = 0;
        }
        var lines = _progress.Lines;
        using var child = ImRaii.Child("###koia_progress", new Vector2(-1, 110 * ImGuiHelpers.GlobalScale), true);
        if(!child.Success)
            return;
        foreach(var l in lines)
            ImGui.TextWrapped(l);
        if(!_progress.Done)
            ImGui.TextDisabled("Working...");
    }
}
