using System.Text.Json;

public sealed class StateStoreTests
{
    [Theory]
    [InlineData("2000-01-01T12:00:00Z", 4)]
    [InlineData("2040-01-01T12:00:00Z", 7)]
    public void AppendNews_applies_retention_to_incoming_and_cached_articles_using_the_supplied_time(
        string timestamp, int keepDays)
    {
        var now = DateTimeOffset.Parse(timestamp);
        var cutoff = now.AddDays(-keepDays);
        var state = new StateOfWorld
        {
            CacheNews = new List<NewsItem>
            {
                new("Expired cached", "https://example.com/expired-cached", cutoff.AddTicks(-1), "Example"),
                new("Cached at cutoff", "https://example.com/cached", cutoff, "Example")
            }
        };
        var incoming = new[]
        {
            new NewsItem("Expired incoming", "https://example.com/expired-incoming", cutoff.AddTicks(-1), "Example"),
            new NewsItem("Incoming at cutoff", "https://example.com/incoming", cutoff, "Example"),
            new NewsItem("Latest", "https://example.com/latest", now, "Example")
        };

        StateStore.AppendNews(state, incoming, keepDays, now);

        Assert.Equal(3, state.CacheNews.Count);
        Assert.Equal("https://example.com/latest", state.CacheNews[0].Link);
        Assert.Contains(state.CacheNews, item => item.Link == "https://example.com/cached");
        Assert.Contains(state.CacheNews, item => item.Link == "https://example.com/incoming");
        Assert.DoesNotContain(state.CacheNews, item => item.Link.Contains("expired", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_article_identity_survives_encryption_review_and_retry_completion()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        const string key = "query-identity-test-key";
        var first = new NewsItem("Compiler 4.0 released", "https://example.com/news?docid=Private-A", now, "Example");
        var second = new NewsItem("Compiler 5.0 released", "https://example.com/news?docid=private-a", now, "Example");
        var firstCandidate = new ScoredArticle(first, 5, new[] { "Compiler" }, "compiler-4");
        var state = new StateOfWorld();
        StateStore.AppendNews(state, new[] { first, second }, now: now);
        StateStore.MarkReviewed(state, new[] { firstCandidate }, new[] { firstCandidate }, now);
        StateStore.QueueDeliveryRetries(state, new[] { first, second }, now);

        var serialized = StateStore.SerializeForStorage(state, key);
        Assert.DoesNotContain("docid", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("Private-A", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("private-a", serialized, StringComparison.Ordinal);
        var restored = StateStore.DeserializeFromStorage(serialized, key);
        var profile = new BriefingProfile
        {
            MinimumScore = 0,
            Priorities = new List<BriefingPriority>
            {
                new() { Name = "Compiler", Weight = 5, Signals = new List<string> { "Compiler" } }
            }
        };

        var remaining = ArticleSelector.Rank(
            restored.CacheNews, profile, restored.ReviewedArticles.Select(item => item.Link), now, now.AddHours(-1));
        Assert.Equal(second.Link, Assert.Single(remaining).Article.Link);
        StateStore.CompleteDeliveryRetries(restored, new[] { firstCandidate });
        Assert.Equal(second.Link, Assert.Single(restored.DeliveryRetries).Article.Link);
    }


    [Fact]
    public void MarkReviewed_records_included_and_filtered_candidates()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var included = new NewsItem("Included", "https://example.com/a?utm_source=rss", now, "Example");
        var filtered = new NewsItem("Filtered", "https://example.com/b", now, "Example");
        var state = new StateOfWorld();

        var includedCandidate = new ScoredArticle(included, 5, new[] { "Backend" }, "event-a");
        var filteredCandidate = new ScoredArticle(filtered, 4, new[] { "Backend" }, "event-b");

        StateStore.MarkReviewed(state, new[] { includedCandidate, filteredCandidate }, new[] { includedCandidate }, now);

        Assert.Equal(2, state.ReviewedArticles.Count);
        Assert.True(state.ReviewedArticles.Single(item => item.Link.EndsWith("/a")).Included);
        Assert.False(state.ReviewedArticles.Single(item => item.Link.EndsWith("/b")).Included);
        Assert.True(state.ReviewedEvents.Single(item => item.EventKey == "event-a").Included);
        Assert.False(state.ReviewedEvents.Single(item => item.EventKey == "event-b").Included);
    }

    [Fact]
    public void PruneReviewed_removes_expired_links_before_selection()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var state = new StateOfWorld
        {
            ReviewedArticles = new List<ReviewedArticle>
            {
                new("https://example.com/expired", now.AddDays(-46), true),
                new("https://example.com/current", now.AddDays(-44), true)
            },
            ReviewedEvents = new List<ReviewedEvent>
            {
                new("expired", now.AddDays(-46), true, "Expired"),
                new("current", now.AddDays(-44), true, "Current")
            }
        };

        StateStore.PruneReviewed(state, now);

        var remaining = Assert.Single(state.ReviewedArticles);
        Assert.Equal("https://example.com/current", remaining.Link);
        Assert.Equal("current", Assert.Single(state.ReviewedEvents).EventKey);
    }

    [Fact]
    public void Migration_cutoff_persists_until_it_falls_outside_the_lookback()
    {
        var lastDigest = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var state = new StateOfWorld { LastDigestUtc = lastDigest };

        var firstCutoff = StateStore.ResolveCandidateCutoff(state, lastDigest.AddHours(1), 36);
        state.ReviewedArticles.Add(new ReviewedArticle("https://example.com/new", lastDigest.AddHours(1), true));
        var nextCutoff = StateStore.ResolveCandidateCutoff(state, lastDigest.AddHours(24), 36);
        var expiredCutoff = StateStore.ResolveCandidateCutoff(state, lastDigest.AddHours(40), 36);

        Assert.Equal(lastDigest.AddHours(-3), firstCutoff);
        Assert.Equal(lastDigest.AddHours(-3), nextCutoff);
        Assert.Equal(lastDigest.AddHours(4), expiredCutoff);
        Assert.Null(state.LegacyMigrationNotBeforeUtc);
    }

    [Fact]
    public void Feed_health_resets_on_success_and_accumulates_real_failures()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var source = new BriefingSource { Name = "Example", Url = "https://example.com/feed" };
        var state = new StateOfWorld();

        StateStore.UpdateFeedHealth(state, new[]
        {
            new FeedFetchResult(source, "failed", Array.Empty<NewsItem>(), Error: "timeout")
        }, now);
        StateStore.UpdateFeedHealth(state, new[]
        {
            new FeedFetchResult(source, "failed", Array.Empty<NewsItem>(), Error: "timeout")
        }, now.AddMinutes(1));

        Assert.Equal(2, Assert.Single(state.FeedHealth).ConsecutiveFailures);

        StateStore.UpdateFeedHealth(state, new[]
        {
            new FeedFetchResult(source, "not_modified", Array.Empty<NewsItem>(), ETag: "\"v1\"")
        }, now.AddMinutes(2));

        var health = Assert.Single(state.FeedHealth);
        Assert.Equal(0, health.ConsecutiveFailures);
        Assert.Null(health.LastError);
        Assert.Equal("\"v1\"", health.ETag);
        Assert.Equal(SourceIdentity.ForUrl(source.Url), health.Url);
    }

    [Fact]
    public void Failed_pending_delivery_restores_only_its_reviewed_items()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var state = new StateOfWorld();
        var failed = new ScoredArticle(
            new NewsItem("OpenAI agent release", "https://example.com/failed", now, "Example"),
            5,
            new[] { "AI" },
            "event-failed");
        var delivered = new ScoredArticle(
            new NewsItem("Cloud platform release", "https://example.com/delivered", now, "Example"),
            5,
            new[] { "Cloud" },
            "event-delivered");
        var rejected = new ScoredArticle(
            new NewsItem("Rejected candidate", "https://example.com/rejected", now, "Example"),
            4,
            new[] { "AI" },
            "event-rejected");
        StateStore.MarkReviewed(state, new[] { failed, rejected }, new[] { failed }, now, "email-failed");
        StateStore.MarkReviewed(state, new[] { delivered }, new[] { delivered }, now.AddMinutes(1), "email-delivered");

        var failure = new DeliveryAttempt(
            "email-failed",
            now,
            "Cosmic Digest",
            "request_rejected",
            now,
            IncludedItems: new[] { failed.Article });
        var changed = StateStore.RestoreEligibilityForFailedDelivery(
            state,
            failure,
            now.AddMinutes(2));

        Assert.True(changed);
        Assert.DoesNotContain(state.ReviewedEvents, item => item.EventKey == "event-failed");
        Assert.DoesNotContain(state.ReviewedArticles, item => item.Link.EndsWith("/failed"));
        Assert.Contains(state.ReviewedEvents, item => item.EventKey == "event-rejected" && !item.Included);
        Assert.Contains(state.ReviewedArticles, item => item.Link.EndsWith("/rejected") && !item.Included);
        Assert.Contains(state.ReviewedEvents, item => item.EventKey == "event-delivered");
        Assert.Contains(state.ReviewedArticles, item => item.Link.EndsWith("/delivered"));
        Assert.Equal(failed.Article, Assert.Single(state.DeliveryRetries).Article);
    }

    [Fact]
    public void Terminal_history_retention_preserves_pending_delivery_for_failure_reconciliation()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var candidate = new ScoredArticle(
            new NewsItem("Pending story", "https://example.com/pending", now, "Example"),
            5, new[] { "AI" }, "event-pending");
        var state = new StateOfWorld();
        StateStore.MarkReviewed(state, new[] { candidate }, new[] { candidate }, now, "email-pending");
        StateStore.RecordDelivery(state, new DeliveryAttempt(
            "email-pending", now, "Digest", "accepted", now,
            IncludedItems: new[] { candidate.Article }));
        for (var index = 1; index <= 46; index++)
        {
            StateStore.RecordDelivery(state, new DeliveryAttempt(
                $"delivered-{index}", now.AddMinutes(index), "Digest",
                "delivered", now.AddMinutes(index)));
        }

        var restored = StateStore.DeserializeFromStorage(
            StateStore.SerializeForStorage(state, "synthetic-retention-key"), "synthetic-retention-key");
        var pending = Assert.Single(restored.Deliveries, item => ResendDeliveryStatus.IsPending(item.Status));
        Assert.Equal("email-pending", pending.EmailId);
        Assert.Equal(45, restored.Deliveries.Count(item => ResendDeliveryStatus.IsTerminal(item.Status)));
        Assert.DoesNotContain(restored.Deliveries, item => item.EmailId == "delivered-1");
        Assert.Contains(restored.Deliveries, item => item.EmailId == "delivered-46");

        var failure = pending with { Status = "bounced", StatusAtUtc = now.AddHours(1) };
        StateStore.RecordDelivery(restored, failure);
        Assert.False(StateStore.RestoreEligibilityForFailedDelivery(restored, failure, now.AddHours(1)));
        Assert.Equal(candidate.Article.Link, Assert.Single(restored.ReviewedArticles).Link);
        Assert.Single(restored.ReviewedEvents);
        Assert.Empty(restored.DeliveryRetries);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Legacy_state_rejects_malformed_protected_links_instead_of_discarding_articles(
        bool retry, bool invalidBase64)
    {
        const string key = "synthetic-legacy-key";
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var envelope = DurableSecretProtection.Protect("https://example.com/legacy-story", key)!;
        var brokenLink = invalidBase64 ? envelope + "!" : envelope[..^1];
        var article = new NewsItem("Legacy story", brokenLink, now, "Example");
        var state = new StateOfWorld();
        if (retry)
            state.DeliveryRetries.Add(new DeliveryRetryItem(article, now));
        else
            state.CacheNews.Add(article);

        var serialized = JsonSerializer.Serialize(state);
        Assert.Throws<InvalidOperationException>(() => StateStore.DeserializeFromStorage(serialized, key));
    }

    [Fact]
    public void Completed_delivery_removes_its_item_from_the_retry_queue()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var article = new NewsItem(
            "OpenAI agent release",
            "https://example.com/retry?utm_source=rss",
            now.AddDays(-3),
            "Example");
        var state = new StateOfWorld();
        StateStore.QueueDeliveryRetries(state, new[] { article }, now);
        var delivered = new ScoredArticle(
            article with { Link = "https://example.com/retry" },
            5,
            new[] { "AI" },
            EventIdentity.KeyFor(article));

        StateStore.CompleteDeliveryRetries(state, new[] { delivered });

        Assert.Empty(state.DeliveryRetries);
    }

    [Fact]
    public void Retry_queue_never_silently_evicts_undelivered_work_at_fifty_items()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var state = new StateOfWorld();
        var articles = Enumerable.Range(0, 75)
            .Select(index => new NewsItem(
                $"Retry {index}",
                $"https://example.com/retry-{index}",
                now,
                "Example"))
            .ToList();

        StateStore.QueueDeliveryRetries(state, articles, now);

        Assert.Equal(75, state.DeliveryRetries.Count);
        Assert.Contains(state.DeliveryRetries, item => item.Article.Link.EndsWith("retry-0"));
        Assert.Contains(state.DeliveryRetries, item => item.Article.Link.EndsWith("retry-74"));
    }

    [Fact]
    public void Authenticated_feed_url_is_absent_from_all_durable_article_and_health_metadata()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        const string secret = "ultra-secret-token";
        var source = new BriefingSource
        {
            Name = "Private feed name",
            Url = $"https://private.example/feed?token={secret}"
        };
        var article = new NewsItem(
            "Private source public story",
            "https://public.example/story",
            now,
            source.Name,
            "Summary",
            source.Url);
        var scored = new ScoredArticle(article, 5, new[] { "AI" }, "event-private");
        var state = new StateOfWorld();

        StateStore.AppendNews(state, new[] { article }, now: now);
        StateStore.UpdateFeedHealth(state, new[]
        {
            new FeedFetchResult(source, "ok", new[] { article }, ETag: "\"v1\"")
        }, now);
        StateStore.QueueDeliveryRetries(state, new[] { article }, now);
        StateStore.RecordDelivery(state, new DeliveryAttempt(
            "email-1",
            now,
            "Cosmic Digest",
            "accepted",
            now,
            IncludedItems: new[] { article }));
        DigestIdempotency.Prepare(
            state,
            new[] { scored },
            new[] { scored },
            now,
            "stable-outbox-key",
            new PendingEmailPayload("from", "to", "subject", "text", "html"));

        var serialized = JsonSerializer.Serialize(state);
        Assert.DoesNotContain(secret, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(source.Url, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(source.Name, serialized, StringComparison.Ordinal);
        Assert.Contains(SourceIdentity.ForUrl(source.Url), serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void Not_modified_feed_preserves_the_last_observed_item_count()
    {
        var now = DateTimeOffset.Parse("2026-09-03T12:00:00Z");
        var source = new BriefingSource { Name = "Example", Url = "https://example.com/feed" };
        var state = new StateOfWorld
        {
            FeedHealth = new List<FeedHealthState>
            {
                new() { Name = source.Name, Url = source.Url, LastItemCount = 7 }
            }
        };

        StateStore.UpdateFeedHealth(state, new[]
        {
            new FeedFetchResult(source, "not_modified", Array.Empty<NewsItem>(), ETag: "\"v2\"")
        }, now);

        var health = Assert.Single(state.FeedHealth);
        Assert.Equal(7, health.LastItemCount);
        Assert.Equal("\"v2\"", health.ETag);
    }
}
