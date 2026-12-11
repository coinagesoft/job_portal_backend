using JobPortal.Application.DTOs.Admin.CompanyDocuments;
using JobPortal.Application.DTOs.Admin.Coupons;
using JobPortal.Application.DTOs.Admin.Homepage;
using JobPortal.Application.DTOs.Recruiter;
using JobPortal.Application.DTOs.Recruiter.Homepage;
using JobPortal.Domain.Common;
using JobPortal.Domain.Entities;
using JobPortal.Domain.Entities.Homepage;
using JobPortal.Domain.Enums;
using JobPortal.Domain.Enums.common;
using JobPortal.Domain.Enums.Common;
using JobPortal.Domain.Enums.RecruiterEnums;
using JobPortal.Infrastructure.Persistence;
using JobPortal.Services.IImplement.IAdmin;
using JobPortal.Services.IImplement.ICoupon;
using JobPortal.Services.IImplement.IRecruiter;
using JobPortal.Services.Implement.Coupons;
using JobPortal.Services.Implement.Public;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Razorpay.Api;
using System.Linq;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace JobPortal.Services.Implement.Recruiter;

public class RecruiterRegistrationService : IRecruiterRegistrationService
{
    private readonly AppDbContext _context;
    private readonly ILogger<RecruiterRegistrationService> _logger;
    private readonly IFileStorageService _fileStorageService;
    private readonly ITwilioOtpService _twilioOtpService;
    private readonly IEmailService _emailService;
    private readonly ICouponValidationService _couponValidationService;
    private readonly IGeminiCompanyDocumentParserService _geminiCompanyDocumentParserService;
    private readonly IMembershipPlanService _membershipPlanService;
    private readonly IConfiguration _config;
    private readonly PayPalPaymentService _payPal;

    // Default pricing region for the recruiter membership fee when the
    // caller doesn't specify one — same convention as the candidate flow
    // (CandidateAuthService.DefaultCandidateMembershipRegion).
    private const string DefaultRecruiterMembershipRegion = "in";

    // Plans are stored under region codes ("in", "us", ...). Older clients sent
    // the country name ("india"), which never matched the stored "in" code.
    private static string NormalizeMembershipRegion(string? region)
    {
        if (string.IsNullOrWhiteSpace(region))
            return DefaultRecruiterMembershipRegion;

        var r = region.Trim().ToLowerInvariant();
        return r == "india" ? DefaultRecruiterMembershipRegion : r;
    }

    public RecruiterRegistrationService(
        AppDbContext context,
         ILogger<RecruiterRegistrationService> logger,
         IFileStorageService fileStorageService,
         ITwilioOtpService twilioOtpService,
         IEmailService emailService,
         ICouponValidationService couponValidationService,
         IGeminiCompanyDocumentParserService geminiCompanyDocumentParserService,
         IMembershipPlanService membershipPlanService,
         IConfiguration config,
         PayPalPaymentService payPal)
    {
        _context = context;
        _logger = logger;
        _fileStorageService = fileStorageService;
        _twilioOtpService = twilioOtpService;
        _emailService = emailService;
        _couponValidationService = couponValidationService;
        _geminiCompanyDocumentParserService = geminiCompanyDocumentParserService;
        _membershipPlanService = membershipPlanService;
        _config = config;
        _payPal = payPal;

    }

    private static readonly Dictionary<string, HomepageSuggestionType> FieldMap =
     new(StringComparer.OrdinalIgnoreCase)
     {
         ["Industry"] = HomepageSuggestionType.RegistrationIndustry,
         ["TradeRole"] = HomepageSuggestionType.TradeCategory,
         ["Department"] = HomepageSuggestionType.Department,
         ["RegistrationIndustry"] = HomepageSuggestionType.RegistrationIndustry,
         ["TradeCategory"] = HomepageSuggestionType.TradeCategory,
         ["SubTrade"] = HomepageSuggestionType.SubTrade
     };

    // Resolves the active recruiter membership plan to charge: prefers an
    // exact region match, falls back to the "in" (India) default region,
    // and finally to any active Recruiter plan if neither region has one
    // configured yet. Returns null if the admin hasn't configured any
    // active Recruiter membership plan at all. Mirrors
    // CandidateAuthService.ResolveCandidateMembershipPlanAsync.
    private async Task<JobPortal.Application.DTOs.Admin.MembershipPlan.MembershipPlanResponseDto?> ResolveRecruiterMembershipPlanAsync(string? region)
    {
        var normalizedRegion = NormalizeMembershipRegion(region);

        var regionPlans = await _membershipPlanService.GetActivePlansAsync(PlanType.Recruiter, normalizedRegion);
        var plan = regionPlans.OrderBy(p => p.Price).FirstOrDefault();
        if (plan != null)
            return plan;

        if (normalizedRegion != DefaultRecruiterMembershipRegion)
        {
            var defaultRegionPlans = await _membershipPlanService.GetActivePlansAsync(PlanType.Recruiter, DefaultRecruiterMembershipRegion);
            plan = defaultRegionPlans.OrderBy(p => p.Price).FirstOrDefault();
            if (plan != null)
                return plan;
        }

        var anyPlans = await _membershipPlanService.GetActivePlansAsync(PlanType.Recruiter, null);
        return anyPlans.OrderBy(p => p.Price).FirstOrDefault();
    }

    // ════════════════════════════════════════════════
    // MEMBERSHIP PAYMENT — create Razorpay order for the
    // active Recruiter MembershipPlan. Mirrors
    // CandidateAuthService.CreateOrderAsync.
    // ════════════════════════════════════════════════
    public async Task<CreateRecruiterPlanOrderResponseDto> CreateMembershipOrderAsync(
     CreateRecruiterPlanOrderRequestDto request)
    {
        try
        {
            var session = await GetValidSessionAsync(request.SessionId);

            if (session == null)
            {
                return new CreateRecruiterPlanOrderResponseDto
                {
                    Success = false,
                    Message = "Session expired. Please start again."
                };
            }

            // ------------------------------------------------------------
            // 1. Validate selected membership plan
            // ------------------------------------------------------------

            if (request.PlanId == Guid.Empty)
            {
                return new CreateRecruiterPlanOrderResponseDto
                {
                    Success = false,
                    Message = "Please select a membership plan."
                };
            }

            var normalizedRegion = NormalizeMembershipRegion(request.Region);

            var plan = await _context.MembershipPlans
                .AsNoTracking()
                .FirstOrDefaultAsync(p =>
                    p.PlanId == request.PlanId &&
                    p.PlanType == PlanType.Recruiter &&
                    p.IsActive);

            if (plan == null)
            {
                return new CreateRecruiterPlanOrderResponseDto
                {
                    Success = false,
                    Message = "Selected membership plan is no longer available. Please refresh and try again."
                };
            }

            // ------------------------------------------------------------
            // 2. Validate plan region
            // ------------------------------------------------------------

            if (!string.IsNullOrWhiteSpace(plan.Region) &&
                !string.Equals(
                    plan.Region.Trim(),
                    normalizedRegion,
                    StringComparison.OrdinalIgnoreCase))
            {
                return new CreateRecruiterPlanOrderResponseDto
                {
                    Success = false,
                    Message = "Selected membership plan is not available for this region."
                };
            }

            // ------------------------------------------------------------
            // 3. Validate original plan price
            // ------------------------------------------------------------

            if (plan.Price <= 0)
            {
                return new CreateRecruiterPlanOrderResponseDto
                {
                    Success = false,
                    Message = "This membership plan doesn't require payment."
                };
            }

            var originalAmount = plan.Price;

            // ------------------------------------------------------------
            // 4. Coupon validation
            // ------------------------------------------------------------

            decimal discountAmount = 0;
            string? appliedCouponCode = null;

            if (!string.IsNullOrWhiteSpace(request.CouponCode))
            {
                var couponRequest = new ValidateCouponRequestDto
                {
                    Code = request.CouponCode.Trim().ToUpperInvariant(),
                    PlanType = PlanType.Recruiter,
                    PlanId = plan.PlanId,
                    Region = normalizedRegion
                };

                // Pre-registration validation:
                // there is no UserId yet, so use Guid.Empty.
                var couponResult = await _couponValidationService
                    .ValidateCouponAsync(
                        couponRequest,
                        Guid.Empty);

                if (!couponResult.IsValid)
                {
                    return new CreateRecruiterPlanOrderResponseDto
                    {
                        Success = false,
                        PlanId = plan.PlanId,
                        PlanName = plan.PlanName,
                        Amount = originalAmount,
                        AmountPaise = (int)Math.Round(
                            originalAmount * 100,
                            MidpointRounding.AwayFromZero),
                        Message = couponResult.Message
                    };
                }

                discountAmount = couponResult.DiscountAmount;

                // Safety check — never allow discount greater than price.
                if (discountAmount < 0)
                    discountAmount = 0;

                if (discountAmount > originalAmount)
                    discountAmount = originalAmount;

                appliedCouponCode =
                    request.CouponCode.Trim().ToUpperInvariant();
            }

            // ------------------------------------------------------------
            // 5. Calculate final amount
            // ------------------------------------------------------------

            var finalAmount = originalAmount - discountAmount;

            if (finalAmount < 0)
                finalAmount = 0;

            var amountPaise = (int)Math.Round(
                originalAmount * 100,
                MidpointRounding.AwayFromZero);

            var discountAmountPaise = (int)Math.Round(
                discountAmount * 100,
                MidpointRounding.AwayFromZero);

            var finalAmountPaise = (int)Math.Round(
                finalAmount * 100,
                MidpointRounding.AwayFromZero);

            if (finalAmountPaise == 0)
            {
                return new CreateRecruiterPlanOrderResponseDto
                {
                    Success = true,
                    OrderId = string.Empty,
                    Amount = originalAmount,
                    AmountPaise = amountPaise,
                    Currency = "INR",
                    RazorpayKeyId = _config["Razorpay:KeyId"] ?? string.Empty,
                    PlanId = plan.PlanId,
                    PlanName = plan.PlanName,
                    DiscountAmount = discountAmount,
                    DiscountAmountPaise = discountAmountPaise,
                    CouponCode = appliedCouponCode,
                    FinalAmount = 0,
                    FinalAmountPaise = 0,
                    Message = "Coupon applied successfully. No payment is required."
                };
            }

            // ------------------------------------------------------------
            // 6. Create Razorpay order using FINAL amount
            // ------------------------------------------------------------

            var client = new RazorpayClient(
                _config["Razorpay:KeyId"],
                _config["Razorpay:KeySecret"]);

            var options = new Dictionary<string, object>
        {
            {
                "amount",
                finalAmountPaise
            },
            {
                "currency",
                "INR"
            },
            {
                "receipt",
                $"RECMEM-{plan.PlanId.ToString("N")[..12]}"
            }
        };

            Order order = client.Order.Create(options);

            // ------------------------------------------------------------
            // 7. Return complete pricing information
            // ------------------------------------------------------------

            return await Task.FromResult(
                new CreateRecruiterPlanOrderResponseDto
                {
                    Success = true,

                    OrderId = order["id"].ToString(),

                    // Original price
                    Amount = originalAmount,
                    AmountPaise = amountPaise,

                    Currency = "INR",

                    RazorpayKeyId =
                        _config["Razorpay:KeyId"] ?? string.Empty,

                    PlanId = plan.PlanId,
                    PlanName = plan.PlanName,

                    // Coupon
                    DiscountAmount = discountAmount,
                    DiscountAmountPaise = discountAmountPaise,

                    CouponCode = appliedCouponCode,

                    // Final payable amount
                    FinalAmount = finalAmount,
                    FinalAmountPaise = finalAmountPaise,

                    Message = "Order created successfully."
                });
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "CreateMembershipOrderAsync Error");

            return new CreateRecruiterPlanOrderResponseDto
            {
                Success = false,
                Message = "Payment gateway error. Please try again."
            };
        }
    }

    // ════════════════════════════════════════════════
    // MEMBERSHIP PAYMENT — PayPal (visitors outside India)
    // Order is bound to the registration session via custom_id, so it can
    // only be captured/used by the session that created it.
    // ════════════════════════════════════════════════
    private static string PayPalSessionRef(Guid sessionId) =>
        $"regmem-{sessionId:N}";

    public async Task<CreateRecruiterPlanOrderResponseDto> CreatePayPalMembershipOrderAsync(
        CreateRecruiterPlanOrderRequestDto request,
        string visitorRegion)
    {
        CreateRecruiterPlanOrderResponseDto Fail(string message) =>
            new() { Success = false, PaymentGateway = "PayPal", Message = message };

        try
        {
            var session = await GetValidSessionAsync(request.SessionId);

            if (session == null)
                return Fail("Session expired. Please start again.");

            if (request.PlanId == Guid.Empty)
                return Fail("Please select a membership plan.");

            // Region comes from the server-side IP lookup, not the client.
            var region = (visitorRegion ?? string.Empty).Trim().ToLowerInvariant();

            if (region.Length == 0 ||
                string.Equals(region, DefaultRecruiterMembershipRegion, StringComparison.OrdinalIgnoreCase))
                return Fail("PayPal is not available for payments from India.");

            var plan = await _context.MembershipPlans
                .AsNoTracking()
                .FirstOrDefaultAsync(p =>
                    p.PlanId == request.PlanId &&
                    p.PlanType == PlanType.Recruiter &&
                    p.IsActive);

            if (plan == null)
                return Fail("Selected membership plan is no longer available. Please refresh and try again.");

            if (string.IsNullOrWhiteSpace(plan.Region) ||
                !string.Equals(plan.Region.Trim(), region, StringComparison.OrdinalIgnoreCase))
                return Fail("Selected membership plan is not available for your region.");

            var currency = VisitorCountryService.CurrencyForRegion(plan.Region);

            if (!VisitorCountryService.IsPayPalCurrency(currency))
            {
                _logger.LogWarning(
                    "Membership plan {PlanId} (region {Region}) is priced in {Currency}, which PayPal can't settle.",
                    plan.PlanId, plan.Region, currency);

                return Fail("This plan can't be paid with PayPal. Please contact support.");
            }

            if (plan.Price <= 0)
                return Fail("This membership plan doesn't require payment.");

            var originalAmount = plan.Price;

            decimal discountAmount = 0;
            string? appliedCouponCode = null;

            if (!string.IsNullOrWhiteSpace(request.CouponCode))
            {
                var couponResult = await _couponValidationService.ValidateCouponAsync(
                    new ValidateCouponRequestDto
                    {
                        Code = request.CouponCode.Trim().ToUpperInvariant(),
                        PlanType = PlanType.Recruiter,
                        PlanId = plan.PlanId,
                        Region = region
                    },
                    Guid.Empty);

                if (!couponResult.IsValid)
                    return Fail(couponResult.Message);

                discountAmount = Math.Clamp(couponResult.DiscountAmount, 0, originalAmount);
                appliedCouponCode = request.CouponCode.Trim().ToUpperInvariant();
            }

            var finalAmount = originalAmount - discountAmount;

            int ToMinor(decimal v) =>
                (int)Math.Round(v * 100, MidpointRounding.AwayFromZero);

            var response = new CreateRecruiterPlanOrderResponseDto
            {
                Success = true,
                PaymentGateway = "PayPal",
                Currency = currency,
                PlanId = plan.PlanId,
                PlanName = plan.PlanName,
                Amount = originalAmount,
                AmountPaise = ToMinor(originalAmount),
                DiscountAmount = discountAmount,
                DiscountAmountPaise = ToMinor(discountAmount),
                CouponCode = appliedCouponCode,
                FinalAmount = finalAmount,
                FinalAmountPaise = ToMinor(finalAmount),
                PayPalClientId = _config["PayPal:ClientId"]
            };

            if (response.FinalAmountPaise == 0)
            {
                response.Message = "Coupon applied successfully. No payment is required.";
                return response;
            }

            var order = await _payPal.CreateOrderAsync(
                finalAmount,
                currency,
                PayPalSessionRef(session.SessionId));

            response.PayPalOrderId = order.OrderId;
            response.Message = "Order created successfully.";
            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreatePayPalMembershipOrderAsync Error");
            return Fail("Payment gateway error. Please try again.");
        }
    }

    public async Task<CapturePayPalMembershipResponseDto> CapturePayPalMembershipAsync(
        CapturePayPalMembershipRequestDto request)
    {
        CapturePayPalMembershipResponseDto Fail(string message) =>
            new() { Success = false, Message = message, PayPalOrderId = request.PayPalOrderId };

        try
        {
            var session = await GetValidSessionAsync(request.SessionId);

            if (session == null)
                return Fail("Session expired. Please start again.");

            if (string.IsNullOrWhiteSpace(request.PayPalOrderId))
                return Fail("PayPalOrderId is required.");

            // The order must have been created for THIS registration session.
            var existing = await _payPal.GetOrderAsync(request.PayPalOrderId);

            if (!string.Equals(
                    existing.CustomId,
                    PayPalSessionRef(session.SessionId),
                    StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "PayPal capture refused: order {OrderId} does not belong to session {SessionId}.",
                    request.PayPalOrderId, session.SessionId);

                return Fail("This PayPal order does not belong to your registration.");
            }

            var capture = existing.IsCompleted
                ? existing
                : await _payPal.CaptureOrderAsync(request.PayPalOrderId);

            if (!capture.IsCompleted)
            {
                _logger.LogWarning(
                    "PayPal membership capture not completed. Order={OrderId} Status={Status}/{CaptureStatus}",
                    request.PayPalOrderId, capture.Status, capture.CaptureStatus);

                return Fail("PayPal has not completed this payment. If money was deducted, contact support with your PayPal order reference.");
            }

            // Amount/currency/plan are verified again when the registration is submitted.
            return new CapturePayPalMembershipResponseDto
            {
                Success = true,
                Captured = true,
                PayPalOrderId = request.PayPalOrderId,
                Message = "Payment captured."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CapturePayPalMembershipAsync Error. Order={OrderId}", request.PayPalOrderId);
            return Fail("We couldn't confirm your PayPal payment. If money was deducted, contact support with your PayPal order reference.");
        }
    }

    private bool VerifyRazorpaySignature(
        string orderId,
        string paymentId,
        string signature)
    {
        try
        {
            var attributes = new Dictionary<string, string>
            {
                { "razorpay_order_id", orderId },
                { "razorpay_payment_id", paymentId },
                { "razorpay_signature", signature }
            };

            Utils.verifyPaymentSignature(attributes);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Razorpay signature verification failed. OrderId:{OrderId}",
                orderId);

            return false;
        }
    }

    // Generates a sequential, per-month invoice number, e.g. INV-202607-0001.
    // Same implementation as RecruiterCreditPlanService.GenerateInvoiceNumberAsync
    // — see that file for the full explanation of the advisory-lock +
    // MAX-based (not COUNT-based) approach. MUST be called inside an open
    // db transaction so the advisory lock actually guards the invoice
    // insert that follows.
    private async Task<string> GenerateInvoiceNumberAsync()
    {
        var prefix = $"INV-{DateTime.UtcNow:yyyyMM}-";

        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtext({prefix}))");

        var suffixesThisMonth = await _context.Invoices
            .Where(i => i.InvoiceNumber.StartsWith(prefix))
            .Select(i => i.InvoiceNumber.Substring(prefix.Length))
            .ToListAsync();

        int maxNumber = suffixesThisMonth
            .Select(s => int.TryParse(s, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();

        return $"{prefix}{(maxNumber + 1):D4}";
    }

    // ════════════════════════════════════════════════
    // STEP 1 — GST Check → save to DB immediately
    // ════════════════════════════════════════════════
    public async Task<GstCheckResponseDto> CheckGstAsync(
        GstCheckRequestDto request, string ipAddress)
    {
        try
        {
            // ── Create session in DB right away ────────────
            var session = new RegistrationSession
            {
                SessionId = Guid.NewGuid(),
                SessionType = "Recruiter",
                GstRegistered = request.GstRegistered,
                RequiresSecurityDeposit = false,
                IndustryType = request.IndustryType.ToString(),
                CurrentStep = 1,
                LastCompletedStep = 1,
                CreatedAt = DateTime.UtcNow,

                ExpiresAt = DateTime.UtcNow.AddHours(24)

            };

            _context.RegistrationSessions.Add(session);
            await _context.SaveChangesAsync();         // ✅ saved to DB immediately

            _logger.LogInformation(
                "Step1 saved — Session:{Id} GST:{Gst} Industry:{Ind} IP:{IP}",
                session.SessionId, request.GstRegistered,
                request.IndustryType, ipAddress);

            return new GstCheckResponseDto
            {
                Success = true,
                Message = request.GstRegistered
        ? "GST registered. Proceed to company details."
        : "Non-GST entity. Proceed to company details.",
                GstRegistered = request.GstRegistered,
                IndustryType = request.IndustryType.ToString(),
                RegistrationSessionId = session.SessionId.ToString(),
                StepStatus = BuildStepStatus(session)
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GST check error. IP:{IP}", ipAddress);
            return new GstCheckResponseDto
            {
                Success = false,
                Message = ex.InnerException?.InnerException?.Message
                       ?? ex.InnerException?.Message
                       ?? ex.Message
            };
        }
    }

    // ════════════════════════════════════════════════
    // STEP 2 — Company Details → update DB immediately
    // ════════════════════════════════════════════════
    public async Task<CompanyDetailsResponseDto> SaveCompanyDetailsAsync(
       CompanyDetailsRequestDto request,
       string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new CompanyDetailsResponseDto
                {
                    Success = false,
                    Message = "Session expired. Please start again."
                };
            }

            if (session.LastCompletedStep < 1)
            {
                return new CompanyDetailsResponseDto
                {
                    Success = false,
                    Message = "Please complete Step 1 (GST Check) first."
                };
            }

            // Upload logo
            if (request.CompanyLogo != null &&
                request.CompanyLogo.Length > 0)
            {
                var allowedTypes = new[]
                {
                "image/jpeg",
                "image/jpg",
                "image/png"
            };

                if (!allowedTypes.Contains(request.CompanyLogo.ContentType))
                {
                    return new CompanyDetailsResponseDto
                    {
                        Success = false,
                        Message = "Logo must be PNG or JPG."
                    };
                }

                if (request.CompanyLogo.Length > 2 * 1024 * 1024)
                {
                    return new CompanyDetailsResponseDto
                    {
                        Success = false,
                        Message = "Logo must be under 2MB."
                    };
                }

                // Remove previous logo if re-uploading
                await _fileStorageService.DeleteAsync(
                    session.CompanyLogoPublicId);

                // Upload new logo
                var logo = await _fileStorageService.UploadImageAsync(
                    request.CompanyLogo,
                    "jobportalrecruiter_logo/company-logos");

                if (string.IsNullOrWhiteSpace(logo.Url))
                {
                    return new CompanyDetailsResponseDto
                    {
                        Success = false,
                        Message = "Logo upload failed."
                    };
                }

                session.CompanyLogoUrl = logo.Url;
                session.CompanyLogoPublicId = logo.PublicId;
            }

            // Company Details
            session.LegalName = request.LegalName;
            session.TradeName = request.TradeName;
            session.CompanyDisplayName = request.CompanyDisplayName;

            session.BusinessType = request.BusinessType.ToString();

            session.CompanySize = request.CompanySize?.ToString();

            session.Cin = request.Cin;

            // GST Details
            session.Gstn = request.Gstn;
            session.Pan = request.Pan;
            session.GstnRegistrationDate = request.GstnRegistrationDate;



            // Address
            session.State = request.State;
            session.City = request.City;
            session.Country = string.IsNullOrWhiteSpace(request.Country) ? "India" : request.Country;
            session.Pincode = request.Pincode;

            session.AddressLine1 = request.AddressLine1;
            session.AddressLine2 = request.AddressLine2;

            // Website
            session.WebsiteUrl = request.WebsiteUrl;

            // Nature of company + international placement — drive which
            // licence uploads are required on Step 4.
            session.NatureOfCompany = request.NatureOfCompany;
            session.PlacesCandidatesInternationally = request.PlacesCandidatesInternationally;
            session.CompanyLocationType = request.CompanyLocationType;
            // Step tracking
            session.CurrentStep = 2;

            session.LastCompletedStep =
                Math.Max(session.LastCompletedStep, 2);

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Step2 saved — Session:{Id}",
                session.SessionId);

            return new CompanyDetailsResponseDto
            {
                Success = true,
                Message = "Company details saved successfully.",

                CompanyLogoUrl = session.CompanyLogoUrl,

                StepStatus = BuildStepStatus(session)
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Save company details error.");

            return new CompanyDetailsResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }


    // ════════════════════════════════════════════════
    // STEP 3A — Contact + Send OTP → update DB
    // ════════════════════════════════════════════════
    //public async Task<ContactDetailsResponseDto> SaveContactDetailsAsync(
    // ContactDetailsRequestDto request,
    // string sessionId)
    //{
    //    try
    //    {
    //        var session = await GetValidSessionAsync(sessionId);

    //        if (session == null)
    //        {
    //            return new ContactDetailsResponseDto
    //            {
    //                Success = false,
    //                Message = "Session expired. Please start again."
    //            };
    //        }

    //        if (session.LastCompletedStep < 2)
    //        {
    //            return new ContactDetailsResponseDto
    //            {
    //                Success = false,
    //                Message = "Please complete Step 2 (Company Details) first."
    //            };
    //        }

    //        // Mobile duplicate
    //        var mobileExists = await _context.Users
    //            .AnyAsync(u =>
    //                u.MobileNumber == request.MobileNumber &&
    //                u.CountryCode == request.CountryCode &&
    //                u.UserType == UserType.Recruiter);

    //        if (mobileExists)
    //        {
    //            return new ContactDetailsResponseDto
    //            {
    //                Success = false,
    //                Message = "This mobile number is already registered."
    //            };
    //        }

    //        // Email duplicate
    //        var emailExists = await _context.Users
    //            .AnyAsync(u => u.Email == request.CompanyEmail);

    //        if (emailExists)
    //        {
    //            return new ContactDetailsResponseDto
    //            {
    //                Success = false,
    //                Message = "This email is already registered."
    //            };
    //        }

    //        //------------------------------------------------
    //        // MOBILE OTP
    //        //------------------------------------------------

    //        var fullPhone =
    //            $"{request.CountryCode}{request.MobileNumber}";

    //        var smsSent =
    //            await _twilioOtpService.SendOtpAsync(fullPhone);

    //        if (!smsSent)
    //        {
    //            return new ContactDetailsResponseDto
    //            {
    //                Success = false,
    //                Message = "Failed to send mobile OTP."
    //            };
    //        }

    //        //------------------------------------------------
    //        // EMAIL OTP
    //        //------------------------------------------------

    //        var emailOtp = GenerateOtp();

    //        await _emailService.SendOtpEmailAsync(
    //            request.CompanyEmail,
    //            emailOtp);

    //        //------------------------------------------------
    //        // Invalidate old records
    //        //------------------------------------------------

    //        var oldOtps = await _context.OtpVerifications
    //            .Where(o =>
    //                (
    //                    o.MobileNumber == request.MobileNumber ||
    //                    o.Email == request.CompanyEmail
    //                )
    //                &&
    //                !o.IsVerified
    //            )
    //            .ToListAsync();

    //        foreach (var old in oldOtps)
    //        {
    //            old.IsVerified = true;
    //        }

    //        //------------------------------------------------
    //        // Mobile OTP metadata
    //        //------------------------------------------------

    //        _context.OtpVerifications.Add(
    //            new OtpVerification
    //            {
    //                OtpId = Guid.NewGuid(),
    //                MobileNumber = request.MobileNumber,
    //                CountryCode = request.CountryCode,
    //                Email = request.CompanyEmail,

    //                OtpCode = "TWILIO_VERIFY",

    //                OtpSentAt = DateTime.UtcNow,
    //                OtpExpiresAt = DateTime.UtcNow.AddMinutes(10),

    //                IsVerified = false,

    //                Purpose = "RecruiterRegistration",

    //                ResendCooldownSec = 60,

    //                OtpAttempts = 0
    //            });

    //        //------------------------------------------------
    //        // Email OTP
    //        //------------------------------------------------

    //        _context.OtpVerifications.Add(
    //            new OtpVerification
    //            {
    //                OtpId = Guid.NewGuid(),

    //                Email = request.CompanyEmail,

    //                MobileNumber = request.MobileNumber,

    //                CountryCode = request.CountryCode,

    //                OtpCode = BCrypt.Net.BCrypt.HashPassword(emailOtp),

    //                OtpSentAt = DateTime.UtcNow,

    //                OtpExpiresAt = DateTime.UtcNow.AddMinutes(10),

    //                IsVerified = false,

    //                Purpose = "RecruiterRegistrationEmail",

    //                ResendCooldownSec = 60,

    //                OtpAttempts = 0
    //            });

    //        //------------------------------------------------
    //        // Update Session
    //        //------------------------------------------------

    //        session.ContactPersonName = request.ContactPersonName;
    //        session.Designation = request.Designation;
    //        session.ContactPersonEmail = request.ContactPersonEmail;
    //        session.CompanyEmail = request.CompanyEmail;

    //        session.MobileNumber = request.MobileNumber;
    //        session.CountryCode = request.CountryCode;

    //        session.CompanyDescription = request.CompanyDescription;

    //        session.MobileVerified = session.MobileVerified;
    //        session.CompanyEmailVerified = session.CompanyEmailVerified;

    //        session.CurrentStep = 3;

    //        await _context.SaveChangesAsync();

    //        _logger.LogInformation(
    //            "Step3A saved — Mobile + Email OTP sent. Session:{Id}",
    //            session.SessionId);

    //        return new ContactDetailsResponseDto
    //        {
    //            Success = true,

    //            MaskedMobile = MaskMobile(request.MobileNumber),

    //            OtpExpiresInSeconds = 600,

    //            StepStatus = BuildStepStatus(session)
    //        };
    //    }
    //    catch (Exception ex)
    //    {
    //        _logger.LogError(ex, "Save contact error.");

    //        return new ContactDetailsResponseDto
    //        {
    //            Success = false,
    //            Message =
    //                ex.InnerException?.InnerException?.Message
    //                ?? ex.InnerException?.Message
    //                ?? ex.Message
    //        };
    //    }
    //}

    public async Task<ContactDetailsResponseDto> SaveContactDetailsAsync(
     ContactDetailsRequestDto request,
     string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new ContactDetailsResponseDto
                {
                    Success = false,
                    Message = "Session expired. Please start again."
                };
            }

            if (session.LastCompletedStep < 2)
            {
                return new ContactDetailsResponseDto
                {
                    Success = false,
                    Message = "Please complete Step 2 (Company Details) first."
                };
            }

            //------------------------------------------------
            // Detect changes
            //------------------------------------------------

            bool mobileChanged =
                session.MobileNumber != request.MobileNumber ||
                session.CountryCode != request.CountryCode;

            bool emailChanged =
                !string.Equals(
                    session.CompanyEmail,
                    request.CompanyEmail,
                    StringComparison.OrdinalIgnoreCase);

            //------------------------------------------------
            // Duplicate check only when mobile changed
            //------------------------------------------------

            if (mobileChanged)
            {
                var existingUser = await _context.Users
                    .FirstOrDefaultAsync(u =>
                        u.MobileNumber == request.MobileNumber &&
                        u.CountryCode == request.CountryCode &&
                        u.UserType == UserType.Recruiter);

                if (existingUser != null)
                {
                    if (!existingUser.IsDeleted)
                    {
                        return new ContactDetailsResponseDto
                        {
                            Success = false,
                            Message = "This mobile number is already registered."
                        };
                    }

                    if (existingUser.RecoveryExpiry.HasValue &&
                        existingUser.RecoveryExpiry > DateTime.UtcNow)
                    {
                        return new ContactDetailsResponseDto
                        {
                            Success = false,
                            Message = "This account is scheduled for deletion. Please log in to recover it."
                        };
                    }
                }
            }
            //------------------------------------------------
            // Duplicate check only when email changed
            //------------------------------------------------

            if (emailChanged)
            {
                var existingUser = await _context.Users
                    .FirstOrDefaultAsync(u =>
                        u.Email == request.CompanyEmail);

                if (existingUser != null)
                {
                    if (!existingUser.IsDeleted)
                    {
                        return new ContactDetailsResponseDto
                        {
                            Success = false,
                            Message = "This email is already registered."
                        };
                    }

                    if (existingUser.RecoveryExpiry.HasValue &&
                        existingUser.RecoveryExpiry > DateTime.UtcNow)
                    {
                        return new ContactDetailsResponseDto
                        {
                            Success = false,
                            Message = "This account is scheduled for deletion. Please log in to recover it."
                        };
                    }
                }
            }

            //------------------------------------------------
            // Save contact details
            //------------------------------------------------

            session.ContactPersonName = request.ContactPersonName;
            session.Designation = request.Designation;
            session.ContactPersonEmail = request.ContactPersonEmail;

            session.CompanyEmail = request.CompanyEmail;

            session.MobileNumber = request.MobileNumber;
            session.CountryCode = request.CountryCode;

            session.CompanyDescription = request.CompanyDescription;

            //------------------------------------------------
            // Reset verification ONLY if values changed
            //------------------------------------------------

            if (mobileChanged)
            {
                session.MobileVerified = false;
            }

            if (emailChanged)
            {
                session.CompanyEmailVerified = false;
            }

            //------------------------------------------------
            // Step tracking
            //------------------------------------------------

            if (session.MobileVerified && session.CompanyEmailVerified)
            {
                session.LastCompletedStep =
                    Math.Max(session.LastCompletedStep, 3);

                session.CurrentStep = 4;
            }
            else
            {
                session.CurrentStep = 3;
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Step3 saved successfully. Session:{SessionId}",
                session.SessionId);

            return new ContactDetailsResponseDto
            {
                Success = true,
                Message = "Contact details saved successfully.",

                MaskedMobile = MaskMobile(request.MobileNumber),

                OtpExpiresInSeconds = 0,

                StepStatus = BuildStepStatus(session)
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Save contact error.");

            return new ContactDetailsResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }


    public async Task<OtpResponseDto> SendEmailOtpAsync(
    SendEmailOtpRequestDto request,
    string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Session expired."
                };
            }

            // Check email already exists
            var existingUser = await _context.Users
      .FirstOrDefaultAsync(x => x.Email == request.CompanyEmail);

            if (existingUser != null)
            {
                if (!existingUser.IsDeleted)
                {
                    return new OtpResponseDto
                    {
                        Success = false,
                        Message = "This email is already registered."
                    };
                }

                if (existingUser.RecoveryExpiry.HasValue &&
                    existingUser.RecoveryExpiry > DateTime.UtcNow)
                {
                    return new OtpResponseDto
                    {
                        Success = false,
                        Message = "This account is scheduled for deletion. Please log in to recover it."
                    };
                }
            }



            // Keep the registration session in sync with the email the
            // user is verifying now. Without this, a later "resend" (or a
            // change of email after a first OTP) used a stale / null
            // session.CompanyEmail and failed with
            // "Value cannot be null (Parameter 'text')".
            var newEmail = request.CompanyEmail.Trim();

            if (!string.Equals(
                    session.CompanyEmail,
                    newEmail,
                    StringComparison.OrdinalIgnoreCase))
            {
                session.CompanyEmail = newEmail;
                session.CompanyEmailVerified = false;
            }

            var otp = GenerateOtp();

            // ===== QA BYPASS: real email OTP send disabled =====
            await _emailService.SendOtpEmailAsync(
                newEmail,
                otp);
            // ===== END QA BYPASS =====

            var oldOtp = await _context.OtpVerifications
                .Where(x =>
                    x.Email == request.CompanyEmail &&
                    x.Purpose == "RecruiterRegistrationEmail" &&
                    !x.IsVerified)
                .ToListAsync();

            foreach (var item in oldOtp)
                item.IsVerified = true;

            _context.OtpVerifications.Add(
                new OtpVerification
                {
                    OtpId = Guid.NewGuid(),
                    Email = request.CompanyEmail,
                    OtpCode = BCrypt.Net.BCrypt.HashPassword(otp),
                    OtpSentAt = DateTime.UtcNow,
                    OtpExpiresAt = DateTime.UtcNow.AddMinutes(10),
                    Purpose = "RecruiterRegistrationEmail",
                    IsVerified = false,
                    OtpAttempts = 0,
                    ResendCooldownSec = 30
                });

            await _context.SaveChangesAsync();

            return new OtpResponseDto
            {
                Success = true,
                Message = "Email OTP sent successfully.",
                OtpExpiresInSeconds = 300
            };
        }
        catch (Exception ex)
        {
            return new OtpResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    public async Task<OtpResponseDto> VerifyEmailOtpAsync(
    VerifyEmailOtpRequestDto request,
    string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Session expired."
                };
            }

            var otpRecord = await _context.OtpVerifications
                .Where(x =>
                    x.Email == request.CompanyEmail &&
                    x.Purpose == "RecruiterRegistrationEmail" &&
                    !x.IsVerified)
                .OrderByDescending(x => x.OtpSentAt)
                .FirstOrDefaultAsync();

            if (otpRecord == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "OTP not found."
                };
            }

            // ===== QA BYPASS: static OTP "123456" accepted, real check disabled =====
            var valid = BCrypt.Net.BCrypt.Verify(
                request.EmailOtpCode,
                otpRecord.OtpCode);
            //var valid = request.EmailOtpCode == "123456";
            // ===== END QA BYPASS =====

            if (!valid)
            {
                otpRecord.OtpAttempts++;

                await _context.SaveChangesAsync();

                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Invalid OTP."
                };
            }

            otpRecord.IsVerified = true;

            session.CompanyEmailVerified = true;
            session.CompanyEmail = request.CompanyEmail;

            // Step 3 completed only when BOTH are verified
            if (session.MobileVerified &&
     session.CompanyEmailVerified)
            {
                session.LastCompletedStep =
                    Math.Max(session.LastCompletedStep, 3);
                session.CurrentStep = 4;
            }

            await _context.SaveChangesAsync();

            return new OtpResponseDto
            {
                Success = true,
                Message = "Email verified successfully."
            };
        }
        catch (Exception ex)
        {
            return new OtpResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    public async Task<OtpResponseDto> ResendEmailOtpAsync(
    string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Session expired."
                };
            }

            if (string.IsNullOrWhiteSpace(session.CompanyEmail))
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Please enter your company email and click Send OTP."
                };
            }

            var otp = GenerateOtp();

            // ===== QA BYPASS: real email OTP send disabled =====
            await _emailService.SendOtpEmailAsync(
                session.CompanyEmail,
                otp);
            // ===== END QA BYPASS =====

            var oldOtps = await _context.OtpVerifications
                .Where(x =>
                    x.Email == session.CompanyEmail &&
                    x.Purpose == "RecruiterRegistrationEmail" &&
                    !x.IsVerified)
                .ToListAsync();

            foreach (var item in oldOtps)
            {
                item.IsVerified = true;
            }

            _context.OtpVerifications.Add(
                new OtpVerification
                {
                    OtpId = Guid.NewGuid(),
                    Email = session.CompanyEmail,
                    MobileNumber = session.MobileNumber,
                    CountryCode = session.CountryCode,
                    OtpCode = BCrypt.Net.BCrypt.HashPassword(otp),
                    OtpSentAt = DateTime.UtcNow,
                    OtpExpiresAt = DateTime.UtcNow.AddMinutes(10),
                    Purpose = "RecruiterRegistrationEmail",
                    IsVerified = false,
                    OtpAttempts = 0,
                    ResendCooldownSec = 30
                });

            await _context.SaveChangesAsync();

            return new OtpResponseDto
            {
                Success = true,
                Message = "Email OTP resent successfully.",
                OtpExpiresInSeconds = 300
            };
        }
        catch (Exception ex)
        {
            return new OtpResponseDto
            {
                Success = false,
                Message =
                     ex.InnerException?.InnerException?.Message
                     ?? ex.InnerException?.Message
                     ?? ex.Message
            };
        }
    }

    public async Task<OtpResponseDto> SendMobileOtpAsync(
        SendMobileOtpRequestDto request,
        string sessionId)
    {
        try
        {
            // Optional: Validate session
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Session expired."
                };
            }

            // Check if mobile number already exists
            var existingUser = await _context.Users
     .FirstOrDefaultAsync(x =>
         x.MobileNumber == request.MobileNumber &&
         x.CountryCode == request.CountryCode &&
         x.UserType == UserType.Recruiter);

            if (existingUser != null)
            {
                if (!existingUser.IsDeleted)
                {
                    return new OtpResponseDto
                    {
                        Success = false,
                        Message = "This mobile number is already registered."
                    };
                }

                if (existingUser.RecoveryExpiry.HasValue &&
                    existingUser.RecoveryExpiry > DateTime.UtcNow)
                {
                    return new OtpResponseDto
                    {
                        Success = false,
                        Message = "This account is scheduled for deletion. Please log in to recover it."
                    };
                }
            }



            // Keep the session in sync with the number being verified so
            // resend / verify always use the current number.
            if (session.MobileNumber != request.MobileNumber ||
                session.CountryCode != request.CountryCode)
            {
                session.MobileNumber = request.MobileNumber;
                session.CountryCode = request.CountryCode;
                session.MobileVerified = false;
                await _context.SaveChangesAsync();
            }

            var fullPhone = $"{request.CountryCode}{request.MobileNumber}";

            // ===== QA BYPASS: real Twilio OTP send disabled =====
            // Review account (see OtpBypass): skip the SMS entirely.
            var sent =
                OtpBypass.IsRegistrationBypass(request.CountryCode, request.MobileNumber)
                || await _twilioOtpService.SendOtpAsync(fullPhone);
            //var sent = true;
            // ===== END QA BYPASS =====

            if (!sent)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Failed to send OTP."
                };
            }

            return new OtpResponseDto
            {
                Success = true,
                Message = "Mobile OTP sent successfully.",
                OtpExpiresInSeconds = 300
            };
        }
        catch (Exception ex)
        {
            return new OtpResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    public async Task<OtpResponseDto> VerifyMobileOtpAsync(
    VerifyMobileOtpRequestDto request,
    string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Session expired."
                };
            }

            var fullPhone =
                $"{request.CountryCode}{request.MobileNumber}";

            // ===== QA BYPASS: static OTP "123456" accepted, real Twilio check disabled =====
            // Review account (see OtpBypass): any code is accepted.
            var valid =
                OtpBypass.IsRegistrationBypass(request.CountryCode, request.MobileNumber)
                || await _twilioOtpService.VerifyOtpAsync(
                    fullPhone,
                    request.MobileOtpCode);
            //var valid = request.MobileOtpCode == "123456";
            // ===== END QA BYPASS =====

            if (!valid)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Invalid OTP."
                };
            }

            session.MobileVerified = true;
            session.MobileNumber = request.MobileNumber;
            session.CountryCode = request.CountryCode;

            if (session.MobileVerified &&
                session.CompanyEmailVerified)
            {
                session.LastCompletedStep =
                    Math.Max(session.LastCompletedStep, 3);
                session.CurrentStep = 4;
            }

            await _context.SaveChangesAsync();

            return new OtpResponseDto
            {
                Success = true,
                Message = "Mobile verified successfully.",
                StepStatus = BuildStepStatus(session)
            };
        }
        catch (Exception ex)
        {
            return new OtpResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    public async Task<OtpResponseDto> ResendMobileOtpAsync(
    string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Session expired."
                };
            }

            if (string.IsNullOrWhiteSpace(session.MobileNumber) ||
                string.IsNullOrWhiteSpace(session.CountryCode))
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Please enter your mobile number and click Send OTP."
                };
            }

            var fullPhone =
                $"{session.CountryCode}{session.MobileNumber}";

            // ===== QA BYPASS: real Twilio OTP send disabled =====
            // Review account (see OtpBypass): skip the SMS entirely.
            var sent =
                OtpBypass.IsRegistrationBypass(session.CountryCode, session.MobileNumber)
                || await _twilioOtpService.SendOtpAsync(fullPhone);
            //var sent = true;
            // ===== END QA BYPASS =====

            if (!sent)
            {
                return new OtpResponseDto
                {
                    Success = false,
                    Message = "Failed to send OTP."
                };
            }

            return new OtpResponseDto
            {
                Success = true,
                Message = "Mobile OTP resent successfully.",
                OtpExpiresInSeconds = 300
            };
        }
        catch (Exception ex)
        {
            return new OtpResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    // ════════════════════════════════════════════════
    // STEP 4 — Upload Licences → update DB
    // ════════════════════════════════════════════════

    public async Task<RegistrationDocumentTypesResponseDto> GetRegistrationDocumentTypesAsync()
    {
        try
        {
            // Previously this only ever loaded IsMandatory == true rows and
            // hardcoded OptionalDocuments to an empty list, so any document
            // type Admin marked optional (e.g. Recruitment License, POE
            // License, RPSL License — required only for some recruiters,
            // not every one) never reached the registration form at all.
            // Now both mandatory and optional *active* document types are
            // loaded, and split into the two response buckets by their
            // IsMandatory flag. Which of the "optional" documents should
            // actually be treated as required for a given registrant
            // (Recruitment Agency vs Employer, places-internationally or
            // not) is decided client-side by name-matching against the
            // answers from Step 2 — see requiredDocumentNames in the
            // registration form.
            var documents = await _context.VerificationDocumentMasters
                .AsNoTracking()
                .Where(x => x.IsActive)
                .OrderBy(x => x.DisplayOrder)
                .ToListAsync();

            var response = new RegistrationDocumentTypesResponseDto
            {
                Success = true,

                Message = "Document types loaded successfully.",

                // POE / RPSL / Registration Certificate are never mandatory:
                // they always go to the optional list.
                MandatoryDocuments = documents
                    .Where(x => x.IsMandatory &&
                        !JobPortal.Domain.Common.LicenceDocumentCodes.IsLicence(x.Code, x.DocumentName))
                    .Select(Map)
                    .ToList(),

                OptionalDocuments = documents
                    .Where(x => !x.IsMandatory ||
                        JobPortal.Domain.Common.LicenceDocumentCodes.IsLicence(x.Code, x.DocumentName))
                    .Select(Map)
                    .ToList()
            };

            return response;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error loading registration document types.");

            return new RegistrationDocumentTypesResponseDto
            {
                Success = false,

                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    //    public async Task<RegistrationDocumentsResponseDto> UploadLicensesAsync(
    //    RegistrationDocumentsRequestDto request)
    //{
    //        try
    //        {
    //            var session = await GetValidSessionAsync(request.SessionId);

    //            if (session == null)
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message = "Session expired. Please start registration again."
    //                };
    //            }

    //            if (session.LastCompletedStep < 3)
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message = "Please complete Step 3 (Contact & OTP) first."
    //                };
    //            }

    //            if (request.Documents == null || !request.Documents.Any())
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message = "Please upload at least one document."
    //                };
    //            }

    //            // Load all active document masters
    //            var documentMasters = await _context.VerificationDocumentMasters
    //                .Where(x => x.IsActive)
    //                .OrderBy(x => x.DisplayOrder)
    //                .ToListAsync();

    //            // Validate mandatory documents
    //            var mandatoryDocumentIds = documentMasters
    //                .Where(x => x.IsMandatory)
    //                .Select(x => x.DocumentTypeId)
    //                .ToList();

    //            var uploadedMandatoryIds = request.Documents
    //                .Where(x => x.DocumentTypeId.HasValue)
    //                .Select(x => x.DocumentTypeId!.Value)
    //                .Distinct()
    //                .ToList();

    //            var missingMandatoryDocuments = mandatoryDocumentIds
    //                .Except(uploadedMandatoryIds)
    //                .ToList();

    //            if (missingMandatoryDocuments.Any())
    //            {
    //                var missingNames = documentMasters
    //                    .Where(x => missingMandatoryDocuments.Contains(x.DocumentTypeId))
    //                    .Select(x => x.DocumentName)
    //                    .ToList();

    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message = $"Please upload all mandatory documents. Missing: {string.Join(", ", missingNames)}"
    //                };
    //            }

    //            var oldDocuments = await _context.RegistrationSessionDocuments
    //    .Where(x => x.SessionId == session.SessionId && !x.IsDeleted)
    //    .ToListAsync();

    //            foreach (var doc in oldDocuments)
    //            {
    //                if (!string.IsNullOrWhiteSpace(doc.PublicId))
    //                {
    //                    await _fileStorageService.DeleteAsync(doc.PublicId);
    //                }
    //            }

    //            _context.RegistrationSessionDocuments.RemoveRange(oldDocuments);

    //            var allowedTypes = new[]
    //            {
    //            "application/pdf",
    //            "image/jpeg",
    //            "image/jpg",
    //            "image/png"
    //        };

    //            const long maxSize = 5 * 1024 * 1024;

    //            var uploadedDocuments = new List<RegistrationUploadedDocumentDto>();
    //            foreach (var document in request.Documents)
    //            {
    //                if (document.File == null || document.File.Length == 0)
    //                {
    //                    return new RegistrationDocumentsResponseDto
    //                    {
    //                        Success = false,
    //                        Message = "One or more uploaded files are invalid."
    //                    };
    //                }

    //                if (!allowedTypes.Contains(document.File.ContentType))
    //                {
    //                    return new RegistrationDocumentsResponseDto
    //                    {
    //                        Success = false,
    //                        Message = $"{document.File.FileName} must be PDF, JPG or PNG."
    //                    };
    //                }

    //                if (document.File.Length > maxSize)
    //                {
    //                    return new RegistrationDocumentsResponseDto
    //                    {
    //                        Success = false,
    //                        Message = $"{document.File.FileName} must be under 5 MB."
    //                    };
    //                }

    //                // Validate Document Type
    //                VerificationDocumentMaster? master = null;

    //                if (document.DocumentTypeId.HasValue)
    //                {
    //                    master = documentMasters.FirstOrDefault(x =>
    //                        x.DocumentTypeId == document.DocumentTypeId.Value);

    //                    if (master == null)
    //                    {
    //                        return new RegistrationDocumentsResponseDto
    //                        {
    //                            Success = false,
    //                            Message = $"Invalid document type selected for {document.File.FileName}."
    //                        };
    //                    }




    //                }

    //                // Upload File
    //                var uploadResult = await _fileStorageService.UploadDocumentAsync(
    //                    document.File,
    //                    $"registration/{session.SessionId}/documents");

    //                if (string.IsNullOrWhiteSpace(uploadResult.Url))
    //                {
    //                    return new RegistrationDocumentsResponseDto
    //                    {
    //                        Success = false,
    //                        Message = $"Failed to upload {document.File.FileName}."
    //                    };
    //                }

    //                // Parse Document with Gemini
    //                GeminiCompanyDocumentParseResponse? parsed = null;

    //                try
    //                {
    //                    parsed = await _geminiCompanyDocumentParserService
    //                        .ParseDocumentAsync(document.File);
    //                    // If recruiter uploaded "Other Document",
    //                    // try to map Gemini detected document type
    //                    if (!document.DocumentTypeId.HasValue &&
    //                        !string.IsNullOrWhiteSpace(parsed?.DocumentType))
    //                    {
    //                        master = documentMasters.FirstOrDefault(x =>
    //      parsed.DocumentType!.Contains(
    //          x.DocumentName,
    //          StringComparison.OrdinalIgnoreCase)
    //      ||
    //      x.DocumentName.Contains(
    //          parsed.DocumentType,
    //          StringComparison.OrdinalIgnoreCase));

    //                        if (master != null)
    //                        {
    //                            document.DocumentTypeId = master.DocumentTypeId;

    //                            document.DocumentName = master.DocumentName;

    //                            document.Category = master.Category;
    //                        }
    //                    }
    //                }
    //                catch (Exception ex)
    //                {
    //                    _logger.LogWarning(ex,
    //                        "Gemini parsing failed for {FileName}",
    //                        document.File.FileName);
    //                }



    //                // Save Temporary Registration Document
    //                var registrationDocument = new RegistrationSessionDocument
    //                {
    //                    SessionId = session.SessionId,

    //                    DocumentTypeId = document.DocumentTypeId,

    //                    CustomDocumentName =
    //    document.DocumentTypeId == null
    //        ? document.DocumentName
    //        : null,

    //                    Category =
    //    document.DocumentTypeId == null
    //        ? document.Category
    //        : master?.Category,

    //                    FileName = document.File.FileName,

    //                    FileUrl = uploadResult.Url,

    //                    PublicId = uploadResult.PublicId,

    //                    UploadedAt = DateTime.UtcNow,

    //                    DetectedDocumentType = parsed?.DocumentType,

    //                    DocumentNumber = parsed?.DocumentNumber,

    //                    IssuingAuthority = parsed?.IssuingAuthority,

    //                    IssueDate = parsed?.IssueDate,

    //                    ExpiryDate = parsed?.ExpiryDate,

    //                    ParsedDataJson = parsed?.ParsedData?.GetRawText(),

    //                    AiConfidenceScore = parsed?.AiConfidenceScore
    //                };

    //                _context.RegistrationSessionDocuments.Add(registrationDocument);

    //                uploadedDocuments.Add(new RegistrationUploadedDocumentDto
    //                {
    //                    RegistrationDocumentId = registrationDocument.RegistrationDocumentId,

    //                    DocumentTypeId = registrationDocument.DocumentTypeId,

    //                    DocumentName =
    //                        registrationDocument.CustomDocumentName ??
    //                        master?.DocumentName ??
    //                        "Custom Document",

    //                    FileUrl = registrationDocument.FileUrl,

    //                    Status = "Uploaded"
    //                });
    //            }
    //            // Update Registration Step
    //            session.CurrentStep = 4;

    //            if (session.LastCompletedStep < 4)
    //            {
    //                session.LastCompletedStep = 4;
    //            }

    //            await _context.SaveChangesAsync();

    //            _logger.LogInformation(
    //                "Registration documents uploaded successfully. Session: {SessionId}",
    //                session.SessionId);

    //            return new RegistrationDocumentsResponseDto
    //            {
    //                Success = true,
    //                Message = "Documents uploaded successfully.",

    //                Documents = uploadedDocuments,

    //                StepStatus = BuildStepStatus(session)
    //            };
    //        }
    //        catch (Exception ex)
    //        {
    //            _logger.LogError(
    //                ex,
    //                "Error uploading registration documents. Session: {SessionId}",
    //                request.SessionId);

    //            return new RegistrationDocumentsResponseDto
    //            {
    //                Success = false,
    //                Message =
    //                    ex.InnerException?.InnerException?.Message
    //                    ?? ex.InnerException?.Message
    //                    ?? ex.Message
    //            };
    //        }
    //    }



    // ════════════════════════════════════════════════
    // STEP 5 — Submit → read from DB session
    // ════════════════════════════════════════════════


    //public async Task<RegistrationDocumentsResponseDto> UploadLicensesAsync(
    //RegistrationDocumentsRequestDto request)
    //{
    //    try
    //    {
    //        // --------------------------------------------------
    //        // VALIDATE SESSION
    //        // --------------------------------------------------

    //        var session = await GetValidSessionAsync(request.SessionId);

    //        if (session == null)
    //        {
    //            return new RegistrationDocumentsResponseDto
    //            {
    //                Success = false,
    //                Message = "Session expired. Please start registration again."
    //            };
    //        }

    //        // --------------------------------------------------
    //        // VALIDATE PREVIOUS STEP
    //        // --------------------------------------------------

    //        if (session.LastCompletedStep < 3)
    //        {
    //            return new RegistrationDocumentsResponseDto
    //            {
    //                Success = false,
    //                Message = "Please complete Step 3 (Contact & OTP) first."
    //            };
    //        }

    //        // --------------------------------------------------
    //        // LOAD ACTIVE DOCUMENT MASTERS
    //        // --------------------------------------------------

    //        var documentMasters = await _context.VerificationDocumentMasters
    //            .Where(x => x.IsActive)
    //            .OrderBy(x => x.DisplayOrder)
    //            .ToListAsync();

    //        // --------------------------------------------------
    //        // DOCUMENTS ARE OPTIONAL DURING REGISTRATION
    //        // --------------------------------------------------
    //        //
    //        // IMPORTANT:
    //        // Mandatory document types are still marked
    //        // IsMandatory = true in the master table.
    //        //
    //        // But missing mandatory documents DO NOT block
    //        // registration anymore.
    //        //
    //        // Recruiter can:
    //        // 1. Upload them now
    //        // 2. Skip them and register
    //        // 3. Upload them later
    //        //
    //        // Therefore there is NO mandatory-document
    //        // validation here.
    //        // --------------------------------------------------

    //        // --------------------------------------------------
    //        // IF NO DOCUMENTS WERE PROVIDED
    //        // --------------------------------------------------
    //        //
    //        // Allow the recruiter to continue without uploading.
    //        //

    //        if (request.Documents == null || !request.Documents.Any())
    //        {
    //            session.CurrentStep = 4;

    //            if (session.LastCompletedStep < 4)
    //            {
    //                session.LastCompletedStep = 4;
    //            }

    //            await _context.SaveChangesAsync();

    //            return new RegistrationDocumentsResponseDto
    //            {
    //                Success = true,
    //                Message = "Documents skipped successfully.",
    //                Documents = new List<RegistrationUploadedDocumentDto>(),
    //                StepStatus = BuildStepStatus(session)
    //            };
    //        }

    //        // --------------------------------------------------
    //        // DELETE OLD SESSION DOCUMENTS
    //        // --------------------------------------------------

    //        var oldDocuments = await _context.RegistrationSessionDocuments
    //            .Where(x =>
    //                x.SessionId == session.SessionId &&
    //                !x.IsDeleted)
    //            .ToListAsync();

    //        foreach (var doc in oldDocuments)
    //        {
    //            if (!string.IsNullOrWhiteSpace(doc.PublicId))
    //            {
    //                await _fileStorageService.DeleteAsync(doc.PublicId);
    //            }
    //        }

    //        _context.RegistrationSessionDocuments.RemoveRange(oldDocuments);

    //        // --------------------------------------------------
    //        // FILE VALIDATION
    //        // --------------------------------------------------

    //        var allowedTypes = new[]
    //        {
    //        "application/pdf",
    //        "image/jpeg",
    //        "image/jpg",
    //        "image/png"
    //    };

    //        const long maxSize = 5 * 1024 * 1024;

    //        var uploadedDocuments =
    //            new List<RegistrationUploadedDocumentDto>();

    //        // --------------------------------------------------
    //        // PROCESS DOCUMENTS
    //        // --------------------------------------------------

    //        foreach (var document in request.Documents)
    //        {
    //            // ----------------------------------------------
    //            // FILE REQUIRED
    //            // ----------------------------------------------

    //            if (document.File == null ||
    //                document.File.Length == 0)
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message = "One or more uploaded files are invalid."
    //                };
    //            }

    //            // ----------------------------------------------
    //            // FILE TYPE
    //            // ----------------------------------------------

    //            if (!allowedTypes.Contains(document.File.ContentType))
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message =
    //                        $"{document.File.FileName} must be PDF, JPG or PNG."
    //                };
    //            }

    //            // ----------------------------------------------
    //            // FILE SIZE
    //            // ----------------------------------------------

    //            if (document.File.Length > maxSize)
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message =
    //                        $"{document.File.FileName} must be under 5 MB."
    //                };
    //            }

    //            // ----------------------------------------------
    //            // DOCUMENT TYPE
    //            // ----------------------------------------------

    //            VerificationDocumentMaster? master = null;

    //            if (document.DocumentTypeId.HasValue)
    //            {
    //                master = documentMasters.FirstOrDefault(x =>
    //                    x.DocumentTypeId ==
    //                    document.DocumentTypeId.Value);

    //                if (master == null)
    //                {
    //                    return new RegistrationDocumentsResponseDto
    //                    {
    //                        Success = false,
    //                        Message =
    //                            $"Invalid document type selected for {document.File.FileName}."
    //                    };
    //                }
    //            }

    //            // ----------------------------------------------
    //            // UPLOAD FILE
    //            // ----------------------------------------------

    //            var uploadResult =
    //                await _fileStorageService.UploadDocumentAsync(
    //                    document.File,
    //                    $"registration/{session.SessionId}/documents");

    //            if (string.IsNullOrWhiteSpace(uploadResult.Url))
    //            {
    //                return new RegistrationDocumentsResponseDto
    //                {
    //                    Success = false,
    //                    Message =
    //                        $"Failed to upload {document.File.FileName}."
    //                };
    //            }

    //            // ----------------------------------------------
    //            // GEMINI PARSING
    //            // ----------------------------------------------

    //            GeminiCompanyDocumentParseResponse? parsed = null;

    //            try
    //            {
    //                parsed =
    //                    await _geminiCompanyDocumentParserService
    //                        .ParseDocumentAsync(document.File);

    //                // ------------------------------------------
    //                // MAP "OTHER" DOCUMENT USING GEMINI
    //                // ------------------------------------------

    //                if (!document.DocumentTypeId.HasValue &&
    //                    !string.IsNullOrWhiteSpace(parsed?.DocumentType))
    //                {
    //                    master = documentMasters.FirstOrDefault(x =>
    //                        parsed.DocumentType!.Contains(
    //                            x.DocumentName,
    //                            StringComparison.OrdinalIgnoreCase)
    //                        ||
    //                        x.DocumentName.Contains(
    //                            parsed.DocumentType,
    //                            StringComparison.OrdinalIgnoreCase));

    //                    if (master != null)
    //                    {
    //                        document.DocumentTypeId =
    //                            master.DocumentTypeId;

    //                        document.DocumentName =
    //                            master.DocumentName;

    //                        document.Category =
    //                            master.Category;
    //                    }
    //                }
    //            }
    //            catch (Exception ex)
    //            {
    //                _logger.LogWarning(
    //                    ex,
    //                    "Gemini parsing failed for {FileName}",
    //                    document.File.FileName);
    //            }

    //            // --------------------------------------------------
    //            // SAVE REGISTRATION SESSION DOCUMENT
    //            // --------------------------------------------------

    //            var registrationDocument =
    //                new RegistrationSessionDocument
    //                {
    //                    SessionId =
    //                        session.SessionId,

    //                    DocumentTypeId =
    //                        document.DocumentTypeId,

    //                    CustomDocumentName =
    //                        document.DocumentTypeId == null
    //                            ? document.DocumentName
    //                            : null,

    //                    Category =
    //                        document.DocumentTypeId == null
    //                            ? document.Category
    //                            : master?.Category,

    //                    FileName =
    //                        document.File.FileName,

    //                    FileUrl =
    //                        uploadResult.Url,

    //                    PublicId =
    //                        uploadResult.PublicId,

    //                    UploadedAt =
    //                        DateTime.UtcNow,

    //                    DetectedDocumentType =
    //                        parsed?.DocumentType,

    //                    DocumentNumber =
    //                        parsed?.DocumentNumber,

    //                    IssuingAuthority =
    //                        parsed?.IssuingAuthority,

    //                    IssueDate =
    //                        parsed?.IssueDate,

    //                    ExpiryDate =
    //                        parsed?.ExpiryDate,

    //                    ParsedDataJson =
    //                        parsed?.ParsedData?.GetRawText(),

    //                    AiConfidenceScore =
    //                        parsed?.AiConfidenceScore
    //                };

    //            _context.RegistrationSessionDocuments
    //                .Add(registrationDocument);

    //            uploadedDocuments.Add(
    //                new RegistrationUploadedDocumentDto
    //                {
    //                    RegistrationDocumentId =
    //                        registrationDocument.RegistrationDocumentId,

    //                    DocumentTypeId =
    //                        registrationDocument.DocumentTypeId,

    //                    DocumentName =
    //                        registrationDocument.CustomDocumentName
    //                        ?? master?.DocumentName
    //                        ?? "Custom Document",

    //                    FileUrl =
    //                        registrationDocument.FileUrl,

    //                    Status = "Uploaded"
    //                });
    //        }

    //        // --------------------------------------------------
    //        // COMPLETE STEP 4
    //        // --------------------------------------------------

    //        session.CurrentStep = 4;

    //        if (session.LastCompletedStep < 4)
    //        {
    //            session.LastCompletedStep = 4;
    //        }

    //        await _context.SaveChangesAsync();

    //        _logger.LogInformation(
    //            "Registration documents uploaded successfully. Session: {SessionId}",
    //            session.SessionId);

    //        // --------------------------------------------------
    //        // RESPONSE
    //        // --------------------------------------------------

    //        return new RegistrationDocumentsResponseDto
    //        {
    //            Success = true,

    //            Message = "Documents uploaded successfully.",

    //            Documents = uploadedDocuments,

    //            StepStatus = BuildStepStatus(session)
    //        };
    //    }
    //    catch (Exception ex)
    //    {
    //        _logger.LogError(
    //            ex,
    //            "Error uploading registration documents. Session: {SessionId}",
    //            request.SessionId);

    //        return new RegistrationDocumentsResponseDto
    //        {
    //            Success = false,

    //            Message =
    //                ex.InnerException?.InnerException?.Message
    //                ?? ex.InnerException?.Message
    //                ?? ex.Message
    //        };
    //    }
    //}

    public async Task<RegistrationDocumentsResponseDto> UploadLicensesAsync(
    RegistrationDocumentsRequestDto request)
    {
        try
        {
            // --------------------------------------------------
            // VALIDATE SESSION
            // --------------------------------------------------

            var session =
                await GetValidSessionAsync(request.SessionId);

            if (session == null)
            {
                return new RegistrationDocumentsResponseDto
                {
                    Success = false,
                    Message =
                        "Session expired. Please start registration again."
                };
            }


            // --------------------------------------------------
            // VALIDATE PREVIOUS STEP
            // --------------------------------------------------

            await EnsureStep3CompletedAsync(session);

            if (session.LastCompletedStep < 3)
            {
                return new RegistrationDocumentsResponseDto
                {
                    Success = false,
                    Message = !session.CompanyEmailVerified && !session.MobileVerified
                        ? "Please verify your email and mobile number (Step 3) first."
                        : !session.CompanyEmailVerified
                            ? "Please verify your email (Step 3) first."
                            : !session.MobileVerified
                                ? "Please verify your mobile number (Step 3) first."
                                : "Please complete Step 3 (Contact & OTP) first."
                };
            }


            // --------------------------------------------------
            // LOAD ACTIVE DOCUMENT MASTERS
            // --------------------------------------------------

            var documentMasters =
                await _context.VerificationDocumentMasters
                    .Where(x => x.IsActive)
                    .OrderBy(x => x.DisplayOrder)
                    .ToListAsync();


            // --------------------------------------------------
            // DOCUMENTS ARE OPTIONAL DURING REGISTRATION
            // --------------------------------------------------
            //
            // Mandatory documents are still marked as:
            //
            // IsMandatory = true
            //
            // But they do not block registration.
            //
            // Recruiter can:
            //
            // 1. Upload now
            // 2. Skip
            // 3. Upload later
            //
            // --------------------------------------------------


            // --------------------------------------------------
            // IF NO DOCUMENTS WERE PROVIDED
            // --------------------------------------------------

            if (request.Documents == null ||
                !request.Documents.Any())
            {
                session.CurrentStep = 4;

                if (session.LastCompletedStep < 4)
                {
                    session.LastCompletedStep = 4;
                }

                await _context.SaveChangesAsync();

                return new RegistrationDocumentsResponseDto
                {
                    Success = true,

                    Message =
                        "Documents skipped successfully.",

                    Documents =
                        new List<RegistrationUploadedDocumentDto>(),

                    StepStatus =
                        BuildStepStatus(session)
                };
            }


            // --------------------------------------------------
            // DELETE OLD SESSION DOCUMENTS
            // --------------------------------------------------

            var oldDocuments =
                await _context.RegistrationSessionDocuments
                    .Where(x =>
                        x.SessionId == session.SessionId &&
                        !x.IsDeleted)
                    .ToListAsync();

            foreach (var doc in oldDocuments)
            {
                if (!string.IsNullOrWhiteSpace(doc.PublicId))
                {
                    await _fileStorageService
                        .DeleteAsync(doc.PublicId);
                }
            }

            _context.RegistrationSessionDocuments
                .RemoveRange(oldDocuments);


            // --------------------------------------------------
            // FILE VALIDATION
            // --------------------------------------------------

            const long maxSize =
                5 * 1024 * 1024;


            var uploadedDocuments =
                new List<RegistrationUploadedDocumentDto>();


            // --------------------------------------------------
            // PROCESS DOCUMENTS
            // --------------------------------------------------

            foreach (var document in request.Documents)
            {
                // ----------------------------------------------
                // FILE REQUIRED
                // ----------------------------------------------

                if (document.File == null ||
                    document.File.Length == 0)
                {
                    return new RegistrationDocumentsResponseDto
                    {
                        Success = false,

                        Message =
                            "One or more uploaded files are invalid."
                    };
                }


                // ----------------------------------------------
                // FILE TYPE
                // ----------------------------------------------

                if (!IsAllowedDocumentFile(document.File))
                {
                    return new RegistrationDocumentsResponseDto
                    {
                        Success = false,

                        Message =
                            $"{document.File.FileName} must be a PDF or an image (JPG, JPEG, PNG, WEBP, GIF, BMP, TIFF, HEIC)."
                    };
                }


                // ----------------------------------------------
                // FILE SIZE
                // ----------------------------------------------

                if (document.File.Length > maxSize)
                {
                    return new RegistrationDocumentsResponseDto
                    {
                        Success = false,

                        Message =
                            $"{document.File.FileName} must be under 5 MB."
                    };
                }


                // ----------------------------------------------
                // DOCUMENT TYPE
                // ----------------------------------------------

                VerificationDocumentMaster? master = null;


                // ==================================================
                // EXISTING MASTER DOCUMENT
                // ==================================================
                //
                // Only use VerificationDocumentMaster when the
                // recruiter explicitly selected a DocumentTypeId.
                //
                // ==================================================

                if (document.DocumentTypeId.HasValue)
                {
                    master =
                        documentMasters.FirstOrDefault(x =>
                            x.DocumentTypeId ==
                            document.DocumentTypeId.Value);

                    if (master == null)
                    {
                        return new RegistrationDocumentsResponseDto
                        {
                            Success = false,

                            Message =
                                $"Invalid document type selected for {document.File.FileName}."
                        };
                    }
                }


                // ==================================================
                // IMPORTANT:
                // DO NOT MAP "OTHER" USING GEMINI
                // ==================================================
                //
                // If DocumentTypeId is NULL:
                //
                //     This is an Additional document.
                //
                // Gemini can detect the document type, but that
                // detected type must NOT be used to find/create
                // a VerificationDocumentMaster.
                //
                // Example:
                //
                // Gemini:
                //     "GST Registration Certificate"
                //
                // But recruiter selected "Other":
                //
                //     DocumentTypeId = NULL
                //
                // Result:
                //
                //     DocumentTypeId = NULL
                //     Category = "Additional"
                //
                // ==================================================


                // ----------------------------------------------
                // UPLOAD FILE
                // ----------------------------------------------

                var uploadResult =
                    await _fileStorageService.UploadDocumentAsync(
                        document.File,
                        $"registration/{session.SessionId}/documents");


                if (string.IsNullOrWhiteSpace(
                    uploadResult.Url))
                {
                    return new RegistrationDocumentsResponseDto
                    {
                        Success = false,

                        Message =
                            $"Failed to upload {document.File.FileName}."
                    };
                }


                // ----------------------------------------------
                // GEMINI PARSING
                // ----------------------------------------------

                GeminiCompanyDocumentParseResponse? parsed = null;

                try
                {
                    parsed =
                        await _geminiCompanyDocumentParserService
                            .ParseDocumentAsync(document.File);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,

                        "Gemini parsing failed for {FileName}",

                        document.File.FileName);
                }


                // ==================================================
                // SAVE REGISTRATION SESSION DOCUMENT
                // ==================================================

                var registrationDocument =
                    new RegistrationSessionDocument
                    {
                        SessionId =
                            session.SessionId,


                        // --------------------------------------------------
                        // MASTER DOCUMENT
                        // --------------------------------------------------
                        //
                        // Explicitly selected master:
                        //     master.DocumentTypeId
                        //
                        // Additional:
                        //     NULL
                        //
                        DocumentTypeId =
                            master?.DocumentTypeId,


                        // --------------------------------------------------
                        // CUSTOM DOCUMENT NAME
                        // --------------------------------------------------
                        //
                        // Additional documents can use the name selected
                        // by recruiter.
                        //
                        // If no custom name exists, use Gemini detected
                        // name only as descriptive information.
                        //
                        CustomDocumentName =
                            master == null
                                ? (
                                    !string.IsNullOrWhiteSpace(
                                        document.DocumentName)
                                        ? document.DocumentName
                                        : parsed?.DocumentType
                                  )
                                : null,


                        // --------------------------------------------------
                        // CATEGORY
                        // --------------------------------------------------
                        //
                        // Existing master:
                        //     master.Category
                        //
                        // Additional:
                        //     Additional
                        //
                        Category =
                            master == null
                                ? "Additional"
                                : master.Category,


                        // --------------------------------------------------
                        // FILE
                        // --------------------------------------------------

                        FileName =
                            document.File.FileName,

                        FileUrl =
                            uploadResult.Url,

                        PublicId =
                            uploadResult.PublicId,


                        // --------------------------------------------------
                        // UPLOAD DATE
                        // --------------------------------------------------

                        UploadedAt =
                            DateTime.UtcNow,


                        // --------------------------------------------------
                        // GEMINI INFORMATION
                        // --------------------------------------------------
                        //
                        // Gemini detection is stored as information only.
                        //
                        // It does NOT modify DocumentTypeId.
                        //
                        DetectedDocumentType =
                            parsed?.DocumentType,

                        DocumentNumber =
                            parsed?.DocumentNumber,

                        IssuingAuthority =
                            parsed?.IssuingAuthority,

                        IssueDate =
                            parsed?.IssueDate,

                        ExpiryDate =
                            parsed?.ExpiryDate,

                        ParsedDataJson =
                            parsed?.ParsedData?.GetRawText(),

                        AiConfidenceScore =
                            parsed?.AiConfidenceScore
                    };


                _context.RegistrationSessionDocuments
                    .Add(registrationDocument);


                // --------------------------------------------------
                // RESPONSE ITEM
                // --------------------------------------------------

                uploadedDocuments.Add(
                    new RegistrationUploadedDocumentDto
                    {
                        RegistrationDocumentId =
                            registrationDocument.RegistrationDocumentId,

                        DocumentTypeId =
                            registrationDocument.DocumentTypeId,

                        DocumentName =
                            registrationDocument.CustomDocumentName
                            ?? master?.DocumentName
                            ?? "Additional Document",

                        FileUrl =
                            registrationDocument.FileUrl,

                        Status =
                            "Uploaded"
                    });
            }


            // --------------------------------------------------
            // COMPLETE STEP 4
            // --------------------------------------------------

            session.CurrentStep = 4;

            if (session.LastCompletedStep < 4)
            {
                session.LastCompletedStep = 4;
            }


            await _context.SaveChangesAsync();


            _logger.LogInformation(
                "Registration documents uploaded successfully. Session: {SessionId}",
                session.SessionId);


            // --------------------------------------------------
            // RESPONSE
            // --------------------------------------------------

            return new RegistrationDocumentsResponseDto
            {
                Success = true,

                Message =
                    "Documents uploaded successfully.",

                Documents =
                    uploadedDocuments,

                StepStatus =
                    BuildStepStatus(session)
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,

                "Error uploading registration documents. Session: {SessionId}",

                request.SessionId);


            return new RegistrationDocumentsResponseDto
            {
                Success = false,

                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }

    public async Task<ReviewSubmitResponseDto> SubmitRegistrationAsync(
      ReviewSubmitRequestDto request,
      string ipAddress)
    {

        var strategy = _context.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            RegistrationSession? session = null;

            using var transaction =
                await _context.Database.BeginTransactionAsync();

            try
            {

                if (!request.ConsentGiven)
                {
                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message = "You must accept the terms and conditions."
                    };
                }

                session = await GetValidSessionAsync(request.SessionId);

                if (session == null)
                {
                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message = "Session expired. Please start again."
                    };
                }

                if (!session.MobileVerified)
                {
                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message = "Mobile number not verified.",
                        StepStatus = BuildStepStatus(session)
                    };
                }

                if (!session.CompanyEmailVerified)
                {
                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message = "Company email not verified.",
                        StepStatus = BuildStepStatus(session)
                    };
                }

                // --------------------------------------------------
                // STEP 4 IS OPTIONAL
                // --------------------------------------------------
                // Documents/licences are not required for registration.
                // Step 3 is the last mandatory step before Review & Submit.

                await EnsureStep3CompletedAsync(session);

                if (session.LastCompletedStep < 3)
                {
                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message =
                            $"Please complete all required steps. Last completed: Step {session.LastCompletedStep}.",
                        StepStatus = BuildStepStatus(session)
                    };
                }

                // Step 4 is optional, so if recruiter skipped it,
                // consider Step 4 completed for registration flow.
                if (session.LastCompletedStep < 4)
                {
                    session.CurrentStep = 5;
                    session.LastCompletedStep = 4;

                    await _context.SaveChangesAsync();
                }

                // ── Guard against a session that advanced its step counter
                // without the underlying data actually being saved (e.g. a
                // client that navigated forward after a failed save). Every
                // field below is NOT NULL on EmployerProfile/User, so
                // catching gaps here avoids a raw DB constraint exception
                // leaking to the client and instead tells them exactly
                // what's missing and which step to go back to.
                var missingFields = new List<(string Field, int Step)>();

                if (string.IsNullOrWhiteSpace(session.LegalName)) missingFields.Add(("Company legal name", 2));
                if (string.IsNullOrWhiteSpace(session.CompanyDisplayName)) missingFields.Add(("Company display name", 2));
                if (string.IsNullOrWhiteSpace(session.BusinessType)) missingFields.Add(("Business type", 2));
                if (string.IsNullOrWhiteSpace(session.IndustryType)) missingFields.Add(("Industry type", 2));
                if (string.IsNullOrWhiteSpace(session.AddressLine1)) missingFields.Add(("Address", 2));
                if (string.IsNullOrWhiteSpace(session.City)) missingFields.Add(("City", 2));
                if (string.IsNullOrWhiteSpace(session.Pincode)) missingFields.Add(("Pincode", 2));
                if (string.IsNullOrWhiteSpace(session.NatureOfCompany)) missingFields.Add(("Nature of company", 2));
                if (!session.PlacesCandidatesInternationally.HasValue) missingFields.Add(("International placement answer", 2));
                if (string.IsNullOrWhiteSpace(session.ContactPersonName)) missingFields.Add(("Contact person name", 3));
                if (string.IsNullOrWhiteSpace(session.Designation)) missingFields.Add(("Designation", 3));
                if (string.IsNullOrWhiteSpace(session.MobileNumber)) missingFields.Add(("Mobile number", 3));
                if (string.IsNullOrWhiteSpace(session.CountryCode)) missingFields.Add(("Mobile country code", 3));
                if (string.IsNullOrWhiteSpace(session.CompanyEmail)) missingFields.Add(("Company email", 3));

                if (missingFields.Count > 0)
                {
                    var earliestStep = missingFields.Min(m => m.Step);
                    var fieldList = string.Join(", ", missingFields.Select(m => m.Field));

                    _logger.LogWarning(
                        "SubmitRegistrationAsync blocked: session {SessionId} reached step {LastCompletedStep} but is missing required fields: {MissingFields}",
                        session.SessionId, session.LastCompletedStep, fieldList);

                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message =
                            $"Some required details are missing ({fieldList}). Please go back to step {earliestStep} and re-save them before continuing.",
                        StepStatus = BuildStepStatus(session)
                    };
                }

                // Duplicate mobile check
                var existingUser = await _context.Users
     .FirstOrDefaultAsync(x =>
         x.MobileNumber == session.MobileNumber &&
         x.CountryCode == session.CountryCode &&
         x.UserType == UserType.Recruiter);

                if (existingUser != null)
                {
                    if (!existingUser.IsDeleted)
                    {
                        return new ReviewSubmitResponseDto
                        {
                            Success = false,
                            Message = "This mobile number is already registered."
                        };
                    }

                    if (existingUser.RecoveryExpiry.HasValue &&
                        existingUser.RecoveryExpiry > DateTime.UtcNow)
                    {
                        return new ReviewSubmitResponseDto
                        {
                            Success = false,
                            Message = "This account is scheduled for deletion. Please log in to recover it."
                        };
                    }
                }
                // Duplicate email check
                if (!string.IsNullOrWhiteSpace(session.CompanyEmail))
                {
                    var existingEmailUser = await _context.Users
        .FirstOrDefaultAsync(x =>
            x.Email == session.CompanyEmail);

                    if (existingEmailUser != null)
                    {
                        if (!existingEmailUser.IsDeleted)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = "This email is already registered."
                            };
                        }

                        if (existingEmailUser.RecoveryExpiry.HasValue &&
                            existingEmailUser.RecoveryExpiry > DateTime.UtcNow)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = "This account is scheduled for deletion. Please log in to recover it."
                            };
                        }
                    }
                }

                // Duplicate GSTIN check — employer_profiles.gstin has a
                // unique index, so a second registration reusing the same
                // GSTIN (e.g. a repeat/test submission, or another branch
                // of the same company registering separately) would
                // otherwise crash the insert with a raw Postgres
                // constraint error instead of a clean, actionable message.
                if (!string.IsNullOrWhiteSpace(session.Gstn))
                {
                    var gstinExists = await _context.EmployerProfiles.AnyAsync(x =>
                        x.Gstin == session.Gstn);

                    if (gstinExists)
                    {
                        return new ReviewSubmitResponseDto
                        {
                            Success = false,
                            Message = "An account with this GSTIN is already registered.",
                            StepStatus = BuildStepStatus(session)
                        };
                    }
                }

                // ── Recruiter membership plan payment ────────────────────────
                // Resolve the exact selected plan server-side.
                // Never trust price/discount information from the client.

                MembershipPlan? membershipPlan = null;
                Coupon? appliedCoupon = null;

                var discountAmountPaise = 0;
                var finalAmountPaise = 0;
                string? payPalCaptureId = null;

                var resolvedPlan = request.PlanId.HasValue
                    ? await _context.MembershipPlans
                        .AsNoTracking()
                        .FirstOrDefaultAsync(p =>
                            p.PlanId == request.PlanId.Value &&
                            p.PlanType == PlanType.Recruiter &&
                            p.IsActive)
                    : null;



                if (resolvedPlan != null)
                {
                    membershipPlan = resolvedPlan;

                    // ----------------------------------------------------------
                    // Original plan amount
                    // ----------------------------------------------------------

                    var originalAmountPaise = (int)Math.Round(
                        membershipPlan.Price * 100,
                        MidpointRounding.AwayFromZero);

                    discountAmountPaise = 0;
                    finalAmountPaise = originalAmountPaise;

                    // ----------------------------------------------------------
                    // Coupon validation
                    // ----------------------------------------------------------

                    if (!string.IsNullOrWhiteSpace(request.CouponCode))
                    {
                        var normalizedRegion = NormalizeMembershipRegion(request.Region);

                        var couponRequest = new ValidateCouponRequestDto
                        {
                            Code = request.CouponCode.Trim().ToUpperInvariant(),
                            PlanType = PlanType.Recruiter,
                            PlanId = membershipPlan.PlanId,
                            Region = normalizedRegion
                        };

                        var couponResult =
                            await _couponValidationService.ValidateCouponAsync(
                                couponRequest,
                                Guid.Empty);

                        if (!couponResult.IsValid)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = couponResult.Message,
                                StepStatus = BuildStepStatus(session)
                            };
                        }

                        if (!couponResult.CouponId.HasValue)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = "Coupon validation failed.",
                                StepStatus = BuildStepStatus(session)
                            };
                        }

                        appliedCoupon = await _context.Coupons
                            .FirstOrDefaultAsync(x =>
                                x.CouponId == couponResult.CouponId.Value &&
                                x.IsActive);

                        if (appliedCoupon == null)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = "Coupon is no longer available.",
                                StepStatus = BuildStepStatus(session)
                            };
                        }

                        discountAmountPaise = (int)Math.Round(
                            couponResult.DiscountAmount * 100,
                            MidpointRounding.AwayFromZero);

                        if (discountAmountPaise < 0)
                            discountAmountPaise = 0;

                        if (discountAmountPaise > originalAmountPaise)
                            discountAmountPaise = originalAmountPaise;

                        finalAmountPaise =
                            originalAmountPaise - discountAmountPaise;
                    }

                    // ----------------------------------------------------------
                    // Payment verification
                    // ----------------------------------------------------------

                    if (finalAmountPaise > 0 && !string.IsNullOrWhiteSpace(request.PayPalOrderId))
                    {
                        // ── PayPal path (outside India) ──────────────────────
                        ReviewSubmitResponseDto PayPalFail(string msg) => new()
                        {
                            Success = false,
                            Message = msg,
                            StepStatus = BuildStepStatus(session)
                        };

                        var expectedCurrency =
                            VisitorCountryService.CurrencyForRegion(membershipPlan.Region ?? string.Empty);

                        if (string.IsNullOrWhiteSpace(membershipPlan.Region) ||
                            string.Equals(membershipPlan.Region.Trim(), DefaultRecruiterMembershipRegion,
                                StringComparison.OrdinalIgnoreCase) ||
                            !VisitorCountryService.IsPayPalCurrency(expectedCurrency))
                        {
                            return PayPalFail("PayPal can't be used for the selected membership plan.");
                        }

                        PayPalCaptureResult capture;

                        try
                        {
                            capture = await _payPal.GetOrderAsync(request.PayPalOrderId);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "PayPal order lookup failed at submit. Order={OrderId}", request.PayPalOrderId);
                            return PayPalFail("We couldn't confirm your PayPal payment. Please try again.");
                        }

                        if (!capture.IsCompleted)
                            return PayPalFail("PayPal payment is not completed.");

                        if (!string.Equals(capture.CustomId, PayPalSessionRef(session.SessionId), StringComparison.Ordinal))
                            return PayPalFail("This PayPal payment does not belong to your registration.");

                        if (!string.Equals(capture.CapturedCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase) ||
                            capture.CapturedAmount is null ||
                            (int)Math.Round(capture.CapturedAmount.Value * 100, MidpointRounding.AwayFromZero) != finalAmountPaise)
                        {
                            _logger.LogError(
                                "PayPal membership amount mismatch. Order={OrderId} Capture={CaptureId} Expected={Expected} {Currency} Got={Got} {GotCurrency}. Needs manual refund.",
                                capture.OrderId, capture.CaptureId, finalAmountPaise / 100m, expectedCurrency,
                                capture.CapturedAmount, capture.CapturedCurrency);

                            return PayPalFail("Payment amount does not match the selected membership plan. Please contact support.");
                        }

                        if (string.IsNullOrWhiteSpace(capture.CaptureId))
                            return PayPalFail("PayPal payment could not be verified.");

                        var payPalAlreadyUsed = await _context.PaymentTransactions
                            .AnyAsync(t => t.PayPalCaptureId == capture.CaptureId && t.PaymentStatus == "Completed");

                        if (payPalAlreadyUsed)
                            return PayPalFail("This payment has already been used to complete a registration.");

                        payPalCaptureId = capture.CaptureId;
                    }
                    else if (finalAmountPaise > 0)
                    {
                        if (string.IsNullOrWhiteSpace(request.RazorpayPaymentId) ||
                            string.IsNullOrWhiteSpace(request.RazorpayOrderId) ||
                            string.IsNullOrWhiteSpace(request.RazorpaySignature))
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = "Payment verification failed.",
                                StepStatus = BuildStepStatus(session)
                            };
                        }

                        var paymentVerified = VerifyRazorpaySignature(
                            request.RazorpayOrderId,
                            request.RazorpayPaymentId,
                            request.RazorpaySignature);

                        if (!paymentVerified)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message = "Payment verification failed.",
                                StepStatus = BuildStepStatus(session)
                            };
                        }

                        // ------------------------------------------------------
                        // IMPORTANT:
                        // Fetch the Razorpay order and verify its actual amount.
                        // ------------------------------------------------------

                        var razorpayClient = new RazorpayClient(
                            _config["Razorpay:KeyId"],
                            _config["Razorpay:KeySecret"]);

                        var razorpayOrder =
                            razorpayClient.Order.Fetch(request.RazorpayOrderId);

                        var razorpayOrderAmountPaise =
                            Convert.ToInt32(razorpayOrder["amount"]);

                        if (razorpayOrderAmountPaise != finalAmountPaise)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message =
                                    "Payment amount does not match the selected membership plan.",
                                StepStatus = BuildStepStatus(session)
                            };
                        }

                        // ------------------------------------------------------
                        // Prevent payment replay
                        // ------------------------------------------------------

                        var paymentAlreadyUsed =
                            await _context.PaymentTransactions
                                .AnyAsync(t =>
                                    t.RazorpayPaymentId ==
                                        request.RazorpayPaymentId &&
                                    t.PaymentStatus == "Completed");

                        if (paymentAlreadyUsed)
                        {
                            return new ReviewSubmitResponseDto
                            {
                                Success = false,
                                Message =
                                    "This payment has already been used to complete a registration.",
                                StepStatus = BuildStepStatus(session)
                            };
                        }
                    }
                }
                else if (request.PlanId.HasValue)
                {
                    return new ReviewSubmitResponseDto
                    {
                        Success = false,
                        Message =
                            "Selected membership plan is no longer available. Please refresh and try again.",
                        StepStatus = BuildStepStatus(session)
                    };
                }
                else
                {
                    // Existing fallback for deployments where no membership
                    // plan has been configured yet.
                    _logger.LogWarning(
                        "SubmitRegistrationAsync: no active Recruiter MembershipPlan configured. Proceeding without membership payment. SessionId:{SessionId}",
                        session.SessionId);
                }

                var now = DateTime.UtcNow;

                // When the purchased membership ends (null = no validity set).
                // Credits granted below and any later top-ups expire on this date.
                DateTime? membershipExpiresAt =
                    membershipPlan != null && membershipPlan.ValidityMonths > 0
                        ? now.AddMonths(membershipPlan.ValidityMonths)
                        : (DateTime?)null;

                var membershipAmountPaise = membershipPlan != null
       ? (int)Math.Round(
           membershipPlan.Price * 100,
           MidpointRounding.AwayFromZero)
       : 0;

                // Reuse the values already calculated during
                // coupon validation above.
                var membershipDiscountAmountPaise = discountAmountPaise;

                var membershipFinalAmountPaise = finalAmountPaise;

                var membershipIsPaid =
      membershipPlan != null;


                // Create User
                var user = new User
                {
                    UserId = Guid.NewGuid(),
                    UserType = UserType.Recruiter,
                    MobileNumber = session.MobileNumber!,
                    CountryCode = session.CountryCode!,
                    Email = session.CompanyEmail,
                    PasswordHash = "N/A",
                    AccountStatus = AccountStatus.Pending,
                    KycStatus = KycStatus.Pending,
                    PaymentStatus = membershipIsPaid ? PaymentStatus.Paid : PaymentStatus.Unpaid,
                    CreatedAt = now,
                    UpdatedAt = now
                };

                _context.Users.Add(user);

                // Create Employer Profile
                var employer = new EmployerProfile
                {
                    EmployerId = Guid.NewGuid(),
                    UserId = user.UserId,

                    LegalName = session.LegalName!,
                    TradeName = session.TradeName,
                    CompanyDisplayName = session.CompanyDisplayName!,

                    BusinessType = session.BusinessType,

                    IndustryType = session.IndustryType,

                    NatureOfCompany = session.NatureOfCompany,
                    PlacesCandidatesInternationally = session.PlacesCandidatesInternationally,

                    // Persist Onshore/Offshore on the permanent profile so the
                    // candidate-facing company page can show the right licence.
                    CompanyLocationType = session.CompanyLocationType,

                    CompanySize =
                        !string.IsNullOrWhiteSpace(session.CompanySize)
                            ? Enum.Parse<CompanySize>(session.CompanySize, true)
                            : null,

                    Cin = session.Cin,

                    WebsiteUrl = session.WebsiteUrl,
                    CompanyLogoUrl = session.CompanyLogoUrl,
                    CompanyLogoPublicId = session.CompanyLogoPublicId,
                    GstRegistered = session.GstRegistered ?? false,
                    Gstin = session.Gstn,
                    Pan = session.Pan,
                    GstinRegistrationDate = session.GstnRegistrationDate,

                    State = session.State,
                    City = session.City!,
                    Pincode = session.Pincode!,
                    AddressLine1 = session.AddressLine1!,
                    AddressLine2 = session.AddressLine2,

                    Country = string.IsNullOrWhiteSpace(session.Country) ? "India" : session.Country,

                    ContactPersonName = session.ContactPersonName!,
                    Designation = session.Designation!,
                    ContactEmailPublic = session.CompanyEmail,
                    ContactPhone =
                        $"{session.CountryCode}{session.MobileNumber}",

                    CompanyDescription = session.CompanyDescription,


                    AccountStatus = AccountStatus.Pending,
                    SecurityDepositPaid = false,
                    ConsentTimestamp = now,

                    IsMember = membershipPlan != null,
                    MembershipPlanId = membershipPlan?.PlanId,
                    MembershipPurchasedAt = membershipPlan != null ? now : (DateTime?)null,
                    MembershipExpiresAt = membershipExpiresAt,

                    CreatedAt = now,
                    UpdatedAt = now
                };

                _context.EmployerProfiles.Add(employer);

                // ── Record the recruiter membership payment ──────────
                // Only when an actual paid plan was resolved & verified
                // above — mirrors CandidateAuthService.RegisterAsync's
                // PaymentTransaction write.
                if (membershipIsPaid)
                {
                    var registrationPaymentTransaction = new PaymentTransaction
                    {
                        TransactionId = Guid.NewGuid(),
                        UserId = user.UserId,
                        EmployerId = employer.EmployerId,

                        TransactionType = "RecruiterRegistration",

                        PackType = membershipPlan!.PlanName,

                        CreditQuantity = null,
                        ValidityMonths = null,

                        // Original plan price
                        AmountPaise = membershipAmountPaise,

                        // Coupon discount
                        DiscountAmountPaise = membershipDiscountAmountPaise,

                        GstAmountPaise = 0,

                        // Actual amount paid (Razorpay in INR paise, or PayPal in minor units of the plan currency)
                        TotalAmountPaise = membershipFinalAmountPaise,

                        PaymentMethod = payPalCaptureId != null ? "PayPal" : "Razorpay",

                        RazorpayOrderId = payPalCaptureId != null ? null : request.RazorpayOrderId,
                        RazorpayPaymentId = payPalCaptureId != null ? null : request.RazorpayPaymentId,

                        PayPalOrderId = payPalCaptureId != null ? request.PayPalOrderId : null,
                        PayPalCaptureId = payPalCaptureId,

                        PaymentStatus = "Completed",

                        CreatedAt = now
                    };

                    _context.PaymentTransactions.Add(registrationPaymentTransaction);

                    if (appliedCoupon != null)
                    {
                        appliedCoupon.UsedCount++;

                        _context.CouponRedemptions.Add(
                            new CouponRedemption
                            {
                                RedemptionId = Guid.NewGuid(),

                                CouponId = appliedCoupon.CouponId,

                                UserId = user.UserId,

                                PlanId = membershipPlan!.PlanId,

                                PaymentTransactionId =
                                    registrationPaymentTransaction.TransactionId,

                                CouponCode = appliedCoupon.Code,

                                OriginalAmountPaise =
                                    membershipAmountPaise,

                                DiscountAmountPaise =
                                    membershipDiscountAmountPaise,

                                FinalAmountPaise =
                                    membershipFinalAmountPaise,

                                RedeemedAt = now
                            });
                    }
                    // GST-compliant billing record — mirrors
                    // RecruiterCreditPlanService.VerifyPlanPaymentAsync so
                    // this shows up with an invoice on Admin ▸ Revenue
                    // instead of just credit-plan purchases. Safe to call
                    // here (no extra BeginTransactionAsync needed) since
                    // this whole method already runs inside the open
                    // `transaction` started above — the advisory lock
                    // inside GenerateInvoiceNumberAsync is scoped to it.
                    var invoiceNumber = await GenerateInvoiceNumberAsync();

                    _context.Invoices.Add(new JobPortal.Domain.Entities.Invoice
                    {
                        InvoiceId = Guid.NewGuid(),
                        TransactionId = registrationPaymentTransaction.TransactionId,
                        UserId = user.UserId,
                        InvoiceNumber = invoiceNumber,
                        InvoiceDate = DateOnly.FromDateTime(now),
                        InvoiceAmount = membershipFinalAmountPaise / 100,
                        InvoiceGst = 0,
                        InvoiceTotal = membershipFinalAmountPaise / 100,
                        InvoiceS3Url = null,
                        CreatedAt = now,
                        PaymentTransaction = registrationPaymentTransaction
                    });
                }

                // Copy registration documents to employer verification documents
                var sessionDocuments = await _context.RegistrationSessionDocuments
                    .Where(x => x.SessionId == session.SessionId && !x.IsDeleted)
                    .ToListAsync();


                foreach (var doc in sessionDocuments)
                {
                    _context.EmployerVerificationDocuments.Add(new EmployerVerificationDocument
                    {
                        DocumentId = Guid.NewGuid(),

                        EmployerId = employer.EmployerId,

                        DocumentTypeId = doc.DocumentTypeId,

                        DocumentNumber = doc.DocumentNumber,
                        IssuingAuthority = doc.IssuingAuthority,
                        IssueDate = doc.IssueDate,
                        ExpiryDate = doc.ExpiryDate,

                        FileName = doc.FileName,
                        FileUrl = doc.FileUrl,
                        PublicId = doc.PublicId,

                        CustomDocumentName = doc.CustomDocumentName,
                        Category = doc.Category,
                        UploadedAt = doc.UploadedAt,

                        Status = VerificationDocumentStatus.Pending,

                        VerifiedBy = null,
                        VerifiedAt = null,
                        Remarks = null,

                        IsDeleted = false,

                        DetectedDocumentType = doc.DetectedDocumentType,
                        AiConfidenceScore = doc.AiConfidenceScore,
                        ParsedDataJson = doc.ParsedDataJson
                    });
                }
                // Check whether all active standard documents (excluding "Other") were uploaded
                // Get all required document IDs
                var requiredDocumentIds = await _context.VerificationDocumentMasters
                    .Where(x => x.IsActive)
                    .Select(x => x.DocumentTypeId)
                    .ToListAsync();

                // Get uploaded standard document IDs from the session
                var uploadedDocumentIds = sessionDocuments
                    .Where(x => !x.IsDeleted && x.DocumentTypeId.HasValue)
                    .Select(x => x.DocumentTypeId!.Value)
                    .Distinct()
                    .ToList();

                bool hasAllRequiredDocuments =
                    requiredDocumentIds.All(id => uploadedDocumentIds.Contains(id));

                employer.ProfileCompletionScore =
                    ProfileCompletionHelper.CalculateProfileCompletionScore(
                        employer,
                        hasAllRequiredDocuments);



                // ── Create Wallet ─────────────────────────────────────
                // The wallet reflects the membership plan the recruiter
                // purchased: its name, its credits (InitialCredits) and its
                // validity. There is no automatic "Free Trial" grant any more.
                // A recruiter who registers without a plan starts with an
                // empty wallet.
                var creditsGranted = membershipPlan?.InitialCredits ?? 0;
                var grantPackageName = membershipPlan?.PlanName;
                var grantExpiresAt = membershipExpiresAt;

                _context.CreditWallets.Add(new CreditWallet
                {
                    Wallet_Id = Guid.NewGuid(),

                    EmployerId = employer.EmployerId,

                    CreditBalance = creditsGranted,

                    PackageName = grantPackageName,

                    PackExpiresAt = grantExpiresAt,

                    SharedWallet = true,

                    UpdatedAt = now
                });

                // Record the purchase in the plan-purchase ledger.
                // CreditWalletService.ReconcileWalletBalanceAsync recomputes
                // the wallet balance from this ledger on every read, so the
                // row is required or the credits above would be reset to 0.
                if (membershipPlan != null)
                {
                    _context.EmployerPlanPurchase.Add(new EmployerPlanPurchase
                    {
                        EmployerCreditPlanId = Guid.NewGuid(),
                        EmployerId = employer.EmployerId,
                        PlanId = Guid.Empty,
                        PlanName = membershipPlan.PlanName,
                        Credits = creditsGranted,
                        Price = membershipPlan.Price,
                        AssignedAt = now,
                        // No validity set on the plan = lifetime access.
                        ExpiresAt = grantExpiresAt ?? now.AddYears(50),
                        IsActive = true,
                        AssignedBy = user.UserId,
                    });
                }

                // ── Create Notification Settings ─────────────────────
                _context.EmployerNotificationSettings.Add(
                    new EmployerNotificationSetting
                    {
                        NotifPrefId = Guid.NewGuid(),
                        EmployerId = employer.EmployerId,

                        PrefEmailEnabled = true,
                        PrefPushEnabled = true,
                        PrefApplicantNotify = true,
                        PrefCreditExpiryEmail = true,
                        PrefJobStatusUpdates = true,
                        PrefSystemMessages = true,

                        FcmToken = null,
                        SessionTimeoutMinutes = 30
                    });

                // ── Mark session completed ───────────────────────────
                session.IsCompleted = true;
                session.CurrentStep = 5;
                session.LastCompletedStep = 5;

                // Save everything
                await _context.SaveChangesAsync();

                await transaction.CommitAsync();

                _logger.LogInformation(
                    "Recruiter registered successfully. EmployerId:{EmployerId}, IP:{IP}",
                    employer.EmployerId,
                    ipAddress);

                var requiresDeposit = !(session.GstRegistered ?? false);

                return new ReviewSubmitResponseDto
                {
                    Success = true,

                    Message = requiresDeposit
                        ? "Registration submitted. Please pay ₹2,000 security deposit to activate."
                        : "Registration submitted. Your account is under review.",

                    EmployerId = employer.EmployerId,

                    AccountStatus = AccountStatus.Pending.ToString(),

                    RequiresSecurityDeposit = requiresDeposit,

                    SecurityDepositAmountRs =
                        requiresDeposit
                            ? 2000
                            : null,

                    NextStep =
                        requiresDeposit
                            ? "pay_deposit"
                            : "start_trial",

                    RegistrationCompleted = true,

                    StepStatus = BuildStepStatus(session),

                    MembershipPlanId = membershipPlan?.PlanId,
                    MembershipPlanName = membershipPlan?.PlanName
                };
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();

                _logger.LogError(
                    ex,
                    "Submit registration failed. IP:{IP}",
                    ipAddress);

                return new ReviewSubmitResponseDto
                {
                    Success = false,
                    Message =
                        ex.InnerException?.InnerException?.Message
                        ?? ex.InnerException?.Message
                        ?? ex.Message
                };
            }
        });
    }

    // ════════════════════════════════════════════════
    // RESUME — get current progress from DB
    // ════════════════════════════════════════════════
    public async Task<ResumeSessionResponseDto> ResumeSessionAsync(string sessionId)
    {
        try
        {
            var session = await GetValidSessionAsync(sessionId);

            if (session == null)
            {
                return new ResumeSessionResponseDto
                {
                    Success = false,
                    Message = "Session not found or expired."
                };
            }

            // Load uploaded registration documents
            var uploadedDocuments = await _context.RegistrationSessionDocuments
                .Where(x =>
                    x.SessionId == session.SessionId &&
                    !x.IsDeleted)
                .OrderBy(x => x.UploadedAt)
                .ToListAsync();

            return new ResumeSessionResponseDto
            {
                Success = true,

                Message = session.IsCompleted
                    ? "Registration already completed."
                    : $"Resume from Step {Math.Min(session.LastCompletedStep + 1, 5)}.",

                StepStatus = BuildStepStatus(session),

                // STEP 1
                Step1Data = new GstCheckResponseDto
                {
                    Success = true,
                    GstRegistered = session.GstRegistered ?? false,
                    IndustryType = session.IndustryType ?? "",
                    RegistrationSessionId = session.SessionId.ToString()
                },

                // STEP 2
                Step2Data = session.LastCompletedStep >= 2
                    ? new ResumeCompanyDetailsDto
                    {
                        LegalName = session.LegalName,
                        TradeName = session.TradeName,
                        CompanyDisplayName = session.CompanyDisplayName,

                        BusinessType = session.BusinessType,
                        CompanySize = session.CompanySize,

                        Cin = session.Cin,

                        Gstn = session.Gstn,
                        Pan = session.Pan,
                        GstnRegistrationDate = session.GstnRegistrationDate,

                        IndustryType = session.IndustryType,

                        State = session.State,
                        City = session.City,
                        Country = session.Country,
                        Pincode = session.Pincode,

                        AddressLine1 = session.AddressLine1,
                        AddressLine2 = session.AddressLine2,

                        WebsiteUrl = session.WebsiteUrl,
                        CompanyLogoUrl = session.CompanyLogoUrl
                    }
                    : null,

                // STEP 3
                Step3Data = session.LastCompletedStep >= 3
                    ? new ResumeContactDetailsDto
                    {
                        ContactPersonName = session.ContactPersonName,
                        Designation = session.Designation,
                        ContactPersonEmail = session.ContactPersonEmail,
                        CompanyEmail = session.CompanyEmail,

                        CountryCode = session.CountryCode,
                        MobileNumber = session.MobileNumber,

                        CompanyDescription = session.CompanyDescription,

                        MobileVerified = session.MobileVerified,
                        CompanyEmailVerified = session.CompanyEmailVerified
                    }
                    : null,

                // STEP 4
                Step4Data = session.LastCompletedStep >= 4
                    ? new ResumeLicenceDetailsDto
                    {
                        Documents = uploadedDocuments.Select(d => new ResumeRegistrationDocumentDto
                        {
                            DocumentTypeId = d.DocumentTypeId,

                            DocumentName =
                                d.CustomDocumentName ??
                                d.DetectedDocumentType ??
                                "Custom Document",

                            Category = d.Category,

                            FileUrl = d.FileUrl,

                            Status = "Uploaded"
                        }).ToList()
                    }
                    : null
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Resume session error. SessionId:{SessionId}",
                sessionId);

            return new ResumeSessionResponseDto
            {
                Success = false,
                Message =
                    ex.InnerException?.InnerException?.Message
                    ?? ex.InnerException?.Message
                    ?? ex.Message
            };
        }
    }



    // ── Private Helpers ───────────────────────────────────
    // Step 3 (Contact & OTP) is complete once BOTH email and mobile are
    // verified. LastCompletedStep is normally advanced by the verify calls, but
    // it can be left behind (e.g. the two verifications saved at the same time
    // and each saw the other as unverified). Trust the verification flags and
    // repair the counter so later steps are not blocked.
    private async Task EnsureStep3CompletedAsync(RegistrationSession session)
    {
        if (session.LastCompletedStep < 3 &&
            session.MobileVerified &&
            session.CompanyEmailVerified)
        {
            session.LastCompletedStep = 3;

            if (session.CurrentStep < 4)
                session.CurrentStep = 4;

            await _context.SaveChangesAsync();
        }
    }

    private async Task<RegistrationSession?> GetValidSessionAsync(string sessionId)
    {
        if (!Guid.TryParse(sessionId, out var parsedId))
            return null;

        var session = await _context.RegistrationSessions
            .FirstOrDefaultAsync(s =>
                s.SessionId == parsedId &&
                !s.IsCompleted &&
                s.ExpiresAt > DateTime.UtcNow);

        return session;
    }

    private static StepStatusDto BuildStepStatus(RegistrationSession session)
    {
        var stepNames = new Dictionary<int, string>
        {
            { 1, "GST Check" },
            { 2, "Company Details" },
            { 3, "Contact & OTP" },
            { 4, "Licences" },
            { 5, "Review & Submit" }
        };

        var completed = Enumerable.Range(1, session.LastCompletedStep)
            .Select(i => stepNames[i])
            .ToList();

        var nextStepNum = session.LastCompletedStep + 1;

        return new StepStatusDto
        {
            CurrentStep = session.CurrentStep,
            LastCompletedStep = session.LastCompletedStep,
            TotalSteps = 5,
            SessionId = session.SessionId.ToString(),
            CompletedSteps = completed,
            NextStep =
    session.IsCompleted
        ? "Completed"
        : nextStepNum <= 5
            ? stepNames[nextStepNum]
            : "Submit",
            CanResume = !session.IsCompleted,
            ExpiresAt = session.ExpiresAt,
            MobileVerified = session.MobileVerified,
            CompanyEmailVerified = session.CompanyEmailVerified
        };
    }



    private static string MaskMobile(string mobile)
    {
        if (mobile.Length <= 4) return "****";
        return new string('*', mobile.Length - 4) + mobile[^4..];
    }

    private static string GenerateOtp()
    {
        var random = new Random();

        return random.Next(100000, 999999).ToString();
    }

    private static RegistrationDocumentTypeDto Map(
    VerificationDocumentMaster doc)
    {
        return new RegistrationDocumentTypeDto
        {
            DocumentTypeId = doc.DocumentTypeId,
            DocumentName = doc.DocumentName,
            Category = doc.Category,
            IsMandatory = doc.IsMandatory &&
                !JobPortal.Domain.Common.LicenceDocumentCodes.IsLicence(doc.Code, doc.DocumentName),
            AllowMultipleUploads = doc.AllowMultipleUploads,
            AllowCustomDocument = doc.AllowCustomDocument,
            RequiresVerification = doc.RequiresVerification,
            DisplayOrder = doc.DisplayOrder
        };
    }


    // ============================================================
    // MASTER DROPDOWNS
    // Industry Type → Trade Category
    // ============================================================

    public async Task<List<NamedListItemDto>> GetTradeCategoriesByIndustryAsync(
      Guid registrationIndustryId)
    {
        return await _context.HomepageTradeCategories
            .AsNoTracking()
            .Where(x =>
                x.RegistrationIndustryId == registrationIndustryId &&
                x.IsActive)
            .OrderBy(x => x.DisplayOrder)
            .Select(x => new NamedListItemDto
            {
                Id = x.TradeCategoryId,
                Name = x.Name,
                DisplayOrder = x.DisplayOrder,
                IsActive = x.IsActive
            })
            .ToListAsync();
    }


    // ============================================================
    // MASTER DROPDOWNS
    // Trade Category → SubTrade
    // ============================================================

    public async Task<List<NamedListItemDto>> GetSubTradesByTradeCategoryAsync(
        Guid tradeCategoryId)
    {
        return await _context.HomepageSubTrades
            .AsNoTracking()
            .Where(x =>
                x.TradeCategoryId == tradeCategoryId &&
                x.IsActive)
            .OrderBy(x => x.DisplayOrder)
            .Select(x => new NamedListItemDto
            {
                Id = x.SubTradeId,
                Name = x.Name,
                DisplayOrder = x.DisplayOrder,
                IsActive = x.IsActive
            })
            .ToListAsync();
    }

    public async Task<RecruiterSuggestionResponseDto> SubmitSuggestionAsync(
    RecruiterSuggestionRequestDto request,
    Guid? submittedByUserId,
    params string[] allowedFields)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.SuggestedName))
                return new RecruiterSuggestionResponseDto { Success = false, Message = "SuggestedName is required." };

            var field = request.Field?.Trim() ?? string.Empty;

            _logger.LogInformation(
    "SUGGESTION REQUEST: Field=[{Field}], SuggestedName=[{SuggestedName}], RegistrationIndustryId=[{RegistrationIndustryId}], TradeCategoryId=[{TradeCategoryId}]",
    field,
    request.SuggestedName,
    request.RegistrationIndustryId,
    request.TradeCategoryId
);
            var isAllowed = allowedFields.Any(f => string.Equals(f, field, StringComparison.OrdinalIgnoreCase));
            if (!isAllowed || !FieldMap.TryGetValue(field, out var type))
            {
                return new RecruiterSuggestionResponseDto
                {
                    Success = false,
                    Message = $"Field must be one of: {string.Join(", ", allowedFields)}."
                };
            }

            var suggestedName = request.SuggestedName.Trim();

            // Skip a duplicate pending suggestion for the same field + name
            // instead of piling up near-identical rows in the admin inbox.
            var alreadyPending = await _context.HomepageSuggestions.AnyAsync(s =>
                s.Type == type &&
                s.Status == HomepageSuggestionStatus.Pending &&
                s.SuggestedName.ToLower() == suggestedName.ToLower());

            if (alreadyPending)
            {
                return new RecruiterSuggestionResponseDto
                {
                    Success = true,
                    Message = "This has already been suggested and is pending admin review."
                };
            }

            var entity = new HomepageSuggestion
            {
                SuggestionId = Guid.NewGuid(),
                Type = type,
                SuggestedName = suggestedName,
                Note = request.Note,

                SubmittedByUserId = submittedByUserId,
                SubmittedByName = request.SubmittedByName,
                SubmittedByEmail = request.SubmittedByEmail,

                // Parent hierarchy
                RegistrationIndustryId = request.RegistrationIndustryId,
                TradeCategoryId = request.TradeCategoryId,

                Status = HomepageSuggestionStatus.Pending,
                CreatedAt = DateTime.UtcNow
            };

            _context.HomepageSuggestions.Add(entity);
            await _context.SaveChangesAsync();

            return new RecruiterSuggestionResponseDto
            {
                Success = true,
                Message = "Thanks! Your suggestion has been submitted for review.",
                SuggestionId = entity.SuggestionId
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RecruiterHomepageService.SubmitSuggestionAsync failed.");
            return new RecruiterSuggestionResponseDto
            {
                Success = false,
                Message = "An error occurred while submitting your suggestion."
            };
        }
    }

    // ------------------------------------------------------------------
    // Employer document upload: accept PDF and common image formats.
    // Browsers/phones often send an empty or generic content type
    // (e.g. application/octet-stream for .heic), so the file extension
    // is checked as well as the content type.
    // ------------------------------------------------------------------
    private static readonly HashSet<string> AllowedDocumentExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".jpg", ".jpeg", ".png", ".webp",
            ".gif", ".bmp", ".tif", ".tiff", ".heic", ".heif"
        };

    private static bool IsAllowedDocumentFile(IFormFile file)
    {
        var ext = Path.GetExtension(file.FileName ?? string.Empty);
        if (!string.IsNullOrEmpty(ext) && AllowedDocumentExtensions.Contains(ext))
            return true;

        var type = (file.ContentType ?? string.Empty).ToLowerInvariant();
        return type == "application/pdf" || type.StartsWith("image/");
    }
}