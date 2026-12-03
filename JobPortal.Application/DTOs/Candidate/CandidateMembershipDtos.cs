using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth
{
    // GET /api/candidate/membership/status
    public class CandidateMembershipStatusDto
    {
        public bool Success { get; set; }

        // True once the candidate has paid the registration fee.
        public bool IsMember { get; set; }

        // True when the candidate must pay before applying (the frontend opens the
        // payment popup when this is true).
        public bool PaymentRequired { get; set; }

        // "Razorpay" (India) or "PayPal" (everywhere else), decided from the visitor's IP.
        public string? PaymentGateway { get; set; }

        public Guid? PlanId { get; set; }

        public string? PlanName { get; set; }

        // Plan price before any coupon, in whole currency units.
        public decimal Amount { get; set; }

        public string? Currency { get; set; }

        public string? Region { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    // POST /api/candidate/membership/activate
    //
    // Sent after the gateway reports success. Exactly one gateway's proof is sent:
    //   Razorpay -> RazorpayOrderId + RazorpayPaymentId + RazorpaySignature
    //   PayPal   -> PayPalOrderId (already captured)
    // Everything is re-verified on the server before the membership is activated.
    public class ActivateCandidateMembershipRequestDto
    {
        // The plan echoed back from the create-order response.
        [Required(ErrorMessage = "Membership plan is required.")]
        public Guid PlanId { get; set; }

        // Coupon used on the checkout. Validated again server-side.
        public string? CouponCode { get; set; }

        public string? RazorpayOrderId { get; set; }
        public string? RazorpayPaymentId { get; set; }
        public string? RazorpaySignature { get; set; }

        public string? PayPalOrderId { get; set; }
    }

    public class ActivateCandidateMembershipResponseDto
    {
        public bool Success { get; set; }

        public bool IsMember { get; set; }

        // True when the membership was already active and nothing was charged/recorded now.
        public bool AlreadyMember { get; set; }

        public Guid? PlanId { get; set; }

        public string? PlanName { get; set; }

        public DateTime? MembershipPurchasedAt { get; set; }

        public string Message { get; set; } = string.Empty;
    }
}