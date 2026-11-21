using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace Limber.Rig;

/// <summary>
/// The sky on your own screen: the time of day and the weather, set and held (as Anamnesis and Brio do it). The time is
/// the game's own "time override"; the weather is written over the one the zone has. Nothing is saved: a reload, or
/// "Back to the game's", gives the real sky back. Only you see it.
/// </summary>
public static unsafe class SkyControl
{
    /// <summary>The time of day is ours.</summary>
    public static bool TimeOn { get; private set; }
    /// <summary>The clock stands still at <see cref="Hours"/>.</summary>
    public static bool Frozen { get; private set; }
    /// <summary>The time of day shown, in hours (0 to 24).</summary>
    public static float Hours { get; private set; } = 12f;
    /// <summary>The weather is ours.</summary>
    public static bool WeatherOn { get; private set; }
    /// <summary>The weather held (a row of the game's Weather sheet).</summary>
    public static byte Weather { get; private set; }

    private const long Day = 86400;
    private static long _offset;
    private static bool _timeWritten, _weatherWritten;
    private static bool _hadOverride;
    private static long _oldOverride;

    /// <summary>The real time in Eorzea, in its seconds (a day there is 70 minutes here).</summary>
    public static long Real() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 144 / 7 / 1000;

    /// <summary>The game's own time of day in hours, as it is drawn now.</summary>
    public static float GameHours()
    {
        var env = EnvManager.Instance();
        return env != null ? env->DayTimeSeconds / 3600f : (Real() % Day) / 3600f;
    }

    /// <summary>The weather drawn now.</summary>
    public static byte GameWeather()
    {
        var env = EnvManager.Instance();
        return env != null ? env->ActiveWeather : (byte)0;
    }

    /// <summary>Set the time of day; it runs on from there, or stands still.</summary>
    public static void SetTime(float hours, bool frozen)
    {
        hours = ((hours % 24f) + 24f) % 24f;
        Hours = hours;
        Frozen = frozen;
        _offset = (long)(hours * 3600f) - Real() % Day;
        TimeOn = true;
    }

    /// <summary>Hold the clock where it is, or let it run from where it is.</summary>
    public static void Freeze(bool frozen)
    {
        if(!TimeOn)
            Hours = ((GameHours() % 24f) + 24f) % 24f;
        SetTime(Hours, frozen);
    }

    /// <summary>The game's own time again.</summary>
    public static void TimeOff()
    {
        TimeOn = false;
        Frozen = false;
    }

    /// <summary>Hold a weather.</summary>
    public static void SetWeather(byte weather)
    {
        Weather = weather;
        WeatherOn = true;
    }

    /// <summary>The zone's own weather again.</summary>
    public static void WeatherOff() => WeatherOn = false;

    /// <summary>Everything back as the game has it.</summary>
    public static void Off()
    {
        TimeOff();
        WeatherOff();
    }

    /// <summary>Each frame.</summary>
    public static void Update(bool allowed)
    {
        try
        {
            var framework = Framework.Instance();
            var env = EnvManager.Instance();
            if(framework == null)
                return;
            ref var clock = ref framework->ClientTime;
            if(TimeOn && allowed)
            {
                if(!_timeWritten)
                {
                    _hadOverride = clock.IsEorzeaTimeOverridden;
                    _oldOverride = clock.EorzeaTimeOverride;
                    _timeWritten = true;
                }
                long real = Real();
                long value = Frozen ? real - real % Day + (long)(Hours * 3600f) : real + _offset;
                if(!Frozen)
                    Hours = (((value % Day) + Day) % Day) / 3600f;
                clock.IsEorzeaTimeOverridden = true;
                clock.EorzeaTimeOverride = value;
                if(env != null)
                    env->DayTimeSeconds = Hours * 3600f;
            }
            else if(_timeWritten)
            {
                clock.IsEorzeaTimeOverridden = _hadOverride;
                clock.EorzeaTimeOverride = _oldOverride;
                _timeWritten = false;
            }

            if(env == null)
                return;
            if(WeatherOn && allowed)
            {
                _weatherWritten = true;
                if(env->ActiveWeather != Weather)
                {
                    env->ActiveWeather = Weather;
                    env->TransitionTime = 0.5f;
                }
            }
            else if(_weatherWritten)
            {
                _weatherWritten = false;
                var weather = WeatherManager.Instance();
                if(weather != null)
                {
                    env->ActiveWeather = weather->GetCurrentWeather();
                    env->TransitionTime = 0.5f;
                }
            }
        }
        catch
        {
            // (never the game's frame for a sky)
        }
    }

    /// <summary>The plugin goes: the real sky back.</summary>
    public static void Dispose()
    {
        Off();
        Update(false);
    }

    // ---- the weathers there are ----

    private static List<(byte Id, string Name)>? _all;
    private static ushort _zoneFor = ushort.MaxValue;
    private static List<(byte Id, string Name)> _zone = new();

    /// <summary>Every weather with a name.</summary>
    public static IReadOnlyList<(byte Id, string Name)> All()
    {
        if(_all != null)
            return _all;
        var list = new List<(byte, string)>();
        try
        {
            var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Weather>();
            if(sheet != null)
                foreach(var row in sheet)
                {
                    string name = row.Name.ExtractText().Trim();
                    if(name.Length > 0 && row.RowId is > 0 and < 256)
                        list.Add(((byte)row.RowId, name));
                }
        }
        catch
        {
        }
        return _all = list;
    }

    /// <summary>A weather's name.</summary>
    public static string NameOf(byte id)
    {
        foreach(var (i, name) in All())
            if(i == id)
                return name;
        return id == 0 ? "None" : $"Weather {id}";
    }

    /// <summary>The weathers this zone can have by itself (empty when not known).</summary>
    public static IReadOnlyList<(byte Id, string Name)> Zone()
    {
        ushort territory = (ushort)Plugin.ClientState.TerritoryType;
        if(territory == _zoneFor)
            return _zone;
        _zoneFor = territory;
        var list = new List<(byte, string)>();
        try
        {
            var zones = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
            var rates = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.WeatherRate>();
            if(zones != null && rates != null && zones.TryGetRow(territory, out var zone))
            {
                uint rate = IdOf(zone.WeatherRate);
                if(rates.TryGetRow(rate, out var row))
                    foreach(object? weather in (System.Collections.IEnumerable)row.Weather)
                    {
                        uint id = IdOf(weather);
                        if(id is > 0 and < 256 && !list.Any(w => w.Item1 == id))
                            list.Add(((byte)id, NameOf((byte)id)));
                    }
            }
        }
        catch
        {
        }
        return _zone = list;
    }

    private static uint IdOf(object? value)
    {
        if(value == null)
            return 0;
        var row = value.GetType().GetProperty("RowId");
        if(row != null)
            return Convert.ToUInt32(row.GetValue(value));
        try
        {
            return Convert.ToUInt32(value);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>For the research console.</summary>
    public static string Describe()
    {
        float h = GameHours();
        return $"  sky: time {(int)h:00}:{(int)(h % 1f * 60f):00}" + (TimeOn ? Frozen ? " (set, frozen)" : " (set, running)" : " (the game's)")
            + $", weather {GameWeather()} {NameOf(GameWeather())}" + (WeatherOn ? " (held)" : " (the zone's)")
            + $"; zone weathers: {string.Join(", ", Zone().Select(w => $"{w.Id} {w.Name}"))}";
    }
}
