namespace TicketShield.UnitTests.Services;

using Microsoft.AspNetCore.Mvc;
using MockOrganizer.API.Controllers;
using MockOrganizer.API.Models;
using MockOrganizer.API.Services;
using Xunit;

public class EventMediaStoreTests
{
    [Fact]
    public void GetMedia_ReturnsSeededDefault_ForKnownEvent()
    {
        // Arrange
        var store = new EventMediaStore();

        // Act
        var media = store.GetMedia("atsh-2026");

        // Assert
        Assert.NotNull(media);
        Assert.Equal("atsh-2026", media.EventId);
        Assert.Contains("atsh-poster.jpg", media.PosterUrl);
        Assert.Contains("hero-discovery.jpg", media.BannerUrl);
        Assert.Contains("atsh-stage.jpg", media.StageLayoutUrl);
    }

    [Fact]
    public void UpdateMedia_UpdatesFieldsAndPreservesUnchanged()
    {
        // Arrange
        var store = new EventMediaStore();
        var updateReq = new UpdateEventMediaRequest
        {
            PosterUrl = "https://cdn.example.com/new-poster.jpg"
        };

        // Act
        var updated = store.UpdateMedia("atsh-2026", updateReq);

        // Assert
        Assert.Equal("https://cdn.example.com/new-poster.jpg", updated.PosterUrl);
        Assert.Contains("hero-discovery.jpg", updated.BannerUrl); // Unchanged preserved
        Assert.Contains("atsh-stage.jpg", updated.StageLayoutUrl);
    }

    [Fact]
    public void ResetMedia_RestoresOriginalDefaults()
    {
        // Arrange
        var store = new EventMediaStore();
        store.UpdateMedia("atsh-2026", new UpdateEventMediaRequest
        {
            PosterUrl = "https://custom.com/poster.jpg"
        });

        // Act
        var reset = store.ResetMedia("atsh-2026");

        // Assert
        Assert.Contains("atsh-poster.jpg", reset.PosterUrl);
    }

    [Fact]
    public void Controller_Endpoints_WorkCorrectly()
    {
        // Arrange
        var store = new EventMediaStore();
        var controller = new EventMediaController(store);

        // 1. GET
        var getResult = Assert.IsType<OkObjectResult>(controller.GetEventMedia("atsh-2026"));
        var media = Assert.IsType<EventMediaDto>(getResult.Value);
        Assert.Equal("atsh-2026", media.EventId);

        // 2. PUT
        var putResult = Assert.IsType<OkObjectResult>(controller.UpdateEventMedia("atsh-2026", new UpdateEventMediaRequest
        {
            BannerUrl = "https://cdn.example.com/festival.jpg"
        }));
        var updatedMedia = Assert.IsType<EventMediaDto>(putResult.Value);
        Assert.Equal("https://cdn.example.com/festival.jpg", updatedMedia.BannerUrl);

        // 3. RESET
        var resetResult = Assert.IsType<OkObjectResult>(controller.ResetEventMedia("atsh-2026"));
        var resetMedia = Assert.IsType<EventMediaDto>(resetResult.Value);
        Assert.Contains("hero-discovery.jpg", resetMedia.BannerUrl);
    }
}
