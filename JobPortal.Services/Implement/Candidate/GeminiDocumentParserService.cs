using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JobPortal.Application.DTOs.Candidate;
using JobPortal.Services.IImplement.ICandidate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace JobPortal.Services.Implement.Candidate;

public class GeminiDocumentParserService : IGeminiDocumentParserService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;

    public GeminiDocumentParserService(
        HttpClient httpClient,
        IConfiguration configuration)
    {
        _httpClient = httpClient;
        _configuration = configuration;
    }

    public async Task<GeminiDocumentParseResponse> ParseDocumentAsync(IFormFile document)
    {
        if (document == null || document.Length == 0)
        {
            return new GeminiDocumentParseResponse
            {
                Success = false,
                Message = "Document not found."
            };
        }

        var apiKey = _configuration["Gemini:ApiKey"];
        var model = _configuration["Gemini:Model"] ?? "gemini-2.5-flash-lite";

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new GeminiDocumentParseResponse
            {
                Success = false,
                Message = "Gemini API key is not configured."
            };
        }

        // ── Read file ──────────────────────────────────────────────────
        using var memoryStream = new MemoryStream();
        await document.CopyToAsync(memoryStream);
        var bytes = memoryStream.ToArray();
        var base64 = Convert.ToBase64String(bytes);
        var mimeType = document.ContentType;

        // ── Prompt ────────────────────────────────────────────────────
        var prompt = """
You are an OCR and document extraction engine.

The uploaded file can be:
- Aadhaar Card
- PAN Card
- Passport
- Driving Licence
- Voter ID
- ITI Certificate
- 10th Marksheet
- 12th Marksheet
- Diploma / Graduation / Post Graduation marksheet or certificate
- Any Government Document

Tasks:
1. Detect document type.
   For EDUCATION documents, "documentType" MUST be exactly one of these values
   (pick the level from the board / university / institute on the document):
     "10th Marksheet", "10th Certificate",
     "12th Marksheet", "12th Certificate",
     "ITI Certificate", "Diploma Certificate", "Diploma Marksheet",
     "Graduation Marksheet", "Graduation Certificate",
     "Post Graduation Marksheet", "Post Graduation Certificate".
   Use "Marksheet" for a statement of marks and "Certificate" for a passing /
   degree / trade certificate. SSC, SSLC, Matric and Class X mean 10th;
   HSC, Intermediate, PUC and Class XII mean 12th; a bachelor's degree (B.A.,
   B.Sc., B.Com., B.E., B.Tech, ...) means Graduation; a master's degree means
   Post Graduation. For all other documents keep using the plain document name.
2. Extract every visible field.
3. Always include a "name" key inside "fields" containing the full name of the
   person the document was issued to (the holder / candidate / student), exactly
   as printed, in English letters. On Indian marksheets and certificates the
   name is often printed surname-first (e.g. "Babar Shivraj Rajendra") — keep
   it exactly as printed, do NOT reorder it.
   IMPORTANT: if the holder's own name is NOT printed on this page (for example
   the last/address page of a passport, which only lists relatives), set "name"
   to an empty string. NEVER put a father's, mother's or spouse's name in "name".
   Instead extract them as "fatherName", "motherName" and "spouseName".
4. If the document is a passport, also include in "fields":
   - "passportNumber": the passport number (on the last page it is the number
     printed under the barcode),
   - "passportPage": "front" if only the photo/holder page is visible, "back" if
     only the father/mother/spouse/address page is visible, or "both" if both
     pages are visible in the same image,
   - "surname" and "givenNames" when the holder page is visible.
5. Return ONLY a valid JSON object — no markdown, no explanation.

Return format:
{
  "documentType": "",
 "confidence": {
  "overall": 0,
  "documentType": 0,
  "ocr": 0
},
  "fields": { "name": "" }
}
""";

        // ── Request body ──────────────────────────────────────────────
        // Gemini 2.5 Flash models "think" before answering by default, which adds
        // seconds of latency. OCR / field extraction needs no reasoning, so switch it
        // off (budget 0). Only sent for 2.5 flash / flash-lite, which accept 0.
        var supportsNoThinking =
            model.Contains("2.5", StringComparison.OrdinalIgnoreCase) &&
            model.Contains("flash", StringComparison.OrdinalIgnoreCase);

        var generationConfig = new Dictionary<string, object>
        {
            ["temperature"] = 0.1,
            ["topP"] = 0.95,
            ["maxOutputTokens"] = 8192,
            ["responseMimeType"] = "application/json"
        };
        if (supportsNoThinking)
            generationConfig["thinkingConfig"] = new { thinkingBudget = 0 };

        var requestBody = new
        {
            contents = new object[]
            {
                new
                {
                    parts = new object[]
                    {
                        new { text = prompt },
                        new
                        {
                            inline_data = new
                            {
                                mime_type = mimeType,
                                data      = base64
                            }
                        }
                    }
                }
            },
            generationConfig
        };

        var json = JsonSerializer.Serialize(requestBody);
        // ── Call Gemini (retries 429/5xx, then falls back to a second model) ──
        var fallbackModel =
            _configuration["Gemini:FallbackModel"] ??
            GeminiRequestHelper.DefaultFallbackModel;

        var call = await GeminiRequestHelper.PostWithRetryAsync(
            _httpClient, apiKey, model, fallbackModel, json);

        var responseBody = call.Body;

        if (!call.Success)
        {
            return new GeminiDocumentParseResponse
            {
                Success = false,
                // Friendly text for the user; the technical detail is in
                // RawResponse for logs/debugging.
                Message = call.UserMessage,
                RawResponse = call.NetworkError ?? call.Body
            };
        }

        // ── Parse Gemini envelope ─────────────────────────────────────
        using var jsonDocument = JsonDocument.Parse(responseBody);
        var root = jsonDocument.RootElement;

        if (!root.TryGetProperty("candidates", out var candidates) ||
            candidates.GetArrayLength() == 0)
        {
            return new GeminiDocumentParseResponse
            {
                Success = false,
                Message = "Gemini returned no candidates.",
                RawResponse = responseBody
            };
        }

        // When responseMimeType = "application/json" Gemini returns JSON text
        // directly in parts[0].text — extract and re-parse it.
        var jsonText = candidates[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString();

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return new GeminiDocumentParseResponse
            {
                Success = false,
                Message = "Gemini returned an empty text.",
                RawResponse = responseBody
            };
        }

        // Strip any accidental markdown fences (safety net)
        jsonText = jsonText
            .Replace("```json", "")
            .Replace("```", "")
            .Trim();

        // ── Parse the OCR payload ──────────────────────────────────────
        JsonDocument parsedDocument;
        try
        {
            parsedDocument = JsonDocument.Parse(jsonText);
        }
        catch (JsonException jex)
        {
            return new GeminiDocumentParseResponse
            {
                Success = false,
                Message = $"Could not parse Gemini JSON output: {jex.Message}",
                RawResponse = jsonText
            };
        }

        using (parsedDocument)
        {
            var parsedRoot = parsedDocument.RootElement;
            string? documentType = null;
            JsonElement? fields = null;
            decimal? aiConfidence = null;

            if (parsedRoot.TryGetProperty("documentType", out var docType))
                documentType = docType.GetString();

            if (parsedRoot.TryGetProperty("fields", out var fieldsElement))
                fields = fieldsElement.Clone();

            if (parsedRoot.TryGetProperty("confidence", out var confidenceElement))
            {
                if (confidenceElement.ValueKind == JsonValueKind.Object &&
                    confidenceElement.TryGetProperty("overall", out var overall))
                {
                    if (overall.TryGetDecimal(out var score))
                        aiConfidence = score;
                }
            }

            return new GeminiDocumentParseResponse
            {
                Success = true,
                Message = "Document parsed successfully.",
                DocumentType = documentType,
                AiConfidenceScore = aiConfidence,
                ParsedData = fields,
                RawResponse = jsonText
            };
        }
    }
}