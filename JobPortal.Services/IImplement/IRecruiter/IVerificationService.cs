using JobPortal.Application.DTOs.Recruiter.CompanyProfile;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace JobPortal.Services.IImplement.IRecruiter
{
    public interface IVerificationService
    {
        Task<VerificationDashboardResponseDto?> GetVerificationDashboardAsync(
            Guid employerId);

        Task<bool> UploadDocumentAsync(
            Guid employerId,
            UploadVerificationDocumentRequestDto request);

        /// <summary>
        /// Replaces the file of an existing verification document.
        /// The document goes back to Pending for admin review.
        /// </summary>
        Task<ReuploadVerificationDocumentResult> ReuploadDocumentAsync(
            Guid employerId,
            Guid documentId,
            IFormFile file);

        Task<List<DocumentViewResponseDto>> GetDocumentTypesAsync(Guid? employerId = null);
    }
}