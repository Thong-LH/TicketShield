using FluentValidation;

namespace TicketShield.Application.Features.ResaleListings.Commands.HoldListingForPurchase;

public class HoldListingForPurchaseCommandValidator : AbstractValidator<HoldListingForPurchaseCommand>
{
    public HoldListingForPurchaseCommandValidator()
    {
        RuleFor(v => v.ListingId)
            .NotEmpty()
            .WithMessage("Listing ID (ListingId) is required.");

        RuleFor(v => v.SelectedListingIds)
            .Must(ids => ids == null || (ids.Count > 0 && ids.Distinct().Count() == ids.Count))
            .WithMessage("Selected tickets list cannot be empty or contain duplicate IDs.");

        When(v => !string.IsNullOrWhiteSpace(v.RecipientPhone), () =>
        {
            RuleFor(v => v.RecipientPhone!.Trim())
                .Matches(@"^(0|\+?84)[35789]\d{8}$|^\+?\d{9,15}$")
                .WithMessage("Invalid recipient phone number format.");
        });
    }
}
