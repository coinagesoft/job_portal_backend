// ============================================================
//  JobPortal.API/Controllers/Admin/AdminCandidateProfileController.cs
//
//  Lets an admin edit the WHOLE profile of a candidate:
//    personal info, photo, ITI info, disability, work experience,
//    education, skills, languages, resume and stored documents.
//
//  Every endpoint delegates to the same services the candidate app
//  uses (ICandidateProfileService, ICandidateProfileExtendedService,
//  ICandidateItiInfoService, ICandidateDocumentService), so validation,
//  duplicate email/mobile checks, profile-completion % and AI embeddings
//  behave exactly as they do when the candidate edits their own profile.
//
//  Auditing: AuditLogMiddleware automatically records every successful
//  POST/PUT/DELETE under /api/admin/..., attributed to the admin.
// ============================================================

using JobPortal.Application.DTOs.Candidate.Missing;
using JobPortal.Application.DTOs.Candidate.Profile;
using JobPortal.Services.IImplement.ICandidate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace JobPortal.API.Controllers.Admin;

[ApiController]
[Route("api/admin/candidates/{candidateId:guid}/profile")]
[Authorize(Roles = "Admin")]
public class AdminCandidateProfileController : ControllerBase
{
    private readonly ICandidateProfileService _profile;
    private readonly ICandidateProfileExtendedService _extended;
    private readonly ICandidateItiInfoService _iti;
    private readonly ICandidateDocumentService _documents;
    private readonly ICvGenerationService _cvGeneration;
    private readonly ILogger<AdminCandidateProfileController> _logger;

    public AdminCandidateProfileController(
        ICandidateProfileService profile,
        ICandidateProfileExtendedService extended,
        ICandidateItiInfoService iti,
        ICandidateDocumentService documents,
        ICvGenerationService cvGeneration,
        ILogger<AdminCandidateProfileController> logger)
    {
        _profile = profile;
        _extended = extended;
        _iti = iti;
        _documents = documents;
        _cvGeneration = cvGeneration;
        _logger = logger;
    }

    // Best-effort: keeps the portal-generated CV in sync after an edit,
    // exactly like the candidate-side controllers do.
    private async Task RefreshPortalCvAsync(Guid candidateId)
    {
        try
        {
            await _cvGeneration.GenerateCvAsync(candidateId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Portal CV auto-refresh failed for candidate {CandidateId}", candidateId);
        }
    }

    // Runs a mutation, refreshes the portal CV when it succeeded and maps
    // the service's Success flag to 200 / 400.
    private async Task<IActionResult> MutateAsync<T>(
        Guid candidateId,
        Func<Task<T>> action,
        Func<T, bool> succeeded)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        var result = await action();

        if (!succeeded(result))
            return BadRequest(result);

        await RefreshPortalCvAsync(candidateId);
        return Ok(result);
    }

    // ════════════════════════════════════════════════
    // GET /api/admin/candidates/{candidateId}/profile
    // Everything the admin edit screen needs in one call.
    // ════════════════════════════════════════════════
    [HttpGet]
    public async Task<IActionResult> GetFullProfile(Guid candidateId)
    {
        var personal = await _profile.GetPersonalInfoAsync(candidateId);
        if (!personal.Success || personal.Data == null)
            return NotFound(new { success = false, message = "Candidate profile not found." });

        var work = await _extended.GetWorkExperienceAsync(candidateId);
        var education = await _extended.GetEducationAsync(candidateId);
        var skills = await _extended.GetSkillsAsync(candidateId);
        var languages = await _extended.GetLanguagesAsync(candidateId);
        var iti = await _iti.GetItiInfoAsync(candidateId);
        var disability = await _profile.GetDisabilityAsync(candidateId);

        return Ok(new
        {
            success = true,
            personalInfo = personal.Data,
            workExperience = work.Data,
            education = education.Data,
            skills = skills.Data?.Skills ?? new List<SkillItemDto>(),
            languages = languages.Data,
            itiInfo = iti.Data,
            disability
        });
    }

    // ════════════════════════════════════════════════
    // PERSONAL INFO  (includes email / mobile / trade / availability)
    // ════════════════════════════════════════════════
    [HttpPut("personal-info")]
    public Task<IActionResult> UpdatePersonalInfo(
        Guid candidateId,
        [FromBody] UpdateCandidatePersonalInfoRequestDto request)
        => MutateAsync(candidateId,
            () => _profile.UpdatePersonalInfoAsync(candidateId, request),
            r => r.Success);

    // ════════════════════════════════════════════════
    // PROFILE PHOTO
    // ════════════════════════════════════════════════
    [HttpPost("photo")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public Task<IActionResult> UploadPhoto(Guid candidateId, IFormFile photo)
        => MutateAsync(candidateId,
            () => _profile.UploadProfilePhotoAsync(candidateId, photo),
            r => r.Success);

    [HttpDelete("photo")]
    public Task<IActionResult> DeletePhoto(Guid candidateId)
        => MutateAsync(candidateId,
            () => _profile.DeleteProfilePhotoAsync(candidateId),
            r => r.Success);

    // ════════════════════════════════════════════════
    // ITI INFO / DISABILITY
    // ════════════════════════════════════════════════
    [HttpPut("iti-info")]
    public Task<IActionResult> UpdateItiInfo(
        Guid candidateId,
        [FromBody] UpdateItiInfoRequestDto request)
        => MutateAsync(candidateId,
            () => _iti.UpdateItiInfoAsync(candidateId, request),
            r => r.Success);

    [HttpPut("disability")]
    public Task<IActionResult> UpdateDisability(
        Guid candidateId,
        [FromBody] UpdateDisabilityRequestDto request)
        => MutateAsync(candidateId,
            () => _profile.UpdateDisabilityAsync(candidateId, request),
            r => r.Success);

    // ════════════════════════════════════════════════
    // WORK EXPERIENCE
    // ════════════════════════════════════════════════
    [HttpPost("work-experience")]
    public Task<IActionResult> AddWork(
        Guid candidateId,
        [FromBody] AddWorkExperienceRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.AddWorkExperienceAsync(candidateId, request),
            r => r.Success);

    [HttpPut("work-experience/{workId:guid}")]
    public Task<IActionResult> UpdateWork(
        Guid candidateId, Guid workId,
        [FromBody] UpdateWorkExperienceRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.UpdateWorkExperienceAsync(candidateId, workId, request),
            r => r.Success);

    [HttpDelete("work-experience/{workId:guid}")]
    public Task<IActionResult> DeleteWork(Guid candidateId, Guid workId)
        => MutateAsync(candidateId,
            () => _extended.DeleteWorkExperienceAsync(candidateId, workId),
            r => r.Success);

    // ════════════════════════════════════════════════
    // EDUCATION
    // ════════════════════════════════════════════════
    [HttpPost("education")]
    public Task<IActionResult> AddEducation(
        Guid candidateId,
        [FromBody] AddEducationRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.AddEducationAsync(candidateId, request),
            r => r.Success);

    [HttpPut("education/{educationId:guid}")]
    public Task<IActionResult> UpdateEducation(
        Guid candidateId, Guid educationId,
        [FromBody] UpdateEducationRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.UpdateEducationAsync(candidateId, educationId, request),
            r => r.Success);

    [HttpDelete("education/{educationId:guid}")]
    public Task<IActionResult> DeleteEducation(Guid candidateId, Guid educationId)
        => MutateAsync(candidateId,
            () => _extended.DeleteEducationAsync(candidateId, educationId),
            r => r.Success);

    // ════════════════════════════════════════════════
    // SKILLS
    // ════════════════════════════════════════════════
    [HttpPost("skills")]
    public Task<IActionResult> AddSkill(
        Guid candidateId,
        [FromBody] AddSkillRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.AddSkillAsync(candidateId, request),
            r => r.Success);

    [HttpPut("skills/{skillId:guid}")]
    public Task<IActionResult> UpdateSkill(
        Guid candidateId, Guid skillId,
        [FromBody] UpdateSkillRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.UpdateSkillAsync(candidateId, skillId, request),
            r => r.Success);

    [HttpDelete("skills/{skillId:guid}")]
    public Task<IActionResult> DeleteSkill(Guid candidateId, Guid skillId)
        => MutateAsync(candidateId,
            () => _extended.DeleteSkillAsync(candidateId, skillId),
            r => r.Success);

    // Replaces the whole skill list in one call.
    [HttpPut("skills")]
    public Task<IActionResult> ReplaceSkills(
        Guid candidateId,
        [FromBody] BulkSaveSkillsRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.BulkSaveSkillsAsync(candidateId, request),
            r => r.Success);

    // ════════════════════════════════════════════════
    // LANGUAGES
    // ════════════════════════════════════════════════
    [HttpPost("languages")]
    public Task<IActionResult> AddLanguage(
        Guid candidateId,
        [FromBody] AddLanguageRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.AddLanguageAsync(candidateId, request),
            r => r.Success);

    [HttpPut("languages/{skillId:guid}")]
    public Task<IActionResult> UpdateLanguage(
        Guid candidateId, Guid skillId,
        [FromBody] UpdateLanguageRequestDto request)
        => MutateAsync(candidateId,
            () => _extended.UpdateLanguageAsync(candidateId, skillId, request),
            r => r.Success);

    [HttpDelete("languages/{skillId:guid}")]
    public Task<IActionResult> DeleteLanguage(Guid candidateId, Guid skillId)
        => MutateAsync(candidateId,
            () => _extended.DeleteLanguageAsync(candidateId, skillId),
            r => r.Success);

    // ════════════════════════════════════════════════
    // RESUME  (the ORIGINAL file recruiters receive on download)
    // ════════════════════════════════════════════════
    [HttpPost("resume")]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public Task<IActionResult> UploadResume(Guid candidateId, IFormFile resume)
        => MutateAsync(candidateId,
            () => _documents.UploadResumeAsync(candidateId, resume),
            r => r.Success);

    [HttpDelete("resume")]
    public Task<IActionResult> DeleteResume(Guid candidateId)
        => MutateAsync(candidateId,
            () => _documents.DeleteResumeAsync(candidateId),
            r => r.Success);

    // ════════════════════════════════════════════════
    // STORED DOCUMENTS (Aadhaar, passport, certificates ...)
    // Viewing stays on GET api/admin/candidates/{id}/documents/{docId}/view
    // ════════════════════════════════════════════════
    [HttpPost("documents")]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public Task<IActionResult> UploadDocument(Guid candidateId, IFormFile file)
        => MutateAsync(candidateId,
            () => _documents.UploadAndVerifyDocumentAsync(candidateId, file),
            r => r.Success);

    [HttpDelete("documents/{documentId:guid}")]
    public async Task<IActionResult> DeleteDocument(Guid candidateId, Guid documentId)
    {
        var deleted = await _documents.DeleteUploadedDocumentAsync(candidateId, documentId);

        if (!deleted)
            return NotFound(new { success = false, message = "Document not found." });

        return Ok(new { success = true, message = "Document deleted." });
    }
}