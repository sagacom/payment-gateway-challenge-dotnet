using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaymentGateway.Api.Bank;

public interface IBankClient
{
    /// <summary>
    /// Anything other than an authorization is a decline, including error statuses such as 400 or 500, except a 503
    /// (the bank is unavailable) or no usable answer at all, which throw.
    /// </summary>
    /// <exception cref="BankUnavailableException">
    /// The bank returned 503, could not be reached, timed out, or sent a reply that could not be read.
    /// </exception>
    Task<BankPaymentResponse> ProcessPaymentAsync(BankPaymentRequest request, CancellationToken cancellationToken);
}

/// <param name="Reference">
/// The gateway's payment id, sent so that the bank's records can be reconciled with ours and so a real acquirer can
/// spot a retried payment. The simulator accepts and ignores it.
/// </param>
public record BankPaymentRequest(
    [property: JsonPropertyName("card_number")] string CardNumber,
    [property: JsonPropertyName("expiry_date")] string ExpiryDate,
    [property: JsonPropertyName("currency")] string Currency,
    [property: JsonPropertyName("amount")] int Amount,
    [property: JsonPropertyName("cvv")] string Cvv,
    [property: JsonPropertyName("reference")] string Reference);

public record BankPaymentResponse(
    [property: JsonPropertyName("authorized")] bool Authorized,
    [property: JsonPropertyName("authorization_code")] string? AuthorizationCode)
{
    /// <summary>The HTTP status the bank answered with: 200, or the error status of a decline (e.g. 400, 500).</summary>
    [JsonIgnore]
    public int BankStatusCode { get; init; } = StatusCodes.Status200OK;
}

public class BankUnavailableException : Exception
{
    /// <summary>
    /// True when the request may have reached the bank and been processed (timeout, dropped connection, unreadable
    /// reply), so the payment needs reconciling. False when the bank answered 503 Service Unavailable.
    /// </summary>
    public bool OutcomeUnknown { get; }

    public BankUnavailableException(string message, bool outcomeUnknown, Exception? inner = null) : base(message, inner)
    {
        OutcomeUnknown = outcomeUnknown;
    }
}

public class BankClient : IBankClient
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<BankClient> _logger;

    public BankClient(HttpClient httpClient, ILogger<BankClient> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public async Task<BankPaymentResponse> ProcessPaymentAsync(BankPaymentRequest request, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            _logger.LogWarning("Acquiring bank returned 503 Service Unavailable");
            throw new BankUnavailableException("The acquiring bank returned 503.", outcomeUnknown: false);
        }

        if (!response.IsSuccessStatusCode)
        {
            // The bank answered, and did not authorize: a decline.
            _logger.LogWarning("Acquiring bank returned {StatusCode}; treating the payment as declined", (int)response.StatusCode);
            return new BankPaymentResponse(Authorized: false, AuthorizationCode: null) { BankStatusCode = (int)response.StatusCode };
        }

        try
        {
            return await response.Content.ReadFromJsonAsync<BankPaymentResponse>(cancellationToken)
                   ?? throw new BankUnavailableException("The acquiring bank returned an empty response.", outcomeUnknown: true);
        }
        catch (JsonException ex)
        {
            throw new BankUnavailableException("The acquiring bank returned an invalid response.", outcomeUnknown: true, ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(BankPaymentRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.PostAsJsonAsync("payments", request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // TaskCanceledException without caller cancellation means the HttpClient timed out.
            throw new BankUnavailableException("The acquiring bank could not be reached or timed out.", outcomeUnknown: true, ex);
        }
    }
}
