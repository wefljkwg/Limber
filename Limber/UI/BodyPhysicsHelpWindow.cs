using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace Limber.UI;

/// <summary>The Body physics page's "How to use this" pop-up: the shortest instructions that get it going, on one page.</summary>
public sealed class BodyPhysicsHelpWindow : Window
{
    private static readonly Vector4 Heading = new(0.95f, 0.85f, 0.55f, 1f);
    private static readonly Vector4 Dim = new(0.65f, 0.65f, 0.65f, 1f);

    private static readonly (string Title, string[] Lines)[] Sections =
    [
        ("You need",
        [
            "1. A mod manager (Penumbra).",
            "2. A body mod on your character (Bibo+, RUEXB+, YAB, TBSE...).",
            "3. The skeleton mod your body mod asks for (IVCS or YAS). Without it only the breasts work.",
            "4. To be in GPose (or tick \"Also run outside GPose\" in Settings > Advanced).",
        ]),
        ("Turn it on",
        [
            "1. Go into GPose.",
            "2. Pick your character at the top of the Limber window.",
            "3. Tick \"Body physics on\".",
            "4. Wait a few seconds, then move the character. The soft parts jiggle.",
        ]),
        ("Change it",
        [
            "Parts tab: tick or untick a part. Click a part's name under the table to change how it moves and its shape.",
            "Characters tab: tick who gets physics, and which parts each character has.",
            "Body > Physics collisions: what pushes each part (hands, arms, thighs, the floor).",
        ]),
        ("Not working?",
        [
            "Nothing moves: check \"Body physics on\" is ticked, the part is ticked, and you're in GPose.",
            "A part says \"not running\": wait a moment, or change outfit and back.",
            "Still nothing: go through \"You need\" above again.",
        ]),
    ];

    public BodyPhysicsHelpWindow() : base("Body physics - how to use it###LimberBodyPhysicsHelp")
    {
        Size = new Vector2(480, 500);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        foreach (var (title, lines) in Sections)
        {
            ImGui.TextColored(Heading, title);
            ImGui.Separator();
            foreach (var line in lines)
                ImGui.TextWrapped(line);
            ImGui.Spacing();
            ImGui.Spacing();
        }
        ImGui.TextColored(Dim, "Only you see it. Hover any slider or button for what it does.");
    }
}
