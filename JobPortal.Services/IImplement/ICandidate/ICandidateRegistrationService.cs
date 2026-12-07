using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Application.DTOs.Recruiter.Auth;
using JobPortal.Services.Implement;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace JobPortal.Services.IImplement.ICandidate
{
    public interface ICandidateRegistrationService
    {
        Task<AuthResponseDto> GoogleRegisterAsync(CandidateGoogleRegisterRequestDto request, string ipAddress, VisitorCountryResult? visitor = null);
        Task<AuthResponseDto> LinkedInRegisterAsync(CandidateLinkedInRegisterRequestDto request, string ipAddress, VisitorCountryResult? visitor = null);
        Task<SocialVerifyResponseDto> GoogleVerifyAsync(GoogleVerifyRequestDto request);
        Task<SocialVerifyResponseDto> LinkedInVerifyAsync(LinkedInVerifyRequestDto request);
    }
}