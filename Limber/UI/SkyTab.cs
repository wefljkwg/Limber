using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Limber.Rig;

namespace Limber.UI;

/// <summary>
/// The Weather &amp; time page (Scene): the time of day set and frozen, and the weather chosen and held, on your own
/// screen. Nothing here is saved; a reload gives the real sky back.
/// </summary>
public sealed class SkyTab
{
    private string _filter = "";

    public void Draw()
    {
        ImGui.TextWrapped("The sky on your own screen: only you see it, and nothing here is saved (a reload gives the real sky back).");
        if(ImGui.Button("Back to the game's###sky_off"))
            SkyControl.Off();
        ImGui.Spacing();

        // ---- time ----
        ImGui.TextUnformatted("Time of day");
        ImGui.Separator();
        float hours = SkyControl.TimeOn ? SkyControl.Hours : ((SkyControl.GameHours() % 24f) + 24f) % 24f;
        bool on = SkyControl.TimeOn;
        if(ImGui.Checkbox("Set the time###sky_time_on", ref on))
        {
            if(on)
                SkyControl.SetTime(hours, SkyControl.Frozen);
            else
                SkyControl.TimeOff();
        }
        ImGui.SameLine();
        bool frozen = SkyControl.Frozen;
        if(ImGui.Checkbox("Freeze###sky_freeze", ref frozen))
            SkyControl.Freeze(frozen);
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("The clock stands still: the sun, moon and shadows stay where they are.");

        ImGui.SetNextItemWidth(MathF.Min(420f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        string label = $"{(int)hours:00}:{(int)(hours % 1f * 60f):00}";
        if(ImGui.SliderFloat("###sky_hours", ref hours, 0f, 23.99f, label))
            SkyControl.SetTime(hours, SkyControl.Frozen);
        (string Name, float At)[] quick = { ("Dawn", 6f), ("Morning", 9f), ("Noon", 12f), ("Afternoon", 15f), ("Dusk", 18f), ("Night", 21f), ("Midnight", 0f) };
        for(int i = 0; i < quick.Length; i++)
        {
            if(i > 0)
                ImGui.SameLine();
            if(ImGui.SmallButton($"{quick[i].Name}###sky_quick{i}"))
                SkyControl.SetTime(quick[i].At, SkyControl.Frozen);
        }
        ImGui.Spacing();

        // ---- weather ----
        ImGui.TextUnformatted("Weather");
        ImGui.Separator();
        byte now = SkyControl.GameWeather();
        ImGui.TextUnformatted(SkyControl.WeatherOn ? $"Held: {SkyControl.NameOf(SkyControl.Weather)}" : $"The zone's own: {SkyControl.NameOf(now)}");
        if(SkyControl.WeatherOn)
        {
            ImGui.SameLine();
            if(ImGui.SmallButton("Let it go###sky_weather_off"))
                SkyControl.WeatherOff();
        }

        var zone = SkyControl.Zone();
        if(zone.Count > 0)
        {
            ImGui.TextDisabled("This zone's weathers");
            float right = ImGui.GetWindowPos().X + ImGui.GetContentRegionMax().X;
            for(int i = 0; i < zone.Count; i++)
            {
                bool held = SkyControl.WeatherOn && SkyControl.Weather == zone[i].Id;
                if(held)
                    ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));
                if(ImGui.Button($"{zone[i].Name}###sky_zone{zone[i].Id}"))
                    SkyControl.SetWeather(zone[i].Id);
                if(held)
                    ImGui.PopStyleColor();
                if(i + 1 < zone.Count)
                {
                    float next = ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(zone[i + 1].Name).X + ImGui.GetStyle().FramePadding.X * 2f;
                    if(next < right)
                        ImGui.SameLine();
                }
            }
        }

        ImGui.TextDisabled("Every weather in the game (some only look right in their own zone)");
        ImGui.SetNextItemWidth(MathF.Min(260f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("###sky_filter", "Search", ref _filter, 64);
        if(ImGui.BeginChild("###sky_all", new Vector2(MathF.Min(420f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X), 240f * ImGuiHelpers.GlobalScale), true))
        {
            foreach(var (id, name) in SkyControl.All())
            {
                if(_filter.Length > 0 && !name.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                if(ImGui.Selectable($"{name}  ({id})###sky_all{id}", SkyControl.WeatherOn && SkyControl.Weather == id))
                    SkyControl.SetWeather(id);
            }
        }
        ImGui.EndChild();
    }
}
