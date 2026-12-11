using JobPortal.Domain.Enums.RecruiterEnums;
using System.Net;

namespace JobPortal.Services.Implement.Admin
{
    /// <summary>
    /// Builds the e-mail sent to a recruiter when an admin verifies,
    /// rejects, or asks for resubmission of a verification document.
    /// All user-supplied text (names, admin remarks) is HTML-encoded.
    /// </summary>
    internal static class DocumentStatusEmailTemplate
    {
        public static bool IsEmailStatus(VerificationDocumentStatus status) =>
            status == VerificationDocumentStatus.Approved ||
            status == VerificationDocumentStatus.Rejected ||
            status == VerificationDocumentStatus.Resubmission;

        public static (string Subject, string Html) Build(
            VerificationDocumentStatus status,
            string recipientName,
            string companyName,
            string documentName,
            string? reason,
            string portalUrl)
        {
            var name = WebUtility.HtmlEncode(
                string.IsNullOrWhiteSpace(recipientName) ? "there" : recipientName.Trim());
            var company = WebUtility.HtmlEncode(companyName ?? string.Empty);
            var doc = WebUtility.HtmlEncode(documentName);
            var url = WebUtility.HtmlEncode(portalUrl);
            var hasReason = !string.IsNullOrWhiteSpace(reason);
            var reasonHtml = hasReason
                ? WebUtility.HtmlEncode(reason!.Trim()).Replace("\n", "<br/>")
                : string.Empty;

            string subject, heading, badgeText, badgeBg, badgeFg, intro, reasonLabel, nextStep, ctaText;

            switch (status)
            {
                case VerificationDocumentStatus.Approved:
                    subject = $"Your document has been verified - {documentName}";
                    heading = "Document verified";
                    badgeText = "VERIFIED";
                    badgeBg = "#e8f5e9"; badgeFg = "#2e7d32";
                    intro = $"Good news! Your document <strong>{doc}</strong> has been reviewed and verified by our team.";
                    reasonLabel = "Note from our team";
                    nextStep = "No further action is needed for this document.";
                    ctaText = "View my documents";
                    break;

                case VerificationDocumentStatus.Rejected:
                    subject = $"Your document was rejected - {documentName}";
                    heading = "Document rejected";
                    badgeText = "REJECTED";
                    badgeBg = "#fdecea"; badgeFg = "#c62828";
                    intro = $"Unfortunately, your document <strong>{doc}</strong> could not be verified and has been rejected.";
                    reasonLabel = "Reason for rejection";
                    nextStep = "Please review the reason above and upload a corrected document from your verification page.";
                    ctaText = "Upload a new document";
                    break;

                default: // Resubmission
                    subject = $"Action required: please resubmit {documentName}";
                    heading = "Resubmission requested";
                    badgeText = "RESUBMISSION REQUIRED";
                    badgeBg = "#eff6ff"; badgeFg = "#1d4ed8";
                    intro = $"Our team has reviewed your document <strong>{doc}</strong> and needs you to submit it again.";
                    reasonLabel = "What needs to be fixed";
                    nextStep = "Please upload an updated document from your verification page so we can continue the review.";
                    ctaText = "Resubmit document";
                    break;
            }

            var reasonBlock = hasReason
                ? $@"<div style='background:#f8fafc;border-left:4px solid {badgeFg};padding:14px 16px;margin:20px 0;border-radius:4px;'>
<p style='margin:0 0 6px;font-size:12px;font-weight:bold;color:#64748b;text-transform:uppercase;letter-spacing:.5px;'>{reasonLabel}</p>
<p style='margin:0;font-size:14px;color:#1e293b;line-height:1.5;'>{reasonHtml}</p>
</div>"
                : string.Empty;

            var companyLine = string.IsNullOrWhiteSpace(company)
                ? string.Empty
                : $"<p style='margin:0 0 4px;color:#64748b;font-size:13px;'>Company: <strong>{company}</strong></p>";

            var html = $@"<!DOCTYPE html>
<html>
<head><meta charset='UTF-8'></head>
<body style='font-family:Arial,sans-serif;background:#f5f5f5;padding:30px;'>
<div style='max-width:600px;background:#ffffff;padding:30px;margin:auto;border-radius:8px;box-shadow:0 2px 10px rgba(0,0,0,0.08);'>

<h2 style='margin-top:0;color:#122359;'>{heading}</h2>

<span style='display:inline-block;background:{badgeBg};color:{badgeFg};padding:4px 12px;border-radius:12px;font-size:11px;font-weight:bold;'>{badgeText}</span>

<p style='margin-top:20px;'>Hello {name},</p>
{companyLine}
<p>{intro}</p>

{reasonBlock}

<p>{nextStep}</p>

<p style='margin:25px 0;'>
<a href='{url}' style='background:#122359;color:#ffffff;padding:12px 22px;text-decoration:none;border-radius:6px;font-size:14px;font-weight:bold;'>{ctaText}</a>
</p>

<hr style='border:none;border-top:1px solid #eee;'/>
<p style='font-size:12px;color:#888;margin-top:20px;'>Regards,<br/><strong>Job Portal Verification Team</strong></p>
</div>
</body>
</html>";

            return (subject, html);
        }
    }
}