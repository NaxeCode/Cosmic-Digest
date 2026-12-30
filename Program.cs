using DotNetEnv;

Env.Load(".env");

var directory = Environment.GetEnvironmentVariable("DATA_DIR") ?? "./data";
var encryptionKey = Environment.GetEnvironmentVariable("OUTBOX_ENCRYPTION_KEY");
var command = args.Length == 1 ? args[0].ToLowerInvariant() : null;
if (command == "--preview")
    return EmailPreviewWriter.Write();
var prepareOnly = command == "--prepare-only";
var deliverPendingOnly = command == "--deliver-pending";
if (args.Length > 0 && !prepareOnly && !deliverPendingOnly)
    return OutboxCommands.Run(args, directory, encryptionKey, TimeProvider.System, Console.Out);
if (string.IsNullOrWhiteSpace(encryptionKey))
{
    Console.Error.WriteLine("OUTBOX_ENCRYPTION_KEY is required. Configure a stable key independent of RESEND_API_KEY.");
    return 1;
}

var apiKey = Environment.GetEnvironmentVariable("RESEND_API_KEY");
var verify = !string.Equals(Environment.GetEnvironmentVariable("RESEND_VERIFY_DELIVERY"), "false", StringComparison.OrdinalIgnoreCase);
using var resend = new ResendEmailClient();
var transport = string.IsNullOrWhiteSpace(apiKey) ? null : new ResendTransport(resend, apiKey, verify);
var runner = new DigestRunner(new DigestStateFile(directory, encryptionKey), TimeProvider.System, transport);
return await runner.RunAsync(
    Environment.GetEnvironmentVariable("MAIL_FROM") ?? "Stella · Cosmic Digest <digest@resend.dev>",
    Environment.GetEnvironmentVariable("MAIL_TO"), prepareOnly, deliverPendingOnly,
    string.Equals(Environment.GetEnvironmentVariable("ENABLE_AI_SUMMARY"), "true", StringComparison.OrdinalIgnoreCase));
