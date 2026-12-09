using JobPortal.API.Middleware;
using JobPortal.Application.DTOs;
using JobPortal.Services.IImplement.IAdmin;
using JobPortal.Services.Implement.Admin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace JobPortal.API.Controllers.Admin
{
    [ApiController]
    [Route("api/admin/candidates")]
    [Authorize(Roles = "Admin")] // adjust to match your actual admin auth scheme
    public class AdminCandidatesController : ControllerBase
    {
        private readonly IAdminCandidateService _adminCandidateService;

        public AdminCandidatesController(IAdminCandidateService adminCandidateService)
        {
            _adminCandidateService = adminCandidateService;
        }

        [HttpGet]
        public async Task<IActionResult> GetCandidates()
        {
            var candidates = await _adminCandidateService.GetCandidatesAsync();
            return Ok(candidates);
        }

        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetCandidateDetail(Guid id)
        {
            var detail = await _adminCandidateService.GetCandidateDetailAsync(id);
            if (detail == null) return NotFound();
            return Ok(detail);
        }



        // GET /api/admin/candidates/{id}/documents/{documentId}/view
        // Streams a candidate's stored document to an authenticated admin only.
        // The storage URL is never exposed; show the result in-page (blob), not in a new tab.
        [HttpGet("{id:guid}/documents/{documentId:guid}/view")]
        public async Task<IActionResult> ViewCandidateDocument(Guid id, Guid documentId)
        {
            var file = await _adminCandidateService.GetCandidateDocumentFileAsync(id, documentId);
            if (file == null) return NotFound(new { message = "Document not found." });

            Response.Headers["Cache-Control"] = "private, no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Content-Disposition"] = "inline";
            return File(file.Value.Bytes, file.Value.ContentType);
        }

        // [SkipAuditLog]: UpdateAccountStatusAsync already writes its own
        // richer AuditLog entry, so the global AuditLogMiddleware is
        // skipped here to avoid a duplicate row.
        [HttpPatch("{id:guid}/account-status")]
        [SkipAuditLog]
        public async Task<IActionResult> UpdateAccountStatus(
        Guid id,
        [FromBody] UpdateAccountStatusRequestDto request)
        {
            var adminIdClaim = User.FindFirst("AdminId")?.Value;

            if (!Guid.TryParse(adminIdClaim, out var adminId))
            {
                return Unauthorized(new
                {
                    success = false,
                    message = "Admin identity could not be determined."
                });
            }

            var audit = new AdminAuditContext
            {
                AdminId = adminId,

                AdminName = User.FindFirst(ClaimTypes.Name)?.Value
                            ?? "Unknown",

                AdminRole = User.FindFirst(ClaimTypes.Role)?.Value
                            ?? "Admin",

                IpAddress =
                    HttpContext.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown",

                UserAgent = Request.Headers["User-Agent"].ToString(),

                JwtId = User.FindFirst("jti")?.Value
            };

            try
            {
                var updated =
                    await _adminCandidateService.UpdateAccountStatusAsync(
                        id,
                        request,
                        audit);

                if (!updated)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = "Candidate account not found."
                    });
                }

                return Ok(new
                {
                    success = true,
                    message = request.AccountStatus.Equals(
                        "Suspended",
                        StringComparison.OrdinalIgnoreCase)
                            ? "Candidate account suspended successfully."
                            : "Candidate account activated successfully."
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }
    }
}