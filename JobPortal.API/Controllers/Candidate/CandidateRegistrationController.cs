using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Services.IImplement.ICandidate;
using JobPortal.Services.Implement;
using JobPortal.Services.Implement.Candidate;
using Microsoft.AspNetCore.Mvc;

namespace JobPortal.API.Controllers.Candidate
{
    [ApiController]
    [Route("api/candidate/registration")]
    public class CandidateRegistrationController : ControllerBase
    {
        private readonly ICandidateRegistrationService _candidateRegistrationService;
        private readonly VisitorCountryService _visitorCountry;

        public CandidateRegistrationController(
            ICandidateRegistrationService candidateRegistrationService,
            VisitorCountryService visitorCountry)
        {
            _candidateRegistrationService = candidateRegistrationService;
            _visitorCountry = visitorCountry;
        }

        // Payment is optional. Only look up the visitor's country (which decides the
        // gateway and plan) when a payment is attached to the registration.
        private async Task<VisitorCountryResult?> ResolveVisitorIfPayingAsync(
            CandidateRegistrationPaymentDto? payment,
            CancellationToken ct) =>
            payment?.HasProof == true
                ? await _visitorCountry.ResolveAsync(HttpContext.Connection.RemoteIpAddress, ct)
                : null;


        [HttpPost("google")]
        public async Task<IActionResult> GoogleRegister(
            CandidateGoogleRegisterRequestDto request,
            CancellationToken cancellationToken)
        {
            var visitor = await ResolveVisitorIfPayingAsync(request.Payment, cancellationToken);

            var result = await _candidateRegistrationService.GoogleRegisterAsync(
                request,
                HttpContext.Connection.RemoteIpAddress?.ToString() ?? "",
                visitor);

            return result.Success ? Ok(result) : BadRequest(result);
        }




        [HttpPost("linkedin")]
        public async Task<IActionResult> LinkedInRegister(
            CandidateLinkedInRegisterRequestDto request,
            CancellationToken cancellationToken)
        {
            var visitor = await ResolveVisitorIfPayingAsync(request.Payment, cancellationToken);

            var result = await _candidateRegistrationService.LinkedInRegisterAsync(
                request,
                HttpContext.Connection.RemoteIpAddress?.ToString() ?? "",
                visitor);

            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpPost("google/verify")]
        public async Task<IActionResult> GoogleVerify(GoogleVerifyRequestDto request)
        {
            var result = await _candidateRegistrationService.GoogleVerifyAsync(request);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        [HttpPost("linkedin/verify")]
        public async Task<IActionResult> LinkedInVerify(LinkedInVerifyRequestDto request)
        {
            var result = await _candidateRegistrationService.LinkedInVerifyAsync(request);
            return result.Success ? Ok(result) : BadRequest(result);
        }
    }
}