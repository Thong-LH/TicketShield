using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Disputes.OrganizerReview;

namespace TicketShield.UnitTests.Features.Disputes;

internal static class OrganizerReviewTestFlow
{
    public static async Task CompleteAsync(ITicketShieldDbContext db, Guid disputeId, ICurrentUserService staff, string decision)
    {
        var forwarded = await new ForwardDisputeToOrganizerCommandHandler(db, staff).Handle(
            new ForwardDisputeToOrganizerCommand { DisputeId = disputeId, Note = "Please verify the reported ticket." },
            CancellationToken.None);
        Assert.Equal(OrganizerReviewStatuses.Pending, forwarded.Data!.OrganizerReviewStatus);

        var response = await new SubmitOrganizerDisputeResponseCommandHandler(db).Handle(
            new SubmitOrganizerDisputeResponseCommand
            {
                DisputeId = disputeId, Decision = decision, Note = "Organizer verified the ticket and returned this finding."
            }, CancellationToken.None);
        Assert.Equal(decision, response.Data!.OrganizerReviewStatus);
        Assert.NotNull(response.Data.OrganizerRespondedAt);
    }
}
