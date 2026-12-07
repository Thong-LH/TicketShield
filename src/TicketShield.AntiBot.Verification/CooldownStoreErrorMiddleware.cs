using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TicketShield.AntiBot.Verification;

public sealed class CooldownStoreErrorMiddleware(RequestDelegate next, ILogger<CooldownStoreErrorMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (CooldownStoreUnavailableException ex) when (!context.Response.HasStarted)
        {
            logger.LogWarning(ex, "Unable to verify checkout cooldown");
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "3";
            await context.Response.WriteAsJsonAsync(new { code = "ServiceUnavailable", message = "Please try again shortly." });
        }
    }
}
