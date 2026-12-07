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
        var splitter = speak != null ? new SentenceSplitter(speak) : null;
        App.LogVoice($"  → ChatGPT ({(s.CodexModel.Length > 0 ? s.CodexModel : "модель по умолчанию")}, " +
                     $"мышление: {(s.CodexEffort.Length > 0 ? s.CodexEffort : "авто")}, " +
                     $"{(s.CodexFullAccess ? "полный доступ" : "только ответы")})");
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
        return new AssistantReply(answer, Spoken: splitter?.Emitted == true);
    }

    /// <summary>Правила для ChatGPT: в начале каждой новой ветки диалога. Характер — из общего файла личности.</summary>
    private static string ChatGptInstructions()
    {
        string access = App.Settings.CodexFullAccess
            ? "У тебя полный доступ к этому компьютеру через PowerShell. Если просят что-то сделать на компьютере — сделай это командами " +
              "и коротко подтверди, что получилось; если не получилось — так и скажи. Ничего не удаляй, не выключай и не устанавливай без прямой просьбы. "
            : "Ты только отвечаешь и ничего не меняешь на компьютере. Если просят действие, которое ты не можешь выполнить, " +
              "скажи, что для этого нужно включить полный доступ в настройках мозга. ";
        string rules =
            "Ты — Капсулка, голосовой ассистент на Windows-компьютере пользователя. " +
            Personality.Character + " " + Personality.Liveliness + " " +
            (ChatMode ? Personality.ChatRule : Personality.ShortRule) + " " +
            "Твой ответ будет произнесён голосом: без markdown, списков, таблиц, ссылок, кода, кавычек и эмодзи; " +
            "числа и единицы пиши так, как их произносят. Не пересказывай, какие команды выполнял, — только итог. " +
            "Речь пользователя распознаётся автоматически и может быть искажена — угадывай смысл. " +
            access;
        return (UserAddress.Apply(rules) + " " + UserAddress.PromptRule()).Trim();
    }
}
