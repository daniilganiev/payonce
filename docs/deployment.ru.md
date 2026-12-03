# Развёртывание

[English](deployment.md) · **Русский**

PayOnce запускается в двух режимах. Они отличаются только настройками, код один.

| | Обычный сервер (VPS, свой компьютер) | Serverless (Yandex Cloud Serverless Containers и подобные) |
|---|---|---|
| Процесс | работает постоянно | запускается на время запроса, потом засыпает |
| Обновления Telegram | long polling (`Bot:UpdateMode = Polling`) | вебхук (`Bot:UpdateMode = Webhook`) |
| Фоновая работа | фоновые циклы (`Workers:Mode = Background`) | внутри запросов + вызов по таймеру (`Workers:Mode = OnRequest`) |
| База | файл SQLite на диске | рабочая копия на диске экземпляра + снимок в бакете (`Database:SnapshotPath`) |
| Веб-дашборд | можно оставить включённым | выключить (`Dashboard:Enabled = false`): у него нет входа по паролю |

## Serverless: Yandex Cloud + Cloudflare

Так работает демо-бот. Всё укладывается в бесплатные лимиты: у Serverless Containers это 1 млн вызовов, 10 ГБ·ч памяти и 5 vCPU·ч в месяц, у Cloudflare Workers — 100 000 запросов в день.

```
Telegram ⇄ Cloudflare Worker ⇄ Serverless Container (PayOnce) ⇄ бакет Object Storage (снимок базы)
                                        ▲
                         таймер раз в минуту → /internal/tick/{секрет}
```

Ретранслятор на Cloudflare нужен потому, что из российских облаков Telegram недоступен, а Telegram не может достучаться до них. Если хостинг видит api.telegram.org напрямую, ретранслятор не нужен: оставьте `Bot:ApiBaseUrl` пустым и укажите адрес контейнера в `Bot:PublicUrl`.

### 1. Ресурсы Yandex Cloud

```bash
yc container registry create --name payonce
yc iam service-account create --name payonce-sa
# роли сервисному аккаунту на каталог:
#   container-registry.images.puller, storage.editor, serverless.containers.invoker
yc storage bucket create --name <имя-бакета> --max-size 1073741824
yc serverless container create --name payonce
yc serverless container allow-unauthenticated-invoke --name payonce
```

Контейнер публичный, потому что Telegram (через ретранслятор) должен до него достучаться. Защищают его секреты: вебхук без заголовка `X-Telegram-Bot-Api-Secret-Token` и таймер без секрета в пути отвечают 404.

### 2. Образ без Docker

SDK .NET собирает и отправляет образ сам:

```bash
dotnet publish src/PayOnce -c Release --os linux --arch x64 -t:PublishContainer \
  -p:ContainerRegistry=cr.yandex -p:ContainerRepository=<id-реестра>/payonce -p:ContainerImageTag=v1
```

Для входа в `cr.yandex` нужен `~/.docker/config.json`. Если Docker не установлен, `yc container registry configure-docker` не сработает. Тогда положите туда запись `auths` с `iam:<IAM-токен>` в base64 (токен живёт 12 часов) и удалите файл после отправки.

### 3. Ретранслятор Cloudflare

```bash
cd deploy/cloudflare-relay
npx wrangler login
npx wrangler deploy
npx wrangler secret put APP_URL        # адрес контейнера
npx wrangler secret put RELAY_SECRET   # длинная случайная строка
```

Worker пропускает только `POST /telegram/webhook` (в контейнер) и `/bot…` (в api.telegram.org, и только с заголовком `X-Relay-Secret`). Всё остальное — 404, открытым прокси он не станет.

### 4. Ревизия контейнера

```bash
yc serverless container revision deploy --container-name payonce \
  --image cr.yandex/<id-реестра>/payonce:v1 --service-account-id <id-сервисного-аккаунта> \
  --memory 512MB --cores 1 --concurrency 16 --execution-timeout 60s --zone-instances-limit 1 \
  --mount type=object-storage,mount-point=/data,bucket=<имя-бакета>,mode=rw \
  --environment "ASPNETCORE_ENVIRONMENT=Production,ConnectionStrings__Default=Data Source=/tmp/payonce.db,Database__SnapshotPath=/data/payonce.db,Bot__Token=…,Bot__OwnerChatId=…,Bot__UpdateMode=Webhook,Bot__PublicUrl=<адрес Worker>,Bot__ApiBaseUrl=<адрес Worker>,Bot__RelaySecret=…,Bot__WebhookSecret=…,Workers__Mode=OnRequest,Workers__TickSecret=…,Payments__WebhookSecret=…,Payments__ProviderCallbackBaseUrl=<адрес контейнера>,Dashboard__Enabled=false"
```

При старте приложение само регистрирует вебхук Telegram на `Bot:PublicUrl` + `/telegram/webhook`.

### 5. Таймер

```bash
yc serverless trigger create timer --name payonce-tick --cron-expression "* * ? * * *" \
  --invoke-container-name payonce --invoke-container-path "/internal/tick/<TickSecret>" \
  --invoke-container-service-account-id <id-сервисного-аккаунта>
```

Таймер доделывает отложенное: повторы отправки после сбоя и большие рассылки, которые не уместились в один запрос.

## Подводные камни

Всё ниже случилось на самом деле, пока бот переезжал с ноутбука в облако.

**Telegram недоступен из российского облака.**
Симптом: каждый холодный старт длится ровно ~104 секунды, бот молчит. Причина: при старте приложение обращается к api.telegram.org и ждёт стандартный таймаут HTTP-клиента в 100 секунд. Решение: ретранслятор на Cloudflare (`Bot:ApiBaseUrl`, `Bot:RelaySecret`), а регистрация вебхука ограничена 15 секундами, чтобы недоступный Telegram больше не держал старт.

**Serverless засыпает — фоновые циклы в нём не живут.**
Long polling и фоновый обработчик outbox работают только в постоянно запущенном процессе. В режиме `OnRequest` работа выполняется до ответа на запрос: Telegram-вебхук, вебхук платежа и таймер в конце разгребают outbox. Порядок сообщений пришлось поправить: «⏳ Платёж обрабатывается…» отправляется до списания, иначе в этом режиме оно приходило после «✅ Оплата прошла».

**Таймер не умеет добавлять заголовки.**
Поэтому секрет таймера стоит в пути: `/internal/tick/{секрет}`, сравнение за постоянное время.

**SQLite на смонтированном бакете: медленно и опасно.**
Симптом: ответ бота 39 секунд, а в бакете `payonce.db` весит 4 КБ при журнале `payonce.db-wal` в 1 МБ. Причина: EF Core включает журнал WAL, и все данные жили в журнале на сетевой ФС, которая не поддерживает его общую память. Каждая запись превращалась в серию сетевых операций. Решение: база работает на локальном диске экземпляра, а после каждого изменившего данные запроса `VACUUM INTO` пишет в бакет один цельный файл (`Database:SnapshotPath`). Старый WAL-журнал подтягивается при первом восстановлении. Ограничение: схема рассчитана на один экземпляр, отсюда `--zone-instances-limit 1`. Для живых продаж нужен сервер БД (PostgreSQL).

**Крупные загрузки через Cloudflare из России медленные.**
Мелкие запросы проходят за ~0,5 с, а загрузка обложки на 224 КБ шла ~15 с. Решение: обложка загружается в Telegram один раз за всю жизнь бота, её `file_id` хранится в базе (таблица `AppState`), дальше все экземпляры отправляют фото по `file_id`. Сама обложка ужата до 133 КБ.

**В Linux-контейнере нет шрифтов.**
Без шрифта подписи графика на кириллице пропадут. Шрифт Inter лежит в `Assets/Fonts` вместе с лицензией OFL и подключается в ScottPlot явно.

**Новый поддомен `workers.dev` заработал не сразу.**
Сразу после первого деплоя DNS уже отвечал, но TLS-рукопожатие падало. Cloudflare выпускает сертификат несколько минут. Кроме того, новому аккаунту нужно один раз зарегистрировать поддомен `workers.dev`.

**Telegram отдаёт обновления только одному получателю.**
Пока стоит вебхук, локальный запуск с long polling не получит ни одного обновления. Чтобы снова запустить бота локально, снимите вебхук (`deleteWebhook`).

**Git Bash на Windows переписывает пути.**
`/t:PublishContainer` превращается в путь к файлу, а `mount-point=/data` — в `C:/Program Files/Git/data`. Помогают `-t:` вместо `/t:` и `MSYS_NO_PATHCONV=1` для команд `yc`.

**Логи облака могут быть недоступны.**
Пока чтение логов Yandex Cloud не работало, причины находились двумя способами. Первый — `npx wrangler tail payonce-relay` (поток запросов через ретранслятор, нигде не хранится; токен в адресах надо маскировать). Второй — подписанные тестовые обновления на вебхук с замером времени: ответ за секунды или ровно 100 секунд сразу показывает, где обрыв.

## Секреты

Ни один секрет не хранится в репозитории. Локально они лежат в `dotnet user-secrets`, в облаке — в переменных окружения ревизии (для реального магазина лучше Yandex Lockbox), у ретранслятора — в секретах Cloudflare. Токен бота, засвеченный где-либо, перевыпускается в @BotFather командой `/revoke`.
