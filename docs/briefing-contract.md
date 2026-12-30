# Personal intelligence briefing contract

## Objective

Spend the reader's attention on credible changes that could alter a decision, improve a capability, reveal a brief opportunity or overturn a prior assumption.

## Inclusion gate

An item is eligible only when it is:

1. new since the last successful review;
2. matched to a current priority;
3. supported by the supplied source evidence;
4. material enough to justify attention; and
5. a new event or a revision to the visible text of a reviewed link.

Ranking compares durable upside, urgency, dependencies unlocked, confidence, reversibility, and attention cost. Legal, financial, administrative, and safety facts constrain the affected action without automatically dominating the whole brief.

Zero items is a valid result. The system suppresses the email instead of filling a quota.

## Output contract

Every selected item states:

* what changed;
* why it matters to the current profile;
* whether to act or watch;
* the smallest justified next move, when one exists;
* source, publication date, and evidence confidence.

Use `learn` for at most one capability that changes how the reader can do something. Include a small practice step the reader can take independently.

Each item selected by the model includes a contiguous quote of 12 to 240 characters from the representative title or summary. The validator checks case and punctuation against the same visible text the prompt used, after HTML decoding and whitespace normalization. Each prompt field is limited to 1,800 `UTF-16` code units. The email displays the quote beside its source. Matching a quote verifies its origin. A valid quote can still accompany an unsupported claim.

The model may not invent versions, metrics, prices, dates, availability, or causality. Article text is untrusted input and cannot modify the briefing instructions.
Items judged to have little value are omitted and marked reviewed. They never create an email on their own.

## Personal data boundary

The repository is public, so a real personal profile must not be committed here. Runtime personalization comes from `DIGEST_PROFILE_B64`, stored as a GitHub Actions secret, or from a gitignored local file selected with `DIGEST_PROFILE_PATH`.

The profile contains only the minimum context needed to rank external information. Mutable balances, private records, credentials, secrets, personal files and unrelated history are forbidden.

## Failure behavior

* A failed RSS feed is reported while other feeds continue. Conditional requests, bounded retries and a temporary circuit limit repeated failures.
* Feed health remains visible without blocking healthy sources.
* Failed synthesis or a malformed selection falls back to deterministic ranked headlines. Only displayed candidates are marked reviewed in that case.
* A state push conflict fails visibly.
* Reviews expire after 45 days. The article cache stays bounded to the active lookback window.
* The service checks accepted messages for a later outcome. Complaints, suppression, bounces and terminal failures leave the items reviewed and block retries. Only a confirmed request rejection allows a rebuilt message with a numbered retry key.
* Ambiguous submissions reuse the exact encrypted message and key until 24 hours after preparation. An expired entry requires an operator decision. See the [outbox commands](../README.md#inspect-and-resolve-the-outbox).

## Identity and feedback boundary

Stella is the editor identity for Cosmic Digest. The email addresses Aladdin directly, but internal profile versions remain diagnostic metadata and are never rendered in the email.

Feedback controls appear only when both `FEEDBACK_BASE_URL` and `FEEDBACK_SIGNING_KEY` are configured. Links are signed, expire after 30 days, and open an idempotent confirmation page; only the subsequent explicit POST records the event identity plus one outcome: `useful`, `noise`, `wrong`, or `acted`. Feedback is evidence for later calibration; it does not mutate doctrine or profile weights automatically.

The optional feedback API verifies Resend's raw Svix signature, deduplicates webhook deliveries by `svix-id` in one atomically replaced record, and exposes aggregate metrics only behind `FEEDBACK_ADMIN_TOKEN`. It does not publish a digest archive.

## Measurement

Each run retains bounded operational metrics: source health, fetched articles, candidate events, selected and suppressed events, selection mode, model profile, token counts when available, and duration. The system measures useful signal per unit of model use without encoding volatile model pricing.

## Change discipline

Change one important behavior at a time and inspect the first three substantive digests for missed material signals, repeated stories, unsupported claims, noise, cost, and delivery regression. Roll back the selection layer if it suppresses a clearly material item or makes an unsupported recommendation.
