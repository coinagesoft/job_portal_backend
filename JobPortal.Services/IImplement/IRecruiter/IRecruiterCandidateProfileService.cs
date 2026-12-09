using JobPortal.Application.DTOs.Recruiter.CandidateProfile;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace JobPortal.Services.IImplement.IRecruiter
{
    public interface IRecruiterCandidateProfileService
    {
        Task<RecruiterCandidateProfileResponseDto?> GetFullProfileAsync(
        Guid employerId,
        Guid candidateId,
        Guid? jobId = null);

        Task<(byte[] Bytes, string ContentType)?> GetEducationCertificateFileAsync(
                Guid employerId,
                Guid candidateId,
                Guid educationId);

        Task<CandidateUnlockStatusResponseDto> GetUnlockStatusAsync(
                Guid employerId,
                Guid candidateId);
    }
}