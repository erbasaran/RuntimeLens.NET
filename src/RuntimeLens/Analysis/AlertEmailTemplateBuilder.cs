using System.Globalization;
using System.Net;
using System.Text;
using RuntimeLens.Abstractions.Models;

namespace RuntimeLens.Analysis;

/// <summary>
/// Generates responsive, email-client-safe HTML and plain-text alert notifications
/// (compatible with Outlook, Gmail, Apple Mail, and Thunderbird) with strict HTML encoding.
/// </summary>
public static class AlertEmailTemplateBuilder
{
    public static string BuildSubject(DiagnosticAlert alert, EmailNotificationSettings settings, bool isTest = false)
    {
        var prefix = string.IsNullOrWhiteSpace(settings.SubjectPrefix) ? "[RuntimeLens]" : settings.SubjectPrefix.Trim();
        var sev = alert.Severity.ToString().ToUpperInvariant();
        var svc = string.IsNullOrWhiteSpace(alert.ServiceName) ? string.Empty : $" — {alert.ServiceName.Trim()}";
        var testTag = isTest ? "[TEST] " : string.Empty;
        return SingleLine($"{prefix} {testTag}[{sev}] {alert.RuleName}{svc}");
    }

    public static string BuildPlainText(DiagnosticAlert alert, EmailNotificationSettings settings, bool isTest = false)
    {
        var sb = new StringBuilder(512);
        sb.AppendLine(isTest ? "RUNTIMELENS TEST ALERT NOTIFICATION" : "RUNTIMELENS ALERT NOTIFICATION");
        sb.AppendLine("========================================");
        sb.AppendLine($"Severity : {alert.Severity}");
        sb.AppendLine($"Rule     : {alert.RuleName}");
        sb.AppendLine($"State    : {alert.State}");
        if (!string.IsNullOrWhiteSpace(alert.ServiceName))
            sb.AppendLine($"Service  : {alert.ServiceName}");
        sb.AppendLine($"Time UTC : {alert.TimestampUtc:yyyy-MM-dd HH:mm:ss} UTC");
        if (alert.TriggerValue.HasValue || alert.ThresholdValue.HasValue)
        {
            sb.AppendLine($"Metric   : Observed={FormatMetric(alert.TriggerValue)} / Threshold={FormatMetric(alert.ThresholdValue)}");
        }
        if (!string.IsNullOrWhiteSpace(alert.TraceId))
            sb.AppendLine($"Trace ID : {alert.TraceId}");
        sb.AppendLine();
        sb.AppendLine("Details:");
        sb.AppendLine(alert.Message);

        var safeLink = BuildAlertLink(settings.DashboardBaseUrl, alert, isTest);
        if (!string.IsNullOrEmpty(safeLink))
        {
            sb.AppendLine();
            sb.AppendLine($"Inspect in Dashboard: {safeLink}");
        }

        sb.AppendLine();
        sb.AppendLine("Sent automatically by RuntimeLens Observability.");
        return sb.ToString();
    }

    public static string BuildHtml(DiagnosticAlert alert, EmailNotificationSettings settings, bool isTest = false)
    {
        var (accentHex, badgeBg, badgeText, sevLabel) = alert.Severity switch
        {
            AlertSeverity.Critical => ("#dc2626", "#fef2f2", "#b91c1c", "CRITICAL"),
            AlertSeverity.Warning => ("#d97706", "#fffbeb", "#b45309", "WARNING"),
            _ => ("#2563eb", "#eff6ff", "#1d4ed8", "INFO")
        };

        var ruleName = Html(alert.RuleName);
        var message = Html(alert.Message);
        var serviceName = Html(string.IsNullOrWhiteSpace(alert.ServiceName) ? "Default Service" : alert.ServiceName);
        var state = Html(alert.State.ToString());
        var timestamp = Html(alert.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        var traceId = Html(string.IsNullOrWhiteSpace(alert.TraceId) ? "—" : alert.TraceId);
        var observed = Html(FormatMetric(alert.TriggerValue));
        var threshold = Html(FormatMetric(alert.ThresholdValue));
        var safeLink = BuildAlertLink(settings.DashboardBaseUrl, alert, isTest);
        var testBanner = isTest
            ? "<tr><td style=\"background:#0f172a;padding:10px 28px;border-bottom:1px solid #1e293b;\"><span style=\"display:inline-block;background:#1d4ed8;color:#ffffff;font-size:11px;font-weight:700;letter-spacing:0.06em;padding:3px 9px;border-radius:999px;\">TEST DELIVERY</span><span style=\"color:#cbd5e1;font-size:12px;margin-left:10px;\">This is a test alert sent to verify your SMTP channel configuration.</span></td></tr>"
            : string.Empty;

        var ctaBlock = !string.IsNullOrEmpty(safeLink)
            ? $@"<tr>
  <td style=""padding:4px 28px 24px 28px;"">
    <a href=""{Html(safeLink)}"" style=""display:inline-block;background:#2563eb;color:#ffffff;text-decoration:none;font-size:13px;font-weight:600;padding:11px 20px;border-radius:8px;"">Inspect in RuntimeLens Dashboard &rarr;</a>
  </td>
</tr>"
            : string.Empty;

        return $@"<!DOCTYPE html>
<html lang=""en"">
<head>
  <meta charset=""utf-8"" />
  <meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
  <title>{ruleName}</title>
</head>
<body style=""margin:0;padding:0;background-color:#f1f5f9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#0f172a;"">
  <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""background-color:#f1f5f9;padding:28px 14px;"">
    <tr>
      <td align=""center"">
        <table role=""presentation"" width=""600"" cellpadding=""0"" cellspacing=""0"" style=""max-width:600px;width:100%;background-color:#ffffff;border-radius:14px;overflow:hidden;border:1px solid #e2e8f0;box-shadow:0 8px 24px rgba(15,23,42,0.08);"">
          <!-- Top Severity Strip -->
          <tr>
            <td style=""height:5px;background-color:{accentHex};line-height:5px;font-size:5px;"">&nbsp;</td>
          </tr>
          {testBanner}
          <!-- Header -->
          <tr>
            <td style=""background-color:#0b1120;padding:22px 28px;"">
              <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"">
                <tr>
                  <td style=""vertical-align:middle;"">
                    <div style=""font-size:11px;font-weight:700;letter-spacing:0.09em;text-transform:uppercase;color:#94a3b8;"">RuntimeLens Observability</div>
                    <div style=""margin-top:6px;font-size:20px;font-weight:700;color:#f8fafc;line-height:1.3;"">{ruleName}</div>
                  </td>
                  <td align=""right"" style=""vertical-align:top;padding-left:12px;"">
                    <span style=""display:inline-block;background-color:{badgeBg};color:{badgeText};border:1px solid {accentHex};font-size:11px;font-weight:800;letter-spacing:0.06em;padding:5px 11px;border-radius:999px;"">{sevLabel}</span>
                  </td>
                </tr>
              </table>
            </td>
          </tr>

          <!-- Alert Message Box -->
          <tr>
            <td style=""padding:24px 28px 16px 28px;"">
              <div style=""font-size:11px;font-weight:700;text-transform:uppercase;letter-spacing:0.06em;color:#64748b;margin-bottom:8px;"">Alert Summary</div>
              <div style=""background-color:#f8fafc;border:1px solid #e2e8f0;border-left:4px solid {accentHex};border-radius:8px;padding:14px 16px;font-size:14px;line-height:1.6;color:#1e293b;"">{message}</div>
            </td>
          </tr>

          <!-- Telemetry Metadata Table -->
          <tr>
            <td style=""padding:4px 28px 20px 28px;"">
              <table role=""presentation"" width=""100%"" cellpadding=""0"" cellspacing=""0"" style=""border:1px solid #e2e8f0;border-radius:10px;border-collapse:separate;border-spacing:0;overflow:hidden;"">
                <tr>
                  <td width=""50%"" style=""padding:12px 14px;border-bottom:1px solid #e2e8f0;border-right:1px solid #e2e8f0;background:#ffffff;"">
                    <div style=""font-size:11px;color:#64748b;text-transform:uppercase;letter-spacing:0.05em;"">Service</div>
                    <div style=""margin-top:4px;font-size:13px;font-weight:600;color:#0f172a;"">{serviceName}</div>
                  </td>
                  <td width=""50%"" style=""padding:12px 14px;border-bottom:1px solid #e2e8f0;background:#ffffff;"">
                    <div style=""font-size:11px;color:#64748b;text-transform:uppercase;letter-spacing:0.05em;"">State</div>
                    <div style=""margin-top:4px;font-size:13px;font-weight:600;color:#0f172a;"">{state}</div>
                  </td>
                </tr>
                <tr>
                  <td width=""50%"" style=""padding:12px 14px;border-bottom:1px solid #e2e8f0;border-right:1px solid #e2e8f0;background:#f8fafc;"">
                    <div style=""font-size:11px;color:#64748b;text-transform:uppercase;letter-spacing:0.05em;"">Observed Value</div>
                    <div style=""margin-top:4px;font-size:14px;font-weight:700;color:{accentHex};font-family:Consolas,Menlo,monospace;"">{observed}</div>
                  </td>
                  <td width=""50%"" style=""padding:12px 14px;border-bottom:1px solid #e2e8f0;background:#f8fafc;"">
                    <div style=""font-size:11px;color:#64748b;text-transform:uppercase;letter-spacing:0.05em;"">Threshold</div>
                    <div style=""margin-top:4px;font-size:14px;font-weight:700;color:#0f172a;font-family:Consolas,Menlo,monospace;"">{threshold}</div>
                  </td>
                </tr>
                <tr>
                  <td width=""50%"" style=""padding:12px 14px;border-right:1px solid #e2e8f0;background:#ffffff;"">
                    <div style=""font-size:11px;color:#64748b;text-transform:uppercase;letter-spacing:0.05em;"">Timestamp (UTC)</div>
                    <div style=""margin-top:4px;font-size:12px;font-weight:600;color:#334155;font-family:Consolas,Menlo,monospace;"">{timestamp}</div>
                  </td>
                  <td width=""50%"" style=""padding:12px 14px;background:#ffffff;"">
                    <div style=""font-size:11px;color:#64748b;text-transform:uppercase;letter-spacing:0.05em;"">Trace ID</div>
                    <div style=""margin-top:4px;font-size:12px;font-weight:600;color:#334155;font-family:Consolas,Menlo,monospace;word-break:break-all;"">{traceId}</div>
                  </td>
                </tr>
              </table>
            </td>
          </tr>

          {ctaBlock}

          <!-- Footer -->
          <tr>
            <td style=""background-color:#f8fafc;border-top:1px solid #e2e8f0;padding:16px 28px;font-size:11px;color:#64748b;line-height:1.5;"">
              This notification was generated automatically by <strong>RuntimeLens</strong>. You can adjust severity thresholds or notification channels anytime in the Dashboard under <em>Alerts &rarr; Notification Channels</em>.
            </td>
          </tr>
        </table>
      </td>
    </tr>
  </table>
</body>
</html>";
    }

    internal static string BuildSafeDashboardLink(string? rawBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawBaseUrl)) return string.Empty;
        if (!Uri.TryCreate(rawBaseUrl!.Trim(), UriKind.Absolute, out var uri)) return string.Empty;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        return uri.ToString();
    }

    /// <summary>
    /// Link to the trace which caused the alert, or to the list of alerts when the alert does not belong to a trace.
    /// Empty when no valid dashboard address is configured.
    /// </summary>
    internal static string BuildAlertLink(string? rawBaseUrl, DiagnosticAlert alert, bool isTest)
    {
        var baseUrl = BuildSafeDashboardLink(rawBaseUrl);
        if (baseUrl.Length == 0 || isTest) return baseUrl;

        var target = string.IsNullOrWhiteSpace(alert.TraceId)
            ? "view=alerts"
            : "view=traces&trace=" + Uri.EscapeDataString(alert.TraceId.Trim());
        var builder = new UriBuilder(baseUrl);
        var query = builder.Query.TrimStart('?');
        builder.Query = query.Length == 0 ? target : query + "&" + target;
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>Mail headers must not contain line breaks: an alert named by the application must never prevent its own delivery.</summary>
    private static string SingleLine(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i])) chars[i] = ' ';
        }

        return new string(chars);
    }

    private static string FormatMetric(double? val)
        => val.HasValue ? val.Value.ToString("0.##", CultureInfo.InvariantCulture) : "—";

    private static string Html(string? input)
        => WebUtility.HtmlEncode(input ?? string.Empty);
}
