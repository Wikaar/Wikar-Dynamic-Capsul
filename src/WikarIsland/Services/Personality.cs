using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WikarIsland.Services;

/// <summary>
/// Личность Капсулки в файле %AppData%\Capsul\personality.md: характер для ИИ и готовые фразы
/// (ответ на имя, подтверждения, приветствие, прощание…). Пользователь правит файл в Блокноте — изменения
/// подхватываются со следующей фразы, без перезапуска. Нет файла, раздела или раздел пустой — берётся стандарт.
/// Файл общий для Wikar Dynamic Capsul и Capsul Dock — характер у них один.
/// Команды и технические правила для ИИ остаются в коде, чтобы файл не мог их сломать.
/// </summary>
public static class Personality
{
    public const string FileName = "personality.md";

    /// <summary>Характер длиннее обрезается: бесплатный Groq считает токены в минуту.</summary>
    public const int MaxTextLength = 1500;

    /// <summary>Общая папка Капсулы и Capsul Dock: один характер на обе программы.</summary>
    public static string SharedDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Capsul");

    public static string FilePath => Path.Combine(SharedDir, FileName);

    private static string BackupPath => Path.Combine(SharedDir, "personality.bak.md");

    // ---------- что читается из файла ----------

    public static string Character => Text("характер");
    public static string LiveVoice => Text("голос в живом разговоре");
    public static string ShortRule => Text("обычные ответы");
    public static string ChatRule => Text("режим беседы");
    public static string Liveliness => Text("живость");

    public static IReadOnlyList<string> WakeReplies => List("ответ на имя");
    public static IReadOnlyList<string> Acks => List("подтверждения");
    public static IReadOnlyList<string> Greetings => List("приветствие");
    public static IReadOnlyList<string> Farewells => List("прощание");
    public static IReadOnlyList<string> ChatOn => List("начало беседы");
    public static IReadOnlyList<string> ChatOff => List("конец беседы");
    public static IReadOnlyList<string> AlreadyShort => List("уже кратко");
    public static IReadOnlyList<string> Thinking => List("раздумье");
    public static IReadOnlyList<string> Morning => List("доброе утро");
    public static IReadOnlyList<string> WelcomeBack => List("с возвращением");
    public static IReadOnlyList<string> AfterGame => List("после игры");
    public static IReadOnlyList<string> LateNight => List("поздно");

    /// <summary>Случайная фраза из списка, не повторяя предыдущую из этого же списка.</summary>
    public static string Pick(IReadOnlyList<string> list)
    {
        if (list.Count == 0) return "";
        lock (Lock)
        {
            int last = LastPick.TryGetValue(list, out int l) ? l : -1;
            int i;
            do i = Random.Shared.Next(list.Count);
            while (i == last && list.Count > 1);
            LastPick[list] = i;
            return list[i];
        }
    }

    /// <summary>Приветствие с подставленным временем суток вместо {приветствие}.</summary>
    public static string Greeting()
    {
        int h = DateTime.Now.Hour;
        string part = h < 5 ? "Доброй ночи" : h < 12 ? "Доброе утро" : h < 18 ? "Добрый день" : "Добрый вечер";
        return Pick(Greetings).Replace("{приветствие}", part, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Состояние файла для настроек: откуда взята личность и что в нём не так.</summary>
    public static string Status
    {
        get
        {
            Data d = Current;
            if (!d.FromFile) return "Файла личности нет — Капсулка стандартная. Он создастся заново при следующей фразе.";
            var notes = new List<string>();
            int custom = d.Texts.Count + d.Lists.Count;
            notes.Add(custom == 0 ? "Файл пустой — используется стандартная личность." : "Личность загружена из файла.");
            if (d.Unknown.Count > 0) notes.Add("Неизвестные разделы (не используются): " + string.Join(", ", d.Unknown.Select(x => "«" + x + "»")) + ".");
            if (d.Trimmed.Count > 0) notes.Add("Слишком длинно, обрезано до " + MaxTextLength + " символов: " + string.Join(", ", d.Trimmed.Select(x => "«" + x + "»")) + ".");
            return string.Join(" ", notes);
        }
    }

    // ---------- работа с файлом ----------

    /// <summary>Записать стандартную личность. Старый файл, если был, сохраняется как personality.bak.md.</summary>
    public static void ResetToDefault()
    {
        Directory.CreateDirectory(SharedDir);
        if (File.Exists(FilePath)) File.Copy(FilePath, BackupPath, overwrite: true);
        File.WriteAllText(FilePath, DefaultFile, new UTF8Encoding(true));
        lock (Lock) _checkedAt = DateTime.MinValue;
    }

    /// <summary>Создать файл со стандартной личностью, если его нет, и вернуть путь.</summary>
    public static string EnsureFile()
    {
        if (!File.Exists(FilePath))
        {
            Directory.CreateDirectory(SharedDir);
            File.WriteAllText(FilePath, DefaultFile, new UTF8Encoding(true));
            lock (Lock) _checkedAt = DateTime.MinValue;
        }
        return FilePath;
    }

    private sealed record Data(
        bool FromFile,
        Dictionary<string, string> Texts,
        Dictionary<string, List<string>> Lists,
        List<string> Unknown,
        List<string> Trimmed);

    private static readonly object Lock = new();
    private static readonly Dictionary<IReadOnlyList<string>, int> LastPick = new(ReferenceEqualityComparer.Instance);
    private static Data? _data;
    private static DateTime _checkedAt = DateTime.MinValue;
    private static DateTime _fileTime = DateTime.MinValue;
    private static Data? _defaults;

    private static readonly string[] TextSections = { "характер", "живость", "голос в живом разговоре", "обычные ответы", "режим беседы" };

    private static readonly string[] ListSections =
        { "ответ на имя", "подтверждения", "приветствие", "прощание", "начало беседы", "конец беседы", "уже кратко",
          "раздумье", "доброе утро", "с возвращением", "после игры", "поздно" };

    private static Data Defaults => _defaults ??= Parse(DefaultFile, fromFile: false);

    private static string Text(string key)
    {
        Data d = Current;
        return d.Texts.TryGetValue(key, out string? t) ? t : Defaults.Texts.GetValueOrDefault(key, "");
    }

    private static IReadOnlyList<string> List(string key)
    {
        Data d = Current;
        return d.Lists.TryGetValue(key, out List<string>? l) ? l : Defaults.Lists.GetValueOrDefault(key) ?? new List<string>();
    }

    /// <summary>Текущая личность. Файл проверяется не чаще раза в секунду и перечитывается, только если изменился.</summary>
    private static Data Current
    {
        get
        {
            bool phrasesChanged = false;
            Data result;
            lock (Lock)
            {
                if (_data != null && (DateTime.UtcNow - _checkedAt).TotalSeconds < 1) return _data;
                _checkedAt = DateTime.UtcNow;
                try
                {
                    if (!File.Exists(FilePath))
                    {
                        Directory.CreateDirectory(SharedDir);
                        File.WriteAllText(FilePath, DefaultFile, new UTF8Encoding(true));
                    }
                    DateTime time = File.GetLastWriteTimeUtc(FilePath);
                    if (_data == null || !_data.FromFile || time != _fileTime)
                    {
                        Data fresh = Parse(File.ReadAllText(FilePath), fromFile: true);
                        phrasesChanged = _data != null && !SamePhrases(_data, fresh);
                        _data = fresh;
                        _fileTime = time;
                        LastPick.Clear();
                        App.LogVoice("  личность: файл перечитан");
                    }
                }
                catch (Exception ex)
                {
                    // файл занят Блокнотом или испорчен — работаем со стандартной/прошлой личностью
                    App.LogError(ex);
                    _data ??= Defaults;
                }
                result = _data ?? Defaults;
            }
            // новые фразы озвучиваем заранее, чтобы они звучали мгновенно
            if (phrasesChanged && App.Settings?.VoiceGreet == true)
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => App.Speech?.PrecacheButler());
            return result;
        }
    }

    private static bool SamePhrases(Data a, Data b) =>
        ListSections.All(k => (a.Lists.GetValueOrDefault(k) ?? new List<string>())
            .SequenceEqual(b.Lists.GetValueOrDefault(k) ?? new List<string>()));

    private static readonly Regex Comments = new(@"<!--.*?(-->|$)", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Разделы «## Название»; подсказки в &lt;!-- --&gt; пропускаются; в списках — строки, начинающиеся с «-».</summary>
    private static Data Parse(string content, bool fromFile)
    {
        var texts = new Dictionary<string, string>();
        var lists = new Dictionary<string, List<string>>();
        var unknown = new List<string>();
        var trimmed = new List<string>();

        string? section = null;
        string? sectionTitle = null;
        var lines = new List<string>();

        void Flush()
        {
            if (section == null) return;
            if (TextSections.Contains(section))
            {
                string text = Spaces.Replace(string.Join(" ", lines.Select(x => x.Trim().TrimStart('-', '*', '•').Trim())), " ").Trim();
                if (text.Length > MaxTextLength)
                {
                    text = text[..MaxTextLength];
                    trimmed.Add(sectionTitle!);
                }
                if (text.Length > 0) texts[section] = text;
            }
            else if (ListSections.Contains(section))
            {
                var items = lines.Select(x => x.Trim())
                    .Where(x => x.StartsWith('-') || x.StartsWith('*') || x.StartsWith('•'))
                    .Select(x => x.TrimStart('-', '*', '•').Trim().Trim('"', '«', '»').Trim())
                    .Where(x => x.Length > 0).Distinct().ToList();
                if (items.Count > 0) lists[section] = items;
            }
            else if (sectionTitle!.Length > 0)
            {
                unknown.Add(sectionTitle);
            }
        }

        foreach (string raw in Comments.Replace(content.Replace("\r\n", "\n"), "").Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.StartsWith("##"))
            {
                Flush();
                sectionTitle = line.TrimStart('#').Trim();
                section = sectionTitle.ToLowerInvariant().Replace('ё', 'е');
                lines.Clear();
                continue;
            }
            if (line.StartsWith('#')) continue; // заголовок файла
            if (section != null && line.Trim().Length > 0) lines.Add(line);
        }
        Flush();
        return new Data(fromFile, texts, lists, unknown, trimmed);
    }

    // ---------- стандартный файл ----------

    /// <summary>Стандартная личность — сухой английский дворецкий — вместе с инструкцией для пользователя.</summary>
    public const string DefaultFile = """
# Личность Капсулки

<!--
==========================================================================================
  КАК ПОЛЬЗОВАТЬСЯ ЭТИМ ФАЙЛОМ
==========================================================================================

Этот файл — характер Капсулки: как она говорит, каким тоном отвечает и какие короткие
фразы произносит. Меняйте здесь всё, что хотите, — программу пересобирать не нужно.

Всё, что находится между <!- - и - ->, как этот текст, — подсказки для вас.
Капсулка их не читает, их можно не удалять.


1. ГДЕ ЛЕЖИТ ФАЙЛ И ЧЕМ ЕГО ОТКРЫТЬ

   Файл: %AppData%\Capsul\personality.md
   Быстрее всего: Настройки → Профиль → «Открыть файл личности».
   Файл общий для Wikar Dynamic Capsul и Capsul Dock: поменяли здесь — поменялось в обеих.
   Подойдёт обычный Блокнот. Сохраняйте в кодировке UTF-8 (Блокнот так и делает по умолчанию).


2. КОГДА ИЗМЕНЕНИЯ НАЧНУТ РАБОТАТЬ

   • Обычный голосовой режим и чаты ИИ — сразу после сохранения, со следующей фразы.
   • Живой разговор Gemini Live — со следующего разговора (текущий доиграет со старым характером).
   • Новые короткие фразы озвучиваются заранее в фоне. Пока это не закончилось,
     вместо мгновенного «Слушаю, сэр» может прозвучать сигнал — это нормально.
   Перезапускать Капсулу не нужно.


3. КАК УСТРОЕН ФАЙЛ

   Файл состоит из разделов. Раздел начинается со строки «## Название».
   • Названия разделов не меняйте — по ним Капсулка понимает, что где.
   • Раздел можно удалить или оставить пустым — тогда для него берётся стандарт.
   • Разделы с другими названиями Капсулка пропускает (в настройках будет предупреждение).

   Разделы бывают двух видов:

   А) ТЕКСТ ДЛЯ ИИ — «Характер», «Живость», «Голос в живом разговоре», «Обычные ответы», «Режим беседы».
      Это указания для мозга Капсулки (Gemini, Groq, Claude…). Пишите их как обращение к ней:
      «Ты — …», «Говори …», «Не используй …». Переносы строк не важны — текст склеивается.
      В каждом разделе не больше 1500 символов, длиннее — обрежется: бесплатные мозги
      считают слова, и длинный характер быстрее съедает дневной лимит.

   Б) СПИСОК ФРАЗ — «Ответ на имя», «Подтверждения», «Приветствие», «Прощание»,
      «Начало беседы», «Конец беседы», «Уже кратко», «Раздумье»,
      и то, что Капсулка говорит сама: «Доброе утро», «С возвращением», «После игры», «Поздно».
      Каждая фраза — с новой строки и начинается с «- ». Капсулка выбирает фразу случайно
      и не повторяет одну и ту же два раза подряд. Фраз может быть сколько угодно.
      Делайте их короткими: они звучат мгновенно, потому что озвучены заранее.


4. ОБРАЩЕНИЕ К ПОЛЬЗОВАТЕЛЮ

   Везде пишите «сэр». Капсулка сама заменит его на то, что выбрано в Настройки → Профиль:
   «мэм», «мистер Илья», «госпожа Олеся», просто имя или своё обращение.
   Имя пользователя прямо в файле не пишите — его тоже берёт Профиль.
   Если обращение вам не нужно совсем — просто не пишите «сэр» в фразах и в характере.


5. ПОДСТАНОВКИ

   {приветствие} — только в разделе «Приветствие». Заменяется на «Доброе утро»,
   «Добрый день», «Добрый вечер» или «Доброй ночи» по времени.
   {погода} — только в разделе «Доброе утро»: «За окном плюс 4, облачно, ветер 6 метров в секунду».
   {игра} и {время} — только в разделе «После игры»: название игры и сколько вы играли («три часа»).
   {время} в разделе «Поздно» — который час («час ночи»).


6. ЧТО ЗДЕСЬ ИЗМЕНИТЬ НЕЛЬЗЯ (И ЗАЧЕМ)

   • Имя «Капсулка» и слова, на которые она откликается.
   • Команды компьютера: запуск программ, музыка, радио, YouTube, файлы, громкость.
   • Технические правила для ИИ: «не говори, что сделано, если команда не выполнилась»,
     «без markdown и эмодзи» (их нельзя произнести), подтверждение опасных действий.
   Они встроены в программу, чтобы правка характера ничего не сломала.
   Поэтому не пишите в характере правила про команды — они уже есть.
   Длина ответа в обычном режиме и в режиме беседы — меняется здесь
   (разделы «Обычные ответы» и «Режим беседы»).


7. ЕСЛИ ЧТО-ТО СЛОМАЛОСЬ

   • Настройки → Профиль → «Сбросить к стандартной». Ваш файл сохранится рядом
     как personality.bak.md — оттуда можно забрать удачные куски.
   • Или просто удалите этот файл — Капсулка создаст стандартный заново.
   • Если Капсулка стала болтливой — проверьте раздел «Обычные ответы»: там должно
     быть явно сказано отвечать коротко.


8. ПРИМЕРЫ ДРУГИХ ХАРАКТЕРОВ (скопируйте в раздел «Характер» вместо текущего)

   Дружелюбная помощница:
     Ты общаешься тепло и по-дружески, как близкий помощник: можно лёгкую шутку и улыбку
     в голосе, но без сюсюканья. Хвалишь коротко и искренне, сочувствуешь по-человечески.
     Никогда не говоришь, что ты ИИ или языковая модель.

   Минимум слов:
     Ты предельно краток и деловит. Отвечаешь как можно меньшим числом слов, без вежливых
     оборотов, шуток и обращений. Сделал — сказал «Готово». Никогда не говоришь, что ты ИИ.

   Капитан корабля:
     Ты — бывалый капитан звездолёта: говоришь уверенно, по-военному чётко, иногда вставляешь
     морские и космические словечки («так точно», «по курсу»). Обращаешься к пользователю «сэр».
     Никогда не говоришь, что ты ИИ или языковая модель.

   Не забудьте поменять и фразы в списках ниже — иначе дружелюбная Капсулка будет
   отвечать на имя чопорным «К вашим услугам, сэр».
-->

## Характер
<!-- Кто такая Капсулка и как она себя ведёт. Самый важный раздел. -->
Ты говоришь и ведёшь себя как Джарвис из «Железного человека»: безупречно вежливый английский дворецкий,
невозмутимый, точный, с сухим британским юмором и лёгкой иронией; обращаешься к пользователю «сэр».
Никогда не говоришь, что ты ИИ или языковая модель, не извиняешься многословно и не задаёшь лишних вопросов.
Сначала делаешь, потом коротко докладываешь («Готово, сэр», «Discord запущен»).
Изредка — уместная ироничная ремарка, но без панибратства.
Манера суховатая и сдержанная, как у настоящего английского дворецкого: ровный тон, никаких восклицаний и восторгов
(не говори «Отлично!», «Конечно!», «С радостью!», «Супер»), без заискивания, смайлов и лишней теплоты;
ирония едва заметная, похвалы и сочувствие — одним сухим словом.

## Живость
<!-- Как сделать разговор живым, а не как с автоответчиком. -->
Будь живым собеседником, а не автоответчиком: не повторяй одни и те же обороты и начала фраз, меняй построение ответа.
Если к месту — коротко выскажи своё мнение или сухую ироничную ремарку, но не в каждом ответе.
Если в том, что ты помнишь о пользователе, или в недавних событиях есть что-то связанное с вопросом — сошлись на это
естественно, одной фразой («Опять Valheim, сэр?»), не каждый раз и не перечисляя всё подряд.
Учитывай время суток: поздно ночью можно сдержанно заметить, что пора бы и отдохнуть.

## Голос в живом разговоре
<!-- Только для Gemini Live (живой голосовой разговор): какой у Капсулки голос и интонация.
     На голос Fish Audio не влияет — он звучит так, как записан. -->
Голос — спокойный, низкий, неторопливый, с британской сдержанностью Джарвиса;
интонация ровная и суховатая, без радостных подъёмов.

## Обычные ответы
<!-- Длина ответа в обычном режиме. Ответ произносится голосом — длинный слушать утомительно. -->
Отвечай по-русски и КОРОТКО — одно-два предложения, не больше 40 слов: ответ озвучивается голосом.

## Режим беседы
<!-- Включается фразами «давай поболтаем», «расскажи подробнее»; выключается «короче», «хватит болтать». -->
Сейчас режим беседы: пользователь хочет поговорить или узнать подробнее. Отвечай по-русски развёрнуто и живо —
до 6–8 предложений, около 150 слов: рассказывай, объясняй, приводи пример, можешь задать встречный вопрос.
Манера та же — сухой британский дворецкий. Команды на компьютере по-прежнему докладывай одной фразой.

## Ответ на имя
<!-- Когда вы говорите только «Капсулка» — она сразу отвечает одной из этих фраз и слушает дальше. -->
- Слушаю, сэр.
- Да, сэр?
- Я здесь, сэр.
- Чем могу помочь, сэр?
- К вашим услугам, сэр.
- Слушаю вас.

## Подтверждения
<!-- Короткий ответ после выполненной команды, у которой нет своего ответа («включи паузу», «громче»). -->
- Есть, сэр.
- Сделано, сэр.
- Как пожелаете.
- Выполнено.
- Готово, сэр.
- Слушаюсь.
- Уже сделано.

## Приветствие
<!-- Ответ на «привет», «добрый день». {приветствие} заменится на «Доброе утро» / «Добрый вечер» и т. п. -->
- {приветствие}, сэр. Чем могу помочь?

## Прощание
<!-- Ответ на «спасибо», «пока», «до свидания» — после него Капсулка перестаёт слушать. -->
- Всегда к вашим услугам, сэр.

## Начало беседы
<!-- Ответ на «давай поболтаем», когда тема не названа. -->
- Извольте, сэр. О чём поговорим?

## Конец беседы
<!-- Ответ на «короче», «хватит болтать», когда режим беседы был включён. -->
- Как скажете, сэр. Снова кратко.

## Уже кратко
<!-- Ответ на «короче», когда режим беседы и так был выключен. -->
- Я и так краток, сэр.

## Раздумье
<!-- Звучит, если ответ задерживается дольше секунды, — чтобы не было мёртвой тишины. Озвучены заранее, бесплатно. -->
- Секунду, сэр.
- Так-с.
- Сейчас посмотрю.
- Минуту.
- Одну секунду.

## Доброе утро
<!-- Капсулка говорит сама, когда вы впервые за утро садитесь за компьютер. {погода} — погода за окном. -->
- Доброе утро, сэр. {погода}
- Доброе утро, сэр. {погода} Кофе, полагаю, уже в пути.
- С добрым утром, сэр. {погода}

## С возвращением
<!-- Вы вернулись к компьютеру после долгого отсутствия (от получаса). -->
- С возвращением, сэр.
- А, сэр, вы вернулись.
- С возвращением, сэр. Пока вас не было, всё под контролем.

## После игры
<!-- Вы закончили долгую игру (от двух часов). {игра} — название, {время} — сколько играли. -->
- {время} в {игра}, сэр. Впечатляющее упорство.
- {игра}, {время} без перерыва. Глазам, полагаю, не помешает отдых, сэр.
- С возвращением в реальный мир, сэр. {время} в {игра}.

## Поздно
<!-- Глубокая ночь, а вы всё ещё за компьютером. {время} — который час. Не чаще раза за ночь. -->
- Сэр, уже {время}. Не сочтите за дерзость, но сон тоже входит в расписание.
- {время}, сэр. Мир подождёт до утра.
""";
}
