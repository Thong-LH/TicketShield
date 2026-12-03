namespace TicketShield.Identity.Application.Features.UserBankAccounts;

/// <summary>
/// BR-E04: a payout account number is 6 to 19 digits, nothing else. Same rule as Core's
/// PayoutAccountRules.IsValidAccountNumber and the bank gateway, so a wrong number is refused when it is
/// typed instead of failing the payout later.
/// </summary>
public static class BankAccountNumberRule
{
    public const string ErrorCode = "INVALID_BANK_ACCOUNT_NUMBER";
    public const string Message = "Bank account number must be 6 to 19 digits (numbers only). (" + ErrorCode + ")";

    public static bool IsValid(string? accountNumber)
    {
        var value = accountNumber?.Trim() ?? string.Empty;
        return value.Length is >= 6 and <= 19 && value.All(char.IsAsciiDigit);
    }
}
