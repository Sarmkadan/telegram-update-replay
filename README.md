# telegram-update-replay

Record real Telegram Bot API traffic to a sanitised JSONL corpus, then replay it against your bot with a fake in-memory Bot API and diff the bot's outgoing calls against a golden file.

## What

- **Recorder** (`tg-replay record`, `UpdateRecorder`) - an HTTP proxy that sits between Telegram and your bot. Incoming webhook updates and the bot's outgoing Bot API calls (with responses) are appended to a JSONL corpus. Bot tokens are never written.
- **Sanitizer** (`tg-replay sanitize`, `Sanitizer`) - replaces user and chat ids, names, usernames, phone numbers, e-mails, file ids and phone numbers / @mentions inside text with keyed-hash pseudonyms. The same salt always maps the same person to the same pseudonym, so updates, calls and golden files stay consistent. Group / supergroup id shapes are preserved. Pseudonyms of user and chat ids changed in this version, so corpora and golden files must be re-sanitised together.
- **FakeBotApi** - a loopback Kestrel server implementing `getMe`, `sendMessage`, `send{Photo,Document,Video,Audio,Voice,Animation,Sticker,VideoNote}`, `editMessageText/Caption/ReplyMarkup`, `deleteMessage`, `answerCallbackQuery`, `answerInlineQuery`, `getFile`, `forwardMessage`, `copyMessage`, `getChat`, `sendChatAction`, `getUpdates` (long poll), webhook and command methods. It keeps message state and reproduces common Telegram errors such as `message is not modified`, `message to edit not found` and repeated callback answers. JSON, urlencoded, multipart and query-string requests are normalised to the same arguments.
- **ReplaySession** (`tg-replay run`) - delivers the corpus to your bot by webhook POST or through `getUpdates`, with recorded relative timing (scaled or compressed) and optional chaos: duplicate updates, out-of-order delivery and `429 Too Many Requests` with `retry_after`. Webhook replies that carry a `method` are recorded as calls too.
- **GoldenDiff** - compares the calls the bot made with an expected JSONL file, ordered or unordered, with ignorable fields.

It works purely at the HTTP level and does not depend on any bot framework.

## Why

Production bugs in bots usually depend on a specific sequence of updates that is hard to reproduce by hand, and bot logic is rarely covered by tests because the Bot API is remote. Recording real traffic once and replaying it locally turns a bug report into a regression test.

## Install

```bash
dotnet build
# CLI
dotnet run --project src/tg-replay -- --help
# library for tests
dotnet add package TelegramUpdateReplay
```

Requires .NET 10.

## Quick start

1. Record. Point the Telegram webhook at the recorder and the bot's API base URL at the recorder too:

   ```bash
   tg-replay record --listen :8443 --forward http://localhost:5000/bot --out corpus.jsonl
   ```

2. Sanitise before sharing or committing (keep your bot's own id readable). The salt is required; keep it in a file outside the repository (first line is used, at least 16 characters), e.g. `openssl rand -hex 32 > ~/.config/tg-replay/salt`:

   ```bash
   tg-replay sanitize corpus.jsonl corpus.safe.jsonl --salt-file ~/.config/tg-replay/salt --keep-id 123456
   ```

3. Replay. Start the bot with API base URL `http://127.0.0.1:8081/` and token `123456:TEST-TOKEN`, then:

   ```bash
   # first run: save the calls as the golden file after reviewing them
   tg-replay run corpus.safe.jsonl --webhook http://localhost:5000/bot --save expected.jsonl
   # later runs: fail (exit 1) on any difference
   tg-replay run corpus.safe.jsonl --webhook http://localhost:5000/bot --expect expected.jsonl
   # long-poll bots: omit --webhook; chaos run
   tg-replay run corpus.safe.jsonl --expect expected.jsonl --unordered --chaos-duplicate 0.1 --chaos-reorder 0.2 --chaos-429 5 --seed 42
   ```

   `--speed 1` keeps the recorded gaps (capped by `--max-gap`), `--speed 10` plays ten times faster, the default `0` sends back to back.

### In-process xUnit tests

```csharp
await using var api = await FakeBotApi.StartAsync();
var bot = new MyBot(apiBaseUrl: api.BaseAddress, token: api.Options.Token);

var corpus = CorpusFile.ReadFile("corpus.safe.jsonl");
var session = new ReplaySession(api.Simulator, new ReplayOptions { WebhookUrl = new Uri("http://localhost/bot") }, bot.CreateHandler());
var result = await session.RunAsync(corpus);

var diff = GoldenDiff.Compare(CorpusFile.ReadFile("expected.jsonl"), result.Calls);
Assert.True(diff.IsMatch, GoldenDiff.Format(diff));
```

`BotApiSimulator` can also be used without HTTP; `SetHandler` overrides individual methods and `FailNextWithRateLimit` injects a 429 exactly where you need it.

## Corpus format

One JSON object per line:

```json
{"kind":"update","ts":"2026-12-01T10:00:00+00:00","body":{"update_id":1,"message":{...}}}
{"kind":"call","ts":"2026-12-01T10:00:00.2+00:00","method":"sendMessage","body":{"chat_id":42,"text":"hi"},"response":{"ok":true,"result":{...}}}
```

Bare Telegram updates (one per line) are accepted as input; blank lines and lines starting with `#` are skipped. Lines are UTF-8 with non-ASCII text written verbatim; only JSON-required characters, control characters, U+2028/U+2029 and unpaired surrogates are escaped, so each entry stays on one line.

## Roadmap

- v0.2: HTTPS listener for `record`, per-chat sequential webhook delivery with concurrency, webhook retry semantics, file download endpoint with placeholder bytes, more methods (polls, media groups, reactions, chat members), golden file update mode, JUnit output for CI.
- Later: business connections and forum topics, a replay report in HTML.
- Out of scope: the MTProto user API, Telegram Payments, storing media bytes.

## License

MIT, see [LICENSE](LICENSE).
