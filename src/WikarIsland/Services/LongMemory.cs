using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>
/// Долгая память Капсулки — гибрид.
/// «Запомни …», «забудь …», «что ты обо мне помнишь» работают всегда. Кроме того, после разговора Groq (маленькая модель,
/// свой лимит) сам выбирает из него факты о пользователе: мелочи кладёт во «Входящие», важное Капсулка коротко
/// переспрашивает голосом. Кончился лимит Groq — разговор ждёт в очереди и разбирается позже; платный мозг не трогаем.
/// Хранится в обычных .md-файлах в общей папке Капсулы и Дока (%AppData%\Capsul\Память) — её можно открыть
/// как хранилище Obsidian и править руками: одна строка «- …» — один факт.
/// </summary>
public static class LongMemory
{
    /// <summary>Модель для разбора: маленькая, у Groq её лимит отдельный от основного мозга.</summary>
    private const string Model = "openai/gpt-oss-20b";
    private const string GroqUrl = "https://api.groq.com/openai/v1/chat/completions";

    /// <summary>Сколько текста памяти попадает в подсказку мозгу (Groq считает токены в минуту).</summary>
    private const int MaxPromptChars = 1400;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly object FileLock = new();
    private static readonly object TalkLock = new();
    private static readonly List<(string role, string text)> _talk = new();
    private static DateTime _lastTurn = DateTime.MinValue;
    private static DateTime _groqRestUntil = DateTime.MinValue;
    private static DateTime _lastAsked = DateTime.MinValue;
    private static readonly List<(string fact, DateTime found)> _toAsk = new();
    private static Timer? _timer;
    private static int _busy;

    public static string Folder => Path.Combine(Personality.SharedDir, "Память");
    private static string MainFile => Path.Combine(Folder, "Память.md");
    private static string InboxFile => Path.Combine(Folder, "Входящие.md");
    private static string QueueDir => Path.Combine(Folder, ".очередь"); // папки с точкой Obsidian не показывает

    private const string MainHeader =
        "# Память Капсулки\n\nЧто Капсулка знает о вас. Одна строка «- …» — один факт; правьте и удаляйте как угодно.\n\n";

    private const string InboxHeader =
        "# Входящие\n\nКапсулка заметила это в разговорах сама. Нужное перенесите в «Память» (или скажите «Капсулка, запомни …»), лишнее удалите.\n\n";

    public static bool Enabled => App.Settings.MemoryEnabled;

    /// <summary>Сама разбирает разговоры: включено и есть ключ Groq.</summary>
    public static bool AutoReady => Enabled && App.Settings.MemoryAuto && App.Settings.GroqKey.Length > 0;

    public static void Start()
    {
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(15));
    }

    // ---------- файлы ----------

    public static List<string> Facts() => ReadFacts(MainFile);

    public static List<string> Inbox() => ReadFacts(InboxFile);

    private static List<string> ReadFacts(string file)
    {
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(file)) return new List<string>();
                return File.ReadAllLines(file)
                    .Select(l => l.Trim())
                    .Where(l => l.StartsWith("- ", StringComparison.Ordinal) || l.StartsWith("* ", StringComparison.Ordinal))
                    .Select(l => l[2..].Trim())
                    .Where(l => l.Length > 0)
                    .ToList();
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                return new List<string>();
            }
        }
    }

    /// <summary>Текст факта без даты в конце: «любит джаз (02.12.2026)» → «любит джаз».</summary>
    private static string Bare(string line) => Regex.Replace(line, @"\s*\(\d{2}\.\d{2}\.\d{4}\)\s*$", "").Trim();

    private static void Append(string file, string header, string fact)
    {
        lock (FileLock)
        {
            Directory.CreateDirectory(Folder);
            if (!File.Exists(file)) File.WriteAllText(file, header, new UTF8Encoding(false));
            string text = File.ReadAllText(file);
            string line = $"- {fact} ({DateTime.Now:dd.MM.yyyy})";
            File.WriteAllText(file, text.TrimEnd('\n', '\r') + "\n" + line + "\n", new UTF8Encoding(false));
        }
    }

    /// <summary>Убрать строки-факты, для которых match вернул true. Возвращает убранные.</summary>
    private static List<string> RemoveWhere(string file, Func<string, bool> match)
    {
        var removed = new List<string>();
        lock (FileLock)
        {
            if (!File.Exists(file)) return removed;
            var keep = new List<string>();
            foreach (string raw in File.ReadAllLines(file))
            {
                string l = raw.Trim();
                if ((l.StartsWith("- ", StringComparison.Ordinal) || l.StartsWith("* ", StringComparison.Ordinal)) && match(Bare(l[2..])))
                    removed.Add(Bare(l[2..]));
                else keep.Add(raw);
            }
            if (removed.Count > 0) File.WriteAllText(file, string.Join("\n", keep).TrimEnd() + "\n", new UTF8Encoding(false));
        }
        return removed;
    }

    // ---------- что можно хранить ----------

    /// <summary>Пароли, ключи, коды и номера карт/счетов не храним никогда.</summary>
    public static bool IsSecret(string text)
    {
        string t = text.ToLowerInvariant();
        return Regex.IsMatch(t, @"парол|password|пин[- ]?код|\bpin\b|cvv|cvc|api[- ]?ключ|ключ\w* api|api[- ]?key|токен|token|секретн\w* (ключ|слов|фраз)|seed|сид[- ]?фраз|номер карты|номер сч[её]та|iban|\bbic\b|swift")
               || Regex.IsMatch(text, @"\b(?:\d[ -]?){12,19}\b")              // номер карты / счёта
               || Regex.IsMatch(text, @"\b(sk|gsk|pk|AIza|ghp|xox[bp])[-_A-Za-z0-9]{12,}")  // ключи API
               || Regex.IsMatch(text, @"\b[A-Z]{2}\d{2}(?:\s?[A-Z0-9]{4}){3,}");   // IBAN
    }

    private static string Norm(string s) => Regex.Replace(s.ToLowerInvariant().Replace('ё', 'е'), @"[^\w\s]", " ").Trim();

    /// <summary>Основы слов (первые 5 букв) — «джаз», «джазом», «джазовая» совпадают.</summary>
    private static HashSet<string> Stems(string s) =>
        Norm(s).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !StopWords.Contains(w))
            .Select(w => w.Length > 5 ? w[..5] : w)
            .ToHashSet();

    private static readonly HashSet<string> StopWords = new()
    {
        "что", "это", "как", "так", "мне", "меня", "мой", "моя", "мое", "мои", "его", "она", "они", "оно", "был", "была", "было",
        "для", "при", "про", "или", "уже", "еще", "тоже", "также", "очень", "пользователь", "пользователя", "пользователю",
    };

    /// <summary>Уже знаем то же самое (почти те же слова).</summary>
    private static bool Known(string fact)
    {
        HashSet<string> a = Stems(fact);
        if (a.Count == 0) return true;
        foreach (string known in Facts().Concat(Inbox()))
        {
            HashSet<string> b = Stems(Bare(known));
            if (b.Count == 0) continue;
            int common = a.Count(b.Contains);
            if (common >= Math.Max(1, (int)Math.Ceiling(Math.Min(a.Count, b.Count) * 0.8))) return true;
        }
        return false;
    }

    private static string Clean(string fact)
    {
        fact = Regex.Replace(fact.Trim(), @"\s+", " ").Trim(' ', '.', ',', ';', '-', '—', '«', '»', '"');
        // «что я люблю джаз» → «люблю джаз»: «запомни, что …»
        fact = Regex.Replace(fact, @"^(что|о том,? что|про то,? что)\s+", "", RegexOptions.IgnoreCase);
        if (fact.Length > 200) fact = fact[..200];
        return fact.Length > 0 ? char.ToUpper(fact[0]) + fact[1..] : fact;
    }

    // ---------- по просьбе ----------

    /// <summary>«Запомни …» — сразу в память (и из «Входящих», если было там).</summary>
    public static string Remember(string fact)
    {
        if (!Enabled) return "Долгая память выключена в настройках, сэр.";
        fact = Clean(fact);
        if (fact.Length < 3) return "Что именно запомнить, сэр?";
        if (IsSecret(fact)) return "Пароли, ключи и номера карт я не храню, сэр.";
        HashSet<string> stems = Stems(fact);
        RemoveWhere(InboxFile, f => Stems(f).SetEquals(stems));
        if (Facts().Any(f => Stems(Bare(f)).SetEquals(stems))) return "Это я уже помню, сэр.";
        try
        {
            Append(MainFile, MainHeader, fact);
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return "Не смог записать в память: " + ex.Message;
        }
        App.LogVoice($"  память: + «{fact}»");
        return "Запомнил, сэр.";
    }

    /// <summary>«Забудь, что …» — убирает подходящие факты из памяти и «Входящих».</summary>
    public static string Forget(string what)
    {
        HashSet<string> q = Stems(Clean(what));
        if (q.Count == 0) return "Что именно забыть, сэр?";
        int need = Math.Max(1, (int)Math.Ceiling(q.Count * 0.6));
        bool Match(string fact) => Stems(fact).Count(q.Contains) >= need;
        List<string> removed = RemoveWhere(MainFile, Match);
        removed.AddRange(RemoveWhere(InboxFile, Match));
        lock (TalkLock) _toAsk.RemoveAll(x => Match(x.fact));
        if (removed.Count == 0) return "Такого я не помню, сэр.";
        App.LogVoice($"  память: − {string.Join("; ", removed)}");
        return removed.Count == 1 ? $"Забыл: {removed[0]}." : $"Забыл {removed.Count} записи, сэр.";
    }

    /// <summary>«Забудь всё» — после «да».</summary>
    public static string ForgetAll()
    {
        int n = RemoveWhere(MainFile, _ => true).Count + RemoveWhere(InboxFile, _ => true).Count;
        lock (TalkLock) _toAsk.Clear();
        return n == 0 ? "Память и так пуста, сэр." : "Всё забыл, сэр.";
    }

    /// <summary>«Что ты обо мне помнишь» — для голоса: не больше восьми фактов.</summary>
    public static string Recall()
    {
        List<string> facts = Facts().Select(Bare).ToList();
        int inbox = Inbox().Count;
        if (facts.Count == 0)
            return inbox > 0 ? $"Твёрдо — пока ничего, сэр. Во «Входящих» ждут проверки {inbox}." : "Пока ничего, сэр. Скажите «запомни …», и я запомню.";
        string list = string.Join(". ", facts.Take(8).Select(f => f.TrimEnd('.')));
        string more = facts.Count > 8 ? $" И ещё {facts.Count - 8} — в папке памяти." : "";
        return $"Вот что я помню, сэр. {list}.{more}";
    }

    /// <summary>Кусок подсказки мозгу: что известно о пользователе и как работать с памятью.</summary>
    public static string PromptBlock()
    {
        string recent = RecentEvents.PromptLine(); // «вчера играл в CS2 3 часа» — для живых отсылок
        if (!Enabled) return recent;
        var sb = new StringBuilder();
        foreach (string f in Facts().Select(Bare).AsEnumerable().Reverse()) // свежее важнее — оно первым
        {
            if (sb.Length + f.Length + 2 > MaxPromptChars) break;
            sb.Insert(0, f.TrimEnd('.') + "; ");
        }
        string known = sb.ToString().TrimEnd(' ', ';');
        return recent + (known.Length > 0 ? $"Ты помнишь о пользователе: {known}. Учитывай это, когда к месту, но не перечисляй без просьбы. " : "") +
               "Долгая память: «запомни …» — remember, «забудь …» — forget, «что ты обо мне помнишь» — recall. " +
               "Сам без просьбы remember не вызывай. Пароли, ключи и номера карт не запоминай.";
    }

    // ---------- разговор для разбора ----------

    /// <summary>Ход разговора: что сказал пользователь и что ответила Капсулка.</summary>
    public static void Turn(string user, string assistant)
    {
        if (!AutoReady) return;
        user = user.Trim();
        if (user.Length == 0) return;
        lock (TalkLock)
        {
            _talk.Add(("Пользователь", user));
            if (assistant.Trim().Length > 0) _talk.Add(("Капсулка", assistant.Trim()));
            while (_talk.Count > 40) _talk.RemoveAt(0);
            _lastTurn = DateTime.Now;
        }
    }

    /// <summary>В разговоре есть что-то о самом пользователе — иначе Groq не тревожим (команды «открой Steam» не разбираем).</summary>
    private static bool Personal(IEnumerable<string> userTexts)
    {
        string all = Norm(string.Join(" ", userTexts));
        if (all.Length < 12) return false;
        return Regex.IsMatch(all,
            @"\b(я|мне|меня|мной|мой|моя|мое|мои|моего|моей|моих|у меня|мы|нам|нас|наш\w*|люблю|нравится|ненавижу|предпочитаю|обожаю|" +
            @"работаю|живу|учусь|зовут|жена|муж|сын\w*|доч\w*|брат\w*|сестр\w*|мам\w*|пап\w*|отец|отц\w*|тещ\w*|друг\w*|подруг\w*|" +
            @"собак\w*|кот|кошк\w*|всегда|никогда|обычно|каждый)\b");
    }

    private static void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            if (!AutoReady) return;
            List<(string role, string text)>? talk = null;
            lock (TalkLock)
            {
                // разговор закончился: 45 секунд тишины и Капсулка ничего не делает
                if (_talk.Count > 0 && (DateTime.Now - _lastTurn).TotalSeconds > 45 && VoiceIdle())
                {
                    talk = _talk.ToList();
                    _talk.Clear();
                }
            }
            if (talk != null && Personal(talk.Where(t => t.role == "Пользователь").Select(t => t.text)))
            {
                string text = string.Join("\n", talk.Select(t => $"{t.role}: {t.text}"));
                if (DateTime.Now < _groqRestUntil) Enqueue(text);
                else Process(text).GetAwaiter().GetResult();
            }
            else if (DateTime.Now >= _groqRestUntil) ProcessQueue();
            AskNext();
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

    private static bool VoiceIdle() => App.Voice is { } v && v.State is VoiceState.Waiting or VoiceState.Off && App.Speech?.IsSpeaking != true;

    private static void Enqueue(string text)
    {
        try
        {
            Directory.CreateDirectory(QueueDir);
            File.WriteAllText(Path.Combine(QueueDir, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt"), text, new UTF8Encoding(false));
            App.LogVoice("  память: лимит Groq — разговор отложен в очередь");
        }
        catch (Exception ex)
        {
            App.LogError(ex);
        }
    }

    /// <summary>Отложенные разговоры — по одному за раз, чтобы не съесть лимит разом.</summary>
    private static void ProcessQueue()
    {
        string? file;
        try
        {
            if (!Directory.Exists(QueueDir)) return;
            file = Directory.GetFiles(QueueDir, "*.txt").OrderBy(f => f).FirstOrDefault();
        }
        catch
        {
            return;
        }
        if (file == null) return;
        // неделю пролежал — уже не актуально
        if (File.GetCreationTime(file) < DateTime.Now.AddDays(-7))
        {
            TryDelete(file);
            return;
        }
        string text = File.ReadAllText(file);
        if (Process(text, fromQueue: true).GetAwaiter().GetResult()) TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); } catch { /* не страшно */ }
    }

    /// <summary>Разобрать разговор. false — Groq сейчас недоступен (разговор остаётся/уходит в очередь).</summary>
    private static async Task<bool> Process(string talk, bool fromQueue = false)
    {
        List<(string fact, bool important)> found;
        try
        {
            found = await ExtractAsync(talk);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            bool limit = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
            _groqRestUntil = DateTime.Now.AddMinutes(limit ? 10 : 3);
            if (!fromQueue) Enqueue(talk);
            return false;
        }
        int added = 0;
        foreach ((string raw, bool important) in found)
        {
            string fact = Clean(raw);
            if (fact.Length < 3 || IsSecret(fact) || Known(fact)) continue;
            Append(InboxFile, InboxHeader, fact);
            added++;
            if (important && App.Settings.MemoryAsk && !fromQueue)
                lock (TalkLock) _toAsk.Add((fact, DateTime.Now));
        }
        App.LogVoice($"  память: разобрал разговор — новых фактов во «Входящих»: {added}");
        return true;
    }

    private static async Task<List<(string fact, bool important)>> ExtractAsync(string talk)
    {
        string known = string.Join("; ", Facts().Concat(Inbox()).Select(Bare).Take(60));
        var body = new JsonObject
        {
            ["model"] = Model,
            ["temperature"] = 0,
            ["max_tokens"] = 600,
            ["reasoning_effort"] = "low",
            ["include_reasoning"] = false,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] =
                        "Ты выбираешь из разговора пользователя с голосовым помощником Капсулкой долговременные факты О САМОМ ПОЛЬЗОВАТЕЛЕ: " +
                        "кто он, его близкие (имена, кто кому кем), работа и учёба, где живёт, питомцы, устойчивые вкусы и привычки, " +
                        "его проекты и планы, просьбы к помощнику на будущее («называй меня…», «по утрам не говори…»). " +
                        "НЕ бери: разовые команды (открой, включи, громкость, таймер), погоду, новости, вопросы о мире, слова самой Капсулки, " +
                        "догадки и выводы, временное настроение. НИКОГДА не бери пароли, ключи, коды, номера карт и счетов, а также " +
                        "здоровье, диагнозы, доходы и долги. Каждый факт — короткая фраза по-русски от третьего лица без слова «пользователь»: " +
                        "«любит джаз», «дочь зовут Олеся», «работает программистом». То, что уже известно, не повторяй. " +
                        "important=true — устойчивое и важное (люди, работа, место жительства, твёрдые предпочтения, просьбы к помощнику), " +
                        "false — мелочи. Ответь ТОЛЬКО JSON без пояснений: {\"facts\":[{\"fact\":\"…\",\"important\":true}]}; нечего — {\"facts\":[]}.",
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = (known.Length > 0 ? $"Уже известно: {known}\n\n" : "") + "Разговор:\n" + talk,
                },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, GroqUrl)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", App.Settings.GroqKey);
        using HttpResponseMessage response = await Http.SendAsync(request);
        string json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
                App.LogError(new InvalidOperationException($"Память: Groq ответил {(int)response.StatusCode}: {json[..Math.Min(json.Length, 300)]}"));
            throw new HttpRequestException(json, null, response.StatusCode);
        }
        string content = JsonNode.Parse(json)?["choices"]?[0]?["message"]?["content"]?.ToString() ?? "";
        return ParseFacts(content);
    }

    private static List<(string fact, bool important)> ParseFacts(string content)
    {
        var result = new List<(string, bool)>();
        Match m = Regex.Match(content, @"\{[\s\S]*\}");
        if (!m.Success) return result;
        try
        {
            if (JsonNode.Parse(m.Value)?["facts"] is not JsonArray facts) return result;
            foreach (JsonNode? f in facts.Take(8))
            {
                string fact = f?["fact"]?.ToString() ?? "";
                bool important = f?["important"]?.ToString().Equals("true", StringComparison.OrdinalIgnoreCase) == true;
                if (fact.Trim().Length > 0) result.Add((fact, important));
            }
        }
        catch (Exception ex)
        {
            App.LogError(new InvalidOperationException("Память: не разобрал ответ Groq: " + content[..Math.Min(content.Length, 200)], ex));
        }
        return result;
    }

    // ---------- переспросить важное ----------

    /// <summary>
    /// Важный факт — переспрашиваем голосом, когда Капсулка свободна, а человек не в игре и не в «Не беспокоить».
    /// Не чаще раза в 2 минуты; без ответа факт так и остаётся во «Входящих».
    /// </summary>
    private static void AskNext()
    {
        string fact;
        lock (TalkLock)
        {
            _toAsk.RemoveAll(x => (DateTime.Now - x.found).TotalHours > 2);
            if (_toAsk.Count == 0 || (DateTime.Now - _lastAsked).TotalMinutes < 2) return;
            if (!VoiceIdle() || App.Voice.State == VoiceState.Off) return;
            if (FocusService.Active || FocusService.FullscreenAppActive()) return;
            fact = _toAsk[0].fact;
            _toAsk.RemoveAt(0);
            _lastAsked = DateTime.Now;
        }
        string spoken = char.ToLower(fact[0], CultureInfo.GetCultureInfo("ru-RU")) + fact[1..];
        App.LogVoice($"  память: спрашиваю «{fact}»");
        App.Voice.AskYesNo(Second(spoken) is { } you ? $"Сэр, запомнить, что вы {you}?" : $"Сэр, запомнить: {spoken}?",
            yes: () => Remember(fact),
            no: () =>
            {
                RemoveWhere(InboxFile, f => f.Equals(fact, StringComparison.OrdinalIgnoreCase));
                return "Хорошо, не запоминаю.";
            });
    }

    /// <summary>
    /// «любит джаз» → «любите джаз», «работает программистом» → «работаете программистом» — для вопроса «запомнить, что вы …».
    /// Не вышло (факт не с глагола, например «дочь зовут Олеся») — null, спрашиваем «запомнить: …».
    /// </summary>
    private static string? Second(string fact)
    {
        string[] words = fact.Split(' ', 2);
        string w = words[0];
        string? v = w switch
        {
            _ when w.EndsWith("ится") => w[..^4] + "итесь",
            _ when w.EndsWith("ется") => w[..^4] + "етесь",
            _ when w.EndsWith("ит") => w[..^2] + "ите",
            _ when w.EndsWith("ет") => w[..^2] + "ете",
            _ when w.EndsWith("ёт") => w[..^2] + "ёте",
            _ => null,
        };
        if (v == null) return null;
        return words.Length > 1 ? v + " " + words[1] : v;
    }
}
