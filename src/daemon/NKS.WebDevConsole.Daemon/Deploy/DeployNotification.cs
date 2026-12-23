using System.Net.Mail;
using System.Text;
using System.Text.Json;

namespace NKS.WebDevConsole.Daemon.Deploy;

/// <summary>One message about a deploy, sent to Slack or by e-mail.</summary>
internal sealed record DeployNotification(
    string Domain, string Host, string DeployId, string Outcome, long DurationMs, string? Error)
{
    /// <summary>Default SMTP port of the managed Mailpit, which accepts mail without a login.</summary>
    private const int MailpitPort = 1025;
    private const string DefaultSender = "deploy@webdevconsole.localhost";

    private string Headline => Outcome switch
    {
        "success" => $"deploy succeeded on {Host} ({DurationMs} ms)",
        "awaiting_soak" => $"new release is live on {Host}, waiting for the health check",
        "cancelled" => $"deploy to {Host} was cancelled",
        "test" => $"test notification for {Host}",
        _ => $"deploy FAILED on {Host} ({DurationMs} ms)",
    };

    private string ShortId => DeployId[..Math.Min(8, DeployId.Length)];

    /// <exception cref="InvalidOperationException">Slack refused the message.</exception>
    public async Task PostToSlackAsync(string webhook, CancellationToken ct)
    {
        var icon = Outcome switch
        {
            "failure" => ":x:",
            "awaiting_soak" => ":hourglass_flowing_sand:",
            "cancelled" => ":no_entry_sign:",
            _ => ":white_check_mark:",
        };
        var text = $"{icon} *{Domain}* {Headline}";
        if (!string.IsNullOrEmpty(Error)) text += $"\n>{Error}";
        text += $"\n_deployId: `{ShortId}`_";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var resp = await http.PostAsync(webhook,
            new StringContent(JsonSerializer.Serialize(new { text }), Encoding.UTF8, "application/json"), ct);
        if (resp.IsSuccessStatusCode) return;
        var body = await resp.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException(
            $"Slack webhook returned {(int)resp.StatusCode} {resp.ReasonPhrase}: {body.Trim()}");
    }

    public async Task SendMailAsync(LocalDeployBackend.NotificationsConfig cfg, CancellationToken ct)
    {
        using var mail = new MailMessage
        {
            From = new MailAddress(cfg.MailFrom ?? DefaultSender),
            Subject = $"{Domain}: {Headline}".ReplaceLineEndings(" "),
            Body = $"{Domain}: {Headline}\n\n{(string.IsNullOrEmpty(Error) ? "" : Error + "\n\n")}Deploy ID: {DeployId}\n",
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
        };
        foreach (var recipient in cfg.EmailRecipients ?? []) mail.To.Add(new MailAddress(recipient));

        using var smtp = new SmtpClient(cfg.SmtpHost ?? "127.0.0.1", cfg.SmtpPort ?? MailpitPort);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        await smtp.SendMailAsync(mail, limit.Token);
    }
}
