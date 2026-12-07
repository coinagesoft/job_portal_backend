using JobPortal.Application.DTOs.Admin.Coupons;
using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Application.DTOs.Recruiter.Auth;
using JobPortal.Services.IImplement.ICandidate;
using JobPortal.Services.IImplement.ICoupon;
using JobPortal.Services.Implement;
using JobPortal.Services.Implement.Candidate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace JobPortal.API.Controllers.Candidate;

[ApiController]
[Route("api/candidate/auth")]
[Produces("application/json")]
public class CandidateAuthController : ControllerBase
{
    private readonly ICandidateAuthService _service;
    private readonly ILogger<CandidateAuthController> _logger;
    private readonly ICouponValidationService _couponValidationService;
    private readonly VisitorCountryService _visitorCountry;
    public CandidateAuthController(
        ICandidateAuthService service,
          ICouponValidationService couponValidationService,
        VisitorCountryService visitorCountry,
        ILogger<CandidateAuthController> logger)
    {
        _service = service;
        _visitorCountry = visitorCountry;
        _couponValidationService = couponValidationService;
        _logger = logger;
    }

    private string GetIp() =>
        HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    [HttpPost("register")]
    [ProducesResponseType(typeof(CandidateRegisterResponseDto), 200)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Register(
        [FromBody] CandidateRegisterRequestDto request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            // Payment during registration is optional. Only look up the visitor's country
            // (which decides the gateway and the plan) when a payment is attached.
            VisitorCountryResult? visitor = null;

            if (request.Payment?.HasProof == true)
            {
                visitor = await _visitorCountry.ResolveAsync(
                    HttpContext.Connection.RemoteIpAddress,
                    cancellationToken);
            }

            var result = await _service.RegisterAsync(
                request,
                GetIp(),
                visitor);

            return result.Success
                ? Ok(result)
                : BadRequest(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Candidate Register error");

            return StatusCode(
                500,
                new
                {
                    Success = false,
                    Message = "Internal server error"
                });
        }
    }
    [HttpPost("send-otp")]


    public async Task<IActionResult> SendRegistrationOtp(
     [FromBody] CandidateSendOtpRequestDto request)
    {
        var result =
            await _service.SendRegistrationOtpAsync(
                request,
                GetIp());

        return result.Success
            ? Ok(result)
            : BadRequest(result);
    }

    [HttpPost("verify-otp")]
    public async Task<IActionResult> VerifyOtp(
        [FromBody] CandidateVerifyOtpRequestDto request)
    {
        var result =
            await _service.VerifyOtpAsync(
                request,
                GetIp());

        return result.Success
            ? Ok(result)
            : BadRequest(result);
    }

    [HttpPost("validate-coupon")]
    [AllowAnonymous]
    public async Task<IActionResult> ValidateCoupon(
    [FromBody] ValidateCouponRequestDto request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await _couponValidationService.ValidateCouponAsync(
            request,
            Guid.Empty);

        return result.IsValid
            ? Ok(result)
            : BadRequest(result);
    }
}