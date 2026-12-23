# Проверка 16. Проба посредника (Zernio)

Статус: **выполнены шаги 16.1 и 16.4** (`plan/STAGE_01.md`, проверка 16; план утверждён пользователем 24.12.2026); по шагу 16.1 отдельного признака черновика в ответе v2 не найдено — на вопрос об этом пользователь ответил «Да» (вопрос 5 ниже); на вопрос 7 об отметках согласия — тоже «Да». «Да» по шагам 16.5–16.9 не даны. Ни одного вызова API Zernio или TikTok, ни одной регистрации и входа не было. Разделы «Что мерили», «Числа», «Вывод» и «Предложение пользователю» появятся шагом 16.12; сейчас здесь только то, что установлено чтением и что написано в скрипте.

## 16.1. По документации

**Каждый факт раздела — по документации, вызовом не проверено.** Читалось 24.12.2026 инструментом, который пересказывает страницу: имена полей и адреса он передаёт как есть, формулировки — близко к тексту; длинные страницы (создание поста, чтение поста, переход с v1) прочитаны кусками, примеров JSON на страницах справочника v2 нет. Файл описания API (`https://zernio.com/openapi-v2.json`) не читался.

### Сервер и общее

| Что | Установлено | Источник |
|---|---|---|
| Адрес сервера v2 | `https://api.zernio.com/v2`; ключ тот же, что у v1, заголовок `Authorization: Bearer <ключ>` | [обзор v2](https://docs.zernio.com/v2.md), [переход с v1](https://docs.zernio.com/resources/migrations/migrating-from-v1.md) |
| Идентификаторы | поле `id` (в v1 — `_id`) | [переход с v1](https://docs.zernio.com/resources/migrations/migrating-from-v1.md) |
| Тело ошибки | объект `error`: `code` (по нему ветвиться), `type`, `message`, `param`, `issues[]` (`path`, `code`, `message`), `accepted` (при `unknown_field` — список полей, которые операция принимает), `details`, `requestId`, `retryable`, `docUrl` | [разбор ошибок](https://docs.zernio.com/guides/error-handling.md), страницы операций |
| Ключ идемпотентности | где обязателен, вызов без `Idempotency-Key` отклоняется; тот же ключ и то же тело — прежний ответ; тот же ключ и другое тело — `422 idempotency_key_reused`; первый запрос ещё идёт — `409 idempotency_conflict` с `Retry-After`; ключ хранится 24 часа с первого использования; ключи v1 и v2 раздельны | [создание поста](https://docs.zernio.com/v2/posts/create-post.md), [коды ошибок](https://docs.zernio.com/v2/errors.md), [переход с v1](https://docs.zernio.com/resources/migrations/migrating-from-v1.md) |
| Заголовки лимитов | `X-RateLimit-Limit`, `X-RateLimit-Remaining`, `X-RateLimit-Reset` (время Unix), `Retry-After` — только при `429`; относятся ли первые три к v2, страница не говорит. В v2 при `429` — код `rate_limited`, у лимита самого Zernio есть `Retry-After` и `error.details.scope`, у лимита площадки может не быть ни того, ни другого | [лимиты](https://docs.zernio.com/guides/rate-limits.md), [переход с v1](https://docs.zernio.com/resources/migrations/migrating-from-v1.md) |
| Лимиты | 60 запросов в минуту при 0–2 аккаунтах; 25 постов в час на аккаунт (черновики считаются); TikTok при бизнес-подключении — 15 видео за 24 часа; черновиков — 5 неопубликованных на аккаунт за 24 часа (предел TikTok) | [лимиты](https://docs.zernio.com/guides/rate-limits.md), [посты TikTok](https://docs.zernio.com/platforms/tiktok/posts.md) |
| Повторы | `429` и `503` — ждать `Retry-After`; при `503` «перед повтором записи проверить ресурс»; `retryable: false` — менять запрос. О повторе `POST` после таймаута раздел не говорит | [разбор ошибок](https://docs.zernio.com/guides/error-handling.md) |

### Вызовы шагов плана

| Шаг | Вызов v2 | Запрос | Ответ | Источник |
|---|---|---|---|---|
| 16.5 | `POST /v2/profiles` | `Idempotency-Key` обязателен; тело: `name` (обязательно, уникально в команде), необязательные `description`, `color`, `timezone`, `externalId`, `contentRetention` (`standard` или `none`) | `201`, заголовок `Location`; профиль: `id`, `name`, `contentRetention`, `effectiveContentRetention` (`none`, когда режим включён у профиля или у команды) и служебные поля. `contentRetention: none` может ставить только владелец команды или администратор; сверх предела профилей — `403 usage_limit_reached` | [создание профиля](https://docs.zernio.com/v2/profiles/create-profile.md) |
| 16.5 | `PATCH /v2/profiles/{profileId}` | тело: хотя бы одно поле; `contentRetention: "none"` включает режим | `200`, тот же профиль | [изменение профиля](https://docs.zernio.com/v2/profiles/update-profile.md) |
| 16.5 | `POST /v2/connections` | тело: `platform`, `profileId` (не нужен, если ключ видит один профиль), необязательные `redirectUrl`, `expectedUsername`, `expectedPlatformUserId` (вход в другой аккаунт ничего не подключает: подключение читается `failed` с `account_mismatch`). **Поля, сужающего права, страница не называет** — ниже, «Вопрос пользователю», 1 | `201`; подключение: `id`, `platform`, `profileId`, `status` (`awaiting_authorization`, `awaiting_selection`, `connected`, `failed`, `expired`), `accountIds`, `authUrl` (ссылка входа; только в ответе, который открывает подключение), `expiresAt`. Вход действует 3 часа | [подключение](https://docs.zernio.com/v2/connections/create-connection.md) |
| 16.6 | `GET /v2/connections/{connectionId}` | — | то же подключение; `accountIds` — подключённые аккаунты | [состояние подключения](https://docs.zernio.com/v2/connections/get-connection.md) |
| 16.6 | `GET /v2/accounts/{accountId}` | необязательный `include` (`metadata`, `permissions`, `profile` и другие) | `id`, `platform`, `profileId`, `platformUserId`, `username`, `displayName`, `profileUrl`, `status` (`connected`, `disconnected`, `parked`), `platformStatus` (`active`, `restricted`), `requestedScopeAreas` (`null`, когда запрошены все области), `needsReconnection`, `tokenExpiresAt` и служебные | [аккаунт](https://docs.zernio.com/v2/accounts/get-account.md) |
| 16.6 | `GET /v2/accounts/{accountId}/publishing-limits` — в v2 это замена `creator-info` | необязательный `mediaType` (`video` по умолчанию) | для TikTok: `platform`, `canPostMore`, `creator` (`nickname`, `avatarUrl`, `isVerified`), `privacyLevels[]` (`value`, `label`), `postingLimits` (`maxVideoDurationSec`, `interactionSettings`), `commercialContentTypes`. Читается в TikTok при каждом вызове | [что аккаунт может публиковать](https://docs.zernio.com/v2/accounts/get-publishing-limits.md), [соответствие маршрутов](https://docs.zernio.com/resources/migrations/v1-to-v2/accounts-and-connections.md) |
| 16.7 | `POST /v2/media/uploads` (в v1 — `/v1/media/presign`) | `Idempotency-Key` обязателен; тело: `filename`, `contentType` (для видео — `video/mp4` и другие), необязательный `size` | `201`: `id`, `uploadUrl` (подписанный адрес), `url` (будущий публичный адрес файла), `expiresIn` (секунды) | [начало загрузки](https://docs.zernio.com/v2/media/create-media-upload.md) |
| 16.7 | `PUT` на `uploadUrl` | байты файла с тем же `Content-Type`, в пределах `expiresIn` | — | там же |
| 16.7 | `POST /v2/media/uploads/{uploadId}/complete` — **в плане не назван**, на этом пути обязателен | тела нет | `200`: `id`, `url`, `status`; файла ещё нет — `404` | [подтверждение загрузки](https://docs.zernio.com/v2/media/complete-media-upload.md) |
| 16.7 | `POST /v2/posts/validations` | тело — как у `POST /v2/posts`; о ключе идемпотентности страница не говорит | `200`: `valid`, `issues[]` (`severity`, `platform`, `code`, `message`), `destinations[]` (`platform`, `accountId`, `characters`, `tiktokDirectPost`). Ничего не создаёт и не занимает место у TikTok; каждый адрес медиа скачивается. Обращается ли к площадке — не сказано | [проверка поста](https://docs.zernio.com/v2/posts/validate-post.md) |
| 16.7, 16.9 | `POST /v2/posts` | `Idempotency-Key` обязателен. Корень: `content`, `mediaItems[]` (`type`: `image`, `video`, `gif`, `document`; `url`), `platforms[]`, `publishNow`, а также `title`, `scheduledFor`, `isDraft`, `timezone`, `visibility`, `queuedFromProfile`, `queueId`, `profileId`, `externalId` и другие. Элемент `platforms[]`: `platform`, `accountId`, `platformOptions`, необязательные `customContent`, `customMedia`, `scheduledFor`. Без `publishNow`, `scheduledFor` и очереди запись остаётся черновиком самого Zernio; `isDraft: true` сильнее `publishNow` | при `publishNow` — `202` и `Location: /v2/jobs/job_post_{postId}`, иначе `201`; тело в обоих случаях — запись поста (ниже). Одинаковые текст и медиа в тот же аккаунт за 24 часа без совпадения ключа — `409 duplicate_content` | [создание поста](https://docs.zernio.com/v2/posts/create-post.md) |
| 16.7, 16.9 | `GET /v2/posts/{postId}` | необязательный `include`: `metadata`, `platformOptions`, `creator` | запись поста: `id`, `status`, `content`, `contentNotRetained`, `mediaItems`, `platforms[]`, `createdAt` и другие. Элемент `platforms[]`: `id`, `accountId`, `username`, `displayName`, `platform`, `status` (`pending`, `processing`, `uploading`, `published`, `failed`, `cancelled`), `publishedAt`, `platformPostId`, `platformPostUrl` (оба могут быть `null`), `error`, `platformError`, `publishAttempts`, `platformOptions` (только с `include=platformOptions`) | [чтение поста](https://docs.zernio.com/v2/posts/get-post.md) |
| 16.11 | `DELETE /v2/posts/{postId}` | — | `200`: `id`, `deleted`. В статусе `published` — `400 invalid_resource_state` | [удаление поста](https://docs.zernio.com/v2/posts/delete-post.md) |
| 16.11 | `POST /v2/posts/{postId}/hide` | тела нет | `200`: `id`, `hidden`. Запись уходит из списка, `GET /v2/posts/{postId}` её по-прежнему отдаёт; **скрытие необратимо**; на площадке ничего не меняется | [скрытие поста](https://docs.zernio.com/v2/posts/hide-post.md) |
| 16.11 | `DELETE /v2/accounts/{accountId}?purge=true` | `Idempotency-Key` обязателен; `purge` — булево | `202`, задание: `id`, `status` (`queued`, `running`, `succeeded`, `failed`), `result` (`gracePeriodEndsAt`, `purged`). Без `purge` аккаунт хранится час и возвращается повторным подключением; с `purge=true` удаляется сразу. Что происходит с токеном и отзывается ли доступ у TikTok — не сказано | [отключение аккаунта](https://docs.zernio.com/v2/accounts/delete-account.md) |

### Вызов v1 (единственный; решение пользователя 24.12.2026, «Старым вызовом v1»)

| Что | Установлено | Источник |
|---|---|---|
| Вызов | `GET https://zernio.com/api/v1/connect/tiktok?profileId=<идентификатор профиля>&scopes=posting`, заголовок `Authorization: Bearer <ключ>`. Адрес сервера v1 взят из примеров страниц постов TikTok (`https://zernio.com/api/v1/…`); сама страница вызова называет только путь `GET /v1/connect/{platform}` | [ссылка подключения, v1](https://docs.zernio.com/connect/get-connect-url.md), [посты TikTok](https://docs.zernio.com/platforms/tiktok/posts.md) |
| Параметры | `profileId` — обязателен; `scopes` — области прав через запятую вместо полного набора; для TikTok `posting` — это `video.publish` и `video.upload`, всегда запрашиваются `user.info.basic`, `user.info.username`, `user.info.profile`, `user.account.type`, `video.list`; `redirect_url` — необязателен, скрипт его не шлёт (куда пользователь попадает без него, страница не говорит) | там же |
| Ответ | `200`: `authUrl` (ссылка входа), `state`. Идентификатора подключения нет: подключённый аккаунт находится чтением `GET /v2/accounts?profileId=…` | там же |
| Ошибки | `400` — параметры; `401` — ключ; `403` — нет доступа к профилю; `404` — профиль не найден | там же |
| Не установлено | принимает ли v1 идентификатор профиля, созданного в v2, как есть (страница перехода говорит только, что данные и ключ общие) | [переход с v1](https://docs.zernio.com/resources/migrations/migrating-from-v1.md) |

Чтение аккаунта после входа — `GET /v2/accounts?profileId=…&include=permissions` ([список аккаунтов](https://docs.zernio.com/v2/accounts/list-accounts.md)): ответ `data[]` с теми же полями, что у аккаунта, и `pagination`; `include=permissions` добавляет `permissions` — выданные площадкой права (массив строк; какие именно строки для TikTok — не сказано).

### Черновик, видимость, приватность

| Вопрос плана | Установлено | Источник |
|---|---|---|
| Флаг черновика в запросе | `platforms[n].platformOptions.draft` (булево, по умолчанию `false`). В v2 принимаются только имена в camelCase; корневые `tiktokSettings`, `platformSpecificData` и имена со знаком подчёркивания отклоняются `400` с названием неизвестного поля | [поля TikTok](https://docs.zernio.com/platforms/tiktok/fields.md) |
| Точный путь поля видимости в v2 | **`platforms[n].platformOptions.privacyLevel`** (в v1 — `privacy_level`); помечено обязательным, исключения для черновика нет. Значения — из ответа `publishing-limits`: `PUBLIC_TO_EVERYONE`, `MUTUAL_FOLLOW_FRIENDS`, `FOLLOWER_OF_CREATOR`, `SELF_ONLY` | [поля TikTok](https://docs.zernio.com/platforms/tiktok/fields.md), [создание поста](https://docs.zernio.com/v2/posts/create-post.md) |
| `SELF_ONLY` вместе с черновиком | прямо не сказано. Есть только: при бизнес-подключении видео публикуется лишь публично, другие уровни отклоняются, «если не `draft: true`»; у черновика остальные настройки поста TikTok не учитывает — автор заканчивает в приложении. Отсюда следует, что непубличный уровень с черновиком принимается, но это вывод, а не слова документации | [поля TikTok](https://docs.zernio.com/platforms/tiktok/fields.md), [чтение поста](https://docs.zernio.com/v2/posts/get-post.md) |
| Остальные обязательные поля | `allowComment`, для видео `allowDuet` и `allowStitch`; `contentPreviewConfirmed: true` и `expressConsentGiven: true` («требование TikTok») | [поля TikTok](https://docs.zernio.com/platforms/tiktok/fields.md) |
| Признак черновика в ответе v2 | **отдельного поля нет.** В записи v2 есть только настройка запроса: `platforms[n].platformOptions.draft`, и отдаётся она чтением с `include=platformOptions`. Страница постов TikTok называет признак именем v1: «`platformSpecificData.isDraft: true` и нет `platformPostUrl`». Есть ли `platformOptions` в ответе на сам `POST /v2/posts` — не сказано | [чтение поста](https://docs.zernio.com/v2/posts/get-post.md), [посты TikTok](https://docs.zernio.com/platforms/tiktok/posts.md) |
| Где может появиться публичный адрес поста | `platforms[n].platformPostUrl`: у черновика пуст; заполняется, когда автор опубликует черновик публично (тогда же вебхук `post.tiktok.url_resolved`); черновик, не опубликованный или опубликованный приватно, адреса не получает | [посты TikTok](https://docs.zernio.com/platforms/tiktok/posts.md) |
| Статус черновика | назначение становится `published`, как только TikTok принял файл; отклонил — `failed` с причиной TikTok | там же |
| Поле приватности аккаунта | **такого поля нет** ни у аккаунта, ни в `publishing-limits`. Тип аккаунта (право `user.account.type` запрашивается всегда) в ответах тоже не показан | [аккаунт](https://docs.zernio.com/v2/accounts/get-account.md), [что аккаунт может публиковать](https://docs.zernio.com/v2/accounts/get-publishing-limits.md) |
| Требования к файлу черновика | не больше 1080×1920 и fast-start; H.264, MP4/MOV/WebM, от 3 секунд до 10 минут | [требования к медиа](https://docs.zernio.com/platforms/tiktok/media.md) |
| Режим без хранения | у профиля — `contentRetention: "none"` при создании («до подключения аккаунтов») или `PATCH /v2/profiles/{id}`; проверка — `effectiveContentRetention`. Загруженный файл удаляется после использования постом или через сутки, медиа отправленного поста — через сутки, текст — примерно через 10 минут после конца публикации. Остаются идентификаторы, время, статусы, ошибки и «ссылки на медиа». О тарифах — ни слова | [режим без хранения](https://docs.zernio.com/security/zero-content-retention.md) |

### Коды ошибок, которые касаются пробы

Полный список — [коды ошибок v2](https://docs.zernio.com/v2/errors.md). Для пробы: `invalid_credentials` (401), `missing_required_field`, `invalid_field_value`, `unknown_field` (400), `payment_required` (402), `usage_limit_reached`, `insufficient_permissions`, `profile_over_limit`, `platform_account_limit` (403), `account_not_found`, `post_not_found`, `profile_not_found` (404), `account_mismatch`, `duplicate_content`, `idempotency_conflict`, `invalid_resource_state`, `profile_name_conflict` (409), `account_scope_missing` (412), `idempotency_key_reused`, `account_restricted` (422), `rate_limited` (429), `internal_error` (500), `temporarily_unavailable` (503), `platform_api_error` (ошибка площадки, с `retryable`). Сообщения TikTok при публикации — [ограничения и ошибки TikTok](https://docs.zernio.com/platforms/tiktok/reference.md): недоступный уровень видимости («Selected privacy level … is not available for this creator»), суточный предел, «Missing required TikTok permissions». Та же страница говорит о ответе `207` при отказе TikTok — это описание v1.

### Вопрос пользователю (в v2 нет или расходится с планом)

Вызов из v1 молча не взят; скрипт в этих местах либо стоит, либо делает то, что названо в выводе перед запуском.

1. **Отвечено 24.12.2026: «Старым вызовом v1»** (`plan/DECISIONS.md`) — ссылка берётся вызовом v1 из раздела «Вызов v1», остальные вызовы — v2. Вопрос был такой. **Права только «публикация» при подключении.** В v1 это параметр запроса `scopes=posting` у `GET /v1/connect/tiktok` ([ссылка подключения, v1](https://docs.zernio.com/connect/get-connect-url.md)). В v2 маршрут заменён на `POST /v2/connections`, но ни страница операции, ни страница перехода не называют поля для областей прав: перечислены только параметры личности и оформления, для рекламных подключений — `access`. При этом у аккаунта v2 есть поле `requestedScopeAreas`. Варианты: (а) взять ссылку вызовом v1 — одно исключение из «v2 на всю проверку»; (б) послать в v2 поле `scopes` наугад: документация его не называет, ответ `400 unknown_field` перечислит принимаемые поля, но это лишний вызов; (в) подключать без сужения — запрашиваются все права, включая сообщения и комментарии, что шаг 16.5 запрещает.
2. **Шаг 16.7 — на один вызов больше.** Загрузка в v2 по подписанному адресу требует третьего вызова, подтверждения (`POST /v2/media/uploads/{id}/complete`). Замена — загрузка одним вызовом для файлов до 4,48 МБ (тестовый файл — около 2 МБ): тогда вызовов четыре, но байты файла идут на сервер API вместе с ключом, а не в хранилище. В скрипте — путь плана с подтверждением: шесть вызовов вместо пяти; это называется в «да на отправку черновика».
3. **Шаг 16.5 — два вызова вместо трёх, шаг 16.6 — по-прежнему два, но другие.** Режим без хранения включается полем при создании профиля, отдельный вызов не нужен. Вызов v1 не возвращает идентификатора подключения, поэтому «прочитать подключение и аккаунт» — это чтение списка аккаунтов профиля пробы (`GET /v2/accounts?profileId=…&include=permissions`), а не `GET /v2/connections/{id}`.
4. **Приватность аккаунта ответы не показывают.** По шагу 16.6 это остановка: дальше — только после подтверждения пользователя по условию 1(в) и его «да».
5. **Отвечено 24.12.2026: «Да»** (`plan/DECISIONS.md`) — отправлять можно, пользователь сразу после отправки смотрит телефон. Вопрос был такой. **Признак черновика — только эхо запроса.** Отдельного признака, которым сервис подтверждал бы «это черновик», в v2 нет; по шагу 16.1 плана это остановка и вопрос: допустимо ли отправлять, если ответ сервиса черновик не подтверждает, а подтверждение — только взгляд на телефон. Если ответ на `POST /v2/posts` не содержит `platformOptions`, скрипт по условию 4 остановится сразу после отправки и попросит посмотреть телефон; чтение записи тогда делается отдельной командой `read`. Вариант — спросить у сервиса `include=platformOptions` прямо в `POST` (документация такого параметра у создания не называет).
6. **Скрытие записи необратимо**, а удалить запись в статусе `published` нельзя; профиль пробы остаётся у сервиса (его удаление — отдельный вызов `DELETE /v2/profiles/{id}`, в плане не назван).
7. **Отвечено 24.12.2026: «Да»** (`plan/DECISIONS.md`) — для тестового черновика проверки 16 скрипт ставит обе отметки. Вопрос был такой. **Отметки согласия от имени пользователя.** В запросе поста обязательны `contentPreviewConfirmed: true` и `expressConsentGiven: true`: по документации сервиса оба «должны быть `true`, требование TikTok» ([поля TikTok](https://docs.zernio.com/platforms/tiktok/fields.md)); что именно ими подтверждается, страница не раскрывает (по названиям — «содержимое просмотрено» и «согласие дано»). Утверждённый план этих полей не называл; скрипт отправляет оба как `true`, без них сервис запрос не примет.
8. **`expectedUsername`.** У вызова подключения есть необязательный параметр с ожидаемым именем аккаунта: сервис сам не подключит другой аккаунт. Это усилило бы условие 1, но имя тестового аккаунта ушло бы сервису до входа, причём в строке адреса. План его не называл; **скрипт его не отправляет**, сверка имени — на своей стороне (шаг 16.6) и глазами пользователя до согласия.

### Не установлено

- доступен ли режим без хранения и сама публикация в TikTok на бесплатном уровне (страницы о тарифах не говорят);
- принимает ли API `SELF_ONLY` вместе с `draft: true` (вывод из двух фраз, прямых слов нет);
- есть ли `platformOptions` в ответе на `POST /v2/posts` и появляется ли в v2 поле `platformSpecificData.isDraft`;
- формат `requestedScopeAreas` (тип не назван; скрипт ждёт `["posting"]`, иное — остановка) и какие строки сервис отдаёт в `permissions` для TikTok;
- нужен ли бизнес-аккаунт TikTok и совместим ли приватный аккаунт с бизнес-подключением;
- обращается ли проверка без создания поста к TikTok; нужен ли ей ключ идемпотентности;
- относятся ли заголовки `X-RateLimit-*` к v2;
- что происходит с токеном TikTok при отключении аккаунта и отзывается ли доступ на стороне TikTok;
- доходит ли текст поста (`content`) до черновика;
- что именно остаётся в записи поста при режиме без хранения («ссылки на медиа» в списке сохраняемого);
- принимает ли вызов v1 идентификатор профиля, созданного в v2.

## 16.4. Скрипт

`stage01/check16_zernio/run.py` — стандартная библиотека Python и `ffmpeg`; SDK сервиса не используется. Тесты без сети: `python stage01/check16_zernio/test_check16.py` (транспорт, браузер и папки подменены; ключ в тестах поддельный, создаётся при запуске).

| Шаг плана | Команда | Что делает |
|---|---|---|
| 16.4 | `python stage01\check16_zernio\run.py video` | искусственное видео 720×1280, 5 секунд, полосы и счётчик кадров `testsrc2`, тишина, `+faststart` → `C:\dev\clipforge-data\data\stage01\check16\bars_<счётчик>.mp4`; сети нет |
| 16.5 | `… run.py connect --confirm` | два вызова: профиль без хранения (v2) и ссылка входа с `scopes=posting` (единственный вызов v1); ссылка — в приватное окно, не печатается |
| 16.6 | `… run.py check --confirm` | два чтения; печатает «совпал» или «не совпал», выданные права (если сервис их показывает), уровни видимости; останавливается, если аккаунтов у профиля не ровно один, аккаунт не тот, запрошенные области — не только «публикация», выданы права сверх названных для `posting` или они пришли не списком строк, нет `SELF_ONLY` |
| 16.7 | `… run.py send --confirm --account-private-confirmed` | загрузка, проверка без создания, один `POST /v2/posts`, одно чтение через минуту |
| — | `… run.py read --confirm` | одно чтение записи, если `send` остановился до своего чтения |
| 16.9 | `… run.py repeat --confirm` | тот же `POST` с тем же ключом и телом, одно чтение |
| 16.11 | `… run.py revoke --confirm` | удалить запись, а если она опубликована — скрыть (сбой этого шага отключение не отменяет); отключить аккаунт с `purge=true` (аккаунт не сохранён — найти чтением списка аккаунтов профиля); удалить файл состояния `zernio_state.json` |

Без `--confirm` каждая команда только печатает список вызовов. Запуск с `--confirm` — после «да» пользователя на этот шаг.

Что вводит и кладёт пользователь: ключ — в `%CLIPFORGE_SECRETS%\zernio.json`, содержимое `{"api_key": "<ключ>"}`; имя тестового аккаунта — в `C:\dev\clipforge-data\data\stage01\labels.json` под ключом `"тестовый аккаунт"`. Ни то, ни другое не пишется в чат.

Что скрипт хранит: вычищенные ответы — `…\check16\answers\`; идентификаторы профиля, подключения, аккаунта и записи, адрес файла и ключ идемпотентности (они нужны между командами и шагу 16.9) — `%CLIPFORGE_SECRETS%\zernio_state.json`, файл удаляется командой `revoke`. План говорит «локально удалять нечего»: с этим файлом это не так, пока не выполнен шаг 16.11.

Отступления от буквы плана, кроме названных в «Вопросе пользователю»: читающие вызовы скрипт тоже не повторяет (план разрешает повтор по `Retry-After`); в шаге 16.11 при отказе удалить запись делается второй вызов — скрытие.

## Что не измерено

Всё, что требует вызова: пункты «Меряем» (а)–(з) проверки 16.
