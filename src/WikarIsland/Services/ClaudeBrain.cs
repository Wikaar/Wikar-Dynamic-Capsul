using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>Расход одного ответа Claude: токены (вход без кэша, выход, чтение и запись кэша) и заголовки лимитов.</summary>
public sealed record ClaudeCallUsage(string Model, long Input, long Output, long CacheRead, long CacheWrite5m, long CacheWrite1h,
    IReadOnlyDictionary<string, string> RateLimits, int WebSearches = 0);

/// <summary>
/// Claude через родной Messages API (а не OpenAI-совместимый слой): только так работает кэш промпта
/// и можно выключить размышления, чтобы голосовой ответ не ждал. Снаружи всё выглядит как у остальных мозгов:
/// на вход — история в формате OpenAI, на выход — сообщение { content, tool_calls }.
/// </summary>
public sealed partial class AssistantService
{
    private const string ClaudeUrl = "https://api.anthropic.com/v1";

    /// <summary>После каждого ответа Claude — сколько он стоил в токенах (для счётчика расхода). Может прийти не из UI-потока.</summary>
    public static event Action<ClaudeCallUsage>? ClaudeUsage;

    /// <summary>Заголовки anthropic-ratelimit-*: остаток запросов и токенов в минуту, время сброса.</summary>
    private static Dictionary<string, string> RateLimitHeaders(HttpResponseMessage response)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers)
            if (h.Key.StartsWith("anthropic-ratelimit-", StringComparison.OrdinalIgnoreCase))
                map[h.Key["anthropic-ratelimit-".Length..].ToLowerInvariant()] = string.Join(",", h.Value);
        return map;
    }

    private static long Num(JsonNode? n) => n is JsonValue v && v.TryGetValue(out long x) ? x : 0;

    /// <summary>Объект usage из ответа (или из message_start / message_delta в потоке) — в общий счёт.</summary>
    private static void AddUsage(JsonNode? usage, ref long input, ref long output, ref long read, ref long w5, ref long w1)
    {
        if (usage == null) return;
        if (usage["input_tokens"] != null) input = Num(usage["input_tokens"]);
        if (usage["output_tokens"] != null) output = Num(usage["output_tokens"]); // в потоке — накопительно
        if (usage["cache_read_input_tokens"] != null) read = Num(usage["cache_read_input_tokens"]);
        if (usage["cache_creation"] is JsonObject cc)
        {
            w5 = Num(cc["ephemeral_5m_input_tokens"]);
            w1 = Num(cc["ephemeral_1h_input_tokens"]);
        }
        else if (usage["cache_creation_input_tokens"] != null) w5 = Num(usage["cache_creation_input_tokens"]);
    }

    private static void ReportUsage(string model, long input, long output, long read, long w5, long w1, Dictionary<string, string> limits,
        int searches = 0)
    {
        if (input + output + read + w5 + w1 + searches == 0) return;
        try
        {
            ClaudeUsage?.Invoke(new ClaudeCallUsage(model, input, output, read, w5, w1, limits, searches));
        }
        catch (Exception ex)
        {
            App.LogError(ex); // счётчик не должен ломать ответ
        }
    }

    private static bool IsClaude(Brain brain) => brain.BaseUrl.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase);

    private static async Task<JsonObject> SendClaudeAsync(Brain brain, JsonArray messages, bool tools, Action<string>? onContent)
    {
        string model = brain.Model;
        var (system, turns) = ToClaudeMessages(messages);
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = WantsDocument(messages) ? 2000 : ChatMode ? 1000 : 400,
            ["messages"] = turns,
            // думать по минимуму — голосовой ответ не ждёт; температуру новые модели Claude не принимают
            ["output_config"] = new JsonObject { ["effort"] = "low" },
        };
        // Haiku 5.5 / Sonnet 5 / Opus 5 размышления выключаются целиком, Sonnet 5.5 — только перед ответом («disabled» отвергает);
        // Opus 5.5 и Fable выключить нельзя; модели 4.x и так не думают без запроса — им ничего не шлём
        string m = model.ToLowerInvariant();
        if (m.Contains("sonnet-5-5"))
            body["thinking"] = new JsonObject { ["type"] = "between_tools" };
        else if (m.Contains("haiku-5") || m.Contains("sonnet-5") || Regex.IsMatch(m, @"opus-5(?!-5)"))
            body["thinking"] = new JsonObject { ["type"] = "disabled" };

        // личность Капсулки и список инструментов одинаковы в каждом запросе — кэшируем (чтение из кэша в 10 раз дешевле)
        if (system.Length > 0)
            body["system"] = new JsonArray(new JsonObject
            {
                ["type"] = "text", ["text"] = system,
                ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
            });
        if (tools)
        {
            JsonArray list = ToClaudeTools(Tools());
            if (list.Count > 0 && list[^1] is JsonObject last) last["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
            body["tools"] = list;
        }
        if (onContent != null) body["stream"] = true;

        using var request = new HttpRequestMessage(HttpMethod.Post, brain.BaseUrl.TrimEnd('/') + "/messages")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-api-key", brain.Key);
        request.Headers.Add("anthropic-version", "2023-06-01");

        using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        if (response.IsSuccessStatusCode && onContent != null) return await ReadClaudeStreamAsync(response, onContent, model);
        string json = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            App.LogError(new InvalidOperationException($"ИИ ({brain.Name}) ответил {(int)response.StatusCode}: {json[..Math.Min(json.Length, 500)]}"));
            throw new HttpRequestException(ClaudeError(json), null, response.StatusCode);
        }
        JsonNode? root = JsonNode.Parse(json);
        long input = 0, output = 0, read = 0, w5 = 0, w1 = 0;
        AddUsage(root?["usage"], ref input, ref output, ref read, ref w5, ref w1);
        ReportUsage(root?["model"]?.ToString() ?? model, input, output, read, w5, w1, RateLimitHeaders(response));
        return FromClaudeContent(root?["content"] as JsonArray);
    }

    /// <summary>Понятный текст ошибки Claude: «credit balance is too low…», «invalid x-api-key»…</summary>
    private static string ClaudeError(string json)
    {
        try
        {
            if (JsonNode.Parse(json)?["error"]?["message"]?.ToString() is { Length: > 0 } msg) return msg;
        }
        catch
        {
            // не JSON — отдаём как есть
        }
        return json;
    }

    /// <summary>
    /// История OpenAI → Claude: системные сообщения — в отдельное поле, вызовы инструментов — блоки tool_use,
    /// ответы инструментов — блоки tool_result в сообщении пользователя; подряд идущие реплики одной роли склеиваем.
    /// Разговор мог начаться у другого мозга, поэтому id вызовов приводим к допустимому виду.
    /// </summary>
    private static (string system, JsonArray turns) ToClaudeMessages(JsonArray messages)
    {
        var system = new StringBuilder();
        var turns = new JsonArray();
        static string Id(string? id) => Regex.Replace(id is { Length: > 0 } ? id : "call", "[^A-Za-z0-9_-]", "_");

        void Add(string role, JsonObject block)
        {
            if (turns.Count > 0 && turns[^1] is JsonObject prev && prev["role"]?.ToString() == role)
            {
                ((JsonArray)prev["content"]!).Add(block);
                return;
            }
            turns.Add(new JsonObject { ["role"] = role, ["content"] = new JsonArray(block) });
        }

        foreach (JsonNode? node in messages)
        {
            if (node is not JsonObject m) continue;
            string role = m["role"]?.ToString() ?? "";
            string text = m["content"] is JsonValue v && v.TryGetValue(out string? t) ? t : "";
            switch (role)
            {
                case "system":
                case "developer":
                    if (text.Length > 0) system.Append(system.Length > 0 ? "\n\n" : "").Append(text);
                    break;
                case "assistant":
                    if (text.Trim().Length > 0) Add("assistant", new JsonObject { ["type"] = "text", ["text"] = text });
                    if (m["tool_calls"] is JsonArray calls)
                        foreach (JsonNode? c in calls)
                        {
                            if (c is not JsonObject call) continue;
                            JsonNode? input;
                            try
                            {
                                input = JsonNode.Parse(call["function"]?["arguments"]?.ToString() is { Length: > 0 } a ? a : "{}");
                            }
                            catch
                            {
                                input = null;
                            }
                            Add("assistant", new JsonObject
                            {
                                ["type"] = "tool_use",
                                ["id"] = Id(call["id"]?.ToString()),
                                ["name"] = call["function"]?["name"]?.ToString() ?? "",
                                ["input"] = input as JsonObject ?? new JsonObject(),
                            });
                        }
                    break;
                case "tool":
                    Add("user", new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = Id(m["tool_call_id"]?.ToString()),
                        ["content"] = text.Length > 0 ? text : "ok",
                    });
                    break;
                default: // user
                    if (m["content"] is JsonArray parts) // текст с картинками
                    {
                        foreach (JsonNode? part in parts)
                        {
                            if (part?["type"]?.ToString() == "text")
                                Add("user", new JsonObject { ["type"] = "text", ["text"] = part["text"]?.ToString() ?? "" });
                            else if (part?["image_url"]?["url"]?.ToString() is { } url)
                                Add("user", ClaudeImage(url));
                        }
                    }
                    else if (text.Length > 0) Add("user", new JsonObject { ["type"] = "text", ["text"] = text });
                    break;
            }
        }
        // Claude ждёт, что разговор начинается с пользователя
        if (turns.Count == 0 || turns[0]?["role"]?.ToString() != "user")
            turns.Insert(0, new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "…" }) });
        return (system.ToString(), turns);
    }

    private static JsonObject ClaudeImage(string url)
    {
        Match data = Regex.Match(url, @"^data:([^;]+);base64,(.*)$", RegexOptions.Singleline);
        JsonObject source = data.Success
            ? new JsonObject { ["type"] = "base64", ["media_type"] = data.Groups[1].Value, ["data"] = data.Groups[2].Value }
            : new JsonObject { ["type"] = "url", ["url"] = url };
        return new JsonObject { ["type"] = "image", ["source"] = source };
    }

    /// <summary>Инструменты OpenAI ({type:function, function:{…}}) → Claude ({name, description, input_schema}).</summary>
    private static JsonArray ToClaudeTools(JsonNode? openAiTools)
    {
        var list = new JsonArray();
        if (openAiTools is not JsonArray arr) return list;
        foreach (JsonNode? t in arr)
        {
            if (t?["function"] is not JsonObject fn) continue;
            var tool = new JsonObject
            {
                ["name"] = fn["name"]?.ToString() ?? "",
                ["input_schema"] = fn["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            };
            if (fn["description"]?.ToString() is { Length: > 0 } d) tool["description"] = d;
            list.Add(tool);
        }
        return list;
    }

    /// <summary>Ответ Claude → сообщение в формате OpenAI { content, tool_calls }.</summary>
    private static JsonObject FromClaudeContent(JsonArray? blocks)
    {
        var text = new StringBuilder();
        var calls = new List<JsonNode>();
        foreach (JsonNode? b in blocks ?? new JsonArray())
        {
            switch (b?["type"]?.ToString())
            {
                case "text":
                    text.Append(b["text"]?.ToString());
                    break;
                case "tool_use":
                    calls.Add(ToolCall(b["id"]?.ToString() ?? "", b["name"]?.ToString() ?? "", b["input"]?.ToJsonString() ?? "{}"));
                    break;
            }
        }
        var message = new JsonObject { ["content"] = text.ToString() };
        if (calls.Count > 0) message["tool_calls"] = new JsonArray(calls.ToArray());
        return message;
    }

    private static JsonObject ToolCall(string id, string name, string arguments) => new()
    {
        ["id"] = id,
        ["type"] = "function",
        ["function"] = new JsonObject { ["name"] = name, ["arguments"] = arguments.Length > 0 ? arguments : "{}" },
    };

    /// <summary>Поток Claude (SSE): текст отдаём по кусочкам сразу в голос, вызовы инструментов собираем целиком.</summary>
    private static async Task<JsonObject> ReadClaudeStreamAsync(HttpResponseMessage response, Action<string> onContent, string model)
    {
        long input = 0, output = 0, read = 0, w5 = 0, w1 = 0;
        Dictionary<string, string> limits = RateLimitHeaders(response);
        var content = new StringBuilder();
        var calls = new SortedDictionary<int, (string id, string name, StringBuilder args)>();
        using var reader = new System.IO.StreamReader(await response.Content.ReadAsStreamAsync());
        string? line;
        bool stop = false;
        while (!stop && (line = await reader.ReadLineAsync()) != null)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            JsonNode? ev;
            try
            {
                ev = JsonNode.Parse(line[5..].Trim());
            }
            catch
            {
                continue;
            }
            int index = ev?["index"] is JsonValue iv && iv.TryGetValue(out int ix) ? ix : 0;
            switch (ev?["type"]?.ToString())
            {
                case "message_start":
                    AddUsage(ev["message"]?["usage"], ref input, ref output, ref read, ref w5, ref w1);
                    if (ev["message"]?["model"]?.ToString() is { Length: > 0 } m) model = m;
                    break;
                case "message_delta":
                    AddUsage(ev["usage"], ref input, ref output, ref read, ref w5, ref w1);
                    break;
                case "content_block_start":
                    JsonNode? block = ev["content_block"];
                    if (block?["type"]?.ToString() != "tool_use") break;
                    string callId = block["id"]?.ToString() ?? "";
                    string callName = block["name"]?.ToString() ?? "";
                    calls[index] = (callId, callName, new StringBuilder());
                    break;
                case "content_block_delta":
                    JsonNode? delta = ev["delta"];
                    if (delta?["type"]?.ToString() == "text_delta" && delta["text"]?.ToString() is { Length: > 0 } piece)
                    {
                        content.Append(piece);
                        onContent(piece);
                    }
                    else if (delta?["type"]?.ToString() == "input_json_delta" && calls.TryGetValue(index, out var call))
                        call.args.Append(delta["partial_json"]?.ToString());
                    break;
                case "error":
                    // сервер перегружен посреди ответа и т. п. — для цепочки мозгов это обычный сбой связи
                    throw new HttpRequestException("Claude: " + (ev["error"]?["message"]?.ToString() ?? "ошибка потока"));
                case "message_stop":
                    stop = true;
                    break;
            }
        }
        ReportUsage(model, input, output, read, w5, w1, limits);
        var message = new JsonObject { ["content"] = content.ToString() };
        if (calls.Count > 0)
            message["tool_calls"] = new JsonArray(calls.Values.Select(c => (JsonNode)ToolCall(c.id, c.name, c.args.ToString())).ToArray());
        return message;
    }
}
