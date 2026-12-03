using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Limber.Core;

namespace Limber.Gpu;

/// <summary>
/// A research console Claude drives through two files, so experiments run without a rebuild and without anyone copying
/// text out of the game: Limber reads commands from pluginConfigs/Limber/research/cmd.txt (when its first line,
/// "id N", changes) and writes everything to out.txt (and pictures to PNGs next to it). It only runs while the user has
/// it switched on (on the Camera page, never saved), and every command is written to out.txt before it runs, so a crash
/// shows which one did it.
///
/// Commands (one per line; addresses are expressions like manager+0x3835c or [rtm+0x2c8]+0x38, see Eval):
///   read EXPR LEN            hex dump (with floats and pointers)
///   write EXPR HEXBYTES      write bytes (applied right before the game draws; undo puts them back)
///   writef EXPR F F F...     write floats
///   writei EXPR N            write an int
///   writep EXPR EXPR         write a pointer
///   undo                     every write put back
///   set on|off / set slot N / set update 0|1    the chara-view experiment
///   wait N                   N frames
///   snap NAME EXPR           a Kernel::Texture* read back: stats, and NAME.png
///   snapd3d NAME EXPR        the same for an ID3D11Texture2D*
///   snapslots                every chara-view picture and g-buffer
///   clears                   the next frame's clears
///   views                    the render views list
///   status                   the experiment's state
/// </summary>
public static unsafe class ResearchConsole
{
    public static bool Enabled;
    public static string Last = "";

    private static string Dir => Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "research");
    /// <summary>"clip ...": Timeline clips loaded from a file and played, and where bones are (set by the plugin).</summary>
    public static Func<string[], string>? Clip;
    /// <summary>"shaders ...": the Shaders page's material copies looked at, and the character's appearance changed
    /// (gear, customize, mods, Glamourer designs) to test them; set by the plugin.</summary>
    public static Func<string[], string>? Shaders;
    /// <summary>"minion ...": the Extras page's following minions (add, clear, goal moved, floor check), set by the plugin.</summary>
    public static Func<string[], string>? Minion;
    /// <summary>"actor ...": actors added, and their mod collection set as the Appearance page does; set by the plugin.</summary>
    public static Func<string[], string>? Actor;
    public static Func<string[], string>? Climax;
    /// <summary>"prop ...": housing props placed (place NAME, list, clear) for tests; set by the plugin.</summary>
    public static Func<string[], string>? Prop;
    /// <summary>"screen ...": the screen shaders (look NAME, on, off, and what they drew); set by the plugin.</summary>
    public static Func<string[], string>? Screen;
    /// <summary>"page ID": the window opened on that page ("page" alone: closed), set by the plugin.</summary>
    public static Action<string>? Page;
    public static string Folder => Dir;
    private static string CmdPath => Path.Combine(Dir, "cmd.txt");
    private static string OutPath => Path.Combine(Dir, "out.txt");

    private static string _lastId = "";
    private static int _poll;
    private static readonly Queue<string> Pending = new();
    private static int _waitFrames;
    private static long _waitUntil;   // "secs N": real time
    private static bool _clearsAsked;
    private static bool _cbAsked;
    private static bool _labAsked;
    private static bool _scanAsked;
    private static int _labWait;
    private static int _cbWait;

    // Writes: queued here, applied in the game's render function (main thread, before it draws).
    private sealed record Write(nint At, byte[] Bytes);
    private static readonly Queue<Write> WriteQueue = new();
    private static readonly List<(nint At, byte[] Old)> Undo = new();
    private static bool _undoAsked;
    private static readonly object Lock = new();

    // ---- Once a frame (Limber's draw)

    // A session that outlives a rebuild: while session.txt is in the research folder, the console switches itself back on
    // when Limber loads (the "build" command makes it; unticking the Research page's box, or "session end", takes it away).
    private static string SessionPath => Path.Combine(Dir, "session.txt");
    private static string BuildLogPath => Path.Combine(Dir, "build.txt");
    private static bool _sessionLooked, _session, _primed;
    private static volatile string? _buildResult;
    private static volatile bool _building;

    public static void Frame()
    {
        if(!_sessionLooked)
        {
            _sessionLooked = true;
            try
            {
                if(File.Exists(SessionPath))
                {
                    _session = true;
                    Enabled = true;
                    Prime();
                    string built = "";
                    try
                    {
                        built = File.GetLastWriteTime(Plugin.PluginInterface.AssemblyLocation.FullName).ToString("HH:mm:ss");
                    }
                    catch
                    {
                    }
                    Out($"==== loaded ({DateTime.Now:HH:mm:ss}; built {built}): the session goes on");
                }
            }
            catch
            {
            }
        }
        if(!Enabled)
        {
            if(_session)
                EndSession();
            return;
        }
        if(_buildResult is { } result)
        {
            _buildResult = null;
            Out(result);
        }
        try
        {
            FilmFrame();
        }
        catch(Exception e)
        {
            _filmLeft = 0;
            Out("  film: " + e.Message);
        }
        try
        {
            ViewExperiment.EnsureRenderHook();
            ViewExperiment.StartCounting();
            if(++_poll >= 20 && Pending.Count == 0)
            {
                _poll = 0;
                Poll();
            }
            if(_labAsked)
            {
                if(CollisionLab.Done)
                {
                    _labAsked = false;
                    Out(CollisionLab.Report);
                    if(Pending.Count == 0)
                        Out("(done)");
                }
                else if(++_labWait > 60 * 90)
                {
                    _labAsked = false;
                    CollisionLab.Stop();
                    Out("  the test ran too long (stopped)");
                }
                return;
            }
            if(_scanAsked)
            {
                TerrainScan.Frame();
                OtherDraws.Frame();
                CullScan.Frame();
                if(TerrainScan.Ready || OtherDraws.Ready || CullScan.Ready)
                {
                    _scanAsked = false;
                    Out(CullScan.Ready ? CullScan.Result : OtherDraws.Ready ? OtherDraws.Result : TerrainScan.Result);
                    CullScan.Ready = false;
                    OtherDraws.Ready = false;
                    TerrainScan.Ready = false;
                    if(Pending.Count == 0)
                        Out("(done)");
                }
                return;
            }
            if(_cbAsked)
            {
                if(CbProbe.Ready)
                {
                    _cbAsked = false;
                    Out(CbProbe.Result);
                }
                else if(++_cbWait > 300)
                {
                    _cbAsked = false;
                    CbProbe.Asked = false;
                    Out("  no chosen character was drawn (give a character a shader effect first)");
                }
                return;
            }
            if(_clearsAsked && ViewExperiment.LastRecordReady)
            {
                _clearsAsked = false;
                Out(ViewExperiment.TakeRecord());
            }
            if(_waitUntil > Environment.TickCount64)
                return;
            if(_waitFrames > 0)
            {
                _waitFrames--;
                return;
            }
            // a few commands a frame (a picture read back counts as the frame's work)
            for(int i = 0; i < 8 && Pending.Count > 0 && _waitFrames == 0 && _waitUntil <= Environment.TickCount64 && !_clearsAsked; i++)
            {
                var line = Pending.Dequeue();
                Out($"> {line}");
                bool heavy;
                try
                {
                    heavy = Run(line);
                }
                catch(Exception e)
                {
                    Out($"  error: {e.Message}");
                    heavy = false;
                }
                // (a test still running prints it once it's reported)
                if(Pending.Count == 0 && !_labAsked && !_scanAsked)
                    Out("(done)");
                if(heavy)
                    break;
            }
        }
        catch(Exception e)
        {
            Last = e.Message;
        }
    }

    // ---- "film NAME COUNT EVERY": COUNT pictures of the breasts, one every EVERY frames (while the next commands run:
    // a test, say), put side by side in one picture, NAME.png, so a press and release can be seen as it moves.
    private static Limber.Rig.CameraShot? _camHome;
    private static string _filmName = "";
    private static int _filmLeft, _filmEvery = 1, _filmTick, _filmW, _filmH;
    private static readonly List<byte[]> FilmFrames = new();

    private static void FilmFrame()
    {
        if(_filmLeft <= 0)
            return;
        if(_filmTick++ < 0 || (_filmTick - 1) % _filmEvery != 0)
            return;
        var rgba = FrameGrab.Grab(out int w, out int h, out _);
        if(rgba == null || w == 0)
            return;
        bool dots = CollisionLab.AnnotateDots;
        CollisionLab.AnnotateDots = false;
        try
        {
            CollisionLab.Annotate(rgba, w, h);
        }
        catch
        {
        }
        CollisionLab.AnnotateDots = dots;
        // a square round the breasts, if they're on screen; else the middle of the picture
        float cx = w * 0.5f, cy = h * 0.5f, side = Math.Min(w, h) * 0.6f;
        var (centre, radius, ticks) = LiveRig.FleshWorld;
        var size = Dalamud.Bindings.ImGui.ImGui.GetIO().DisplaySize;
        if(Environment.TickCount64 - ticks < 2000 && size.X > 1f && Plugin.GameGui.WorldToScreen(centre, out var at, out bool inView) && inView
            && Plugin.GameGui.WorldToScreen(centre + Vector3.UnitY * radius, out var up, out _))
        {
            float half = MathF.Max(Vector2.Distance(at, up) * 1.15f, 40f) * (w / size.X);
            side = Math.Min(half * 2f, Math.Min(w, h));
            cx = Math.Clamp(at.X / size.X * w, side * 0.5f, w - side * 0.5f);
            cy = Math.Clamp(at.Y / size.Y * h, side * 0.5f, h - side * 0.5f);
        }
        _filmW = _filmH = 400;
        FilmFrames.Add(FrameGrab.CropScale(rgba, w, h, cx, cy, side, side, _filmW, _filmH));
        if(--_filmLeft > 0)
            return;
        int columns = Math.Min(FilmFrames.Count, 4), rows = (FilmFrames.Count + columns - 1) / columns;
        var sheet = new byte[columns * _filmW * rows * _filmH * 3];
        for(int f = 0; f < FilmFrames.Count; f++)
        {
            int ox = f % columns * _filmW, oy = f / columns * _filmH;
            for(int y = 0; y < _filmH; y++)
                Buffer.BlockCopy(FilmFrames[f], y * _filmW * 3, sheet, ((oy + y) * columns * _filmW + ox) * 3, _filmW * 3);
        }
        FrameGrab.SavePng(Path.Combine(Dir, _filmName + ".png"), sheet, columns * _filmW, rows * _filmH);
        Out($"  film -> {_filmName}.png ({FilmFrames.Count} pictures, {columns} across)");
        FilmFrames.Clear();
    }

    // The command file as it is when the console comes on is old news: only one written after that runs. (Ticking the
    // box, or a reload, used to run the last file again.)
    private static void Prime()
    {
        _primed = true;
        try
        {
            if(File.Exists(CmdPath))
            {
                var lines = File.ReadAllLines(CmdPath);
                if(lines.Length > 0)
                    _lastId = lines[0].Trim();
            }
        }
        catch
        {
        }
    }

    private static void EndSession()
    {
        _session = false;
        try
        {
            if(File.Exists(SessionPath))
                File.Move(SessionPath, Path.Combine(Dir, "session.ended.txt"), true);
        }
        catch
        {
        }
    }

    /// <summary>
    /// "build": Limber's own project built on this computer (dotnet build -c Release), everything the compiler says
    /// into build.txt in the research folder, and the result into out.txt. Dalamud loads the new build by itself; the
    /// session file keeps the console on across that.
    /// </summary>
    private static string StartBuild()
    {
        if(_building)
            return "  a build is already running";
        string? project = null;
        try
        {
            // (bin\Release\Limber.dll: the project is two folders up)
            var dir = Plugin.PluginInterface.AssemblyLocation.Directory;
            for(int up = 0; up < 4 && dir != null && project == null; up++, dir = dir.Parent)
                if(File.Exists(Path.Combine(dir.FullName, "Limber.csproj")))
                    project = Path.Combine(dir.FullName, "Limber.csproj");
        }
        catch
        {
        }
        if(project == null)
            return "  Limber.csproj wasn't found above the plugin's own folder (not a dev build?)";
        Directory.CreateDirectory(Dir);
        File.WriteAllText(SessionPath, $"started {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _session = true;
        _building = true;
        string log = BuildLogPath;
        System.Threading.Tasks.Task.Run(() =>
        {
            var text = new StringBuilder();
            int code = -1;
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo("dotnet", $"build \"{project}\" -c Release -nologo -v:m")
                {
                    WorkingDirectory = Path.GetDirectoryName(project)!,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = System.Diagnostics.Process.Start(info)!;
                process.OutputDataReceived += (_, e) => { if(e.Data != null) lock(text) text.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { if(e.Data != null) lock(text) text.AppendLine(e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if(!process.WaitForExit(10 * 60 * 1000))
                {
                    try
                    {
                        process.Kill(true);
                    }
                    catch
                    {
                    }
                    lock(text)
                        text.AppendLine("(stopped: still building after 10 minutes)");
                }
                else
                {
                    process.WaitForExit();
                    code = process.ExitCode;
                }
            }
            catch(Exception e)
            {
                lock(text)
                    text.AppendLine("couldn't run dotnet: " + e.Message);
            }
            string all;
            lock(text)
                all = text.ToString();
            try
            {
                File.WriteAllText(log, $"exit {code} ({DateTime.Now:HH:mm:ss})\n" + all);
            }
            catch
            {
            }
            var errors = all.Split('\n').Where(l => l.Contains("error ", StringComparison.Ordinal)).Select(l => "    " + l.Trim()).Distinct().Take(30).ToList();
            _building = false;
            _buildResult = code == 0 ? $"  BUILD OK ({DateTime.Now:HH:mm:ss}): Dalamud loads it now\n(done)"
                : $"  BUILD FAILED (exit {code}), {errors.Count} error line(s); all of it in build.txt\n" + string.Join("\n", errors) + "\n(done)";
        });
        return "  building (the result follows; build.txt has everything the compiler says)";
    }

    private static void Poll()
    {
        if(!_primed)
        {
            Prime();
            return;
        }
        if(!File.Exists(CmdPath))
        {
            Directory.CreateDirectory(Dir);
            return;
        }
        var lines = File.ReadAllLines(CmdPath);
        if(lines.Length == 0)
            return;
        var id = lines[0].Trim();
        if(id == _lastId || !id.StartsWith("id "))
            return;
        _lastId = id;
        Out($"==== {id} ({DateTime.Now:HH:mm:ss})");
        foreach(var l in lines.Skip(1))
        {
            var t = l.Trim();
            if(t.Length > 0 && !t.StartsWith('#'))
                Pending.Enqueue(t);
        }
        Last = $"running {id} ({Pending.Count} commands)";
    }

    /// <summary>The Research page's own buttons: these commands run as if they'd come from the command file
    /// (results in out.txt, under this title).</summary>
    public static void RunHere(string title, IEnumerable<string> lines)
    {
        if(!Enabled)
            return;
        Out($"==== {title} ({DateTime.Now:HH:mm:ss})");
        foreach(var l in lines)
            Pending.Enqueue(l);
        Last = $"running {title} ({Pending.Count} commands)";
    }

    /// <summary>The Research page's Stop: nothing more runs.</summary>
    public static void StopAll()
    {
        Pending.Clear();
        _waitFrames = 0;
        if(_labAsked)
        {
            _labAsked = false;
            Out("  (stopped)");
        }
        Out("(done)");
        Last = "stopped";
    }

    /// <summary>Commands still waiting.</summary>
    public static int Waiting => Pending.Count;

    /// <summary>The physics tests the Research page's button runs: each of the ways collisions have gone wrong.</summary>
    public static readonly string[] PhysicsTests =
    [
        "cfg set BodyPhysicsOn true",
        "wait 60",
        "lab poke name=std_poke part=breasts side=l depth=2 speed=10 hold=2",
        "lab poke name=std_shake part=breasts side=l depth=1.5 speed=15 hold=3 tremble=1.5 freq=7 shots=0",
        "lab rest name=std_shake_rest part=breasts side=l hold=3 tremble=1 freq=5 shots=0",
        "lab poke name=std_base part=breasts side=l dir=outer oz=-4 depth=1.5 speed=15 hold=2 nipple=0",
        "lab poke name=std_under part=breasts side=l dir=down depth=1.5 speed=15 hold=2 nipple=0 shots=0",
        "lab poke name=std_appear part=breasts side=l depth=2 approach=0 hold=2 shots=0",
        "lab poke name=std_fast part=breasts side=l depth=2 speed=80 hold=1.5 shots=0",
        "lab sweep name=std_sweep part=breasts side=l depth=1.5 speed=25 width=12",
        "lab poke name=std_big part=breasts side=l radius=4 length=8 depth=3 speed=15 hold=2",
        "lab shelf name=std_shelf depth=4 step=1 hold=1.2",
        "lab weight name=std_weight depth=4 step=1 hold=1.2",
        "lab squeeze name=std_squeeze depth=4 step=1 hold=1.2",
        "lab between name=std_between radius=2 stroke=5 freq=1 hold=4",
        "lab between name=std_between_tight radius=2 stroke=5 freq=1 hold=4 squeeze=2",
        "lab poke name=std_butt part=butt side=l depth=2 speed=15 hold=2",
        "lab poke name=std_butt_shake part=butt side=l depth=1.5 speed=15 hold=3 tremble=1.5 freq=7 shots=0",
    ];

    private static void Out(string text)
    {
        Directory.CreateDirectory(Dir);
        using var w = new StreamWriter(OutPath, true, Encoding.UTF8);
        w.WriteLine(text);
        w.Flush();
    }

    // ---- Commands (true: heavy, stop for this frame)

    private static bool Run(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        string Arg(int i) => i < parts.Length ? parts[i] : throw new ArgumentException($"{cmd} needs more arguments");
        switch(cmd)
        {
            case "read":
                Out(Dump(Eval(Arg(1)), (int)Number(Arg(2))));
                return false;
            case "write":
            {
                var hex = string.Concat(parts.Skip(2));
                var bytes = Convert.FromHexString(hex);
                QueueWrite(Eval(Arg(1)), bytes);
                return false;
            }
            case "writef":
            {
                var fs = parts.Skip(2).Select(p => float.Parse(p, CultureInfo.InvariantCulture)).ToArray();
                var bytes = new byte[fs.Length * 4];
                Buffer.BlockCopy(fs, 0, bytes, 0, bytes.Length);
                QueueWrite(Eval(Arg(1)), bytes);
                return false;
            }
            case "writei":
                QueueWrite(Eval(Arg(1)), BitConverter.GetBytes((int)Number(Arg(2))));
                return false;
            case "writep":
                QueueWrite(Eval(Arg(1)), BitConverter.GetBytes((long)Eval(Arg(2))));
                return false;
            case "undo":
                lock(Lock)
                    _undoAsked = true;
                Out("  undo queued");
                return false;
            case "set":
                Set(Arg(1).ToLowerInvariant(), parts.Length > 2 ? parts[2] : "");
                return false;
            case "wait":
                _waitFrames = (int)Number(Arg(1));
                return false;
            case "ms":
                _waitUntil = Environment.TickCount64 + long.Parse(Arg(1), CultureInfo.InvariantCulture);
                return false;
            case "secs":
                _waitUntil = Environment.TickCount64 + (long)(Number(Arg(1)) * 1000);
                return false;
            case "snap":
            {
                nint tex = Eval(Arg(2));
                if(!SafeMemory.Plausible(tex))
                    throw new ArgumentException("no texture there");
                nint d3d = SafeMemory.ReadPointer(tex + 0x68);
                Out(Snap(Arg(1), d3d));
                return true;
            }
            case "snapd3d":
                Out(Snap(Arg(1), Eval(Arg(2))));
                return true;
            case "snapslots":
                SnapSlots();
                return true;
            case "lab":
            case "labgo":
            {
                // (labgo: the test is started and the commands go on while it runs: to look at it from several sides)
                var err = CollisionLab.Start(parts.Skip(1).ToArray());
                if(err.Length > 0)
                {
                    Out("  " + err);
                    return false;
                }
                if(cmd == "labgo")
                    return false;
                _labAsked = true;
                _labWait = 0;
                return true;
            }
            case "drawscan":
                TerrainScan.Ready = false;
                OtherDraws.Start();
                _scanAsked = true;
                return true;
            case "instscan":
                TerrainScan.StartInstances();
                _scanAsked = true;
                return true;
            case "cullscan":
                TerrainScan.Ready = false;
                OtherDraws.Ready = false;
                CullScan.Start();
                _scanAsked = true;
                return true;
            case "cull":
                Out(WorldScale.DescribeCulling());
                return false;
            case "tstat":
                Out(TerrainScale.Describe());
                return false;
            case "terrainscan":
                TerrainScan.Start(parts.Length > 1 ? float.Parse(parts[1], CultureInfo.InvariantCulture) : 128f);
                _scanAsked = true;
                return true;
            case "scene":
                Out(WorldScale.Describe());
                return false;
            case "wscale":
                Out(WorldScale.Apply(parts.Skip(1).ToArray()));
                return true;
            case "chars":
                Out(LiveCharacters.Describe());
                return false;
            case "livemesh":
                Out($"live mesh: running {LiveSoftBody.Running}, preparing {LiveSoftBody.Preparing}, resuming {LiveSoftBody.Resuming}, allowed {LiveSoftBody.Allowed()}, "
                    + $"particles {LiveSoftBody.PhysicsParticles}, touched {LiveSoftBody.LastTouched}, auto start {LiveSoftBody.Settings().AutoStart}, "
                    + $"physics {LiveSoftBody.UsePhysics}; status: {LiveSoftBody.AutoStatus}; last error: {LiveSoftBody.LastError}");
                return false;
            case "page":
                Page?.Invoke(parts.Length > 1 ? parts[1] : "");
                Out(parts.Length > 1 ? $"  the window, on \"{parts[1]}\"" : "  the window closed");
                return false;
            case "screen":
                try
                {
                    Out(Screen?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "prop":
                try
                {
                    Out(Prop?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "actor":
                try
                {
                    Out(Actor?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "climax":
                try
                {
                    Out(Climax?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "minion":
                try
                {
                    Out(Minion?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "shaders":
                try
                {
                    Out(Shaders?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "clip":
                try
                {
                    Out(Clip?.Invoke(parts.Skip(1).ToArray()) ?? "  not ready");
                }
                catch(Exception e)
                {
                    Out("  " + e.Message);
                }
                return false;
            case "props":
            {
                // the colliders in the world now: size, strength, and where from the breasts' middle (cm: right, up, forward in the world)
                var all = LiveRig.Props() ?? Array.Empty<Limber.BodyRig.PropWorld>();
                var (centre, _, _) = LiveRig.FleshWorld;
                Out($"  {all.Length} collider(s); breasts' middle at ({centre.X:0.00} {centre.Y:0.00} {centre.Z:0.00})");
                foreach(var p in all)
                    Out($"    {(p.IsBox ? $"box {p.Size.X * 100f:0.0} x {p.Size.Y * 100f:0.0} x {p.Size.Z * 100f:0.0} cm" : $"capsule radius {p.Radius * 100f:0.0} cm, {Vector3.Distance(p.A, p.B) * 100f:0.0} cm between its ends")}, "
                        + $"scale {p.Scale:0.00}, bones {p.Bones} ({p.BoneStrength:0.00}), mesh {p.Mesh} ({p.MeshStrength:0.00}), cling {p.Cling:0.00}, hand {p.HandSide}, "
                        + $"ends at ({(p.A.X - centre.X) * 100f:0.0} {(p.A.Y - centre.Y) * 100f:0.0} {(p.A.Z - centre.Z) * 100f:0.0}) and ({(p.B.X - centre.X) * 100f:0.0} {(p.B.Y - centre.Y) * 100f:0.0} {(p.B.Z - centre.Z) * 100f:0.0})");
                return false;
            }
            case "part":
                // part [on|off | max M]: the butt's cheeks parted by a prop between them
                if (parts.Length > 1 && parts[1] is "on" or "off")
                    Limber.BodyRig.SoftBody.ButtPartOn = parts[1] == "on";
                if (parts.Length > 2 && parts[1] == "max" && float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var partMax))
                    Limber.BodyRig.SoftBody.ButtPartMax = Math.Clamp(partMax, 0f, 0.3f);
                Out($"  cheeks part: {(Limber.BodyRig.SoftBody.ButtPartOn ? "on" : "off")}, at most {Limber.BodyRig.SoftBody.ButtPartMax * 100f:0.0} cm, parted by up to {Limber.BodyRig.SoftBody.ButtPartSeen * 100f:0.00} cm since last asked, {Limber.BodyRig.SoftBody.ButtPartProps} prop(s) looked at");
                Limber.BodyRig.SoftBody.ButtPartSeen = 0f;
                Limber.BodyRig.SoftBody.ButtPartProps = 0;
                Out("  " + Limber.BodyRig.SoftBody.ButtPartNote);
                Limber.BodyRig.SoftBody.ButtPartWatch = true;
                Limber.BodyRig.SoftBody.ButtPartNear = float.MaxValue;
                Limber.BodyRig.SoftBody.ButtPartNote = "";
                return false;
            case "drawcap":
                if (parts.Length > 1 && parts[1] == "events")
                {
                    Out("  " + LiveRig.DescribeEvents());
                    return false;
                }
                if (parts.Length > 2 && parts[1] == "passes")
                {
                    LiveRigInstances.AllPasses = parts[2] == "on";
                    Out($"  all passes redirected: {LiveRigInstances.AllPasses}");
                    return false;
                }
                lock (LiveRigInstances.Captured)
                {
                    foreach (var capLine in LiveRigInstances.Captured)
                        Out("  " + capLine);
                    LiveRigInstances.Captured.Clear();
                }
                LiveRigInstances.Capture = 2;
                LiveRigInstances.CaptureMissed = 4;
                Out($"  missed: {LiveRigInstances.MissedNoModel} with no model, {LiveRigInstances.MissedOtherModel} under another model; seen {LiveRigInstances.Seen}, swapped {LiveRigInstances.Swapped}; second draw: {LiveRigInstances.OtherCalls} calls, {LiveRigInstances.OtherKnown} for models with copies, problem \"{LiveRigInstances.OtherProblem}\"; buffer-setting commands changed {LiveRigInstances.StatePatched}, late swaps {LiveRigInstances.LateSwapped}; remembered buffer at context +{LiveRigInstances.RememberedOffsets}, changed {LiveRigInstances.Forgotten} times");
                return false;
            case "flesh":
                Out(LiveRig.DescribeFlesh());
                Out($"  status: {LiveRig.Status}; separate problem: \"{LiveRig.SeparateProblem}\"; {LiveRig.DescribeCopies()}");
                return false;
            case "cam":
            {
                // cam | cam save | cam home | cam view YAW PITCH [DISTANCE]  (degrees round from the saved view and up; aimed at the breasts)
                const float Deg = MathF.PI / 180f;
                string what = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";
                var nowShot = Limber.Rig.CameraControl.Read();
                if(nowShot == null)
                {
                    Out("  no camera");
                    return false;
                }
                if(what == "save" || (_camHome == null && (what == "view" || what == "at")))
                    _camHome = nowShot;
                if(what == "at")
                {
                    // cam at YAW PITCH [DISTANCE]: the camera's own angles (degrees), whatever view is saved; aimed at the breasts
                    var (aim, _, aimTicks) = LiveRig.FleshWorld;
                    if(Environment.TickCount64 - aimTicks < 5000)
                        Limber.Rig.CameraControl.SetAim(aim);
                    Limber.Rig.CameraControl.Write(new Limber.Rig.CameraShot
                    {
                        Distance = parts.Length > 4 ? float.Parse(parts[4], CultureInfo.InvariantCulture) : nowShot.Distance, FoV = nowShot.FoV,
                        Yaw = float.Parse(Arg(2), CultureInfo.InvariantCulture) * Deg, Pitch = float.Parse(Arg(3), CultureInfo.InvariantCulture) * Deg, Tilt = nowShot.Tilt,
                    });
                }
                if(what == "on")
                {
                    // cam on X Y Z YAW PITCH DISTANCE: aimed at that world point (something other than the breasts)
                    float F(int i) => float.Parse(parts[i], CultureInfo.InvariantCulture);
                    Limber.Rig.CameraControl.SetAim(new System.Numerics.Vector3(F(2), F(3), F(4)));
                    Limber.Rig.CameraControl.Write(new Limber.Rig.CameraShot
                    {
                        Distance = parts.Length > 7 ? F(7) : nowShot.Distance, FoV = parts.Length > 8 ? F(8) : nowShot.FoV, Yaw = F(5) * Deg, Pitch = F(6) * Deg, Tilt = nowShot.Tilt,
                    });
                }
                if(what == "home")
                {
                    // (always lets go of the aim, saved view or not: after a reload there's none, and the camera stayed
                    // held on the last test's point)
                    Limber.Rig.CameraControl.SetAim(null);
                    if(_camHome != null)
                        Limber.Rig.CameraControl.Write(_camHome);
                }
                else if(what == "view" && _camHome != null)
                {
                    float yaw = float.Parse(Arg(2), CultureInfo.InvariantCulture), pitch = float.Parse(Arg(3), CultureInfo.InvariantCulture);
                    float distance = parts.Length > 4 ? float.Parse(parts[4], CultureInfo.InvariantCulture) : _camHome.Distance;
                    var (centre, _, ticks) = LiveRig.FleshWorld;
                    if(Environment.TickCount64 - ticks < 5000)
                        Limber.Rig.CameraControl.SetAim(centre);
                    Limber.Rig.CameraControl.Write(new Limber.Rig.CameraShot
                    {
                        Distance = distance, FoV = _camHome.FoV, Yaw = _camHome.Yaw + yaw * Deg, Pitch = _camHome.Pitch + pitch * Deg, Tilt = _camHome.Tilt,
                    });
                }
                var shot = Limber.Rig.CameraControl.Read() ?? nowShot;
                Out($"  camera: {shot.Distance:0.00} away, {shot.Yaw / Deg:0} round, {shot.Pitch / Deg:0} up, fov {shot.FoV:0.00}"
                    + (_camHome != null ? $" (saved: {_camHome.Distance:0.00}, {_camHome.Yaw / Deg:0}, {_camHome.Pitch / Deg:0})" : ""));
                return false;
            }
            case "film":
                _filmName = Arg(1);
                _filmLeft = Math.Clamp((int)Number(Arg(2)), 1, 16);
                _filmEvery = Math.Clamp(parts.Length > 3 ? (int)Number(parts[3]) : 10, 1, 600);
                _filmTick = parts.Length > 4 ? -Math.Clamp((int)Number(parts[4]), 0, 6000) : 0; // (film NAME COUNT EVERY [frames to wait first])
                FilmFrames.Clear();
                Out($"  filming {_filmLeft} pictures, one every {_filmEvery} frames");
                return false;
            case "fleshlog":
                if(parts.Length > 1 && parts[1].ToLowerInvariant() == "start")
                {
                    LiveSoftBody.FleshLogStart();
                    Out("  recording the soft body on the skin");
                }
                else
                    Out(LiveSoftBody.FleshLogReport(parts.Length > 2 ? (int)Number(parts[2]) : 12));
                return false;
            case "tune":
                Out(parts.Length > 2 ? LiveSoftBody.FleshTune.Set(parts[1], float.Parse(parts[2], CultureInfo.InvariantCulture)) : LiveSoftBody.FleshTune.Describe());
                return false;
            case "build":
                Out(StartBuild());
                return true;
            case "koianims":
            {
                // koianims | koianims scan | koianims find TEXT | koianims import TEXT (the first 5 that match) | koianims log
                string what = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";
                string text = parts.Length > 2 ? string.Join(' ', parts.Skip(2)) : "";
                var all = Limber.Koi.KoiAnims.Items ?? new();
                var match = all.Where(i => text.Length > 0 && (i.ClipName.Contains(text, StringComparison.OrdinalIgnoreCase) || i.State.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
                if(what == "scan")
                    Limber.Koi.KoiAnims.Scan(Limber.Koi.KoiAnims.Folder());
                else if(what == "find")
                    Out("  " + string.Join("\n  ", match.Take(25).Select(i => $"{i.GroupName} > {i.ClipName}{(i.Partner != null ? " (two)" : "")} [{i.Bundle}: {i.Controller} > {i.State}]")));
                else if(what == "import" && match.Count > 0)
                {
                    Limber.Koi.KoiAnims.Last = new Limber.BodyRig.OneClickRig.Progress();
                    _ = Limber.Koi.KoiAnims.Import(match.Take(5).ToList(), Limber.Koi.KoiAnims.Folder(), Limber.Koi.KoiAnims.ClipDir, Limber.Koi.KoiAnims.Last);
                }
                else if(what == "log")
                    Out("  " + string.Join("\n  ", Limber.Koi.KoiAnims.Last?.Lines ?? []));
                else if(what == "play" && parts.Length > 3)
                    Out("  " + (Limber.Koi.KoiAnims.PlayTest?.Invoke(string.Join(' ', parts.Skip(3)), int.Parse(parts[2])) ?? "not ready")); // koianims play INDEX CLIP NAME
                else if(what == "status")
                    Out("  " + (Limber.Koi.KoiAnims.StatusTest?.Invoke() ?? "not ready"));
                else if(what == "stop")
                    Out("  " + (Limber.Koi.KoiAnims.StopTest?.Invoke() ?? "not ready"));
                Out($"  {all.Count} listed, {match.Count} match; {Limber.Koi.KoiAnims.ScanStatus}");
                return true;
            }
            case "sky":
            {
                // sky | sky time HOURS [freeze] | sky weather ID | sky off
                string what = parts.Length > 1 ? parts[1].ToLowerInvariant() : "";
                if(what == "time")
                    Limber.Rig.SkyControl.SetTime(float.Parse(Arg(2), CultureInfo.InvariantCulture), parts.Length > 3 && parts[3].ToLowerInvariant() == "freeze");
                else if(what == "weather")
                    Limber.Rig.SkyControl.SetWeather((byte)Number(Arg(2)));
                else if(what == "off")
                    Limber.Rig.SkyControl.Off();
                Out(Limber.Rig.SkyControl.Describe());
                return false;
            }
            case "session":
                if(parts.Length > 1 && parts[1].ToLowerInvariant() == "end")
                {
                    EndSession();
                    Out("  the session is over (the console goes off with the next reload)");
                }
                else
                {
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(SessionPath, $"started {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    _session = true;
                    Out("  session on: the console comes back on by itself after a reload");
                }
                return false;
            case "labstop":
                CollisionLab.Stop();
                return false;
            case "cfg":
                Out(CollisionLab.Config(Arg(1).ToLowerInvariant(), Arg(2), parts.Length > 3 ? string.Join(' ', parts.Skip(3)) : ""));
                return false;
            case "shot":
            {
                var rgba = FrameGrab.Grab(out int w, out int h, out var why);
                if(rgba == null)
                {
                    Out("  no picture: " + why);
                    return true;
                }
                // shot NAME [CX CY FRACTION]: the whole picture, or the part of it that wide (0..1) about that place (0..1 each way), at full detail
                if(parts.Length > 4)
                {
                    float zx = float.Parse(parts[2], CultureInfo.InvariantCulture), zy = float.Parse(parts[3], CultureInfo.InvariantCulture), zf = Math.Clamp(float.Parse(parts[4], CultureInfo.InvariantCulture), 0.02f, 1f);
                    int sw = (int)(w * zf), sh = (int)(h * zf);
                    int zw = Math.Min(sw, 1280), zh = zw * sh / Math.Max(sw, 1);
                    FrameGrab.SavePng(Path.Combine(Dir, Arg(1) + ".png"), FrameGrab.CropScale(rgba, w, h, w * zx, h * zy, sw, sh, zw, zh), zw, zh);
                    Out($"  -> {Arg(1)}.png ({zw}x{zh})");
                    return true;
                }
                int ow = Math.Min(w, 1280), oh = ow * h / w;
                FrameGrab.SavePng(Path.Combine(Dir, Arg(1) + ".png"), FrameGrab.CropScale(rgba, w, h, w * 0.5f, h * 0.5f, w, h, ow, oh), ow, oh);
                Out($"  -> {Arg(1)}.png");
                return true;
            }
            case "cbdump":
                CbProbe.Ready = false;
                CbProbe.Asked = true;
                _cbAsked = true;
                _cbWait = 0;
                return true;
            case "clears":
                ViewExperiment.RecordOneFrame();
                _clearsAsked = true;
                return true;
            case "views":
                Limber.Rig.CameraRig.DumpViews();
                Out(Limber.Rig.CameraRig.LastViews);
                return false;
            case "status":
                Out($"  experiment {(ViewExperiment.On ? "on" : "off")}, slot {ViewExperiment.Slot}, update {(ViewExperiment.LetGameUpdateCamera ? 1 : 0)}, preview seen {ViewExperiment.PreviewSeen}; {ViewExperiment.State}");
                Out($"  {ViewExperiment.LoopSaw}");
                Out($"  per frame: {ViewExperiment.TargetClears:0.0} target clears, {ViewExperiment.DepthClears:0.0} depth clears, {ViewExperiment.SlotClears:0.0} of the slot's size, {ViewExperiment.FrameMs:0.0} ms");
                Out($"  live characters: camera {LiveCharacters.LiveCamera}, {LiveCharacters.Targets.Count} characters, {LiveCharacters.LastReplays} draws again last frame, albedo {LiveCharacters.AlbedoIndex} normal {LiveCharacters.NormalIndex}; {LiveCharacters.Error}");
                Out($"  camera buffer patched: {LiveCharacters.LastPatch}");
                Out($"  live draws: {LiveCharacters.Calls} came, skipped (no camera {LiveCharacters.Skips[0]}, no room {LiveCharacters.Skips[1]}, not the g-buffer pass {LiveCharacters.Skips[2]}, no camera buffer {LiveCharacters.Skips[3]}, targets {LiveCharacters.Skips[4]}, buffer not ready {LiveCharacters.Skips[5]}); targets bound last {LiveCharacters.LastTargetCount}; room pictures taken {LiveCharacters.Backgrounds}; effect views {EffectRenderer.Views}");
                Out($"  world pass: {(WorldPass.On ? "on" : "off")}, drawn twice {WorldPass.Doubled} times, captured {WorldPass.Captured} times, main depth clears last frame {WorldPass.LastClears}, boundary 0x{WorldPass.Boundary:X} cleared {WorldPass.LastBoundary} times, capture {WorldPass.CaptureWidth}x{WorldPass.CaptureHeight}; {WorldPass.Error}");
                Out($"  bases: {string.Join(", ", Bases().Select(b => $"{b.Key} 0x{b.Value:X}"))}");
                return false;
            default:
                throw new ArgumentException($"unknown command {cmd}");
        }
    }

    private static void Set(string what, string value)
    {
        switch(what)
        {
            case "on":
                ViewExperiment.On = true;
                break;
            case "off":
                ViewExperiment.On = false;
                break;
            case "slot":
                if(ViewExperiment.On)
                    throw new ArgumentException("the slot can only change with the experiment off");
                ViewExperiment.Slot = Math.Clamp((int)Number(value), 0, 7);
                break;
            case "update":
                ViewExperiment.LetGameUpdateCamera = value != "0";
                break;
            case "world":
                WorldPass.Ensure();
                WorldPass.On = value == "on" || value == "1";
                break;
            case "worldupdate":
                WorldPass.UpdateCamera = value != "0";
                break;
            case "worldsrc":
                WorldPass.SourceOffset = (int)Number(value);
                break;
            case "patch":
                LiveCharacters.PatchMode = (int)Number(value);
                break;
            case "albedo":
                LiveCharacters.AlbedoIndex = (int)Number(value);
                break;
            case "normal":
                LiveCharacters.NormalIndex = (int)Number(value);
                break;
            case "brightness":
                if(LiveCharacters.Config != null) LiveCharacters.Config.MonitorCharacterBrightness = float.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "ambient":
                if(LiveCharacters.Config != null) LiveCharacters.Config.MonitorCharacterAmbient = float.Parse(value, CultureInfo.InvariantCulture);
                break;
            case "retake":
                Limber.Rig.CameraRig.RetakeRoom();
                break;
            case "boundary":
                WorldPass.Boundary = value == "0" ? 0 : Eval(value);
                break;
            case "src0":
            case "src1":
            case "src2":
                WorldPass.Sources[what[3] - '0'] = value == "0" ? 0 : Eval(value);
                break;
            default:
                throw new ArgumentException($"set what? ({what})");
        }
        Out($"  experiment {(ViewExperiment.On ? "on" : "off")}, slot {ViewExperiment.Slot}, update {(ViewExperiment.LetGameUpdateCamera ? 1 : 0)}; world {(WorldPass.On ? "on" : "off")}, worldupdate {(WorldPass.UpdateCamera ? 1 : 0)}, worldsrc 0x{WorldPass.SourceOffset:X}, boundary 0x{WorldPass.Boundary:X}, sources {string.Join(" ", WorldPass.Sources.Select(x => $"0x{x:X}"))}");
    }

    private static void QueueWrite(nint at, byte[] bytes)
    {
        if(!SafeMemory.Plausible(at))
            throw new ArgumentException($"0x{at:X} isn't an address");
        var old = new byte[bytes.Length];
        if(!SafeMemory.Copy(at, old, 0, old.Length))
            throw new ArgumentException($"0x{at:X} can't be read");
        lock(Lock)
            WriteQueue.Enqueue(new Write(at, bytes));
        Out($"  queued {bytes.Length} bytes at 0x{at:X} (was {Convert.ToHexString(old)})");
    }

    /// <summary>In the game's render function, before it draws: the queued writes (and undo).</summary>
    public static void ApplyWrites()
    {
        lock(Lock)
        {
            while(WriteQueue.Count > 0)
            {
                var w = WriteQueue.Dequeue();
                var old = new byte[w.Bytes.Length];
                if(!SafeMemory.Copy(w.At, old, 0, old.Length))
                    continue;
                Undo.Add((w.At, old));
                Marshal.Copy(w.Bytes, 0, w.At, w.Bytes.Length);
            }
            if(_undoAsked)
            {
                _undoAsked = false;
                for(int i = Undo.Count - 1; i >= 0; i--)
                    Marshal.Copy(Undo[i].Old, 0, Undo[i].At, Undo[i].Old.Length);
                Undo.Clear();
            }
        }
    }

    // ---- Addresses: numbers (0x.. hex or decimal), names (see Bases), + and -, and [..] for the pointer stored there

    private static Dictionary<string, nint> Bases()
    {
        var b = new Dictionary<string, nint>();
        var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager.Instance();
        b["manager"] = (nint)manager;
        b["game"] = System.Diagnostics.Process.GetCurrentProcess().MainModule!.BaseAddress;
        b["views"] = manager == null ? 0 : (nint)manager + 0x8;
        b["rtm"] = (nint)FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager.Instance();
        var cm = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        b["cm"] = (nint)cm;
        b["maincam"] = cm != null && cm->CurrentCamera != null ? (nint)cm->CurrentCamera->RenderCamera : 0;
        b["scenecam"] = cm != null ? (nint)cm->CurrentCamera : 0;
        b["slotcams"] = ViewExperiment.SlotCamerasObject();
        b["lights"] = ViewExperiment.LightsObject();
        var d = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        b["device"] = (nint)d;
        b["d3d"] = d == null ? 0 : (nint)d->D3D11Forwarder;
        b["ctx"] = d == null ? 0 : (nint)d->D3D11DeviceContext;
        b["cap"] = WorldPass.Captures[0];
        for(int i = 0; i < 4; i++)
            b[$"mrt{i}"] = LiveCharacters.TargetTexture(i);
        b["wdepth"] = LiveCharacters.WorkDepth;
        b["livetex"] = LiveCharacters.LiveTexture;
        b["cap0"] = WorldPass.Captures[0];
        b["cap1"] = WorldPass.Captures[1];
        b["cap2"] = WorldPass.Captures[2];
        b["module"] = System.Diagnostics.Process.GetCurrentProcess().MainModule?.BaseAddress ?? 0;
        return b;
    }

    private static long Number(string s)
    {
        s = s.Trim();
        bool neg = s.StartsWith('-');
        if(neg)
            s = s[1..];
        long v = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.Parse(s[2..], NumberStyles.HexNumber)
            : long.Parse(s, CultureInfo.InvariantCulture);
        return neg ? -v : v;
    }

    /// <summary>An address expression, e.g. [rtm+0x2c8]+0x68 or views+25*0x190 (products of numbers allowed).</summary>
    public static nint Eval(string expr)
    {
        var bases = Bases();
        int i = 0;
        long result = Sum(expr.Replace(" ", ""), ref i, bases);
        if(i != expr.Replace(" ", "").Length)
            throw new ArgumentException($"couldn't read '{expr}' past position {i}");
        return (nint)result;
    }

    private static long Sum(string s, ref int i, Dictionary<string, nint> bases)
    {
        long v = Product(s, ref i, bases);
        while(i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            char op = s[i++];
            long t = Product(s, ref i, bases);
            v = op == '+' ? v + t : v - t;
        }
        return v;
    }

    private static long Product(string s, ref int i, Dictionary<string, nint> bases)
    {
        long v = Atom(s, ref i, bases);
        while(i < s.Length && s[i] == '*')
        {
            i++;
            v *= Atom(s, ref i, bases);
        }
        return v;
    }

    private static long Atom(string s, ref int i, Dictionary<string, nint> bases)
    {
        if(s[i] == '[')
        {
            i++;
            long inner = Sum(s, ref i, bases);
            if(i >= s.Length || s[i] != ']')
                throw new ArgumentException("missing ]");
            i++;
            nint at = (nint)inner;
            if(!SafeMemory.Plausible(at))
                throw new ArgumentException($"[0x{at:X}] isn't an address");
            return SafeMemory.ReadPointer(at);
        }
        int start = i;
        while(i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
            i++;
        var tok = s[start..i];
        if(tok.Length == 0)
            throw new ArgumentException($"expected a number or name at {start}");
        if(char.IsDigit(tok[0]))
            return Number(tok);
        if(bases.TryGetValue(tok.ToLowerInvariant(), out var b))
        {
            if(b == 0)
                throw new ArgumentException($"{tok} isn't there right now");
            return b;
        }
        throw new ArgumentException($"unknown name {tok}");
    }

    // ---- Memory

    private static string Dump(nint at, int len)
    {
        len = Math.Clamp(len, 1, 4096);
        var bytes = new byte[len];
        if(!SafeMemory.Copy(at, bytes, 0, len))
            return $"  0x{at:X}: can't be read";
        nint module = System.Diagnostics.Process.GetCurrentProcess().MainModule?.BaseAddress ?? 0;
        var sb = new StringBuilder();
        for(int o = 0; o < len; o += 16)
        {
            int n = Math.Min(16, len - o);
            sb.Append($"  +{o:X4} {Convert.ToHexString(bytes, o, n)}");
            if(n == 16)
            {
                sb.Append("  f ");
                for(int k = 0; k < 4; k++)
                    sb.Append(BitConverter.ToSingle(bytes, o + k * 4).ToString("0.###", CultureInfo.InvariantCulture)).Append(' ');
                for(int k = 0; k < 2; k++)
                {
                    long p = BitConverter.ToInt64(bytes, o + k * 8);
                    if(module != 0 && p >= module && p < module + 0x4000000)
                        sb.Append($" p{k}=exe+0x{p - module:X}");
                }
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    // ---- Pictures

    private static void SnapSlots()
    {
        var rtm = (nint)FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager.Instance();
        if(rtm == 0)
        {
            Out("  no render target manager");
            return;
        }
        for(int n = 0; n < 8; n++)
            SnapKernel($"slot{n}", SafeMemory.ReadPointer(rtm + 0x2c8 + n * 8));
        for(int g = 0; g < 5; g++)
            SnapKernel($"cgbuf{g}", SafeMemory.ReadPointer(rtm + 0x308 + g * 8));
        for(int g = 0; g < 5; g++)
            SnapKernel($"csemi{g}", SafeMemory.ReadPointer(rtm + 0x378 + g * 8));
    }

    private static void SnapKernel(string name, nint tex)
    {
        if(!SafeMemory.Plausible(tex))
        {
            Out($"  {name}: none");
            return;
        }
        Out(Snap(name, SafeMemory.ReadPointer(tex + 0x68)));
    }

    private static nint V(nint obj, int index) => ((nint*)*(nint*)obj)[index];

    private static void Release(nint obj)
    {
        if(obj != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(obj, 2))(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Desc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped
    {
        public void* Data;
        public uint RowPitch, DepthPitch;
    }

    /// <summary>A texture read back (first mip, first slice): per-channel min / max / mean, how much isn't zero, and a PNG
    /// (each channel stretched over its own range so a dim or HDR picture still shows).</summary>
    private static string Snap(string name, nint tex)
    {
        if(!SafeMemory.Plausible(tex))
            return $"  {name}: no texture";
        var kernel = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        nint device = (nint)kernel->D3D11Forwarder, context = (nint)kernel->D3D11DeviceContext;
        Desc d;
        ((delegate* unmanaged[Stdcall]<nint, Desc*, void>)V(tex, 10))(tex, &d);
        if(d.SampleCount != 1)
            return $"  {name}: {d.Width}x{d.Height} format {d.Format} multisampled, skipped";
        var sd = new Desc
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = d.Format, SampleCount = 1,
            Usage = 3, CpuAccessFlags = 0x20000,
        };
        nint stage = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Desc*, void*, nint*, int>)V(device, 5))(device, &sd, null, &stage);
        if(hr < 0 || stage == 0)
            return $"  {name}: {d.Width}x{d.Height} format {d.Format}: no copy ({hr:X8})";
        try
        {
            // CopySubresourceRegion (46): mip 0 of slice 0 only
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, void*, void>)V(context, 46))(context, stage, 0, 0, 0, 0, tex, 0, null);
            Mapped m;
            hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)V(context, 14))(context, stage, 0, 1, 0, &m);
            if(hr < 0 || m.Data == null)
                return $"  {name}: {d.Width}x{d.Height} format {d.Format}: can't read ({hr:X8})";
            try
            {
                return Measure(name, d, m);
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)V(context, 15))(context, stage, 0);
            }
        }
        finally
        {
            Release(stage);
        }
    }

    private static string Measure(string name, Desc d, Mapped m)
    {
        int w = (int)d.Width, h = (int)d.Height;
        var px = new float[w * h * 4];
        bool known = true;
        for(int y = 0; y < h && known; y++)
        {
            byte* row = (byte*)m.Data + (long)y * m.RowPitch;
            for(int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                if(!Decode(d.Format, row, x, px, o))
                {
                    known = false;
                    break;
                }
            }
        }
        if(!known)
        {
            // unknown format: just how many bytes aren't zero
            long nz = 0, total = 0;
            for(int y = 0; y < h; y++)
            {
                byte* row = (byte*)m.Data + (long)y * m.RowPitch;
                for(int k = 0; k < m.RowPitch; k++, total++)
                    if(row[k] != 0)
                        nz++;
            }
            return $"  {name}: {w}x{h} format {d.Format} (not decoded): {100.0 * nz / Math.Max(total, 1):0.0}% of bytes not zero";
        }
        var min = new float[] { float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue };
        var max = new float[] { float.MinValue, float.MinValue, float.MinValue, float.MinValue };
        var sum = new double[4];
        long nonzero = 0;
        for(int i = 0; i < w * h; i++)
        {
            bool any = false;
            for(int c = 0; c < 4; c++)
            {
                float v = px[i * 4 + c];
                if(!float.IsFinite(v))
                    continue;
                min[c] = Math.Min(min[c], v);
                max[c] = Math.Max(max[c], v);
                sum[c] += v;
                if(c < 3 && v != 0)
                    any = true;
            }
            if(any)
                nonzero++;
        }
        var rgb = new byte[w * h * 3];
        for(int i = 0; i < w * h; i++)
            for(int c = 0; c < 3; c++)
            {
                float lo = min[c], hi = max[c];
                float v = px[i * 4 + c];
                rgb[i * 3 + c] = hi > lo && float.IsFinite(v) ? (byte)Math.Clamp((v - lo) / (hi - lo) * 255f, 0f, 255f) : (byte)0;
            }
        var file = Path.Combine(Dir, name + ".png");
        try
        {
            FrameGrab.SavePng(file, rgb, w, h);
        }
        catch
        {
        }
        var sb = new StringBuilder($"  {name}: {w}x{h} format {d.Format}, {100.0 * nonzero / Math.Max(w * h, 1):0.0}% not black; ");
        for(int c = 0; c < 4; c++)
            sb.Append($"{"RGBA"[c]} {min[c]:0.###}..{max[c]:0.###} avg {sum[c] / Math.Max(w * h, 1):0.###}  ");
        sb.Append($"-> {name}.png");
        return sb.ToString();
    }

    private static float Half(ushort h) => (float)BitConverter.UInt16BitsToHalf(h);

    // One pixel of a DXGI format into 4 floats (false: a format this doesn't read).
    private static bool Decode(uint format, byte* row, int x, float[] o, int at)
    {
        switch(format)
        {
            case 28: case 29: case 27: case 30: // R8G8B8A8
                for(int c = 0; c < 4; c++)
                    o[at + c] = row[x * 4 + c] / 255f;
                return true;
            case 87: case 91: case 88: case 92: case 90: // B8G8R8A8 / X8
                o[at] = row[x * 4 + 2] / 255f;
                o[at + 1] = row[x * 4 + 1] / 255f;
                o[at + 2] = row[x * 4] / 255f;
                o[at + 3] = row[x * 4 + 3] / 255f;
                return true;
            case 24: case 25: case 23: // R10G10B10A2
            {
                uint v = ((uint*)row)[x];
                o[at] = (v & 0x3FF) / 1023f;
                o[at + 1] = ((v >> 10) & 0x3FF) / 1023f;
                o[at + 2] = ((v >> 20) & 0x3FF) / 1023f;
                o[at + 3] = (v >> 30) / 3f;
                return true;
            }
            case 10: case 9: // R16G16B16A16_FLOAT
            {
                ushort* p = (ushort*)row + x * 4;
                for(int c = 0; c < 4; c++)
                    o[at + c] = Half(p[c]);
                return true;
            }
            case 11: case 13: // R16G16B16A16 UNORM / SNORM-ish
            {
                ushort* p = (ushort*)row + x * 4;
                for(int c = 0; c < 4; c++)
                    o[at + c] = p[c] / 65535f;
                return true;
            }
            case 2: case 1: // R32G32B32A32_FLOAT
            {
                float* p = (float*)row + x * 4;
                for(int c = 0; c < 4; c++)
                    o[at + c] = p[c];
                return true;
            }
            case 26: // R11G11B10_FLOAT
            {
                uint v = ((uint*)row)[x];
                o[at] = Small(v & 0x7FF, 6);
                o[at + 1] = Small((v >> 11) & 0x7FF, 6);
                o[at + 2] = Small((v >> 22) & 0x3FF, 5);
                o[at + 3] = 1;
                return true;
            }
            case 34: case 33: // R16G16_FLOAT
            {
                ushort* p = (ushort*)row + x * 2;
                o[at] = Half(p[0]);
                o[at + 1] = Half(p[1]);
                o[at + 2] = 0;
                o[at + 3] = 1;
                return true;
            }
            case 35: case 36: // R16G16 UNORM
            {
                ushort* p = (ushort*)row + x * 2;
                o[at] = p[0] / 65535f;
                o[at + 1] = p[1] / 65535f;
                o[at + 2] = 0;
                o[at + 3] = 1;
                return true;
            }
            case 16: case 15: // R32G32_FLOAT
            {
                float* p = (float*)row + x * 2;
                o[at] = p[0];
                o[at + 1] = p[1];
                o[at + 2] = 0;
                o[at + 3] = 1;
                return true;
            }
            case 41: case 39: case 40: // R32 float / typeless / depth
            {
                float v = ((float*)row)[x];
                o[at] = o[at + 1] = o[at + 2] = v;
                o[at + 3] = 1;
                return true;
            }
            case 44: case 45: case 46: // R24G8 (depth in the low 24 bits)
            {
                uint v = ((uint*)row)[x];
                float dv = (v & 0xFFFFFF) / 16777215f;
                o[at] = o[at + 1] = o[at + 2] = dv;
                o[at + 3] = (v >> 24) / 255f;
                return true;
            }
            case 54: case 53: case 55: case 56: // R16 float / typeless / unorm
            {
                ushort v = ((ushort*)row)[x];
                float f = format == 54 ? Half(v) : v / 65535f;
                o[at] = o[at + 1] = o[at + 2] = f;
                o[at + 3] = 1;
                return true;
            }
            case 61: case 60: case 62: case 65: // R8 / A8
            {
                float f = row[x] / 255f;
                o[at] = o[at + 1] = o[at + 2] = f;
                o[at + 3] = 1;
                return true;
            }
            case 49: case 48: case 50: // R8G8
                o[at] = row[x * 2] / 255f;
                o[at + 1] = row[x * 2 + 1] / 255f;
                o[at + 2] = 0;
                o[at + 3] = 1;
                return true;
            default:
                return false;
        }
    }

    // An unsigned small float (R11G11B10): 5-bit exponent, 6 or 5 bit mantissa.
    private static float Small(uint v, int mantissaBits)
    {
        uint e = v >> mantissaBits, mnt = v & ((1u << mantissaBits) - 1);
        if(e == 0)
            return mnt / (float)(1 << mantissaBits) * MathF.Pow(2, -14);
        if(e == 31)
            return float.PositiveInfinity;
        return (1 + mnt / (float)(1 << mantissaBits)) * MathF.Pow(2, (int)e - 15);
    }
}
