using Microsoft.AspNetCore.Mvc;

using PaymentGateway.Api.Models.Requests;
using PaymentGateway.Api.Models.Responses;
using PaymentGateway.Api.Services;
using PaymentGateway.Api.Validation;

namespace PaymentGateway.Api.Controllers;

[Route("api/[controller]")]
[ApiController]
[Produces("application/json")]
public class PaymentsController : ControllerBase
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    private const int MaxIdempotencyKeyLength = 255;

    private readonly PaymentService _paymentService;
    private readonly PaymentRequestValidator _validator;

    public PaymentsController(PaymentService paymentService, PaymentRequestValidator validator)
    {
        _paymentService = paymentService;
        _validator = validator;
    }

    /// <summary>Processes a card payment through the acquiring bank.</summary>
    /// <param name="request">The payment.</param>
    /// <param name="idempotencyKey">
    /// Optional. The bank is called at most once per key: any later request with the same key gets 409.
    /// </param>
    /// <param name="cancellationToken">Cancelled when the merchant disconnects.</param>
    /// <response code="200">The bank authorized or declined the payment. If the bank answered a decline with an error
    /// status (e.g. 400, 500), that status is returned instead, with the Declined payment and a bank_error.</response>
    /// <response code="400">The request was invalid; the bank was not called and no payment was created.</response>
    /// <response code="409">The Idempotency-Key was already used; the bank was not called.</response>
    /// <response code="502">The acquiring bank did not confirm the payment; it is stored with status Unknown.</response>
    [HttpPost]
    [ProducesResponseType<PostPaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<PostPaymentResponse>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<PostPaymentResponse>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<PostPaymentResponse>(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> PostPaymentAsync(
        PostPaymentRequest request,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        var errors = _validator.Validate(request);
        // Model binding turns a blank header into null, so check whether the header was sent at all: a merchant who
        // sends a blank key expects idempotency and must not silently get none.
        var keySent = Request.Headers.ContainsKey(IdempotencyKeyHeader);
        if (keySent && (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength))
        {
            errors.Add(new PaymentError(ErrorCodes.InvalidIdempotencyKey, IdempotencyKeyHeader,
                $"{IdempotencyKeyHeader} must be 1-{MaxIdempotencyKeyLength} characters and not blank."));
        }
        if (errors.Count > 0)
        {
            return BadRequest(PaymentMappings.Invalid(errors));
        }

        var outcome = await _paymentService.ProcessAsync(request, idempotencyKey, cancellationToken);
        switch (outcome)
        {
            case PaymentOutcome.Processed { BankStatusCode: < 300 } processed:
                return Ok(processed.Payment.ToPostPaymentResponse());

            case PaymentOutcome.Processed declinedWithError:
                // The bank answered with an error status (e.g. 400, 500): the payment is Declined, and that status is
                // forwarded so the client sees what the bank answered.
                var declined = declinedWithError.Payment.ToPostPaymentResponse();
                declined.Errors.Add(new PaymentError(ErrorCodes.BankError, null,
                    $"The bank answered {declinedWithError.BankStatusCode} and did not authorize the payment."));
                return StatusCode(declinedWithError.BankStatusCode, declined);

            case PaymentOutcome.BankUnavailable unavailable:
                // The payment is stored with status Unknown; its id is the reference sent to the bank.
                var response = unavailable.Payment.ToPostPaymentResponse();
                response.Errors.Add(new PaymentError(ErrorCodes.BankUnavailable, null,
                    "The bank did not confirm the payment, and it may still have been charged. Check its status with the bank using the payment id before trying again."));
                return StatusCode(StatusCodes.Status502BadGateway, response);

            case PaymentOutcome.IdempotencyKeyAlreadyUsed:
                return Conflict(PaymentMappings.Failed(new PaymentError(ErrorCodes.IdempotencyKeyAlreadyUsed,
                    IdempotencyKeyHeader, $"This {IdempotencyKeyHeader} was already used.")));

            default:
                throw new InvalidOperationException($"Unhandled outcome {outcome.GetType().Name}.");
        }
    }

    /// <summary>Retrieves a previously processed payment.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<GetPaymentResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetPayment(Guid id)
    {
        var payment = _paymentService.Get(id);
        return payment is null ? NotFound() : Ok(payment.ToGetPaymentResponse());
    }
}
