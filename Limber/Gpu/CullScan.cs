using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Culling;

namespace Limber.Gpu;

/// <summary>
/// Research for world scale: how the game decides which terrain plates to draw. Watches, for one frame, the jobs that
/// run the "draw me" callbacks of everything the game found in view (CullingManager.ExecuteRenderCallbackJob): each
/// job's kind, view, and how many objects, which terrain plates are among them, and each plate's visibility words.
/// Research console: "cullscan".
/// </summary>
public static unsafe class CullScan
{
    private delegate long JobDelegate(CullingManager* manager, CullingManager.RenderCallbackJobItem* item);

    private static Hook<JobDelegate>? _hook;
    private static bool _tried;
    public static volatile bool Active, Ready;
    public static volatile string Result = "";
    private static volatile bool _watching;
    private static int _frames;
    private static readonly List<string> Lines = new();
    private static int _first, _count; // the plates' object slots
    private static bool _dumpedVisibility;

    public static void Start()
    {
        Ready = false;
        Result = "";
        _frames = 0;
        _watching = false;
        _dumpedVisibility = false;
        lock(Lines)
            Lines.Clear();
        _first = _count = 0;
        try
        {
            var cm = CullingManager.Instance();
            nint terrain = WorldScale.FindTerrain();
            if(cm != null && terrain != 0)
            {
                // (the plates' culling handles: pointers to their 16-byte slots in the manager's object list)
                uint plates = *(uint*)(terrain + 0xA4);
                nint* handles = *(nint**)(terrain + 0xC8);
                if(handles != null && plates > 0)
                {
                    _first = (int)((handles[0] - (nint)cm->Objects) / 16);
                    _count = (int)plates;
                    Result += $"  plates' slots: {_first}..{_first + _count - 1} (last handle slot {(handles[plates - 1] - (nint)cm->Objects) / 16})\n";
                }
            }
        }
        catch(Exception e)
        {
            Result += "  " + e.Message + "\n";
        }
        if(!_tried)
        {
            _tried = true;
            try
            {
                nint at = (nint)CullingManager.Addresses.ExecuteRenderCallbackJob.Value;
                if(at != 0)
                    _hook = Plugin.GameInterop.HookFromAddress<JobDelegate>(at, Detour);
                else
                    Result += "  the callback job function wasn't found\n";
            }
            catch(Exception e)
            {
                Result += "  couldn't watch the callback jobs: " + e.Message + "\n";
            }
        }
        _hook?.Enable();
        Active = true;
    }

    public static void Dispose()
    {
        Active = false;
        _hook?.Disable();
        _hook?.Dispose();
        _hook = null;
    }

    /// <summary>Once a frame (the console's): one whole frame watched, then the report.</summary>
    public static void Frame()
    {
        if(!Active)
            return;
        if(++_frames == 1)
        {
            _watching = true;
            return;
        }
        _watching = false;
        Active = false;
        try
        {
            _hook?.Disable();
        }
        catch
        {
        }
        var sb = new StringBuilder(Result);
        lock(Lines)
        {
            sb.Append($"  {Lines.Count} callback jobs in a frame\n");
            foreach(var line in Lines.Count > 120 ? Lines.GetRange(0, 120) : Lines)
                sb.Append("    ").Append(line).Append('\n');
        }
        Result = sb.ToString();
        Ready = true;
    }

    private static long Detour(CullingManager* manager, CullingManager.RenderCallbackJobItem* item)
    {
        if(Active && _watching)
            try
            {
                Note(manager, item);
            }
            catch
            {
            }
        return _hook!.Original(manager, item);
    }

    private static void Note(CullingManager* manager, CullingManager.RenderCallbackJobItem* item)
    {
        var sb = new StringBuilder();
        sb.Append($"thread {Environment.CurrentManagedThreadId}: type {item->Type}, view slot {item->ViewSlot}, view {item->ViewIndex}, start {item->Start}, count {item->Count}");
        // (the bytes the known fields leave out)
        sb.Append($", raw [{*(ulong*)item:X16} {*(ulong*)((nint)item + 0x18):X16} {*(ulong*)((nint)item + 0x20):X16} {*(ulong*)((nint)item + 0x28):X16} {*(ulong*)((nint)item + 0x38):X16}]");
        var slots = item->ObjectSlots;
        uint* visibility = manager->Visibility;
        // (read safely: what Start and Count mean is a guess)
        uint count = Math.Min(item->Count, 4096u);
        var list = new ushort[count];
        bool readable = slots != null && count > 0;
        if(readable)
            fixed(ushort* to = list)
                readable = Limber.Core.SafeMemory.Copy((nint)(slots + item->Start), to, (int)count * 2);
        if(readable)
        {
            int plates = 0;
            var which = new StringBuilder();
            for(uint i = 0; i < count; i++)
            {
                int slot = list[i];
                if(i < 6)
                    sb.Append(i == 0 ? "; slots " : " ").Append(slot);
                if(slot >= _first && slot < _first + _count)
                {
                    plates++;
                    if(plates <= 40)
                    {
                        which.Append(' ').Append(slot - _first);
                        if(visibility != null && item->ViewSlot is >= 0 and < 4 && slot < 40960)
                            which.Append($"({visibility[slot * 4 + item->ViewSlot]:X8})");
                    }
                }
            }
            if(plates > 0)
                sb.Append($"; {plates} terrain plates:{which}");
        }
        lock(Lines)
        {
            Lines.Add(sb.ToString());
            if(!_dumpedVisibility && visibility != null && _count > 0 && _first >= 0 && _first + _count <= 40960)
            {
                _dumpedVisibility = true;
                var v = new StringBuilder("every plate's visibility words now:");
                for(int p = 0; p < _count; p++)
                {
                    int slot = _first + p;
                    v.Append($" {p}[{visibility[slot * 4]:X8} {visibility[slot * 4 + 1]:X8} {visibility[slot * 4 + 2]:X8} {visibility[slot * 4 + 3]:X8}]");
                }
                Lines.Add(v.ToString());
            }
        }
    }
}
