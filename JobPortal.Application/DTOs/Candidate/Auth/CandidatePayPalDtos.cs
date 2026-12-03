using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth
{
    // POST /api/candidate/membership/paypal/create-order
    //
    // Authenticated. The candidate comes from the JWT; the price, currency and plan
    // are always resolved server-side from the visitor's detected region. The PayPal
    // order is bound to the logged-in candidate, so it can't be used by anyone else.
    public class CreateCandidatePayPalOrderRequestDto
    {
        public string? CouponCode { get; set; }
    }

    // POST /api/candidate/membership/paypal/capture
    public class CaptureCandidatePayPalRequestDto
    {
        [Required]
        public string PayPalOrderId { get; set; } = string.Empty;
    }

    public class CaptureCandidatePayPalResponseDto
    {
        public bool Success { get; set; }

        // True once PayPal reports both the order and its capture COMPLETED.
        public bool Captured { get; set; }

        public string PayPalOrderId { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }
}