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
    private readonly VideoTab _video;
    private readonly string _clipDir;
    private string _search = "";
    private int _group = -1;
    private readonly HashSet<KoiAnim> _ticked = new();
    private Limber.BodyRig.OneClickRig.Progress? _progress;
    private bool _refreshed = true;
    private HashSet<string> _converted = new(StringComparer.OrdinalIgnoreCase);
    private long _convertedAt;

    public KoiAnimTab(RigSettings config, VideoTab video, string clipDir)
    {
        _config = config;
        _video = video;
        _clipDir = clipDir;
    }

    public void Draw()
    {
        ImGui.TextWrapped("Koikatsu's character animations (the ones its studio lists: poses, walking, sitting, the scenes for two...) converted into clips "
            + "that play on a character here. Tick the ones you want, convert them, then play them from the list at the bottom.");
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
        if(items != null && items.Count > 0)
        {
            DrawList(items, folder);
            DrawPreview(folder);
        }
        else if(!KoiAnims.Scanning)
            ImGui.TextDisabled("Not read yet. Put in Koikatsu's folder and press \"Read the list\".");
        DrawProgress();
        ImGui.TextDisabled("Play converted animations from Koikatsu > Koikatsu link > Play a clip.");
    }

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

    private void DrawPreview(string folder)
    {
        var of = KoiAnims.PreviewOf;
        if(of == null)
        {
            ImGui.TextDisabled("Click an animation's name to see it here as a skeleton before converting it.");
            return;
        }
        ImGui.TextUnformatted(of.Name.Length > 0 ? of.Name : of.State);
        ImGui.SameLine();
        ImGui.TextDisabled(KoiAnims.PreviewStatus);
        var size = new Vector2(ImGui.GetContentRegionAvail().X, 250f * ImGuiHelpers.GlobalScale);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("###koia_view", size);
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
        var clip = KoiAnims.Preview;
        long now = Environment.TickCount64;
        double step = _lastTick == 0 ? 0 : Math.Min(0.1, (now - _lastTick) / 1000.0);
        _lastTick = now;
        if(clip != null && clip.Frames.Count > 0)
        {
            if(!_paused)
                _time += step;
            double length = Math.Max(clip.Duration, 1.0 / clip.Fps);
            _time %= length;
            int frame = Math.Clamp((int)(_time * clip.Fps), 0, clip.Frames.Count - 1);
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
            draw.AddText(origin + new Vector2(6, 4), 0xFFA0A0A0, $"{_time:0.0} / {clip.Duration:0.0} s");
        }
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
            _video.RefreshClipList();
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
