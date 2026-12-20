using PaymentGateway.Api.Bank;
using PaymentGateway.Api.Domain;
using PaymentGateway.Api.Infrastructure;
using PaymentGateway.Api.Models;
using PaymentGateway.Api.Models.Requests;

namespace PaymentGateway.Api.Services;

public abstract record PaymentOutcome
{
    /// <summary>
    /// The bank authorized or declined the payment. <paramref name="BankStatusCode"/> is the HTTP status it answered
    /// with: 200, or the error status of a decline (e.g. 400, 500), which is forwarded to the client.
    /// </summary>
    public sealed record Processed(Payment Payment, int BankStatusCode = StatusCodes.Status200OK) : PaymentOutcome;

    /// <summary>
    /// The bank failed or timed out. <paramref name="Payment"/> was stored with status Unknown; its id is the
    /// reference sent to the bank, for reconciliation.
    /// </summary>
    public sealed record BankUnavailable(Payment Payment) : PaymentOutcome;

    /// <summary>The Idempotency-Key was already used; the bank was not called.</summary>
    public sealed record IdempotencyKeyAlreadyUsed : PaymentOutcome;
}

public class PaymentService
{
    private readonly IBankClient _bankClient;
    private readonly IPaymentsRepository _repository;
    private readonly IdempotencyStore _idempotency;
    private readonly ILogger<PaymentService> _logger;

    public PaymentService(
        IBankClient bankClient,
        IPaymentsRepository repository,
        IdempotencyStore idempotency,
        ILogger<PaymentService> logger)
    {
        _bankClient = bankClient;
        _repository = repository;
        _idempotency = idempotency;
        _logger = logger;
    }

    /// <summary>
    /// Sends an already-validated request to the acquiring bank and stores the outcome.
    /// The payment id is created first and sent to the bank as its reference.
    /// </summary>
    public async Task<PaymentOutcome> ProcessAsync(
        PostPaymentRequest request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var paymentId = Guid.NewGuid();
        // A key is claimed once, before the bank call: the bank is called at most once per key.
        if (idempotencyKey is not null && !_idempotency.TryClaim(idempotencyKey, paymentId))
        {
            return new PaymentOutcome.IdempotencyKeyAlreadyUsed();
        }

        try
        {
            var (payment, bankStatusCode) = await SendToBankAsync(paymentId, request, cancellationToken);
            _repository.Add(payment);
            return new PaymentOutcome.Processed(payment, bankStatusCode);
        }
        catch (BankUnavailableException ex)
        {
            if (ex.OutcomeUnknown)
            {
                // The bank may still have processed it: log the reference so the payment can be reconciled.
                _logger.LogError(ex, "Outcome unknown for payment reference {PaymentReference}; reconcile with the bank", paymentId);
            }
            else
            {
                _logger.LogWarning(ex, "Bank returned an error for payment reference {PaymentReference}; probably nothing was charged", paymentId);
            }
            // Stored anyway, so the payment can be looked up and reconciled.
            var unknown = NewPayment(paymentId, request, PaymentStatus.Unknown, authorizationCode: null);
            _repository.Add(unknown);
            return new PaymentOutcome.BankUnavailable(unknown);
        }
    }

    private async Task<(Payment Payment, int BankStatusCode)> SendToBankAsync(Guid paymentId, PostPaymentRequest request, CancellationToken cancellationToken)
    {
        var bankRequest = new BankPaymentRequest(
            CardNumber: request.CardNumber!,
            ExpiryDate: $"{request.ExpiryMonth!.Value:D2}/{request.ExpiryYear!.Value}",
            Currency: request.Currency!,
            Amount: request.Amount!.Value,
            Cvv: request.Cvv!,
            Reference: paymentId.ToString());

        var bankResponse = await _bankClient.ProcessPaymentAsync(bankRequest, cancellationToken);

        var payment = bankResponse.Authorized
            ? NewPayment(paymentId, request, PaymentStatus.Authorized, bankResponse.AuthorizationCode)
            : NewPayment(paymentId, request, PaymentStatus.Declined, authorizationCode: null);
        return (payment, bankResponse.BankStatusCode);
    }

    private static Payment NewPayment(Guid id, PostPaymentRequest request, PaymentStatus status, string? authorizationCode) => new(
        Id: id,
        Status: status,
        CardNumberLastFour: request.CardNumber![^4..],
        ExpiryMonth: request.ExpiryMonth!.Value,
        ExpiryYear: request.ExpiryYear!.Value,
        Currency: request.Currency!,
        Amount: request.Amount!.Value,
        AuthorizationCode: authorizationCode);

    public Payment? Get(Guid id) => _repository.Get(id);
}
