namespace PaymentGateway.Api.Models.Responses;

/// <summary>An error inside <see cref="PostPaymentResponse.Errors"/>.</summary>
/// <param name="Code">Stable, machine-readable code from <see cref="ErrorCodes"/>; clients branch on this, not on Message.</param>
/// <param name="Field">The request field (JSON name) or header the error is about; omitted when not field-specific.</param>
/// <param name="Message">Human-readable description.</param>
public record PaymentError(string Code, string? Field, string Message);

public static class ErrorCodes
{
    // Validation (400)
    public const string Required = "required";
    public const string InvalidLength = "invalid_length";
    public const string NotNumeric = "not_numeric";
    public const string OutOfRange = "out_of_range";
    public const string Expired = "expired";
    public const string UnsupportedCurrency = "unsupported_currency";
    public const string MustBePositive = "must_be_positive";
    public const string MalformedRequest = "malformed_request";
    public const string InvalidIdempotencyKey = "invalid_idempotency_key";

    // Not validation errors
    public const string IdempotencyKeyAlreadyUsed = "idempotency_key_already_used"; // 409, no payment created
    public const string BankUnavailable = "bank_unavailable";                     // 502, payment Unknown
    public const string BankError = "bank_error";                                 // the bank's error status, payment Declined
}
