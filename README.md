# Ephemeris Digest

A .NET 10 service that pulls RSS feeds, filters out repeat coverage, and sends a short email briefing only when something actually changed.

[Open the briefing lab](https://naxe.dev/labs/cosmic-digest/#model/north-hold/reversed) to compare a release notice with a later hold and check the quote against its source.

## How it works

1. Fetches configured RSS feeds with per source conditional caching (`ETag` / `Last-Modified`), retry backoff, and circuit breaking for broken feeds.
2. Deduplicates and groups related coverage into a single event, then runs deterministic scoring for freshness, priority, trust, and novelty before any model call.
3. Runs an optional LLM pass for items that clear the deterministic threshold, verifying quoted excerpts against the original source text before accepting the summary.
4. Writes the prepared email to an encrypted outbox before sending through Resend with a stable idempotency key so interrupted runs retry safely without emailing twice.
5. Skips sending altogether when nothing clears the materiality threshold.

## Running locally

Requires the .NET 10 SDK.

```bash
dotnet restore
dotnet build
dotnet test
```

To prepare a local run without sending email:

```bash
dotnet run -- --prepare-only
```

To export the briefing lab locally with sample reports:

```bash
dotnet run --project tools/BriefingLab -- ./artifacts/briefing
```

## Configuration

Scheduled runs execute through `.github/workflows/daily-digest.yml` and read feed lists, recipient addresses, and API keys from environment variables (`RSS_FEEDS`, `MAIL_TO`, `MAIL_FROM`, `RESEND_API_KEY`, `OUTBOX_ENCRYPTION_KEY`, and optionally `OPENAI_API_KEY`).

## License

MIT
