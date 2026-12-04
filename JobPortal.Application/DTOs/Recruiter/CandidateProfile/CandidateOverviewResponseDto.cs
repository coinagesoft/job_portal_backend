using JobPortal.Application.DTOs.Recruiter.CVSearch;
using System;

namespace JobPortal.Application.DTOs.Recruiter.CandidateProfile
{
    public class CandidateOverviewResponseDto
    {
        public Guid CandidateId { get; set; }

        public string FullName { get; set; } = string.Empty;

        public string? ProfilePhotoUrl { get; set; }

        public string? PrimaryTrade { get; set; }

        /// <summary>
        /// The candidate's self-entered "Trade / Job Title" from their Personal
        /// tab. PrimaryTrade is often null for older profiles (it's only set at
        /// registration or via resume parsing), so the frontend should prefer
        /// Role and fall back to PrimaryTrade.
        /// </summary>
        public string? Role { get; set; }

        public int TotalExperienceYears { get; set; }

        public string? CurrentCity { get; set; }

        public string? CurrentState { get; set; }

        /// <summary>Live location as "City, State", auto-synced from the candidate's device. Null if never shared. Not gated by unlock.</summary>
        public string? CurrentLocationAddress { get; set; }

        public string AvailabilityStatus { get; set; } = string.Empty;

        /// <summary>When a not-available candidate expects to be available (e.g. "1 Month"). Null when available now.</summary>
        public string? AvailableIn { get; set; }

        public string? NoticePeriod { get; set; }

        public byte? AiMatchScore { get; set; }

        public bool IsUnlocked { get; set; }

        // ── AI Job Match (populated when jobId query param is provided) ──
        /// <summary>Title of the job this candidate was scored against.</summary>
        public string? AiMatchedJobTitle { get; set; }

        /// <summary>Detailed AI score breakdown vs a specific job posting.</summary>
        public AiScoreBreakdownDto? AiScoreBreakdown { get; set; }
    }
}