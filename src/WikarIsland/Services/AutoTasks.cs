using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>Слежение за изменением: новый релиз репозитория GitHub или цена игры в Steam.</summary>
public sealed class WatchItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Kind { get; set; } = "github";   // github | steam
    public string Target { get; set; } = "";       // owner/repo или appid Steam
    public string Name { get; set; } = "";         // как называть голосом
    public string Value { get; set; } = "";        // последнее известное: тег релиза / цена
    public DateTime Checked { get; set; }
}

/// <summary>Повторяющееся задание: в такие дни в такое время выполнить фразу, как будто её сказали Капсулке.</summary>
public sealed class ScheduleItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Task { get; set; } = "";         // «расскажи новости про ИИ за неделю»
    public string Time { get; set; } = "09:00";    // ЧЧ:ММ
    public List<int> Days { get; set; } = new();   // 1 = пн … 7 = вс; пусто — каждый день
    public string LastRun { get; set; } = "";      // yyyy-MM-dd
}

/// <summary>
/// Капсулка сама: монитор изменений («следи за релизами Wikaar/Capsul-Dock», «следи за ценой Cyberpunk в Steam»)
/// и задания по расписанию голосом («каждую пятницу в пять расскажи новости про ИИ за неделю»).
/// Говорит через WatchService — не в игре и не в «Не беспокоить». Хранится в monitors.json и schedule.json.
/// </summary>
public static class AutoTasks
{
    private static readonly HttpClient Http = CreateHttp();
    private static readonly object Lock = new();
    private static List<WatchItem> _watches = Load<WatchItem>("monitors.json");
    private static List<ScheduleItem> _schedule = Load<ScheduleItem>("schedule.json");
    private static Timer? _timer;
    private static int _busy;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(1);

    /// <summary>Пропущенное задание (ПК был выключен, шла игра) выполняем, если опоздали не больше чем на это.</summary>
    private static readonly TimeSpan LateLimit = TimeSpan.FromHours(3);

    public static event Action? Changed;

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WikarDynamicCapsul/1.0 (+https://github.com/Wikaar/Wikar-Dynamic-Capsul)");
        return http;
    }

    public static void Start()
    {
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public static IReadOnlyList<WatchItem> Watches
    {
        get { lock (Lock) return _watches.ToList(); }
    }

    public static IReadOnlyList<ScheduleItem> Schedule
    {
        get { lock (Lock) return _schedule.ToList(); }
    }

    // ---------- файлы ----------

    private static List<T> Load<T>(string file)
    {
        try
        {
            string path = Path.Combine(AppSettings.DataDir, file);
            if (File.Exists(path)) return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? new List<T>();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        return new List<T>();
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            var opt = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            lock (Lock)
            {
                File.WriteAllText(Path.Combine(AppSettings.DataDir, "monitors.json"), JsonSerializer.Serialize(_watches, opt));
                File.WriteAllText(Path.Combine(AppSettings.DataDir, "schedule.json"), JsonSerializer.Serialize(_schedule, opt));
            }
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        Changed?.Invoke();
    }

    // ---------- монитор изменений ----------

    /// <summary>Инструмент monitor, action=add. Возвращает текст для мозга.</summary>
    public static async Task<string> AddWatchAsync(string kind, string target)
    {
        target = target.Trim();
        if (target.Length == 0) return "Не указано, за чем следить";
        try
        {
            WatchItem item;
            if (kind == "steam")
            {
                (string id, string name)? game = await FindSteamGameAsync(target);
                if (game == null) return $"Игру «{target}» в магазине Steam не нашёл";
                item = new WatchItem { Kind = "steam", Target = game.Value.id, Name = game.Value.name };
            }
            else
            {
                string? repo = NormalizeRepo(target);
                if (repo == null) return "Нужен репозиторий GitHub в виде «владелец/название», например Wikaar/Capsul-Dock";
                item = new WatchItem { Kind = "github", Target = repo, Name = repo };
            }
            lock (Lock)
            {
                if (_watches.Any(w => w.Kind == item.Kind && w.Target.Equals(item.Target, StringComparison.OrdinalIgnoreCase)))
                    return $"За «{item.Name}» я уже слежу";
            }
            item.Value = await CurrentValueAsync(item) ?? "";
            item.Checked = DateTime.Now;
            lock (Lock) _watches.Add(item);
            Save();
            App.LogVoice($"  слежу: {item.Kind} {item.Target} = {item.Value}");
            return item.Kind == "steam"
                ? $"Слежу за ценой «{item.Name}» в Steam. Сейчас: {(item.Value.Length > 0 ? item.Value : "цена неизвестна")}. Скажу, когда изменится."
                : $"Слежу за релизами {item.Name}. Сейчас последний: {(item.Value.Length > 0 ? item.Value : "релизов пока нет")}. Скажу, когда выйдет новый.";
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return "Не получилось: " + ex.Message;
        }
    }

    /// <summary>«https://github.com/Wikaar/Capsul-Dock», «Wikaar / Capsul Dock» → «Wikaar/Capsul-Dock».</summary>
    private static string? NormalizeRepo(string s)
    {
        s = Regex.Replace(s, @"^https?://(www\.)?github\.com/", "", RegexOptions.IgnoreCase).Trim('/', ' ');
        Match m = Regex.Match(s, @"^([\w.-]+)\s*/\s*([\w .-]+?)(?:/.*)?$");
        if (!m.Success) return null;
        return m.Groups[1].Value + "/" + Regex.Replace(m.Groups[2].Value.Trim(), @"\s+", "-");
    }

    private static async Task<(string id, string name)?> FindSteamGameAsync(string name)
    {
        string cc = CountryCode();
        string json = await Http.GetStringAsync($"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(name)}&l=russian&cc={cc}");
        JsonNode? first = (JsonNode.Parse(json)?["items"] as JsonArray)?.FirstOrDefault();
        string? id = first?["id"]?.ToString();
        return id == null ? null : (id, first?["name"]?.ToString() ?? name);
    }

    private static string CountryCode()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName.ToLowerInvariant(); }
        catch { return "de"; }
    }

    /// <summary>Тег последнего релиза или цена со скидкой. null — не удалось узнать (сеть).</summary>
    private static async Task<string?> CurrentValueAsync(WatchItem w)
    {
        if (w.Kind == "steam")
        {
            string json = await Http.GetStringAsync($"https://store.steampowered.com/api/appdetails?appids={w.Target}&cc={CountryCode()}&filters=price_overview");
            JsonNode? data = JsonNode.Parse(json)?[w.Target]?["data"];
            if (data is not JsonObject) return "бесплатно или нет в продаже";
            JsonNode? p = data["price_overview"];
            if (p == null) return "бесплатно";
            string price = p["final_formatted"]?.ToString() ?? "";
            int discount = int.TryParse(p["discount_percent"]?.ToString(), out int d) ? d : 0;
            return discount > 0 ? $"{price} (скидка {discount}%)" : price;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{w.Target}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using HttpResponseMessage response = await Http.SendAsync(request);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // релизов нет — смотрим теги
            string tags = await Http.GetStringAsync($"https://api.github.com/repos/{w.Target}/tags?per_page=1");
            return (JsonNode.Parse(tags) as JsonArray)?.FirstOrDefault()?["name"]?.ToString() ?? "";
        }
        response.EnsureSuccessStatusCode();
        JsonNode? rel = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        return rel?["tag_name"]?.ToString() ?? rel?["name"]?.ToString() ?? "";
    }

    private static async Task CheckWatchesAsync()
    {
        List<WatchItem> due;
        lock (Lock) due = _watches.Where(w => DateTime.Now - w.Checked >= CheckEvery).ToList();
        foreach (WatchItem w in due)
        {
            string? now;
            try
            {
                now = await CurrentValueAsync(w);
            }
            catch (Exception ex)
            {
                App.LogVoice($"  слежение {w.Target}: {ex.Message}");
                now = null;
            }
            w.Checked = DateTime.Now;
            if (now == null || now.Length == 0 || now == w.Value)
            {
                Save();
                continue;
            }
            string was = w.Value;
            w.Value = now;
            Save();
            string text = w.Kind == "steam"
                ? $"Сэр, цена «{w.Name}» в Steam изменилась: {(was.Length > 0 ? "была " + was + ", " : "")}теперь {now}."
                : $"Сэр, вышел новый релиз {Speakable(w.Name)}: {now}.";
            App.LogVoice("  слежение: " + text);
            App.Watch.Notify(w.Kind == "steam" ? "Steam" : "GitHub", w.Kind == "steam" ? "Новая цена: " + w.Name : "Новый релиз: " + w.Name, now);
            App.Watch.Announce(text, minutes: 120);
        }
    }

    /// <summary>«Wikaar/Capsul-Dock» → «Capsul Dock» — так приятнее на слух.</summary>
    private static string Speakable(string repo) => Regex.Replace(repo.Contains('/') ? repo[(repo.IndexOf('/') + 1)..] : repo, @"[-_.]+", " ");

    // ---------- задания по расписанию ----------

    private static readonly string[] DayKeys = { "mon", "tue", "wed", "thu", "fri", "sat", "sun" };
    private static readonly string[] DayNames = { "понедельник", "вторник", "среду", "четверг", "пятницу", "субботу", "воскресенье" };

    /// <summary>Инструмент schedule, action=add. days: «daily», «weekdays», «weekend» или через запятую mon,tue…</summary>
    public static string AddSchedule(string task, string time, string days)
    {
        task = task.Trim().TrimEnd('.');
        if (task.Length == 0) return "Не сказано, что делать";
        if (!TimeSpan.TryParse(time.Trim(), CultureInfo.InvariantCulture, out TimeSpan at) || at >= TimeSpan.FromDays(1))
            return "Не понял время, нужно ЧЧ:ММ";
        var item = new ScheduleItem { Task = task, Time = at.ToString(@"hh\:mm"), Days = ParseDays(days) };
        // уже прошло сегодня — сегодня не выполняем задним числом
        if (DateTime.Now.TimeOfDay > at) item.LastRun = DateTime.Today.ToString("yyyy-MM-dd");
        lock (Lock) _schedule.Add(item);
        Save();
        App.LogVoice($"  расписание: + {Describe(item)}");
        return "Задание добавлено: " + Describe(item);
    }

    private static List<int> ParseDays(string days)
    {
        string d = days.ToLowerInvariant();
        if (d.Contains("weekday") || d.Contains("будн")) return new List<int> { 1, 2, 3, 4, 5 };
        if (d.Contains("weekend") || d.Contains("выходн")) return new List<int> { 6, 7 };
        var list = new List<int>();
        for (int i = 0; i < 7; i++)
            if (d.Contains(DayKeys[i]) || d.Contains(DayNames[i][..3])) list.Add(i + 1);
        return list.Count == 7 ? new List<int>() : list;
    }

    public static string Describe(ScheduleItem s)
    {
        string when = s.Days.Count == 0 ? "каждый день"
            : s.Days.SequenceEqual(new[] { 1, 2, 3, 4, 5 }) ? "по будням"
            : s.Days.SequenceEqual(new[] { 6, 7 }) ? "по выходным"
            : "по дням: " + string.Join(", ", s.Days.Select(i => DayNames[i - 1]));
        if (s.Days.Count == 1)
            when = s.Days[0] switch { 3 or 5 or 6 => "каждую ", 7 => "каждое ", _ => "каждый " } + DayNames[s.Days[0] - 1];
        return $"{when} в {s.Time} — {s.Task}";
    }

    public static string ListSchedule()
    {
        List<ScheduleItem> list = Schedule.ToList();
        if (list.Count == 0) return "Заданий по расписанию нет";
        return "Задания: " + string.Join("; ", list.Select(Describe));
    }

    public static string ListWatches()
    {
        List<WatchItem> list = Watches.ToList();
        if (list.Count == 0) return "Ни за чем не слежу";
        return "Слежу: " + string.Join("; ", list.Select(w => w.Kind == "steam" ? $"цена «{w.Name}» в Steam ({w.Value})" : $"релизы {w.Name} ({w.Value})"));
    }

    /// <summary>Удалить по словам («про новости», «Cyberpunk») или всё («all»).</summary>
    public static string Remove(string what, bool schedule)
    {
        string q = what.Trim().ToLowerInvariant();
        int n;
        lock (Lock)
        {
            if (q is "all" or "все" or "всё")
                n = schedule ? Clear(_schedule) : Clear(_watches);
            else
            {
                string[] words = Regex.Split(q, @"\W+").Where(w => w.Length >= 3).Select(w => w.Length > 5 ? w[..5] : w).ToArray();
                bool Hit(string text) => words.Length > 0 && words.All(w => text.ToLowerInvariant().Contains(w));
                n = schedule
                    ? _schedule.RemoveAll(s => Hit(s.Task + " " + Describe(s)))
                    : _watches.RemoveAll(w => Hit(w.Name + " " + w.Target));
            }
        }
        if (n == 0) return "Такого не нашёл";
        Save();
        return schedule ? $"Удалил заданий: {n}" : $"Больше не слежу, убрал: {n}";
    }

    private static int Clear<T>(List<T> list)
    {
        int n = list.Count;
        list.Clear();
        return n;
    }

    public static void RemoveById(string id)
    {
        lock (Lock)
        {
            _schedule.RemoveAll(s => s.Id == id);
            _watches.RemoveAll(w => w.Id == id);
        }
        Save();
    }

    /// <summary>Пора выполнить: нужный день, время наступило (опоздание не больше LateLimit), сегодня ещё не было.</summary>
    private static ScheduleItem? DueTask()
    {
        DateTime now = DateTime.Now;
        string today = now.ToString("yyyy-MM-dd");
        int dow = now.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)now.DayOfWeek;
        lock (Lock)
        {
            foreach (ScheduleItem s in _schedule)
            {
                if (s.LastRun == today || !TimeSpan.TryParse(s.Time, out TimeSpan at)) continue;
                if (s.Days.Count > 0 && !s.Days.Contains(dow)) continue;
                TimeSpan late = now.TimeOfDay - at;
                if (late < TimeSpan.Zero) continue;
                if (late > LateLimit)
                {
                    s.LastRun = today; // проспали — сегодня уже не к месту
                    continue;
                }
                return s;
            }
        }
        return null;
    }

    private static async Task RunDueAsync()
    {
        ScheduleItem? task = DueTask();
        if (task == null) return;
        // не в игре и не в «Не беспокоить»; Капсулка свободна — иначе попробуем через 30 секунд
        if (FocusService.Active || FocusService.FullscreenAppActive()) return;
        if (App.Voice is { State: not (VoiceState.Waiting or VoiceState.Off) } || App.Speech?.IsSpeaking == true) return;
        task.LastRun = DateTime.Now.ToString("yyyy-MM-dd");
        Save();
        App.LogVoice($"Расписание: «{task.Task}»");
        string answer = await App.Panel.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                AssistantReply reply = await App.Assistant.HandleAsync(task.Task);
                return reply.Text;
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                return "";
            }
        }).Task.Unwrap();
        if (answer.Trim().Length > 0) App.Watch.Announce(answer, minutes: 60);
    }

    // ---------- такт ----------

    private static void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            if (App.Panel is null || App.Settings is null) return; // ядро ещё не запущено
            RunDueAsync().GetAwaiter().GetResult();
            CheckWatchesAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }
}
