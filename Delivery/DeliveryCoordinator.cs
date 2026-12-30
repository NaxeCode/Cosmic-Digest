using System.Text.Json.Serialization;

[JsonConverter(typeof(JsonStringEnumConverter<DeliveryState>))]
public enum DeliveryState
{
    Prepared, Accepted, Delivered, Retryable, Suppressed, Complained, Ambiguous, Expired, Resolved
}

[JsonConverter(typeof(JsonStringEnumConverter<DeliveryReason>))]
public enum DeliveryReason
{
    PayloadPrepared, SubmissionStarted, ResponseUnavailable, ReplayWindowElapsed,
    ProviderAccepted, ProviderDelivered, RequestRejected, RecipientSuppressed,
    RecipientComplained, Bounced, Failed, Canceled, ConfirmedDelivered, Abandoned
}

public readonly record struct DeliveryTransition(DeliveryState State, DeliveryReason Reason)
{
    public static DeliveryTransition FromProvider(string status) => status switch
    {
        "delivered" => new(DeliveryState.Delivered, DeliveryReason.ProviderDelivered),
        "request_rejected" => new(DeliveryState.Retryable, DeliveryReason.RequestRejected),
        "complained" => new(DeliveryState.Complained, DeliveryReason.RecipientComplained),
        "suppressed" => new(DeliveryState.Suppressed, DeliveryReason.RecipientSuppressed),
        "bounced" => new(DeliveryState.Suppressed, DeliveryReason.Bounced),
        "failed" => new(DeliveryState.Suppressed, DeliveryReason.Failed),
        "canceled" or "cancelled" => new(DeliveryState.Suppressed, DeliveryReason.Canceled),
        _ => new(DeliveryState.Accepted, DeliveryReason.ProviderAccepted)
    };
}

public interface IDeliveryTransport
{
    Task<ResendSendResult> SendAsync(PendingEmailPayload payload, string key, CancellationToken token);
    Task<string?> GetStatusAsync(string emailId, CancellationToken token);
}

public sealed class DeliveryCoordinator(TimeProvider clock, IDeliveryTransport transport)
{
    public async Task<DeliveryTransition> DispatchAsync(
        StateOfWorld state, string encryptionKey, Action<StateOfWorld> save, CancellationToken token = default)
    {
        var pending = state.PendingDigestSends.MinBy(item => item.PreparedAtUtc)
            ?? throw new InvalidOperationException("No digest is pending.");
        var started = clock.GetUtcNow();
        if (DigestIdempotency.ExpireIfNeeded(pending, started))
        {
            save(state);
            return pending.Transition;
        }
        if (DigestIdempotency.IsBlocked(state, pending))
        {
            DigestIdempotency.Complete(state, pending.IdempotencyKey);
            save(state);
            return new(DeliveryState.Suppressed, DeliveryReason.RecipientSuppressed);
        }

        var payload = DigestIdempotency.DecryptPayload(pending, encryptionKey);
        if (!pending.ReviewedItems.Any(item => item.Included))
            throw new InvalidOperationException("The outbox has no included items.");

        // A process exit after this checkpoint cannot distinguish a lost request from a lost reply.
        pending.Transition = new(DeliveryState.Ambiguous, DeliveryReason.SubmissionStarted);
        pending.StatusAtUtc = started;
        save(state);
        if (DigestIdempotency.ExpireIfNeeded(pending, clock.GetUtcNow()))
        {
            save(state);
            return pending.Transition;
        }
        ResendSendResult result;
        try
        {
            result = await transport.SendAsync(payload, pending.IdempotencyKey, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            pending.Transition = new(DeliveryState.Ambiguous, DeliveryReason.ResponseUnavailable);
            pending.StatusAtUtc = clock.GetUtcNow();
            DigestIdempotency.ExpireIfNeeded(pending, pending.StatusAtUtc.Value);
            save(state);
            return pending.Transition;
        }

        var now = clock.GetUtcNow();
        var displayed = DigestIdempotency.ReviewedCandidates(pending, included: true);
        var delivery = new DeliveryAttempt(result.EmailId, started, "Cosmic Digest",
            result.Status, now, pending.IdempotencyKey, displayed.Select(item => item.Article).ToList(),
            pending.EventKeys);
        StateStore.RecordDelivery(state, delivery);
        Close(state, pending, displayed, now, result.EmailId, delivery.Transition.State);
        if (delivery.Transition.State == DeliveryState.Retryable)
            StateStore.RestoreEligibilityForFailedDelivery(state, delivery, now);
        save(state);
        return delivery.Transition;
    }

    public async Task<bool> ReconcileAsync(StateOfWorld state, CancellationToken token = default)
    {
        var changed = false;
        foreach (var attempt in state.Deliveries.Where(item => ResendDeliveryStatus.IsPending(item.Status)).ToList())
        {
            string? latest;
            try
            {
                latest = await transport.GetStatusAsync(attempt.EmailId, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Delivery status unavailable: {ex.GetType().Name}.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(latest) || latest == attempt.Status)
                continue;

            var update = attempt with { Status = latest, StatusAtUtc = clock.GetUtcNow() };
            StateStore.RecordDelivery(state, update);
            if (update.Transition.State == DeliveryState.Retryable)
                StateStore.RestoreEligibilityForFailedDelivery(state, update, update.StatusAtUtc);
            changed = true;
        }
        return changed;
    }

    internal static bool ResolveExpired(StateOfWorld state, string key, string resolution, string? note, DateTimeOffset now)
    {
        var pending = state.PendingDigestSends.SingleOrDefault(item => item.IdempotencyKey == key);
        if (pending is null || !DigestIdempotency.ExpireIfNeeded(pending, now))
            return false;

        var audit = new OutboxResolution(key, pending.PreparedAtUtc, pending.StatusAtUtc ?? now, now, resolution, note);
        state.OutboxResolutions.Add(audit);
        state.BlockedDeliveryIdentities.Add(key);
        var displayed = DigestIdempotency.ReviewedCandidates(pending, included: true);
        Close(state, pending, displayed, now, null,
            audit.Transition.Reason == DeliveryReason.ConfirmedDelivered ? DeliveryState.Delivered : DeliveryState.Resolved);
        return true;
    }

    private static void Close(StateOfWorld state, PendingDigestSend pending, IReadOnlyList<ScoredArticle> displayed,
        DateTimeOffset now, string? emailId, DeliveryState outcome)
    {
        var reviewed = DigestIdempotency.ReviewedCandidates(pending);
        DigestIdempotency.Complete(state, pending.IdempotencyKey);
        // A rejected request never replaced the previous review of an included correction.
        var committed = outcome == DeliveryState.Retryable
            ? DigestIdempotency.ReviewedCandidates(pending, included: false)
            : reviewed;
        StateStore.MarkReviewed(state, committed, displayed, now, emailId, pending.PreparedAtUtc);
        StateStore.CompleteDeliveryRetries(state, displayed);
        StateStore.RecordRun(state, pending.PreparedMetrics ?? new RunMetrics
        {
            RunAtUtc = pending.PreparedAtUtc,
            CandidateEventCount = reviewed.Count,
            SelectedEventCount = displayed.Count,
            SuppressedEventCount = reviewed.Count - displayed.Count,
            SelectionMode = "outbox_replay"
        });
        state.LastRunUtc = now;
        if (outcome is DeliveryState.Accepted or DeliveryState.Delivered or DeliveryState.Complained)
            state.LastDigestUtc = now;
    }
}
