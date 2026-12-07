using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth
{
    // Optional payment proof that can be attached to ANY candidate registration request
    // (mobile/email OTP, Google, LinkedIn).
    //
    //   Payment == null (or no proof inside)  -> free registration. The candidate is created
    //                                            as a non-member and is asked to pay when they
    //                                            first apply for a job.
    //   Payment with proof                    -> the payment is verified server-side, and the
    //                                            candidate is created already as a member.
    //
    // Exactly one gateway's proof is sent:
    //   Razorpay -> RazorpayOrderId + RazorpayPaymentId + RazorpaySignature
    //   PayPal   -> PayPalOrderId (already captured)
    //
    // The plan, price and currency are NEVER taken from the client: they are resolved from
    // the visitor's detected region and re-checked against what the gateway really charged.
    public class CandidateRegistrationPaymentDto
    {
        public string? CouponCode { get; set; }

        public string? RazorpayOrderId { get; set; }
        public string? RazorpayPaymentId { get; set; }
        public string? RazorpaySignature { get; set; }

        public string? PayPalOrderId { get; set; }

        public bool HasPayPalProof =>
            !string.IsNullOrWhiteSpace(PayPalOrderId);

        public bool HasRazorpayProof =>
            !string.IsNullOrWhiteSpace(RazorpayOrderId) ||
            !string.IsNullOrWhiteSpace(RazorpayPaymentId) ||
            !string.IsNullOrWhiteSpace(RazorpaySignature);

        // True when the client attached any payment proof at all.
        public bool HasProof => HasPayPalProof || HasRazorpayProof;
    }

    // POST /api/candidate/registration/payment/create-order
    // POST /api/candidate/registration/payment/paypal/create-order
    //
    // Anonymous (the candidate does not exist yet). The order is bound to the
    // registration credential the candidate already holds: the OtpToken returned by
    // verify-otp, or the Google / LinkedIn access token. Send exactly one of them.
    public class CreateRegistrationPaymentOrderRequestDto
    {
        public string? OtpToken { get; set; }

        public string? SocialAccessToken { get; set; }

        public string? CouponCode { get; set; }

        public string? BindingCredential =>
            !string.IsNullOrWhiteSpace(OtpToken) ? OtpToken!.Trim()
            : !string.IsNullOrWhiteSpace(SocialAccessToken) ? SocialAccessToken!.Trim()
            : null;
    }

    // POST /api/candidate/registration/payment/paypal/capture
    public class CaptureRegistrationPayPalRequestDto
    {
        [Required]
        public string PayPalOrderId { get; set; } = string.Empty;

        public string? OtpToken { get; set; }

        public string? SocialAccessToken { get; set; }

        public string? BindingCredential =>
            !string.IsNullOrWhiteSpace(OtpToken) ? OtpToken!.Trim()
            : !string.IsNullOrWhiteSpace(SocialAccessToken) ? SocialAccessToken!.Trim()
            : null;
    }
}