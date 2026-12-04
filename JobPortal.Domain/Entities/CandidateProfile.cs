using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace JobPortal.Domain.Entities;

public class CandidateProfile
{
    public Guid CandidateId { get; set; }
    public Guid UserId { get; set; }
    public string FullName { get; set; } = default!;
    public string? ProfilePhotoUrl { get; set; }
    public string? Role { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public string? Gender { get; set; }                 // Male | Female | Prefer_Not_To_Say
    public string? Nationality { get; set; }
    public string? CurrentCity { get; set; }
    public string? CurrentState { get; set; }
    public string? PreferredWorkLocation { get; set; }
    public int? PreferredSalary { get; set; }
    public string AvailabilityStatus { get; set; } = "Available";
    public string? AvailableIn { get; set; }
    public DateTime? AvailabilityUpdatedAt { get; set; }
    public bool DisabilityStatus { get; set; } = false;
    public string? DisabilityNote { get; set; }
    public string? PrimaryTrade { get; set; }
    public Guid? TradeCategoryId { get; set; }

    public Guid? SubTradeId { get; set; }
    public int TotalExperienceYears { get; set; } = 0;
    public bool ItiCertified { get; set; } = false;
    public string? ItiTrade { get; set; }
    public string? ItiMarks { get; set; }
    public string? ItiCollege { get; set; }
    public string? Band { get; set; }
    public byte? AiMatchScore { get; set; }
    public string ProfileStatus { get; set; } = "Active";
    public byte ProfileCompletionPct { get; set; } = 0;
    public string? ReengagementResponse { get; set; }
    public DateTime? LastAppliedAt { get; set; }
    public string? FcmToken { get; set; }
    public string? AdminNotes { get; set; }
    public bool WelcomeEmailSent { get; set; } = false;
    public bool NewsletterOptIn { get; set; } = false;
    public bool TempPasswordFlag { get; set; } = false;
    public string? Pincode { get; set; }

    public string? ProfessionalSummary { get; set; }

    public string? ProfilePhotoPublicId { get; set; }
    public string? About { get; set; }

    public string? NoticePeriod { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    // ===========================
    // Live location (auto-synced from web/mobile once the candidate
    // grants browser/device geolocation permission). CurrentCity /
    // CurrentState above stay as the candidate's manually-entered
    // profile location and are untouched by this — these fields are
    // the raw last-known coordinates used for proximity features.
    // ===========================
    public double? CurrentLatitude { get; set; }
    public double? CurrentLongitude { get; set; }
    public bool LocationPermissionGranted { get; set; } = false;
    public DateTime? LocationUpdatedAt { get; set; }
    // Human-readable area label (suburb, city, state, country) resolved from the
    // coordinates. Shown to recruiters; no street-level detail is stored.
    public string? CurrentLocationAddress { get; set; }

    // ===========================
    // Candidate lifetime membership (the one-time ₹100-style fee taken
    // at registration). Price/name/region come from the admin-managed
    // MembershipPlan (PlanType = Candidate) that was active at the time
    // of purchase — see CandidateAuthService.RegisterAsync /
    // CandidateRegistrationService.GoogleRegisterAsync/LinkedInRegisterAsync.
    // ===========================
    public bool IsMember { get; set; } = false;
    public Guid? MembershipPlanId { get; set; }
    public DateTime? MembershipPurchasedAt { get; set; }

    // ===========================
    // Portal-generated CV (built from current profile data, kept
    // separate from the originally uploaded resume in Cvs below —
    // the original is retained as an audit/backup copy).
    // ===========================
    public string? GeneratedCvFileUrl { get; set; }
    public string? GeneratedCvPublicId { get; set; }
    public DateTime? GeneratedCvUpdatedAt { get; set; }

    // Navigation
    public User User { get; set; } = default!;
    public ICollection<CandidateEducation> Educations { get; set; } = new List<CandidateEducation>();
    public ICollection<CandidateWorkHistory> WorkHistories { get; set; } = new List<CandidateWorkHistory>();
    public ICollection<CandidateSkill> Skills { get; set; } = new List<CandidateSkill>();
    public ICollection<CandidateCv> Cvs { get; set; } = new List<CandidateCv>();
    public CandidateNotificationSetting? NotificationSetting { get; set; }

    public CandidatePreferenceSetting? PreferenceSetting { get; set; }

    public ICollection<KycVerification> KycVerifications { get; set; }
    = new List<KycVerification>();

    public ICollection<PassportVerification> PassportVerifications { get; set; }
        = new List<PassportVerification>();

}