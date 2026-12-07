using JobPortal.Application.DTOs.Admin.Coupons;
using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Application.DTOs.Recruiter.Auth;
using JobPortal.Domain.Entities;
using JobPortal.Domain.Enums;
using JobPortal.Domain.Enums.common;
using JobPortal.Infrastructure.JWT;
using JobPortal.Infrastructure.Persistence;
using JobPortal.Services.IImplement.IAdmin;
using JobPortal.Services.IImplement.ICandidate;
using JobPortal.Services.IImplement.ICoupon;
using JobPortal.Services.IImplement.IRecruiter;
using JobPortal.Services.Implement.Coupons;
using JobPortal.Services.Implement.Recruiter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Razorpay.Api;
using System.Linq;


namespace JobPortal.Services.Implement.Candidate;

public class CandidateAuthService : ICandidateAuthService
{
    private readonly AppDbContext _context;
    private readonly JwtService _jwtService;
    private readonly IEmailService _emailService;
    private readonly ILogger<CandidateAuthService> _logger;
    private readonly ITwilioOtpService _twilioOtpService;
    private readonly IMembershipPlanService _membershipPlanService;
    private readonly CandidateMembershipPaymentService _membershipPayments;
    private const int OtpExpiryMinutes = 10;

    private readonly ICouponValidationService _couponValidationService;
    private readonly IConfiguration _config;

    private const int ResendCooldownSeconds = 30;

    private const int MaxOtpAttempts = 5;

    public CandidateAuthService(
        AppDbContext context,
        JwtService jwtService,
        IEmailService emailService,
        ITwilioOtpService twilioOtpService,
         IConfiguration config,
           ICouponValidationService couponValidationService,
        IMembershipPlanService membershipPlanService,
        CandidateMembershipPaymentService membershipPayments,
        ILogger<CandidateAuthService> logger)
    {
        _context = context;
        _jwtService = jwtService;
        _emailService = emailService;
        _logger = logger;
        _config = config;
        _couponValidationService = couponValidationService;
        _twilioOtpService = twilioOtpService;
        _membershipPlanService = membershipPlanService;
        _membershipPayments = membershipPayments;
    }

    // =====================================================
    // REGISTER
    // =====================================================

    public async Task<CandidateRegisterResponseDto> RegisterAsync(
      CandidateRegisterRequestDto request,
      string ipAddress,
      VisitorCountryResult? visitor = null)
    {
        // Registration is free by default. A payment is OPTIONAL: when proof is attached it
        // is verified and the candidate is created already as a member; otherwise the fee is
        // collected later, on the first job application.
        var paymentAttached = request.Payment?.HasProof == true;

        try
        {
            // ============================================================
            // 1. TERMS & CONDITIONS
            // ============================================================

            if (!request.TermsAccepted)
            {
                return Fail(
                    "Terms and Conditions must be accepted.");
            }

            // ============================================================
            // 2. VERIFY OTP TOKEN
            // ============================================================

            var verifiedOtp =
                await _context.OtpVerifications
                    .FirstOrDefaultAsync(x =>
                        x.VerificationToken == request.OtpToken &&
                        x.IsVerified &&
                        x.Purpose == "CandidateRegistration");

            if (verifiedOtp == null)
            {
                return Fail(
                    "OTP verification required.");
            }

            // ============================================================
            // 4. MOBILE ALREADY REGISTERED?
            // ============================================================

            // A soft-deleted leftover with this mobile/email must not block re-registration.
            await AccountCleanupService.PurgeSoftDeletedCandidatesAsync(
                _context, request.Email, request.MobileNumber);

            var existingMobile =
                await _context.Users
                    .FirstOrDefaultAsync(x =>
                        x.MobileNumber == request.MobileNumber &&
                        x.CountryCode == request.CountryCode);

            if (existingMobile != null)
            {
                return Fail(
                    "Mobile number already registered.");
            }

            // ============================================================
            // 5. EMAIL ALREADY REGISTERED?
            // ============================================================

            if (!string.IsNullOrWhiteSpace(request.Email))
            {
                var existingEmail =
                    await _context.Users
                        .FirstOrDefaultAsync(x =>
                            x.Email != null &&
                            x.Email.ToLower() ==
                            request.Email.ToLower());

                if (existingEmail != null)
                {
                    return Fail(
                        "Email already registered.");
                }
            }

            // ============================================================
            // 6. CREATE USER
            // ============================================================

            // Free registration: the account starts Unpaid and the candidate pays the
            // membership fee later, when they first apply for a job (see
            // CandidateMembershipPaymentService). If a payment is attached below, the
            // account is created as Paid / member instead.
            var user = new User
            {
                UserId = Guid.NewGuid(),

                UserType = UserType.Candidate,

                MobileNumber = request.MobileNumber,

                CountryCode = request.CountryCode,

                // uq_users_email is a plain unique index with no filter
                // for blank values, so an empty string would collide with
                // another candidate who skipped email.
                Email = string.IsNullOrWhiteSpace(request.Email)
                    ? null
                    : request.Email,

                PasswordHash = "OTP_AUTH",

                AccountStatus = AccountStatus.Active,

                KycStatus = KycStatus.Pending,

                PaymentStatus = PaymentStatus.Unpaid,

                CreatedAt = DateTime.UtcNow,

                UpdatedAt = DateTime.UtcNow
            };

            // ============================================================
            // 7. OPTIONAL PAYMENT: VERIFY BEFORE ANYTHING IS WRITTEN
            // ============================================================

            CandidatePaymentVerification? payment = null;

            if (paymentAttached)
            {
                // Plan, price and gateway are re-derived on the server; the payment is
                // checked against the gateway. If it does not verify, no account is created
                // and the OTP token is left untouched, so the candidate can retry or
                // continue with free registration.
                payment = await _membershipPayments.VerifyRegistrationPaymentAsync(
                    request.Payment!,
                    request.OtpToken,
                    visitor,
                    user.UserId);

                if (!payment.Success)
                {
                    return Fail(payment.Message);
                }
            }

            // User, profile, payment, coupon, invoice and OTP consumption must succeed
            // together. (null transaction = plain free registration: the single
            // SaveChanges below is already atomic.)
            await using var dbTransaction = payment != null
                ? await _context.Database.BeginTransactionAsync()
                : null;

            // ============================================================
            // 8. ADD USER TO EF CONTEXT
            // ============================================================

            _context.Users.Add(user);

            // ============================================================
            // 9. CREATE CANDIDATE PROFILE
            // ============================================================

            var profile = new CandidateProfile
            {
                CandidateId = Guid.NewGuid(),

                UserId = user.UserId,

                FullName = request.FullName,

                ProfileStatus = "Incomplete",

                ProfileCompletionPct = 0,

                AvailabilityStatus = "Available",

                // Not a member yet: the fee is taken when they first apply for a job.
                IsMember = false,

                CreatedAt =
                    DateTime.UtcNow,

                UpdatedAt =
                    DateTime.UtcNow
            };

            _context.CandidateProfiles.Add(profile);

            // ============================================================
            // 11. OPTIONAL PAYMENT: RECORD IT AND ACTIVATE THE MEMBERSHIP
            // ============================================================

            if (payment != null)
            {
                var recordError =
                    await _membershipPayments.RecordRegistrationPaymentAsync(
                        user,
                        profile,
                        payment);

                if (recordError != null)
                {
                    await dbTransaction!.RollbackAsync();

                    return Fail(recordError);
                }
            }

            // ============================================================
            // 12. CONSUME OTP TOKEN
            // ============================================================

            // Prevent the same OTP verification token from being reused.
            verifiedOtp.VerificationToken = null;

            // ============================================================
            // 13. SAVE EVERYTHING
            // ============================================================

            // One SaveChanges = one database transaction: User, CandidateProfile
            // and the OTP consumption succeed or fail together.
            await _context.SaveChangesAsync();

            if (dbTransaction != null)
            {
                await dbTransaction.CommitAsync();
            }

            // ============================================================
            // 15. GENERATE JWT
            // ============================================================

            var (token, _) =
                await _jwtService.GenerateTokenAsync(
                    user.UserId,
                    user.UserType.ToString(),
                    user.MobileNumber,
                    candidateId:
                        profile.CandidateId);

            // ============================================================
            // 16. SUCCESS RESPONSE
            // ============================================================

            return new CandidateRegisterResponseDto
            {
                Success = true,

                Token = token,

                CandidateId =
                    profile.CandidateId,

                UserName =
                    profile.FullName,

                RedirectTo =
                    "/candidate/profile/setup",

                IsMember = payment != null,

                Message =
                    payment != null
                        ? "Registration and payment successful. Please complete your profile."
                        : "Registration successful. Please complete your profile."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Candidate Registration Error. IP:{IP} PaymentAttached:{Paid}",
                ipAddress,
                paymentAttached);

            return Fail(
                paymentAttached
                    ? "We couldn't complete your registration. If money was deducted, please contact support with your payment reference."
                    : "An error occurred while registering.");
        }
    }


    public async Task<SendOtpResponseDto> SendRegistrationOtpAsync(
        CandidateSendOtpRequestDto request,
        string ipAddress)
    {
        try
        {
            var identifier =
                request.Identifier.Trim().ToLower();

            var isEmail = IsEmail(identifier);

            if (!isEmail)
            {
                identifier = identifier
                    .Replace(" ", "")
                    .Replace("-", "")
                    .Replace("(", "")
                    .Replace(")", "");
            }

            var isMobile = IsMobile(identifier);

            if (!isEmail && !isMobile)
            {
                return SendFail(
                    "Please enter a valid email or mobile number.");
            }

            if (isMobile &&
                string.IsNullOrWhiteSpace(request.CountryCode))
            {
                return SendFail(
                    "Country code is required.");
            }

            // A soft-deleted leftover with this mobile/email must not block re-registration.
            await AccountCleanupService.PurgeSoftDeletedCandidatesAsync(
                _context,
                isEmail ? identifier : null,
                isEmail ? null : identifier);

            if (isEmail)
            {
                var existingEmail =
                    await _context.Users.AnyAsync(x =>
                        x.Email != null &&
                        x.Email.ToLower() == identifier);

                if (existingEmail)
                {
                    return SendFail(
                        "Email already registered.");
                }
            }
            else
            {
                var existingMobile =
                    await _context.Users.AnyAsync(x =>
                        x.MobileNumber == identifier &&
                        x.CountryCode == request.CountryCode);

                if (existingMobile)
                {
                    return SendFail(
                        "Mobile number already registered.");
                }
            }

            // Remove previous unverified OTPs
            var oldOtps =
                await _context.OtpVerifications
                .Where(x =>
                    x.MobileNumber == identifier &&
                    !x.IsVerified &&
                    x.Purpose == "CandidateRegistration")
                .ToListAsync();

            if (oldOtps.Any())
            {
                _context.OtpVerifications.RemoveRange(oldOtps);

                await _context.SaveChangesAsync();
            }

            if (isEmail)
            {
                var otpCode = GenerateOtp();

                var otpRecord =
                    new OtpVerification
                    {
                        OtpId = Guid.NewGuid(),
                        UserId = null,
                        MobileNumber = identifier,
                        CountryCode = "email",
                        OtpCode = BCrypt.Net.BCrypt.HashPassword(otpCode),
                        OtpSentAt = DateTime.UtcNow,
                        OtpExpiresAt = DateTime.UtcNow.AddMinutes(
                            OtpExpiryMinutes),
                        ResendCooldownSec = ResendCooldownSeconds,
                        OtpAttempts = 0,
                        IsVerified = false,
                        Purpose = "CandidateRegistration"
                    };

                _context.OtpVerifications.Add(
                    otpRecord);

                await _context.SaveChangesAsync();

                // ===== QA BYPASS: real email OTP send disabled =====
                await _emailService.SendOtpEmailAsync(
                    identifier,
                    otpCode);
                //_logger.LogInformation(
                //    "QA BYPASS - Email OTP send skipped. Static OTP 123456 applies.");
                // ===== END QA BYPASS =====
            }
            else
            {
                var phoneNumber =
                    $"{request.CountryCode}{identifier}";

                _logger.LogInformation(
                    "REGISTRATION OTP SEND - Phone:{Phone}",
                    phoneNumber);

                // ===== QA BYPASS: real Twilio OTP send disabled =====
                // Review account (see OtpBypass): skip the SMS entirely.
                var sent =
                    OtpBypass.IsRegistrationBypass(request.CountryCode, identifier)
                    || await _twilioOtpService
                        .SendOtpAsync(phoneNumber);
                //var sent = true;
                // ===== END QA BYPASS =====

                _logger.LogInformation(
                    "TWILIO RESULT - Sent:{Sent}",
                    sent);

                if (!sent)
                {
                    return SendFail(
                        "Unable to send OTP.");
                }

                var otpRecord =
                    new OtpVerification
                    {
                        OtpId = Guid.NewGuid(),
                        UserId = null,
                        MobileNumber = identifier,
                        CountryCode = request.CountryCode,
                        OtpCode = "TWILIO_VERIFY",
                        OtpSentAt = DateTime.UtcNow,
                        OtpExpiresAt = DateTime.UtcNow.AddMinutes(
                            OtpExpiryMinutes),
                        ResendCooldownSec = ResendCooldownSeconds,
                        OtpAttempts = 0,
                        IsVerified = false,
                        Purpose = "CandidateRegistration"
                    };

                _context.OtpVerifications.Add(
                    otpRecord);

                await _context.SaveChangesAsync();

                // Review account (see OtpBypass): no OTP screen at all. Verify
                // here and hand the one-time registration token straight back,
                // so the app proceeds as if the OTP had been entered.
                if (OtpBypass.IsRegistrationBypass(request.CountryCode, identifier))
                {
                    var auth = await VerifyOtpAsync(
                        new CandidateVerifyOtpRequestDto
                        {
                            Identifier = identifier,
                            CountryCode = request.CountryCode,
                            OtpCode = "000000"
                        },
                        ipAddress);

                    if (!auth.Success || string.IsNullOrEmpty(auth.OtpToken))
                    {
                        return SendFail(auth.Message);
                    }

                    return new SendOtpResponseDto
                    {
                        Success = true,
                        Message = "Mobile number verified successfully.",
                        MaskedIdentifier = MaskMobile(identifier),
                        IdentifierType = "mobile",
                        OtpSkipped = true,
                        OtpToken = auth.OtpToken
                    };
                }
            }

            return new SendOtpResponseDto
            {
                Success = true,
                Message = "OTP sent successfully.",
                MaskedIdentifier =
                    isEmail
                        ? MaskEmail(identifier)
                        : MaskMobile(identifier),
                IdentifierType =
                    isEmail
                        ? "email"
                        : "mobile",
                ExpiresInSeconds =
                    OtpExpiryMinutes * 60,
                ResendCooldownSeconds =
                    ResendCooldownSeconds
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Registration OTP error. IP:{IP}",
                ipAddress);

            return SendFail(
                "We couldn't send the OTP right now. Please try again in a few minutes.");
        }
    }

    // =====================================================
    // SEND OTP
    // =====================================================

    //    public async Task<SendOtpResponseDto> SendOtpAsync(
    //    CandidateSendOtpRequestDto request,
    //    string ipAddress)
    //    {
    //        try
    //        {
    //            var identifier =
    //            request.Identifier.Trim().ToLower();

    //    var isEmail = IsEmail(identifier);

    //            User? user;

    //            if (isEmail)
    //            {
    //                user = await _context.Users
    //                    .FirstOrDefaultAsync(x =>
    //                        x.Email != null &&
    //                        x.Email.ToLower() == identifier &&
    //                        x.UserType == UserType.Candidate);
    //            }
    //            else
    //            {
    //                user = await _context.Users
    //                    .FirstOrDefaultAsync(x =>
    //                        x.MobileNumber == identifier &&
    //                        x.CountryCode == request.CountryCode &&
    //                        x.UserType == UserType.Candidate);
    //            }

    //            if (user == null)
    //            {
    //                return SendFail(
    //                    "Candidate account not found.");
    //            }

    //            // EMAIL OTP
    //            if (isEmail)
    //            {
    //                var otpCode = GenerateOtp();

    //                var otpRecord = new OtpVerification
    //                {
    //                    OtpId = Guid.NewGuid(),
    //                    UserId = user.UserId,
    //                    MobileNumber = identifier,
    //                    CountryCode = "email",
    //                    OtpCode =
    //                        BCrypt.Net.BCrypt.HashPassword(otpCode),
    //                    OtpSentAt = DateTime.UtcNow,
    //                    OtpExpiresAt =
    //                        DateTime.UtcNow.AddMinutes(
    //                            OtpExpiryMinutes),
    //                    ResendCooldownSec =
    //                        ResendCooldownSeconds,
    //                    OtpAttempts = 0,
    //                    IsVerified = false,
    //                    Purpose = "CandidateLogin"
    //                };

    //                _context.OtpVerifications.Add(otpRecord);

    //                await _context.SaveChangesAsync();

    //                await _emailService
    //                    .SendOtpEmailAsync(
    //                        identifier,
    //                        otpCode);
    //            }
    //            // MOBILE OTP
    //            else
    //            {
    //                var phoneNumber =
    //                    $"{request.CountryCode}{identifier}";

    //                var sent =
    //                    await _twilioOtpService
    //                        .SendOtpAsync(phoneNumber);

    //                if (!sent)
    //                {
    //                    return SendFail(
    //                        "Unable to send OTP.");
    //                }

    //                var otpRecord = new OtpVerification
    //                {
    //                    OtpId = Guid.NewGuid(),
    //                    UserId = user.UserId,
    //                    MobileNumber = identifier,
    //                    CountryCode = request.CountryCode,
    //                    OtpCode = "TWILIO_VERIFY",
    //                    OtpSentAt = DateTime.UtcNow,
    //                    OtpExpiresAt =
    //                        DateTime.UtcNow.AddMinutes(
    //                            OtpExpiryMinutes),
    //                    ResendCooldownSec =
    //                        ResendCooldownSeconds,
    //                    OtpAttempts = 0,
    //                    IsVerified = false,
    //                    Purpose = "CandidateLogin"
    //                };

    //                _context.OtpVerifications.Add(
    //                    otpRecord);

    //                await _context.SaveChangesAsync();
    //            }

    //            return new SendOtpResponseDto
    //            {
    //                Success = true,
    //                Message = "OTP sent successfully.",
    //                MaskedIdentifier =
    //                    isEmail
    //                        ? MaskEmail(identifier)
    //                        : MaskMobile(identifier),
    //                IdentifierType =
    //                    isEmail ? "email" : "mobile",
    //                ExpiresInSeconds =
    //                    OtpExpiryMinutes * 60,
    //                ResendCooldownSeconds =
    //                    ResendCooldownSeconds
    //            };
    //        }
    //        catch (Exception ex)
    //        {
    //            _logger.LogError(
    //                ex,
    //                "Send OTP Error");

    //            return SendFail(
    //                "Failed to send OTP.");
    //        }

    //}

    // =====================================================
    // VERIFY OTP
    // =====================================================

    public async Task<AuthResponseDto> VerifyOtpAsync(
    CandidateVerifyOtpRequestDto request,
    string ipAddress)
    {
        try
        {
            var identifier =
            request.Identifier.Trim().ToLower();

            var isEmail = IsEmail(identifier);

            if (!isEmail)
            {
                identifier = identifier
                    .Replace(" ", "")
                    .Replace("-", "");
            }

            var otpRecord =
                await _context.OtpVerifications
                .Where(x =>
                    x.MobileNumber == identifier &&
                    !x.IsVerified &&
                    x.Purpose == "CandidateRegistration")
                .OrderByDescending(x => x.OtpSentAt)
                .FirstOrDefaultAsync();

            if (otpRecord == null)
            {
                return new AuthResponseDto
                {
                    Success = false,
                    Message = "OTP not found."
                };
            }

            if (DateTime.UtcNow > otpRecord.OtpExpiresAt)
            {
                return new AuthResponseDto
                {
                    Success = false,
                    Message = "OTP expired."
                };
            }

            if (otpRecord.OtpAttempts >= MaxOtpAttempts)
            {
                return new AuthResponseDto
                {
                    Success = false,
                    Message =
                        "Too many failed attempts. Please request a new OTP."
                };
            }

            bool valid;

            // ===== QA BYPASS: static OTP "123456" accepted, real checks disabled =====
            if (isEmail)
            {
                valid =
                    BCrypt.Net.BCrypt.Verify(
                        request.OtpCode,
                        otpRecord.OtpCode);
            }
            else
            {
                var phoneNumber =
                    $"{request.CountryCode}{identifier}";

                // Review account (see OtpBypass): any code is accepted.
                valid =
                    OtpBypass.IsRegistrationBypass(request.CountryCode, identifier)
                    || await _twilioOtpService
                        .VerifyOtpAsync(
                            phoneNumber,
                            request.OtpCode);
            }
            //valid = request.OtpCode == "123456";
            // ===== END QA BYPASS =====

            if (!valid)
            {
                otpRecord.OtpAttempts++;

                await _context.SaveChangesAsync();

                var remainingAttempts =
                    MaxOtpAttempts - otpRecord.OtpAttempts;

                return new AuthResponseDto
                {
                    Success = false,
                    Message =
                        remainingAttempts > 0
                            ? $"Invalid OTP. {remainingAttempts} attempt(s) remaining."
                            : "Too many failed attempts. Please request a new OTP."
                };
            }

            // Generate one-time OTP token
            var otpToken =
                Guid.NewGuid().ToString();

            otpRecord.IsVerified = true;

            otpRecord.VerificationToken =
                otpToken;

            otpRecord.VerifiedAt =
                DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return new AuthResponseDto
            {
                Success = true,
                Message = "OTP verified successfully.",
                OtpToken = otpToken
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Verify OTP Error. IP:{IP}",
                ipAddress);

            return new AuthResponseDto
            {
                Success = false,
                Message =
                    "An error occurred while verifying OTP."
            };
        }

    }


    // =====================================================
    // HELPERS
    // =====================================================

    private static bool IsEmail(string value)
    {
        return value.Contains("@");
    }

    private static bool IsMobile(string value)
    {
        return value.All(char.IsDigit);
    }

    private static string GenerateOtp()
    {
        return new Random()
            .Next(100000, 999999)
            .ToString();
    }

    private static string MaskEmail(string email)
    {
        var parts = email.Split('@');

        if (parts[0].Length < 3)
            return "***@" + parts[1];

        return parts[0].Substring(0, 2)
               + "****@"
               + parts[1];
    }

    private static string MaskMobile(string mobile)
    {
        return "******" + mobile[^4..];
    }

    private static SendOtpResponseDto SendFail(
        string message)
    {
        return new SendOtpResponseDto
        {
            Success = false,
            Message = message
        };
    }

    private static CandidateRegisterResponseDto Fail(
        string message)
    {
        return new CandidateRegisterResponseDto
        {
            Success = false,
            Message = message
        };
    }
}