namespace PaymentGateway.Api.Models;

public enum PaymentStatus
{
    Authorized,
    Declined,

    /// <summary>
    /// The bank did not give an answer the gateway could trust (timeout, error status, dropped connection, unreadable
    /// reply). The shopper may or may not have been charged; reconcile with the bank using the payment id.
    /// </summary>
    Unknown
}