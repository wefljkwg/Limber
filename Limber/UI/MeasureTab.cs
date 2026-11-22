using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Limber.Rig;

namespace Limber.UI;

/// <summary>
/// The Measure page: the distance from any bone to any other bone (of the same character or another one), live, in
/// yalms, inches, centimetres or feet and inches, with a line drawn between them in the game.
/// </summary>
public sealed class MeasureTab
{
    private readonly Selection _selection;
    private readonly RigSettings _config;
    private readonly MeasureService _measure;
    private readonly Dictionary<string, string> _filters = new();

    public MeasureTab(Selection selection, RigSettings config, MeasureService measure)
    {
        _selection = selection;
        _config = config;
        _measure = measure;
    }

    private static readonly string[] Units = ["Yalms", "Inches", "Centimetres", "Feet and inches"];

    // Bones offered first (the ones measured most), then every bone the character has.
    private static readonly string[] Common =
    [
        MeasureService.Root, "j_kao", "j_kubi", "j_sebo_c", "j_kosi", "j_te_l", "j_te_r", "j_ude_a_l", "j_ude_a_r",
        "j_asi_a_l", "j_asi_a_r", "j_asi_c_l", "j_asi_c_r", "j_asi_d_l", "j_asi_d_r", "j_mune_l", "j_mune_r",
    ];

    /// <summary>A length in the world (one unit is a yalm, taken as a metre) written in the chosen unit.</summary>
    public static string Format(float yalms, int unit)
    {
        var c = CultureInfo.InvariantCulture;
        float inches = yalms * 100f / 2.54f;
        switch (unit)
        {
            case 0: return string.Create(c, $"{yalms:0.000} yalms");
            case 1: return string.Create(c, $"{inches:0.0} in");
            case 3:
            {
                // (rounded first, so 5' 12.0" never shows)
                float rounded = MathF.Round(MathF.Abs(inches), 1);
                int feet = (int)MathF.Floor(rounded / 12f);
                float rest = rounded - feet * 12f;
                return string.Create(c, $"{(inches < 0f ? "-" : "")}{feet}' {rest:0.0}\"");
            }
            default: return string.Create(c, $"{yalms * 100f:0.0} cm");
        }
    }

    private static string BoneLabel(string bone)
    {
        if (bone == MeasureService.Root)
            return "Where it stands (the ground under it)";
        string label = HandleCatalog.Label(bone);
        return label == bone ? bone : $"{label}  ({bone})";
    }

    public void Draw()
    {
        ImGui.TextWrapped("Measures from any bone to any other bone, of the same character or two different ones, live as they move. "
            + "One yalm is one of the game's units, taken as a metre (a 180 cm character is 1.8 yalms tall).");
        var lines = _config.Measures ??= new();
        int unit = Math.Clamp(_config.MeasureUnit, 0, Units.Length - 1);
        for (int i = 0; i < Units.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine();
            if (ImGui.RadioButton($"{Units[i]}###measure_unit_{i}", unit == i))
            {
                _config.MeasureUnit = unit = i;
                _config.Save();
            }
        }
        bool show = _config.MeasureLines;
        if (ImGui.Checkbox("Draw the lines in the game###measure_lines", ref show))
        {
            _config.MeasureLines = show;
            _config.Save();
        }
        Tooltip("A line between the two bones of every measurement that's ticked, with its length.");

        var characters = _selection.ListCharacters();
        if (ImGui.Button("Add a measurement###measure_add"))
        {
            string who = _selection.Actor.IsSet && !string.IsNullOrEmpty(_selection.Actor.Name) ? _selection.Actor.Name!
                : characters.Count > 0 ? characters[0].Name : "";
            lines.Add(new MeasureLine { FromCharacter = who, ToCharacter = who });
            _config.Save();
        }
        Tooltip("Starts as the chosen character's height (head bone to the ground): change either end to any character and bone.");
        if (lines.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.Button("Remove all###measure_clear"))
            {
                lines.Clear();
                _config.Save();
            }
        }

        MeasureLine? remove = null;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            using var id = ImRaii.PushId(line.Id.ToString());
            ImGui.Separator();
            var r = _measure.Of(line.Id);
            bool on = line.Show;
            if (ImGui.Checkbox("###measure_show", ref on))
            {
                line.Show = on;
                _config.Save();
            }
            Tooltip("Draw this one's line in the game.");
            ImGui.SameLine();
            if (r.Ok)
            {
                var d = r.B - r.A;
                float flat = MathF.Sqrt(d.X * d.X + d.Z * d.Z);
                ImGui.TextColored(new Vector4(1f, 0.85f, 0.35f, 1f), Format(d.Length(), unit));
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{Format(d.Length(), 0)}\n{Format(d.Length(), 2)}\n{Format(d.Length(), 1)}\n{Format(d.Length(), 3)}");
                ImGui.SameLine();
                ImGui.TextDisabled($"({Format(MathF.Abs(d.Y), unit)} up and down, {Format(flat, unit)} across)");
            }
            else
                ImGui.TextDisabled(r.Why);
            ImGui.SameLine(ImGui.GetContentRegionAvail().X - 60f * ImGuiHelpers.GlobalScale + ImGui.GetCursorPosX());
            if (ImGui.SmallButton("Remove###measure_remove"))
                remove = line;

            bool changed = false;
            changed |= End("From", "a", characters, line.FromCharacter, line.FromBone, v => line.FromCharacter = v, v => line.FromBone = v);
            changed |= End("To", "b", characters, line.ToCharacter, line.ToBone, v => line.ToCharacter = v, v => line.ToBone = v);
            if (changed)
                _config.Save();
        }
        if (remove != null)
        {
            lines.Remove(remove);
            _config.Save();
        }
    }

    // One end: whose bone, and which.
    private bool End(string label, string key, List<ActorRef> characters, string who, string bone, Action<string> setWho, Action<string> setBone)
    {
        bool changed = false;
        float scale = ImGuiHelpers.GlobalScale;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(50f * scale);
        ImGui.SetNextItemWidth(200f * scale);
        if (ImGui.BeginCombo($"###measure_who_{key}", who.Length == 0 ? "(choose a character)" : who))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in characters)
            {
                if (string.IsNullOrEmpty(c.Name) || !seen.Add(c.Name))
                    continue;
                if (ImGui.Selectable($"{c.Name}###measure_c_{c.ObjectIndex}", c.Name == who))
                {
                    setWho(c.Name);
                    changed = true;
                }
            }
            ImGui.EndCombo();
        }
        if (who.Length > 0)
            _measure.Wanted[who] = 0;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(ImGui.GetContentRegionAvail().X, 160f * scale));
        if (ImGui.BeginCombo($"###measure_bone_{key}", BoneLabel(bone), ImGuiComboFlags.HeightLarge))
        {
            string fid = ImGui.GetID("f").ToString();
            _filters.TryGetValue(fid, out var filter);
            filter ??= "";
            ImGui.SetNextItemWidth(-1);
            if (ImGui.IsWindowAppearing())
                ImGui.SetKeyboardFocusHere();
            if (ImGui.InputTextWithHint("###measure_filter", "Search (head, hand, j_te_l...)", ref filter, 64))
                _filters[fid] = filter;
            var all = _measure.BonesOf(who);
            var have = new HashSet<string>(all, StringComparer.Ordinal);
            void Row(string b)
            {
                string text = BoneLabel(b);
                if (filter.Length > 0 && !text.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    return;
                if (ImGui.Selectable($"{text}###measure_b_{b}", b == bone))
                {
                    setBone(b);
                    changed = true;
                }
            }
            foreach (var b in Common)
                if (b == MeasureService.Root || have.Contains(b) || all.Length == 0)
                    Row(b);
            ImGui.Separator();
            if (all.Length == 0)
                ImGui.TextDisabled(who.Length == 0 ? "Choose a character first." : "Reading its bones...");
            foreach (var b in all)
                if (Array.IndexOf(Common, b) < 0)
                    Row(b);
            ImGui.EndCombo();
        }
        return changed;
    }

    /// <summary>The measurements' lines over the game (draw thread).</summary>
    public void DrawOverlay(Dalamud.Plugin.Services.IGameGui gui)
    {
        var lines = _config.Measures;
        if (!_config.MeasureLines || lines == null || lines.Count == 0)
            return;
        var draw = ImGui.GetBackgroundDrawList();
        int unit = Math.Clamp(_config.MeasureUnit, 0, Units.Length - 1);
        uint colour = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.35f, 1f)), dark = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.75f));
        foreach (var line in lines.ToArray())
        {
            if (!line.Show)
                continue;
            var r = _measure.Of(line.Id);
            if (!r.Ok)
                continue;
            if (!gui.WorldToScreen(r.A, out var a, out bool inA) | !gui.WorldToScreen(r.B, out var b, out bool inB) || (!inA && !inB))
                continue;
            draw.AddLine(a, b, dark, 4f);
            draw.AddLine(a, b, colour, 2f);
            draw.AddCircleFilled(a, 4f, colour);
            draw.AddCircleFilled(b, 4f, colour);
            string text = Format(Vector3.Distance(r.A, r.B), unit);
            var size = ImGui.CalcTextSize(text);
            var at = (a + b) * 0.5f - size * 0.5f;
            draw.AddRectFilled(at - new Vector2(4f, 2f), at + size + new Vector2(4f, 2f), dark, 4f);
            draw.AddText(at, colour, text);
        }
    }

    private static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }
}
