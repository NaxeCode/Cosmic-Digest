using System.Diagnostics;

public sealed class DigestRunner(DigestStateFile file, TimeProvider clock, IDeliveryTransport? transport)
{
    public async Task<int> RunAsync(string sender, string? recipient, bool prepareOnly = false,
        bool deliverPendingOnly = false, bool enableSummary = false, BriefingProfile? profile = null,
        HttpClient? feedClient = null)
    {
        var timer = Stopwatch.StartNew();
        var state = file.Load();
        var coordinator = transport is null ? null : new DeliveryCoordinator(clock, transport);
        if (coordinator is not null && await coordinator.ReconcileAsync(state))
            file.Save(state);

        if (state.PendingDigestSends.Count == 0)
        {
            if (deliverPendingOnly)
            {
                Console.WriteLine("No pending digest is waiting for delivery.");
                return 0;
            }
            if (coordinator is null || string.IsNullOrWhiteSpace(recipient))
            {
                Console.Error.WriteLine("Missing RESEND_API_KEY or MAIL_TO.");
                return 1;
            }
            if (!await PrepareAsync(state, profile ?? BriefingProfileLoader.Load(), feedClient,
                sender, recipient, enableSummary, timer))
                return 0;
        }

        if (prepareOnly || coordinator is null)
        {
            var pending = state.PendingDigestSends.MinBy(item => item.PreparedAtUtc)!;
            if (DigestIdempotency.ExpireIfNeeded(pending, clock.GetUtcNow()))
            {
                file.Save(state);
                return Report(pending.Transition);
            }
            if (coordinator is null)
            {
                Console.Error.WriteLine("A pending digest requires RESEND_API_KEY.");
                return 1;
            }
            Console.WriteLine("A digest is ready in the durable outbox. No delivery attempted.");
            return 0;
        }

        return Report(await coordinator.DispatchAsync(state, file.EncryptionKey, file.Save));
    }

    private static int Report(DeliveryTransition transition)
    {
        var success = transition.State is DeliveryState.Accepted or DeliveryState.Delivered;
        var output = success ? Console.Out : Console.Error;
        output.WriteLine($"Delivery: {transition.State} ({transition.Reason}).");
        if (transition.State == DeliveryState.Expired)
            output.WriteLine("Automatic replay stopped. Use --inspect-outbox and --resolve-expired.");
        return success ? 0 : 1;
    }

    private async Task<bool> PrepareAsync(StateOfWorld state, BriefingProfile profile, HttpClient? feedClient,
        string sender, string recipient, bool enableSummary, Stopwatch timer)
    {
        var now = clock.GetUtcNow();
        StateStore.PruneReviewed(state, now);
        var ingestion = await RssIngestor.FetchAsync(profile.Sources, state.FeedHealth, now,
            profile.FeedCircuitFailureThreshold, profile.FeedCircuitHours, feedClient);
        StateStore.UpdateFeedHealth(state, ingestion.Feeds, now);
        var keepDays = Math.Max(4, (int)Math.Ceiling(profile.LookbackHours / 24d) + 1);
        StateStore.AppendNews(state, ingestion.Articles, keepDays, now);
        var candidates = ArticleSelector.Rank(ingestion.Articles, profile, state, now);
        var metrics = new RunMetrics
        {
            RunAtUtc = now,
            FeedCount = ingestion.Feeds.Count,
            HealthyFeedCount = ingestion.Feeds.Count(feed => feed.IsHealthy),
            FetchedArticleCount = ingestion.Articles.Count,
            CandidateEventCount = candidates.Count
        };
        Console.WriteLine($"Sources healthy: {metrics.HealthyFeedCount}/{metrics.FeedCount}; fetched articles: {metrics.FetchedArticleCount}; candidates: {candidates.Count}.");
        var briefing = candidates.Count == 0 ? new BriefingDocument()
            : await SelectAsync(profile, candidates, metrics, enableSummary);
        var displayed = DigestComposer.DisplayedCandidates(candidates, briefing);
        var reviewed = ReviewPolicy.CandidatesToMarkReviewed(candidates, displayed, metrics.SelectionMode == "ai",
            state.DeliveryRetries.Select(item => EventIdentity.KeyFor(item.Article)));
        metrics.SelectedEventCount = displayed.Count;
        metrics.SuppressedEventCount = Math.Max(0, reviewed.Count - displayed.Count);
        if (displayed.Count == 0)
        {
            if (reviewed.Count > 0)
                StateStore.MarkReviewed(state, reviewed, displayed, now);
            metrics.DurationMilliseconds = timer.ElapsedMilliseconds;
            StateStore.RecordRun(state, metrics);
            state.LastRunUtc = now;
            file.Save(state);
            Console.WriteLine("No material new developments; email suppressed.");
            return false;
        }

        var payload = new PendingEmailPayload(sender, recipient, DigestComposer.BuildSubject(profile, briefing),
            DigestComposer.BuildMarkdown(profile, candidates, briefing, now),
            DigestComposer.BuildHtml(profile, candidates, briefing, now));
        metrics.DurationMilliseconds = timer.ElapsedMilliseconds;
        DigestIdempotency.Prepare(state, reviewed, displayed, clock.GetUtcNow(), file.EncryptionKey, payload, metrics);
        file.Save(state);
        return true;
    }

    private static async Task<BriefingDocument> SelectAsync(BriefingProfile profile,
        IReadOnlyList<ScoredArticle> candidates, RunMetrics metrics, bool enableSummary)
    {
        if (enableSummary)
        {
            try
            {
                var result = await NewsAi.BuildBriefingAsync(profile, candidates);
                metrics.SelectionMode = "ai";
                metrics.Model = result.Model;
                metrics.ReasoningEffort = result.ReasoningEffort;
                metrics.InputTokens = result.InputTokens;
                metrics.OutputTokens = result.OutputTokens;
                return result.Briefing;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Briefing unavailable, using deterministic fallback: {ex.GetType().Name}.");
                metrics.SelectionMode = "deterministic_fallback";
            }
        }
        return NewsAi.BuildDeterministicFallback(profile, candidates);
    }
}
