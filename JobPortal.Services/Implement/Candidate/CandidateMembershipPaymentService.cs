using System.Security.Cryptography;
using System.Text;
using JobPortal.Application.DTOs.Admin.Coupons;
using JobPortal.Application.DTOs.Candidate.Auth;
using JobPortal.Domain.Entities;
using JobPortal.Domain.Enums.common;
using JobPortal.Infrastructure.Persistence;
using JobPortal.Services.IImplement.ICoupon;
using JobPortal.Services.Implement.Public;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JobPortal.Services.Implement.Candidate;

/// <summary>
/// Candidate membership (registration fee) payments.
///
/// Registration can be free OR paid. A candidate may pay while registering (see the
/// "Payment during registration" section); if they don't, the fee is collected when a
/// logged-in candidate tries to apply for a job and has not paid yet:
///
///   India           -> Razorpay (INR)
///   Outside India   -> PayPal   (currency of the visitor's pricing region)
///
/// The gateway is decided by the server from the visitor's IP (see
/// <see cref="VisitorCountryService"/>); nothing in here trusts a client-supplied
/// amount, currency or gateway.
///
/// Flow (all endpoints are authenticated, the candidate comes from the JWT):
///   1. GetStatusAsync                 -> is payment needed, which gateway, how much.
///   2. CreateRazorpayOrderAsync   or  CreatePayPalOrderAsync + CapturePayPalOrderAsync
///   3. ActivateMembershipAsync        -> re-verifies the payment with the gateway and
///                                        our own plan price, records the transaction /
///                                        coupon redemption / invoice and flips
///                                        IsMember. Only then can the candidate apply.
/// </summary>
public sealed class CandidateMembershipPaymentService
{
    public const string GatewayRazorpay = "Razorpay";
    public const string GatewayPayPal = "PayPal";

    // Kept as "CandidateRegistration" so existing admin revenue / invoice reports that
    // filter on this transaction type keep working for the new apply-time payment too.
    public const string MembershipTransactionType = "CandidateRegistration";

    private const string IndiaRegion = "in";

    private readonly AppDbContext _context;
    private readonly ICouponValidationService _couponValidationService;
    private readonly PayPalPaymentService _payPal;
    private readonly IConfiguration _config;
    private readonly ILogger<CandidateMembershipPaymentService> _logger;

    public CandidateMembershipPaymentService(
        AppDbContext context,
        ICouponValidationService couponValidationService,
        PayPalPaymentService payPal,
        IConfiguration config,
        ILogger<CandidateMembershipPaymentService> logger)
    {
        _context = context;
        _couponValidationService = couponValidationService;
        _payPal = payPal;
        _config = config;
        _logger = logger;
    }

    // ════════════════════════════════════════════════════════════
    // Membership state
    // ════════════════════════════════════════════════════════════

    /// <summary>
    /// True when the candidate has already paid the registration fee.
    /// IsMember is the source of truth; a completed membership transaction is also
    /// accepted so candidates who paid under the old "pay at registration" flow are
    /// never asked to pay again, even if their IsMember flag was never set.
    /// </summary>
    public async Task<bool> HasMembershipAsync(Guid candidateId)
    {
        var isMember = await _context.CandidateProfiles
            .AsNoTracking()
            .Where(c => c.CandidateId == candidateId)
            .Select(c => c.IsMember)
            .FirstOrDefaultAsync();

        if (isMember)
            return true;

        return await _context.PaymentTransactions
            .AsNoTracking()
            .AnyAsync(t =>
                t.CandidateId == candidateId &&
                t.TransactionType == MembershipTransactionType &&
                t.PaymentStatus == "Completed");
    }

    /// <summary>
    /// Tells the frontend whether it must show the payment popup, and with which
    /// gateway / plan / price. Nothing here is trusted later: the order and the
    /// activation re-derive everything on the server.
    /// </summary>
    public async Task<CandidateMembershipStatusDto> GetStatusAsync(
        Guid candidateId,
        VisitorCountryResult? visitor)
    {
        try
        {
            if (await HasMembershipAsync(candidateId))
            {
                return new CandidateMembershipStatusDto
                {
                    Success = true,
                    IsMember = true,
                    PaymentRequired = false,
                    Message = "Membership is active."
                };
            }

            return await BuildPaymentStatusAsync(
                visitor,
                "Registration payment is required to apply for jobs.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate GetStatusAsync error. CandidateId={CandidateId}", candidateId);

            return new CandidateMembershipStatusDto
            {
                Success = false,
                Message = "Could not load membership status. Please try again."
            };
        }
    }

    /// <summary>
    /// Gateway / plan / price for a visitor who has no account yet (the optional payment
    /// step of registration). Anonymous: nothing candidate-specific is read.
    /// PaymentRequired is false because paying during registration is optional.
    /// </summary>
    public async Task<CandidateMembershipStatusDto> GetRegistrationPaymentStatusAsync(
        VisitorCountryResult? visitor)
    {
        try
        {
            var status = await BuildPaymentStatusAsync(
                visitor,
                "Pay now to activate your membership, or skip and pay when you first apply for a job.");

            status.PaymentRequired = false;

            return status;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate GetRegistrationPaymentStatusAsync error.");

            return new CandidateMembershipStatusDto
            {
                Success = false,
                Message = "Could not load payment details. Please try again."
            };
        }
    }

    private async Task<CandidateMembershipStatusDto> BuildPaymentStatusAsync(
        VisitorCountryResult? visitor,
        string message)
    {
        {
            // Same rule as the order endpoints: Razorpay unless another country was
            // positively detected, so a geolocation outage doesn't block Indian candidates.
            var gateway = visitor?.PaymentGateway ?? GatewayRazorpay;
            var region = gateway == GatewayRazorpay
                ? IndiaRegion
                : (visitor?.Region ?? string.Empty).Trim().ToLowerInvariant();

            var plan = region.Length == 0 ? null : await FindActivePlanAsync(region);

            if (plan == null)
            {
                return new CandidateMembershipStatusDto
                {
                    Success = false,
                    IsMember = false,
                    PaymentRequired = true,
                    PaymentGateway = gateway,
                    Message = "Candidate membership is not available for your region right now."
                };
            }

            return new CandidateMembershipStatusDto
            {
                Success = true,
                IsMember = false,
                PaymentRequired = true,
                PaymentGateway = gateway,
                PlanId = plan.PlanId,
                PlanName = plan.PlanName,
                Amount = plan.Price,
                Currency = gateway == GatewayRazorpay
                    ? "INR"
                    : VisitorCountryService.CurrencyForRegion(plan.Region),
                Region = plan.Region,
                Message = message
            };
        }
    }

    // ════════════════════════════════════════════════════════════
    // Razorpay — create order (India)
    // ════════════════════════════════════════════════════════════

    public async Task<CreateCandidateOrderResponseDto> CreateRazorpayOrderAsync(
        Guid candidateId,
        string? couponCode)
    {
        CreateCandidateOrderResponseDto Fail(string message) =>
            new() { Success = false, PaymentGateway = GatewayRazorpay, Message = message };

        try
        {
            var userId = await ResolveUserIdAsync(candidateId);

            if (userId == Guid.Empty)
                return Fail("Candidate profile not found.");

            if (await HasMembershipAsync(candidateId))
                return Fail("Your membership is already active.");

            return await BuildRazorpayOrderAsync(userId, couponCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate CreateRazorpayOrderAsync error. CandidateId={CandidateId}", candidateId);
            return Fail("Payment gateway error. Please try again.");
        }
    }

    /// <summary>Razorpay order for a visitor who is registering (no account yet).</summary>
    public Task<CreateCandidateOrderResponseDto> CreateRegistrationRazorpayOrderAsync(
        string? couponCode) =>
        BuildRazorpayOrderAsync(Guid.Empty, couponCode);

    private async Task<CreateCandidateOrderResponseDto> BuildRazorpayOrderAsync(
        Guid couponUserId,
        string? couponCode)
    {
        CreateCandidateOrderResponseDto Fail(string message) =>
            new() { Success = false, PaymentGateway = GatewayRazorpay, Message = message };

        try
        {
            // India pricing region is fixed; never take it from the client.
            var plan = await FindActivePlanAsync(IndiaRegion);

            if (plan == null)
                return Fail("Candidate membership is not available right now. Please try again later.");

            if (plan.Price <= 0)
                return Fail("This membership plan doesn't require payment.");

            var originalAmount = plan.Price;
            decimal discountAmount = 0;
            string? appliedCouponCode = null;

            if (!string.IsNullOrWhiteSpace(couponCode))
            {
                var couponResult = await _couponValidationService.ValidateCouponAsync(
                    new ValidateCouponRequestDto
                    {
                        Code = couponCode.Trim(),
                        PlanType = PlanType.Candidate,
                        PlanId = plan.PlanId,
                        Region = plan.Region
                    },
                    couponUserId);

                if (!couponResult.IsValid)
                    return Fail(couponResult.Message);

                discountAmount = Math.Clamp(couponResult.DiscountAmount, 0, originalAmount);
                appliedCouponCode = couponResult.CouponCode;
            }

            var finalAmount = originalAmount - discountAmount;
            var finalMinor = ToMinor(finalAmount);

            if (finalMinor <= 0)
                return Fail("The final payment amount must be greater than zero.");

            var client = new Razorpay.Api.RazorpayClient(
                _config["Razorpay:KeyId"],
                _config["Razorpay:KeySecret"]);

            var options = new Dictionary<string, object>
            {
                { "amount", finalMinor },
                { "currency", "INR" },
                { "receipt", $"CANDMEM-{plan.PlanId.ToString("N")[..12]}" }
            };

            Razorpay.Api.Order order = client.Order.Create(options);

            return new CreateCandidateOrderResponseDto
            {
                Success = true,
                PaymentGateway = GatewayRazorpay,
                OrderId = order["id"].ToString(),
                RazorpayKeyId = _config["Razorpay:KeyId"] ?? string.Empty,
                Currency = "INR",
                PlanId = plan.PlanId,
                PlanName = plan.PlanName,
                Amount = originalAmount,
                AmountPaise = ToMinor(originalAmount),
                DiscountAmount = discountAmount,
                DiscountAmountPaise = ToMinor(discountAmount),
                FinalAmount = finalAmount,
                FinalAmountPaise = finalMinor,
                CouponCode = appliedCouponCode,
                Message = "Order created successfully."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate BuildRazorpayOrderAsync error.");
            return Fail("Payment gateway error. Please try again.");
        }
    }

    // ════════════════════════════════════════════════════════════
    // PayPal — create order (visitors outside India)
    // ════════════════════════════════════════════════════════════

    /// <summary>
    /// The credential a PayPal order is bound to (custom_id on the order). For the
    /// apply-time payment that is the logged-in candidate's own user id, so an order
    /// created by one candidate can never be used to activate another. Hashed so the
    /// raw value is never sent to PayPal.
    /// </summary>
    public static string PayPalRef(string bindingSecret)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(bindingSecret));
        return "candmem-" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private static string MembershipBindingSecret(Guid userId) =>
        $"candidate-membership:{userId:N}";

    // Before the account exists there is no user id, so a registration-time PayPal order
    // is bound to the credential the registrant holds (OtpToken / social access token).
    private static string RegistrationBindingSecret(string credential) =>
        $"candidate-registration:{credential}";

    public async Task<CreateCandidateOrderResponseDto> CreatePayPalOrderAsync(
        Guid candidateId,
        string? couponCode,
        string visitorRegion)
    {
        CreateCandidateOrderResponseDto Fail(string message) =>
            new() { Success = false, PaymentGateway = GatewayPayPal, Message = message };

        try
        {
            var userId = await ResolveUserIdAsync(candidateId);

            if (userId == Guid.Empty)
                return Fail("Candidate profile not found.");

            if (await HasMembershipAsync(candidateId))
                return Fail("Your membership is already active.");

            return await BuildPayPalOrderAsync(
                userId,
                MembershipBindingSecret(userId),
                couponCode,
                visitorRegion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate CreatePayPalOrderAsync error. CandidateId={CandidateId}", candidateId);
            return Fail("Payment gateway error. Please try again.");
        }
    }

    /// <summary>
    /// PayPal order for a visitor who is registering (no account yet). The order is bound
    /// to the registration credential (OtpToken / social access token) the caller holds.
    /// </summary>
    public Task<CreateCandidateOrderResponseDto> CreateRegistrationPayPalOrderAsync(
        string bindingCredential,
        string? couponCode,
        string visitorRegion) =>
        BuildPayPalOrderAsync(
            Guid.Empty,
            RegistrationBindingSecret(bindingCredential),
            couponCode,
            visitorRegion);

    private async Task<CreateCandidateOrderResponseDto> BuildPayPalOrderAsync(
        Guid couponUserId,
        string bindingSecret,
        string? couponCode,
        string visitorRegion)
    {
        CreateCandidateOrderResponseDto Fail(string message) =>
            new() { Success = false, PaymentGateway = GatewayPayPal, Message = message };

        try
        {
            // Region comes from the server-side IP lookup, not the client.
            var region = (visitorRegion ?? string.Empty).Trim().ToLowerInvariant();

            if (region.Length == 0 || region == IndiaRegion)
                return Fail("PayPal is not available for payments from India.");

            var plan = await FindActivePlanAsync(region);

            if (plan == null)
                return Fail("Candidate membership is not available for your region right now.");

            var currency = VisitorCountryService.CurrencyForRegion(plan.Region);

            if (!VisitorCountryService.IsPayPalCurrency(currency))
            {
                _logger.LogError(
                    "Candidate plan {PlanId} (region {Region}) is priced in {Currency}, which PayPal can't settle.",
                    plan.PlanId, plan.Region, currency);

                return Fail("This plan can't be paid with PayPal. Please contact support.");
            }

            if (plan.Price <= 0)
                return Fail("This membership plan doesn't require payment.");

            var originalAmount = plan.Price;
            decimal discountAmount = 0;
            string? appliedCouponCode = null;

            if (!string.IsNullOrWhiteSpace(couponCode))
            {
                var couponResult = await _couponValidationService.ValidateCouponAsync(
                    new ValidateCouponRequestDto
                    {
                        Code = couponCode.Trim(),
                        PlanType = PlanType.Candidate,
                        PlanId = plan.PlanId,
                        Region = plan.Region
                    },
                    couponUserId);

                if (!couponResult.IsValid)
                    return Fail(couponResult.Message);

                discountAmount = Math.Clamp(couponResult.DiscountAmount, 0, originalAmount);
                appliedCouponCode = couponResult.CouponCode;
            }

            var finalAmount = originalAmount - discountAmount;

            if (ToMinor(finalAmount) <= 0)
                return Fail("The final payment amount must be greater than zero.");

            var order = await _payPal.CreateOrderAsync(
                finalAmount,
                currency,
                PayPalRef(bindingSecret));

            return new CreateCandidateOrderResponseDto
            {
                Success = true,
                PaymentGateway = GatewayPayPal,
                PayPalOrderId = order.OrderId,
                PayPalClientId = _config["PayPal:ClientId"],
                Currency = currency,
                PlanId = plan.PlanId,
                PlanName = plan.PlanName,
                Amount = originalAmount,
                AmountPaise = ToMinor(originalAmount),
                DiscountAmount = discountAmount,
                DiscountAmountPaise = ToMinor(discountAmount),
                FinalAmount = finalAmount,
                FinalAmountPaise = ToMinor(finalAmount),
                CouponCode = appliedCouponCode,
                Message = "Order created successfully."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate BuildPayPalOrderAsync error.");
            return Fail("Payment gateway error. Please try again.");
        }
    }

    // ════════════════════════════════════════════════════════════
    // PayPal — capture the approved order
    // ════════════════════════════════════════════════════════════

    public async Task<CaptureCandidatePayPalResponseDto> CapturePayPalOrderAsync(
        Guid candidateId,
        string payPalOrderId)
    {
        CaptureCandidatePayPalResponseDto Fail(string message) =>
            new() { Success = false, Message = message, PayPalOrderId = payPalOrderId };

        try
        {
            if (string.IsNullOrWhiteSpace(payPalOrderId))
                return Fail("PayPalOrderId is required.");

            var userId = await ResolveUserIdAsync(candidateId);

            if (userId == Guid.Empty)
                return Fail("Candidate profile not found.");

            return await CaptureBoundPayPalOrderAsync(
                payPalOrderId,
                MembershipBindingSecret(userId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate CapturePayPalOrderAsync error. Order={OrderId}", payPalOrderId);
            return Fail("We couldn't confirm your PayPal payment. If money was deducted, contact support with your PayPal order reference.");
        }
    }

    /// <summary>Capture the approved PayPal order of a visitor who is registering.</summary>
    public async Task<CaptureCandidatePayPalResponseDto> CaptureRegistrationPayPalOrderAsync(
        string payPalOrderId,
        string bindingCredential)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(payPalOrderId))
                return new() { Success = false, Message = "PayPalOrderId is required.", PayPalOrderId = payPalOrderId };

            return await CaptureBoundPayPalOrderAsync(
                payPalOrderId,
                RegistrationBindingSecret(bindingCredential));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate CaptureRegistrationPayPalOrderAsync error. Order={OrderId}", payPalOrderId);

            return new()
            {
                Success = false,
                PayPalOrderId = payPalOrderId,
                Message = "We couldn't confirm your PayPal payment. If money was deducted, contact support with your PayPal order reference."
            };
        }
    }

    private async Task<CaptureCandidatePayPalResponseDto> CaptureBoundPayPalOrderAsync(
        string payPalOrderId,
        string bindingSecret)
    {
        CaptureCandidatePayPalResponseDto Fail(string message) =>
            new() { Success = false, Message = message, PayPalOrderId = payPalOrderId };

        {
            // The order must have been created for THIS candidate / registration.
            var existing = await _payPal.GetOrderAsync(payPalOrderId);

            if (!string.Equals(
                    existing.CustomId,
                    PayPalRef(bindingSecret),
                    StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Candidate PayPal capture refused: order {OrderId} was not created for this account.",
                    payPalOrderId);

                return Fail("This PayPal order does not belong to your account.");
            }

            var capture = existing.IsCompleted
                ? existing
                : await _payPal.CaptureOrderAsync(payPalOrderId);

            if (!capture.IsCompleted)
            {
                _logger.LogWarning(
                    "Candidate PayPal capture not completed. Order={OrderId} Status={Status}/{CaptureStatus}",
                    payPalOrderId, capture.Status, capture.CaptureStatus);

                return Fail("PayPal has not completed this payment. If money was deducted, contact support with your PayPal order reference.");
            }

            // Amount / currency / plan are verified again when the membership is activated.
            return new CaptureCandidatePayPalResponseDto
            {
                Success = true,
                Captured = true,
                PayPalOrderId = payPalOrderId,
                Message = "Payment captured."
            };
        }
    }

    // ════════════════════════════════════════════════════════════
    // Activate the membership after a successful payment
    // ════════════════════════════════════════════════════════════

    /// <summary>
    /// Verifies the payment with the gateway (and against OUR plan price), then, in one
    /// database transaction, records the PaymentTransaction / coupon redemption /
    /// invoice and marks the candidate as a member. Safe to call twice: an already
    /// active membership returns success without recording anything again.
    /// </summary>
    public async Task<ActivateCandidateMembershipResponseDto> ActivateMembershipAsync(
        Guid candidateId,
        ActivateCandidateMembershipRequestDto request)
    {
        ActivateCandidateMembershipResponseDto Fail(string message) =>
            new() { Success = false, IsMember = false, Message = message };

        try
        {
            var profile = await _context.CandidateProfiles
                .Include(c => c.User)
                .FirstOrDefaultAsync(c => c.CandidateId == candidateId);

            if (profile == null)
                return Fail("Candidate profile not found.");

            var user = profile.User;

            // Retry / double-click after a successful payment: nothing more to do.
            if (await HasMembershipAsync(candidateId))
                return AlreadyActive(profile);

            var hasPayPalPayment = !string.IsNullOrWhiteSpace(request.PayPalOrderId);

            var hasRazorpayPayment =
                !string.IsNullOrWhiteSpace(request.RazorpayPaymentId) &&
                !string.IsNullOrWhiteSpace(request.RazorpayOrderId) &&
                !string.IsNullOrWhiteSpace(request.RazorpaySignature);

            if (!hasPayPalPayment && !hasRazorpayPayment)
                return Fail("Payment verification failed.");

            // Never trust the price from the frontend: plan, coupon, amount and currency
            // are re-derived from the database and checked against what the gateway says
            // was actually paid. A PayPal order is bound to this candidate's user id.
            var payment = await VerifyPaymentAsync(
                new CandidatePaymentProof
                {
                    PlanId = request.PlanId,
                    CouponCode = request.CouponCode,
                    RazorpayOrderId = request.RazorpayOrderId,
                    RazorpayPaymentId = request.RazorpayPaymentId,
                    RazorpaySignature = request.RazorpaySignature,
                    PayPalOrderId = request.PayPalOrderId,
                    BindingSecret = MembershipBindingSecret(user.UserId)
                },
                user.UserId);

            if (!payment.Success)
                return Fail(payment.Message);

            // Everything from here must succeed together: transaction, coupon
            // redemption + usage, invoice, membership flags. The open transaction also
            // lets the invoice-number advisory lock do its job.
            await using var dbTransaction = await _context.Database.BeginTransactionAsync();

            // Serialise concurrent activations for the same candidate, then re-check so
            // two simultaneous requests can't both record the payment.
            var lockKey = "candmem-" + candidateId.ToString("N");

            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtext({lockKey}))");

            var alreadyMember = await _context.CandidateProfiles
                .AsNoTracking()
                .Where(c => c.CandidateId == candidateId)
                .Select(c => c.IsMember)
                .FirstOrDefaultAsync();

            if (alreadyMember)
            {
                await dbTransaction.RollbackAsync();
                return AlreadyActive(profile);
            }

            var recordError = await RecordPaymentAsync(user, profile, payment);

            if (recordError != null)
            {
                await dbTransaction.RollbackAsync();
                return Fail(recordError);
            }

            var now = DateTime.UtcNow;

            profile.IsMember = true;
            profile.MembershipPlanId = payment.Plan.PlanId;
            profile.MembershipPurchasedAt = now;
            profile.UpdatedAt = now;

            user.PaymentStatus = PaymentStatus.Paid;
            user.UpdatedAt = now;

            await _context.SaveChangesAsync();
            await dbTransaction.CommitAsync();

            _logger.LogInformation(
                "Candidate membership activated. CandidateId={CandidateId} Plan={PlanId} Gateway={Gateway}",
                candidateId, payment.Plan.PlanId, payment.Gateway);

            return new ActivateCandidateMembershipResponseDto
            {
                Success = true,
                IsMember = true,
                AlreadyMember = false,
                PlanId = payment.Plan.PlanId,
                PlanName = payment.Plan.PlanName,
                MembershipPurchasedAt = now,
                Message = "Payment successful. You can now apply for jobs."
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate ActivateMembershipAsync error. CandidateId={CandidateId}", candidateId);
            return Fail("We couldn't complete your payment. If money was deducted, please contact support with your payment reference.");
        }
    }

    private static ActivateCandidateMembershipResponseDto AlreadyActive(CandidateProfile profile) =>
        new()
        {
            Success = true,
            IsMember = true,
            AlreadyMember = true,
            PlanId = profile.MembershipPlanId,
            MembershipPurchasedAt = profile.MembershipPurchasedAt,
            Message = "Your membership is already active."
        };

    // ════════════════════════════════════════════════════════════
    // Payment during registration (optional)
    // ════════════════════════════════════════════════════════════

    /// <summary>
    /// Verifies a payment that was attached to a registration request. The candidate does
    /// not exist yet, so:
    ///   - the plan is resolved from the visitor's detected region (never from the client),
    ///   - the gateway must match the country detected from the IP,
    ///   - a PayPal order must be bound to <paramref name="bindingCredential"/> (the OtpToken
    ///     or social access token the registrant holds),
    ///   - <paramref name="newUserId"/> is the id the new user WILL get (used for the
    ///     coupon's per-user limit).
    /// Does not write anything. Pass the result to <see cref="RecordRegistrationPaymentAsync"/>
    /// inside an open database transaction.
    /// </summary>
    public async Task<CandidatePaymentVerification> VerifyRegistrationPaymentAsync(
        CandidateRegistrationPaymentDto payment,
        string bindingCredential,
        VisitorCountryResult? visitor,
        Guid newUserId)
    {
        try
        {
            if (payment.HasPayPalProof && payment.HasRazorpayProof)
                return CandidatePaymentVerification.Fail("Send either a Razorpay or a PayPal payment, not both.");

            if (string.IsNullOrWhiteSpace(bindingCredential))
                return CandidatePaymentVerification.Fail("Payment verification failed.");

            MembershipPlan? plan;

            if (payment.HasPayPalProof)
            {
                // Fail closed: PayPal needs a positively detected non-India country.
                if (visitor is null)
                    return CandidatePaymentVerification.Fail(
                        "We could not detect your country. Please refresh the page or contact support.");

                if (visitor.PaymentGateway != GatewayPayPal)
                    return CandidatePaymentVerification.Fail(
                        "PayPal is not available for payments from India. Please pay with Razorpay.");

                plan = await FindActivePlanAsync(
                    (visitor.Region ?? string.Empty).Trim().ToLowerInvariant());
            }
            else
            {
                // Same rule as create-order: only refuse when another country is positively
                // detected, so a geolocation outage doesn't block Indian candidates.
                if (visitor is not null && visitor.PaymentGateway != GatewayRazorpay)
                    return CandidatePaymentVerification.Fail(
                        "Razorpay is only available for payments from India. Please pay with PayPal.");

                plan = await FindActivePlanAsync(IndiaRegion);
            }

            if (plan == null)
                return CandidatePaymentVerification.Fail(
                    "Candidate membership is not available for your region right now.");

            return await VerifyPaymentAsync(
                new CandidatePaymentProof
                {
                    PlanId = plan.PlanId,
                    CouponCode = payment.CouponCode,
                    RazorpayOrderId = payment.RazorpayOrderId,
                    RazorpayPaymentId = payment.RazorpayPaymentId,
                    RazorpaySignature = payment.RazorpaySignature,
                    PayPalOrderId = payment.PayPalOrderId,
                    BindingSecret = RegistrationBindingSecret(bindingCredential)
                },
                newUserId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate VerifyRegistrationPaymentAsync error");

            return CandidatePaymentVerification.Fail(
                "Payment verification failed. Please contact support if the amount was deducted.");
        }
    }

    /// <summary>
    /// Records a payment accepted by <see cref="VerifyRegistrationPaymentAsync"/> for a user
    /// and profile that are being created in the same registration, and marks the candidate
    /// as a member. MUST be called while the caller's database transaction is open; does not
    /// save or commit. Returns an error message (caller must roll back) or null.
    /// </summary>
    public async Task<string?> RecordRegistrationPaymentAsync(
        User user,
        CandidateProfile profile,
        CandidatePaymentVerification payment)
    {
        var error = await RecordPaymentAsync(user, profile, payment);

        if (error != null)
            return error;

        var now = DateTime.UtcNow;

        profile.IsMember = true;
        profile.MembershipPlanId = payment.Plan.PlanId;
        profile.MembershipPurchasedAt = now;
        profile.UpdatedAt = now;

        user.PaymentStatus = PaymentStatus.Paid;
        user.UpdatedAt = now;

        return null;
    }

    // ════════════════════════════════════════════════════════════
    // Small lookups
    // ════════════════════════════════════════════════════════════

    private async Task<Guid> ResolveUserIdAsync(Guid candidateId) =>
        await _context.CandidateProfiles
            .AsNoTracking()
            .Where(c => c.CandidateId == candidateId)
            .Select(c => c.UserId)
            .FirstOrDefaultAsync();

    private Task<MembershipPlan?> FindActivePlanAsync(string region) =>
        _context.MembershipPlans
            .AsNoTracking()
            .Where(p =>
                p.PlanType == PlanType.Candidate &&
                p.IsActive &&
                p.Region.ToLower() == region)
            .OrderBy(p => p.Price)
            .FirstOrDefaultAsync();

    // ════════════════════════════════════════════════════════════
    // Verify a payment (used by ActivateMembershipAsync) (Razorpay or PayPal)
    // ════════════════════════════════════════════════════════════

    /// <summary>
    /// Proves the candidate really paid the right amount for the plan.
    /// Pass the user's id so a coupon's per-user limit can be enforced.
    /// Does not write anything.
    /// </summary>
    public async Task<CandidatePaymentVerification> VerifyPaymentAsync(
        CandidatePaymentProof proof,
        Guid userId)
    {
        try
        {
            var usePayPal = !string.IsNullOrWhiteSpace(proof.PayPalOrderId);

            if (!usePayPal &&
                (string.IsNullOrWhiteSpace(proof.RazorpayOrderId) ||
                 string.IsNullOrWhiteSpace(proof.RazorpayPaymentId) ||
                 string.IsNullOrWhiteSpace(proof.RazorpaySignature)))
            {
                return CandidatePaymentVerification.Fail("Payment verification failed.");
            }

            // Never trust a price from the client: re-read the plan from the DB.
            var plan = await _context.MembershipPlans
                .AsNoTracking()
                .FirstOrDefaultAsync(p =>
                    p.PlanId == proof.PlanId &&
                    p.PlanType == PlanType.Candidate &&
                    p.IsActive);

            if (plan == null)
            {
                return CandidatePaymentVerification.Fail(
                    "Selected membership plan is no longer available. Please refresh and try again.");
            }

            var originalAmount = plan.Price;

            if (originalAmount <= 0)
                return CandidatePaymentVerification.Fail("This membership plan doesn't require payment.");

            // ── Coupon ───────────────────────────────────────────
            decimal discountAmount = 0;
            decimal finalAmount = originalAmount;
            Guid? couponId = null;
            string? appliedCouponCode = null;

            if (!string.IsNullOrWhiteSpace(proof.CouponCode))
            {
                var couponResult = await _couponValidationService.ValidateCouponAsync(
                    new ValidateCouponRequestDto
                    {
                        Code = proof.CouponCode.Trim(),
                        PlanType = PlanType.Candidate,
                        PlanId = plan.PlanId,
                        // Use the region stored on the actual plan.
                        Region = plan.Region
                    },
                    userId);

                if (!couponResult.IsValid)
                    return CandidatePaymentVerification.Fail(couponResult.Message);

                // Always use the amounts calculated by the coupon service.
                discountAmount = couponResult.DiscountAmount;
                finalAmount = couponResult.FinalAmount;
                couponId = couponResult.CouponId;
                appliedCouponCode = couponResult.CouponCode;
            }

            if (discountAmount < 0 || discountAmount > originalAmount)
                return CandidatePaymentVerification.Fail("Invalid coupon discount.");

            if (finalAmount < 0)
                return CandidatePaymentVerification.Fail("Invalid final payment amount.");

            var originalMinor = ToMinor(originalAmount);
            var discountMinor = ToMinor(discountAmount);
            var finalMinor = ToMinor(finalAmount);

            if (finalMinor <= 0)
                return CandidatePaymentVerification.Fail("The final payment amount must be greater than zero.");

            // ── Gateway-specific proof ───────────────────────────
            var verification = new CandidatePaymentVerification
            {
                Success = true,
                Plan = plan,
                OriginalAmountPaise = originalMinor,
                DiscountAmountPaise = discountMinor,
                FinalAmountPaise = finalMinor,
                CouponId = couponId,
                CouponCode = appliedCouponCode
            };

            return usePayPal
                ? await VerifyPayPalAsync(proof, plan, finalMinor, verification)
                : await VerifyRazorpayAsync(proof, finalMinor, verification);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Candidate VerifyPaymentAsync error");
            return CandidatePaymentVerification.Fail(
                "Payment verification failed. Please contact support if the amount was deducted.");
        }
    }

    private async Task<CandidatePaymentVerification> VerifyRazorpayAsync(
        CandidatePaymentProof proof,
        int finalMinor,
        CandidatePaymentVerification verification)
    {
        // Signature proves the payment belongs to that Razorpay order.
        if (!VerifyRazorpaySignature(
                proof.RazorpayOrderId!,
                proof.RazorpayPaymentId!,
                proof.RazorpaySignature!))
        {
            return CandidatePaymentVerification.Fail("Payment verification failed.");
        }

        // A given Razorpay payment can only ever fund one registration.
        var alreadyUsed = await _context.PaymentTransactions.AnyAsync(t =>
            t.RazorpayPaymentId == proof.RazorpayPaymentId &&
            t.PaymentStatus == "Completed");

        if (alreadyUsed)
        {
            return CandidatePaymentVerification.Fail(
                "This payment has already been used.");
        }

        // ...and the order must be for exactly the amount WE calculated.
        var client = new Razorpay.Api.RazorpayClient(
            _config["Razorpay:KeyId"],
            _config["Razorpay:KeySecret"]);

        var razorpayOrder = client.Order.Fetch(proof.RazorpayOrderId);

        // The Razorpay SDK's indexer returns dynamic; give these real types so the
        // logger extension method below can be called (CS1973 otherwise).
        int orderAmountPaise = Convert.ToInt32(razorpayOrder["amount"]);
        string? orderCurrency = Convert.ToString(razorpayOrder["currency"]);

        if (orderAmountPaise != finalMinor ||
            !string.Equals(orderCurrency, "INR", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError(
                "Razorpay candidate order mismatch. Order={OrderId} Expected={Expected} INR Got={Got} {GotCurrency}",
                proof.RazorpayOrderId, finalMinor, orderAmountPaise, orderCurrency);

            return CandidatePaymentVerification.Fail(
                "Payment amount does not match the selected membership plan.");
        }

        verification.Gateway = GatewayRazorpay;
        verification.Currency = "INR";
        verification.RazorpayOrderId = proof.RazorpayOrderId;
        verification.RazorpayPaymentId = proof.RazorpayPaymentId;

        return verification;
    }

    private async Task<CandidatePaymentVerification> VerifyPayPalAsync(
        CandidatePaymentProof proof,
        MembershipPlan plan,
        int finalMinor,
        CandidatePaymentVerification verification)
    {
        if (string.IsNullOrWhiteSpace(proof.BindingSecret))
            return CandidatePaymentVerification.Fail("Payment verification is missing. Please start again.");

        var expectedCurrency = VisitorCountryService.CurrencyForRegion(plan.Region ?? string.Empty);

        // India plans are Razorpay-only, and PayPal must be able to settle the plan's currency.
        if (string.IsNullOrWhiteSpace(plan.Region) ||
            string.Equals(plan.Region.Trim(), IndiaRegion, StringComparison.OrdinalIgnoreCase) ||
            !VisitorCountryService.IsPayPalCurrency(expectedCurrency))
        {
            return CandidatePaymentVerification.Fail("PayPal can't be used for the selected membership plan.");
        }

        PayPalCaptureResult capture;

        try
        {
            capture = await _payPal.GetOrderAsync(proof.PayPalOrderId!);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Candidate PayPal order lookup failed at register. Order={OrderId}", proof.PayPalOrderId);
            return CandidatePaymentVerification.Fail("We couldn't confirm your PayPal payment. Please try again.");
        }

        if (!capture.IsCompleted)
            return CandidatePaymentVerification.Fail("PayPal payment is not completed.");

        if (!string.Equals(capture.CustomId, PayPalRef(proof.BindingSecret), StringComparison.Ordinal))
        {
            return CandidatePaymentVerification.Fail(
                "This PayPal payment does not belong to your account.");
        }

        if (!string.Equals(capture.CapturedCurrency, expectedCurrency, StringComparison.OrdinalIgnoreCase) ||
            capture.CapturedAmount is null ||
            ToMinor(capture.CapturedAmount.Value) != finalMinor)
        {
            _logger.LogError(
                "PayPal candidate membership amount mismatch. Order={OrderId} Capture={CaptureId} Expected={Expected} {Currency} Got={Got} {GotCurrency}. Needs manual refund.",
                capture.OrderId, capture.CaptureId, finalMinor / 100m, expectedCurrency,
                capture.CapturedAmount, capture.CapturedCurrency);

            return CandidatePaymentVerification.Fail(
                "Payment amount does not match the selected membership plan. Please contact support.");
        }

        if (string.IsNullOrWhiteSpace(capture.CaptureId))
            return CandidatePaymentVerification.Fail("PayPal payment could not be verified.");

        var alreadyUsed = await _context.PaymentTransactions.AnyAsync(t =>
            t.PayPalCaptureId == capture.CaptureId &&
            t.PaymentStatus == "Completed");

        if (alreadyUsed)
        {
            return CandidatePaymentVerification.Fail(
                "This payment has already been used.");
        }

        verification.Gateway = GatewayPayPal;
        verification.Currency = expectedCurrency;
        verification.PayPalOrderId = proof.PayPalOrderId;
        verification.PayPalCaptureId = capture.CaptureId;

        return verification;
    }

    // ════════════════════════════════════════════════════════════
    // Record a verified payment (inside the registration transaction)
    // ════════════════════════════════════════════════════════════

    /// <summary>
    /// Adds the PaymentTransaction, CouponRedemption and Invoice for a payment that
    /// <see cref="VerifyPaymentAsync"/> accepted. MUST be called while the caller's
    /// database transaction is open (the invoice-number advisory lock and the atomic
    /// coupon counter both rely on it). Does not save or commit.
    /// Returns an error message when the coupon ran out in the meantime (the caller
    /// must roll back), otherwise null.
    /// </summary>
    public async Task<string?> RecordPaymentAsync(
        User user,
        CandidateProfile profile,
        CandidatePaymentVerification payment)
    {
        // ── Atomically consume the coupon ─────────────────────
        // Increment UsedCount only while the coupon is active and under its
        // usage limit, so two simultaneous registrations can't exceed it.
        if (payment.CouponId.HasValue)
        {
            var couponId = payment.CouponId.Value;

            var updated = await _context.Database.ExecuteSqlInterpolatedAsync(
                $@"
                UPDATE coupons
                SET used_count = used_count + 1
                WHERE coupon_id = {couponId}
                  AND is_active = TRUE
                  AND (
                        usage_limit IS NULL
                        OR used_count < usage_limit
                      )
                ");

            if (updated != 1)
                return "This coupon is no longer available. Please try again.";
        }

        var isPayPal = payment.Gateway == GatewayPayPal;

        // The PaymentTransaction *Paise columns are legacy-named: for PayPal they hold
        // minor units (cents/pence) of the plan's currency.
        var paymentTransaction = new PaymentTransaction
        {
            TransactionId = Guid.NewGuid(),
            UserId = user.UserId,
            CandidateId = profile.CandidateId,
            TransactionType = MembershipTransactionType,
            PackType = payment.Plan.PlanName,
            CreditQuantity = null,
            ValidityMonths = null,

            // Original membership plan price
            AmountPaise = payment.OriginalAmountPaise,
            // Coupon discount
            DiscountAmountPaise = payment.DiscountAmountPaise,
            GstAmountPaise = 0,
            // Actual amount charged by the gateway
            TotalAmountPaise = payment.FinalAmountPaise,

            PaymentMethod = payment.Gateway,
            RazorpayOrderId = isPayPal ? null : payment.RazorpayOrderId,
            RazorpayPaymentId = isPayPal ? null : payment.RazorpayPaymentId,
            PayPalOrderId = isPayPal ? payment.PayPalOrderId : null,
            PayPalCaptureId = isPayPal ? payment.PayPalCaptureId : null,

            PaymentStatus = "Completed",
            CreatedAt = DateTime.UtcNow
        };

        _context.PaymentTransactions.Add(paymentTransaction);

        if (payment.CouponId.HasValue && !string.IsNullOrWhiteSpace(payment.CouponCode))
        {
            _context.CouponRedemptions.Add(new CouponRedemption
            {
                RedemptionId = Guid.NewGuid(),
                CouponId = payment.CouponId.Value,
                UserId = user.UserId,
                PlanId = payment.Plan.PlanId,
                PaymentTransactionId = paymentTransaction.TransactionId,
                CouponCode = payment.CouponCode,
                OriginalAmountPaise = payment.OriginalAmountPaise,
                DiscountAmountPaise = payment.DiscountAmountPaise,
                FinalAmountPaise = payment.FinalAmountPaise,
                RedeemedAt = DateTime.UtcNow,
                PaymentTransaction = paymentTransaction
            });
        }

        // Invoice amount columns are int (whole currency units). Razorpay keeps its
        // existing truncating behaviour; PayPal rounds so 49.99 USD isn't stored as 49.
        var invoiceWhole = isPayPal
            ? (int)Math.Round(payment.FinalAmountPaise / 100m, MidpointRounding.AwayFromZero)
            : payment.FinalAmountPaise / 100;

        _context.Invoices.Add(new Invoice
        {
            InvoiceId = Guid.NewGuid(),
            TransactionId = paymentTransaction.TransactionId,
            UserId = user.UserId,
            InvoiceNumber = await GenerateInvoiceNumberAsync(),
            InvoiceDate = DateOnly.FromDateTime(DateTime.UtcNow),
            InvoiceAmount = invoiceWhole,
            InvoiceGst = 0,
            InvoiceTotal = invoiceWhole,
            InvoiceS3Url = null,
            CreatedAt = DateTime.UtcNow,
            PaymentTransaction = paymentTransaction
        });

        return null;
    }

    // ════════════════════════════════════════════════════════════
    // Helpers
    // ════════════════════════════════════════════════════════════

    private static int ToMinor(decimal value) =>
        (int)Math.Round(value * 100, MidpointRounding.AwayFromZero);

    private bool VerifyRazorpaySignature(string orderId, string paymentId, string signature)
    {
        try
        {
            var attributes = new Dictionary<string, string>
            {
                { "razorpay_order_id", orderId },
                { "razorpay_payment_id", paymentId },
                { "razorpay_signature", signature }
            };

            Razorpay.Api.Utils.verifyPaymentSignature(attributes);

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

    // Sequential, per-month invoice number, e.g. INV-202607-0001. Same approach as
    // RecruiterCreditPlanService.GenerateInvoiceNumberAsync: a PostgreSQL advisory
    // transaction lock + MAX (not COUNT) so it stays unique. MUST run inside an open
    // db transaction so the lock guards the invoice insert that follows.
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
}

/// <summary>What the candidate sent to prove they paid.</summary>
public sealed class CandidatePaymentProof
{
    public Guid PlanId { get; init; }

    public string? CouponCode { get; init; }

    // Razorpay (India)
    public string? RazorpayOrderId { get; init; }
    public string? RazorpayPaymentId { get; init; }
    public string? RazorpaySignature { get; init; }

    // PayPal (outside India)
    public string? PayPalOrderId { get; init; }

    /// <summary>
    /// The credential the PayPal order was bound to (see MembershipBindingSecret).
    /// A PayPal order is only accepted if it was created for it.
    /// </summary>
    public string BindingSecret { get; init; } = string.Empty;
}

/// <summary>Result of <see cref="CandidateMembershipPaymentService.VerifyPaymentAsync"/>.</summary>
public sealed class CandidatePaymentVerification
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    public string Gateway { get; set; } = string.Empty;

    public string Currency { get; set; } = string.Empty;

    public MembershipPlan Plan { get; init; } = default!;

    // Minor units (paise / cents / pence) of Currency.
    public int OriginalAmountPaise { get; init; }
    public int DiscountAmountPaise { get; init; }
    public int FinalAmountPaise { get; init; }

    public Guid? CouponId { get; init; }
    public string? CouponCode { get; init; }

    public string? RazorpayOrderId { get; set; }
    public string? RazorpayPaymentId { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? PayPalCaptureId { get; set; }

    public static CandidatePaymentVerification Fail(string message) =>
        new() { Success = false, Message = message };
}