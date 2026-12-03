using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth
{
    // Registration is free. The membership fee is collected later, when the candidate
    // first applies for a job (see /api/candidate/membership/*).
    public class CandidateLinkedInRegisterRequestDto
    {
        [Required]
        public string AccessToken { get; set; } = default!;   // LinkedIn's access token, obtained from verify step

        [Required(ErrorMessage = "Full name is required.")]
        public string FullName { get; set; } = default!;

        public string? MobileNumber { get; set; }
        public string? CountryCode { get; set; }

        public bool TermsAccepted { get; set; }
    }
}