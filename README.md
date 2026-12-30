# Ephemeris Digest

A .NET 10 service that pulls RSS feeds, filters out repeat coverage, and sends a short email briefing only when something actually changed.

[Open the briefing lab](https://naxe.dev/labs/cosmic-digest/#model/north-hold/reversed) to compare a release notice with a later hold and check the quote against its source.

## How it works

1. Fetches configured RSS feeds with per source conditional caching (`ETag` / `Last-Modified`), retry backoff, and circuit breaking for broken feeds.
2. Compares the visible title and summary with the last review of the same canonical link. It groups related coverage and scores new events for freshness, priority, trust, and novelty.
3. Checks quotes in optional summaries against the original source text.
4. Writes the prepared email to an encrypted outbox before sending through Resend with a stable idempotency key so interrupted runs retry safely without emailing twice.
5. Skips sending altogether when nothing clears the materiality threshold.

## Corrections at the same URL

A publisher can put a camera on hold without changing the headline or publication date. Each review records a SHA256 fingerprint of the visible text, the publisher, publication and observation times, the previous fingerprint and the revision count. Formatting and spacing changes do not trigger a briefing. A change to the text gets a new delivery identity and enters selection as a revision, even when the headline still matches an earlier event.

For older reviews that contain only a link, the service takes the baseline from the cached article. If no copy exists, the first observation establishes the baseline without sending the archive. A correction that predates that observation cannot be distinguished from the original.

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

## Inspect and resolve the outbox

Set `DATA_DIR` to the directory containing `state.json`. It defaults to `./data`. Inspection reads only delivery metadata. It needs no encryption key, makes no network requests and leaves the file unchanged.

```bash
dotnet run -- --inspect-outbox
dotnet run --no-launch-profile -- --inspect-outbox --json
```

The report shows pending entries and recent outcomes with their times, reasons and idempotency keys. An ambiguous submission may already have reached the provider. Before 24 hours have elapsed since preparation, `--deliver-pending` reuses the exact encrypted message and key. At 24 hours replay stops. An accepted message is checked for status instead of submitted again. Complaints, bounces and terminal failures block automatic retries.

An expired ambiguous entry pauses all later digests until you resolve it with `--resolve-expired`. Check the provider record first. Replace `KEY` with the exact key from inspection and choose one command:

```bash
dotnet run -- --resolve-expired KEY --resolution confirmed-delivered --note "Confirmed in provider history"
dotnet run -- --resolve-expired KEY --resolution abandoned
```

Both choices require the original `OUTBOX_ENCRYPTION_KEY`. Both retire the payload and keep the items reviewed without sending mail. Only `confirmed-delivered` counts as a delivered digest. The audit record keeps the decision, time and optional encrypted note. Inspection never prints the note.

## Why one writer

The scheduled job commits `data/state.json`. It replaces the file atomically so readers see a complete snapshot. Two writers could each load the same snapshot and overwrite each other's reviews or delivery decisions. Pause the job before resolving an entry by hand and commit the updated `data/state.json` before resuming it. Use a separate data directory for experiments.

## Configuration

Scheduled runs use `.github/workflows/daily-digest.yml`. Set the feed list, addresses and delivery keys through `RSS_FEEDS`, `MAIL_TO`, `MAIL_FROM`, `RESEND_API_KEY` and `OUTBOX_ENCRYPTION_KEY`. Keep the storage key stable and separate from the provider key.

## License

MIT
