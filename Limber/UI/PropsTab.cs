using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Limber.BodyRig;
using Limber.Core;
using Limber.Rig;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Limber.UI;

// The "Props" tab: pill-shaped colliders (like Koikatsu's collider props) the soft bodies are always pushed out of.
// Each sits on a bone of a character (a hand, say, so the hand presses into breasts) or stays in the world.
public sealed unsafe class PropsTab
{
    private static readonly Vector4 Accent = new(0.6f, 0.9f, 1f, 1f);
    private static readonly Vector4 Warning = new(1f, 0.75f, 0.3f, 1f);

    private readonly PropService _props;
    private readonly PropOverlay _overlay;
    private readonly Selection _selection;
    private readonly RigSettings _config;
    // Bone names of the character the chosen prop is on (read in the bone update).
    private nint _namesAddress;
    private string[]? _names;
    private bool _namesPending;

    private ActorRef _addOn;
    private bool _withFingers = true;
    private string[]? _boneCheck;
    private readonly SkeletonInfoCache _checkCache = new(); // bone update thread (hook jobs) only
    // The bone to add on (picked in the Add section), and that character's bone names.
    private string? _addBone;
    private nint _addBoneFor;
    private string _addBoneSearch = string.Empty;
    private nint _addNamesAddress;
    private string[]? _addNames;
    private bool _addNamesPending;
    private string _boneSearch = string.Empty;

    // Motion props (piston, wheel, cycle).
    public MotionService? Motions { get; set; }
    private Guid _motionSelected;
    private static readonly string[] PatternNames = Enum.GetNames<MotionPattern>();

    public PropsTab(PropService props, PropOverlay overlay, Selection selection, RigSettings config)
    {
        _props = props;
        _overlay = overlay;
        _selection = selection;
        _config = config;
    }

    private List<PropCollider> Props => _config.Props ??= new();

    public void Draw()
    {
        _overlay.TabOpen();

        var selected = _overlay.Selected;
        if (selected != null && !Props.Contains(selected))
            _overlay.Selected = selected = null;
        var motions = _config.Motions ??= new();

        // Tabs, like the posing pages: what you add and edit first, the settings after.
        using var tabs = ImRaii.TabBar("###prop_tabs");
        if (!tabs.Success)
            return;

        using (var tab = ImRaii.TabItem($"Colliders ({Props.Count})###prop_tab_colliders"))
        {
            if (tab.Success)
            {
                if (ImGui.CollapsingHeader("Add###prop_section_add", ImGuiTreeNodeFlags.DefaultOpen))
                    DrawAdd();
                ImGui.Separator();
                // The colliders on the left, the chosen one's settings on the right.
                float listWidth = MathF.Min(300f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X * 0.42f);
                using (var list = ImRaii.Child("###prop_list_pane", new Vector2(listWidth, -1), true))
                {
                    if (list.Success)
                        DrawList();
                }
                ImGui.SameLine();
                using (var editor = ImRaii.Child("###prop_editor_pane", new Vector2(-1, -1), false))
                {
                    if (editor.Success)
                    {
                        if (selected == null)
                            ImGui.TextDisabled("Pick a collider in the list (or click one in the scene) to edit it.");
                        else
                        {
                            ImGui.TextColored(new Vector4(0.95f, 0.85f, 0.55f, 1f), selected.Name);
                            ImGui.Separator();
                            using var id = ImRaii.PushId(selected.Id.ToString());
                            DrawEditor(selected);
                        }
                    }
                }
            }
        }

        using (var tab = ImRaii.TabItem($"Motion devices ({motions.Count})###prop_tab_motion"))
        {
            if (tab.Success)
                DrawMotions();
        }

        using (var tab = ImRaii.TabItem("Collision strength###prop_tab_strength"))
        {
            if (tab.Success)
                DrawStrength();
        }

        using (var tab = ImRaii.TabItem("Display###prop_tab_display"))
        {
            if (tab.Success)
            {
                bool body = _config.ShowBodyColliders;
                if (ImGui.Checkbox("Show body colliders###prop_show_body", ref body))
                {
                    _config.ShowBodyColliders = body;
                    _config.Save();
                }
                Tooltip("Pink dots: the breast (and testicle) surface that bone collision pushes. Blue: the body's own capsules.");
                ImGui.Spacing();
                DrawOptions();
            }
        }
    }

    // ---- Display and gizmo options

    private void DrawOptions()
    {
        bool shown = _config.PropWiresShown;
        if (ImGui.Checkbox("Show props###prop_wires_shown", ref shown))
        {
            _config.PropWiresShown = shown;
            _config.Save();
        }
        Tooltip("Wireframes only; they collide either way.");
        ImGui.SameLine();
        bool always = _config.PropWiresAlways;
        if (ImGui.Checkbox("Always show wireframes", ref always))
        {
            _config.PropWiresAlways = always;
            _config.Save();
        }
        Tooltip("Off: only while this page is open.");
        if (ImGui.SmallButton("Show all###prop_show_all"))
            SetAllVisible(true);
        ImGui.SameLine();
        if (ImGui.SmallButton("Hide all###prop_hide_all"))
            SetAllVisible(false);
        Tooltip("Each prop's own wireframe (the eye box in the list).");

        bool gizmo = _config.PropGizmo;
        if (ImGui.Checkbox("Gizmo on the chosen prop", ref gizmo))
        {
            _config.PropGizmo = gizmo;
            _config.Save();
        }
        if (gizmo)
        {
            ImGui.SameLine();
            if (ImGui.RadioButton("Move###prop_gizmo_move", _config.PropGizmoMove))
            {
                _config.PropGizmoMove = true;
                _config.Save();
            }
            ImGui.SameLine();
            if (ImGui.RadioButton("Rotate###prop_gizmo_rotate", !_config.PropGizmoMove))
            {
                _config.PropGizmoMove = false;
                _config.Save();
            }
            ImGui.SameLine();
            bool worldAxes = _config.PropGizmoWorldAxes;
            if (ImGui.Checkbox("World axes###prop_gizmo_world", ref worldAxes))
            {
                _config.PropGizmoWorldAxes = worldAxes;
                _config.Save();
            }
        }
    }

    // ---- Adding props

    private void DrawAdd()
    {
        // On the character chosen at the top of the window.
        _addOn = _selection.Actor;
        if (!_addOn.IsSet)
        {
            ImGui.TextDisabled("Choose a character at the top first.");
            return;
        }

        DrawAddBone();

        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        using (ImRaii.Disabled(!_addOn.IsSet))
        {
            if (ImGui.Button("Add hand colliders###prop_add_hands", new Vector2(half, 0)) && _addOn.IsSet)
            {
                var who = _addOn;
                bool fingers = _withFingers;
                _props.WithSkeleton(who.Address, who.ObjectIndex,
                    (in ActorSkeleton skeleton) => PropService.HandProps(skeleton, who.ObjectIndex, who.Name, fingers),
                    hands =>
                    {
                        if (hands == null || hands.Count == 0)
                        {
                            Plugin.Log.Warning("Limber: couldn't read that character's hand bones for the hand colliders.");
                            return;
                        }
                        Props.AddRange(hands);
                        _overlay.Selected = hands[0];
                        Changed(true);
                    });
            }
            Tooltip("A pill on each palm (and fingers).");
            ImGui.SameLine();
            ImGui.Checkbox("With fingers###prop_add_fingers", ref _withFingers);

            float handSize = _config.HandColliderSize;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
            if (ImGui.SliderFloat("Hand collider size###prop_hand_size", ref handSize, 0.25f, 4f, "%.2fx"))
                _config.HandColliderSize = handSize;
            if (ImGui.IsItemDeactivatedAfterEdit())
                _config.Save();
            Tooltip("Makes every hand collider thicker or thinner at once.");

            string bone = BoneToAddOn();
            if (ImGui.Button($"Add on {HandleCatalog.Label(bone)}###prop_add_bone", new Vector2(half, 0)) && _addOn.IsSet)
            {
                var prop = new PropCollider
                {
                    Name = $"Collider {Props.Count + 1}",
                    ParentCharacter = _addOn.Name,
                    ParentIndexHint = _addOn.ObjectIndex,
                    ParentBone = bone,
                };
                Props.Add(prop);
                _overlay.Selected = prop;
                Changed(true);
            }
            Tooltip("Follows that bone.");
            ImGui.SameLine();
            if (ImGui.Button("Add in the world###prop_add_world", new Vector2(half, 0)) && _addOn.IsSet)
            {
                _props.WithSkeleton(_addOn.Address, _addOn.ObjectIndex,
                    (in ActorSkeleton skeleton) => (Vector3?)(skeleton.RootPosition + new Vector3(0f, 1f * skeleton.RootScale.Y, 0f)),
                    spot =>
                    {
                        if (spot == null)
                            return;
                        var prop = new PropCollider { Name = $"Collider {Props.Count + 1}", Offset = spot.Value, ScaleWithCharacter = false };
                        Props.Add(prop);
                        _overlay.Selected = prop;
                        Changed(true);
                    });
            }
            Tooltip("Stays where you put it.");
        }
    }

    private string BoneToAddOn()
    {
        if (_addBone != null && _addBoneFor == _addOn.Address)
            return _addBone;
        return _selection.Actor.Address == _addOn.Address && !string.IsNullOrEmpty(_selection.Bone) ? _selection.Bone! : "j_kosi";
    }

    // Pick any bone of the character to add a collider on (e.g. the penis, a breast, a finger).
    private void DrawAddBone()
    {
        if (!_addOn.IsSet)
            return;
        ImGui.Text("Bone:");
        ImGui.SameLine();
        ImGui.TextColored(Accent, HandleCatalog.Label(BoneToAddOn()));
        if (_addNamesAddress != _addOn.Address)
        {
            _addNamesAddress = _addOn.Address;
            _addNames = null;
            _addNamesPending = false;
        }
        if (_addNames == null && !_addNamesPending)
        {
            _addNamesPending = true;
            var asked = _addOn.Address;
            _props.WithSkeleton(_addOn.Address, _addOn.ObjectIndex, (in ActorSkeleton skeleton) => skeleton.AllBoneNames(_checkCache), names =>
            {
                if (_addNamesAddress == asked)
                    _addNames = names;
                _addNamesPending = false;
            });
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###prop_add_bone_search", "Search their bones to add on (e.g. penis, breast, hand, finger)", ref _addBoneSearch, 64);
        if (_addBoneSearch.Length == 0 || _addNames == null)
            return;
        bool adult = Limber.Koi.Safety.AdultAllowed(_addOn.Address);
        using var list = ImRaii.Child("###prop_add_bone_list", new Vector2(-1, 110 * ImGuiHelpers.GlobalScale), true);
        if (!list.Success)
            return;
        foreach (var name in _addNames)
        {
            if (!HandleCatalog.IsPickable(name, adult))
                continue; // body mod bones: adult bodies only
            string label = HandleCatalog.Label(name);
            if (!name.Contains(_addBoneSearch, StringComparison.OrdinalIgnoreCase) && !label.Contains(_addBoneSearch, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ImGui.Selectable($"{(label == name ? name : $"{label}  ({name})")}###prop_add_pick_{name}", _addBone == name && _addBoneFor == _addOn.Address))
            {
                _addBone = name;
                _addBoneFor = _addOn.Address;
                _addBoneSearch = string.Empty;
            }
        }
    }

    // ---- The list

    private void DrawList()
    {
        if (Props.Count == 0)
        {
            ImGui.TextDisabled("None yet.");
            return;
        }

        var placed = _props.World;
        float height = Math.Min(Props.Count, 8) * ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().WindowPadding.Y * 2;
        using (var child = ImRaii.Child("###prop_list", new Vector2(-1, height), true))
        {
            if (child.Success)
            {
                foreach (var prop in Props.ToList())
                {
                    using var id = ImRaii.PushId(prop.Id.ToString());
                    bool enabled = prop.Enabled;
                    if (ImGui.Checkbox("###on", ref enabled))
                    {
                        prop.Enabled = enabled;
                        Changed(true);
                    }
                    Tooltip("On / off (collisions and wireframe)");
                    ImGui.SameLine();
                    bool visible = prop.Visible;
                    if (ImGui.Checkbox("###seen", ref visible))
                    {
                        prop.Visible = visible;
                        Changed(true);
                    }
                    Tooltip("Show its wireframe (it still collides when hidden)");
                    ImGui.SameLine();
                    string place = prop.IsWorld ? "in the world" : $"{prop.ParentCharacter}: {HandleCatalog.Label(prop.ParentBone)}";
                    bool here = !prop.Enabled || placed.Any(p => p.Id == prop.Id);
                    using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled), !here))
                    {
                        if (ImGui.Selectable($"{prop.Name}  -  {place}###pick", _overlay.Selected == prop))
                            _overlay.Selected = prop;
                    }
                }
            }
        }

        if (ImGui.SmallButton("Remove all###prop_remove_all"))
        {
            Props.Clear();
            _overlay.Selected = null;
            Changed(true);
        }
        Tooltip("Removes every collider (undo brings them back).");
    }

    // ---- Editing one prop

    // ---- Motion props: piston, wheel, cycle

    private List<MotionProp> MotionList => _config.Motions ??= new();

    private void DrawMotions()
    {
        if (Motions != null)
        {
            bool playing = Motions.Playing;
            if (ImGui.Checkbox("Playing###motion_playing", ref playing))
                Motions.Playing = playing;
            Tooltip("Pause or play every motion.");

            // Restart from the beginning, all at once (so they line up), or one kind at a time.
            ImGui.SameLine();
            ImGui.TextUnformatted("Restart:");
            ImGui.SameLine();
            if (ImGui.SmallButton("All###motion_restart_all"))
                Restart(null);
            ImGui.SameLine();
            if (ImGui.SmallButton("Pistons###motion_restart_piston"))
                Restart(MotionKind.Piston);
            ImGui.SameLine();
            if (ImGui.SmallButton("Wheels###motion_restart_wheel"))
                Restart(MotionKind.Wheel);
            ImGui.SameLine();
            if (ImGui.SmallButton("Cycles###motion_restart_cycle"))
                Restart(MotionKind.Cycle);
            ImGui.SameLine();
            if (ImGui.SmallButton("Turns###motion_restart_turn"))
                Restart(MotionKind.Turn);
        }

        _addOn = _selection.Actor;
        if (_addOn.IsSet)
        {
            string bone = BoneToAddOn();
            ImGui.TextDisabled($"Adds on {HandleCatalog.Label(bone)}:");
            float third = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 3) / 4f;
            foreach (var kind in new[] { MotionKind.Piston, MotionKind.Wheel, MotionKind.Cycle, MotionKind.Turn })
            {
                if (kind != MotionKind.Piston)
                    ImGui.SameLine();
                if (ImGui.Button($"{kind}###motion_add_{kind}", new Vector2(third, 0)))
                    AddMotion(kind, bone);
                Tooltip(kind switch
                {
                    MotionKind.Piston => "Moves the bone forward and back along a line.",
                    MotionKind.Wheel => "Moves the bone round a centre: a full circle, or back and forth over an angle.",
                    MotionKind.Cycle => "Moves the bone through a list of points.",
                    _ => "Turns the bone where it is, back and forth or all the way round: rocking or twisting the hips, the chest, the head...",
                });
            }
        }
        else
        {
            ImGui.TextDisabled("Choose a character at the top to add one.");
        }

        var list = MotionList;
        MotionProp? remove = null;
        foreach (var m in list)
        {
            using var id = ImRaii.PushId("motion_" + m.Id);
            bool on = m.Enabled;
            if (ImGui.Checkbox("###on", ref on))
            {
                m.Enabled = on;
                _config.Save();
            }
            ImGui.SameLine();
            bool shown = m.Visible;
            if (ImGui.Checkbox("###shown", ref shown))
            {
                m.Visible = shown;
                _config.Save();
            }
            Tooltip("Show its path.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Delete###delete"))
                remove = m;
            ImGui.SameLine();
            if (ImGui.Selectable($"{m.Name}  ({m.Character}: {HandleCatalog.Label(m.Bone)})###select", _motionSelected == m.Id))
                _motionSelected = m.Id;
        }
        if (remove != null)
        {
            list.Remove(remove);
            _config.Save();
        }

        var selected = list.Find(m => m.Id == _motionSelected);
        if (selected != null)
        {
            ImGui.Separator();
            using var id = ImRaii.PushId("motion_edit_" + selected.Id);
            DrawMotionEditor(selected);
        }
    }

    private void Restart(MotionKind? kind)
    {
        foreach (var m in MotionList)
            if (kind == null || m.Kind == kind)
            {
                m.Phase = 0;
                m.Waiting = 0;
            }
    }

    private void AddMotion(MotionKind kind, string bone)
    {
        var m = new MotionProp
        {
            Kind = kind,
            Name = $"{kind} {MotionList.Count + 1}",
            Character = _addOn.Name,
            IndexHint = _addOn.ObjectIndex,
            Bone = bone,
        };
        if (kind == MotionKind.Turn)
        {
            // (a twist left and right, 30 degrees in all, to start from)
            m.FullSpin = false;
            m.Angle = 30f;
            m.Pitch = -90f;
        }
        if (kind == MotionKind.Cycle)
            m.Points = new() { new MotionPoint(new Vector3(0f, 0.05f, 0.05f)), new MotionPoint(new Vector3(0f, 0f, 0.1f)) };
        MotionList.Add(m);
        _motionSelected = m.Id;
        _config.Save();
    }

    private void DrawMotionEditor(MotionProp m)
    {
        if (ImGui.Button("Delete this motion###motion_delete"))
        {
            MotionList.Remove(m);
            _config.Save();
            return;
        }
        string name = m.Name;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.InputText("Name###motion_name", ref name, 64))
            m.Name = name;
        SaveWhenDone();

        ImGui.TextUnformatted($"Bone: {HandleCatalog.Label(m.Bone)}");
        if (_addOn.IsSet)
        {
            ImGui.SameLine();
            string bone = BoneToAddOn();
            if (bone != m.Bone && ImGui.SmallButton($"Move to {HandleCatalog.Label(bone)}###motion_rebone"))
            {
                m.Bone = bone;
                m.Character = _addOn.Name;
                m.IndexHint = _addOn.ObjectIndex;
                _config.Save();
            }
        }

        float speed = m.Speed;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.SliderFloat("Speed###motion_speed", ref speed, 0f, 5f, "%.2f / s"))
            m.Speed = speed;
        SaveWhenDone();
        Tooltip(m.Kind switch
        {
            MotionKind.Piston => "Strokes per second.",
            MotionKind.Wheel => "Turns (or swings) per second.",
            MotionKind.Turn => "Swings (or full turns) per second.",
            _ => "Laps per second.",
        });

        float delay = m.Delay;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.DragFloat("Delay (s)###motion_delay", ref delay, 0.05f, 0f, 60f, "%.2f"))
            m.Delay = Math.Clamp(delay, 0f, 60f);
        SaveWhenDone();
        Tooltip("Waits this long at the start after each stroke / turn / lap before going again.");

        int pattern = (int)m.Pattern;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.Combo("Pattern###motion_pattern", ref pattern, PatternNames, PatternNames.Length))
        {
            m.Pattern = (MotionPattern)pattern;
            _config.Save();
        }
        Tooltip("Smooth: eases in and out.  Steady: same speed.  Thrust: quick out, slow back.\nPull: slow out, quick back.  Bounce: sharp turn at the start.  Pause: holds at each end.\nRandom: every stroke a little different.");

        if (m.Kind != MotionKind.Cycle)
        {
            var direction = new Vector2(m.Yaw, m.Pitch);
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
            if (ImGui.DragFloat2(m.Kind == MotionKind.Piston ? "Direction (°)###motion_dir" : "Axle (°)###motion_dir", ref direction, 0.5f, -180f, 180f, "%.0f"))
            {
                m.Yaw = direction.X;
                m.Pitch = direction.Y;
            }
            SaveWhenDone();
            Tooltip("Turn (around) and tilt (up / down), from straight forward of the character.");
        }

        if (m.Kind == MotionKind.Turn)
        {
            // the three plain ways to turn, one press each (they set the axle above)
            ImGui.TextDisabled("Turns:");
            ImGui.SameLine();
            if (ImGui.SmallButton("Twist (left / right)###motion_turn_twist")) { m.Yaw = 0f; m.Pitch = -90f; _config.Save(); }
            Tooltip("Round the up and down axle: the hips or chest twisting left and right.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Rock (forward / back)###motion_turn_rock")) { m.Yaw = 90f; m.Pitch = 0f; _config.Save(); }
            Tooltip("Round the side to side axle: the hips tilting forward and back.");
            ImGui.SameLine();
            if (ImGui.SmallButton("Sway (side to side)###motion_turn_sway")) { m.Yaw = 0f; m.Pitch = 0f; _config.Save(); }
            Tooltip("Round the front to back axle: the hips tipping to one side and the other.");
            bool full = m.FullSpin;
            if (ImGui.Checkbox("Full spin###motion_tfull", ref full))
            {
                m.FullSpin = full;
                _config.Save();
            }
            Tooltip("On: keeps turning all the way round. Off: swings back and forth over the angle.");
            if (!m.FullSpin)
            {
                ImGui.SameLine();
                float angle = m.Angle;
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.5f);
                if (ImGui.SliderFloat("Angle###motion_tangle", ref angle, 1f, 180f, "%.0f°"))
                    m.Angle = angle;
                SaveWhenDone();
                Tooltip("How far it swings in all.");
                bool centred = m.Centered;
                if (ImGui.Checkbox("Both ways###motion_tcentre", ref centred))
                {
                    m.Centered = centred;
                    _config.Save();
                }
                Tooltip("On: swings the same amount each way from how the bone is held. Off: one way from how it's held, and back.");
                ImGui.SameLine();
            }
            bool reverse = m.Reverse;
            if (ImGui.Checkbox("Reverse###motion_treverse", ref reverse))
            {
                m.Reverse = reverse;
                _config.Save();
            }
            Tooltip("Turns the other way.");
        }

        switch (m.Kind)
        {
            case MotionKind.Piston:
            {
                float distance = m.Distance * 100f;
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
                if (ImGui.DragFloat("Distance (cm)###motion_distance", ref distance, 0.1f, -100f, 100f, "%.1f"))
                    m.Distance = distance / 100f;
                SaveWhenDone();
                break;
            }

            case MotionKind.Wheel:
            {
                var center = m.Center * 100f;
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
                if (ImGui.DragFloat3("Centre (cm)###motion_center", ref center, 0.1f, -100f, 100f, "%.1f"))
                    m.Center = center / 100f;
                SaveWhenDone();
                Tooltip("Where the wheel's middle is, from the bone (left, up, forward). The distance is its radius.");

                bool full = m.FullSpin;
                if (ImGui.Checkbox("Full spin###motion_full", ref full))
                {
                    m.FullSpin = full;
                    _config.Save();
                }
                Tooltip("On: keeps turning all the way round. Off: swings back and forth over the angle.");
                if (!m.FullSpin)
                {
                    ImGui.SameLine();
                    float angle = m.Angle;
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.5f);
                    if (ImGui.SliderFloat("Angle###motion_angle", ref angle, 1f, 360f, "%.0f°"))
                        m.Angle = angle;
                    SaveWhenDone();
                }
                bool reverse = m.Reverse;
                if (ImGui.Checkbox("Reverse###motion_reverse", ref reverse))
                {
                    m.Reverse = reverse;
                    _config.Save();
                }
                ImGui.SameLine();
                bool turn = m.TurnBone;
                if (ImGui.Checkbox("Turn the bone too###motion_turn", ref turn))
                {
                    m.TurnBone = turn;
                    _config.Save();
                }
                Tooltip("The bone also turns with the wheel, not just goes round.");
                break;
            }

            case MotionKind.Cycle:
            {
                bool curved = m.Curved;
                if (ImGui.Checkbox("Curved###motion_curved", ref curved))
                {
                    m.Curved = curved;
                    _config.Save();
                }
                Tooltip("On: a smooth curve through the points. Off: straight lines between them.");
                ImGui.SameLine();
                bool back = m.BackAndForth;
                if (ImGui.Checkbox("Back and forth###motion_back", ref back))
                {
                    m.BackAndForth = back;
                    _config.Save();
                }
                Tooltip("On: goes to the last point and back the same way. Off: loops back to the start.");

                // Its points can be dragged on screen while this is open.
                if (Motions != null)
                {
                    Motions.Editing = m.Id;
                    Motions.EditingFrame = ImGui.GetFrameCount();
                }
                ImGui.TextDisabled(m.BackAndForth
                    ? "The bone goes from point 1 to the last point and back along the line."
                    : "The bone goes round all the points and back to point 1, in a loop.");
                ImGui.TextDisabled("Drag the green dots on the character to reshape the line (its path must be shown: the second box in the list).");

                float startSharp = m.StartSharpness;
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.4f);
                if (ImGui.SliderFloat("Point 1: corner###motion_start_sharp", ref startSharp, 0f, 1f, "%.2f"))
                    m.StartSharpness = startSharp;
                SaveWhenDone();
                Tooltip("Point 1 is where the bone is held (move the bone itself to move it).\n0 = the line curves smoothly through it, 1 = a sharp corner.");

                var points = m.Points;
                int removeAt = -1, insertAfter = -1;
                for (int i = 0; i < points.Count; i++)
                {
                    using var pid = ImRaii.PushId(i);
                    var p = points[i];
                    ImGui.Separator();
                    ImGui.TextUnformatted($"Point {i + 2}");
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Add after###motion_point_insert"))
                        insertAfter = i;
                    Tooltip("Adds a new point between this one and the next.");
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Remove###motion_point_remove"))
                        removeAt = i;

                    var v = p.Value * 100f;
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
                    if (ImGui.DragFloat3("Position (cm)###motion_point", ref v, 0.1f, -200f, 200f, "%.1f"))
                        Replace(m, i, p.With(v / 100f));
                    SaveWhenDone();
                    Tooltip("Where the bone goes, from point 1: left / up / forward of the character.");

                    var turn = new Vector3(p.Yaw, p.Pitch, p.Roll);
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
                    if (ImGui.DragFloat3("Rotation (°)###motion_point_turn", ref turn, 0.5f, -180f, 180f, "%.0f"))
                    {
                        var q = p.Copy();
                        q.Yaw = turn.X;
                        q.Pitch = turn.Y;
                        q.Roll = turn.Z;
                        Replace(m, i, q);
                    }
                    SaveWhenDone();
                    Tooltip("How the bone is turned when it gets here (around, forward / back, sideways), on top of how it's held.\nIt turns smoothly from point to point. All 0: it keeps the held turn.");

                    float sharp = p.Sharpness;
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.4f);
                    if (ImGui.SliderFloat("Corner###motion_point_sharp", ref sharp, 0f, 1f, "%.2f"))
                    {
                        var q = p.Copy();
                        q.Sharpness = sharp;
                        Replace(m, i, q);
                    }
                    SaveWhenDone();
                    Tooltip("0 = the line curves smoothly through this point, 1 = a sharp corner here.");
                }
                ImGui.Separator();
                if (removeAt >= 0)
                {
                    var copy = new List<MotionPoint>(m.Points);
                    copy.RemoveAt(removeAt);
                    m.Points = copy;
                    _config.Save();
                }
                else if (insertAfter >= 0)
                {
                    var copy = new List<MotionPoint>(m.Points);
                    var a = copy[insertAfter];
                    var next = insertAfter + 1 < copy.Count ? copy[insertAfter + 1].Value : (m.BackAndForth ? a.Value + new Vector3(0f, 0f, 0.05f) : Vector3.Zero);
                    var mid = a.With((a.Value + next) * 0.5f);
                    mid.Sharpness = a.Sharpness;
                    copy.Insert(insertAfter + 1, mid);
                    m.Points = copy;
                    _config.Save();
                }
                if (ImGui.Button("Add point###motion_point_add"))
                {
                    var last = m.Points.Count > 0 ? m.Points[^1] : null;
                    var added = last?.With(last.Value + new Vector3(0f, 0f, 0.05f)) ?? new MotionPoint(new Vector3(0f, 0f, 0.05f));
                    m.Points = new List<MotionPoint>(m.Points) { added };
                    _config.Save();
                }
                Tooltip("Adds another spot at the end for the bone to travel to (it starts a little past the last one).");
                break;
            }
        }
    }

    private static void Replace(MotionProp m, int index, MotionPoint point)
    {
        var copy = new List<MotionPoint>(m.Points);
        copy[index] = point;
        m.Points = copy;
    }

    // Both collision strengths in one place: bones (here) and the live mesh's (same as in Rigging > Live mesh).
    private void DrawStrength()
    {
        float bone = Math.Clamp(_config.PropBoneStrength, 0f, 1f) * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.SliderFloat("Bone collision strength###prop_bone_strength", ref bone, 0f, 100f, "%.0f%%"))
            _config.PropBoneStrength = bone / 100f;
        if (ImGui.IsItemDeactivatedAfterEdit())
            _config.Save();
        Tooltip("How hard colliders push the soft body bones. Lower lets the breast / testicle give in.");

        float mesh = Math.Clamp(Limber.Gpu.LiveSoftBody.Strength, 0f, 1f) * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.SliderFloat("Mesh collision strength###prop_mesh_strength", ref mesh, 0f, 100f, "%.0f%%"))
            Limber.Gpu.LiveSoftBody.Strength = mesh / 100f;
        Tooltip("How hard colliders dent the live mesh. Lower lets the skin seep in.");
    }

    private static readonly (string Name, string Tip)[] ShapeNames =
    [
        ("Capsule", "Pill-shaped: a line with a radius, round at both ends."),
        ("Ball", "A ball (a capsule with no length)."),
        ("Box", "A box with flat sides (slightly rounded corners)."),
        ("Board", "A wide, thin box: a shelf or table. Flattens a breast resting on it instead of pushing it into the body."),
        ("Cylinder", "Round with flat ends: a post, a can, a roller."),
        ("Disc", "A wide, flat cylinder: a plate or round tabletop."),
        ("Tube", "A hollow cylinder, open at both ends: things can go through it."),
        ("Ring", "A doughnut: a hoop to go round something."),
        ("Cone", "Wide at the bottom, narrow (or pointed) at the top."),
        ("Egg", "A ball stretched to any width, height and depth."),
        ("Dome", "Half a ball, flat side down."),
        ("Wedge", "A ramp: a box cut from one top edge to the opposite bottom edge."),
    ];

    private void DrawEditor(PropCollider prop)
    {
        bool found = _props.World.Any(p => p.Id == prop.Id);
        if (prop.Enabled && !found)
        {
            ImGui.TextColored(Warning, prop.IsWorld ? "Not placed." :
                $"Not placed: {prop.ParentCharacter} isn't here, or has no bone \"{prop.ParentBone}\".");
        }

        string name = prop.Name;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputText("###prop_name", ref name, 64))
        {
            prop.Name = name;
            Changed(false);
        }
        SaveWhenDone();

        bool enabled = prop.Enabled;
        if (ImGui.Checkbox("On###prop_on", ref enabled))
        {
            prop.Enabled = enabled;
            Changed(true);
        }
        ImGui.SameLine();
        bool visible = prop.Visible;
        if (ImGui.Checkbox("Show wireframe###prop_visible", ref visible))
        {
            prop.Visible = visible;
            Changed(true);
        }
        bool bones = prop.BoneCollision;
        if (ImGui.Checkbox("Bone collision###prop_bones", ref bones))
        {
            prop.BoneCollision = bones;
            Changed(true);
        }
        Tooltip("Pushes the soft body bones: moves the breast / testicle as a whole.");
        ImGui.SameLine();
        bool mesh = prop.MeshCollision;
        if (ImGui.Checkbox("Mesh collision###prop_mesh", ref mesh))
        {
            prop.MeshCollision = mesh;
            Changed(true);
        }
        Tooltip("Dents the skin of the live mesh (Rigging > Live mesh).");
        float boneStrength = Math.Clamp(prop.BoneStrength, 0f, 1f) * 100f;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(160f * ImGuiHelpers.GlobalScale));
        using (ImRaii.Disabled(!prop.BoneCollision))
        {
            if (ImGui.SliderFloat("Bone strength###prop_bone_strength", ref boneStrength, 0f, 100f, "%.0f%%"))
            {
                prop.BoneStrength = boneStrength / 100f;
                Changed(false);
            }
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            Changed(true);
        Tooltip("This collider's own bone collision strength (on top of the overall one).");
        ImGui.SameLine();
        float meshStrength = Math.Clamp(prop.MeshStrength, 0f, 1f) * 100f;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(160f * ImGuiHelpers.GlobalScale));
        using (ImRaii.Disabled(!prop.MeshCollision))
        {
            if (ImGui.SliderFloat("Mesh strength###prop_mesh_strength", ref meshStrength, 0f, 100f, "%.0f%%"))
            {
                prop.MeshStrength = meshStrength / 100f;
                Changed(false);
            }
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            Changed(true);
        Tooltip("This collider's own mesh collision strength (on top of the overall one).");
        float cling = Math.Clamp(prop.Cling, 0f, 1f) * 100f;
        ImGui.SetNextItemWidth(Limber.UI.Fit.Fixed(160f * ImGuiHelpers.GlobalScale));
        using (ImRaii.Disabled(!prop.MeshCollision))
        {
            if (ImGui.SliderFloat("Skin cling###prop_cling", ref cling, 0f, 100f, "%.0f%%"))
            {
                prop.Cling = cling / 100f;
                Changed(false);
            }
        }
        if (ImGui.IsItemDeactivatedAfterEdit())
            Changed(true);
        Tooltip("Skin near it is drawn onto it and wraps round it (something held between the breasts). Live mesh soft body only.");
        ImGui.SameLine();
        bool scaled = prop.ScaleWithCharacter;
        if (ImGui.Checkbox("Scale with character###prop_scaled", ref scaled))
        {
            prop.ScaleWithCharacter = scaled;
            Changed(true);
        }
        Tooltip("Scales with the character.");

        // Shape: a capsule (round) or a box (flat sides).
        // (the list: plain shapes and a few ready-sized ones; what's shown is what it is now)
        int now = prop.Form > 0 ? (prop.Form == 1 && prop.Height <= 0.05f && prop.Width >= prop.Height * 4f ? 5 : prop.Form + 3)
            : prop.Box ? (prop.Height <= 0.05f && prop.Width >= 0.2f && prop.Depth >= 0.2f ? 3 : 2)
            : prop.Length <= 0f ? 1 : 0;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.BeginCombo("Shape###prop_shape", ShapeNames[now].Name))
        {
            for (int i = 0; i < ShapeNames.Length; i++)
            {
                if (ImGui.Selectable(ShapeNames[i].Name + "###prop_shape_" + i, i == now) && i != now)
                {
                    switch (i)
                    {
                        case 0: prop.Form = 0; prop.Box = false; if (prop.Length <= 0f) prop.Length = 0.10f; break;
                        case 1: prop.Form = 0; prop.Box = false; prop.Length = 0f; break;
                        case 2: prop.Form = 0; prop.Box = true; if (prop.Height <= 0.05f) prop.Height = 0.10f; break;
                        case 3: prop.Form = 0; prop.Box = true; prop.Width = 0.45f; prop.Height = 0.03f; prop.Depth = 0.35f; break;
                        case 4: prop.Form = 1; prop.Width = 0.10f; prop.Height = 0.20f; break;
                        case 5: prop.Form = 1; prop.Width = 0.30f; prop.Height = 0.03f; break;
                        case 6: prop.Form = 2; prop.Width = 0.12f; prop.Height = 0.20f; prop.Depth = 0.015f; break;
                        case 7: prop.Form = 3; prop.Width = 0.12f; prop.Height = 0.025f; break;
                        case 8: prop.Form = 4; prop.Width = 0.12f; prop.Height = 0.20f; prop.Depth = 0f; break;
                        case 9: prop.Form = 5; prop.Width = 0.12f; prop.Height = 0.18f; prop.Depth = 0.12f; break;
                        case 10: prop.Form = 6; prop.Width = 0.20f; break;
                        default: prop.Form = 7; prop.Width = 0.30f; prop.Height = 0.15f; prop.Depth = 0.30f; break;
                    }
                    Changed(true);
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(ShapeNames[i].Tip);
            }
            ImGui.EndCombo();
        }
        Tooltip(ShapeNames[now].Tip);

        // Size, in centimetres.
        if (prop.Form > 0)
        {
            void One(string label, string id, Func<float> get, Action<float> set, float min, string tip)
            {
                float v = get() * 100f;
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
                if (ImGui.DragFloat(label + "###prop_form_" + id, ref v, 0.1f, min, 2000f, "%.1f"))
                {
                    set(Math.Clamp(v, min, 2000f) / 100f);
                    Changed(false);
                }
                SaveWhenDone();
                Tooltip(tip);
            }
            switch (prop.Form)
            {
                case 1:
                    One("Width (cm)", "w", () => prop.Width, v => prop.Width = v, 0.2f, "Across (its diameter).");
                    One("Length (cm)", "h", () => prop.Height, v => prop.Height = v, 0.2f, "Along its own up axis. Flat ends.");
                    break;
                case 2:
                    One("Width (cm)", "w", () => prop.Width, v => prop.Width = v, 0.4f, "Across the outside.");
                    One("Length (cm)", "h", () => prop.Height, v => prop.Height = v, 0.2f, "Along its own up axis. Open at both ends.");
                    One("Wall (cm)", "d", () => prop.Depth, v => prop.Depth = v, 0.2f, "How thick its wall is (at most a quarter of the width: the rest is the hole).");
                    break;
                case 3:
                    One("Width (cm)", "w", () => prop.Width, v => prop.Width = v, 0.4f, "Across the outside.");
                    One("Thickness (cm)", "h", () => prop.Height, v => prop.Height = v, 0.2f, "How thick the ring itself is (at most half the width).");
                    break;
                case 4:
                    One("Bottom width (cm)", "w", () => prop.Width, v => prop.Width = v, 0.2f, "Across its bottom.");
                    One("Height (cm)", "h", () => prop.Height, v => prop.Height = v, 0.2f, "Along its own up axis.");
                    One("Top width (cm)", "d", () => prop.Depth, v => prop.Depth = v, 0f, "Across its top (0 = a point).");
                    break;
                case 6:
                    One("Width (cm)", "w", () => prop.Width, v => prop.Width = v, 0.2f, "Across its flat side (it's half as high).");
                    break;
                default:
                {
                    var box3 = new Vector3(prop.Width, prop.Height, prop.Depth) * 100f;
                    ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
                    if (ImGui.DragFloat3("Size (cm)###prop_form_size", ref box3, 0.2f, 0.2f, 2000f, "%.1f"))
                    {
                        prop.Width = Math.Clamp(box3.X, 0.2f, 2000f) / 100f;
                        prop.Height = Math.Clamp(box3.Y, 0.2f, 2000f) / 100f;
                        prop.Depth = Math.Clamp(box3.Z, 0.2f, 2000f) / 100f;
                        Changed(false);
                    }
                    SaveWhenDone();
                    Tooltip(prop.Form == 5 ? "Width, height and depth (its own x, up and z)." : "Width, height and depth: it slopes down from the top of one side to the bottom of the other.");
                    break;
                }
            }
        }
        else if (prop.Box)
        {
            var box = new Vector3(prop.Width, prop.Height, prop.Depth) * 100f;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
            if (ImGui.DragFloat3("Size (cm)###prop_box_size", ref box, 0.2f, 0.2f, 2000f, "%.1f"))
            {
                prop.Width = Math.Clamp(box.X, 0.2f, 2000f) / 100f;
                prop.Height = Math.Clamp(box.Y, 0.2f, 2000f) / 100f;
                prop.Depth = Math.Clamp(box.Z, 0.2f, 2000f) / 100f;
                Changed(false);
            }
            SaveWhenDone();
            Tooltip("Width, height and depth (its own x, up and z).");
        }
        else
        {
        float radius = prop.Radius * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.DragFloat("Radius (cm)###prop_radius", ref radius, 0.05f, 0.1f, 200f, "%.1f"))
        {
            prop.Radius = Math.Clamp(radius, 0.1f, 200f) / 100f;
            Changed(false);
        }
        SaveWhenDone();
        float length = prop.Length * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.DragFloat("Length (cm)###prop_length", ref length, 0.1f, 0f, 500f, "%.1f"))
        {
            prop.Length = Math.Clamp(length, 0f, 500f) / 100f;
            Changed(false);
        }
        SaveWhenDone();
        Tooltip("Between the centres of the two round ends (0 = a ball).");
        }

        // Placement.
        var offset = prop.Offset * 100f;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.DragFloat3(prop.IsWorld ? "Position (cm)###prop_offset" : "Offset (cm)###prop_offset", ref offset, 0.1f))
        {
            if (MathUtil.IsFinite(offset))
                prop.Offset = offset / 100f;
            Changed(false);
        }
        SaveWhenDone();
        Tooltip(prop.IsWorld ? "Where it is in the world." : "From the bone, along the bone's own axes.");
        var turn = new Vector3(prop.Pitch, prop.Yaw, prop.Roll);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.6f);
        if (ImGui.DragFloat3("Rotation (°)###prop_rotation", ref turn, 0.5f))
        {
            if (MathUtil.IsFinite(turn))
            {
                prop.Pitch = turn.X;
                prop.Yaw = turn.Y;
                prop.Roll = turn.Z;
            }
            Changed(false);
        }
        SaveWhenDone();

        if (ImGui.SmallButton("Centre on bone###prop_zero_offset"))
        {
            prop.Offset = prop.IsWorld ? prop.Offset : Vector3.Zero;
            Changed(true);
        }
        ImGui.SameLine();
        if (ImGui.SmallButton("Reset rotation###prop_zero_rotation"))
        {
            prop.Pitch = prop.Yaw = prop.Roll = 0f;
            Changed(true);
        }

        DrawParent(prop);

        ImGui.Spacing();
        float third = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3f;
        if (ImGui.Button("Duplicate###prop_duplicate", new Vector2(third, 0)))
        {
            var copy = prop.Clone();
            copy.Id = Guid.NewGuid();
            copy.Name = prop.Name + " copy";
            Props.Insert(Props.IndexOf(prop) + 1, copy);
            _overlay.Selected = copy;
            Changed(true);
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(prop.IsWorld || OtherSide(prop.ParentBone) == null))
        {
            if (ImGui.Button("Mirror copy###prop_mirror", new Vector2(third, 0)))
            {
                Mirror(prop);
            }
        }
        Tooltip("A copy on the other side.");
        ImGui.SameLine();
        if (ImGui.Button("Delete###prop_delete", new Vector2(third, 0)))
        {
            Props.Remove(prop);
            _overlay.Selected = null;
            Changed(true);
        }
    }

    // Which character and bone it's on.
    private void DrawParent(PropCollider prop)
    {
        ImGui.Spacing();
        ImGui.Text("On:");
        ImGui.SameLine();
        var characters = _selection.ListCharacters();
        string preview = prop.IsWorld ? "Nothing (stays in the world)" : prop.ParentCharacter;
        ImGui.SetNextItemWidth(-1);
        using (var combo = ImRaii.Combo("###prop_parent", preview))
        {
            if (combo.Success)
            {
                if (ImGui.Selectable("Nothing (stays in the world)###prop_parent_world", prop.IsWorld))
                    Reparent(prop, default, null);
                foreach (var character in characters)
                {
                    bool current = !prop.IsWorld && character.Name == prop.ParentCharacter && character.ObjectIndex == prop.ParentIndexHint;
                    if (ImGui.Selectable($"{character.Label}###prop_parent_{character.Address:X}", current))
                        Reparent(prop, character, string.IsNullOrEmpty(prop.ParentBone) ? "j_kosi" : prop.ParentBone);
                }
            }
        }
        if (prop.IsWorld)
            return;

        ImGui.Text("Bone:");
        ImGui.SameLine();
        ImGui.TextColored(Accent, $"{HandleCatalog.Label(prop.ParentBone)}  ({prop.ParentBone})");
        ImGui.SameLine();
        if (ImGui.SmallButton("Check this bone###prop_check_bone") && PropService.Find(Plugin.ObjectTable, prop, Plugin.ClientState.IsGPosing, out var ca, out var ci))
        {
            var name = prop.ParentBone;
            _boneCheck = ["Checking..."];
            _props.WithSkeleton(ca, ci, (in ActorSkeleton skeleton) => skeleton.DescribeBone(name, _checkCache), lines =>
                _boneCheck = lines?.ToArray() ?? ["Couldn't read the skeleton."]);
        }
        Tooltip("Lists every skeleton of this character that has this bone (the body and any extra ones) and where each\n" +
                "copy is. Copy it to me if a collider or a pose doesn't follow what's drawn (Ctrl+click a line copies it).");
        if (_boneCheck != null)
            foreach (var line in _boneCheck)
            {
                ImGui.TextWrapped(line);
                if (ImGui.IsItemClicked() && ImGui.GetIO().KeyCtrl)
                    ImGui.SetClipboardText(string.Join("\n", _boneCheck));
            }

        if (!PropService.Find(Plugin.ObjectTable, prop, Plugin.ClientState.IsGPosing, out var address, out var index))
        {
            ImGui.TextDisabled("They aren't here right now.");
            return;
        }
        if (_namesAddress != address || _names == null)
        {
            if (_namesAddress != address)
            {
                _namesAddress = address;
                _names = null;
                _namesPending = false;
            }
            if (!_namesPending)
            {
                _namesPending = true;
                var asked = address;
                _props.WithSkeleton(address, index, (in ActorSkeleton skeleton) => skeleton.AllBoneNames(_checkCache), names =>
                {
                    if (_namesAddress != asked)
                        return;
                    _names = names;
                    _namesPending = false;
                });
            }
        }
        var boneNames = _names;
        if (boneNames == null)
        {
            ImGui.TextDisabled("Reading their skeleton...");
            return;
        }

        if (_selection.Actor.Address == address && !string.IsNullOrEmpty(_selection.Bone) && _selection.Bone != prop.ParentBone)
        {
            if (ImGui.SmallButton($"Move onto {HandleCatalog.Label(_selection.Bone!)} (chosen in Limber)###prop_to_selected"))
                Reparent(prop, new ActorRef(address, index, prop.ParentCharacter), _selection.Bone);
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###prop_bone_search", "Search their bones (e.g. hand, finger, chest)", ref _boneSearch, 64);
        if (_boneSearch.Length == 0)
            return;
        using var list = ImRaii.Child("###prop_bone_list", new Vector2(-1, 120 * ImGuiHelpers.GlobalScale), true);
        if (!list.Success)
            return;
        bool adult = Limber.Koi.Safety.AdultAllowed(address);
        foreach (var name in boneNames)
        {
            if (!HandleCatalog.IsPickable(name, adult))
                continue; // body mod bones: adult bodies only
            string label = HandleCatalog.Label(name);
            if (!name.Contains(_boneSearch, StringComparison.OrdinalIgnoreCase) && !label.Contains(_boneSearch, StringComparison.OrdinalIgnoreCase))
                continue;
            if (ImGui.Selectable($"{(label == name ? name : $"{label}  ({name})")}###prop_bone_{name}", name == prop.ParentBone))
                Reparent(prop, new ActorRef(address, index, prop.ParentCharacter), name);
        }
    }

    // Move a prop onto another bone (or into the world) where it is now, so it doesn't jump.
    private void Reparent(PropCollider prop, ActorRef character, string? bone)
    {
        bool hadWorld = TryPlaced(prop, out var world);
        if (!character.IsSet || bone == null)
        {
            prop.ParentCharacter = "";
            prop.ParentBone = "";
            prop.ParentIndexHint = -1;
            prop.ScaleWithCharacter = false;
            if (hadWorld)
            {
                prop.Offset = world.Frame.Position;
                prop.Rotation = world.Frame.Rotation;
            }
            Changed(true);
            return;
        }

        prop.ParentCharacter = character.Name;
        prop.ParentIndexHint = character.ObjectIndex;
        prop.ParentBone = bone;
        Changed(true);
        if (!hadWorld)
            return;

        // Keep it where it was: its place relative to the new bone, worked out from the pose in the bone update.
        var target = world.Frame;
        bool scaled = prop.ScaleWithCharacter;
        _props.WithSkeleton(character.Address, character.ObjectIndex, (in ActorSkeleton skeleton) =>
        {
            int i = skeleton.Info.IndexOf(bone);
            if (i < 0)
                return (Frame?)null;
            float scale = scaled && skeleton.RootScale.Y > 0.01f ? skeleton.RootScale.Y : 1f;
            var local = skeleton.GetWorldFrame(i).ToLocal(target);
            return new Frame(local.Position / scale, local.Rotation);
        }, local =>
        {
            if (local == null || prop.ParentBone != bone || prop.ParentCharacter != character.Name)
                return;
            prop.Offset = local.Value.Position;
            prop.Rotation = local.Value.Rotation;
            Changed(true);
        });
    }

    private bool TryPlaced(PropCollider prop, out PropWorld world)
    {
        foreach (var p in _props.World)
        {
            if (p.Id == prop.Id)
            {
                world = p;
                return true;
            }
        }
        world = default;
        return false;
    }

    // ---- Mirroring onto the other side

    private static string? OtherSide(string bone)
    {
        if (bone.EndsWith("_l", StringComparison.Ordinal))
            return bone[..^2] + "_r";
        if (bone.EndsWith("_r", StringComparison.Ordinal))
            return bone[..^2] + "_l";
        return null;
    }

    private static string MirrorName(string name)
    {
        if (name.Contains("Left", StringComparison.Ordinal))
            return name.Replace("Left", "Right", StringComparison.Ordinal);
        if (name.Contains("Right", StringComparison.Ordinal))
            return name.Replace("Right", "Left", StringComparison.Ordinal);
        return name + " (mirrored)";
    }

    // The same prop on the other side's bone, as the mirror image across the character's middle.
    private void Mirror(PropCollider prop)
    {
        var other = OtherSide(prop.ParentBone);
        if (other == null || !PropService.Find(Plugin.ObjectTable, prop, Plugin.ClientState.IsGPosing, out var address, out var index))
            return;
        var source = prop.Clone();
        _props.WithSkeleton(address, index, (in ActorSkeleton skeleton) => MirrorOf(skeleton, source, other), copy =>
        {
            if (copy == null)
                return;
            int at = Props.IndexOf(prop);
            Props.Insert(at < 0 ? Props.Count : at + 1, copy);
            _overlay.Selected = copy;
            Changed(true);
        });
    }

    // Bone update only.
    private static PropCollider? MirrorOf(in ActorSkeleton skeleton, PropCollider prop, string other)
    {
        int from = skeleton.Info.IndexOf(prop.ParentBone), to = skeleton.Info.IndexOf(other);
        if (from < 0 || to < 0)
            return null;

        // In model space (no character size): left/right is X.
        float scale = skeleton.RootScale.Y > 0.01f ? skeleton.RootScale.Y : 1f;
        float toModel = prop.ScaleWithCharacter ? 1f : 1f / scale;
        var model = skeleton.GetModelFrame(from).FromLocal(new Frame(prop.Offset * toModel, prop.Rotation));
        var mirrored = new Frame(new Vector3(-model.Position.X, model.Position.Y, model.Position.Z),
            Quaternion.Normalize(new Quaternion(model.Rotation.X, -model.Rotation.Y, -model.Rotation.Z, model.Rotation.W)));
        var local = skeleton.GetModelFrame(to).ToLocal(mirrored);

        var copy = prop.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = MirrorName(prop.Name);
        copy.ParentBone = other;
        copy.Offset = local.Position / toModel;
        copy.Rotation = local.Rotation;
        return copy;
    }

    private void SetAllVisible(bool visible)
    {
        foreach (var prop in Props)
            prop.Visible = visible;
        Changed(true);
    }

    // ---- Helpers

    // Edited: place it again now; save now (`save`), or once the slider / box is let go (SaveWhenDone).
    private void Changed(bool save)
    {
        _props.Refresh();
        if (save)
            _config.Save();
    }

    private void SaveWhenDone()
    {
        if (ImGui.IsItemDeactivatedAfterEdit())
            _config.Save();
    }

    private static void SeparatorText(string text)
    {
        ImGui.Spacing();
        ImGui.TextColored(new Vector4(0.75f, 0.75f, 0.8f, 1f), text);
        ImGui.Separator();
    }

    private static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }
}
