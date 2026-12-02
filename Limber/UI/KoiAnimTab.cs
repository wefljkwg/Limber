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
            DrawList(items, folder);
        else if(!KoiAnims.Scanning)
            ImGui.TextDisabled("Not read yet. Put in Koikatsu's folder and press \"Read the list\".");
        DrawProgress();

        ImGui.Separator();
        ImGui.TextUnformatted("Play");
        _video.DrawClipPlayer();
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
        using(var child = ImRaii.Child("###koia_list", new Vector2(-1, 260 * ImGuiHelpers.GlobalScale), true))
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
                    bool done = File.Exists(Path.Combine(_clipDir, i.ClipName + MotionClip.Extension));
                    if(ImGui.Checkbox($"{(i.Name.Length > 0 ? i.Name : i.State)}{(i.Partner != null ? "  (two people)" : "")}{(done ? "  (converted)" : "")}###koia_i_{n++}", ref on))
                    {
                        if(on)
                            _ticked.Add(i);
                        else
                            _ticked.Remove(i);
                    }
                    if(ImGui.IsItemHovered())
                        ImGui.SetTooltip($"{i.Original}\n{i.Bundle}: {i.Controller} > {i.State}");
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
