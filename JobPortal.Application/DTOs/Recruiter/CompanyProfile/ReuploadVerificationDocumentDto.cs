using Microsoft.AspNetCore.Http;
using System;

namespace JobPortal.Application.DTOs.Recruiter.CompanyProfile
{
    /// <summary>
    /// Multipart body for replacing the file of an already-uploaded
    /// verification document.
    /// </summary>
    public class ReuploadVerificationDocumentRequestDto
    {
        public IFormFile File { get; set; } = default!;
    }

    public enum ReuploadVerificationDocumentOutcome
    {
        Success = 0,
        EmployerNotFound = 1,
        DocumentNotFound = 2,
        InvalidFile = 3,
        Failed = 4
    }

    public class ReuploadVerificationDocumentResult
    {
        public ReuploadVerificationDocumentOutcome Outcome { get; set; }

        public string Message { get; set; } = string.Empty;

        public bool Success =>
            Outcome == ReuploadVerificationDocumentOutcome.Success;

        public static ReuploadVerificationDocumentResult Ok() => new()
        {
            Outcome = ReuploadVerificationDocumentOutcome.Success,
            Message = "Document re-uploaded successfully. It is now pending verification."
        };

        public static ReuploadVerificationDocumentResult Fail(
            ReuploadVerificationDocumentOutcome outcome,
            string message) => new()
            {
                Outcome = outcome,
                Message = message
            };
    }
}