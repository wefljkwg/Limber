using System;
using System.Collections.Generic;
using System.Threading;
using Dalamud.Hooking;

namespace Limber.Gpu;

/// <summary>
/// Separate wobbles: the game keeps one copy of a model's vertices for everyone wearing the same file, so the live rig
/// can only bend it for one character. This gives each other character its own copy: while the game records the draws
/// of one character's model (its draw commands are recorded on worker threads and run later), every draw command that
/// points to the shared vertices is pointed at that character's own copy instead. Nothing is loaded or redrawn, and
/// everyone else (and every other model) is drawn exactly as before.
/// Only this game client's own memory and GPU are touched.
/// </summary>
public static unsafe class LiveRigInstances
{
    // The game's per-mesh draw (records one mesh of one model): its first argument's first field leads to the model.
    private const string DrawMeshSig = "E8 ?? ?? ?? ?? 41 8B 4E ?? 8B C1";
    // Kernel::Context.PushBackCommand: every recorded command goes through it.
    private const string PushCommandSig = "E8 ?? ?? ?? ?? 8B 6E 6C";

    private delegate void DrawMeshDelegate(nint renderer, nint payload, uint a2, uint a3, uint a4, uint a5);
    // The game's other per-mesh draw (the same model's meshes recorded for another pass, called from the same place
    // with the same first two arguments). Not hooked, a character with its own copy was drawn from the copy in one
    // pass and from the shared buffer in this one: someone else's shape with its own shading over it.
    private const string DrawMeshOtherSig = "E8 ?? ?? ?? ?? 48 8D 2D ?? ?? ?? ?? 41 FF C4 49 83 C5 04 41 83 FC 04";
    private delegate nint DrawMeshOtherDelegate(nint renderer, nint payload, nint a2, nint a3, nint a4, nint a5);
    private static Hook<DrawMeshOtherDelegate>? _drawMeshOther;
    public static string OtherProblem { get; private set; } = "";
    public static long OtherCalls, OtherKnown;
    // (research) this frame's commands under models with copies: looked at, and with the buffer swapped
    private static long _frameSeen, _frameSwapped;
    public static (long Seen, long Swapped) EndFrame() => (Interlocked.Exchange(ref _frameSeen, 0), Interlocked.Exchange(ref _frameSwapped, 0));
    /// <summary>The other passes of a model redirected to its copy too (off: only the first one found, as before).</summary>
    public static volatile bool AllPasses;

    // (and a third, called between the two: the same again)
    private const string DrawMeshThirdSig = "E8 ?? ?? ?? ?? 41 8B 4E 40 C1 E9 09 F6 C1 01";
    private static Hook<DrawMeshOtherDelegate>? _drawMeshThird;

    // The two functions everything above is called from (one model's meshes, one way or the other): with these, every
    // pass of a model is recorded under it, whichever of the game's draw functions does it.
    private const string DrawModelASig = "E8 ?? ?? ?? ?? EB 14 E8 ?? ?? ?? ?? EB 0D";
    private const string DrawModelBSig = "E8 ?? ?? ?? ?? EB 0D 48 8D 54 24 ?? 48 8B CB E8";
    private static Hook<DrawMeshOtherDelegate>? _drawModelA, _drawModelB;

    private static nint DrawModelADetour(nint renderer, nint payload, nint a2, nint a3, nint a4, nint a5)
        => Under(_drawModelA!, renderer, payload, a2, a3, a4, a5);

    private static nint DrawModelBDetour(nint renderer, nint payload, nint a2, nint a3, nint a4, nint a5)
        => Under(_drawModelB!, renderer, payload, a2, a3, a4, a5);

    private static nint DrawMeshOtherDetour(nint renderer, nint payload, nint a2, nint a3, nint a4, nint a5)
        => Under(_drawMeshOther!, renderer, payload, a2, a3, a4, a5);

    private static nint DrawMeshThirdDetour(nint renderer, nint payload, nint a2, nint a3, nint a4, nint a5)
        => Under(_drawMeshThird!, renderer, payload, a2, a3, a4, a5);

    private static nint Under(Hook<DrawMeshOtherDelegate> hook, nint renderer, nint payload, nint a2, nint a3, nint a4, nint a5)
    {
        var _drawMeshOther = hook;
        if (!AllPasses || _redirects.Count == 0 || payload == 0)
            return _drawMeshOther!.Original(renderer, payload, a2, a3, a4, a5);
        var before = _drawing;
        nint model = 0;
        // (checked before it's read: this one's arguments are taken to be like the other's)
        if (LiveMesh.IsReadable(payload, 8))
        {
            var parameters = *(nint*)payload;
            if (parameters != 0 && LiveMesh.IsReadable(parameters, 8))
                model = *(nint*)parameters;
        }
        Interlocked.Increment(ref OtherCalls);
        if (model != 0 && _redirects.ContainsKey(model))
            Interlocked.Increment(ref OtherKnown);
        if (model != 0)
            _drawing = model;
        try
        {
            return _drawMeshOther!.Original(renderer, payload, a2, a3, a4, a5);
        }
        finally
        {
            Retry();
            _drawing = before;
        }
    }
    private delegate void PushCommandDelegate(nint context, nint command);

    private static Hook<DrawMeshDelegate>? _drawMesh;
    private static Hook<PushCommandDelegate>? _pushCommand;
    private static bool _tried;

    /// <summary>Why it isn't available, or "" when it is.</summary>
    public static string Problem { get; private set; } = "";

    [ThreadStatic] private static nint _drawing; // the Render::Model whose mesh this thread is recording now

    // Render::Model (one character's model) -> (the shared vertex buffer, that character's own copy).
    private static volatile Dictionary<nint, (nint Shared, nint Own)[]> _redirects = new();

    // What it did (for the page and for finding out what the game's commands hold).
    private static long _swapped, _seen;
    public static long Swapped => Interlocked.Read(ref _swapped);
    public static long Seen => Interlocked.Read(ref _seen);

    // Command bytes looked through for the buffer (a draw command holds its buffers near its start).
    private const int ScanBytes = 0xC0;

    /// <summary>Hooks the game's draw recording (once); false if it couldn't be found (a game update).</summary>
    public static bool Ensure()
    {
        if (_drawMesh != null && _pushCommand != null)
            return true;
        if (_tried)
            return false;
        _tried = true;
        try
        {
            if (!Plugin.SigScanner.TryScanText(DrawMeshSig, out var draw) || !Plugin.SigScanner.TryScanText(PushCommandSig, out var push))
            {
                Problem = "the game's draw functions weren't found (after a game update this needs a Limber update)";
                return false;
            }
            _drawMesh = Plugin.GameInterop.HookFromAddress<DrawMeshDelegate>(draw, DrawMeshDetour);
            _pushCommand = Plugin.GameInterop.HookFromAddress<PushCommandDelegate>(push, PushCommandDetour);
            try
            {
                if (Plugin.SigScanner.TryScanText(DrawMeshOtherSig, out var other))
                    _drawMeshOther = Plugin.GameInterop.HookFromAddress<DrawMeshOtherDelegate>(other, DrawMeshOtherDetour);
                else
                    OtherProblem = "the game's second draw function wasn't found";
                if (Plugin.SigScanner.TryScanText(DrawModelASig, out var modelA))
                    _drawModelA = Plugin.GameInterop.HookFromAddress<DrawMeshOtherDelegate>(modelA, DrawModelADetour);
                else
                    OtherProblem += " model draw A wasn't found";
                if (Plugin.SigScanner.TryScanText(DrawModelBSig, out var modelB) && modelB != modelA)
                    _drawModelB = Plugin.GameInterop.HookFromAddress<DrawMeshOtherDelegate>(modelB, DrawModelBDetour);
                else
                    OtherProblem += " model draw B wasn't found";
                if (Plugin.SigScanner.TryScanText(DrawMeshThirdSig, out var third) && third != draw && third != other)
                    _drawMeshThird = Plugin.GameInterop.HookFromAddress<DrawMeshOtherDelegate>(third, DrawMeshThirdDetour);
                else
                    OtherProblem += " the game's third draw function wasn't found";
            }
            catch (Exception e)
            {
                OtherProblem = e.Message;
            }
            Problem = ""; // (enabled when there's something to redirect)
            return true;
        }
        catch (Exception e)
        {
            Problem = "couldn't hook the game's draws: " + e.Message;
            _drawMesh?.Dispose();
            _pushCommand?.Dispose();
            _drawMesh = null;
            _pushCommand = null;
            return false;
        }
    }

    /// <summary>Sets every model that's drawn from its own copy right now (render thread; replaces the last set).</summary>
    public static void Set(Dictionary<nint, (nint Shared, nint Own)[]> redirects)
    {
        _redirects = redirects;
        var all = new System.Collections.Generic.HashSet<nint>();
        foreach (var list in redirects.Values)
            foreach (var (shared, _) in list)
                all.Add(shared);
        _sharedAll = all;
        var stand = new System.Collections.Generic.Dictionary<nint, nint>();
        var back = new System.Collections.Generic.Dictionary<nint, nint>();
        foreach (var list in redirects.Values)
            foreach (var (shared, own) in list)
            {
                stand.TryAdd(shared, own);
                back.TryAdd(own, shared);
            }
        _standIn = stand;
        _ownToShared = back;
        // (hooked only while there's something to redirect: the game's draws cost nothing extra otherwise)
        try
        {
            if (redirects.Count > 0)
            {
                if (_drawMesh is { IsEnabled: false })
                    _drawMesh.Enable();
                if (_pushCommand is { IsEnabled: false })
                    _pushCommand.Enable();
                if (_drawMeshOther is { IsEnabled: false })
                    _drawMeshOther.Enable();
                if (_drawMeshThird is { IsEnabled: false })
                    _drawMeshThird.Enable();
                if (_drawModelA is { IsEnabled: false })
                    _drawModelA.Enable();
                if (_drawModelB is { IsEnabled: false })
                    _drawModelB.Enable();
            }
            else
            {
                if (_drawMesh is { IsEnabled: true })
                    _drawMesh.Disable();
                if (_pushCommand is { IsEnabled: true })
                    _pushCommand.Disable();
                if (_drawMeshOther is { IsEnabled: true })
                    _drawMeshOther.Disable();
                if (_drawMeshThird is { IsEnabled: true })
                    _drawMeshThird.Disable();
                if (_drawModelA is { IsEnabled: true })
                    _drawModelA.Disable();
                if (_drawModelB is { IsEnabled: true })
                    _drawModelB.Disable();
            }
        }
        catch
        {
        }
    }

    public static int Count => _redirects.Count;
    private static volatile System.Collections.Generic.HashSet<nint> _sharedAll = new();
    // (research) draw commands that name a shared buffer but weren't recorded under a model with a copy: with no model
    // known (another way of drawing), and under some other model (the character the buffer is shared from)
    public static long MissedNoModel, MissedOtherModel;
    public static int CaptureMissed;
    /// <summary>(research) The next few draw commands looked at are written down.</summary>
    public static int Capture;
    public static readonly System.Collections.Generic.List<string> Captured = new();

    private static void DrawMeshDetour(nint renderer, nint payload, uint a2, uint a3, uint a4, uint a5)
    {
        if (_redirects.Count == 0 || payload == 0)
        {
            _drawMesh!.Original(renderer, payload, a2, a3, a4, a5);
            return;
        }
        var before = _drawing;
        try
        {
            // payload -> OnRenderModelParams* -> Model*
            var parameters = *(nint*)payload;
            _drawing = parameters != 0 ? *(nint*)parameters : 0;
        }
        catch
        {
            _drawing = 0;
        }
        try
        {
            _drawMesh!.Original(renderer, payload, a2, a3, a4, a5);
        }
        finally
        {
            Retry();
            _drawing = before;
        }
    }

    // The last command of the kind that sets the vertex buffers for the draws after it (this thread's). Some frames a
    // mesh is drawn by such a command and a draw that names no buffer of its own, instead of one draw that does.
    [ThreadStatic] private static nint _lastState;
    public static long StatePatched;
    // A draw recorded with no buffer in it yet (the game fills that in after handing the command over, some frames):
    // looked at again when the next command is recorded on this thread, and when its model's drawing is done.
    [ThreadStatic] private static nint _pending;
    [ThreadStatic] private static (nint Shared, nint Own)[]? _pendingSwaps;
    public static long LateSwapped;

    private static void Retry()
    {
        nint command = _pending;
        if (command == 0)
            return;
        _pending = 0;
        var swaps = _pendingSwaps;
        if (swaps == null)
            return;
        try
        {
            for (int off = 8; off + 8 <= ScanBytes; off += 8)
            {
                nint value = *(nint*)(command + off);
                if (value == 0)
                    continue;
                foreach (var (shared, own) in swaps)
                    if (value == shared)
                    {
                        *(nint*)(command + off) = own;
                        Interlocked.Increment(ref LateSwapped);
                        Interlocked.Increment(ref _frameSwapped);
                        return;
                    }
            }
        }
        catch
        {
        }
    }

    private static void PushCommandDetour(nint context, nint command)
    {
        if (command != 0 && _redirects.Count > 0 && *(int*)command == 8)
            _lastState = command;
        Retry();
        var model = _drawing;
        if (model != 0 && command != 0)
        {
            var redirects = _redirects;
            if (CaptureMissed > 0 && !redirects.TryGetValue(model, out _))
                Missed(command, model);
            if (redirects.TryGetValue(model, out var swaps))
            {
                try
                {
                    Swap(command, swaps);
                }
                catch
                {
                    // never stop the game drawing
                }
            }
        }
        else if (CaptureMissed > 0 && command != 0 && _redirects.Count > 0)
            Missed(command, 0);
        // What this draw named before it was changed (the shared buffer object), kept from being "what's set now": see Forget.
        nint named = 0;
        if (command != 0 && _redirects.Count > 0 && *(int*)command is 5 or 6 or 7)
        {
            nint at = *(nint*)(command + 0xB0);
            if (_standIn.ContainsKey(at))
                named = at;
            else if (_ownToShared.TryGetValue(at, out var was))
                named = was;
        }
        _pushCommand!.Original(context, command);
        // (not done: changing what the context remembers broke the drawing of the character the buffer is shared from)
        if (named != 0 && ForgetOn)
            Forget(context, named);
    }

    // The game leaves the vertex buffer out of a draw when it's the one the draw before set (it remembers the last one
    // in the context). Two characters wearing the same model name the same buffer object, so the second one's draw
    // often came with no buffer in it, nothing to change to its copy, and it was drawn from whatever the first had
    // set: the other character's skin for that frame (a flash). After every draw that names a shared buffer object,
    // what the context remembers is changed to one of the copies' objects (a real one, never what the game names), so
    // the next draw always carries its buffer.
    private static volatile System.Collections.Generic.Dictionary<nint, nint> _standIn = new(), _ownToShared = new();
    private static readonly int[] RememberedAt = new int[8];
    private static int _rememberedCount, _lookedForRemembered;
    public static long Forgotten;
    public static volatile bool ForgetOn;
    public static string RememberedOffsets => string.Join(" ", System.Linq.Enumerable.Select(System.Linq.Enumerable.Take(RememberedAt, _rememberedCount), o => o.ToString("X")));

    private static void Forget(nint context, nint named)
    {
        try
        {
            if (!_standIn.TryGetValue(named, out var other))
                return;
            if (_rememberedCount == 0 && _lookedForRemembered < 400)
            {
                // (where the context keeps it: looked for the first few hundred times)
                _lookedForRemembered++;
                const int Span = 0x3000;
                if (!LiveMesh.IsReadable(context, Span))
                    return;
                lock (RememberedAt)
                    for (int off = 0; off + 8 <= Span && _rememberedCount < RememberedAt.Length; off += 8)
                        if (*(nint*)(context + off) == named && Array.IndexOf(RememberedAt, off, 0, _rememberedCount) < 0)
                            RememberedAt[_rememberedCount++] = off;
            }
            for (int i = 0; i < _rememberedCount; i++)
            {
                nint* slot = (nint*)(context + RememberedAt[i]);
                if (*slot == named)
                {
                    *slot = other;
                    Interlocked.Increment(ref Forgotten);
                }
            }
        }
        catch
        {
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern ushort RtlCaptureStackBackTrace(uint skip, uint count, nint* trace, uint* hash);

    // (research) who is recording this command: return addresses inside the game, as offsets in it
    private static string Stack()
    {
        try
        {
            var module = System.Diagnostics.Process.GetCurrentProcess().MainModule!;
            long lo = module.BaseAddress, hi = lo + module.ModuleMemorySize;
            nint local = 0;
            nint* sp = &local;
            var sb = new System.Text.StringBuilder();
            int found = 0;
            for (int i = 0; i < 0x600 && found < 14; i++)
            {
                if (((nint)(sp + i) & 0xFFF) == 0 && !LiveMesh.IsReadable((nint)(sp + i), 0x1000))
                    break;
                long v = sp[i];
                if (v < lo + 0x1000 || v >= hi)
                    continue;
                byte* c = (byte*)v;
                // (a return address: what's before it is a call)
                if (c[-5] == 0xE8 || (c[-6] == 0xFF && c[-5] == 0x15) || (c[-2] == 0xFF && (c[-1] & 0xF8) == 0xD0) || (c[-3] == 0xFF && (c[-2] & 0xC0) == 0x40) || (c[-6] == 0xFF && (c[-5] & 0xC0) == 0x80))
                {
                    sb.Append($"{v - lo:X} ");
                    found++;
                }
            }
            return sb.ToString();
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    private static void Missed(nint command, nint model)
    {
        try
        {
            int type = *(int*)command;
            var all = _sharedAll;
            if (all.Count == 0)
                return;
            // (any kind of command, the buffer object anywhere in it)
            bool any = false;
            int bytes = 0x200;
            if (((command & 0xFFF) + bytes) > 0x1000)
                bytes = (int)(0x1000 - (command & 0xFFF));
            for (int off = 8; off + 8 <= bytes && !any; off += 8)
                any = all.Contains(*(nint*)(command + off));
            if (!any)
                return;
            if (model == 0)
                Interlocked.Increment(ref MissedNoModel);
            else
                Interlocked.Increment(ref MissedOtherModel);
            if (model == 0 && (type != 6 || *(nint*)(command + 0xB0) == 0 || !all.Contains(*(nint*)(command + 0xB0))) && CaptureMissed > 0 && Interlocked.Decrement(ref CaptureMissed) >= 0)
            {
                var sb = new System.Text.StringBuilder($"MISSED type {type}, no model, stack {Stack()}:");
                var models = _redirects;
                for (int off = 0; off + 8 <= bytes; off += 8)
                {
                    nint v = *(nint*)(command + off);
                    if (type == 6 && off >= 0x150 || off < 0x28 || all.Contains(v) || models.ContainsKey(v))
                        sb.Append($" {off:X}={(long)v:X}{(models.ContainsKey(v) ? "(MODEL)" : all.Contains(v) ? "(OBJ)" : "")}");
                }
                lock (Captured)
                    Captured.Add(sb.ToString());
            }
        }
        catch
        {
        }
    }

    private static void Swap(nint command, (nint Shared, nint Own)[] swaps)
    {
        int type = *(int*)command;
        if (type is not (5 or 6 or 7)) // Draw, DrawIndexed, DrawIndexedInstanced
            return;
        int bytes = ScanBytes;
        // (only memory that's there: the command sits in the context's own block, but not past a page that isn't)
        if (((command & 0xFFF) + bytes) > 0x1000 && !LiveMesh.IsReadable(command, bytes))
            bytes = (int)(0x1000 - (command & 0xFFF));
        Interlocked.Increment(ref _seen);
        Interlocked.Increment(ref _frameSeen);
        bool did = false;
        for (int off = 8; off + 8 <= bytes; off += 8)
        {
            nint value = *(nint*)(command + off);
            if (value == 0)
                continue;
            foreach (var (shared, own) in swaps)
                if (value == shared)
                {
                    *(nint*)(command + off) = own;
                    Interlocked.Increment(ref _swapped);
                    did = true;
                    break;
                }
        }
        // (a draw with no buffer named in it: drawn from what the last buffer-setting command set. If that was this
        // model's shared buffer, that command is changed to its copy: unchanged, this one draw came from the shared
        // buffer for the frame, the other character's shape for an instant: a flash.)
        if (!did && _lastState != 0)
        {
            nint state = _lastState;
            int span = 0x200;
            if (((state & 0xFFF) + span) > 0x1000 && !LiveMesh.IsReadable(state, span))
                span = (int)(0x1000 - (state & 0xFFF));
            for (int off = 0x20; off + 8 <= span; off += 8)
            {
                nint value = *(nint*)(state + off);
                if (value == 0)
                    continue;
                foreach (var (shared, own) in swaps)
                    if (value == shared)
                    {
                        *(nint*)(state + off) = own;
                        did = true;
                        Interlocked.Increment(ref StatePatched);
                        break;
                    }
            }
        }
        if (did)
            Interlocked.Increment(ref _frameSwapped);
        else if (((command & 0xFFF) + ScanBytes) <= 0x1000)
        {
            _pending = command;
            _pendingSwaps = swaps;
        }
        if (!did)
        {
            if (Capture > 0 && Interlocked.Decrement(ref Capture) >= 0)
            {
                var sb = new System.Text.StringBuilder($"stack {Stack()} type {type}, want {string.Join(" ", System.Linq.Enumerable.Select(swaps, s => $"{s.Shared:X}->{s.Own:X}"))}:");
                int wide = 0x200;
                if (((command & 0xFFF) + wide) > 0x1000)
                    wide = (int)(0x1000 - (command & 0xFFF));
                for (int off = 0; off + 8 <= wide; off += 8)
                {
                    nint v = *(nint*)(command + off);
                    bool obj = false, mine = false;
                    foreach (var (shared, own) in swaps)
                    {
                        obj |= v == shared;
                        mine |= v == own;
                    }
                    if (off < 0x28 || obj || mine || _sharedAll.Contains(v))
                        sb.Append($" {off:X}={(long)v:X}{(obj ? "(OBJ)" : mine ? "(OWN)" : _sharedAll.Contains(v) ? "(ANOTHER MODEL'S OBJ)" : "")}");
                }
                lock (Captured)
                    Captured.Add(sb.ToString());
            }
        }

    }

    public static void Dispose()
    {
        _redirects = new();
        _drawMesh?.Dispose();
        _pushCommand?.Dispose();
        _drawMeshOther?.Dispose();
        _drawMeshThird?.Dispose();
        _drawMeshThird = null;
        _drawModelA?.Dispose();
        _drawModelB?.Dispose();
        _drawModelA = _drawModelB = null;
        _drawMesh = null;
        _pushCommand = null;
        _drawMeshOther = null;
    }
}
