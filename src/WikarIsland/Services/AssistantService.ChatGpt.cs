using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace WikarIsland.Services;

/// <summary>Мозг ChatGPT через вход в аккаунт (<see cref="CodexBrain"/>): вопрос, потоковый ответ голосом, запасной Groq.</summary>
public sealed partial class AssistantService
{
    /// <summary>
    /// Спросить ChatGPT. null — ChatGPT сейчас недоступен (лимит, сбой), и вопрос надо отдать запасному Groq.
    /// Быстрые команды Капсулки (громкость, музыка, таймеры…) сюда не доходят — они выполняются раньше и без ИИ.
    /// </summary>
    private async Task<AssistantReply?> AskChatGptAsync(string spoken, Action<string>? speak)
    {
        AppSettings s = App.Settings;
        _askedConfirmation = false; // инструмент Капсулки может попросить «да» — тогда микрофон ждёт ответа
        var splitter = speak != null ? new SentenceSplitter(speak) : null;
        App.LogVoice($"  → ChatGPT ({(s.CodexModel.Length > 0 ? s.CodexModel : "модель по умолчанию")}, " +
                     $"мышление: {(s.CodexEffort.Length > 0 ? s.CodexEffort : "авто")}, " +
                     $"{(s.CodexFullAccess ? "полный доступ" : "только инструменты Капсулки")})");
        var clock = Stopwatch.StartNew();
        long firstText = -1;
        Action<string>? onDelta = splitter == null ? null : piece =>
        {
            if (firstText < 0) firstText = clock.ElapsedMilliseconds;
            splitter.Push(piece);
        };

        string answer;
        try
        {
            answer = await CodexBrain.AskAsync(spoken, ChatGptInstructions, onDelta, CancellationToken.None);
        }
        catch (Exception ex)
        {
            App.LogError(new InvalidOperationException("ChatGPT не ответил", ex));
            if (splitter?.Emitted == true)
            {
                // часть ответа уже прозвучала — вторым мозгом не переспрашиваем, договариваем то, что есть
                splitter.Flush();
                return new AssistantReply("", Spoken: true);
            }
            if (ex is TaskCanceledException) return new AssistantReply("ChatGPT слишком долго думает. Попробуйте ещё раз.", Silent: true);
            _mainRestUntil = DateTime.Now.AddSeconds(60); // минуту не тратим время на заведомый отказ
            if (BackupReady)
            {
                App.LogVoice("  ChatGPT недоступен — спрашиваю запасной Groq");
                return null;
            }
            return new AssistantReply(CodexBrain.Explain(ex), Silent: true);
        }

        splitter?.Flush();
        answer = answer.Trim();
        App.LogVoice($"  ChatGPT ответил за {clock.ElapsedMilliseconds} мс (первые слова — {firstText} мс): {answer[..Math.Min(answer.Length, 300)]}");
        if (answer.Length == 0) answer = "Готово, сэр.";
        LongMemory.Turn(spoken, answer);
        return new AssistantReply(answer, ExpectReply: _askedConfirmation, Spoken: splitter?.Emitted == true);
    }

    /// <summary>
    /// Правила для ChatGPT: в начале каждой новой ветки диалога. Те же, что у остальных мозгов (характер из файла личности,
    /// правила инструментов), — инструменты Капсулки ChatGPT получает через MCP-сервер capsul.
    /// </summary>
    private static string ChatGptInstructions()
    {
        string access = App.Settings.CodexFullAccess
            ? "Кроме инструментов Капсулки, у тебя полный доступ к этому компьютеру через PowerShell — пользуйся им, только если подходящего " +
              "инструмента Капсулки нет. Ничего не удаляй, не выключай и не устанавливай без прямой просьбы. "
            : "Команды PowerShell тебе недоступны — действуй только инструментами Капсулки; если подходящего нет, скажи об этом. ";
        return SystemPrompt() + " " +
               "Инструменты Капсулки — на MCP-сервере capsul. Твой ответ будет произнесён голосом: без markdown, списков, таблиц, ссылок и кода; " +
               "не пересказывай, какие инструменты и команды вызывал, — только итог. " + access;
    }
}
