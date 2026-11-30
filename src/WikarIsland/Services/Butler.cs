using System;
using System.Collections.Generic;
using System.Linq;

namespace WikarIsland.Services;

/// <summary>
/// Манеры английского дворецкого: короткие ответы на одно имя («Капсулка» → «Слушаю, сэр») и список фраз,
/// которые озвучиваются заранее и лежат в кэше — чтобы звучать мгновенно. «Сэр» заменяется на выбранное обращение.
/// </summary>
public static class Butler
{
    public static readonly string[] WakeReplies =
    {
        "Слушаю, сэр.", "Да, сэр?", "Я здесь, сэр.", "Чем могу помочь, сэр?", "К вашим услугам, сэр.", "Слушаю вас.",
    };

    private static int _last = -1;

    public static string WakeReply()
    {
        int i;
        do i = Random.Shared.Next(WakeReplies.Length);
        while (i == _last && WakeReplies.Length > 1);
        _last = i;
        return WakeReplies[i];
    }

    /// <summary>Что озвучить заранее: ответы на имя, подтверждения команд и прощание.</summary>
    public static IEnumerable<string> CachedPhrases =>
        WakeReplies.Concat(AssistantService.AckPhrases).Append("Всегда к вашим услугам, сэр.")
        .Append("Извольте, сэр. О чём поговорим?").Append("Как скажете, сэр. Снова кратко.");
}
