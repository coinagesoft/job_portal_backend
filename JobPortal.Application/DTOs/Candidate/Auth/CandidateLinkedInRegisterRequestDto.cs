using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth
{
    // Registration can be free OR paid: omit Payment for free registration (the fee is
    // then collected on the first job application), or attach Payment to pay now.
    public class CandidateLinkedInRegisterRequestDto
    {
        [Required]
        public string AccessToken { get; set; } = default!;   // LinkedIn's access token, obtained from verify step

        [Required(ErrorMessage = "Full name is required.")]
        public string FullName { get; set; } = default!;

        public string? MobileNumber { get; set; }
        public string? CountryCode { get; set; }

        public bool TermsAccepted { get; set; }

        // Optional. See CandidateRegistrationPaymentDto.
        public CandidateRegistrationPaymentDto? Payment { get; set; }
    }
}