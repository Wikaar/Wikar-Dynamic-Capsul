using System.Collections.Generic;
using System.Linq;

namespace WikarIsland.Services;

/// <summary>
/// Короткие ответы на одно имя («Капсулка» → «Слушаю, сэр») и список фраз, которые озвучиваются заранее
/// и лежат в кэше — чтобы звучать мгновенно. Сами фразы — в файле личности (personality.md).
/// «Сэр» заменяется на выбранное обращение.
/// </summary>
public static class Butler
{
    public static IReadOnlyList<string> WakeReplies => Personality.WakeReplies;

    public static string WakeReply() => Personality.Pick(Personality.WakeReplies);

    /// <summary>Что озвучить заранее: ответы на имя, подтверждения, прощание и фразы режима беседы.</summary>
    public static IEnumerable<string> CachedPhrases =>
        Personality.WakeReplies.Concat(Personality.Acks).Concat(Personality.Farewells)
            .Concat(Personality.ChatOn).Concat(Personality.ChatOff).Concat(Personality.AlreadyShort).Distinct();
}
