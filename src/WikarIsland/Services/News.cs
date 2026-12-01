using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace WikarIsland.Services;

/// <summary>
/// Сводка новостей: заголовки из Google Новостей (RSS, бесплатно) по теме и за период — пересказывает сам «мозг».
/// По запросу («что нового про ИИ за неделю») — инструмент news; утром — WatchService сам вызывает NewsBriefAsync.
/// </summary>
public sealed partial class AssistantService
{
    private static readonly HttpClient NewsHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    private sealed record Headline(string Title, string Source, DateTime Published);

    /// <summary>Заголовки за период: day / week / month. Тема пустая — главные новости.</summary>
    private static async Task<List<Headline>> FetchHeadlinesAsync(string? topic, string period, int max = 25)
    {
        string when = period switch { "week" => "7d", "month" => "30d", _ => "1d" };
        TimeSpan span = period switch { "week" => TimeSpan.FromDays(7), "month" => TimeSpan.FromDays(30), _ => TimeSpan.FromDays(1) };
        string url = string.IsNullOrWhiteSpace(topic)
            ? "https://news.google.com/rss?hl=ru&gl=RU&ceid=RU:ru"
            : $"https://news.google.com/rss/search?q={Uri.EscapeDataString(topic.Trim() + " when:" + when)}&hl=ru&gl=RU&ceid=RU:ru";
        string xml = await NewsHttp.GetStringAsync(url);
        DateTime since = DateTime.Now - span;
        var list = new List<Headline>();
        foreach (XElement item in XDocument.Parse(xml).Descendants("item"))
        {
            string title = item.Element("title")?.Value.Trim() ?? "";
            string source = item.Element("source")?.Value.Trim() ?? "";
            // «Заголовок - Источник» — источник уже есть отдельно
            if (source.Length > 0 && title.EndsWith(" - " + source, StringComparison.Ordinal)) title = title[..^(source.Length + 3)];
            DateTime published = DateTime.TryParse(item.Element("pubDate")?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime d) ? d.ToLocalTime() : DateTime.Now;
            if (title.Length == 0 || published < since) continue;
            if (list.Any(h => string.Equals(h.Title, title, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(new Headline(title, source, published));
            if (list.Count >= max) break;
        }
        return list;
    }

    private static string HeadlineText(IEnumerable<Headline> list) =>
        string.Join("\n", list.Select(h => $"• {h.Title} ({h.Source}, {h.Published:dd.MM HH:mm})"));

    private static string PeriodName(string period) => period switch { "week" => "за неделю", "month" => "за месяц", _ => "за сутки" };

    /// <summary>Инструмент news: заголовки для пересказа — пересказывает сам вызвавший мозг.</summary>
    private static async Task<string> NewsToolAsync(JsonObject args)
    {
        string topic = args["topic"]?.ToString() ?? "";
        string period = args["period"]?.ToString() ?? "day";
        try
        {
            List<Headline> list = await FetchHeadlinesAsync(topic, period);
            if (list.Count == 0) return $"Новостей {(topic.Length > 0 ? "про «" + topic + "» " : "")}{PeriodName(period)} не нашлось.";
            return $"Заголовки Google Новостей {(topic.Length > 0 ? "про «" + topic + "» " : "")}{PeriodName(period)} (свежие сверху):\n" +
                   HeadlineText(list) +
                   "\n\nПерескажи пользователю кратко своими словами: 4–6 главных тем, похожие заголовки объедини, " +
                   "без ссылок и без перечисления источников. Если просили подробнее — расскажи больше.";
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return "Не удалось получить новости: " + ex.Message;
        }
    }

    /// <summary>
    /// Готовая сводка голосом (утренняя): темы через запятую или пусто — главное за сутки.
    /// Пересказывает основной мозг; без ИИ — просто пять первых заголовков.
    /// </summary>
    public static async Task<string> NewsBriefAsync(string topics, string period)
    {
        string[] list = topics.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (list.Length == 0) list = new[] { "" };
        var all = new StringBuilder();
        var firstHeadlines = new List<Headline>();
        foreach (string topic in list.Take(5))
        {
            List<Headline> h = await FetchHeadlinesAsync(topic, period, max: topic.Length == 0 ? 20 : 10);
            if (h.Count == 0) continue;
            firstHeadlines.AddRange(h.Take(3));
            all.Append(topic.Length > 0 ? $"Тема «{topic}»:\n" : "Главное:\n").Append(HeadlineText(h)).Append("\n\n");
        }
        if (all.Length == 0) return "Новостей не нашлось.";
        if (!AiConfigured)
            return string.Join(" ", firstHeadlines.Take(5).Select(h => h.Title.TrimEnd('.') + "."));

        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] = "Ты — Капсулка, голосовой помощник-дворецкий. Перескажи новости для озвучки: 5–8 коротких предложений по-русски, " +
                              "самое важное первым, похожие заголовки объедини, без ссылок, списков, markdown и названий источников. Ничего не придумывай сверх заголовков.",
            },
            new JsonObject { ["role"] = "user", ["content"] = $"Новости {PeriodName(period)}:\n\n{all}" },
        };
        JsonObject reply = await CompleteAsync(messages, tools: false);
        string text = reply["content"]?.ToString().Trim() ?? "";
        return text.Length > 0 ? text : string.Join(" ", firstHeadlines.Take(5).Select(h => h.Title.TrimEnd('.') + "."));
    }
}
