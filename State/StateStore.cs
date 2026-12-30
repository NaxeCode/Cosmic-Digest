// StateStore.cs
using System.Text.Json;
using System.Text.Json.Serialization;

public static class StateStore
{
    private const int CurrentProtectionVersion = 2;
    static readonly JsonSerializerOptions J = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
    private static readonly JsonSerializerOptions ReadOptions = new(J)
    {
        Converters = { new ReviewedArticleReader() }
    };

    private sealed class ReviewedArticleReader : JsonConverter<ReviewedArticle>
    {
        public override ReviewedArticle Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String
                ? new(reader.GetString()!, default, true)
                : JsonSerializer.Deserialize<ReviewedArticle>(ref reader, J)!;

        public override void Write(Utf8JsonWriter writer, ReviewedArticle value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, J);
    }

    public static StateOfWorld DeserializeFromStorage(
        string json,
        string? protectionKey)
    {
        var state = JsonSerializer.Deserialize<StateOfWorld>(json, ReadOptions) ?? new StateOfWorld();
        state.CacheNews ??= new();
        state.ReviewedArticles ??= new();
        state.ReviewedEvents ??= new();
        state.FeedHealth ??= new();
        state.Deliveries ??= new();
        state.PendingDigestSends ??= new();
        foreach (var pending in state.PendingDigestSends)
        {
            pending.EventKeys ??= new();
            pending.EventTitles ??= new();
            pending.PayloadNonce ??= "";
            pending.PayloadCiphertext ??= "";
            pending.PayloadTag ??= "";
            pending.ReviewedItems ??= new();
            foreach (var item in pending.ReviewedItems)
            {
                item.ArticleIdentity ??= "";
                item.EventKeys ??= new();
                item.EventTitles ??= new();
            }
        }
        state.DeliveryRetries ??= new();
        state.RecentRuns ??= new();
        if (state.ProtectionVersion < 0 || state.ProtectionVersion > CurrentProtectionVersion)
            throw new InvalidOperationException("The durable state protection version is not supported.");
        if (state.ProtectionVersion == 0
            && !RestoreLegacyProtectedDurableContent(state, protectionKey))
        {
            throw new InvalidOperationException(
                "Legacy durable state contains an encrypted envelope that cannot be authenticated. " +
                "Restore the correct OUTBOX_ENCRYPTION_KEY before running again.");
        }
        if (state.ProtectionVersion == 1
            && !RestoreVersionOneDurableContent(state, protectionKey))
        {
            throw new InvalidOperationException(
                "Version-1 durable state cannot be authenticated. " +
                "Restore the correct OUTBOX_ENCRYPTION_KEY before running again.");
        }
        if (state.ProtectionVersion == CurrentProtectionVersion
            && !RestoreProtectedDurableContent(state, protectionKey))
        {
            throw new InvalidOperationException(
                "Durable state decryption failed. Restore the correct OUTBOX_ENCRYPTION_KEY before running again.");
        }
        SanitizeDurableSourceMetadata(state);
        SeedMissingRevisions(state, state.CacheNews, state.LastRunUtc);
        foreach (var delivery in state.Deliveries)
            RememberTerminalFailure(state, delivery);
        state.DeliveryRetries.RemoveAll(item => state.BlockedDeliveryIdentities.Contains(EventIdentity.KeyFor(item.Article)));
        return state;
    }

    public static string SerializeForStorage(
        StateOfWorld state,
        string? protectionKey)
    {
        SanitizeDurableSourceMetadata(state);
        if (string.IsNullOrWhiteSpace(protectionKey)
            && HasContentRequiringProtection(state))
        {
            throw new InvalidOperationException(
                "OUTBOX_ENCRYPTION_KEY is required before durable feed state can be written.");
        }

        var storageState = JsonSerializer.Deserialize<StateOfWorld>(
            JsonSerializer.Serialize(state, J),
            J) ?? throw new InvalidOperationException("Unable to create a protected state snapshot.");
        ProtectDurableContent(storageState, protectionKey);
        storageState.ProtectionVersion = CurrentProtectionVersion;
        return JsonSerializer.Serialize(storageState, J);
    }

    public static void AppendNews(
        StateOfWorld s,
        IEnumerable<NewsItem> items,
        int keepDays = 4,
        DateTimeOffset? now = null)
    {
        var incoming = items.Select(SourceIdentity.PrepareForProtectedStorage).ToList();
        var observed = now ?? DateTimeOffset.UtcNow;
        SeedMissingRevisions(s, incoming, observed);
        var cutoff = observed.AddDays(-keepDays);
        // A publisher can keep or correct the original publication date. Prefer the live copy.
        var refreshed = incoming.Select(item => SourceIdentity.ArticleComparisonLink(item.Link))
            .ToHashSet(StringComparer.Ordinal);
        s.CacheNews = incoming
            .Concat(s.CacheNews.Where(item => !refreshed.Contains(SourceIdentity.ArticleComparisonLink(item.Link)))
                .Select(SourceIdentity.PrepareForProtectedStorage))
            .Where(item => item.Published >= cutoff)
            .Where(item => !string.IsNullOrWhiteSpace(item.Link))
            .GroupBy(item => SourceIdentity.ArticleComparisonLink(item.Link), StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(item => item.Published)
                .ThenByDescending(item => string.IsNullOrWhiteSpace(item.FeedUrl) ? 0 : 1)
                .First())
            .OrderByDescending(item => item.Published)
            .ToList();
    }

    private static void SeedMissingRevisions(
        StateOfWorld state, IReadOnlyList<NewsItem> articles, DateTimeOffset? observed)
    {
        if (articles.Count == 0 || !state.ReviewedArticles.Any(item => item.Revision is null))
            return;

        var byLink = articles.GroupBy(item => SourceIdentity.ArticleComparisonLink(item.Link), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(item => item.Published)!, StringComparer.Ordinal);
        for (var i = 0; i < state.ReviewedArticles.Count; i++)
        {
            var item = state.ReviewedArticles[i];
            if (item.Revision is null && byLink.TryGetValue(item.Link, out var article))
            {
                var at = observed ?? (item.ReviewedAtUtc == default ? article.Published : item.ReviewedAtUtc);
                state.ReviewedArticles[i] = item with { Revision = ContentRevision.Observe(article, at) };
            }
        }
    }

    public static void MarkReviewed(
        StateOfWorld state,
        IEnumerable<ScoredArticle> candidates,
        IEnumerable<ScoredArticle> included,
        DateTimeOffset reviewedAtUtc,
        string? deliveryEmailId = null,
        DateTimeOffset? observedAtUtc = null)
    {
        var includedLinks = included
            .Select(candidate => SourceIdentity.ArticleComparisonLink(candidate.Article.Link))
            .ToHashSet(StringComparer.Ordinal);
        var includedEvents = included
            .SelectMany(candidate => candidate.ReviewEventKeys)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidateList = candidates.ToList();

        state.ReviewedArticles.AddRange(candidateList.Select(candidate =>
        {
            var link = SourceIdentity.ArticleComparisonLink(candidate.Article.Link);
            return new ReviewedArticle(
                link,
                reviewedAtUtc,
                includedLinks.Contains(link),
                deliveryEmailId,
                candidate.Revision ?? ContentRevision.Observe(candidate.Article, observedAtUtc ?? reviewedAtUtc));
        }));
        state.ReviewedEvents.AddRange(candidateList.SelectMany(candidate =>
            ResolveEventIdentities(candidate)
                .Where(identity => !string.IsNullOrWhiteSpace(identity.EventKey))
                .Select(identity => new ReviewedEvent(
                    identity.EventKey,
                    reviewedAtUtc,
                    includedEvents.Contains(identity.EventKey),
                    identity.Title,
                    deliveryEmailId))));

        PruneReviewed(state, reviewedAtUtc);
    }

    public static void PruneReviewed(StateOfWorld state, DateTimeOffset now, int keepDays = 45)
    {
        var cutoff = now.AddDays(-keepDays);
        state.ReviewedArticles = state.ReviewedArticles
            .Select(item => item.ReviewedAtUtc == default ? item with { ReviewedAtUtc = now } : item)
            .Where(item => item.ReviewedAtUtc >= cutoff)
            .GroupBy(item => item.Link, StringComparer.Ordinal)
            .Select(group => group.OrderBy(item => item.ReviewedAtUtc).Last())
            .OrderByDescending(item => item.ReviewedAtUtc)
            .ToList();
        state.ReviewedEvents = state.ReviewedEvents
            .Where(item => item.ReviewedAtUtc >= cutoff)
            .Where(item => !string.IsNullOrWhiteSpace(item.EventKey))
            .GroupBy(item => item.EventKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.ReviewedAtUtc).First())
            .OrderByDescending(item => item.ReviewedAtUtc)
            .ToList();
    }

    public static void UpdateFeedHealth(
        StateOfWorld state,
        IEnumerable<FeedFetchResult> results,
        DateTimeOffset attemptedAtUtc)
    {
        var existing = state.FeedHealth
            .Where(item => !string.IsNullOrWhiteSpace(item.Url))
            .GroupBy(item => SourceIdentity.NormalizePersisted(item.Url), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var result in results)
        {
            var sourceIdentity = SourceIdentity.ForUrl(result.Source.Url);
            var health = existing.GetValueOrDefault(sourceIdentity) ?? new FeedHealthState();
            health.Name = SourceIdentity.PublicLabel(sourceIdentity);
            health.Url = sourceIdentity;
            health.LastAttemptUtc = attemptedAtUtc;
            if (result.Status == "ok")
            {
                health.ETag = result.ETag;
                health.LastModifiedUtc = result.LastModifiedUtc;
            }
            else if (result.Status == "not_modified")
            {
                health.ETag = result.ETag ?? health.ETag;
                health.LastModifiedUtc = result.LastModifiedUtc ?? health.LastModifiedUtc;
            }

            if (result.IsHealthy)
            {
                health.LastSuccessUtc = attemptedAtUtc;
                health.ConsecutiveFailures = 0;
                health.LastError = null;
                if (result.Status == "ok")
                    health.LastItemCount = result.Items.Count;
            }
            else if (result.Status == "failed")
            {
                health.LastFailureUtc = attemptedAtUtc;
                health.ConsecutiveFailures++;
                health.LastError = SourceIdentity.RedactFrom(result.Error, result.Source.Url);
                health.LastItemCount = 0;
            }

            existing[sourceIdentity] = health;
        }

        state.FeedHealth = existing.Values
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static void RecordDelivery(StateOfWorld state, DeliveryAttempt delivery)
    {
        var sanitized = delivery with
        {
            IncludedItems = delivery.IncludedItems?
                .Select(SourceIdentity.PrepareForProtectedStorage)
                .Where(item => !string.IsNullOrWhiteSpace(item.Link))
                .ToList()
        };
        RememberTerminalFailure(state, sanitized);
        state.Deliveries.Add(sanitized);
        state.Deliveries = state.Deliveries
            .GroupBy(item => item.EmailId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderBy(item => item.StatusAtUtc).Last())
            .OrderByDescending(item => item.SentAtUtc)
            .ToList();
        var terminalCount = 0;
        state.Deliveries.RemoveAll(item =>
            ResendDeliveryStatus.IsTerminal(item.Status) && ++terminalCount > 45);
    }

    // Keep only opaque identities beyond the bounded history, never the message or recipient.
    private static void RememberTerminalFailure(StateOfWorld state, DeliveryAttempt delivery)
    {
        if (!ResendDeliveryStatus.IsNonRetryableFailure(delivery.Status))
            return;
        if (delivery.IdempotencyKey is { Length: > 0 } key)
            state.BlockedDeliveryIdentities.Add(key);
        if (delivery.IncludedEventKeys is { Count: > 0 } keys)
            state.BlockedDeliveryIdentities.UnionWith(keys);
        else if (delivery.IncludedItems is not null)
            state.BlockedDeliveryIdentities.UnionWith(delivery.IncludedItems.Select(EventIdentity.KeyFor));
    }

    public static bool RestoreEligibilityForFailedDelivery(
        StateOfWorld state,
        DeliveryAttempt delivery,
        DateTimeOffset queuedAtUtc)
    {
        var emailId = delivery.EmailId;
        if (string.IsNullOrWhiteSpace(emailId) || !ResendDeliveryStatus.IsRetryableFailure(delivery.Status))
            return false;

        var removedArticles = state.ReviewedArticles.RemoveAll(item =>
            item.Included
            && string.Equals(item.DeliveryEmailId, emailId, StringComparison.OrdinalIgnoreCase));
        var removedEvents = state.ReviewedEvents.RemoveAll(item =>
            item.Included
            && string.Equals(item.DeliveryEmailId, emailId, StringComparison.OrdinalIgnoreCase));
        var queued = QueueDeliveryRetries(state, delivery.IncludedItems, queuedAtUtc);
        return removedArticles > 0 || removedEvents > 0 || queued;
    }

    public static bool QueueDeliveryRetries(
        StateOfWorld state,
        IEnumerable<NewsItem>? articles,
        DateTimeOffset queuedAtUtc)
    {
        if (articles is null)
            return false;

        var before = state.DeliveryRetries
            .Select(item => SourceIdentity.ArticleComparisonLink(item.Article.Link))
            .ToHashSet(StringComparer.Ordinal);
        state.DeliveryRetries.AddRange(articles
            .Where(article => !string.IsNullOrWhiteSpace(article.Link)
                && !state.BlockedDeliveryIdentities.Contains(EventIdentity.KeyFor(article)))
            .Select(SourceIdentity.PrepareForProtectedStorage)
            .Where(article => !string.IsNullOrWhiteSpace(article.Link))
            .Select(article => new DeliveryRetryItem(article, queuedAtUtc)));
        state.DeliveryRetries = state.DeliveryRetries
            .GroupBy(item => SourceIdentity.ArticleComparisonLink(item.Article.Link), StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.QueuedAtUtc).First())
            .OrderByDescending(item => item.QueuedAtUtc)
            .ToList();
        return state.DeliveryRetries.Any(item =>
            !before.Contains(SourceIdentity.ArticleComparisonLink(item.Article.Link)));
    }

    public static void CompleteDeliveryRetries(
        StateOfWorld state,
        IEnumerable<ScoredArticle> delivered)
    {
        var deliveredList = delivered.ToList();
        var links = deliveredList
            .Select(item => SourceIdentity.ArticleComparisonLink(item.Article.Link))
            .ToHashSet(StringComparer.Ordinal);
        var eventKeys = deliveredList
            .SelectMany(item => item.ReviewEventKeys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        state.DeliveryRetries.RemoveAll(item =>
            links.Contains(SourceIdentity.ArticleComparisonLink(item.Article.Link))
            || eventKeys.Contains(EventIdentity.KeyFor(item.Article)));
    }

    public static void RecordRun(StateOfWorld state, RunMetrics metrics)
    {
        state.RecentRuns.Add(metrics);
        state.RecentRuns = state.RecentRuns
            .OrderByDescending(item => item.RunAtUtc)
            .Take(45)
            .ToList();
    }

    public static DateTimeOffset ResolveCandidateCutoff(
        StateOfWorld state,
        DateTimeOffset now,
        int lookbackHours)
    {
        var lookbackCutoff = now.AddHours(-lookbackHours);
        if (state.LegacyMigrationNotBeforeUtc is null
            && state.ReviewedArticles.Count == 0
            && state.LastDigestUtc is not null)
        {
            state.LegacyMigrationNotBeforeUtc = state.LastDigestUtc.Value.AddHours(-3);
        }

        if (state.LegacyMigrationNotBeforeUtc <= lookbackCutoff)
            state.LegacyMigrationNotBeforeUtc = null;

        return state.LegacyMigrationNotBeforeUtc is { } migrationCutoff
            && migrationCutoff > lookbackCutoff
                ? migrationCutoff
                : lookbackCutoff;
    }

    private static void SanitizeDurableSourceMetadata(StateOfWorld state)
    {
        state.CacheNews = state.CacheNews
            .Select(SourceIdentity.PrepareForProtectedStorage)
            .Where(item => !string.IsNullOrWhiteSpace(item.Link))
            .ToList();

        state.ReviewedArticles = state.ReviewedArticles
            .Select(item => item with
            {
                Link = SourceIdentity.ArticleComparisonLink(item.Link)
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Link))
            .ToList();

        foreach (var health in state.FeedHealth)
        {
            var identity = SourceIdentity.NormalizePersisted(health.Url);
            health.Url = identity;
            health.Name = SourceIdentity.PublicLabel(identity);
        }

        state.Deliveries = state.Deliveries.Select(delivery => delivery with
        {
            IncludedItems = delivery.IncludedItems?
                .Select(SourceIdentity.PrepareForProtectedStorage)
                .Where(item => !string.IsNullOrWhiteSpace(item.Link))
                .ToList()
        }).ToList();

        state.DeliveryRetries = state.DeliveryRetries
            .Select(item => item with
            {
                Article = SourceIdentity.PrepareForProtectedStorage(item.Article)
            })
            .Where(item => !string.IsNullOrWhiteSpace(item.Article.Link))
            .ToList();

        foreach (var pending in state.PendingDigestSends)
        {
            foreach (var item in pending.ReviewedItems)
            {
                item.Article = SourceIdentity.PrepareForProtectedStorage(item.Article);
                item.ArticleIdentity = SourceIdentity.ArticleComparisonLink(
                    string.IsNullOrWhiteSpace(item.Article.Link)
                        ? item.ArticleIdentity
                        : item.Article.Link);
            }
        }
    }

    private static void ProtectDurableContent(
        StateOfWorld state,
        string? protectionKey)
    {
        state.OutboxResolutions = state.OutboxResolutions.Select(audit => audit.Note is null
            ? audit : audit with { Note = ProtectText(audit.Note, protectionKey) }).ToList();
        state.CacheNews = state.CacheNews
            .Select(article => ProtectArticle(article, protectionKey))
            .ToList();
        state.ReviewedArticles = state.ReviewedArticles
            .Select(item => item with
            {
                Link = ProtectText(item.Link, protectionKey),
                Revision = ProtectRevision(item.Revision, protectionKey)
            })
            .ToList();
        state.ReviewedEvents = state.ReviewedEvents
            .Select(item => item with { Title = ProtectText(item.Title, protectionKey) })
            .ToList();
        state.Deliveries = state.Deliveries
            .Select(delivery => delivery with
            {
                IncludedItems = delivery.IncludedItems?
                    .Select(article => ProtectArticle(article, protectionKey))
                    .ToList()
            })
            .ToList();
        state.DeliveryRetries = state.DeliveryRetries
            .Select(item => item with
            {
                Article = ProtectArticle(item.Article, protectionKey)
            })
            .ToList();
        foreach (var health in state.FeedHealth)
        {
            if (health.ETag is not null)
                health.ETag = ProtectText(health.ETag, protectionKey);
            if (health.LastError is not null)
                health.LastError = ProtectText(health.LastError, protectionKey);
        }

        foreach (var pending in state.PendingDigestSends)
        {
            pending.EventTitles = pending.EventTitles
                .Select(title => ProtectText(title, protectionKey))
                .ToList();
            foreach (var item in pending.ReviewedItems)
            {
                item.Article = ProtectArticle(item.Article, protectionKey);
                item.ArticleIdentity = ProtectText(item.ArticleIdentity, protectionKey);
                item.Revision = ProtectRevision(item.Revision, protectionKey);
                item.EventTitles = item.EventTitles
                    .Select(title => ProtectText(title, protectionKey))
                    .ToList();
            }
        }
    }

    private static bool RestoreProtectedDurableContent(
        StateOfWorld state,
        string? protectionKey)
    {
        var restorer = new ProtectedTextRestorer(protectionKey, requireEnvelope: true);
        RestoreDurableContent(state, restorer, restoreArticleIdentity: true);
        return restorer.Succeeded;
    }

    private static bool RestoreVersionOneDurableContent(
        StateOfWorld state,
        string? protectionKey)
    {
        var protectedRestorer = new ProtectedTextRestorer(protectionKey, requireEnvelope: true);
        RestoreDurableContent(state, protectedRestorer, restoreArticleIdentity: false);

        var transitionalIdentityRestorer = new ProtectedTextRestorer(
            protectionKey,
            requireEnvelope: false);
        foreach (var item in state.PendingDigestSends.SelectMany(pending => pending.ReviewedItems))
            item.ArticleIdentity = transitionalIdentityRestorer.Restore(item.ArticleIdentity);

        return protectedRestorer.Succeeded && transitionalIdentityRestorer.Succeeded;
    }

    private static bool RestoreLegacyProtectedDurableContent(
        StateOfWorld state,
        string? protectionKey)
    {
        var restorer = new ProtectedTextRestorer(protectionKey, requireEnvelope: false);
        RestoreDurableContent(state, restorer, restoreArticleIdentity: true);
        return restorer.Succeeded;
    }

    private static void RestoreDurableContent(
        StateOfWorld state,
        ProtectedTextRestorer restorer,
        bool restoreArticleIdentity)
    {
        state.OutboxResolutions = state.OutboxResolutions.Select(audit => audit.Note is null
            ? audit : audit with { Note = restorer.Restore(audit.Note) }).ToList();
        state.CacheNews = state.CacheNews
            .Select(article => RestoreArticle(article, restorer))
            .ToList();
        state.ReviewedArticles = state.ReviewedArticles
            .Select(item => item with
            {
                Link = restorer.Restore(item.Link),
                Revision = RestoreRevision(item.Revision, restorer)
            })
            .ToList();
        state.ReviewedEvents = state.ReviewedEvents
            .Select(item => item with { Title = restorer.Restore(item.Title) })
            .ToList();
        state.Deliveries = state.Deliveries
            .Select(delivery => delivery with
            {
                IncludedItems = delivery.IncludedItems?
                    .Select(article => RestoreArticle(article, restorer))
                    .ToList()
            })
            .ToList();
        state.DeliveryRetries = state.DeliveryRetries
            .Select(item => item with
            {
                Article = RestoreArticle(item.Article, restorer)
            })
            .ToList();
        foreach (var health in state.FeedHealth)
        {
            if (health.ETag is not null)
                health.ETag = restorer.Restore(health.ETag);
            if (health.LastError is not null)
                health.LastError = restorer.Restore(health.LastError);
        }

        foreach (var pending in state.PendingDigestSends)
        {
            pending.EventTitles = pending.EventTitles
                .Select(restorer.Restore)
                .ToList();
            foreach (var item in pending.ReviewedItems)
            {
                item.Article = RestoreArticle(item.Article, restorer);
                item.Revision = RestoreRevision(item.Revision, restorer);
                if (restoreArticleIdentity)
                    item.ArticleIdentity = restorer.Restore(item.ArticleIdentity);
                item.EventTitles = item.EventTitles
                    .Select(restorer.Restore)
                    .ToList();
            }
        }
    }

    private static ContentRevision? ProtectRevision(ContentRevision? revision, string? key) =>
        revision is null ? null : revision with { Publisher = ProtectText(revision.Publisher, key) };

    private static ContentRevision? RestoreRevision(ContentRevision? revision, ProtectedTextRestorer restorer) =>
        revision is null ? null : revision with { Publisher = restorer.Restore(revision.Publisher) };

    private static NewsItem ProtectArticle(NewsItem article, string? protectionKey) =>
        article with
        {
            Title = ProtectText(article.Title, protectionKey),
            Link = ProtectText(article.Link, protectionKey),
            Summary = article.Summary is null
                ? null
                : ProtectText(article.Summary, protectionKey)
        };

    private static NewsItem RestoreArticle(NewsItem article, ProtectedTextRestorer restorer) =>
        article with
        {
            Title = restorer.Restore(article.Title),
            Link = restorer.Restore(article.Link),
            Summary = article.Summary is null
                ? null
                : restorer.Restore(article.Summary)
        };

    private static string ProtectText(string value, string? protectionKey) =>
        DurableSecretProtection.Protect(value, protectionKey) ?? "";

    private static bool HasContentRequiringProtection(StateOfWorld state) =>
        state.CacheNews.Count > 0
        || state.ReviewedArticles.Any(item => !string.IsNullOrEmpty(item.Link))
        || state.ReviewedEvents.Any(item => !string.IsNullOrEmpty(item.Title))
        || state.FeedHealth.Any(item =>
            !string.IsNullOrEmpty(item.ETag) || !string.IsNullOrEmpty(item.LastError))
        || state.Deliveries.Any(item => item.IncludedItems is { Count: > 0 })
        || state.DeliveryRetries.Count > 0
        || state.PendingDigestSends.Count > 0
        || state.OutboxResolutions.Any(audit => !string.IsNullOrEmpty(audit.Note));

    private sealed class ProtectedTextRestorer(
        string? protectionKey,
        bool requireEnvelope)
    {
        public bool Succeeded { get; private set; } = true;

        public string Restore(string value)
        {
            if (string.IsNullOrEmpty(value))
                return value;
            if (!DurableSecretProtection.HasEnvelopeShape(value))
            {
                if (requireEnvelope || DurableSecretProtection.IsProtected(value))
                    Succeeded = false;
                return value;
            }

            if (!DurableSecretProtection.TryUnprotect(
                value,
                protectionKey,
                out var plaintext)
                || plaintext is null)
            {
                Succeeded = false;
                return value;
            }
            return plaintext;
        }
    }

    private static IEnumerable<(string EventKey, string Title)> ResolveEventIdentities(
        ScoredArticle candidate)
    {
        if (candidate.IdentityKeys is { Count: > 0 } keys
            && candidate.IdentityTitles is { Count: > 0 } titles
            && keys.Count == titles.Count)
        {
            return keys.Zip(titles, (key, title) => (key, title));
        }

        return candidate.ReviewEventKeys.Select(key => (key, candidate.Article.Title));
    }

}
