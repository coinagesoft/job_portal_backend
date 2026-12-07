using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Infrastructure.Persistence;
using JobPortal.Services.Implement;
using JobPortal.Services.Implement.Candidate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JobPortal.API.Controllers.Candidate;

/// <summary>
/// OPTIONAL payment while registering. Registration works both ways:
///
///   Free : register with no Payment  -> candidate is created as a non-member and is asked
///          to pay on the first job application (see CandidateMembershipController).
///   Paid : the frontend uses the endpoints below BEFORE calling the register endpoint,
///          then sends the gateway proof in the register request's "Payment" object.
///
/// Flow when the candidate chooses to pay now (the candidate has no account yet, so these
/// endpoints are anonymous and bound to the registration credential they already hold: the
/// OtpToken returned by verify-otp, or the Google / LinkedIn access token):
///   1. GET  status                      -> gateway / plan / price (decided from the IP)
///   2. India         : POST create-order        -> Razorpay checkout
///      Outside India : POST paypal/create-order -> PayPal popup -> POST paypal/capture
///   3. POST api/candidate/auth/register (or registration/google | linkedin) with Payment.
///      The payment is verified there, and the account is created as a member.
///
/// Nothing is trusted from the client: the plan, price, currency and gateway come from the
/// server; the payment is re-verified against the gateway when registering.
/// </summary>
[ApiController]
[Route("api/candidate/registration/payment")]
[Produces("application/json")]
[AllowAnonymous]
public class CandidateRegistrationPaymentController : ControllerBase
{
    private readonly CandidateMembershipPaymentService _payments;
    private readonly VisitorCountryService _visitorCountry;
    private readonly AppDbContext _context;

    public CandidateRegistrationPaymentController(
        CandidateMembershipPaymentService payments,
        VisitorCountryService visitorCountry,
        AppDbContext context)
    {
        _payments = payments;
        _visitorCountry = visitorCountry;
        _context = context;
    }

    private Task<VisitorCountryResult?> ResolveVisitorAsync(CancellationToken ct) =>
        _visitorCountry.ResolveAsync(HttpContext.Connection.RemoteIpAddress, ct);

    /// <summary>
    /// The registration credential must be real: an OTP token that verify-otp issued and
    /// that has not been consumed yet. Social access tokens are accepted as the binding
    /// credential and are validated by the provider when the registration itself runs.
    /// </summary>
    private async Task<bool> IsCredentialUsableAsync(
        string? otpToken,
        string? socialAccessToken,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(otpToken))
        {
            var token = otpToken.Trim();

            return await _context.OtpVerifications
                .AsNoTracking()
                .AnyAsync(x =>
                    x.VerificationToken == token &&
                    x.IsVerified &&
                    x.Purpose == "CandidateRegistration",
                    ct);
        }

        return !string.IsNullOrWhiteSpace(socialAccessToken) &&
               socialAccessToken.Trim().Length >= 20;
    }

    /// <summary>Gateway / plan / price for the visitor, so the frontend can offer "Pay now".</summary>
    [HttpGet("status")]
    [ProducesResponseType(typeof(CandidateMembershipStatusDto), 200)]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var visitor = await ResolveVisitorAsync(cancellationToken);

        var result = await _payments.GetRegistrationPaymentStatusAsync(visitor);

        return Ok(result);
    }

    /// <summary>Razorpay order (India only).</summary>
    [HttpPost("create-order")]
    [ProducesResponseType(typeof(CreateCandidateOrderResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CreateOrder(
        [FromBody] CreateRegistrationPaymentOrderRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request?.BindingCredential is null ||
            !await IsCredentialUsableAsync(request.OtpToken, request.SocialAccessToken, cancellationToken))
        {
            return BadRequest(new CreateCandidateOrderResponseDto
            {
                Success = false,
                Message = "Please verify your mobile number, email or social account before paying."
            });
        }

        // Only refuse when another country is positively detected, so a brief
        // geolocation outage doesn't block Indian candidates.
        var visitor = await ResolveVisitorAsync(cancellationToken);

        if (visitor is not null &&
            visitor.PaymentGateway != CandidateMembershipPaymentService.GatewayRazorpay)
        {
            return StatusCode(403, new
            {
                Success = false,
                Message = "Razorpay is only available for payments from India. Please pay with PayPal."
            });
        }

        var result = await _payments.CreateRegistrationRazorpayOrderAsync(request.CouponCode);

        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>PayPal order (outside India only).</summary>
    [HttpPost("paypal/create-order")]
    [ProducesResponseType(typeof(CreateCandidateOrderResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CreatePayPalOrder(
        [FromBody] CreateRegistrationPaymentOrderRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request?.BindingCredential is null ||
            !await IsCredentialUsableAsync(request.OtpToken, request.SocialAccessToken, cancellationToken))
        {
            return BadRequest(new CreateCandidateOrderResponseDto
            {
                Success = false,
                PaymentGateway = CandidateMembershipPaymentService.GatewayPayPal,
                Message = "Please verify your mobile number, email or social account before paying."
            });
        }

        // Fail closed: PayPal needs a positively detected non-India country.
        var visitor = await ResolveVisitorAsync(cancellationToken);

        if (visitor is null)
        {
            return StatusCode(503, new
            {
                Success = false,
                Message = "We could not detect your country. Please refresh the page or contact support."
            });
        }

        if (visitor.PaymentGateway != CandidateMembershipPaymentService.GatewayPayPal)
        {
            return StatusCode(403, new
            {
                Success = false,
                Message = "PayPal is not available for payments from India. Please pay with Razorpay."
            });
        }

        var result = await _payments.CreateRegistrationPayPalOrderAsync(
            request.BindingCredential,
            request.CouponCode,
            visitor.Region);

        return result.Success ? Ok(result) : BadRequest(result);
    }

    /// <summary>
    /// Capture the approved PayPal order. Then send the PayPalOrderId in the register
    /// request's Payment object.
    /// </summary>
    [HttpPost("paypal/capture")]
    [ProducesResponseType(typeof(CaptureCandidatePayPalResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CapturePayPalOrder(
        [FromBody] CaptureRegistrationPayPalRequestDto request,
        CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (request.BindingCredential is null ||
            !await IsCredentialUsableAsync(request.OtpToken, request.SocialAccessToken, cancellationToken))
        {
            return BadRequest(new CaptureCandidatePayPalResponseDto
            {
                Success = false,
                PayPalOrderId = request.PayPalOrderId,
                Message = "Please verify your mobile number, email or social account before paying."
            });
        }

        var result = await _payments.CaptureRegistrationPayPalOrderAsync(
            request.PayPalOrderId,
            request.BindingCredential);

        return result.Success ? Ok(result) : BadRequest(result);
    }
}