using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Moq;
using TicketShield.API.Controllers;
using TicketShield.API.Hubs;
using TicketShield.API.Services;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes.OrganizerReview;

namespace TicketShield.UnitTests.Services;

public class DisputeRealtimeTests
{
    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("User", HttpStatusCode.Forbidden)]
    [InlineData("Organizer", HttpStatusCode.Forbidden)]
    [InlineData("Admin", HttpStatusCode.OK)]
    [InlineData("Cskh", HttpStatusCode.OK)]
    [InlineData("Moderator", HttpStatusCode.OK)]
    public async Task Hub_negotiation_is_restricted_to_dispute_staff(string? role, HttpStatusCode expected)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("dispute-realtime-test-signing-key-2026-only"));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false, ValidateAudience = false, ValidateIssuerSigningKey = true,
                IssuerSigningKey = key, ValidateLifetime = true
            };
        });
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<DisputeHub>("/hubs/disputes");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        if (role != null)
        {
            var token = new JwtSecurityToken(claims: [new Claim(ClaimTypes.Role, role)],
                expires: DateTime.UtcNow.AddMinutes(2), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        }
        var response = await client.PostAsync("/hubs/disputes/negotiate?negotiateVersion=1", null);
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task Organizer_response_notifies_staff_only_after_a_successful_command()
    {
        var disputeId = Guid.NewGuid();
        var sender = new Mock<ISender>();
        var proxy = new Mock<IClientProxy>();
        var hub = new Mock<IHubContext<DisputeHub>>();
        hub.Setup(h => h.Clients.Group(DisputeHub.StaffGroup)).Returns(proxy.Object);
        var realtime = new DisputeRealtimeNotifier(hub.Object, NullLogger<DisputeRealtimeNotifier>.Instance);
        var services = new ServiceCollection().AddSingleton(sender.Object).BuildServiceProvider();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["OrganizerGrpc:ApiKey"] = "test-organizer-key" })
            .Build();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Request.Headers["X-Organizer-Secret"] = "test-organizer-key";
        var controller = new DisputesController(realtime, config, NullLogger<DisputesController>.Instance)
        {
            ControllerContext = new() { HttpContext = httpContext }
        };
        sender.Setup(s => s.Send(It.IsAny<SubmitOrganizerDisputeResponseCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApiResponse<OrganizerDisputeItemDto>.SuccessResponse(new OrganizerDisputeItemDto { DisputeId = disputeId }));

        await controller.SubmitOrganizerResponse(disputeId, new() { Decision = "RESOLVED", Note = "Fixed" }, CancellationToken.None);
        proxy.Verify(p => p.SendCoreAsync("DisputeChanged", It.Is<object?[]>(args => args.Length == 1 &&
            args[0]!.GetType().GetProperty("disputeId")!.GetValue(args[0])!.Equals(disputeId)), It.IsAny<CancellationToken>()), Times.Once);

        proxy.Invocations.Clear();
        sender.Setup(s => s.Send(It.IsAny<SubmitOrganizerDisputeResponseCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Save failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SubmitOrganizerResponse(disputeId, new(), CancellationToken.None));
        proxy.Verify(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Socket_failure_does_not_fail_an_already_saved_report()
    {
        var hub = new Mock<IHubContext<DisputeHub>>();
        hub.Setup(h => h.Clients.Group(DisputeHub.StaffGroup)).Throws(new InvalidOperationException("Disconnected"));
        var notifier = new DisputeRealtimeNotifier(hub.Object, NullLogger<DisputeRealtimeNotifier>.Instance);
        await notifier.NotifyChangedAsync(Guid.NewGuid());
    }
}
