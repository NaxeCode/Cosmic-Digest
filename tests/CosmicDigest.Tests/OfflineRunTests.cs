using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed class OfflineRunTests : IDisposable
{
    private const string Key = "local synthetic storage secret";
    private const string Url = "https://example.org/notice/1";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-01T12:00:00Z");
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private readonly Clock clock = new();
    private readonly MailSink mail = new();
    private DigestStateFile FileStore => new(directory.FullName, Key);
    private string StatePath => Path.Combine(directory.FullName, "state.json");
    private static readonly BriefingProfile Profile = new()
    {
        Sources = [new() { Name = "Desk", Url = "https://example.org/feed" }],
        Priorities = [new() { Name = "Operations", Weight = 5, Signals = ["observatory"] }]
    };

    public void Dispose() => directory.Delete(true);

    private Task<int> Run(HttpClient? feed = null, bool prepareOnly = false) =>
        new DigestRunner(FileStore, clock, mail).RunAsync("desk@example.org", "reader@example.org",
            prepareOnly: prepareOnly, deliverPendingOnly: feed is null, profile: Profile, feedClient: feed);

    [Fact]
    public async Task Four_feed_runs_brief_only_the_original_and_the_revision()
    {
        var source = new Feed("North camera released.", null,
            "<p>North  camera\n<strong>released</strong>.</p>", "North camera placed on hold.");
        using var http = new HttpClient(source);
        Assert.Equal(0, await Run(http));
        var initial = Assert.Single(mail.Accepted);
        Assert.Contains("North camera released", initial.Value.Text);
        var review = Assert.Single(FileStore.Load().ReviewedArticles);
        Assert.Equal(Url, review.Link);
        clock.Now = Start.AddHours(1);
        Assert.Equal(0, await Run(http));
        Assert.Equal("\"v1\"", source.Validators[1]);
        Assert.Equal(0, FileStore.Load().RecentRuns.First().FetchedArticleCount);
        Assert.Single(mail.Attempts);
        clock.Now = Start.AddHours(2);
        Assert.Equal(0, await Run(http));
        Assert.Equal(1, FileStore.Load().RecentRuns.First().FetchedArticleCount);
        Assert.Single(mail.Attempts);
        clock.Now = Start.AddHours(3);
        Assert.Equal(0, await Run(http));
        Assert.Equal(2, mail.Accepted.Count);
        var updated = mail.Attempts.Last();
        Assert.NotEqual(initial.Key, updated.Key);
        Assert.Contains("Revision", updated.Payload.Text);
        Assert.Contains("North camera placed on hold", updated.Payload.Html);
        var current = Assert.Single(FileStore.Load().ReviewedArticles);
        Assert.Equal(review.Revision!.Fingerprint, current.Revision!.PreviousFingerprint);
        Assert.Equal(2, current.Revision.Count);
    }

    [Fact]
    public async Task Blocked_syndicated_event_with_a_new_version_does_not_hold_up_unrelated_news()
    {
        var copy = new NewsItem("Observatory releases camera firmware", "https://example.net/copy",
            Start.AddMinutes(-10), "Wire");
        var version = copy with { Title = copy.Title + " 4.2", Link = "https://example.org/update",
            Published = Start.AddMinutes(-5), Source = "Desk" };
        var blocked = EventIdentity.KeyFor(copy);
        FileStore.Save(new StateOfWorld
        {
            BlockedDeliveryIdentities = [blocked],
            ReviewedEvents = [new(blocked, Start.AddHours(-1), true, copy.Title)],
            CacheNews = [copy, version]
        });

        using var http = new HttpClient(new Feed("Meteor survey begins tonight."));
        Assert.Equal(0, await Run(http));
        var message = Assert.Single(mail.Accepted).Value;
        Assert.Contains("Meteor survey begins tonight", message.Text);
        Assert.DoesNotContain("firmware", message.Text);
        Assert.Equal(1, Assert.Single(FileStore.Load().RecentRuns).CandidateEventCount);
    }

    [Fact]
    public async Task Crash_before_final_save_replays_the_original_envelope_once_inside_the_window()
    {
        using var http = new HttpClient(new Feed("North camera released."));
        Assert.Equal(0, await Run(http, prepareOnly: true));
        var pending = Assert.Single(FileStore.Load().PendingDigestSends);
        Assert.Equal(DeliveryState.Prepared, pending.Transition.State);
        var coordinator = new DeliveryCoordinator(clock, mail);
        await Assert.ThrowsAsync<IOException>(() => coordinator.DispatchAsync(FileStore.Load(), Key, snapshot =>
        {
            if (snapshot.Deliveries.Count != 0)
                throw new IOException("Process stopped before local commit");
            FileStore.Save(snapshot);
        }));
        var accepted = Assert.Single(mail.Accepted);
        var interrupted = Assert.Single(FileStore.Load().PendingDigestSends);
        Assert.Equal(DeliveryState.Ambiguous, interrupted.Transition.State);
        Assert.Equal(pending.PayloadCiphertext, interrupted.PayloadCiphertext);
        Assert.Equal(pending.PayloadNonce, interrupted.PayloadNonce);
        Assert.Equal(pending.PayloadTag, interrupted.PayloadTag);
        clock.Now = Start.AddHours(24).AddTicks(-1);
        Assert.Equal(0, await Run());
        Assert.StartsWith("cosmic-digest-", accepted.Key);
        Assert.Equal(2, mail.Attempts.Count);
        Assert.Equal(mail.Attempts[0], mail.Attempts[1]);
        Assert.Single(mail.Accepted);
        var saved = FileStore.Load();
        Assert.Empty(saved.PendingDigestSends);
        Assert.Equal(DeliveryState.Delivered, Assert.Single(saved.Deliveries).Transition.State);
        Assert.Equal(1, Assert.Single(saved.RecentRuns).FetchedArticleCount);
        Assert.Equal(Start, Assert.Single(saved.ReviewedArticles).Revision!.ObservedAtUtc);
        Assert.Equal(0, await Run());
        Assert.Equal(2, mail.Attempts.Count);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(30)]
    public async Task Unknown_acceptance_expires_before_payload_access_and_stays_closed(int hours)
    {
        using var http = new HttpClient(new Feed("North camera released."));
        mail.LoseResponse = true;
        Assert.Equal(1, await Run(http));
        var state = FileStore.Load();
        var pending = Assert.Single(state.PendingDigestSends);
        Assert.Equal(DeliveryState.Ambiguous, pending.Transition.State);
        pending.PayloadCiphertext = "not a valid envelope";
        FileStore.Save(state);
        clock.Now = Start.AddHours(hours);
        Assert.Equal(1, await Run());
        var expired = Assert.Single(FileStore.Load().PendingDigestSends);
        Assert.Equal(DeliveryState.Expired, expired.Transition.State);
        Assert.Equal(clock.Now, expired.StatusAtUtc);
        clock.Now = Start.AddHours(1);
        Assert.Equal(1, await Run());
        Assert.Single(mail.Attempts);
        Assert.Empty(FileStore.Load().DeliveryRetries);
    }

    [Theory]
    [InlineData("complained", DeliveryState.Complained)]
    [InlineData("bounced", DeliveryState.Suppressed)]
    [InlineData("failed", DeliveryState.Suppressed)]
    [InlineData("canceled", DeliveryState.Suppressed)]
    [InlineData("suppressed", DeliveryState.Suppressed)]
    public async Task Terminal_outcomes_never_requeue_even_after_history_retention(string status, DeliveryState expected)
    {
        using var http = new HttpClient(new Feed("North camera released.", "North camera released."));
        mail.Status = status;
        Assert.Equal(1, await Run(http));
        var state = FileStore.Load();
        var delivery = Assert.Single(state.Deliveries);
        Assert.Equal(expected, delivery.Transition.State);
        Assert.Equal(status, delivery.Status);
        Assert.False(StateStore.RestoreEligibilityForFailedDelivery(state, delivery, clock.Now));
        Assert.Empty(state.DeliveryRetries);
        Assert.Empty(state.PendingDigestSends);
        Assert.True(Assert.Single(state.ReviewedArticles).Included);
        for (var i = 1; i <= 46; i++)
            StateStore.RecordDelivery(state, new($"other{i}", Start.AddMinutes(i), "Digest", "delivered", Start.AddMinutes(i)));
        clock.Now = Start.AddDays(46);
        StateStore.PruneReviewed(state, clock.Now);
        StateStore.QueueDeliveryRetries(state, delivery.IncludedItems, clock.Now);
        FileStore.Save(state);
        Assert.Equal(0, await Run(http));
        Assert.Empty(FileStore.Load().DeliveryRetries);
        Assert.Single(mail.Attempts);
    }

    [Fact]
    public async Task Accepted_mail_is_polled_not_resent_and_late_complaint_is_final()
    {
        using var http = new HttpClient(new Feed("North camera released.", "North camera released."));
        mail.Status = "accepted";
        Assert.Equal(0, await Run(http));
        Assert.Equal(DeliveryState.Accepted, Assert.Single(FileStore.Load().Deliveries).Transition.State);
        mail.Status = "complained";
        Assert.Equal(0, await Run());
        Assert.Equal(DeliveryState.Complained, Assert.Single(FileStore.Load().Deliveries).Transition.State);
        Assert.Equal(0, await Run(http));
        Assert.Single(mail.Attempts);
        Assert.Equal(1, mail.Queries);
        Assert.Empty(FileStore.Load().DeliveryRetries);
    }

    [Fact]
    public async Task Confirmed_request_rejection_can_rebuild_with_a_new_key()
    {
        using var http = new HttpClient(new Feed("North camera released.", null));
        mail.Status = "request_rejected";
        Assert.Equal(1, await Run(http));
        var state = FileStore.Load();
        Assert.Equal(DeliveryState.Retryable, Assert.Single(state.Deliveries).Transition.State);
        Assert.Single(state.DeliveryRetries);
        mail.Status = "accepted";
        Assert.Equal(0, await Run(http));
        Assert.Equal(mail.Attempts[0].Key + "-retry-1", Assert.Single(mail.Accepted).Key);
        Assert.Empty(FileStore.Load().DeliveryRetries);
    }

    [Fact]
    public async Task A_rejected_correction_keeps_its_prior_revision_and_retries_the_correction_not_the_original()
    {
        using var http = new HttpClient(new Feed("North camera released.", "North camera on hold.", null));
        Assert.Equal(0, await Run(http));
        var original = Assert.Single(FileStore.Load().ReviewedArticles).Revision!;
        clock.Now = Start.AddMinutes(2);
        mail.Status = "request_rejected";
        Assert.Equal(1, await Run(http));
        var rejected = mail.Attempts.Last();
        mail.Status = "delivered";
        clock.Now = Start.AddMinutes(3);
        Assert.Equal(0, await Run(http));
        var retry = mail.Attempts.Last();
        Assert.Equal(rejected.Key + "-retry-1", retry.Key);
        Assert.Contains("North camera on hold", retry.Payload.Text);
        Assert.Equal(original.Fingerprint, Assert.Single(FileStore.Load().ReviewedArticles).Revision!.PreviousFingerprint);
    }

    [Fact]
    public async Task Retry_window_closing_during_the_durable_checkpoint_prevents_submission()
    {
        using var http = new HttpClient(new Feed("North camera released."));
        Assert.Equal(0, await Run(http, prepareOnly: true));
        clock.Now = Start.AddHours(24).AddTicks(-1);
        var coordinator = new DeliveryCoordinator(clock, mail);
        var transition = await coordinator.DispatchAsync(FileStore.Load(), Key, state =>
        {
            FileStore.Save(state);
            clock.Now = Start.AddHours(24);
        });
        Assert.Equal(DeliveryState.Expired, transition.State);
        Assert.Empty(mail.Attempts);
        Assert.Equal(DeliveryState.Expired, Assert.Single(FileStore.Load().PendingDigestSends).Transition.State);
    }

    [Fact]
    public async Task Legacy_encrypted_outbox_and_bare_links_replay_without_rebriefing_the_archive()
    {
        const string id = "cosmic-digest-2130fe1432ad5100";
        var bytes = Encoding.UTF8.GetBytes("""
            {"sender":"a","recipient":"b","subject":"Original","text":"Original body","html":"<p>Original body</p>"}
            """);
        var nonce = new byte[12];
        var tag = new byte[16];
        var ciphertext = new byte[bytes.Length];
        using var aes = new AesGcm(SHA256.HashData(Encoding.UTF8.GetBytes("cosmic-digest-outbox-v1\0" + Key)), 16);
        aes.Encrypt(nonce, bytes, ciphertext, tag, Encoding.UTF8.GetBytes(id));
        var legacy = new
        {
            ReviewedArticles = new[] { Url },
            PendingDigestSends = new[]
            {
                new
                {
                    IdempotencyKey = id, PreparedAtUtc = Start,
                    PayloadNonce = nonce, PayloadTag = tag, PayloadCiphertext = ciphertext,
                    ReviewedItems = new[]
                    {
                        new { Article = new NewsItem("Weather bulletin", "https://example.org/weather", Start, "Desk"), Included = true }
                    }
                }
            }
        };
        File.WriteAllText(StatePath, JsonSerializer.Serialize(legacy));
        clock.Now = Start.AddHours(1);
        Assert.Equal(0, await Run());
        var sent = Assert.Single(mail.Attempts);
        Assert.Equal(id, sent.Key);
        Assert.Equal(new PendingEmailPayload("a", "b", "Original", "Original body", "<p>Original body</p>"), sent.Payload);
        using var http = new HttpClient(new Feed("Historical dispatch."));
        Assert.Equal(0, await Run(http));
        Assert.Single(mail.Attempts);
        var migrated = FileStore.Load();
        Assert.Equal(id, Assert.Single(migrated.Deliveries).IdempotencyKey);
        Assert.NotNull(Assert.Single(migrated.ReviewedArticles, item => item.Link == Url).Revision);
        Assert.DoesNotContain(Url, File.ReadAllText(StatePath));
    }

    [Fact]
    public void Inspection_uses_only_metadata_without_a_key_even_with_unreadable_private_content()
    {
        const string json = """
            {
              "ProtectionVersion":2,
              "CacheNews":[{"Link":"enc:v1:private-invalid-envelope"}],
              "PendingDigestSends":[
                {"IdempotencyKey":"cosmic-digest-new","PreparedAtUtc":"2026-11-01T11:00:00Z",
                 "PayloadCiphertext":"private payload","ReviewedItems":[{"Article":{"Title":"private title"}}]},
                {"IdempotencyKey":"cosmic-digest-unknown","PreparedAtUtc":"2026-11-01T10:00:00Z",
                 "Transition":{"State":"Ambiguous","Reason":"ResponseUnavailable"}},
                {"IdempotencyKey":"cosmic-digest-old","PreparedAtUtc":"2026-10-31T12:00:00Z"}
              ],
              "Deliveries":[{"EmailId":"private id","Subject":"private subject","Status":"bounced",
                "SentAtUtc":"2026-10-30T12:00:00Z","StatusAtUtc":"2026-10-30T12:05:00Z",
                "IdempotencyKey":"cosmic-digest-bounce"}]
            }
            """;
        File.WriteAllText(StatePath, json);
        using var text = new StringWriter();
        Assert.Equal(0, OutboxCommands.Run(["--inspect-outbox"], directory.FullName, null, clock, text));
        Assert.Contains("Prepared", text.ToString());
        Assert.Contains("Ambiguous", text.ToString());
        Assert.Contains("Expired", text.ToString());
        Assert.Contains("cosmic-digest-bounce", text.ToString());
        Assert.Contains("Bounced", text.ToString());
        Assert.Contains("2026-10-30T12:05:00", text.ToString());
        Assert.DoesNotContain("private", text.ToString());
        using var output = new StringWriter();
        Assert.Equal(0, OutboxCommands.Run(["--inspect-outbox", "--json"], directory.FullName, "wrong", clock, output));
        using var report = JsonDocument.Parse(output.ToString());
        var pending = report.RootElement.GetProperty("pending").EnumerateArray()
            .ToDictionary(row => row.GetProperty("idempotencyKey").GetString()!);
        Assert.Equal("Expired", pending["cosmic-digest-old"].GetProperty("state").GetString());
        Assert.Equal("Ambiguous", pending["cosmic-digest-unknown"].GetProperty("state").GetString());
        Assert.Equal("Prepared", pending["cosmic-digest-new"].GetProperty("state").GetString());
        Assert.Equal("Suppressed", Assert.Single(report.RootElement.GetProperty("recent").EnumerateArray())
            .GetProperty("state").GetString());
        Assert.DoesNotContain("private", output.ToString());
        Assert.Equal(json, File.ReadAllText(StatePath));
    }

    [Theory]
    [InlineData("confirmed-delivered", true)]
    [InlineData("abandoned", false)]
    public async Task Expired_unknown_acceptance_is_closed_once_with_a_private_audit_note(string resolution, bool confirmed)
    {
        using var http = new HttpClient(new Feed("North camera released.", "North camera released."));
        mail.LoseResponse = true;
        Assert.Equal(1, await Run(http));
        var key = Assert.Single(mail.Attempts).Key;
        clock.Now = Start.AddHours(25);
        Assert.Equal(1, await Run());
        using var output = new StringWriter();
        int Command(params string[] args) => OutboxCommands.Run(args, directory.FullName, Key, clock, output);
        Assert.Equal(0, Command("--inspect-outbox", "--json"));
        Assert.Contains("Expired", output.ToString());
        Assert.Contains(key, output.ToString());
        clock.Now = Start.AddHours(26);
        const string note = "Private confirmation ticket 414";
        Assert.Equal(0, Command("--resolve-expired", key, "--resolution", resolution, "--note", note));
        var state = FileStore.Load();
        Assert.Empty(state.PendingDigestSends);
        Assert.Empty(state.DeliveryRetries);
        Assert.Empty(state.Deliveries);
        Assert.Equal(confirmed, state.LastDigestUtc.HasValue);
        var audit = Assert.Single(state.OutboxResolutions);
        Assert.Equal(key, audit.IdempotencyKey);
        Assert.Equal(Start.AddHours(25), audit.ExpiredAtUtc);
        Assert.Equal(clock.Now, audit.ResolvedAtUtc);
        Assert.Equal(resolution, audit.Resolution);
        Assert.Equal(note, audit.Note);
        var saved = File.ReadAllText(StatePath);
        Assert.DoesNotContain(note, saved);
        Assert.NotEqual(0, Command("--resolve-expired", key, "--resolution", resolution));
        Assert.Equal(saved, File.ReadAllText(StatePath));
        Assert.Equal(0, Command("--inspect-outbox"));
        Assert.Contains("Resolved", output.ToString());
        Assert.DoesNotContain(note, output.ToString());
        Assert.Equal(0, await Run(http));
        Assert.Single(mail.Attempts);
    }

    [Fact]
    public async Task Invalid_resolution_never_edits_the_file_or_submits_mail()
    {
        using var http = new HttpClient(new Feed("North camera released."));
        Assert.Equal(0, await Run(http, prepareOnly: true));
        var key = Assert.Single(FileStore.Load().PendingDigestSends).IdempotencyKey;
        var saved = File.ReadAllText(StatePath);
        int Command(params string[] args) => OutboxCommands.Run(args, directory.FullName, Key, clock, TextWriter.Null);
        Assert.NotEqual(0, Command("--resolve-expired", key, "--resolution", "abandoned"));
        clock.Now = Start.AddDays(2);
        Assert.NotEqual(0, Command("--resolve-expired", "other", "--resolution", "abandoned"));
        Assert.NotEqual(0, Command("--resolve-expired", key, "--resolution", "retry"));
        Assert.NotEqual(0, Command("--resolve-expired", key, "--resolution", "abandoned", "--note"));
        Assert.NotEqual(0, Command("--inspect-outbox", "--deliver-pending"));
        Assert.Equal(saved, File.ReadAllText(StatePath));
        Assert.Empty(mail.Attempts);
        Assert.Equal(0, Command("--resolve-expired", key, "--resolution", "abandoned"));
        Assert.Null(Assert.Single(FileStore.Load().OutboxResolutions).Note);
    }

    private sealed class Feed(params string?[] summaries) : HttpMessageHandler
    {
        public List<string?> Validators { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var summary = summaries[Validators.Count];
            Validators.Add(request.Headers.IfNoneMatch.SingleOrDefault()?.Tag);
            if (summary is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            var xml = $"""
                <rss version="2.0"><channel><title>Desk</title><item>
                <title>Observatory dispatch</title><link>{Url}</link>
                <pubDate>Sun, 01 Nov 2026 12:00:00 GMT</pubDate>
                <description><![CDATA[{summary}]]></description></item></channel></rss>
                """;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/rss+xml")
            };
            response.Headers.ETag = new($"\"v{Validators.Count}\"");
            return Task.FromResult(response);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MailSink : IDeliveryTransport
    {
        public List<(string Key, PendingEmailPayload Payload)> Attempts { get; } = [];
        public Dictionary<string, PendingEmailPayload> Accepted { get; } = [];
        public string Status { get; set; } = "delivered";
        public bool LoseResponse { get; set; }
        public int Queries { get; private set; }

        public Task<ResendSendResult> SendAsync(PendingEmailPayload payload, string key, CancellationToken token)
        {
            Attempts.Add((key, payload));
            if (Status != "request_rejected")
                Accepted.TryAdd(key, payload);
            if (LoseResponse)
                throw new HttpRequestException("Lost response after acceptance");
            return Task.FromResult(new ResendSendResult("mail:" + key, Status));
        }

        public Task<string?> GetStatusAsync(string emailId, CancellationToken token)
        {
            Queries++;
            return Task.FromResult<string?>(Status);
        }
    }
}
