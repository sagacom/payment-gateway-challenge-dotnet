# Instructions for candidates

This is the .NET version of the Payment Gateway challenge. If you haven't already read this [README.md](https://github.com/cko-recruitment/) on the details of this exercise, please do so now. 

## Template structure
```
src/
    PaymentGateway.Api - a skeleton ASP.NET Core Web API
test/
    PaymentGateway.Api.Tests - an empty xUnit test project
imposters/ - contains the bank simulator configuration. Don't change this

.editorconfig - don't change this. It ensures a consistent set of rules for submissions when reformatting code
docker-compose.yml - configures the bank simulator
PaymentGateway.sln
```

Feel free to change the structure of the solution, use a different test library etc.

# Solution

## Running

```bash
docker compose up --build        # bank simulator on :8080, gateway on :5000
# Swagger UI: http://localhost:5000/swagger
dotnet test                      # unit + in-process API tests; no Docker needed
```

To run the gateway from the IDE instead, start only the simulator (`docker compose up bank_simulator`) and run
`PaymentGateway.Api`. It reads the bank URL from `Bank:BaseUrl` (`http://localhost:8080` by default; the compose file
overrides it with `Bank__BaseUrl=http://bank_simulator:8080`).

## API

| Endpoint | Result |
|---|---|
| `POST /api/payments` | `200` with status `Authorized` or `Declined` · a declined payment the bank answered with an error status (e.g. `400`, `500`) gets that status, with a `bank_error` · `400` with per-field `errors` (no status: no payment was created) · `502` with status `Unknown` if the bank did not confirm it (stored, so it can be retrieved and reconciled) |
| `POST` with `Idempotency-Key` header (optional) | First use → processed as normal · any later request with the same key (still running, finished or failed, whatever the body) → `409 idempotency_key_already_used`, bank not called again |
| `GET /api/payments/{id}` | `200` with the payment · `404` if unknown |

```json
POST /api/payments
{ "cardNumber": "2222405343248877", "expiryMonth": 4, "expiryYear": 2027, "currency": "GBP", "amount": 1050, "cvv": "123" }

200 OK
{ "id": "…", "status": "Authorized", "cardNumberLastFour": 8877, "expiryMonth": 4, "expiryYear": 2027, "currency": "GBP", "amount": 1050, "errors": [] }
```

**Every `POST` outcome uses the same response shape (`PostPaymentResponse`)**, so a client parses one type. The HTTP
status code still tells outcomes apart, so monitoring, retry logic and `HttpClient` see failures as failures.
Fields that don't apply are left out of the JSON rather than sent as `null`.

```json
400 Bad Request   (invalid request: the bank was not called, no payment created)
{ "errors": [
    { "code": "not_numeric", "field": "cardNumber", "message": "Card number must only contain numeric characters." } ] }

502 Bad Gateway   (stored with status Unknown; the id is the reference sent to the bank, for reconciliation)
{ "id": "1af3…", "status": "Unknown", "cardNumberLastFour": 8870, "expiryMonth": 4, "expiryYear": 2027,
  "currency": "GBP", "amount": 1050,
  "errors": [ { "code": "bank_unavailable", "message": "The bank did not confirm the payment, and it may still have been charged. Check its status with the bank using the payment id before trying again." } ] }
```

Clients branch on `errors[].code`, never on the message text: `required`, `invalid_length`, `not_numeric`,
`out_of_range`, `expired`, `unsupported_currency`, `must_be_positive`, `malformed_request`, `invalid_idempotency_key`
(all `400`), `idempotency_key_already_used` (`409`), `bank_unavailable` (`502`, status `Unknown`), `bank_error` (the bank's error
status, forwarded; status `Declined`).
`field` is the JSON field name (or `Idempotency-Key`). `400` and `409` responses have no `status`: no payment was created.

## Design

`PaymentsController` → `PaymentRequestValidator` → `PaymentService` → `IBankClient` (typed `HttpClient`) + `IPaymentsRepository` (in-memory).

- **Validation is hand-written** in one small class rather than using a library: the rules are few and easy to read in one place.
  It runs before the bank is called, so an invalid request never reaches the bank.
- **Request fields are nullable**, so missing fields are reported by the validator rather than by ASP.NET's default
  model validation. Malformed JSON (e.g. a decimal `amount`) is also a `400` (`malformed_request`), in the same
  response shape.
- **Card number and CVV are strings**, so leading zeros survive. Only the last four digits are stored; the full card
  number and CVV are never stored, logged or returned.
- **One response shape for `POST`.** The template's `PostPaymentResponse` was extended (payment fields made
  nullable, `errors` added) so it serves every outcome, instead of separate error formats such as
  ProblemDetails. `GetPaymentResponse` is unchanged from the template. The stored record is a separate `Payment` type
  (it also holds the bank's authorization code, which responses must not expose), mapped in `PaymentMappings`.
- **`IBankClient`** hides the simulator's snake_case contract (`expiry_date` as `MM/yyyy`) and turns every transport
  failure, timeout, non-2xx or unreadable response into a `BankUnavailableException`.
- **`TimeProvider` is injected** so expiry checks are deterministic in tests.
- **Bank reference:** the payment id is created *before* the bank call and sent to the bank as `reference`
  (the simulator accepts and ignores it). The same value is the `id` returned by the API, so the gateway's records
  and the bank's can be reconciled.
- **Idempotency (`Idempotency-Key` header):** merchants retry when the network is slow; without a key each retry
  would be a new payment. With a key, **the bank is called at most once per key**: the key is claimed with one
  atomic add-if-absent before the bank call, and any later request with it gets `409 idempotency_key_already_used`,
  whether the first is still running, finished or failed, and whatever the body. Nothing is replayed: the merchant
  already got the payment `id` from the first response (also on a `502`). A failed attempt keeps its
  key too, because the bank may still have charged the card (a timeout, a `503` from a proxy, or the merchant
  cancelling mid-call) and does not de-duplicate by reference; the merchant checks the payment with the bank, then pays with a
  new key if needed. Only the payment id is stored per key, so no card data is kept.
  Invalid (`400`) requests don't use up a key. A blank key is rejected rather than silently ignored.
  Keys are remembered for **24 hours** (Stripe: 24 h, Checkout.com: 72 h).
- **Key-value store abstraction:** idempotency records live in a general `IKeyValueStore<TKey, TValue>` with three
  atomic operations: add-if-absent with expiry, get, and compare-and-swap. `IdempotencyStore` needs only the first,
  so it takes **no locks** and works the same with a shared store across several gateway instances. The in-memory
  implementation sits on `ConcurrentDictionary` (lock-free reads, fine-grained write locks) and sweeps expired
  entries every minute. A **Redis** implementation would map to `SET NX PX`, `GET`, and a Lua compare-and-`SET KEEPTTL`
  (documented on the interface) and needs no change to the idempotency logic.
- **No automatic retries**: the gateway calls the bank exactly once per payment. Even a `503` can come from a proxy
  after the bank has approved the payment, and the bank does not de-duplicate by reference, so a retry could charge the
  shopper twice. A retry with the same `Idempotency-Key` is refused (`409`) rather than calling the bank again.

## Assumptions

- **No `Rejected` status.** The spec lists it for requests the gateway refuses without calling the bank. Here such a
  request gets `400 Bad Request` with a list of `errors` and no status, is not stored and gets no id ("no payment
  could be created"). The HTTP status and `errors` already say everything, so payment statuses describe only what
  happened at the bank: `Authorized`, `Declined`, or `Unknown`. This departs from the spec on purpose.
- **How bank answers map to statuses:** `200` authorized → `Authorized`; anything else the bank answers is not an
  authorization, so it is `Declined` (`200`, `authorized: false`, and also error statuses such as `400`, `429` or
  `500`), **except `503 Service Unavailable`**. A decline keeps the bank's HTTP status: `200` for `authorized: false`,
  and an error status is **forwarded to the client** with the stored `Declined` payment and a `bank_error`.
- **Bank unavailable (`503`, or no usable answer: timeout, network error, unreadable reply) → `502 Bad Gateway` with status `Unknown`,** and the
  payment is stored (see below). This also goes beyond the spec on purpose.
- **Expiry:** a card is valid until the end of its expiry month, so the current month is accepted. Years must have four digits.
- **Currencies:** only `GBP`, `USD`, `EUR` are accepted, uppercase only (the spec allows no more than 3).
- **Amount** must be a positive integer in minor units. Zero is rejected.
- The bank's `authorization_code` is stored on the payment but not returned, as the spec doesn't list it.
- **Last four digits lose a leading zero in responses.** The template DTOs type `CardNumberLastFour` as `int`, so
  last four `0123` is returned as `123`. The gateway stores the digits as a string, so nothing is lost internally;
  merchants should left-pad to 4 digits. Changing the DTO property to `string` would fix it; the template's type was kept.
- There is no merchant authentication or ownership check on `GET`. A real gateway would scope payments to the merchant.
- **In-memory storage** (payments and idempotency keys) is lost on restart and not shared between instances. At high
  volume it is also bounded by memory: 24 h of keys at 10k requests/s would be hundreds of millions of entries.
  Production would use a database for payments and Redis (behind `IKeyValueStore`) for idempotency keys.
- **Slow bank:** calls time out after `Bank:TimeoutSeconds` (default 10) and return `502`. If the merchant cancels
  the request, the bank call is cancelled too and this is not reported as the bank being down.

### Unknown payment outcomes

The spec allows only two results from the bank: Authorized and Declined.
In reality a bank failure can leave the outcome **unknown**: after a timeout, a dropped connection or an unreadable
reply, the bank may have authorized the payment even though the gateway never heard back (and even a `503` can come
from a proxy after the bank approved).

So the gateway adds a third status, **`Unknown`**:

- A `503`, or no usable answer at all, stores the payment with status `Unknown` and returns it with `502 Bad Gateway` and a
  `bank_unavailable` error. Its `id` is the reference sent to the bank, and `GET /api/payments/{id}` returns it.
- The gateway still tells likely-definite failures from truly unknown ones (`BankUnavailableException.OutcomeUnknown`):
  a `503` is logged as a warning, a timeout, connection error or unreadable reply as an
  **error with the payment id, to be reconciled** against the bank's records.
- A retry with the same `Idempotency-Key` gets `409`, without calling the bank again. Retrying with a new key (or
  none) is a new payment, so the merchant should first find out what happened to the first one.

Not done here: settling `Unknown` payments later (to `Authorized` or `Declined`) through a status lookup on the bank,
which the simulator doesn't offer. A merchant who cancels mid-call gets no response and nothing is stored.

## Tests

- `PaymentRequestValidatorTests`: every validation rule and its exact message, including boundaries (14/19 digits,
  current-month expiry, month 1/12, non-ASCII digits).
- `BankClientTests`: the exact JSON sent to the bank, how responses are mapped (503 throws, any other error status is a
  decline, an unreadable reply throws), and network latency:
  a slow bank within the timeout, past the timeout, and caller cancellation.
- `BankIntegrationApiTests`: the whole API with only the network replaced by a stub bank, so the bank wiring in
  `Program.cs` is exercised: how `Bank:BaseUrl` is combined with `/payments`, and that `Bank:TimeoutSeconds` turns a
  slow bank into a `502`. Every kind of bank failure (503 or no answer → `502 Unknown`; 429, 500 → that status, `Declined`) reaches the
  bank exactly once (no automatic retries). 10 impatient retries with the same key against a slow bank: the bank is
  called exactly once, exactly one request gets `200` and the other nine `409`, and a later retry also gets `409`.
- `PaymentServiceTests`: what gets stored (including the authorization code), the expiry date format, the
  payment stored as `Unknown` on a 503 or no answer, the reconciliation log (error with the payment id for unknown
  outcomes, warning for a 503), and idempotency:
  a reused key refused (after a success, a failure or a cancellation; the bank is called once), expiry after
  24 hours, a new key or no key being a new payment.
- `InMemoryPaymentsRepositoryTests`: duplicate ids.
- `InMemoryKeyValueStoreTests`: add-if-absent, compare-and-swap, expiry (including that an update keeps the original
  expiry), the sweep, and 100 concurrent adds of one key (exactly one wins: what makes an `Idempotency-Key` single-use).
- `PaymentsControllerTests`: the API end to end in-process (`WebApplicationFactory`), with a fake bank that follows the
  simulator's last-digit rules. Covers authorized, declined, invalid and malformed requests, bank-unavailable (`502` with an `Unknown` payment that GET returns),
  GET and 404, the `Idempotency-Key` header (reuse after a success or a `502` → `409` without a bank call, blank/too-long keys),
  and checks the full card number never appears in a response.

The suite was checked with mutation testing ([Stryker.NET](https://stryker-mutator.io/docs/stryker-net/introduction/)):
**~93 % of mutants are killed.** The survivors are internal exception text, a few log messages, and Swagger/HTTPS-redirection setup.
Stryker's report of which tests kill which mutants was also used to remove tests that caught nothing another test in
the same class didn't, unless they guard something a mutant can't express (no card number in responses, the bank
URL/timeout wiring, a key staying used after a failure). Removing them killed no fewer mutants.
