using System.ComponentModel.DataAnnotations;

namespace JobPortal.Application.DTOs.Candidate.Auth;

// Registration is free. The membership fee is collected later, when the candidate
// first applies for a job (see /api/candidate/membership/*).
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
}