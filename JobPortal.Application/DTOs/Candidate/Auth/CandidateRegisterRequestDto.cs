using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth;

// Registration can be free OR paid:
//   - Payment omitted  -> free registration; the membership fee is collected later, when the
//                         candidate first applies for a job (see /api/candidate/membership/*).
//   - Payment supplied -> the fee is verified and the candidate is created as a member.
public class CandidateRegisterRequestDto
{
    [Required]
    public string FullName { get; set; } = string.Empty;

    [Required]
    public string OtpToken { get; set; } = string.Empty;

    [Required]
    public string CountryCode { get; set; } = string.Empty;

    [Required]
    public string MobileNumber { get; set; } = string.Empty;

    public string? Email { get; set; }

    [Required]
    public bool TermsAccepted { get; set; }

    // Optional. See CandidateRegistrationPaymentDto.
    public CandidateRegistrationPaymentDto? Payment { get; set; }
}