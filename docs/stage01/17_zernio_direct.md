# Проверка 17. Прямая публикация через Zernio

План — `plan/STAGE_01.md`, проверка 17. Здесь — шаги 17.1 (документация) и 17.2 (скрипт). Ни одного вызова сервиса не сделано; итог, порог и «Предложение пользователю» появятся после замера (17.11).

## 17.1. По документации

Прочитано 24.12.2026 сырым `.md`. Пометки: **документация** — сказано на странице; **вывод** — следует из сказанного; **не сказано** — на прочитанных страницах нет.

| Вопрос | Ответ | Источник | Пометка |
|---|---|---|---|
| Где лежат настройки TikTok в v2 | `platforms[n].platformOptions`, имена в camelCase; корневой `tiktokSettings`, `platformSpecificData` и snake_case — `400` | [поля](https://docs.zernio.com/platforms/tiktok/fields.md) | документация |
| Прямой пост, а не черновик | `draft` — булево, по умолчанию `false`; `true` — черновик. Что `false` можно прислать явно, отдельно не сказано | там же | документация; явный `false` — вывод |
| `privacyLevel` | обязательно; при подключении через приложение TikTok for Business видео публикуется только «для всех», другой уровень у прямого поста отклоняется | там же, [TikTok](https://docs.zernio.com/platforms/tiktok.md) | документация |
| `allowComment`, `allowDuet`, `allowStitch` | обязательны для видео, булевы, `false` выключает | [поля](https://docs.zernio.com/platforms/tiktok/fields.md) | документация |
| `contentPreviewConfirmed`, `expressConsentGiven` | обязательны, только `true`: «Legal requirement from TikTok» | там же | документация |
| Описание | корневое `content`, до 2200 знаков для видео | [TikTok](https://docs.zernio.com/platforms/tiktok.md), [создание поста](https://docs.zernio.com/v2/posts/create-post.md) | документация |
| Опубликовать сразу | `publishNow: true`; ответ v2 — `202` с записью поста. Ответы `201` с `published` и `207` с ошибкой на страницах TikTok относятся к v1 | [создание поста](https://docs.zernio.com/v2/posts/create-post.md), [ошибки](https://docs.zernio.com/platforms/tiktok/reference.md) | документация |
| Второй пост с тем же содержимым | тот же аккаунт в течение 24 часов — `409 duplicate_content`; тот же `Idempotency-Key` с тем же телом — прежний ответ. На это план не опирается: `POST` один | [создание поста](https://docs.zernio.com/v2/posts/create-post.md) | документация |
| `warnings` в ответе на `POST` | «что может пойти не так, как просили», например исчерпанные 15 видео за сутки; пост при этом сохранён | там же | документация |
| Ответ `POST /v2/posts/validations` | `valid`, `issues[]` (`severity`: `error` или `warning`, `platform`, `code`, `message`), `destinations[]` (`platform`, `accountId`, `characters`, `tiktokDirectPost`). `valid: false` — только при `error`. Файл по адресу скачивается для проверки. Ничего не создаётся | [проверка поста](https://docs.zernio.com/v2/posts/validate-post.md) | документация |
| `tiktokDirectPost` | объект: `canPublish` (булево), `alreadyPostedToday` (булево или `null`), `reason` (строка) — может ли аккаунт опубликовать прямо сейчас и почему. На `valid` не влияет. Бизнес-подключение вне суточных лимитов сервиса, для него `canPublish: true` | там же, [посты](https://docs.zernio.com/platforms/tiktok/posts.md) | документация |
| Текст `reason` для прямого поста; видит ли проверка, что аккаунт закрыт | — | [проверка поста](https://docs.zernio.com/v2/posts/validate-post.md) | **не сказано** |
| Статусы назначения | `pending` до начала, `processing` — публикуется, `uploading` — площадка ещё обрабатывает файл, затем `published`, `failed` или `cancelled` | [чтение поста](https://docs.zernio.com/v2/posts/get-post.md), тип `tiktokPostLeg` | документация |
| `published` у прямого поста = «ролик вышел» | прямо сказано только о черновике: `published` — передача файла, а не выход. Для прямого поста следует из порядка статусов | там же, [посты](https://docs.zernio.com/platforms/tiktok/posts.md) | **вывод** |
| Адрес ролика | `platformPostUrl` может быть пуст: TikTok отдаёт номер видео «some minutes after publishing» | [посты](https://docs.zernio.com/platforms/tiktok/posts.md) | документация |
| `deferral` | не `null`, пока назначение ждёт лимита площадки: «it stays pending and publishes on its own, with no time limit». Для TikTok: `reason: "tiktok_daily_cap"`, `queuePosition`, `estimatedPublishAt`; лимит — 15 видео за 24 часа | [чтение поста](https://docs.zernio.com/v2/posts/get-post.md), [посты](https://docs.zernio.com/platforms/tiktok/posts.md) | документация |
| `hold` | второе ожидание: `account_inactive` или `account_parked`; назначение ничего не отправляет, пока аккаунт не вернётся, и публикуется после этого (не позже 7 дней) | [чтение поста](https://docs.zernio.com/v2/posts/get-post.md) | документация; в плане не было, внесено 24.12.2026 |
| Повторяет ли сервис `failed` сам | автоматические повторы описаны только для Instagram; `failed` по нехватке мест TikTok «not retried automatically» | там же, [посты](https://docs.zernio.com/platforms/tiktok/posts.md) | документация частично; для остальных причин — вывод |
| Значит ли `failed`, что ролика нет | нет: бывает ошибка по таймауту («Check the post status after a few minutes»), а страница повтора велит смотреть профиль, если пост «may already be live» | [ошибки](https://docs.zernio.com/platforms/tiktok/reference.md), [повтор](https://docs.zernio.com/v2/posts/create-post-retry.md) | документация |
| `DELETE /v2/posts/{id}` | в любом статусе, кроме `published` (`400 invalid_resource_state`); останавливает ожидающие назначения, но «A destination a worker has already started sending may still go out» | [удаление записи](https://docs.zernio.com/v2/posts/delete-post.md) | документация |
| `POST /v2/posts/{id}/hide` | в любом статусе, необратимо, ролик на площадке не трогает и **ожидающую публикацию не отменяет** | [скрытие](https://docs.zernio.com/v2/posts/hide-post.md) | документация |
| Удалить ролик в TikTok через сервис | нельзя (ответ `400` в проверке 16) | `docs/stage01/16_zernio.md` | измерено |
| `DELETE /v2/accounts/{id}?purge=true` | `202` с заданием; аккаунт и данные удаляются сразу, без часа ожидания; действует и на уже отключённый аккаунт. Отмена оставшихся запланированных постов описана для окончательного удаления | [отключение](https://docs.zernio.com/v2/accounts/delete-account.md) | документация |
| Что при отключении происходит с доступом приложения на стороне TikTok | — | там же | **не сказано** (замер «з») |
| Найти профиль пробы | `GET /v2/profiles`: `data[]` с `id`, `name`, `effectiveContentRetention`; `pagination.hasMore`; фильтр `name` — только точное имя, поэтому `probe-…` ищет скрипт. Профили сверх лимита тарифа не показываются | [список профилей](https://docs.zernio.com/v2/profiles/list-profiles.md) | документация |
| `canPostMore` | `false`, пока действует записанное ограничение (3 неудачи подряд). Если отказывает сам TikTok, вызов падает с `rate_limited` | [что аккаунт может публиковать](https://docs.zernio.com/v2/accounts/get-publishing-limits.md) | документация |
| Файл в режиме без хранения | одноразовый: удаляется после использования постом или через сутки; второй пост с тем же адресом — `400`. Текст поста — `null` примерно через 10 минут после конца публикации, статусы и ссылки остаются | [режим без хранения](https://docs.zernio.com/security/zero-content-retention.md) | документация |

### Расхождения с планом

Пункты 1–4 внесены в план 24.12.2026 как уточнение (требование плана, не слова пользователя).

1. **`hold`** — второй вид «ждёт и опубликуется само». Условие 8 называло только `deferral`. Скрипт останавливается на обоих.
2. **«Окончательный `failed`»** документация от другого `failed` не отличает и допускает, что ролик при нём вышел. Скрипт считает окончательным любой `failed` и `cancelled`; закрыть аккаунт и смотреть профиль план требует и так.
3. **`published` = «ролик вышел»** — вывод, а не слова документации, как было записано в замере (б).
4. **Скрытие не отменяет ожидающую публикацию.** Поэтому скрипт скрывает запись, только если она `published` или сервис ответил на удаление отказом `4xx`; после таймаута и 5xx — не скрывает, сразу отключает аккаунт.

Не сказано и останется неизвестным до вызова: `reason` для прямого поста. Условие 6 проверяется дважды (17.6 и 17.8), а пользователь в третьем «да» видит только `reason` из 17.6. Поэтому `send` сравнивает `tiktokDirectPost` с сохранённым в 17.6 (кроме `alreadyPostedToday`, оно меняется само): отличается — печатает оба и останавливается до `POST`.

## 17.2. Скрипт

`stage01/check17_zernio_direct/run.py`. Тесты без сети: `python stage01/check17_zernio_direct/test_check17.py`. Без `--confirm` команда только печатает список вызовов.

| Шаг | Команда (`python stage01\check17_zernio_direct\run.py …`) | Вызовов |
|---|---|---|
| 17.4 | `connect --confirm` | 2 |
| 17.5 | `check --confirm` | 1 |
| 17.6 | `prepare --confirm` — сам создаёт новый ролик `bars_NNNN.mp4`, печатает его номер и путь | 4 |
| 17.8 | `send --confirm --publish-to-everyone --clip NNNN` — **публикует**; NNNN — номер ролика из `prepare`, на который дано «да» | до 8 |
| 17.10 | `revoke --confirm` | 2 (запас — до 4) |

- `send` работает до 10 минут. Вывод идёт построчно; запускать так, чтобы его было видно сразу (в фоне с чтением вывода): время предела и «закройте аккаунт» печатаются до `POST`.
- `send` печатает описание, имя файла и сохранённый `reason` (и без `--confirm`); `--clip` не задан или не совпал с подготовленным роликом — отказ до сети.
- Идентификатор записи сохраняется сразу после разбора ответа на `POST`. Сбой записи ответа на диск и сбой печати после `POST` работу не прерывают; сбой печати до `POST` останавливает: предел должен быть виден.
- `revoke` работает и без имени аккаунта в `labels.json`: предупреждает и не показывает тексты ответов сервиса.
- Отметка «исключение использовано» — `C:\dev\clipforge-data\data\stage01\check17\exception_used.json`. Пишется в самом вызове перед `POST /v2/posts`; после неё работает только `revoke`. Ни одна команда её не удаляет.
- Состояние (идентификаторы, адрес файла, хэши) — `%CLIPFORGE_SECRETS%\zernio_direct_state.json`, удаляется командой `revoke`. Вычищенные ответы — `check17\answers\`.
- Выданные права, которых ответ не показывает списком, — остановка (в проверке 16 это было замечание): условие «права не шире „публикации“» иначе не проверено.
- Неудачное чтение статуса не повторяется и не прерывает следующие.
- В проверке 16 исправлена вычистка: `state` из ответа `connect_link` теперь скрывается целиком. Старый сохранённый ответ не менялся.
