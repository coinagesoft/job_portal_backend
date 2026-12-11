// ============================================================
//  JobPortal.Services/Implement/Recruiter/
//  ResumeWatermarkService.cs
// ============================================================
//
//  NuGet packages: itext7, AWSSDK.S3 (JobPortal.Services.csproj)
//
// ============================================================

using iText.IO.Font.Constants;
using iText.Kernel.Colors;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Utils;
using iText.Layout;
using iText.Layout.Element;
using iText.Layout.Properties;
using JobPortal.Services.IImplement.IRecruiter;
using Microsoft.Extensions.Logging;

namespace JobPortal.Services.Implement.Recruiter
{
    public class ResumeWatermarkService : IResumeWatermarkService
    {
        private readonly ILogger<ResumeWatermarkService> _logger;

        // Reads the original CV straight from the private S3 bucket
        // (via the EC2 IAM role) instead of from wwwroot/uploads on disk.
        private readonly S3FileStorageService _storage;

        public ResumeWatermarkService(
            ILogger<ResumeWatermarkService> logger,
            S3FileStorageService storage)
        {
            _logger = logger;
            _storage = storage;
        }

        // ────────────────────────────────────────────────────────────
        // Public API
        // ────────────────────────────────────────────────────────────
        public async Task<byte[]> AddWatermarkAsync(
            string cvFileUrl,
            string downloadedByLabel,
            Guid referenceId,
            DateTime downloadedAt)
        {
            // 1. Resolve the PDF bytes from local storage or URL
            var originalBytes = await ReadPdfBytesAsync(cvFileUrl);

            // 1b. Candidates may upload JPG/PNG resumes (scanned / photographed,
            //     very common for Marathi and other regional-language CVs).
            //     Wrap those in a PDF page so the ORIGINAL content is delivered
            //     as-is instead of failing and falling back to a generated CV.
            if (!LooksLikePdf(originalBytes))
                originalBytes = ImageToPdf(originalBytes);

            // 2. Apply watermark in memory and return the result
            return ApplyWatermark(originalBytes, downloadedByLabel, referenceId, downloadedAt);
        }

        public async Task<byte[]> AddWatermarkWithDocumentsAsync(
            string cvFileUrl,
            IReadOnlyList<(string Label, string FileUrl)> documents,
            string downloadedByLabel,
            Guid referenceId,
            DateTime downloadedAt)
        {
            // 1. CV first (any failure here propagates so the caller can
            //    regenerate the Portal CV exactly as before)
            var cvBytes = await AddWatermarkAsync(
                cvFileUrl, downloadedByLabel, referenceId, downloadedAt);

            if (documents == null || documents.Count == 0)
                return cvBytes;

            // 2. Prepare each document as a watermarked PDF; skip bad ones
            var docPdfs = new List<byte[]>();

            foreach (var (label, fileUrl) in documents)
            {
                try
                {
                    var raw = await ReadPdfBytesAsync(fileUrl);

                    var pdfBytes = LooksLikePdf(raw)
                        ? raw
                        : ImageToPdf(raw, label);

                    docPdfs.Add(ApplyWatermark(
                        pdfBytes, downloadedByLabel, referenceId, downloadedAt, label));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Skipping document '{Label}' ({Url}) in combined CV download - could not be read/converted.",
                        label, fileUrl);
                }
            }

            if (docPdfs.Count == 0)
                return cvBytes;

            // 3. Merge: CV, then documents one by one
            using var output = new MemoryStream();
            using (var writer = new PdfWriter(output))
            using (var merged = new PdfDocument(writer))
            {
                var merger = new PdfMerger(merged);

                foreach (var bytes in new[] { cvBytes }.Concat(docPdfs))
                {
                    using var ms = new MemoryStream(bytes);
                    using var reader = new PdfReader(ms);
                    using var src = new PdfDocument(reader);
                    merger.Merge(src, 1, src.GetNumberOfPages());
                }
            }

            return output.ToArray();
        }

        // ────────────────────────────────────────────────────────────
        // Step 1 – Read original PDF bytes
        // ────────────────────────────────────────────────────────────
        private async Task<byte[]> ReadPdfBytesAsync(string cvFileUrl)
        {
            string key;

            if (Uri.IsWellFormedUriString(cvFileUrl, UriKind.Absolute))
            {
                var uri = new Uri(cvFileUrl);
                const string seg = "/uploads/";
                var idx = uri.AbsolutePath.IndexOf(seg, StringComparison.OrdinalIgnoreCase);

                if (idx < 0)
                {
                    // Not one of our own /uploads/ URLs -> download normally
                    using var http = new HttpClient();
                    return await http.GetByteArrayAsync(cvFileUrl);
                }

                // https://host/uploads/resumes/abc.pdf  ->  key "resumes/abc.pdf"
                key = Uri.UnescapeDataString(uri.AbsolutePath[(idx + seg.Length)..]);
            }
            else
            {
                // Relative value such as "resumes/abc.pdf" or "/uploads/resumes/abc.pdf"
                key = cvFileUrl.TrimStart('/');
                if (key.StartsWith("uploads/", StringComparison.OrdinalIgnoreCase))
                    key = key["uploads/".Length..];
            }

            var bytes = await _storage.GetBytesAsync(key);

            if (bytes == null)
            {
                _logger.LogWarning("Resume not found in S3 for key {Key} (source {Url})", key, cvFileUrl);
                throw new FileNotFoundException($"Resume not found in S3: {key}");
            }

            return bytes;
        }

        // ────────────────────────────────────────────────────────────
        // Step 2 – Stamp every page with a diagonal watermark
        // ────────────────────────────────────────────────────────────
        private static byte[] ApplyWatermark(
            byte[] pdfBytes,
            string downloadedByLabel,
            Guid referenceId,
            DateTime downloadedAt,
            string? documentLabel = null)
        {
            using var inputStream = new MemoryStream(pdfBytes);
            using var outputStream = new MemoryStream();

            using var reader = new PdfReader(inputStream);
            using var writer = new PdfWriter(outputStream);
            using var pdf = new PdfDocument(reader, writer);

            var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD);
            var pageCount = pdf.GetNumberOfPages();

            for (int i = 1; i <= pageCount; i++)
            {
                var page = pdf.GetPage(i);
                var pageSize = page.GetPageSize();

                var pdfCanvas = new PdfCanvas(page);
                var canvas = new Canvas(pdfCanvas, pageSize);

                var docPart = string.IsNullOrWhiteSpace(documentLabel)
                    ? string.Empty
                    : $"Document: {SafeLabel(documentLabel)} | ";

                var footer =
                    $"{docPart}Downloaded from Vanshay Jobbox | Downloaded by: {SafeLabel(downloadedByLabel)} | " +
                    $"Ref: {referenceId.ToString()[..8].ToUpper()} | " +
                    $"{downloadedAt:dd-MMM-yyyy HH:mm} UTC";

                canvas.ShowTextAligned(
                    new Paragraph(footer)
                        .SetFont(font)
                        .SetFontSize(8)
                        .SetFontColor(ColorConstants.GRAY),
                    pageSize.GetWidth() / 2,
                    15,
                    TextAlignment.CENTER
                );

                canvas.Close();
            }

            pdf.Close();
            return outputStream.ToArray();
        }

        // ────────────────────────────────────────────────────────────
        // Helpers
        // ────────────────────────────────────────────────────────────

        private static bool LooksLikePdf(byte[] bytes)
        {
            // "%PDF" may be preceded by a few junk bytes; spec allows the first 1024.
            var limit = Math.Min(bytes.Length - 4, 1024);
            for (int i = 0; i <= limit; i++)
            {
                if (bytes[i] == 0x25 && bytes[i + 1] == 0x50 &&
                    bytes[i + 2] == 0x44 && bytes[i + 3] == 0x46)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Wraps a JPEG/PNG into a single A4 PDF page. Throws for anything
        /// iText can't read as an image (e.g. a ZIP), so the caller's existing
        /// fallback still applies.
        /// </summary>
        private static byte[] ImageToPdf(byte[] imageBytes, string? title = null)
        {
            var imageData = iText.IO.Image.ImageDataFactory.Create(imageBytes);

            using var ms = new MemoryStream();
            using (var writer = new PdfWriter(ms))
            using (var pdf = new PdfDocument(writer))
            using (var doc = new Document(pdf, PageSize.A4))
            {
                doc.SetMargins(20, 20, 40, 20);

                var titleHeight = 0f;
                if (!string.IsNullOrWhiteSpace(title))
                {
                    doc.Add(new Paragraph(SafeLabel(title))
                        .SetFont(PdfFontFactory.CreateFont(StandardFonts.HELVETICA_BOLD))
                        .SetFontSize(14)
                        .SetMarginBottom(8));
                    titleHeight = 30f;
                }

                var image = new iText.Layout.Element.Image(imageData);
                image.ScaleToFit(
                    PageSize.A4.GetWidth() - 40,
                    PageSize.A4.GetHeight() - 70 - titleHeight);
                image.SetHorizontalAlignment(HorizontalAlignment.CENTER);

                doc.Add(image);
            }

            return ms.ToArray();
        }

        /// <summary>
        /// The footer uses Helvetica (Latin-1 only). Strip anything it can't
        /// draw (e.g. a Devanagari company name) so the stamp never throws or
        /// prints garbage; fall back to a generic label if nothing is left.
        /// </summary>
        private static string SafeLabel(string? label)
        {
            if (string.IsNullOrWhiteSpace(label)) return "Employer";

            var cleaned = new string(label.Where(c => c >= ' ' && c <= '\u00FF').ToArray()).Trim();
            return cleaned.Length > 0 ? cleaned : "Employer";
        }

        // Build a 45-degree rotation matrix around (cx, cy)
        private static iText.Kernel.Geom.AffineTransform AffineTransformOf45Degrees(
            float cx, float cy)
        {
            double angle = Math.PI / 4; // 45°
            float cos = (float)Math.Cos(angle);
            float sin = (float)Math.Sin(angle);

            // Rotate around the centre point:
            //  translate(-cx, -cy), rotate, translate(cx, cy)
            return new iText.Kernel.Geom.AffineTransform(
                cos, sin, -sin, cos,
                cx * (1 - cos) + cy * sin,
                cy * (1 - cos) - cx * sin);
        }
    }
}