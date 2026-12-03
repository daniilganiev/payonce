# PayOnce

**English** · [Русский](README.ru.md)

[![CI](https://github.com/daniilganiev/payonce/actions/workflows/ci.yml/badge.svg)](https://github.com/daniilganiev/payonce/actions/workflows/ci.yml)

A self-hosted Telegram shop for one digital product — a course, a guide, a checklist — built with C# and ASP.NET Core.
The buyer pays inside the bot and gets access right away; the seller sees where buyers drop off, sends reminders
to the people who left, and gets an AI review of the sales funnel. Title, price, modules and texts are all settings:
fork it, change `appsettings.json`, run your own bot. Your customers' data stays on your server.

The demo bot sells an imaginary course “Blender from zero” in **test mode**: payments are simulated, no money moves.
It runs in Yandex Cloud Serverless Containers behind a Cloudflare relay, within free tiers — see [Deployment](docs/deployment.md).

<table>
<tr>
<td width="50%" align="center"><img src="docs/screens/buyer.png" width="100%" alt="Buyer: product card"><br><sub>Buyer: product card</sub></td>
<td width="50%" align="center"><img src="docs/screens/seller.png" width="100%" alt="Seller: sales summary"><br><sub>Seller: sales summary</sub></td>
</tr>
</table>

## What it does

**For the buyer**
- Product card with a cover, price and a “Buy” button.
- After payment the first module opens; the next one unlocks when the buyer marks the previous one as finished.
- Access for a set number of days; renewal keeps the progress.
- An invite to the buyers' group: a one-time link (if the bot administers the group), a fixed link, or a note that the seller will add them by hand.
- If a payment fails, the bot says why and offers to try again.

**For the seller** — seller mode right in the bot, available only to the owner's chat:
- Summary, funnel and failed-payment reasons for 7 / 30 / 90 days, in one message that updates in place.
- **Saved after a failure** — revenue from people who paid on the second try after the bot suggested it.
- Revenue chart as an image and an Excel export: summary, orders, revenue by day, customers.
- **Customers by stage** — everyone who opened the bot is in exactly one segment: looked and left, did not reach payment, payment failed, did not renew, active. Lists with name, @username and chat id, export to Excel.
- **Reminders** to a segment: a template or your own text → a preview exactly as people will see it → confirmation.
- **AI funnel review**: the code finds the step that loses the most people; the model explains it and suggests what to do.

There is also a web dashboard at `http://localhost:5080` with the same numbers (off on public hosts, it has no login).

![Web dashboard](docs/screens/dashboard.png)

![Revenue chart sent by the bot](docs/screens/revenue-chart.png)

## How a payment flows

```
Buyer ──"Buy"──▶ Bot ──order──▶ Payment provider
                                      │ signed webhook (may arrive twice, late or concurrently)
                                      ▼
                    /webhooks/payments: signature → amount → event id (unique index)
                                      │ one transaction
                                      ▼
                    order = Paid · access granted · outbox message "deliver access"
                                      │
                    Outbox worker ──▶ Telegram (rate limited, retried) ──▶ Buyer gets module 1
```

## Engineering decisions

| Problem | Decision |
|---|---|
| The provider sends the same notification twice, sometimes at the same moment | The event id has a **unique index**: the database, not an "if exists" check, guarantees it is applied once. Covered by a test with 10 concurrent copies. |
| A forged or replayed "payment succeeded" | HMAC-SHA256 over `timestamp.body`, constant-time comparison, a 5-minute window; the amount must match the order. |
| The process dies between "paid" and "access sent" | **Transactional outbox**: the message is written in the same transaction as the payment, a background worker sends it and retries with backoff. |
| Money and rounding | Amounts are stored in kopecks as integers. |
| Mass reminders vs Telegram limits | One token bucket (`System.Threading.RateLimiting`) shared by every queued message — access, payment failures, reminders — at 25 messages/s; a 429 answer waits exactly `retry_after`. |
| People who blocked the bot | A 403 marks the person as blocked and is not retried; they stay in lists so the seller can reach them personally. |
| A reminder confirmed twice | The broadcast reuses the draft id as its primary key, so the second confirmation cannot queue it again. |
| Spam | Demo records, blocked and opted-out people, and anyone reminded in the last 7 days are skipped; every reminder has an "unsubscribe" button. |
| LLM and private data | The model receives aggregated numbers only — no names, usernames or chat ids. The weakest funnel step is computed in code, the model only interprets it. |
| Test today, real payments tomorrow | The provider-specific part is two interfaces: `IPaymentProvider` (checkout link) and `IPaymentWebhookReader` (verify and map a webhook). `Payments:Mode = Live` without them refuses to start instead of taking orders nobody can pay. |
| Growing the bot | Every command and button is its own handler class, registered automatically. The owner check lives in one place, the router. |
| Serverless host that sleeps between requests | Webhook instead of polling; queued work is done inside the request and by a timer call (`Workers:Mode = OnRequest`). |
| Telegram blocked from the host's country | A Cloudflare Worker relays both directions and refuses requests without its secret, so it is not an open proxy. |
| SQLite on network storage (a mounted bucket) | The database works on the local disk; after each request that changed data, `VACUUM INTO` saves one consolidated snapshot to the bucket. |

## Stack

.NET 10 · ASP.NET Core (Minimal API, hosted services, rate limiting) · EF Core 10 + SQLite · Telegram.Bot 22 ·
Microsoft.Extensions.AI (any OpenAI-compatible API, OpenRouter by default) · ScottPlot · ClosedXML · xUnit + WebApplicationFactory

## Quick start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and a bot token from [@BotFather](https://t.me/BotFather).

```bash
cd src/PayOnce
dotnet user-secrets set "Bot:Token" "<token from @BotFather>"
dotnet run
```

The database is created by migrations on first start and filled with 90 days of demo sales. Open your bot and send `/start`.

To enable seller mode, send `/admin` to the bot: it replies with your chat id. Then:

```bash
dotnet user-secrets set "Bot:OwnerChatId" "<your chat id>"
dotnet user-secrets set "Ai:ApiKey" "<OpenRouter key>"   # optional, for the AI review
```

Secrets are kept in user-secrets, outside the repository. Without a bot token the service still runs (web dashboard and API).

## Settings

`src/PayOnce/appsettings.json`:

| Setting | Meaning |
|---|---|
| `Product:Title`, `Description`, `PriceKopecks`, `ImagePath` | The product card |
| `Product:Modules` | Module titles and links; they unlock one by one |
| `Product:AccessDays` | Access length after a payment; `0` means no limit |
| `Product:CommunityChatId` / `CommunityInviteUrl` / `CommunityNote` | Buyers' group: one-time links / a fixed link / a note for manual adding |
| `Reminders:Templates` | Default reminder text per segment, `{title}` is replaced by the product title |
| `Reminders:CooldownDays`, `MessagesPerSecond` | One reminder per person per N days; sending speed |
| `Payments:Mode` | `Test` or `Live` |
| `Ai:Endpoint`, `Ai:Model` | Any OpenAI-compatible endpoint and model |
| `Workers:SeedDemoData` | Fill an empty database with demo sales |
| `Bot:UpdateMode`, `PublicUrl`, `WebhookSecret` | `Polling` or `Webhook`; the public address and secret for the webhook |
| `Bot:ApiBaseUrl`, `RelaySecret` | Bot API through a relay where Telegram is blocked |
| `Workers:Mode`, `TickSecret` | `Background` or `OnRequest` (serverless); secret of the timer call |
| `Database:SnapshotPath` | Work on a local copy and save snapshots here (a mounted bucket) |
| `Dashboard:Enabled` | Turn the login-less web dashboard off on a public host |

## Going live with real payments

1. Implement `IPaymentProvider` (create a checkout link for an order) and `IPaymentWebhookReader` (verify the provider's signature and map its webhook to `PaymentNotificationDto`) for your provider, and register them in `PaymentRegistration.AddPayments`.
2. Set `Payments:Mode` to `Live`, `Workers:SeedDemoData` to `false`. In Live mode the bot shows a "Pay" link instead of test outcomes, and every "test" label disappears.
3. Run the service behind HTTPS and give the provider `https://<your-host>/webhooks/payments`.
4. Pass secrets through environment variables, e.g. `Bot__Token`, `Ai__ApiKey`.

Deduplication, outbox, access, analytics and reminders need no changes. SQLite fits a single instance; for several instances switch EF Core to PostgreSQL and regenerate the migrations.

## Deployment

A regular server needs nothing special: `dotnet run` with long polling. For serverless hosting, the Yandex Cloud + Cloudflare setup used by the demo, and the pitfalls met on the way (a blocked Telegram, SQLite on a bucket, slow uploads, missing fonts), see **[docs/deployment.md](docs/deployment.md)**.

## Adding a feature

A new button is a new class; it is picked up automatically:

```csharp
public sealed class HelpCallback(ITelegramBotClient bot) : ICallbackHandler
{
    public bool CanHandle(string data) => data == "help";
    public bool OwnerOnly => false;

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
        await bot.SendMessage(context.ChatId, "How can we help?", cancellationToken: ct);
    }
}
```

Commands implement `ICommandHandler`, free-text steps implement `ITextInputHandler`. `OwnerOnly => true` is enough to make a handler seller-only.

## Tests

```bash
dotnet test
```

19 tests on the risky parts: valid, forged and replayed webhooks; an amount that does not match the order; 10 concurrent
copies of one notification; a second success that must not deliver twice; a failed send retried exactly once;
funnel and recovered revenue maths; customer segments; reminder audience and double confirmation; a blocked recipient;
access renewal; reports; Live mode without a provider; serverless mode — webhook and timer secrets, access delivered
within the payment request, data surviving a restart through the snapshot.

## Project structure

```
src/PayOnce/
  Payments/    webhook endpoint, signature, idempotent handler, provider interfaces, test provider, orders
  Delivery/    transactional outbox and its worker
  Bot/         update router, Buyer/ and Seller/ handlers, Telegram rate limiter, messages
  Customers/   funnel tracking, segments, reminders
  Analytics/   metrics, AI review, chart and Excel reports, demo data
  Data/        EF Core model, migrations, database snapshots
  Hosting/     serverless mode: Telegram webhook, timer endpoint, work inside requests
  Assets/      product cover, bundled font
  wwwroot/     web dashboard
tests/PayOnce.Tests/
deploy/cloudflare-relay/   Telegram relay for hosts where Telegram is blocked
docs/                      deployment guide and screenshots
```

## License

[MIT](LICENSE)
