using JobPortal.Services.IImplement.IRecruiter;
using Microsoft.Extensions.Logging;

namespace JobPortal.Services.Implement.Recruiter
{
    // JobPortal.Services/Implement/Recruiter/OtpProviderRouter.cs
    //
    // This is the ONLY class registered against ITwilioOtpService in Program.cs,
    // so every caller keeps injecting ITwilioOtpService exactly as before.
    //
    // Routing (decided purely from the phone number's country code):
    //   +91 (India)        -> MSG91
    //   any other country  -> Twilio Verify
    //
    // Send and Verify use the SAME normalisation, so a code sent through one
    // provider is always verified against that same provider (each provider
    // keeps its own OTP, so there is deliberately NO cross-provider fallback).
    public class OtpProviderRouter : ITwilioOtpService
    {
        private const string IndiaPrefix = "+91";

        private readonly TwilioOtpService _twilio;
        private readonly Msg91OtpService _msg91;
        private readonly ILogger<OtpProviderRouter> _logger;

        public OtpProviderRouter(
            TwilioOtpService twilio,
            Msg91OtpService msg91,
            ILogger<OtpProviderRouter> logger)
        {
            _twilio = twilio;
            _msg91 = msg91;
            _logger = logger;
        }

        public Task<bool> SendOtpAsync(string phoneNumber)
        {
            var phone = NormalizeE164(phoneNumber);

            if (phone.Length == 0)
            {
                _logger.LogWarning("OTP ROUTER SEND - empty phone number.");
                return Task.FromResult(false);
            }

            if (IsIndian(phone))
            {
                _logger.LogInformation(
                    "OTP ROUTER SEND - Phone:{Phone} Provider:MSG91", Mask(phone));
                return _msg91.SendOtpAsync(phone);
            }

            _logger.LogInformation(
                "OTP ROUTER SEND - Phone:{Phone} Provider:Twilio", Mask(phone));
            return _twilio.SendOtpAsync(phone);
        }

        public Task<bool> VerifyOtpAsync(string phoneNumber, string otpCode)
        {
            var phone = NormalizeE164(phoneNumber);

            if (phone.Length == 0 || string.IsNullOrWhiteSpace(otpCode))
                return Task.FromResult(false);

            var code = otpCode.Trim();

            if (IsIndian(phone))
            {
                _logger.LogInformation(
                    "OTP ROUTER VERIFY - Phone:{Phone} Provider:MSG91", Mask(phone));
                return _msg91.VerifyOtpAsync(phone, code);
            }

            _logger.LogInformation(
                "OTP ROUTER VERIFY - Phone:{Phone} Provider:Twilio", Mask(phone));
            return _twilio.VerifyOtpAsync(phone, code);
        }

        private static bool IsIndian(string e164Phone) =>
            e164Phone.StartsWith(IndiaPrefix, StringComparison.Ordinal);

        // Callers build the number as CountryCode + MobileNumber. Both providers
        // are given E.164 ("+919876543210"): strip spaces/dashes, make sure there
        // is a leading "+", and drop a typed trunk zero for India ("+91 0XXXXXXXXXX").
        internal static string NormalizeE164(string? phoneNumber)
        {
            if (string.IsNullOrWhiteSpace(phoneNumber))
                return string.Empty;

            var digits = new string(phoneNumber.Where(char.IsDigit).ToArray());

            if (digits.Length == 0)
                return string.Empty;

            if (digits.StartsWith("910") && digits.Length == 13)
                digits = "91" + digits.Substring(3);

            return "+" + digits;
        }

        private static string Mask(string phone) =>
            phone.Length < 6
                ? "***"
                : phone.Substring(0, 3) + new string('*', phone.Length - 5) +
                  phone.Substring(phone.Length - 2);
    }
}