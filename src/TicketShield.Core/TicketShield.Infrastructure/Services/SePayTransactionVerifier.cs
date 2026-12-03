using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;

namespace TicketShield.Infrastructure.Services;

/// <summary>
/// D15: asks SePay's user API (GET transactions/details/{id}, Bearer API token) about a webhook transaction.
/// Config: SePay:ApiToken, SePay:VerifyTransactions (default true when a token is set),
/// SePay:ApiBaseUrl (default https://my.sepay.vn/userapi/).
/// </summary>
public sealed class SePayTransactionVerifier : ISePayTransactionVerifier
{
    public const string DefaultBaseUrl = "https://my.sepay.vn/userapi/";
    private readonly HttpClient _http;
    private readonly ILogger<SePayTransactionVerifier>? _logger;
    private readonly string _token;

    public SePayTransactionVerifier(HttpClient http, IConfiguration configuration, ILogger<SePayTransactionVerifier>? logger = null)
    {
        _http = http;
        _logger = logger;
        _token = configuration["SePay:ApiToken"]?.Trim() ?? string.Empty;
        Enabled = configuration.GetValue<bool?>("SePay:VerifyTransactions") ?? _token.Length > 0;
        if (_http.BaseAddress == null)
        {
            var baseUrl = configuration["SePay:ApiBaseUrl"];
            _http.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.TrimEnd('/') + "/");
        }
    }

    public bool Enabled { get; }

    public async Task<SePayVerification> VerifyAsync(long sePayTransactionId, string bankReference, decimal amount, CancellationToken cancellationToken = default)
    {
        if (_token.Length == 0)
        {
            // Turned on without a token: SePay cannot be asked, so the money waits (fail closed).
            return new SePayVerification(SePayVerificationResult.Unavailable, "SePay:ApiToken is not set.");
        }

        try
        {
            var path = sePayTransactionId > 0
                ? "transactions/details/" + sePayTransactionId.ToString(CultureInfo.InvariantCulture)
                : "transactions/list?reference_number=" + Uri.EscapeDataString(bankReference) +
                  "&amount_in=" + amount.ToString("0.##", CultureInfo.InvariantCulture);
            using var message = new HttpRequestMessage(HttpMethod.Get, path);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            using var response = await _http.SendAsync(message, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new SePayVerification(SePayVerificationResult.NotFound, "SePay answered 404 for this transaction.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new SePayVerification(SePayVerificationResult.Unavailable, $"SePay answered HTTP {(int)response.StatusCode}.");
            }

            using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var candidates = new List<JsonElement>();
            if (body.RootElement.TryGetProperty("transaction", out var one) && one.ValueKind == JsonValueKind.Object)
            {
                candidates.Add(one);
            }
            if (body.RootElement.TryGetProperty("transactions", out var many) && many.ValueKind == JsonValueKind.Array)
            {
                candidates.AddRange(many.EnumerateArray());
            }

            if (candidates.Count == 0)
            {
                return new SePayVerification(SePayVerificationResult.NotFound, "SePay does not know this transaction.");
            }

            foreach (var candidate in candidates)
            {
                var amountIn = ReadDecimal(candidate, "amount_in");
                var reference = ReadString(candidate, "reference_number");
                var sameReference = string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(bankReference) ||
                    string.Equals(reference.Trim(), bankReference.Trim(), StringComparison.OrdinalIgnoreCase);
                if (amountIn == amount && sameReference)
                {
                    return new SePayVerification(SePayVerificationResult.Verified);
                }
            }

            var first = candidates[0];
            return new SePayVerification(SePayVerificationResult.Mismatch,
                $"SePay has this transaction as {ReadDecimal(first, "amount_in")?.ToString("N0", CultureInfo.InvariantCulture) ?? "?"} VND, " +
                $"reference {ReadString(first, "reference_number") ?? "?"}; the webhook said {amount.ToString("N0", CultureInfo.InvariantCulture)} VND, reference {bankReference}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "SePay transaction check failed for {BankReference}.", bankReference);
            return new SePayVerification(SePayVerificationResult.Unavailable, "SePay could not be reached: " + ex.GetType().Name);
        }
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString()
            : null;

    private static decimal? ReadDecimal(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String &&
               decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }
}
