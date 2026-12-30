using System.Text.Json;

public static class OutboxCommands
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, string directory, string? encryptionKey, TimeProvider clock, TextWriter output)
    {
        try
        {
            if (args is ["--inspect-outbox"] or ["--inspect-outbox", "--json"])
            {
                Inspect(directory, clock.GetUtcNow(), args.Length == 2, output);
                return 0;
            }
            if (args is not ["--resolve-expired", var key, "--resolution", "confirmed-delivered" or "abandoned", ..]
                || !(args.Length == 4 || args is [_, _, _, _, "--note", _]) || string.IsNullOrWhiteSpace(key))
            {
                output.WriteLine("Usage: --inspect-outbox [--json] or --resolve-expired KEY --resolution confirmed-delivered|abandoned [--note TEXT]");
                return 2;
            }
            if (string.IsNullOrWhiteSpace(encryptionKey))
            {
                output.WriteLine("Resolution requires OUTBOX_ENCRYPTION_KEY.");
                return 1;
            }

            var file = new DigestStateFile(directory, encryptionKey);
            var state = file.Load();
            if (!DeliveryCoordinator.ResolveExpired(state, key, args[3], args.Length == 6 ? args[5] : null, clock.GetUtcNow()))
            {
                output.WriteLine("No matching expired outbox entry. Nothing changed.");
                return 1;
            }
            file.Save(state);
            output.WriteLine($"Resolved {key} as {args[3]}. No email sent.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            output.WriteLine($"Outbox operation failed ({ex.GetType().Name}). Check the state file and its protection key.");
            return 1;
        }
    }

    // Only these fields are read. In particular, no durable content or envelope is opened.
    private sealed record Metadata(Pending[]? PendingDigestSends, Attempt[]? Deliveries, Resolution[]? OutboxResolutions);
    private sealed record Pending(string IdempotencyKey, DateTimeOffset PreparedAtUtc, DateTimeOffset? StatusAtUtc,
        DeliveryTransition? Transition);
    private sealed record Attempt(string? IdempotencyKey, DateTimeOffset SentAtUtc, DateTimeOffset StatusAtUtc, string Status);
    private sealed record Resolution(string IdempotencyKey, DateTimeOffset PreparedAtUtc, DateTimeOffset ResolvedAtUtc,
        DeliveryTransition Transition);
    private sealed record Row(string? IdempotencyKey, DateTimeOffset StartedAtUtc, DateTimeOffset StatusAtUtc,
        DeliveryState State, DeliveryReason Reason);

    private static void Inspect(string directory, DateTimeOffset now, bool json, TextWriter output)
    {
        var path = DigestStateFile.PathFor(directory);
        Metadata? metadata = null;
        if (File.Exists(path))
        {
            using var stream = File.OpenRead(path);
            metadata = JsonSerializer.Deserialize<Metadata>(stream, Json);
        }
        var pending = (metadata?.PendingDigestSends ?? []).OrderBy(item => item.PreparedAtUtc).Select(item =>
        {
            var transition = item.Transition ?? new(DeliveryState.Prepared, DeliveryReason.PayloadPrepared);
            var at = item.StatusAtUtc ?? item.PreparedAtUtc;
            var deadline = item.PreparedAtUtc + DigestIdempotency.AutomaticReplayWindow;
            if (now >= deadline && transition.State != DeliveryState.Expired)
            {
                transition = new(DeliveryState.Expired, DeliveryReason.ReplayWindowElapsed);
                at = deadline;
            }
            return new Row(item.IdempotencyKey, item.PreparedAtUtc, at, transition.State, transition.Reason);
        });
        var recent = (metadata?.Deliveries ?? []).Select(item =>
        {
            var transition = DeliveryTransition.FromProvider(item.Status);
            return new Row(item.IdempotencyKey, item.SentAtUtc, item.StatusAtUtc, transition.State, transition.Reason);
        }).Concat((metadata?.OutboxResolutions ?? []).Select(item => new Row(item.IdempotencyKey, item.PreparedAtUtc,
            item.ResolvedAtUtc, item.Transition.State, item.Transition.Reason))).OrderByDescending(row => row.StatusAtUtc);
        if (json)
        {
            output.WriteLine(JsonSerializer.Serialize(new { pending, recent }, Json));
            return;
        }
        output.WriteLine("Pending outbox:");
        foreach (var row in pending)
            Print(row);
        output.WriteLine("Recent deliveries and resolutions:");
        foreach (var row in recent)
            Print(row);

        void Print(Row row) => output.WriteLine(
            $"{row.State} ({row.Reason}) {row.IdempotencyKey ?? "no key"} started {row.StartedAtUtc:O} status {row.StatusAtUtc:O}");
    }
}
