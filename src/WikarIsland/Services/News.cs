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
/// Только по запросу («расскажи новости», «что нового про ИИ за неделю») — инструмент news. Без темы — «мои темы» из настроек.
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

    /// <summary>Инструмент news: заголовки для пересказа — пересказывает сам вызвавший мозг. Без темы — по «моим темам» из настроек.</summary>
    private static async Task<string> NewsToolAsync(JsonObject args)
    {
        string topic = args["topic"]?.ToString().Trim() ?? "";
        string period = args["period"]?.ToString() ?? "day";
        try
        {
            string[] mine = App.Settings.NewsTopics.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var text = new StringBuilder();
            if (topic.Length == 0 && mine.Length > 0)
            {
                foreach (string t in mine.Take(5))
                {
                    List<Headline> h = await FetchHeadlinesAsync(t, period, max: 8);
                    if (h.Count > 0) text.Append($"Тема «{t}»:\n").Append(HeadlineText(h)).Append("\n\n");
                }
            }
            else
            {
                List<Headline> list = await FetchHeadlinesAsync(topic, period);
                if (list.Count > 0) text.Append(HeadlineText(list));
            }
            if (text.Length == 0) return $"Новостей {(topic.Length > 0 ? "про «" + topic + "» " : "")}{PeriodName(period)} не нашлось.";
            return $"Заголовки Google Новостей {(topic.Length > 0 ? "про «" + topic + "» " : "")}{PeriodName(period)} (свежие сверху):\n" +
                   text.ToString().TrimEnd() +
                   "\n\nПерескажи пользователю кратко своими словами: 4–6 главных тем, похожие заголовки объедини, " +
                   "без ссылок и без перечисления источников. Если просили подробнее — расскажи больше.";
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            return "Не удалось получить новости: " + ex.Message;
        }
    }
}
