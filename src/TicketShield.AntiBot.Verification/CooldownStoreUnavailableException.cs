namespace TicketShield.AntiBot.Verification;

public sealed class CooldownStoreUnavailableException(Exception? inner = null)
    : Exception("Checkout cooldown store unavailable.", inner) { }
