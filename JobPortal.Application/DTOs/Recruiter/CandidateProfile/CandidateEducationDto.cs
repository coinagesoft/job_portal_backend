using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace JobPortal.Application.DTOs.Recruiter.CandidateProfile
{
    public class CandidateEducationDto
    {
        public Guid EducationId { get; set; }

        public string EducationLevel { get; set; } = string.Empty;

        public string? InstituteName { get; set; }

        public short? PassoutYear { get; set; }

        public bool IsAiVerified { get; set; }

        public string? CertificateUrl { get; set; }

        // True only for an unlocked candidate who has a certificate; the file is read via the
        // recruiter-protected .../certificate/view endpoint, never by URL.
        public bool HasCertificate { get; set; }
    }
}