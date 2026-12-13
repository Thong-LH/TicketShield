using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support;

public static class SupportRequestMutation
{
    public static string Resource(Guid requestId) => $"support-request:{requestId:D}";

    public static async Task<IAsyncDisposable> AcquireAsync(
        ITicketShieldDbContext db, Guid requestId, CancellationToken cancellationToken)
    {
        return await db.TryAcquireResourceLockAsync(Resource(requestId), cancellationToken)
            ?? throw new SupportRequestBusyException();
    }
}
