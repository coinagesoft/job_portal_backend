using System.Security.Claims;
using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Services.Implement;
using JobPortal.Services.Implement.Candidate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JobPortal.API.Controllers.Candidate;

/// <summary>
/// Candidate registration fee, paid when the candidate first applies for a job
/// (registration itself is free).
///
/// Typical frontend flow when the candidate clicks "Apply Now":
///   1. GET  status                       -> paymentRequired? gateway? plan/price?
///   2. paymentRequired == true -> open the payment popup:
///        India         : POST create-order        -> Razorpay checkout
///        Outside India : POST paypal/create-order -> PayPal popup -> POST paypal/capture
///   3. POST activate                     -> verified server-side, membership turned on
///   4. POST api/candidate/jobs/{jobId}/apply as usual.
///
/// The gateway is decided from the visitor's IP on the server. The candidate always
/// comes from the JWT, never from the request.
/// </summary>
[ApiController]
[Route("api/candidate/membership")]
[Produces("application/json")]
[Authorize(Roles = "Candidate")]
public class CandidateMembershipController : ControllerBase
{
    private readonly CandidateMembershipPaymentService _payments;
    private readonly VisitorCountryService _visitorCountry;
    private readonly ILogger<CandidateMembershipController> _logger;

    public CandidateMembershipController(
        CandidateMembershipPaymentService payments,
        VisitorCountryService visitorCountry,
        ILogger<CandidateMembershipController> logger)
    {
        _payments = payments;
        _visitorCountry = visitorCountry;
        _logger = logger;
    }

    private Guid GetCandidateId() =>
        Guid.TryParse(User.FindFirstValue("CandidateId"), out var id)
            ? id
            : Guid.Empty;

    private Task<VisitorCountryResult?> ResolveVisitorAsync(CancellationToken ct) =>
        _visitorCountry.ResolveAsync(HttpContext.Connection.RemoteIpAddress, ct);

    /// <summary>Is the registration fee still due, and which gateway / plan / price applies.</summary>
    [HttpGet("status")]
    [ProducesResponseType(typeof(CandidateMembershipStatusDto), 200)]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var candidateId = GetCandidateId();

        if (candidateId == Guid.Empty)
            return Unauthorized(new { message = "Please log in." });

        var visitor = await ResolveVisitorAsync(cancellationToken);

        var result = await _payments.GetStatusAsync(candidateId, visitor);

        return Ok(result);
    }

    /// <summary>Razorpay order (India only).</summary>
    [HttpPost("create-order")]
    [ProducesResponseType(typeof(CreateCandidateOrderResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CreateOrder(
        [FromBody] CreateCandidateOrderRequestDto request,
        CancellationToken cancellationToken)
    {
        var candidateId = GetCandidateId();

        if (candidateId == Guid.Empty)
            return Unauthorized(new { message = "Please log in." });

        // Razorpay is for India only. Only refuse when another country is positively
        // detected, so a brief geolocation outage doesn't block Indian candidates.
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

        var result = await _payments.CreateRazorpayOrderAsync(candidateId, request?.CouponCode);

        return result.Success
            ? Ok(result)
            : BadRequest(result);
    }

    /// <summary>PayPal order (outside India only). Region / price / currency come from the server.</summary>
    [HttpPost("paypal/create-order")]
    [ProducesResponseType(typeof(CreateCandidateOrderResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CreatePayPalOrder(
        [FromBody] CreateCandidatePayPalOrderRequestDto request,
        CancellationToken cancellationToken)
    {
        var candidateId = GetCandidateId();

        if (candidateId == Guid.Empty)
            return Unauthorized(new { message = "Please log in." });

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

        var result = await _payments.CreatePayPalOrderAsync(
            candidateId,
            request?.CouponCode,
            visitor.Region);

        return result.Success
            ? Ok(result)
            : BadRequest(result);
    }

    /// <summary>Capture the approved PayPal order. Then call activate with the PayPalOrderId.</summary>
    [HttpPost("paypal/capture")]
    [ProducesResponseType(typeof(CaptureCandidatePayPalResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> CapturePayPalOrder(
        [FromBody] CaptureCandidatePayPalRequestDto request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var candidateId = GetCandidateId();

        if (candidateId == Guid.Empty)
            return Unauthorized(new { message = "Please log in." });

        var result = await _payments.CapturePayPalOrderAsync(candidateId, request.PayPalOrderId);

        return result.Success
            ? Ok(result)
            : BadRequest(result);
    }

    /// <summary>
    /// Verifies the Razorpay / PayPal payment on the server and activates the
    /// membership. Only after this succeeds can the candidate apply for jobs.
    /// </summary>
    [HttpPost("activate")]
    [ProducesResponseType(typeof(ActivateCandidateMembershipResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Activate(
        [FromBody] ActivateCandidateMembershipRequestDto request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var candidateId = GetCandidateId();

        if (candidateId == Guid.Empty)
            return Unauthorized(new { message = "Please log in." });

        var result = await _payments.ActivateMembershipAsync(candidateId, request);

        return result.Success
            ? Ok(result)
            : BadRequest(result);
    }
}