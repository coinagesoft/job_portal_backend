using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JobPortal.Services.IImplement.IRecruiter;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JobPortal.Services.Implement.Recruiter
{
    /// <summary>
    /// MSG91 SMS OTP provider (used for Indian +91 mobile numbers).
    /// Uses the MSG91 FLOW API with the DLT-approved "Vanshay_Jobbox_Otp"
    /// template (message contains ##OTP##).
    ///
    /// Flow API does NOT generate / verify OTPs, so this class:
    ///   1. generates a random numeric OTP (length = Msg91:OtpLength),
    ///   2. sends it through MSG91 (variable name "OTP"),
    ///   3. keeps only an HMAC hash of it in memory with an expiry
    ///      (Msg91:OtpExpiryMinutes) and a max-attempts limit,
    ///   4. verifies the code the user types against that hash.
    ///
    /// appsettings.json:
    ///   "Msg91": {
    ///     "BaseUrl":          "https://control.msg91.com/api/v5/flow",
    ///     "AuthKey":          "...",
    ///     "TemplateId":       "6b0e4f6a7170846f5b0bb243",
    ///     "ShortUrl":         "0",
    ///     "RealTimeResponse": "1",
    ///     "OtpLength":        6,
    ///     "OtpExpiryMinutes": 5
    ///   }
    /// (SenderId / Dlt* values are bound to the template inside MSG91 and are
    ///  not sent by the API call.)
    /// </summary>
    public class Msg91OtpService : ITwilioOtpService
    {
        private const string DefaultBaseUrl = "https://control.msg91.com/api/v5/flow";
        private const string VerifyAccessTokenUrl =
            "https://control.msg91.com/api/v5/widget/verifyAccessToken";

        private const int DefaultOtpLength = 6;
        private const int DefaultOtpExpiryMinutes = 10;
        private const int MaxVerifyAttempts = 5;
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

        // One lock per mobile so concurrent send/verify on the same number
        // cannot race on the same cache entry.
        private static readonly ConcurrentDictionary<string, object> Locks = new();

        private readonly IConfiguration _config;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IMemoryCache _cache;
        private readonly ILogger<Msg91OtpService> _logger;

        public Msg91OtpService(
            IConfiguration config,
            IHttpClientFactory httpClientFactory,
            IMemoryCache cache,
            ILogger<Msg91OtpService> logger)
        {
            _config = config;
            _httpClientFactory = httpClientFactory;
            _cache = cache;
            _logger = logger;
        }

        private sealed class OtpEntry
        {
            public string Hash { get; set; } = string.Empty;
            public int Attempts { get; set; }
        }

        // ---------------------------------------------------------
        // SEND OTP  (POST {BaseUrl}  -> /api/v5/flow)
        // ---------------------------------------------------------
        public async Task<bool> SendOtpAsync(string phoneNumber)
        {
            var masked = Mask(phoneNumber);

            try
            {
                var authKey = _config["Msg91:AuthKey"];
                var templateId = _config["Msg91:TemplateId"];

                if (string.IsNullOrWhiteSpace(authKey) ||
                    string.IsNullOrWhiteSpace(templateId))
                {
                    _logger.LogError(
                        "MSG91 SEND OTP FAILED - Msg91:AuthKey or Msg91:TemplateId is not configured.");
                    return false;
                }

                var mobile = ToMsg91Mobile(phoneNumber);

                if (mobile == null)
                {
                    _logger.LogWarning(
                        "MSG91 SEND OTP REJECTED - '{Phone}' is not a valid Indian mobile number.",
                        masked);
                    return false;
                }

                var otp = GenerateOtp(GetOtpLength());

                var payload = new Dictionary<string, object?>
                {
                    ["template_id"] = templateId,
                    ["short_url"] = _config["Msg91:ShortUrl"] ?? "0",
                    ["realTimeResponse"] = _config["Msg91:RealTimeResponse"] ?? "1",
                    ["recipients"] = new[]
                    {
                        new Dictionary<string, string>
                        {
                            ["mobiles"] = mobile,
                            ["OTP"] = otp          // matches ##OTP## in the template
                        }
                    }
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, GetFlowUrl())
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(payload),
                        Encoding.UTF8,
                        "application/json")
                };

                request.Headers.Add("authkey", authKey);
                request.Headers.Add("accept", "application/json");

                var (httpOk, body) = await SendAsync(request);

                _logger.LogInformation(
                    "MSG91 SEND OTP - Mobile:{Mobile} HttpOk:{HttpOk} Body:{Body}",
                    masked, httpOk, body);

                var ok = httpOk && IsSuccess(body);

                if (!ok)
                    return false;

                // Store only after MSG91 accepted the SMS. Replaces any older OTP.
                lock (Locks.GetOrAdd(mobile, _ => new object()))
                {
                    _cache.Set(
                        CacheKey(mobile),
                        new OtpEntry { Hash = Hash(mobile, otp, authKey), Attempts = 0 },
                        TimeSpan.FromMinutes(GetOtpExpiryMinutes()));
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MSG91 SEND OTP FAILED - Phone:{Phone}", masked);
                return false;
            }
        }

        // ---------------------------------------------------------
        // VERIFY OTP  (checked locally against the stored hash)
        // ---------------------------------------------------------
        public Task<bool> VerifyOtpAsync(string phoneNumber, string otpCode)
        {
            var masked = Mask(phoneNumber);

            try
            {
                var authKey = _config["Msg91:AuthKey"] ?? string.Empty;
                var mobile = ToMsg91Mobile(phoneNumber);
                var otp = otpCode?.Trim();

                if (mobile == null || string.IsNullOrEmpty(otp))
                    return Task.FromResult(false);

                lock (Locks.GetOrAdd(mobile, _ => new object()))
                {
                    if (!_cache.TryGetValue(CacheKey(mobile), out OtpEntry? entry) ||
                        entry == null)
                    {
                        _logger.LogInformation(
                            "MSG91 VERIFY OTP - Mobile:{Mobile} no active OTP (expired or never sent).",
                            masked);
                        return Task.FromResult(false);
                    }

                    entry.Attempts++;

                    if (entry.Attempts > MaxVerifyAttempts)
                    {
                        _cache.Remove(CacheKey(mobile));
                        _logger.LogWarning(
                            "MSG91 VERIFY OTP - Mobile:{Mobile} too many attempts.", masked);
                        return Task.FromResult(false);
                    }

                    var match = CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(entry.Hash),
                        Encoding.UTF8.GetBytes(Hash(mobile, otp, authKey)));

                    if (match)
                        _cache.Remove(CacheKey(mobile));   // one-time use

                    _logger.LogInformation(
                        "MSG91 VERIFY OTP - Mobile:{Mobile} Result:{Result}", masked, match);

                    return Task.FromResult(match);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MSG91 VERIFY OTP FAILED - Phone:{Phone}", masked);
                return Task.FromResult(false);
            }
        }

        // ---------------------------------------------------------
        // MSG91 OTP WIDGET (front-end widget flow) - optional
        // ---------------------------------------------------------
        public async Task<bool> VerifyAccessTokenAsync(string accessToken)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(accessToken))
                    return false;

                var authKey = _config["Msg91:AuthKey"];

                if (string.IsNullOrWhiteSpace(authKey))
                {
                    _logger.LogError(
                        "MSG91 ACCESS TOKEN VERIFICATION FAILED - AuthKey is missing.");
                    return false;
                }

                var json = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["authkey"] = authKey,
                    ["access-token"] = accessToken
                });

                using var request = new HttpRequestMessage(HttpMethod.Post, VerifyAccessTokenUrl)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };

                var (httpOk, body) = await SendAsync(request);

                _logger.LogInformation(
                    "MSG91 VERIFY ACCESS TOKEN - HttpOk:{HttpOk} Body:{Body}",
                    httpOk, body);

                return httpOk && IsSuccess(body);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MSG91 VERIFY ACCESS TOKEN FAILED.");
                return false;
            }
        }

        // ---------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------
        private async Task<(bool HttpOk, string Body)> SendAsync(HttpRequestMessage request)
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = RequestTimeout;

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            return (response.IsSuccessStatusCode, body);
        }

        /// <summary>
        /// MSG91 can answer HTTP 200 for logical failures, so the JSON "type"
        /// field decides. Success: {"type":"success","message":"..."}.
        /// </summary>
        private static bool IsSuccess(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return false;

            try
            {
                using var doc = JsonDocument.Parse(body);

                return doc.RootElement.ValueKind == JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("type", out var type) &&
                       type.ValueKind == JsonValueKind.String &&
                       string.Equals(type.GetString(), "success",
                           StringComparison.OrdinalIgnoreCase);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        /// <summary>
        /// Uses Msg91:BaseUrl from appsettings. Accepts the full flow URL
        /// ("https://control.msg91.com/api/v5/flow") or just the API root
        /// ("https://control.msg91.com/api/v5") - "/flow" is added if missing.
        /// </summary>
        private string GetFlowUrl()
        {
            var baseUrl = _config["Msg91:BaseUrl"]?.Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(baseUrl))
                return DefaultBaseUrl;

            if (baseUrl.EndsWith("/otp", StringComparison.OrdinalIgnoreCase))
                baseUrl = baseUrl.Substring(0, baseUrl.Length - 4);

            return baseUrl.EndsWith("/flow", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/flow";
        }

        private int GetOtpLength() =>
            int.TryParse(_config["Msg91:OtpLength"], out var len) && len >= 4 && len <= 9
                ? len
                : DefaultOtpLength;

        private int GetOtpExpiryMinutes() =>
            int.TryParse(_config["Msg91:OtpExpiryMinutes"], out var m) && m > 0
                ? m
                : DefaultOtpExpiryMinutes;

        private static string GenerateOtp(int length)
        {
            var sb = new StringBuilder(length);
            for (var i = 0; i < length; i++)
                sb.Append(RandomNumberGenerator.GetInt32(0, 10));
            return sb.ToString();
        }

        private static string Hash(string mobile, string otp, string key)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
            return Convert.ToHexString(
                hmac.ComputeHash(Encoding.UTF8.GetBytes($"{mobile}:{otp}")));
        }

        private static string CacheKey(string mobile) => $"msg91-otp:{mobile}";

        /// <summary>
        /// MSG91 wants digits only with the country code and no "+", e.g.
        /// 919876543210. Returns null if this is not a valid Indian mobile
        /// number (91 + 10 digits, first digit 6-9).
        /// </summary>
        internal static string? ToMsg91Mobile(string? phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber))
                return null;

            var digits = new string(phoneNumber.Where(char.IsDigit).ToArray());

            // tolerate "+91 0XXXXXXXXXX" (trunk zero typed by the user)
            if (digits.StartsWith("910") && digits.Length == 13)
                digits = "91" + digits.Substring(3);

            return digits.Length == 12 &&
                   digits.StartsWith("91") &&
                   digits[2] >= '6' && digits[2] <= '9'
                ? digits
                : null;
        }

        private static string Mask(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone) || phone.Length < 6)
                return "***";

            return phone.Substring(0, 3) + new string('*', phone.Length - 5) +
                   phone.Substring(phone.Length - 2);
        }
    }
}