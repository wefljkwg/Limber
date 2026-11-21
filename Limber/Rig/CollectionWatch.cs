using System;
using System.Collections.Concurrent;

namespace Limber.Rig;

/// <summary>
/// After a mod collection is given to a character (Appearance &amp; gear): the mod manager says which collection it
/// builds the character with each time it's drawn anew. Built with another one (the redraw came too soon after the
/// change, or the character was still taken for a copy of someone else), it's drawn again, twice at most. Before,
/// picking a collection for an added actor sometimes didn't show until "(the default)" was picked and then it again.
/// </summary>
public static class CollectionWatch
{
    private static readonly ConcurrentDictionary<nint, (Guid Want, ushort Index, int Tries, long Since)> Wanted = new();
    private static readonly ConcurrentQueue<ushort> Again = new();
    private static object? _subscription;

    /// <summary>What happened last (for the page).</summary>
    public static string Note { get; private set; } = "";

    /// <summary>The character (game object) should next be built with this collection.</summary>
    public static void Expect(nint address, ushort index, Guid want)
    {
        if(!Subscribe())
            return;
        Wanted[address] = (want, index, 0, Environment.TickCount64);
        Note = "";
    }

    private static bool Subscribe()
    {
        if(_subscription != null)
            return true;
        try
        {
            var created = Plugin.PluginInterface.GetIpcSubscriber<nint, Guid, nint, object?>("Penumbra.CreatedCharacterBase.V5");
            created.Subscribe(OnCreated);
            _subscription = created;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // (any thread the mod manager calls from: noted, and the redraw asked for on the framework thread)
    private static void OnCreated(nint gameObject, Guid collection, nint drawObject)
    {
        if(!Wanted.TryGetValue(gameObject, out var w))
            return;
        if(collection == w.Want)
        {
            Wanted.TryRemove(gameObject, out _);
            return;
        }
        if(w.Tries >= 2)
        {
            Wanted.TryRemove(gameObject, out _);
            Note = "The mod manager still draws it with another collection: try picking it again.";
            return;
        }
        Wanted[gameObject] = w with { Tries = w.Tries + 1 };
        Again.Enqueue(w.Index);
    }

    /// <summary>Framework update.</summary>
    public static void Tick()
    {
        while(Again.TryDequeue(out var index))
            Appearance.RedrawNative(index);
        if(Wanted.IsEmpty)
            return;
        long now = Environment.TickCount64;
        foreach(var (address, w) in Wanted)
            if(now - w.Since > 15000)
                Wanted.TryRemove(address, out _);
    }

    public static void Dispose()
    {
        try
        {
            (_subscription as Dalamud.Plugin.Ipc.ICallGateSubscriber<nint, Guid, nint, object?>)?.Unsubscribe(OnCreated);
        }
        catch
        {
        }
        _subscription = null;
        Wanted.Clear();
    }
}
