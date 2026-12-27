using System.Net;
using System.Net.Mail;
using System.Text;
using HeapCare.Site.Services.Enquiries;

namespace HeapCare.Site.Services.Email;

public static class EmailMessageBuilder
{
    public const string DemoAdminSubject = "[HeapCare] New Demo Request";
    public const string DemoVisitorSubject = "We received your HeapCare demo request";
    public const string ContactAdminSubject = "[HeapCare] New Website Enquiry";
    public const string ContactVisitorSubject = "We received your HeapCare enquiry";

    public static string SanitizeHeaderValue(string? value, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value.Trim())
        {
            if (ch is '\r' or '\n' || char.IsControl(ch)) continue;
            sb.Append(ch);
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString().Trim();
    }

    public static string SanitizeEmailAddress(string? value)
    {
        var cleaned = SanitizeHeaderValue(value, 254);
        if (string.IsNullOrWhiteSpace(cleaned) || !MailAddress.TryCreate(cleaned, out var parsed) || parsed.Address != cleaned)
            throw new ArgumentException("Invalid email address.", nameof(value));
        return parsed.Address;
    }

    public static string EncodeBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string BuildRawMimeMessage(
        string fromAddress,
        string fromName,
        string toAddress,
        string? replyToAddress,
        string subject,
        string plainTextBody,
        string htmlBody)
    {
        var safeFrom = SanitizeEmailAddress(fromAddress);
        var safeFromName = SanitizeHeaderValue(fromName, 80).Replace("\"", string.Empty);
        var safeTo = SanitizeEmailAddress(toAddress);
        var safeSubject = SanitizeHeaderValue(subject, 200);
        var boundary = $"heapcare_{Guid.NewGuid():N}";

        var sb = new StringBuilder();
        sb.Append($"From: \"{safeFromName}\" <{safeFrom}>\r\n");
        sb.Append($"To: {safeTo}\r\n");
        if (!string.IsNullOrWhiteSpace(replyToAddress))
        {
            sb.Append($"Reply-To: {SanitizeEmailAddress(replyToAddress)}\r\n");
        }
        sb.Append($"Subject: {EncodeRfc2047IfNeeded(safeSubject)}\r\n");
        sb.Append("MIME-Version: 1.0\r\n");
        sb.Append($"Content-Type: multipart/alternative; boundary=\"{boundary}\"\r\n");
        sb.Append("\r\n");
        sb.Append($"--{boundary}\r\n");
        sb.Append("Content-Type: text/plain; charset=\"UTF-8\"\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(plainTextBody), Base64FormattingOptions.InsertLineBreaks));
        sb.Append("\r\n");
        sb.Append($"--{boundary}\r\n");
        sb.Append("Content-Type: text/html; charset=\"UTF-8\"\r\n");
        sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
        sb.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(htmlBody), Base64FormattingOptions.InsertLineBreaks));
        sb.Append("\r\n");
        sb.Append($"--{boundary}--\r\n");

        return EncodeBase64Url(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private static string EncodeRfc2047IfNeeded(string value)
    {
        if (value.All(c => c >= 32 && c <= 126)) return value;
        return $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";
    }

    public static (string Subject, string HtmlBody, string PlainTextBody) BuildAdminNotification(StoredEnquiry enquiry)
    {
        var isDemo = enquiry.Kind == EnquiryKind.Demo;
        var subject = isDemo ? DemoAdminSubject : ContactAdminSubject;
        var category = isDemo ? "Demo Request" : "Website Enquiry";
        var timestamp = enquiry.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

        var rows = new List<(string Label, string Value)>
        {
            ("Enquiry Reference", enquiry.ReferenceNumber),
            ("Category", category),
            ("Submitted At", timestamp),
            ("Full Name", enquiry.FullName),
            ("Email", enquiry.Email),
        };
        if (!string.IsNullOrWhiteSpace(enquiry.OrganizationName)) rows.Add(("Hospital / Organization", enquiry.OrganizationName));
        if (!string.IsNullOrWhiteSpace(enquiry.PhoneNumber)) rows.Add(("Phone Number", enquiry.PhoneNumber));
        if (!string.IsNullOrWhiteSpace(enquiry.Designation)) rows.Add(("Designation / Role", enquiry.Designation));
        if (!string.IsNullOrWhiteSpace(enquiry.AreasOfInterest)) rows.Add(("Areas of Interest", enquiry.AreasOfInterest));
        if (!isDemo && !string.IsNullOrWhiteSpace(enquiry.Subject)) rows.Add(("Subject", enquiry.Subject));
        if (!string.IsNullOrWhiteSpace(enquiry.Message)) rows.Add(("Message", enquiry.Message));

        var htmlRows = string.Concat(rows.Select(r =>
            $"<tr><td style=\"padding:8px 12px;border:1px solid #dce3ee;background:#f4f7fb;font-weight:600;color:#1d324d;width:210px;\">{WebUtility.HtmlEncode(r.Label)}</td>" +
            $"<td style=\"padding:8px 12px;border:1px solid #dce3ee;color:#1c2738;white-space:pre-wrap;\">{WebUtility.HtmlEncode(r.Value)}</td></tr>"));

        var html = WrapLayout(
            category,
            $"New {category} Received",
            $"<p style=\"margin:0 0 14px;color:#334155;\">A visitor submitted a new {WebUtility.HtmlEncode(category.ToLowerInvariant())} through the HeapCare website. Reply directly to this email to respond to the visitor.</p>" +
            $"<table style=\"width:100%;border-collapse:collapse;font-size:14px;\">{htmlRows}</table>");

        var plain = string.Join("\n",
            $"HeapCare — New {category}",
            new string('-', 36),
            string.Join("\n", rows.Select(r => $"{r.Label}: {r.Value}")),
            string.Empty,
            "Note: Reply directly to this email to reach the visitor.");

        return (subject, html, plain);
    }

    public static (string Subject, string HtmlBody, string PlainTextBody) BuildVisitorAcknowledgement(StoredEnquiry enquiry, string contactEmail)
    {
        var isDemo = enquiry.Kind == EnquiryKind.Demo;
        var subject = isDemo ? DemoVisitorSubject : ContactVisitorSubject;
        var heading = isDemo ? "Thank you for requesting a HeapCare walkthrough" : "We received your message";
        var nextStep = isDemo
            ? "We have received your request. Our team will review your requirements and contact you to arrange a suitable demonstration. Please note that this email confirms receipt only and does not represent a booked or confirmed meeting."
            : "We have received your enquiry and our team will review it and follow up with you using the email address you provided.";

        var html = WrapLayout(
            "Enquiry Confirmation",
            heading,
            $"<p style=\"margin:0 0 12px;color:#1e293b;\">Dear {WebUtility.HtmlEncode(enquiry.FullName)},</p>" +
            $"<p style=\"margin:0 0 14px;color:#334155;line-height:1.6;\">{WebUtility.HtmlEncode(nextStep)}</p>" +
            $"<div style=\"background:#f0f6fc;border:1px solid #cfe0f3;border-radius:8px;padding:12px 16px;margin:0 0 16px;\">" +
            $"<div style=\"font-size:12px;color:#475569;text-transform:uppercase;letter-spacing:.04em;\">Enquiry Reference</div>" +
            $"<div style=\"font-size:18px;font-weight:700;color:#0b3c6d;margin-top:2px;\">{WebUtility.HtmlEncode(enquiry.ReferenceNumber)}</div>" +
            $"</div>" +
            $"<p style=\"margin:0 0 8px;color:#475569;font-size:13px;\">For follow-up questions, please reply to this email or contact <a href=\"mailto:{WebUtility.HtmlEncode(contactEmail)}\" style=\"color:#0f5ea8;\">{WebUtility.HtmlEncode(contactEmail)}</a> and quote your reference number.</p>" +
            (isDemo
                ? "<div style=\"background:#f3faf8;border:1px solid #cdeae3;border-radius:8px;padding:12px 16px;margin:14px 0;\">" +
                  "<div style=\"font-size:12px;font-weight:700;color:#102e3a;margin-bottom:6px;\">While you wait — explore HeapCare resources:</div>" +
                  "<ul style=\"margin:0;padding-left:18px;font-size:13px;color:#334155;line-height:1.7;\">" +
                  "<li><a href=\"https://heapcare-site.onrender.com/training\" style=\"color:#0f5ea8;\">Step-by-step role training videos</a></li>" +
                  "<li><a href=\"https://heapcare-site.onrender.com/guide\" style=\"color:#0f5ea8;\">Complete user guide</a></li>" +
                  "<li><a href=\"https://heapcare-site.onrender.com/features\" style=\"color:#0f5ea8;\">Platform capabilities</a></li>" +
                  "</ul>" +
                  "<p style=\"margin:8px 0 0;font-size:12px;color:#475569;\">Our team will send sandbox access instructions directly after reviewing your request.</p></div>"
                : string.Empty) +
            $"<p style=\"margin:14px 0 0;color:#64748b;font-size:12px;\">Please do not share patient records, health information, passwords, or other sensitive data by email.</p>");

        var plain = string.Join("\n",
            $"Dear {enquiry.FullName},",
            string.Empty,
            nextStep,
            string.Empty,
            $"Enquiry Reference: {enquiry.ReferenceNumber}",
            $"Contact Email: {contactEmail}",
            isDemo
                ? "\nExplore HeapCare while you wait:\n- Training Videos: https://heapcare-site.onrender.com/training\n- User Guide: https://heapcare-site.onrender.com/guide\n- Platform Capabilities: https://heapcare-site.onrender.com/features\n\nOur team will share sandbox access instructions directly after reviewing your request."
                : string.Empty,
            string.Empty,
            "Please do not share patient records, health information, passwords, or other sensitive data by email.",
            string.Empty,
            "— HeapCare Team");

        return (subject, html, plain);
    }

    private static string WrapLayout(string badge, string title, string innerHtml) =>
        "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"UTF-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1.0\"></head>" +
        "<body style=\"margin:0;padding:24px;background:#f4f7fb;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Arial,sans-serif;\">" +
        "<table role=\"presentation\" style=\"max-width:620px;margin:0 auto;width:100%;background:#ffffff;border:1px solid #dce3ee;border-radius:10px;overflow:hidden;\">" +
        $"<tr><td style=\"background:linear-gradient(135deg,#0b3c6d,#0f5ea8);padding:20px 24px;color:#ffffff;\">" +
        $"<div style=\"font-size:11px;letter-spacing:.08em;text-transform:uppercase;opacity:.85;\">HeapCare · {WebUtility.HtmlEncode(badge)}</div>" +
        $"<h1 style=\"margin:6px 0 0;font-size:20px;font-weight:700;\">{WebUtility.HtmlEncode(title)}</h1></td></tr>" +
        $"<tr><td style=\"padding:24px;\">{innerHtml}</td></tr>" +
        "<tr><td style=\"background:#f8fafc;border-top:1px solid #e2e8f0;padding:12px 24px;font-size:12px;color:#64748b;\">HeapCare Hospital Management System · Automated website notification</td></tr>" +
        "</table></body></html>";
}
