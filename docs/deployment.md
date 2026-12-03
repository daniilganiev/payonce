# Deployment

**English** · [Русский](deployment.ru.md)

PayOnce runs in two modes. Only the settings differ; the code is the same.

| | Regular server (VPS, your own machine) | Serverless (Yandex Cloud Serverless Containers and similar) |
|---|---|---|
| Process | runs all the time | starts for a request, then sleeps |
| Telegram updates | long polling (`Bot:UpdateMode = Polling`) | webhook (`Bot:UpdateMode = Webhook`) |
| Background work | background loops (`Workers:Mode = Background`) | inside requests + a timer call (`Workers:Mode = OnRequest`) |
| Database | SQLite file on disk | working copy on the instance's disk + a snapshot in a bucket (`Database:SnapshotPath`) |
| Web dashboard | can stay on | turn off (`Dashboard:Enabled = false`): it has no login |

## Serverless: Yandex Cloud + Cloudflare

This is how the demo bot runs, within free tiers: Serverless Containers give 1M calls, 10 GB·h of memory and 5 vCPU·h a month; Cloudflare Workers give 100,000 requests a day.

```
Telegram ⇄ Cloudflare Worker ⇄ Serverless Container (PayOnce) ⇄ Object Storage bucket (database snapshot)
                                        ▲
                         timer every minute → /internal/tick/{secret}
```

The Cloudflare relay exists because Telegram cannot be reached from Russian clouds, and they cannot be reached from Telegram. If your host reaches api.telegram.org directly, skip the relay: leave `Bot:ApiBaseUrl` empty and put the container address into `Bot:PublicUrl`.

### 1. Yandex Cloud resources

```bash
yc container registry create --name payonce
yc iam service-account create --name payonce-sa
# folder roles for the service account:
#   container-registry.images.puller, storage.editor, serverless.containers.invoker
yc storage bucket create --name <bucket-name> --max-size 1073741824
yc serverless container create --name payonce
yc serverless container allow-unauthenticated-invoke --name payonce
```

The container is public because Telegram (through the relay) must reach it. Secrets protect it: the webhook without the `X-Telegram-Bot-Api-Secret-Token` header and the timer without the secret in its path answer 404.

### 2. Image without Docker

The .NET SDK builds and pushes the image itself:

```bash
dotnet publish src/PayOnce -c Release --os linux --arch x64 -t:PublishContainer \
  -p:ContainerRegistry=cr.yandex -p:ContainerRepository=<registry-id>/payonce -p:ContainerImageTag=v1
```

Pushing to `cr.yandex` needs `~/.docker/config.json`. Without Docker installed, `yc container registry configure-docker` fails; write an `auths` entry with base64 of `iam:<IAM token>` instead (the token lives 12 hours) and delete the file after the push.

### 3. Cloudflare relay

```bash
cd deploy/cloudflare-relay
npx wrangler login
npx wrangler deploy
npx wrangler secret put APP_URL        # the container address
npx wrangler secret put RELAY_SECRET   # a long random string
```

The Worker serves only `POST /telegram/webhook` (to the container) and `/bot…` (to api.telegram.org, only with the `X-Relay-Secret` header). Everything else is 404, so it is not an open proxy.

### 4. Container revision

```bash
yc serverless container revision deploy --container-name payonce \
  --image cr.yandex/<registry-id>/payonce:v1 --service-account-id <service-account-id> \
  --memory 512MB --cores 1 --concurrency 16 --execution-timeout 60s --zone-instances-limit 1 \
  --mount type=object-storage,mount-point=/data,bucket=<bucket-name>,mode=rw \
  --environment "ASPNETCORE_ENVIRONMENT=Production,ConnectionStrings__Default=Data Source=/tmp/payonce.db,Database__SnapshotPath=/data/payonce.db,Bot__Token=…,Bot__OwnerChatId=…,Bot__UpdateMode=Webhook,Bot__PublicUrl=<Worker address>,Bot__ApiBaseUrl=<Worker address>,Bot__RelaySecret=…,Bot__WebhookSecret=…,Workers__Mode=OnRequest,Workers__TickSecret=…,Payments__WebhookSecret=…,Payments__ProviderCallbackBaseUrl=<container address>,Dashboard__Enabled=false"
```

On start the app registers the Telegram webhook at `Bot:PublicUrl` + `/telegram/webhook` itself.

### 5. Timer

```bash
yc serverless trigger create timer --name payonce-tick --cron-expression "* * ? * * *" \
  --invoke-container-name payonce --invoke-container-path "/internal/tick/<TickSecret>" \
  --invoke-container-service-account-id <service-account-id>
```

The timer finishes delayed work: retries after a failed send and large reminder batches that did not fit into one request.

## Pitfalls

All of these actually happened while moving the bot from a laptop to the cloud.

**Telegram is unreachable from a Russian cloud.**
Symptom: every cold start takes exactly ~104 seconds and the bot is silent. Cause: on start the app calls api.telegram.org and waits for the HTTP client's default 100-second timeout. Fix: the Cloudflare relay (`Bot:ApiBaseUrl`, `Bot:RelaySecret`), and webhook registration is capped at 15 seconds so an unreachable Telegram can no longer hold the start.

**Serverless sleeps, so background loops do not live there.**
Long polling and the outbox worker need a process that keeps running. In `OnRequest` mode the work is done before the response: the Telegram webhook, the payment webhook and the timer drain the outbox at the end. Message order needed a fix: "⏳ Payment is being processed…" is sent before charging, otherwise in this mode it arrived after "✅ Payment succeeded".

**Cloud timers cannot add headers.**
So the timer's secret is in the path, `/internal/tick/{secret}`, compared in constant time.

**SQLite on a mounted bucket is slow and unsafe.**
Symptom: a 39-second reply, and in the bucket `payonce.db` was 4 KB next to a 1 MB `payonce.db-wal`. Cause: EF Core turns on WAL journaling, and all data lived in the journal on a network file system that cannot provide WAL's shared memory; every write became a series of network operations. Fix: the database works on the instance's local disk, and after each request that changed data `VACUUM INTO` writes one consolidated file to the bucket (`Database:SnapshotPath`); an old WAL journal is picked up on the first restore. Limitation: this is for a single instance, hence `--zone-instances-limit 1`. Real sales need a database server (PostgreSQL).

**Large uploads through Cloudflare from Russia are slow.**
Small requests took ~0.5 s, while uploading a 224 KB cover took ~15 s. Fix: the cover is uploaded to Telegram once in the bot's life, its `file_id` is stored in the database (`AppState` table), and every instance sends the photo by `file_id`. The cover itself was shrunk to 133 KB.

**Linux containers have no fonts.**
Without one, Cyrillic chart labels disappear. Inter is bundled in `Assets/Fonts` with its OFL license and set in ScottPlot explicitly.

**A new `workers.dev` subdomain is not ready at once.**
Right after the first deploy DNS answered but the TLS handshake failed; Cloudflare issues the certificate within minutes. A new account also has to register a `workers.dev` subdomain once.

**Telegram delivers updates to one receiver only.**
While a webhook is set, a local run with long polling gets nothing. To run locally again, remove the webhook (`deleteWebhook`).

**Git Bash on Windows rewrites paths.**
`/t:PublishContainer` becomes a file path and `mount-point=/data` becomes `C:/Program Files/Git/data`. Use `-t:` instead of `/t:` and `MSYS_NO_PATHCONV=1` for `yc` commands.

**Cloud logs can be unavailable.**
While Yandex Cloud log reading was down, causes were found two ways: `npx wrangler tail payonce-relay` (a live stream of relayed requests, not stored; mask the token in URLs), and signed test updates sent to the webhook with timing — an answer in seconds versus exactly 100 seconds shows where the chain breaks.

## Secrets

No secret is kept in the repository. Locally they live in `dotnet user-secrets`, in the cloud in the revision's environment (a real shop should use Yandex Lockbox), and the relay's in Cloudflare secrets. A bot token that was exposed anywhere is reissued in @BotFather with `/revoke`.
