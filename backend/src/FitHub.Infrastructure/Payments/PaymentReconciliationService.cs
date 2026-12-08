using FitHub.Application.Common;
using FitHub.Application.Payments;
using FitHub.Domain.Payments;
using FitHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace FitHub.Infrastructure.Payments;

internal sealed class PaymentReconciliationService(
    FitHubDbContext dbContext,
    IPaymentCheckoutVerifier checkoutVerifier,
    TimeProvider timeProvider) : IPaymentReconciliationService
{
    public async Task<PaymentReconciliationResult> ReconcileAsync(
        Guid userId,
        string? checkoutSessionId,
        CancellationToken cancellationToken = default)
    {
        if (checkoutSessionId is not null)
        {
            ValidateSessionId(checkoutSessionId);
        }

        var resolvedSessionId = checkoutSessionId ?? await dbContext.Payments.AsNoTracking()
            .Where(payment =>
                payment.UserId == userId &&
                payment.Status == PaymentStatus.Pending &&
                payment.ProviderReference != null)
            .OrderByDescending(payment => payment.CreatedAt)
            .Select(payment => payment.ProviderReference)
            .FirstOrDefaultAsync(cancellationToken);
        if (resolvedSessionId is null)
        {
            return new PaymentReconciliationResult(false, false, "No pending checkout is available.");
        }

        var payment = await dbContext.Payments.AsNoTracking().SingleOrDefaultAsync(
            payment => payment.UserId == userId && payment.ProviderReference == resolvedSessionId,
            cancellationToken);
        if (payment is null)
        {
            throw Validation("sessionId", "The checkout session is not available for this account.");
        }

        return await ReconcilePaymentAsync(payment, resolvedSessionId, expireOpenCheckout: false, cancellationToken);
    }

    public async Task<PaymentReconciliationResult> CancelAsync(
        Guid userId, Guid paymentId, CancellationToken cancellationToken = default)
    {
        var payment = await dbContext.Payments.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == paymentId && item.UserId == userId && item.ProviderReference != null,
            cancellationToken);
        if (payment?.ProviderReference is not { } sessionId)
            throw Validation("paymentId", "The checkout is not available for this account.");

        ValidateSessionId(sessionId);
        return await ReconcilePaymentAsync(payment, sessionId, expireOpenCheckout: true, cancellationToken);
    }

    private async Task<PaymentReconciliationResult> ReconcilePaymentAsync(
        Payment payment, string sessionId, bool expireOpenCheckout, CancellationToken cancellationToken)
    {
        if (payment.Status != PaymentStatus.Pending)
            return CurrentResult(payment.Status);

        var verification = await checkoutVerifier.VerifyAsync(sessionId, cancellationToken);
        if (expireOpenCheckout && verification.IsOpenAndUnpaid)
        {
            ValidateCheckoutMatch(payment, verification);
            try
            {
                verification = await checkoutVerifier.ExpireAsync(sessionId, cancellationToken);
            }
            catch (PaymentCheckoutVerificationException)
            {
                // Checkout can complete (or be expired elsewhere) between retrieval and expiry.
                // Only a successful re-read can establish what Stripe actually did.
                verification = await checkoutVerifier.VerifyAsync(sessionId, cancellationToken);
            }
        }

        if (verification is { IsExpiredAndUnpaid: true, IsPaid: false, IsComplete: false })
        {
            ValidateCheckoutMatch(payment, verification);
            // Atomically change only Pending: repeated returns and a concurrent webhook
            // cannot overwrite a final payment state.
            var changed = await dbContext.Payments
                .Where(item => item.Id == payment.Id && item.UserId == payment.UserId &&
                    item.ProviderReference == sessionId && item.Status == PaymentStatus.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, PaymentStatus.Cancelled)
                    .SetProperty(item => item.FailureReason, "Stripe Checkout expired before payment was completed.")
                    .SetProperty(item => item.UpdatedAt, timeProvider.GetUtcNow()), cancellationToken);
            if (changed != 0)
                return new PaymentReconciliationResult(false, true, "Unpaid checkout was cancelled.", Cancelled: true);

            var status = await dbContext.Payments.Where(item => item.Id == payment.Id)
                .Select(item => item.Status).SingleAsync(cancellationToken);
            return CurrentResult(status);
        }

        if (!verification.IsPaid || !verification.IsComplete)
        {
            return new PaymentReconciliationResult(false, false, "Stripe has not confirmed the payment.");
        }

        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            // The entire transaction must be the retry unit when Neon briefly drops a
            // connection while waking. A retry starts from persisted state so an
            // ambiguously committed payment cannot activate membership twice.
            dbContext.ChangeTracker.Clear();
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            var current = await dbContext.Payments
                .Include(item => item.Membership)
                .Include(item => item.MembershipPlan)
                .SingleAsync(
                    item => item.Id == payment.Id && item.UserId == payment.UserId && item.ProviderReference == sessionId,
                    cancellationToken);

            if (current.Status != PaymentStatus.Pending)
            {
                await transaction.CommitAsync(cancellationToken);
                return CurrentResult(current.Status);
            }

            ValidateCheckoutMatch(current, verification);
            var now = timeProvider.GetUtcNow();
            current.MarkSucceeded(now, verification.StripePaymentIntentId);
            PaymentMembershipActivator.Apply(current, now);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new PaymentReconciliationResult(true, true, "Payment confirmed.");
        });
    }

    private static PaymentReconciliationResult CurrentResult(PaymentStatus status) => status switch
    {
        PaymentStatus.Succeeded => new(true, false, "Payment was already confirmed."),
        PaymentStatus.Cancelled => new(false, false, "Unpaid checkout was cancelled.", Cancelled: true),
        _ => new(false, false, "Stripe has not confirmed the payment.")
    };

    private static void ValidateSessionId(string checkoutSessionId)
    {
        if (string.IsNullOrWhiteSpace(checkoutSessionId) ||
            checkoutSessionId.Length > 255 ||
            !checkoutSessionId.StartsWith("cs_test_", StringComparison.Ordinal))
        {
            throw Validation("sessionId", "A valid Stripe Test Mode checkout session is required.");
        }
    }

    private static void ValidateCheckoutMatch(
        Payment payment,
        PaymentCheckoutVerification verification)
    {
        var expectedAmountMinor = PaymentAmount.ToMinorUnits(payment.Amount);
        if (verification.IsLiveMode ||
            verification.CheckoutSessionId != payment.ProviderReference ||
            verification.PaymentId != payment.Id ||
            verification.UserId != payment.UserId ||
            verification.PlanId != payment.MembershipPlanId ||
            verification.PurchaseKind != payment.PurchaseKind ||
            verification.AmountTotalMinor != expectedAmountMinor ||
            !string.Equals(verification.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            throw new PaymentCheckoutVerificationException(
                "Stripe Checkout does not match the pending FitHub payment.");
        }
    }

    private static CommandValidationException Validation(string key, string message) =>
        new(new Dictionary<string, string[]> { [key] = [message] });
}
