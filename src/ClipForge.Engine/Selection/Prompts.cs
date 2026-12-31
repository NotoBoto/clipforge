using System.Security.Cryptography;
using System.Text;

namespace ClipForge.Engine.Selection;

/// <summary>One question to the language model: what goes into the request.</summary>
public sealed record Question(string System, string User, string Schema, int MaxTokens);

/// <summary>
/// Texts of the questions, word for word from stage 1 (stage01/check07_moments/run.py and captions_varied.py at
/// 2259e5a). They are measured together with the model: a changed letter is a new, unmeasured question.
/// </summary>
public static class Prompts
{
    /// <summary>Pass 1: a score of one window.</summary>
    public const string First =
        """
        Ты отбираешь моменты из записи стрима для коротких вертикальных клипов.
        Тебе дают отрывок расшифровки речи длиной около полутора минут. В начале каждой строки — время в секундах от начала записи. Расшифровка сделана автоматически и может содержать ошибки.
        Оцени отрывок числом от 0 до 100: досмотрит ли клип из него случайный зритель, который не знает стримера и не видел стрим. Главный критерий — заставят ли первые секунды смотреть дальше.
        Высокая оценка: смешная или неожиданная реплика, яркая эмоция, законченная история, спор, острое мнение, развязка.
        Низкая оценка: непонятно без контекста, чтение чата и донатов без реакции стримера, приветствия, технические паузы, обычный комментарий к игре, «вода».
        Ответь только JSON: {"score": число, "reason": "одно короткое предложение"}
        """;

    /// <summary>Pass 2: up to two clips; <c>{min_len}</c> is the lower limit. The caption it asks for is not used (SEL-5).</summary>
    public const string SecondTemplate =
        """
        Ты выбираешь клипы из записи стрима для коротких вертикальных роликов.
        Тебе дают отрывок расшифровки речи. В начале каждой строки — [начало–конец] строки в секундах от начала записи. Расшифровка сделана автоматически и может содержать ошибки, особенно в именах. Если перед расшифровкой дана карточка канала (кто стример, что на стримах, словарик) — по ней пойми, о чём речь; сама карточка — не материал для клипа.
        Найди в отрывке от 0 до 2 моментов. Клип должен быть понятен случайному зрителю сам по себе: начинается с начала мысли, первые секунды цепляют.
        Конец клипа важнее всего. Клип заканчивается только тогда, когда мысль, история или шутка завершена и прозвучала реакция на неё или итог. Не обрывай на полуслове и перед развязкой: прочитай строки после выбранного конца — если там продолжается та же мысль, сдвинь конец дальше. Лучше на 5–10 секунд длиннее, чем обрыв. Если развязки в отрывке нет — не бери этот момент.
        Длина — от {min_len} секунд до 3 минут: столько, сколько нужно законченному эпизоду. Момент короче {min_len} секунд расширь до законченного эпизода: подводка в начале, реакция в конце. Если расширять нечем — не бери его. Если достойного момента нет — верни пустой список.
        Для каждого клипа:
        - start — начало первой строки клипа, end — конец последней строки клипа (числа из меток);
        - score — от 0 до 100, насколько клип удержит случайного зрителя;
        - caption — подпись к ролику: пара слов (примерно от 2 до 5), которые озаглавливают тему клипа, без хэштегов; правила подписи — ниже;
        - reason — почему это момент, одно короткое предложение.
        Правила подписи:
        - Шаблона нет: «[стример] про [тему]» — лишь один из возможных видов. Имя или прозвище стримера в подписи необязательно: чаще достаточно назвать саму тему.
        - Образцы подписей из карточки показывают только форму: не переписывай их, если клип о другом.
        - От третьего лица: о стримере — как о другом человеке, а не от его имени («я», «мы», «мой», «у меня»).
        - Без фамилии стримера.
        - Без мата и без его пересказа.
        - Донаты, которые стример зачитывает, — слова зрителей: не приписывай их стримеру.
        - Не выдумывай факты и цифры, которых нет в расшифровке.
        - Подпись необязательна: если удачного заголовка нет — верни пустую строку.
        Ответь только JSON: {"clips": [{"start": число, "end": число, "score": число, "caption": "...", "reason": "..."}]}
        """;

    /// <summary>SEL-6: with 180 the measured words stay as they are, "3 minutes", and so does <see cref="Version"/>: the limit is kept next to it.</summary>
    public static string Second(string minLength, int maxLength) => SecondTemplate.Replace("{min_len}", minLength)
        .Replace("до 3 минут:", maxLength == 180 ? "до 3 минут:" : $"до {maxLength} секунд:");

    /// <summary>Are two neighbouring clips about one topic (SEL-8).</summary>
    public const string Topic =
        """
        Ты монтируешь короткие вертикальные клипы из записи стрима.
        Тебе дают расшифровку двух соседних клипов и того, что прозвучало между ними. В начале каждой строки — [начало–конец] строки в секундах от начала записи. Расшифровка сделана автоматически и может содержать ошибки, особенно в именах. Карточка канала, если она есть, только помогает понять, о чём речь.
        Реши, соединять ли их в один ролик.
        Одна тема — второй клип продолжает первый: та же история, тот же разговор или спор, тот же случай, реакция на него или его итог.
        Разные темы — во втором начинается другое: новая история, новый вопрос, другой случай. Того, что клипы идут подряд, что говорит тот же человек или идёт та же игра, для одной темы мало.
        Сомневаешься — считай темы разными.
        Ответь только JSON: {"reason": "одно короткое предложение", "same_topic": true или false}
        """;

    /// <summary>The caption of a finished clip, the variant "own" (CAP-1).</summary>
    public const string Caption =
        """
        Ты озаглавливаешь короткий вертикальный клип из записи стрима.
        Тебе дают карточку канала (кто стример, что на стримах, словарик, какой должна быть подпись) и расшифровку речи клипа. Расшифровка сделана автоматически и может содержать ошибки, особенно в именах.
        Верни одну подпись: пара слов (примерно от 2 до 5), которые озаглавливают тему клипа.
        - Имя или прозвище стримера в подписи необязательно: чаще достаточно назвать саму тему.
        - Строй подписи каждый раз свой, от самого клипа: найди в нём самое приметное — событие, предмет, поворот, чей-то поступок или ответ — и назови именно его, а не жанр ролика («история», «разговор», «мнение»).
        - Образцы подписей из карточки показывают только форму: не переписывай их, если клип о другом.
        - От третьего лица: о стримере — как о другом человеке, а не от его имени («я», «мы», «мой», «у меня»).
        - Без фамилии стримера.
        - Без мата и без его пересказа.
        - Донаты, которые стример зачитывает, — слова зрителей: не приписывай их стримеру.
        - Не выдумывай факты и цифры, которых нет в расшифровке.
        - Подпись необязательна: если удачного заголовка нет — верни пустую строку.
        Ответь только JSON: {"caption": "..."}
        """;

    /// <summary>Added on a new line when the transcript has marked donations (SEL-4), and always to the caption question.</summary>
    public const string DonationNote =
        """
        Строки с пометкой «ДОНАТ (текст зрителя, зачитан синтезатором):» — не слова стримера: текст написал зритель, его зачитал синтезатор речи. Клип с донатом и реакцией стримера на него годится. Приписывать стримеру слова доната нельзя — ни в подписи, ни в причине.
        """;

    /// <summary>Added on a new line only when the recording has chat messages (SEL-3, SEL-4).</summary>
    public const string ChatNote =
        """
        Строки, которые начинаются с «ЧАТ:», — не речь, и времени у них нет: это отметка, что зрители здесь писали в чат намного чаще обычного. «×3» — втрое чаще, чем обычно в эти минуты; «смех» — доля сообщений со смехом. Всплеск — подсказка, что зрители на что-то отреагировали. Чат отстаёт на несколько секунд, поэтому причину ищи в строках чуть выше отметки. Сам по себе всплеск момент годным не делает: чат оживляют и розыгрыши, и донаты. Суди по тому, что сказано.
        """;

    /// <summary>The end of the caption question: without it the model copies the samples of the card.</summary>
    public const string CaptionReminder =
        """
        Озаглавь этот клип парой слов по его расшифровке. Образцы подписей из карточки не переписывай. Без мата, от третьего лица. Нет удачного заголовка — пустая строка.
        """;

    public const string DonationLabel = "ДОНАТ (текст зрителя, зачитан синтезатором): ";
    public const string ChatLabel = "ЧАТ: ";

    /// <summary>Schemas are texts, not objects: the order of the keys is a part of the question.</summary>
    public const string FirstSchema =
        """
        {"type": "object", "required": ["score", "reason"], "properties": {"score": {"type": "integer"}, "reason": {"type": "string"}}}
        """;

    /// <summary>The answer of pass 2.</summary>
    public const string SecondSchema =
        """
        {"type": "object", "required": ["clips"], "properties": {"clips": {"type": "array", "maxItems": 2, "items": {"type": "object", "required": ["start", "end", "score", "caption", "reason"], "properties": {"start": {"type": "number"}, "end": {"type": "number"}, "score": {"type": "integer"}, "caption": {"type": "string"}, "reason": {"type": "string"}}}}}}
        """;

    /// <summary>The answer about two neighbours.</summary>
    public const string TopicSchema =
        """
        {"type": "object", "required": ["reason", "same_topic"], "properties": {"reason": {"type": "string"}, "same_topic": {"type": "boolean"}}}
        """;

    /// <summary>The answer about a caption.</summary>
    public const string CaptionSchema =
        """
        {"type": "object", "required": ["caption"], "properties": {"caption": {"type": "string"}}}
        """;

    /// <summary>Changes by itself with any letter of the questions; kept with every clip (DB-5).</summary>
    public static string Version { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
        First, SecondTemplate, Topic, Caption, DonationNote, ChatNote, CaptionReminder, DonationLabel, ChatLabel,
        FirstSchema, SecondSchema, TopicSchema, CaptionSchema))))[..12];
}
