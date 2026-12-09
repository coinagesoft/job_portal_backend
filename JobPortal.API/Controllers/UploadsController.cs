// Put in: JobPortal.API/Controllers/UploadsController.cs
// Replaces app.UseStaticFiles() for /uploads/*. The bucket stays PRIVATE;
// only your API (via the EC2 IAM role) can read it.
using JobPortal.Services.Implement.Recruiter;
using Microsoft.AspNetCore.Mvc;

namespace JobPortal.API.Controllers
{
    [ApiController]
    public class UploadsController : ControllerBase
    {
        private readonly S3FileStorageService _storage;
        public UploadsController(S3FileStorageService storage) => _storage = storage;

        private static readonly string[] ProtectedPrefixes = { "candidate-documents/", "education/", "aadhaar/", "passport/" };

        [HttpGet("/uploads/{**key}")]
        public async Task<IActionResult> Get(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Contains(".."))
                return BadRequest();

            // Candidate identity documents (passport, Aadhaar, marksheets …) are
            // private. A plain URL / new browser tab carries no Authorization
            // header, so it gets a 404 — candidates read their files through
            // GET /api/candidate/profile/documents/{id}/view instead. Only an
            // authenticated admin request may read them straight from here.
            var isProtected = ProtectedPrefixes.Any(p =>
                key.TrimStart('/').StartsWith(p, StringComparison.OrdinalIgnoreCase));

            if (isProtected)
            {
                var isAdmin = User.Identity?.IsAuthenticated == true &&
                              User.Claims.Any(c => c.Type == "AdminId");
                if (!isAdmin) return NotFound();
            }

            var obj = await _storage.GetAsync(key);
            if (obj == null) return NotFound();

            Response.Headers["Cache-Control"] = isProtected
                ? "private, no-store"
                : "public, max-age=86400";
            return File(obj.Value.Stream, obj.Value.ContentType);
        }
    }
}