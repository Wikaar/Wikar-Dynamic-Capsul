using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;

namespace WikarIsland.Services;

/// <summary>
/// Капсулка сама заговаривает — как живой собеседник, но в меру: утром здоровается и говорит погоду,
/// встречает после долгого отсутствия, замечает долгую игру (уже после неё), глубокой ночью напоминает про сон.
/// Без ИИ: фразы — из файла личности, поэтому ничего не стоит. Не в игре, не в «Не беспокоить»,
/// не во время разговора с Капсулкой, не чаще раза в три часа (или раза в час — «чаще»).
/// </summary>
public sealed class Initiative
{
    private static readonly TimeSpan AwayFor = TimeSpan.FromMinutes(30);     // «с возвращением» — после такого отсутствия
    private static readonly TimeSpan MorningAway = TimeSpan.FromHours(3);   // утро — первый вход после долгого перерыва
    private static readonly TimeSpan LongGame = TimeSpan.FromHours(2);      // ремарка после игры — если играли дольше

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(20) };
    private DateTime _lastSpoke = DateTime.MinValue;
    private DateTime _morningDay = DateTime.MinValue;
    private DateTime _lateNightDay = DateTime.MinValue;
    private bool _wasAway;
    private TimeSpan _awayFor;
    private DateTime _lastTick = DateTime.Now;

    // игра: когда началась
    private string _gameName = "";
    private DateTime _gameStart;

    private TimeSpan MinGap => App.Settings.InitiativeOften ? TimeSpan.FromHours(1) : TimeSpan.FromHours(3);

    public void Start()
    {
        _morningDay = DateTime.Today; // запуск программы — не «первое утро»: Капсула и так здоровается при старте
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private void Tick()
    {
        try
        {
            TrackGame();
            TimeSpan idle = IdleTime();
            // компьютер спал: таймер не тикал — это тоже отсутствие, даже если мышью его уже разбудили
            TimeSpan gap = DateTime.Now - _lastTick;
            _lastTick = DateTime.Now;
            if (gap >= AwayFor && !_wasAway)
            {
                _wasAway = true;
                _awayFor = gap;
            }
            if (idle >= AwayFor)
            {
                _wasAway = true;
                _awayFor = idle;
                return; // никого нет — некому говорить
            }
            bool justReturned = _wasAway && idle < TimeSpan.FromSeconds(30);
            if (justReturned) _wasAway = false;

            if (!App.Settings.Initiative || !CanSpeak()) return;
            DateTime now = DateTime.Now;

            // утро: первый вход после долгого перерыва, с 5 до 12, раз в день (не считается в паузу между репликами)
            if (justReturned && _awayFor >= MorningAway && now.Hour is >= 5 and < 12 && _morningDay != DateTime.Today)
            {
                _morningDay = DateTime.Today;
                Say(Personality.Pick(Personality.Morning).Replace("{погода}", WeatherLine(), StringComparison.OrdinalIgnoreCase), counts: false);
                return;
            }

            if (now - _lastSpoke < MinGap) return;

            if (justReturned)
            {
                Say(Personality.Pick(Personality.WelcomeBack));
                return;
            }

            // глубокая ночь, а вы всё ещё за компьютером — раз за ночь
            if (now.Hour is >= 1 and < 5 && _lateNightDay != DateTime.Today && idle < TimeSpan.FromMinutes(2))
            {
                _lateNightDay = DateTime.Today;
                Say(Personality.Pick(Personality.LateNight).Replace("{время}", NightTime(now), StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
    }

    /// <summary>Игра закончилась — запоминаем в недавних событиях и, если играли долго, говорим об этом.</summary>
    private void TrackGame()
    {
        GameService game = App.Game;
        if (game.Active && game.Name.Length > 0)
        {
            if (_gameName != game.Name)
            {
                _gameName = game.Name;
                _gameStart = DateTime.Now;
            }
            return;
        }
        if (_gameName.Length == 0) return;
        string name = _gameName;
        TimeSpan played = DateTime.Now - _gameStart;
        _gameName = "";
        if (played < TimeSpan.FromMinutes(20)) return;
        RecentEvents.Add($"играл в {name} {Duration(played)}");
        if (played < LongGame || !App.Settings.Initiative || DateTime.Now - _lastSpoke < MinGap) return;
        Say(Personality.Pick(Personality.AfterGame)
            .Replace("{игра}", name, StringComparison.OrdinalIgnoreCase)
            .Replace("{время}", Duration(played), StringComparison.OrdinalIgnoreCase));
    }

    private void Say(string text, bool counts = true)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (counts) _lastSpoke = DateTime.Now;
        else if (_lastSpoke == DateTime.MinValue) _lastSpoke = DateTime.Now.AddHours(-1); // утро не мешает «с возвращением» позже
        App.Watch.Announce(UserAddress.Apply(text), minutes: 1);
    }

    /// <summary>Не в игре, не в «Не беспокоить», не посреди разговора и голосовой помощник включён.</summary>
    private static bool CanSpeak() =>
        App.Voice.State == VoiceState.Waiting && !App.Speech.IsSpeaking && !App.Game.Active
        && !FocusService.Active && !FocusService.FullscreenAppActive();

    private static string WeatherLine()
    {
        WeatherData? w = App.Weather.Current;
        if (w == null || (DateTime.Now - w.Updated).TotalHours > 6) return "";
        int t = (int)Math.Round(w.Temp);
        string temp = t == 0 ? "ноль" : (t > 0 ? "плюс " : "минус ") + Math.Abs(t);
        int wind = (int)Math.Round(w.Wind);
        string windText = wind <= 1 ? "безветренно" : $"ветер {wind} {Plural(wind, "метр", "метра", "метров")} в секунду";
        return $"За окном {temp}, {w.Text.ToLowerInvariant()}, {windText}.";
    }

    private static string NightTime(DateTime now) => now.Hour switch
    {
        1 => "час ночи",
        2 => "два часа ночи",
        3 => "три часа ночи",
        _ => $"{now.Hour} утра",
    };

    public static string Duration(TimeSpan t)
    {
        int h = (int)t.TotalHours, m = t.Minutes;
        string hours = h > 0 ? $"{h} {Plural(h, "час", "часа", "часов")}" : "";
        string minutes = m > 0 && h < 3 ? $"{m} {Plural(m, "минуту", "минуты", "минут")}" : "";
        return string.Join(" ", new[] { hours, minutes }.Where(x => x.Length > 0));
    }

    private static string Plural(long n, string one, string few, string many)
    {
        long a = Math.Abs(n) % 100, b = a % 10;
        return a is >= 11 and <= 14 ? many : b == 1 ? one : b is >= 2 and <= 4 ? few : many;
    }

    // ---------- сколько пользователь не трогал мышь и клавиатуру ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    private static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        uint ms = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(ms);
    }
}

/// <summary>
/// Недавние события («вчера играл в CS2 3 часа») — чтобы Капсулка могла к месту на них сослаться.
/// Последние 15 событий за неделю, в файле recent.json рядом с настройками.
/// </summary>
public static class RecentEvents
{
    private const int Max = 15;
    private static readonly object Lock = new();
    private static List<Item>? _items;

    private sealed record Item(DateTime Time, string Text);

    private static string FilePath => Path.Combine(AppSettings.DataDir, "recent.json");

    public static void Add(string text)
    {
        lock (Lock)
        {
            List<Item> items = Load();
            items.Add(new Item(DateTime.Now, text));
            items.RemoveAll(i => DateTime.Now - i.Time > TimeSpan.FromDays(7));
            while (items.Count > Max) items.RemoveAt(0);
            try
            {
                Directory.CreateDirectory(AppSettings.DataDir);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(items));
            }
            catch (Exception ex)
            {
                App.LogError(ex);
            }
        }
    }

    /// <summary>Строка для ИИ: «Недавно: сегодня в 14:10 — играл в CS2 2 часа; вчера — …».</summary>
    public static string PromptLine()
    {
        List<Item> items;
        lock (Lock) items = Load().Where(i => DateTime.Now - i.Time <= TimeSpan.FromDays(7)).ToList();
        if (items.Count == 0) return "";
        IEnumerable<string> parts = items.TakeLast(8).Select(i => $"{When(i.Time)} — {i.Text}");
        return "Недавние события у пользователя: " + string.Join("; ", parts) + ". ";
    }

    private static string When(DateTime t)
    {
        int days = (DateTime.Today - t.Date).Days;
        string day = days switch { 0 => "сегодня", 1 => "вчера", 2 => "позавчера", _ => $"{t:dddd}" };
        return $"{day} в {t:HH:mm}";
    }

    private static List<Item> Load()
    {
        if (_items != null) return _items;
        try
        {
            _items = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch
        {
            _items = new();
        }
        return _items;
    }
}
