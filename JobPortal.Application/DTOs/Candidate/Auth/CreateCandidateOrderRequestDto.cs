namespace JobPortal.Application.DTOs.Candidate.Auth
{
    // POST /api/candidate/membership/create-order (Razorpay, India)
    //
    // The amount is deliberately NOT sent by the client: it is always resolved
    // server-side from the active, admin-managed Candidate MembershipPlan. The pricing
    // region is fixed to India for Razorpay, so only the coupon is accepted here.
    public class CreateCandidateOrderRequestDto
    {
        public string? CouponCode { get; set; }
    }
}