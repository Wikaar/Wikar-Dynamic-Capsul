using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>Модель ChatGPT, доступная аккаунту: «gpt-6.1-sol» и уровни мышления, которые она понимает.</summary>
public sealed record CodexModel(string Id, string Name, IReadOnlyList<string> Efforts, string DefaultEffort, bool IsDefault);

/// <summary>
/// Мозг ChatGPT через вход в аккаунт — как в JARVIS PRO: официальный Codex от OpenAI запускается в фоне
/// (<c>codex app-server</c>), Капсулка говорит с ним строками JSON-RPC через stdin/stdout.
/// Вход — через браузер на сайте OpenAI; пароль и токен Капсулка не видит, их хранит сам Codex
/// в своей папке (<see cref="CodexHome"/>), отдельно от Codex, если он у вас установлен.
/// Лимиты тратятся из подписки ChatGPT, ключ API не нужен.
/// Codex скачивается с GitHub (openai/codex) по кнопке, при первом входе, — полным пакетом, как в JARVIS PRO:
/// сама программа (bin), её помощники (codex-resources) и поиск по файлам (codex-path). Установленный Codex тоже подходит.
/// </summary>
public static class CodexBrain
{
    private const string DownloadUrl = "https://github.com/openai/codex/releases/latest/download/codex-package-x86_64-pc-windows-msvc.tar.gz";

    /// <summary>Папка Codex для Капсулки: вход, настройки и история диалогов — отдельно от вашего Codex.</summary>
    public static string CodexHome => Path.Combine(AppSettings.DataDir, "codex-home");

    /// <summary>Пакет Codex, скачанный Капсулкой: bin\codex.exe, codex-resources, codex-path.</summary>
    private static string PackageDir => Path.Combine(AppSettings.DataDir, "codex-package");

    private static string OwnExe => Path.Combine(PackageDir, "bin", "codex.exe");

    /// <summary>Последние строки, которые Codex написал в stderr, — чтобы показать, почему он закрылся.</summary>
    private static readonly Queue<string> ErrorTail = new();

    private static readonly object WriteLock = new();
    private static readonly SemaphoreSlim StartLock = new(1, 1);
    private static readonly SemaphoreSlim TurnLock = new(1, 1);
    private static readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> Pending = new();
    private static Process? _process;
    private static long _nextId;

    private static string? _threadId;
    private static string _threadKey = "";
    private static DateTime _lastTurn;

    /// <summary>Уведомления Codex (method, params) — их разбирают ожидающие ход и вход.</summary>
    private static event Action<string, JsonObject>? Notified;

    /// <summary>Где лежит Codex: свой (скачанный Капсулкой) или установленный приложением OpenAI. null — нет.</summary>
    public static string? ExePath
    {
        get
        {
            if (File.Exists(OwnExe)) return OwnExe;
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "OpenAI", "Codex", "bin", "codex.exe");
            return File.Exists(installed) ? installed : null;
        }
    }

    public static bool Installed => ExePath != null;

    /// <summary>Вход выполнен (запоминается в настройках, чтобы не будить Codex при каждом запуске Капсулки).</summary>
    public static bool SignedIn => App.Settings.CodexSignedIn && Installed;

    // ---------- установка ----------

    /// <summary>Скачать пакет Codex с GitHub (около 150 МБ). Прогресс — проценты.</summary>
    public static async Task InstallAsync(IProgress<int>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(AppSettings.DataDir);
        string archive = Path.Combine(AppSettings.DataDir, "codex-download.tar.gz");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) })
        using (HttpResponseMessage response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token))
        {
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? 0;
            await using Stream source = await response.Content.ReadAsStreamAsync(token);
            await using (var file = File.Create(archive))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read, last = -1;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;
                    int percent = total > 0 ? (int)(done * 100 / total) : -1;
                    if (percent != last) progress?.Report(last = percent);
                }
            }
        }

        // распаковка рядом, потом подмена: старый пакет не ломается, если распаковка не удалась
        string fresh = PackageDir + ".new";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
        Directory.CreateDirectory(fresh);
        await Task.Run(() =>
        {
            using FileStream file = File.OpenRead(archive);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, fresh, overwriteFiles: true);
        }, token);
        // в архиве пакет может лежать во вложенной папке — ищем, где codex-package.json
        string root = Directory.GetFiles(fresh, "codex-package.json", SearchOption.AllDirectories)
                          .Select(Path.GetDirectoryName).FirstOrDefault() ?? fresh;
        if (!File.Exists(Path.Combine(root!, "bin", "codex.exe"))) throw new InvalidOperationException("В пакете Codex нет bin\\codex.exe");

        Shutdown();
        if (Directory.Exists(PackageDir)) Directory.Delete(PackageDir, true);
        Directory.Move(root!, PackageDir);
        if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
        File.Delete(archive);

        // голый codex.exe из 0.28.0 / 0.50.0 больше не нужен
        string old = Path.Combine(AppSettings.DataDir, "codex");
        try
        {
            if (Directory.Exists(old)) Directory.Delete(old, true);
        }
        catch
        {
            // занят — удалится в другой раз
        }
    }

    // ---------- процесс ----------

    private static async Task EnsureStartedAsync()
    {
        if (_process is { HasExited: false }) return;
        await StartLock.WaitAsync();
        try
        {
            if (_process is { HasExited: false }) return;
            string exe = ExePath ?? throw new InvalidOperationException("Codex не установлен");
            Directory.CreateDirectory(CodexHome);
            var info = new ProcessStartInfo(exe, "app-server")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                StandardInputEncoding = new UTF8Encoding(false),
                WorkingDirectory = WorkDir,
            };
            info.Environment["CODEX_HOME"] = CodexHome;
            // инструменты Капсулки: свой MCP-сервер на 127.0.0.1, Codex находит его в config.toml своей папки
            CapsulMcpServer.EnsureStarted();
            WriteConfig();
            info.Environment[CapsulMcpServer.TokenVariable] = CapsulMcpServer.Token;
            // поиск по файлам (rg.exe) из пакета — как в JARVIS PRO
            string pathDir = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(exe)!)!, "codex-path");
            if (Directory.Exists(pathDir)) info.Environment["PATH"] = pathDir + ";" + Environment.GetEnvironmentVariable("PATH");
            lock (ErrorTail) ErrorTail.Clear();
            var process = Process.Start(info) ?? throw new InvalidOperationException("Codex не запустился");
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => OnExited(process);
            _process = process;
            _threadId = null;
            _ = Task.Run(() => ReadLoop(process));
            _ = Task.Run(() => DrainErrors(process));

            await RequestAsync("initialize", new JsonObject
            {
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "wikar_capsul",
                    ["title"] = "Wikar Dynamic Capsul",
                    ["version"] = typeof(CodexBrain).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
                },
            }, TimeSpan.FromSeconds(20));
            Send(new JsonObject { ["method"] = "initialized" });
        }
        finally
        {
            StartLock.Release();
        }
    }

    /// <summary>Остановить Codex (выход из программы).</summary>
    public static void Shutdown()
    {
        try
        {
            if (_process is { HasExited: false } p) p.Kill(true);
        }
        catch
        {
            // уже закрыт
        }
        _process = null;
    }

    /// <summary>
    /// config.toml Codex в папке Капсулки: только подключение к инструментам Капсулки. Порт меняется
    /// от запуска к запуску, поэтому файл пишется заново перед каждым стартом Codex.
    /// </summary>
    private static void WriteConfig()
    {
        string config =
            "# Пишет Капсулка перед каждым запуском Codex — правки вручную будут перезаписаны.\n" +
            $"[mcp_servers.{CapsulMcpServer.Name}]\n" +
            $"url = \"{CapsulMcpServer.Url}\"\n" +
            $"bearer_token_env_var = \"{CapsulMcpServer.TokenVariable}\"\n" +
            "startup_timeout_sec = 20\n" +
            "tool_timeout_sec = 180\n" +
            // свои инструменты не переспрашиваем: опасное (выключение, корзина) Капсулка и так подтверждает голосом
            "default_tools_approval_mode = \"approve\"\n";
        File.WriteAllText(Path.Combine(CodexHome, "config.toml"), config, new UTF8Encoding(false));
    }

    private static string WorkDir => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static void OnExited(Process process)
    {
        if (!ReferenceEquals(_process, process)) return;
        _process = null;
        _threadId = null;
        Thread.Sleep(200); // дать дочитать stderr: там причина
        string reason = ExitReason(process);
        App.LogError(new IOException("Codex закрылся: " + reason + "\n" + string.Join("\n", SnapshotErrors())));
        foreach (long id in Pending.Keys.ToList())
            if (Pending.TryRemove(id, out var waiter)) waiter.TrySetException(new IOException("Codex закрылся: " + reason));
    }

    private static string[] SnapshotErrors()
    {
        lock (ErrorTail) return ErrorTail.ToArray();
    }

    /// <summary>Код выхода и последняя содержательная строка stderr — то, что видно человеку в настройках.</summary>
    private static string ExitReason(Process process)
    {
        string code;
        try
        {
            code = $"код {process.ExitCode}";
        }
        catch
        {
            code = "код неизвестен";
        }
        string? last = SnapshotErrors().LastOrDefault(l => l.Trim().Length > 0);
        if (last == null) return code;
        last = last.Trim();
        return code + ", " + (last.Length > 200 ? last[..200] : last);
    }

    private static async Task ReadLoop(Process process)
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch
                {
                    continue; // не JSON — служебный вывод
                }
                if (message == null) continue;
                Dispatch(message);
            }
        }
        catch (Exception ex)
        {
            App.LogError(new InvalidOperationException("Codex: чтение ответа оборвалось", ex));
        }
    }

    private static async Task DrainErrors(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                lock (ErrorTail)
                {
                    ErrorTail.Enqueue(line);
                    while (ErrorTail.Count > 30) ErrorTail.Dequeue();
                }
                if (line.Contains("ERROR", StringComparison.Ordinal)) App.LogVoice("  Codex: " + line[..Math.Min(line.Length, 300)]);
            }
        }
        catch
        {
            // процесс закрылся
        }
    }

    private static void Dispatch(JsonObject message)
    {
        string? method = message["method"]?.ToString();
        JsonNode? idNode = message["id"];

        // ответ на наш запрос
        if (method == null && idNode != null && long.TryParse(idNode.ToString(), out long id))
        {
            if (!Pending.TryRemove(id, out var waiter)) return;
            if (message["error"] is JsonObject error)
                waiter.TrySetException(new CodexException(error["message"]?.ToString() ?? "ошибка Codex"));
            else waiter.TrySetResult(message["result"]);
            return;
        }
        if (method == null) return;
        var @params = message["params"] as JsonObject ?? new JsonObject();

        // запрос от Codex: разрешение на команду или правку файла
        if (idNode != null)
        {
            AnswerServerRequest(method, idNode.DeepClone(), @params);
            return;
        }
        Notified?.Invoke(method, @params);
    }

    /// <summary>
    /// Codex спрашивает разрешения. С полным доступом такие вопросы не приходят вовсе; в режиме «только инструменты Капсулки»
    /// любая команда, меняющая что-то на компьютере, отклоняется.
    /// </summary>
    private static void AnswerServerRequest(string method, JsonNode id, JsonObject @params)
    {
        // свои инструменты Капсулки (MCP-сервер capsul) разрешаем всегда — опасное они подтверждают сами
        bool ours = @params.ToJsonString().Contains("\"" + CapsulMcpServer.Name + "\"", StringComparison.Ordinal);
        if (method.Contains("elicitation", StringComparison.OrdinalIgnoreCase))
        {
            App.LogVoice($"  Codex спрашивает про инструмент Капсулки → {(ours ? "разрешаю" : "отказываю")}");
            Send(new JsonObject { ["id"] = id, ["result"] = ours
                ? new JsonObject { ["action"] = "accept", ["content"] = new JsonObject() }
                : new JsonObject { ["action"] = "decline" } });
            return;
        }
        bool approval = method.EndsWith("requestApproval", StringComparison.Ordinal);
        string decision = approval && (ours || App.Settings.CodexFullAccess) ? "accept" : "decline";
        if (approval)
        {
            string what = @params["command"]?.ToString() ?? @params["reason"]?.ToString() ?? method;
            App.LogVoice($"  Codex просит разрешение ({what[..Math.Min(what.Length, 160)]}) → {decision}");
            Send(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["decision"] = decision } });
            return;
        }
        Send(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Капсулка это не поддерживает" } });
    }

    private static void Send(JsonObject message)
    {
        Process process = _process ?? throw new IOException("Codex не запущен");
        string line = message.ToJsonString();
        lock (WriteLock)
        {
            process.StandardInput.Write(line);
            process.StandardInput.Write('\n');
            process.StandardInput.Flush();
        }
    }

    private static async Task<JsonNode?> RequestAsync(string method, JsonObject? @params, TimeSpan timeout, CancellationToken token = default)
    {
        long id = Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = waiter;
        var message = new JsonObject { ["id"] = id, ["method"] = method };
        if (@params != null) message["params"] = @params;
        try
        {
            Send(message);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeout);
            using (cts.Token.Register(() => waiter.TrySetCanceled()))
                return await waiter.Task;
        }
        finally
        {
            Pending.TryRemove(id, out _);
        }
    }

    // ---------- аккаунт ----------

    /// <summary>Кто вошёл: почта и тариф (plus, pro, free…). null — никто.</summary>
    public static async Task<(string email, string plan)?> AccountAsync()
    {
        await EnsureStartedAsync();
        JsonNode? result = await RequestAsync("account/read", new JsonObject { ["refreshToken"] = false }, TimeSpan.FromSeconds(20));
        if (result?["account"] is not JsonObject account) return null;
        return (account["email"]?.ToString() ?? "", account["planType"]?.ToString() ?? "");
    }

    /// <summary>
    /// Вход через ChatGPT: Codex открывает у себя приём ответа, мы открываем страницу входа OpenAI в браузере
    /// и ждём, пока человек войдёт (до 5 минут).
    /// </summary>
    public static async Task LoginAsync(CancellationToken token)
    {
        await EnsureStartedAsync();
        var done = new TaskCompletionSource<(bool ok, string? error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? loginId = null;
        void OnNotice(string method, JsonObject p)
        {
            if (method != "account/login/completed") return;
            string? id = p["loginId"]?.ToString();
            if (loginId != null && id != null && id != loginId) return;
            done.TrySetResult((p["success"]?.GetValue<bool>() == true, p["error"]?.ToString()));
        }
        Notified += OnNotice;
        try
        {
            JsonNode? start = await RequestAsync("account/login/start", new JsonObject { ["type"] = "chatgpt" }, TimeSpan.FromSeconds(20), token);
            loginId = start?["loginId"]?.ToString();
            string url = start?["authUrl"]?.ToString() ?? throw new CodexException("Codex не дал ссылку для входа");
            ShellHelper.Open(url);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromMinutes(5));
            using (cts.Token.Register(() => done.TrySetCanceled()))
            {
                (bool ok, string? error) = await done.Task;
                if (!ok) throw new CodexException(string.IsNullOrWhiteSpace(error) ? "вход не завершён" : error!);
            }
            App.Settings.CodexSignedIn = true;
            App.Settings.Save();
        }
        finally
        {
            Notified -= OnNotice;
        }
    }

    public static async Task LogoutAsync()
    {
        try
        {
            await EnsureStartedAsync();
            await RequestAsync("account/logout", null, TimeSpan.FromSeconds(20));
        }
        finally
        {
            App.Settings.CodexSignedIn = false;
            App.Settings.Save();
            _threadId = null;
        }
    }

    /// <summary>Модели, доступные этому аккаунту (список зависит от тарифа).</summary>
    public static async Task<List<CodexModel>> ModelsAsync()
    {
        await EnsureStartedAsync();
        JsonNode? result = await RequestAsync("model/list", new JsonObject { ["limit"] = 50 }, TimeSpan.FromSeconds(30));
        var list = new List<CodexModel>();
        if (result?["data"] is not JsonArray data) return list;
        foreach (JsonNode? node in data)
        {
            if (node is not JsonObject m || m["hidden"]?.GetValue<bool>() == true) continue;
            string id = m["model"]?.ToString() ?? m["id"]?.ToString() ?? "";
            if (id.Length == 0) continue;
            var efforts = (m["supportedReasoningEfforts"] as JsonArray ?? new JsonArray())
                .Select(e => e?["reasoningEffort"]?.ToString() ?? e?.ToString() ?? "")
                .Where(e => e.Length > 0).ToList();
            list.Add(new CodexModel(id, m["displayName"]?.ToString() ?? id, efforts,
                m["defaultReasoningEffort"]?.ToString() ?? "", m["isDefault"]?.GetValue<bool>() == true));
        }
        return list;
    }

    // ---------- вопрос ----------

    /// <summary>
    /// Задать вопрос. Текст ответа идёт в <paramref name="onDelta"/> кусками, как пишет модель, — голос начинает сразу.
    /// Диалог продолжается в той же ветке, пока разговор не прервался на 5 минут или не сменили модель или доступ.
    /// </summary>
    public static async Task<string> AskAsync(string text, Func<string> instructions, Action<string>? onDelta, CancellationToken token)
    {
        await TurnLock.WaitAsync(token);
        try
        {
            await EnsureStartedAsync();
            AppSettings s = App.Settings;
            string key = $"{s.CodexModel}|{s.CodexFullAccess}";
            bool fresh = _threadId == null || key != _threadKey || (DateTime.Now - _lastTurn).TotalMinutes > 5;
            if (fresh)
            {
                var start = new JsonObject
                {
                    ["cwd"] = WorkDir,
                    ["approvalPolicy"] = s.CodexFullAccess ? "never" : "untrusted",
                    ["sandbox"] = s.CodexFullAccess ? "danger-full-access" : "read-only",
                };
                if (s.CodexModel.Length > 0) start["model"] = s.CodexModel;
                JsonNode? started = await RequestAsync("thread/start", start, TimeSpan.FromSeconds(30), token);
                _threadId = started?["thread"]?["id"]?.ToString() ?? throw new CodexException("Codex не начал диалог");
                _threadKey = key;
            }
            _lastTurn = DateTime.Now;
            string threadId = _threadId!;

            // правила Капсулки — в начале каждой новой ветки: голос, краткость, характер
            string input = fresh ? instructions() + "\n\n---\n\n" + text : text;

            var finished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var streamed = new StringBuilder();
            var messages = new List<string>();
            string? error = null;
            void OnNotice(string method, JsonObject p)
            {
                if (p["threadId"]?.ToString() is { } t && t != threadId) return;
                switch (method)
                {
                    case "item/agentMessage/delta":
                        string piece = p["delta"]?.ToString() ?? "";
                        if (piece.Length == 0) return;
                        streamed.Append(piece);
                        onDelta?.Invoke(piece);
                        break;
                    case "item/completed" when p["item"] is JsonObject { } item && item["type"]?.ToString() == "agentMessage":
                        string full = item["text"]?.ToString() ?? "";
                        if (full.Length > 0)
                        {
                            messages.Add(full);
                            if (streamed.Length == 0) onDelta?.Invoke(full); // ответ пришёл без кусков
                            onDelta?.Invoke("\n"); // сообщение закончилось — договорить его, не дожидаясь следующего
                        }
                        streamed.Clear();
                        break;
                    case "error":
                        error = p["error"]?["message"]?.ToString() ?? p["message"]?.ToString() ?? error;
                        break;
                    case "turn/completed":
                        string status = p["turn"]?["status"]?.ToString() ?? "completed";
                        error ??= p["turn"]?["error"]?["message"]?.ToString();
                        finished.TrySetResult(status);
                        break;
                }
            }
            Notified += OnNotice;
            string? turnId = null;
            try
            {
                var turn = new JsonObject
                {
                    ["threadId"] = threadId,
                    ["input"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = input } },
                };
                if (s.CodexEffort.Length > 0) turn["effort"] = s.CodexEffort;
                JsonNode? started = await RequestAsync("turn/start", turn, TimeSpan.FromSeconds(30), token);
                turnId = started?["turn"]?["id"]?.ToString();

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromMinutes(s.CodexFullAccess ? 5 : 2));
                string? status;
                using (cts.Token.Register(() => finished.TrySetCanceled()))
                {
                    try
                    {
                        status = await finished.Task;
                    }
                    catch (TaskCanceledException)
                    {
                        // перебили или слишком долго — просим Codex остановиться, чтобы не тратить лимит
                        if (turnId != null)
                            _ = RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId }, TimeSpan.FromSeconds(10));
                        throw;
                    }
                }
                if (status == "failed") throw new CodexException(error ?? "Codex не ответил");
                string answer = string.Join(" ", messages).Trim();
                if (answer.Length == 0 && error != null) throw new CodexException(error);
                return answer;
            }
            finally
            {
                Notified -= OnNotice;
                _lastTurn = DateTime.Now;
            }
        }
        finally
        {
            TurnLock.Release();
        }
    }

    /// <summary>Сообщение для человека: что случилось с ChatGPT.</summary>
    public static string Explain(Exception ex)
    {
        string m = ex.Message;
        if (m.Contains("usage", StringComparison.OrdinalIgnoreCase) || m.Contains("limit", StringComparison.OrdinalIgnoreCase)
            || m.Contains("429", StringComparison.Ordinal))
            return "Лимит ChatGPT на сейчас исчерпан, сэр.";
        if (m.Contains("auth", StringComparison.OrdinalIgnoreCase) || m.Contains("login", StringComparison.OrdinalIgnoreCase)
            || m.Contains("401", StringComparison.Ordinal))
            return "ChatGPT просит войти заново — откройте настройки мозга.";
        if (ex is IOException or InvalidOperationException) return "Codex не запустился (" + m + "). Нажмите «Переустановить Codex» в настройках мозга.";
        return "ChatGPT не ответил: " + (m.Length > 120 ? m[..120] : m);
    }
}

public sealed class CodexException : Exception
{
    public CodexException(string message) : base(message)
    {
    }
}
