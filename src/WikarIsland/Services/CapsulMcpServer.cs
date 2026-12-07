using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;

namespace WikarIsland.Services;

/// <summary>
/// Инструменты Капсулки для ChatGPT: маленький MCP-сервер (Model Context Protocol, транспорт Streamable HTTP)
/// только на 127.0.0.1 и только с секретным токеном. Codex подключается к нему (config.toml в своей папке)
/// и видит те же инструменты, что Groq, Claude и Gemini Live: монитор цен, расписание, музыку, радио, окна…
/// Вызов инструмента выполняется в потоке интерфейса — так же, как у Gemini Live.
/// </summary>
public static class CapsulMcpServer
{
    public const string Name = "capsul";

    /// <summary>Имя переменной окружения с токеном — её Codex читает и шлёт в Authorization.</summary>
    public const string TokenVariable = "CAPSUL_MCP_TOKEN";

    private static TcpListener? _listener;

    public static int Port { get; private set; }

    /// <summary>Секрет на один запуск Капсулки: без него сервер отвечает 401.</summary>
    public static string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string Url => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>Подсказка для ChatGPT ко всему набору (Codex читает первые ~512 символов особенно внимательно).</summary>
    private const string Instructions =
        "Инструменты Капсулки — голосового ассистента на этом компьютере. Для любых действий на компьютере сначала ищи подходящий инструмент здесь " +
        "(музыка — только play_music, радио — radio, YouTube — youtube, слежение за ценами и релизами — monitor, задания по расписанию — schedule, " +
        "окна и программы — open_app, list_windows, app_click, app_type, close_app), и только если такого нет — выполняй команды сам. " +
        "Ответ инструмента пересказывай честно: если он вернул «НЕ получилось» — так и скажи. " +
        "Если инструмент просит подтверждение — спроси пользователя и только после «да» вызови confirm_pending.";

    /// <summary>Запустить сервер (один раз за жизнь программы), порт выбирается свободный.</summary>
    public static void EnsureStarted()
    {
        if (_listener != null) return;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _ = Task.Run(() => AcceptLoop(listener));
    }

    private static async Task AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                App.LogError(new InvalidOperationException("MCP-сервер Капсулки: соединение не принято", ex));
                continue;
            }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    // ---------- HTTP ----------

    private static async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                // одно соединение — сколько угодно запросов подряд (keep-alive)
                while (await ReadRequestAsync(stream) is { } request)
                {
                    (int status, string? body, Dictionary<string, string>? headers) = await HandleAsync(request);
                    await WriteResponseAsync(stream, status, body, headers);
                    if (request.Headers.TryGetValue("connection", out string? c) && c.Equals("close", StringComparison.OrdinalIgnoreCase)) break;
                }
            }
            catch (IOException)
            {
                // Codex закрыл соединение
            }
            catch (Exception ex)
            {
                App.LogError(new InvalidOperationException("MCP-сервер Капсулки: сбой запроса", ex));
            }
        }
    }

    private sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

    private static async Task<HttpRequest?> ReadRequestAsync(Stream stream)
    {
        string? requestLine = await ReadLineAsync(stream);
        while (requestLine is { Length: 0 }) requestLine = await ReadLineAsync(stream);
        if (requestLine == null) return null;
        string[] parts = requestLine.Split(' ');
        if (parts.Length < 2) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await ReadLineAsync(stream) is { Length: > 0 } line)
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        byte[] body;
        if (headers.TryGetValue("transfer-encoding", out string? te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var all = new MemoryStream();
            while (true)
            {
                string size = (await ReadLineAsync(stream) ?? "0").Split(';')[0].Trim();
                int n = Convert.ToInt32(size.Length == 0 ? "0" : size, 16);
                if (n == 0)
                {
                    while (await ReadLineAsync(stream) is { Length: > 0 }) { } // хвостовые заголовки
                    break;
                }
                all.Write(await ReadExactAsync(stream, n));
                await ReadLineAsync(stream); // \r\n после куска
            }
            body = all.ToArray();
        }
        else
        {
            int length = headers.TryGetValue("content-length", out string? cl) && int.TryParse(cl, out int v) ? v : 0;
            body = length > 0 ? await ReadExactAsync(stream, length) : Array.Empty<byte>();
        }
        return new HttpRequest(parts[0].ToUpperInvariant(), parts[1], headers, body);
    }

    private static async Task<string?> ReadLineAsync(Stream stream)
    {
        var bytes = new List<byte>(128);
        var one = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(one);
            if (read == 0) return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            if (one[0] == '\n')
            {
                if (bytes.Count > 0 && bytes[^1] == '\r') bytes.RemoveAt(bytes.Count - 1);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(one[0]);
            if (bytes.Count > 16 * 1024) throw new IOException("слишком длинная строка заголовка");
        }
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count)
    {
        if (count > 8 * 1024 * 1024) throw new IOException("слишком большой запрос");
        var buffer = new byte[count];
        int done = 0;
        while (done < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(done, count - done));
            if (read == 0) throw new IOException("соединение оборвалось");
            done += read;
        }
        return buffer;
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string? body, Dictionary<string, string>? headers)
    {
        byte[] content = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(status switch
        {
            200 => "OK", 202 => "Accepted", 401 => "Unauthorized", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Bad Request",
        }).Append("\r\n");
        if (body != null) head.Append("Content-Type: application/json; charset=utf-8\r\n");
        head.Append("Content-Length: ").Append(content.Length).Append("\r\n");
        if (headers != null)
            foreach ((string k, string v) in headers) head.Append(k).Append(": ").Append(v).Append("\r\n");
        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        if (content.Length > 0) await stream.WriteAsync(content);
        await stream.FlushAsync();
    }

    // ---------- MCP ----------

    private static async Task<(int status, string? body, Dictionary<string, string>? headers)> HandleAsync(HttpRequest request)
    {
        if (!request.Path.StartsWith("/mcp", StringComparison.Ordinal)) return (404, null, null);
        if (!request.Headers.TryGetValue("authorization", out string? auth) || auth != "Bearer " + Token) return (401, null, null);
        if (request.Method == "DELETE") return (200, null, null); // конец сессии
        if (request.Method != "POST") return (405, null, new Dictionary<string, string> { ["Allow"] = "POST, DELETE" });

        JsonNode? payload;
        try
        {
            payload = JsonNode.Parse(request.Body);
        }
        catch
        {
            return (400, Error(null, -32700, "не JSON").ToJsonString(), null);
        }

        var extra = new Dictionary<string, string>();
        if (payload is JsonArray batch)
        {
            var answers = new JsonArray();
            foreach (JsonNode? item in batch)
                if (item is JsonObject m && await DispatchAsync(m, extra) is { } answer) answers.Add(answer);
            return answers.Count == 0 ? (202, null, extra) : (200, answers.ToJsonString(), extra);
        }
        if (payload is not JsonObject message) return (400, Error(null, -32600, "неверный запрос").ToJsonString(), null);
        JsonObject? reply = await DispatchAsync(message, extra);
        return reply == null ? (202, null, extra) : (200, reply.ToJsonString(), extra);
    }

    /// <summary>Ответ на одно сообщение JSON-RPC; null — это было уведомление, отвечать не нужно.</summary>
    private static async Task<JsonObject?> DispatchAsync(JsonObject message, Dictionary<string, string> headers)
    {
        string method = message["method"]?.ToString() ?? "";
        JsonNode? id = message["id"]?.DeepClone();
        if (id == null) return null; // notifications/initialized и прочие уведомления
        var @params = message["params"] as JsonObject ?? new JsonObject();

        switch (method)
        {
            case "initialize":
                headers["Mcp-Session-Id"] = Guid.NewGuid().ToString("N");
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = @params["protocolVersion"]?.ToString() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = Name, ["title"] = "Капсулка", ["version"] = "1.0.0" },
                    ["instructions"] = Instructions,
                });
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
                return Result(id, new JsonObject { ["tools"] = ToolList() });
            case "tools/call":
                string name = @params["name"]?.ToString() ?? "";
                var args = @params["arguments"] as JsonObject ?? new JsonObject();
                string text;
                bool failed = false;
                try
                {
                    text = await await Application.Current.Dispatcher.InvokeAsync(
                        () => App.Assistant.RunLiveToolAsync(name, (JsonObject)args.DeepClone()));
                }
                catch (Exception ex)
                {
                    App.LogError(ex);
                    text = "Ошибка: " + ex.Message;
                    failed = true;
                }
                return Result(id, new JsonObject
                {
                    ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
                    ["isError"] = failed,
                });
            default:
                return Error(id, -32601, "нет такого метода: " + method);
        }
    }

    /// <summary>Инструменты Капсулки в формате MCP — из тех же описаний, что получают Groq и Gemini Live.</summary>
    private static JsonArray ToolList()
    {
        var tools = new JsonArray();
        foreach (JsonNode? tool in AssistantService.ToolDeclarations())
        {
            if (tool?["function"] is not JsonObject fn) continue;
            tools.Add(new JsonObject
            {
                ["name"] = fn["name"]?.ToString(),
                ["description"] = fn["description"]?.ToString() ?? "",
                ["inputSchema"] = fn["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            });
        }
        tools.Add(new JsonObject
        {
            ["name"] = "confirm_pending",
            ["description"] = "Выполнить действие, которое ждало подтверждения (выключение, перезагрузка, очистка корзины и т. п.), — только после явного «да» пользователя.",
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        });
        return tools;
    }

    private static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string text) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = text },
    };
}
