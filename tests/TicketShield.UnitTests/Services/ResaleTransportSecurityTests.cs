namespace TicketShield.UnitTests.Services;

using MockOrganizer.API.Resale;

public class ResaleTransportSecurityTests
{
    [Fact]
    public void ProductionHttp_RequiresTls_ByDefault()
    {
        var options = new ResaleOptions();

        Assert.True(options.RequiresTls(isHttps: false, isDevelopment: false));
    }

    [Fact]
    public void ProductionHttps_DoesNotRequireAdditionalTlsHandling()
    {
        var options = new ResaleOptions();

        Assert.False(options.RequiresTls(isHttps: true, isDevelopment: false));
    }

    [Fact]
    public void DevelopmentHttp_IsAllowed()
    {
        var options = new ResaleOptions();

        Assert.False(options.RequiresTls(isHttps: false, isDevelopment: true));
    }

    [Fact]
    public void ProductionHttp_IsAllowed_WhenPrivateDockerH2cIsExplicitlyEnabled()
    {
        var options = new ResaleOptions { AllowUnencryptedHttp2 = true };

        Assert.False(options.RequiresTls(isHttps: false, isDevelopment: false));
    }
}
