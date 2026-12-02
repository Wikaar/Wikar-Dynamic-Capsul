using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>
/// Исследования: «найди похожие проекты, сравни с собой и скажи, что доработать». Идёт в фоне ~минуту:
/// Claude ищет в интернете (Sonnet, «быстро» — Haiku; не больше 6 поисков), без ключа Claude — Gemini с поиском Google.
/// Итог: 3–4 вывода голосом, полный отчёт со ссылками — в браузере и в заметках.
/// </summary>
public sealed partial class AssistantService
{
    private static readonly HttpClient ResearchHttp = new() { Timeout = TimeSpan.FromMinutes(4) };
    private static int _researching;

    private const string ResearchModel = "claude-sonnet-5-5";
    private const string QuickResearchModel = "claude-haiku-5-5";

    /// <summary>Ключ Claude — если Claude выбран мозгом.</summary>
    private static string ClaudeKey => App.Settings.AiPreset == "claude" ? MainKey : "";

    /// <summary>Инструмент research: запускает исследование в фоне и сразу отвечает, чтобы разговор не ждал минуту.</summary>
    private static string StartResearch(JsonObject args)
    {
        string question = args["question"]?.ToString().Trim() ?? "";
        if (question.Length == 0) return "Не понял, что исследовать — переспроси пользователя.";
        bool quick = args["quick"] is JsonValue v && v.TryGetValue(out bool b) && b;
        if (ClaudeKey.Length == 0 && GeminiLiveService.Key.Length == 0)
            return "Для исследований нужен ключ Claude (мозг «Claude») или ключ Gemini. Скажи пользователю об этом.";
        if (Interlocked.Exchange(ref _researching, 1) == 1)
            return "Предыдущее исследование ещё идёт. Скажи пользователю, что результат будет чуть позже.";
        _ = Task.Run(() => RunResearchAsync(question, quick));
        return "Исследование запущено в фоне, займёт около минуты. Коротко скажи пользователю, что занялся этим и доложишь, когда будет готово. " +
               "Сам ничего про результат не придумывай.";
    }

    private sealed record ResearchResult(string Voice, string Report, List<(string title, string url)> Sources, string By);

    private static async Task RunResearchAsync(string question, bool quick)
    {
        DateTime started = DateTime.Now;
        try
        {
            App.LogVoice($"Исследование: «{question}»{(quick ? " (быстро)" : "")}");
            ResearchResult r;
            if (ClaudeKey.Length > 0)
            {
                try
                {
                    r = await ResearchClaudeAsync(question, quick);
                }
                catch (Exception ex) when (GeminiLiveService.Key.Length > 0 && (IsOutage(ex) || ex is HttpRequestException))
                {
                    App.LogVoice("  Claude недоступен для исследования (" + ex.Message + ") — ищу через Gemini");
                    r = await ResearchGeminiAsync(question);
                }
            }
            else r = await ResearchGeminiAsync(question);

            string file = SaveReport(question, r);
            App.LogVoice($"  исследование готово за {(DateTime.Now - started).TotalSeconds:0} с ({r.By}): {file}");
            _ = App.Panel.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var note = App.Notes.Create();
                    note.Text = $"Исследование: {question}\n\n{r.Report}\n\nИсточники:\n" +
                                string.Join("\n", r.Sources.Select(s => $"• {s.title} — {s.url}"));
                    note.Updated = DateTime.Now;
                    App.Notes.Save();
                }
                catch (Exception ex)
                {
                    App.LogError(ex);
                }
                ShellHelper.Open(file);
                string voice = r.Voice.Length > 0 ? r.Voice : "Главное — в отчёте.";
                // как остальные сообщения «сама»: не перебивает разговор, в игре и «Не беспокоить» ждёт
                App.Watch.Announce($"Сэр, исследование готово. {voice} Полный отчёт открыл в браузере и сохранил в заметки.", minutes: 60);
                await Task.CompletedTask;
            });
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            string why = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } ? "ключ не подошёл"
                : ex.Message.Contains("credit balance", StringComparison.OrdinalIgnoreCase) ? "на балансе Claude кончились деньги"
                : ex is TaskCanceledException ? "сервер слишком долго не отвечал"
                : "ошибка связи";
            App.Watch.Announce($"Сэр, исследование не удалось: {why}. Подробности в журнале.", minutes: 30);
        }
        finally
        {
            Interlocked.Exchange(ref _researching, 0);
        }
    }

    // ---------- кто я: описание Капсулы для сравнения ----------

    /// <summary>README программы, вшитый в сборку (без картинок и HTML) — чтобы было с чем сравнивать «себя».</summary>
    private static string AboutSelf()
    {
        try
        {
            using Stream? s = typeof(AssistantService).Assembly.GetManifestResourceStream("Capsul.About.md");
            if (s == null) return "";
            string text = new StreamReader(s).ReadToEnd();
            text = Regex.Replace(text, @"<[^>]+>", "");           // HTML-картинки и подписи
            text = Regex.Replace(text, @"!\[[^\]]*\]\([^)]*\)", ""); // markdown-картинки
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            return text.Length > 12000 ? text[..12000] : text;
        }
        catch
        {
            return "";
        }
    }

    private static string ResearchSystem() =>
        "Ты — исследователь внутри голосового помощника «Капсулка» (программа для Windows). Отвечай по-русски.\n" +
        "Ищи в интернете, сверяй источники, предпочитай свежие (этот и прошлый год), официальные сайты и репозитории; заброшенные проекты отмечай.\n" +
        "Если вопрос о тебе самой («как ты», «с собой», «чем ты отличаешься», «что доработать») — «ты» это программа, описанная ниже. " +
        "Сравнивай по существу: что у других есть, а у неё нет, и наоборот; доработки предлагай конкретные, с приоритетом, опираясь на найденное.\n" +
        "Ответ строго в двух частях:\n" +
        "ГОЛОС: 3–4 коротких предложения для озвучки — главные выводы, без ссылок, markdown и списков.\n" +
        "ОТЧЁТ:\n" +
        "Markdown: заголовок, найденное (название, ссылка, что умеет), сравнение таблицей, выводы, что доработать (по приоритету).\n\n" +
        "=== Описание программы (это «ты») ===\n" + AboutSelf();

    // ---------- Claude + web search ----------

    private static async Task<ResearchResult> ResearchClaudeAsync(string question, bool quick)
    {
        string model = quick ? QuickResearchModel : ResearchModel;
        var messages = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = question });
        var text = new StringBuilder();
        var sources = new List<(string title, string url)>();
        long input = 0, output = 0, read = 0, w5 = 0, w1 = 0;
        int searches = 0;
        Dictionary<string, string> limits = new();

        // долгий поиск сервер может отдать по частям (pause_turn) — продолжаем до трёх раз
        for (int round = 0; round < 4; round++)
        {
            var body = new JsonObject
            {
                ["model"] = model,
                ["max_tokens"] = quick ? 3000 : 6000,
                ["system"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text", ["text"] = ResearchSystem(),
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                }),
                ["messages"] = messages.DeepClone(),
                ["tools"] = new JsonArray(new JsonObject
                {
                    ["type"] = "web_search_20250305", ["name"] = "web_search", ["max_uses"] = quick ? 4 : 6,
                }),
                ["output_config"] = new JsonObject { ["effort"] = quick ? "low" : "medium" },
            };
            if (quick) body["thinking"] = new JsonObject { ["type"] = "disabled" };

            using var request = new HttpRequestMessage(HttpMethod.Post, ClaudeUrl + "/messages")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("x-api-key", ClaudeKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            using HttpResponseMessage response = await ResearchHttp.SendAsync(request);
            string json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                App.LogError(new InvalidOperationException($"Исследование: Claude ответил {(int)response.StatusCode}: {json[..Math.Min(json.Length, 500)]}"));
                throw new HttpRequestException(ClaudeError(json), null, response.StatusCode);
            }
            limits = RateLimitHeaders(response);
            JsonNode? root = JsonNode.Parse(json);
            long i = 0, o = 0, rd = 0, a5 = 0, a1 = 0;
            AddUsage(root?["usage"], ref i, ref o, ref rd, ref a5, ref a1);
            input += i; output += o; read += rd; w5 += a5; w1 += a1;
            searches += (int)Num(root?["usage"]?["server_tool_use"]?["web_search_requests"]);

            JsonArray content = root?["content"] as JsonArray ?? new JsonArray();
            foreach (JsonNode? block in content)
            {
                switch (block?["type"]?.ToString())
                {
                    case "text":
                        text.Append(block["text"]?.ToString());
                        foreach (JsonNode? c in block["citations"] as JsonArray ?? new JsonArray())
                            AddSource(sources, c?["title"]?.ToString(), c?["url"]?.ToString());
                        break;
                    case "web_search_tool_result":
                        foreach (JsonNode? res in block["content"] as JsonArray ?? new JsonArray())
                            AddSource(sources, res?["title"]?.ToString(), res?["url"]?.ToString());
                        break;
                }
            }
            if (root?["stop_reason"]?.ToString() != "pause_turn") break;
            messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() });
        }
        ReportUsage(model, input, output, read, w5, w1, limits, searches);
        var (voice, report) = SplitResearch(text.ToString());
        return new ResearchResult(voice, report, sources, $"{model}, поисков: {searches}");
    }

    private static void AddSource(List<(string title, string url)> list, string? title, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || list.Any(s => s.url == url)) return;
        list.Add((string.IsNullOrWhiteSpace(title) ? url : title.Trim(), url));
    }

    // ---------- запасной путь: Gemini + поиск Google ----------

    private static async Task<ResearchResult> ResearchGeminiAsync(string question)
    {
        string model = Presets.First(p => p.Key == "gemini").Model;
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = ResearchSystem() }) },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = question }),
            }),
            ["tools"] = new JsonArray(new JsonObject { ["google_search"] = new JsonObject() }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", GeminiLiveService.Key);
        using HttpResponseMessage response = await ResearchHttp.SendAsync(request);
        string json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            App.LogError(new InvalidOperationException($"Исследование: Gemini ответил {(int)response.StatusCode}: {json[..Math.Min(json.Length, 500)]}"));
            throw new HttpRequestException(json[..Math.Min(json.Length, 200)], null, response.StatusCode);
        }
        JsonNode? cand = JsonNode.Parse(json)?["candidates"]?[0];
        string text = string.Concat((cand?["content"]?["parts"] as JsonArray ?? new JsonArray()).Select(p => p?["text"]?.ToString() ?? ""));
        var sources = new List<(string title, string url)>();
        foreach (JsonNode? ch in cand?["groundingMetadata"]?["groundingChunks"] as JsonArray ?? new JsonArray())
            AddSource(sources, ch?["web"]?["title"]?.ToString(), ch?["web"]?["uri"]?.ToString());
        var (voice, report) = SplitResearch(text);
        return new ResearchResult(voice, report, sources, model + " + Google");
    }

    /// <summary>«ГОЛОС: … ОТЧЁТ: …» → (что сказать, markdown отчёта).</summary>
    private static (string voice, string report) SplitResearch(string text)
    {
        text = text.Trim();
        int r = text.IndexOf("ОТЧЁТ:", StringComparison.OrdinalIgnoreCase);
        if (r < 0) r = text.IndexOf("ОТЧЕТ:", StringComparison.OrdinalIgnoreCase);
        string head = r >= 0 ? text[..r] : "";
        string report = r >= 0 ? text[(r + 6)..].Trim() : text;
        int g = head.IndexOf("ГОЛОС:", StringComparison.OrdinalIgnoreCase);
        string voice = (g >= 0 ? head[(g + 6)..] : head).Trim();
        voice = Regex.Replace(voice, @"[*_#`>\[\]]", "").Trim();
        if (voice.Length == 0)
        {
            // модель не соблюла формат — озвучим первые пару предложений
            string plain = Regex.Replace(report, @"[*_#`>|\[\]]", " ");
            voice = string.Join(" ", Regex.Split(plain, @"(?<=[.!?])\s+").Where(s => s.Trim().Length > 20).Take(2)).Trim();
        }
        return (voice, report);
    }

    // ---------- отчёт ----------

    /// <summary>Отчёт — HTML в «Документы\Капсула\Исследования», открывается в браузере.</summary>
    private static string SaveReport(string question, ResearchResult r)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Капсула", "Исследования");
        Directory.CreateDirectory(folder);
        string name = Regex.Replace(question, @"[^\w\s-]", "").Trim();
        if (name.Length > 60) name = name[..60];
        string file = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd HH-mm} {name}.html");
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"ru\"><head><meta charset=\"utf-8\"><title>")
            .Append(WebUtility.HtmlEncode(question)).Append("</title><style>")
            .Append("body{font:16px/1.55 'Segoe UI',sans-serif;max-width:880px;margin:40px auto;padding:0 20px;background:#0f1115;color:#e6e6e6}")
            .Append("a{color:#8bb8ff}h1,h2,h3{color:#fff;line-height:1.25}table{border-collapse:collapse;width:100%;margin:12px 0}")
            .Append("th,td{border:1px solid #333;padding:6px 10px;text-align:left;vertical-align:top}th{background:#1b1f27}")
            .Append(".meta{color:#8c8c97;font-size:13px}.voice{background:#1b1f27;border-left:3px solid #8b7cff;padding:10px 14px;border-radius:6px}")
            .Append("</style></head><body>")
            .Append("<p class=\"meta\">Капсулка · исследование · ").Append(DateTime.Now.ToString("dd.MM.yyyy HH:mm"))
            .Append(" · ").Append(WebUtility.HtmlEncode(r.By)).Append("</p>")
            .Append("<p class=\"meta\">Вопрос: ").Append(WebUtility.HtmlEncode(question)).Append("</p>");
        if (r.Voice.Length > 0) html.Append("<p class=\"voice\">").Append(WebUtility.HtmlEncode(r.Voice)).Append("</p>");
        html.Append(MarkdownToHtml(r.Report));
        if (r.Sources.Count > 0)
        {
            html.Append("<h2>Источники</h2><ol>");
            foreach (var (title, url) in r.Sources)
                html.Append("<li><a href=\"").Append(WebUtility.HtmlEncode(url)).Append("\">")
                    .Append(WebUtility.HtmlEncode(title)).Append("</a></li>");
            html.Append("</ol>");
        }
        html.Append("</body></html>");
        File.WriteAllText(file, html.ToString(), Encoding.UTF8);
        return file;
    }

    /// <summary>Простой markdown → HTML: заголовки, списки, таблицы, ссылки, жирный, код.</summary>
    private static string MarkdownToHtml(string md)
    {
        var sb = new StringBuilder();
        string? list = null;
        bool table = false;
        void CloseBlocks()
        {
            if (list != null) { sb.Append("</").Append(list).Append('>'); list = null; }
            if (table) { sb.Append("</table>"); table = false; }
        }
        string Inline(string s)
        {
            s = WebUtility.HtmlEncode(s);
            s = Regex.Replace(s, @"\[([^\]]+)\]\((https?://[^)\s]+)\)", "<a href=\"$2\">$1</a>");
            s = Regex.Replace(s, @"(?<![""=>])(https?://[^\s<)]+)", "<a href=\"$1\">$1</a>");
            s = Regex.Replace(s, @"\*\*(.+?)\*\*", "<b>$1</b>");
            s = Regex.Replace(s, @"`([^`]+)`", "<code>$1</code>");
            return s;
        }
        foreach (string raw in md.Replace("\r", "").Split('\n'))
        {
            string line = raw.TrimEnd();
            string t = line.Trim();
            if (t.StartsWith('|'))
            {
                if (Regex.IsMatch(t, @"^\|[\s:|-]+\|$")) continue; // разделитель шапки
                if (list != null) { sb.Append("</").Append(list).Append('>'); list = null; }
                bool head = !table;
                if (!table) { sb.Append("<table>"); table = true; }
                string tag = head ? "th" : "td";
                sb.Append("<tr>");
                foreach (string cell in t.Trim('|').Split('|')) sb.Append('<').Append(tag).Append('>').Append(Inline(cell.Trim())).Append("</").Append(tag).Append('>');
                sb.Append("</tr>");
                continue;
            }
            Match h = Regex.Match(t, @"^(#{1,4})\s+(.*)$");
            Match ul = Regex.Match(t, @"^[-*•]\s+(.*)$");
            Match ol = Regex.Match(t, @"^\d+[.)]\s+(.*)$");
            if (h.Success)
            {
                CloseBlocks();
                int level = Math.Min(h.Groups[1].Length + 0, 4);
                sb.Append("<h").Append(level).Append('>').Append(Inline(h.Groups[2].Value)).Append("</h").Append(level).Append('>');
            }
            else if (ul.Success || ol.Success)
            {
                string want = ul.Success ? "ul" : "ol";
                if (table) { sb.Append("</table>"); table = false; }
                if (list != want)
                {
                    if (list != null) sb.Append("</").Append(list).Append('>');
                    sb.Append('<').Append(want).Append('>');
                    list = want;
                }
                sb.Append("<li>").Append(Inline((ul.Success ? ul : ol).Groups[1].Value)).Append("</li>");
            }
            else if (t.Length == 0) CloseBlocks();
            else
            {
                CloseBlocks();
                sb.Append("<p>").Append(Inline(t)).Append("</p>");
            }
        }
        CloseBlocks();
        return sb.ToString();
    }
}
