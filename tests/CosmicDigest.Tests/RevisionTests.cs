public sealed class RevisionTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-01T12:00:00Z");
    private const string Link = "https://example.org/notice/1";
    private static readonly NewsItem Notice = new("Observatory dispatch", Link, Now, "Desk", "North camera released.");
    private static readonly BriefingProfile Profile = new()
    {
        Priorities = [new() { Name = "Operations", Weight = 4, Signals = ["observatory"] }]
    };

    [Theory]
    [InlineData("North camera on hold.")]
    [InlineData("Withdrawal: clearance revoked.")]
    [InlineData("Retraction: do not proceed.")]
    public void Revision_survives_reviewed_title_old_publication_and_an_unchanged_syndicated_copy(string update)
    {
        var state = new StateOfWorld();
        var initial = ArticleSelector.Rank([Notice], Profile, state, Now);
        StateStore.MarkReviewed(state, initial, initial, Now);
        var original = Assert.Single(state.ReviewedArticles).Revision!;
        Assert.Equal(64, original.Fingerprint.Length);
        Assert.Equal("example.org", original.Publisher);
        Assert.Equal(Now, original.PublishedAtUtc);
        Assert.Null(original.PreviousFingerprint);
        var later = Now.AddDays(3);
        var correction = Notice with { Link = Link + "?utm_source=desk", Summary = update };
        var copy = Notice with { Link = "https://example.net/copy", Published = later };
        var revised = ArticleSelector.Rank([copy, correction], Profile, state, later);
        var candidate = Assert.Single(revised);
        Assert.True(candidate.IsRevision);
        Assert.Equal(original.Fingerprint, candidate.PreviousFingerprint);
        Assert.Equal(correction, candidate.Article);
        Assert.NotEqual(DigestIdempotency.BuildKey(initial), DigestIdempotency.BuildKey(revised));
        var item = Assert.Single(NewsAi.BuildDeterministicFallback(Profile, revised).Items);
        Assert.Contains("Revision", item.WhatChanged);
        Assert.Contains(update, item.WhatChanged);

        StateStore.MarkReviewed(state, revised, revised, later);
        var restored = StateStore.DeserializeFromStorage(StateStore.SerializeForStorage(state, "key"), "key");
        var review = Assert.Single(restored.ReviewedArticles);
        Assert.Equal(Link, review.Link);
        Assert.Equal(original.Fingerprint, review.Revision!.PreviousFingerprint);
        Assert.NotEqual(original.Fingerprint, review.Revision.Fingerprint);
        Assert.Equal(2, review.Revision.Count);
        Assert.Equal(later, review.Revision.ObservedAtUtc);
        Assert.Empty(ArticleSelector.Rank([correction], Profile, restored, later));
        var restoredNotice = Assert.Single(ArticleSelector.Rank([Notice], Profile, restored, later));
        Assert.Equal(review.Revision.Fingerprint, restoredNotice.PreviousFingerprint);
        Assert.NotEqual(DigestIdempotency.BuildKey(initial), DigestIdempotency.BuildKey([restoredNotice]));
    }

    [Fact]
    public void Bare_links_adopt_the_first_observation_without_announcing_the_archive()
    {
        var state = StateStore.DeserializeFromStorage("""
            {"ReviewedArticles":["https://example.org/notice/1?utm_medium=feed"]}
            """, null);
        StateStore.PruneReviewed(state, Now);
        StateStore.AppendNews(state, [Notice], now: Now);
        Assert.Empty(ArticleSelector.Rank([Notice], Profile, state, Now));
        var reformatted = Notice with
        {
            Title = "  <span>Observatory</span>\n dispatch ",
            Summary = "<p>North&nbsp;  camera <strong>released</strong>.</p>",
            Published = Now.AddHours(1)
        };
        Assert.Empty(ArticleSelector.Rank([reformatted], Profile, state, Now.AddHours(1)));
        var change = Notice with { Title = "Clearance withdrawn", Summary = "Stop work." };
        Assert.True(Assert.Single(ArticleSelector.Rank([change], Profile, state, Now.AddHours(2))).IsRevision);
    }

    [Fact]
    public void Legacy_review_with_cached_copy_detects_the_first_incoming_correction()
    {
        var legacy = new StateOfWorld { CacheNews = [Notice], ReviewedArticles = [new(Link, Now, true)] };
        var state = StateStore.DeserializeFromStorage(System.Text.Json.JsonSerializer.Serialize(legacy), null);
        var change = Notice with { Summary = "North camera on hold." };
        StateStore.AppendNews(state, [change], now: Now);
        var revised = Assert.Single(ArticleSelector.Rank([change], Profile, state, Now));
        Assert.Equal(Assert.Single(state.ReviewedArticles).Revision!.Fingerprint, revised.PreviousFingerprint);
    }
}
