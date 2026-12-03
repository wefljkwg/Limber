using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using Limber.Koi.Net;
using Limber.Koi.Posing;
using Limber.Video;

namespace Limber.Koi;

/// <summary>
/// Koikatsu > Import animations > Play: a converted animation played on a character (two characters, for a scene for
/// two) with nothing to do with the Koikatsu link: its own pose feed and its own posing, so Koikatsu needn't be
/// running, no link or channel is set up, the links' master switch doesn't matter, and anyone can be chosen, in
/// GPose or out of it. The link's Body settings (which body parts follow, smoothing...) are used as they are.
/// </summary>
public sealed class KoiClipPlay : IDisposable
{
    private static readonly Guid[] Ids = [new("6b1f3a52-0c61-4c53-9f0a-5d3f0f3a7e01"), new("6b1f3a52-0c61-4c53-9f0a-5d3f0f3a7e02")];

    private readonly Configuration _main;
    private readonly Configuration _own = new();
    private readonly IObjectTable _objects;
    private readonly PoseReceiver _receiver = new(_ => { });
    private readonly PoseApplier _applier;

    public ClipPlayer Player { get; }
    /// <summary>Who each person in the clip is played on: the character's name and place in the game's list.</summary>
    public readonly (string Name, int Index)[] Who = [("", -1), ("", -1)];
    public string File = "";

    public KoiClipPlay(Configuration main, IObjectTable objects, IPluginLog log)
    {
        _main = main;
        _objects = objects;
        _applier = new PoseApplier(_own, _receiver, log);
        Player = new ClipPlayer(_receiver) { Channel = 0, Channel2 = 1 };
        CopySettings();
    }

    // The link's own settings (Body, smoothing...), without its links or its master switch.
    private void CopySettings()
    {
        foreach (var p in typeof(Configuration).GetProperties())
        {
            if (!p.CanRead || !p.CanWrite || p.Name is nameof(Configuration.Ik) or nameof(Configuration.Links) or nameof(Configuration.Enabled))
                continue;
            try { p.SetValue(_own, p.GetValue(_main)); } catch { }
        }
        _own.Enabled = true;
    }

    public void Play()
    {
        CopySettings();
        Player.Play();
    }

    /// <summary>What's happening with a person's character (for the page).</summary>
    public string Status(int person) => _applier.GetRuntime(Ids[person]).Status;

    private ICharacter? Find(int person)
    {
        var (name, index) = Who[person];
        if (name.Length == 0)
            return null;
        if (index >= 0 && index < _objects.Length && _objects[index] is ICharacter at && at.Name.TextValue == name)
            return at;
        return _objects.OfType<ICharacter>().FirstOrDefault(c => c.Name.TextValue == name);
    }

    /// <summary>Each update (the game's thread).</summary>
    public void Update()
    {
        var targets = new List<LinkTarget>();
        if (Player.Clip != null && (Player.Active || Player.Playing))
            for (int person = 0; person < Math.Min(2, Player.Clip.People); person++)
            {
                var r = KoiLink.Resolve(Find(person));
                if (r.Address != 0)
                    targets.Add(new LinkTarget(Ids[person], person, true, r.Index, r.Address, r.Draw, r.RaceKey, r.AllowAdult, null));
            }
        // (as in GPose: whoever was chosen, wherever they are)
        _applier.SetTargets(true, true, targets.ToArray());
        Player.Update();
    }

    /// <summary>From the bone update, each frame.</summary>
    public void RunFrame() => _applier.RunFrame();

    public void Dispose()
    {
        Player.Stop();
        _receiver.Dispose();
    }
}
