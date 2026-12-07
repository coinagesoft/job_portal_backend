using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Application.DTOs.Recruiter.Auth;
using JobPortal.Services.Implement;

namespace JobPortal.Services.IImplement.ICandidate;

public interface ICandidateAuthService
{
    Task<CandidateRegisterResponseDto> RegisterAsync(
        CandidateRegisterRequestDto request,
        string ipAddress,
        VisitorCountryResult? visitor = null);

    Task<SendOtpResponseDto> SendRegistrationOtpAsync(
        CandidateSendOtpRequestDto request,
        string ipAddress);

    Task<AuthResponseDto> VerifyOtpAsync(
        CandidateVerifyOtpRequestDto request,
        string ipAddress);
}