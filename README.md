# Cosmic Digest

A daily .NET 10 service that pulls RSS feeds, deduplicates coverage, scores stories against a local profile, and emails a short briefing through Resend. If nothing clears the threshold, it skips sending.

## Why it is built this way

The tricky part of an automated email job is avoiding duplicate emails and bad AI citations when a run fails halfway through:

• **Encrypted outbox before send:** The GitHub Actions job writes the prepared, AES-GCM encrypted payload to `data/state.json` before calling Resend. If a send times out or fails, `--deliver-pending` replays the exact saved payload with the same content derived idempotency key for up to 24 hours.
• **Separate acceptance vs delivery:** Resend acceptance is tracked separately from actual delivery by polling `last_event` (plus optional Svix verified webhooks). Retryable failures go back to the retry queue; bounces and complaints stay closed.
• **AI citation checks with deterministic fallback:** When OpenAI summaries are enabled, the C# validator checks every cited source ID and quote against the input articles. If validation fails or the API is unavailable, the job falls back to ranked headlines so nothing gets fabricated.
• **Feed resilience:** Per source timeouts, conditional GET (`ETag` / `Last-Modified` / `304`), and a per feed circuit breaker that pauses broken feeds after repeated failures.

```mermaid
flowchart LR
    F[RSS feeds] -->|ETag / 304 + retries| I[RssIngestor]
    I --> E[EventIdentity<br/>dedupe + cluster]
    E --> R[Relevance score]
    R --> A[NewsAi + validator]
    A --> C[DigestComposer]
    C --> O[(AES-GCM outbox)]
    O -->|Idempotency-Key| S[Resend]
    S -->|last_event poll| D[(delivery state)]
    O & D --> ST[(data/state.json)]
```

## Browser lab & regression cases

You can inspect the citation validator and local model eval cases in the browser at [naxe.dev/labs/cosmic-digest](https://naxe.dev/labs/cosmic-digest/) (or open `docs/briefing-lab/index.html` locally).

[![Briefing lab preview](docs/briefing-lab/preview.png)](https://naxe.dev/labs/cosmic-digest/)

To rebuild the lab report with .NET 10:

```bash
dotnet run -c Release --project tools/BriefingLab -- artifacts/briefing-lab
```

## Running locally

Requires the .NET 10 SDK.

```bash
git clone https://github.com/NaxeCode/Cosmic-Digest.git
cd Cosmic-Digest
cp .env.example .env
dotnet test --configuration Release
dotnet run -- --preview
```

`--preview` renders a sample email at `artifacts/email-preview.html` using local fixtures with no API keys.

For a real run, set `RESEND_API_KEY`, `OUTBOX_ENCRYPTION_KEY`, `MAIL_TO`, and `MAIL_FROM` (plus `OPENAI_API_KEY` if `ENABLE_AI_SUMMARY=true`), copy [config/briefing-profile.example.json](config/briefing-profile.example.json), and point `DIGEST_PROFILE_PATH` at it:

```bash
dotnet run -- --prepare-only     # select, compose, and save encrypted outbox
dotnet run -- --deliver-pending  # send or reconcile pending outbox
dotnet run                       # prepare and send in one pass
```

Optional feedback API (`GET/POST /feedback`, `POST /webhooks/resend`, `GET /health`):

```bash
docker build -f feedback/CosmicDigest.Feedback.Api/Dockerfile -t cosmic-digest-feedback .
```

## License

MIT. See [LICENSE](LICENSE).
