using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Sentry.AspNetCore;

namespace NKS.WebDevConsole.Daemon.Services;

/// <summary>
/// Crash reports of the daemon. They are set up only when the user agreed to them and a DSN is
/// configured (<c>SENTRY_DSN</c> or <c>NKS_WDC_SENTRY_DSN</c>; none is built in), and stop the
/// moment the consent is withdrawn. A report carries the exception type, stack trace, log template
/// and the names of the components that logged before it. Log values, exception messages and
/// addresses are left out, because they hold paths and domains.
/// </summary>
internal static class CrashReporting
{
    private static readonly string[] AllowedTags = ["arch", "os", "dotnet", "plugin_count"];

    public static string? Dsn => new[] { "SENTRY_DSN", "NKS_WDC_SENTRY_DSN" }
        .Select(Environment.GetEnvironmentVariable)
        .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>Registers the SDK. Returns false, and registers nothing, without consent or a DSN.</summary>
    public static bool AddCrashReporting(this WebApplicationBuilder builder, TelemetryConsent consent, string? dsn,
        int pluginCount, Action<SentryAspNetCoreOptions>? configure = null)
    {
        if (!Allowed(consent) || string.IsNullOrWhiteSpace(dsn)) return false;

        var version = typeof(CrashReporting).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "dev";
        builder.WebHost.UseSentry((SentryAspNetCoreOptions o) =>
        {
            o.Dsn = dsn;
            o.Release = $"nks-wdc-daemon@{version}";
            o.Environment = Environment.GetEnvironmentVariable("SENTRY_ENVIRONMENT")
                ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "production";
            o.SendDefaultPii = false;
            o.ServerName = "";
            o.AttachStacktrace = true;
            o.AutoSessionTracking = true;
            o.MaxBreadcrumbs = 100;
            o.MinimumBreadcrumbLevel = LogLevel.Information;
            o.MinimumEventLevel = LogLevel.Error;
            o.TracesSampleRate = double.TryParse(Environment.GetEnvironmentVariable("SENTRY_TRACES_SAMPLE_RATE"),
                CultureInfo.InvariantCulture, out var rate) ? Math.Clamp(rate, 0.0, 1.0) : 0.1;
            o.Debug = Environment.GetEnvironmentVariable("SENTRY_DEBUG") == "1";
            o.DiagnosticLevel = SentryLevel.Warning;
            o.DefaultTags["arch"] = RuntimeInformation.ProcessArchitecture.ToString();
            o.DefaultTags["os"] = RuntimeInformation.OSDescription;
            o.DefaultTags["dotnet"] = Environment.Version.ToString();
            o.DefaultTags["plugin_count"] = pluginCount.ToString(CultureInfo.InvariantCulture);
            o.SetBeforeBreadcrumb((crumb, _) =>
                new Breadcrumb("", crumb.Type ?? "", null, crumb.Category, crumb.Level));
            o.SetBeforeSend((report, _) => Allowed(consent) ? Scrub(report) : null);
            o.SetBeforeSendTransaction((transaction, _) => Allowed(consent) ? Scrub(transaction) : null);
            configure?.Invoke(o);
        });
        return true;
    }

    /// <summary>Shuts the SDK down once the consent is gone. Agreeing again applies from the next start.</summary>
    public static void StopIfWithdrawn(TelemetryConsent consent)
    {
        if (!Allowed(consent) && SentrySdk.IsEnabled) SentrySdk.Close();
    }

    private static bool Allowed(TelemetryConsent consent) => consent.Enabled && consent.CrashReports;

    private static SentryEvent Scrub(SentryEvent report)
    {
        report.ServerName = "";
        report.User = new SentryUser();
        report.Request = new SentryRequest();
        report.TransactionName = null;
        if (report.Message is { } message) report.Message = new SentryMessage { Message = message.Message };
        foreach (var exception in report.SentryExceptions ?? []) exception.Value = null;
        foreach (var tag in report.Tags.Keys.Except(AllowedTags).ToList()) report.UnsetTag(tag);
        foreach (var extra in report.Extra.Keys.ToList()) report.SetExtra(extra, null);
        return report;
    }

    private static SentryTransaction? Scrub(SentryTransaction transaction)
    {
        // Anything but a route template is the raw path, with the domain or database in it.
        if (transaction.NameSource != TransactionNameSource.Route) return null;
        transaction.User = new SentryUser();
        transaction.Request = new SentryRequest();
        foreach (var tag in transaction.Tags.Keys.Except(AllowedTags).ToList()) transaction.UnsetTag(tag);
        foreach (var span in transaction.Spans)
        {
            span.Description = null;
            foreach (var key in span.Data.Keys.ToList()) span.SetData(key, null);
        }
        return transaction;
    }
}
