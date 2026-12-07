using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TicketShield.Identity.Application.Common.Models;
using TicketShield.Identity.Application.Features.UserBankAccounts.Commands.CreateUserBankAccount;
using TicketShield.Identity.Application.Features.UserBankAccounts.Commands.DeleteUserBankAccount;
using TicketShield.Identity.Application.Features.UserBankAccounts.Commands.SetDefaultUserBankAccount;
using TicketShield.Identity.Application.Features.UserBankAccounts.Dtos;
using TicketShield.Identity.Application.Features.UserBankAccounts.Queries.GetUserBankAccounts;
using TicketShield.Identity.Application.Features.UserBankAccounts.Queries.GetSupportedBanks;
using TicketShield.Identity.Application.Features.UserBankAccounts.Queries.LookupAccountHolderName;

namespace TicketShield.Identity.API.Controllers;

[Authorize]
[Route("api/v1/user-bank-accounts")]
public class UserBankAccountsController : ApiControllerBase
{
    /// <summary>Returns the live directory supplied by BankLookup.net.</summary>
    [AllowAnonymous]
    [HttpGet("banks")]
    [ProducesResponseType(typeof(ApiResponse<List<BankDirectoryItem>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetBanks(CancellationToken ct)
    {
        var result = await Mediator.Send(new GetSupportedBanksQuery(), ct);
        return Ok(result);
    }

    /// <summary>
    /// BE-CORE-3.1.4: Add / Link a new seller beneficiary bank account (UserBankAccount)
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<UserBankAccountDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> AddBankAccount([FromBody] CreateUserBankAccountCommand command)
    {
        var result = await Mediator.Send(command);
        return Ok(result);
    }

    /// <summary>
    /// BE-CORE-3.1.4: Get list of seller's linked beneficiary bank accounts
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(ApiResponse<List<UserBankAccountDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMyBankAccounts()
    {
        var query = new GetUserBankAccountsQuery();
        var result = await Mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// BE-CORE-3.1.5: Proxy lookup bank account holder name via BankLookup.net API (avoids browser CORS).
    /// GET /api/v1/user-bank-accounts/lookup-name?bin={bankBin}&amp;accountNumber={accountNumber}
    /// </summary>
    [HttpGet("lookup-name")]
    [EnableRateLimiting("BankLookup")]
    [ProducesResponseType(typeof(ApiResponse<LookupAccountHolderNameResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> LookupAccountHolderName([FromQuery] string bin, [FromQuery] string accountNumber)
    {
        var query = new LookupAccountHolderNameQuery(bin, accountNumber);
        var result = await Mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// Xóa một tài khoản ngân hàng đã liên kết.
    /// - 404 nếu không tìm thấy hoặc TK không thuộc user hiện tại.
    /// - 400 nếu đây là tài khoản Default duy nhất còn lại.
    /// - Nếu xóa TK Default khi còn TK khác, tự động nâng TK cũ nhất thành Default.
    /// </summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> DeleteBankAccount(Guid id, CancellationToken ct)
    {
        var command = new DeleteUserBankAccountCommand(id);
        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }

    /// <summary>
    /// Đặt một tài khoản ngân hàng bất kỳ của user thành tài khoản mặc định (nhận giải ngân).
    /// - Hạ IsDefault của các tài khoản khác xuống false.
    /// - Publish event IUserBankAccountLinkedEvent để Core cập nhật snapshot payout.
    /// </summary>
    [HttpPut("{id:guid}/set-default")]
    [ProducesResponseType(typeof(ApiResponse<UserBankAccountDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SetDefaultBankAccount(Guid id, CancellationToken ct)
    {
        var command = new SetDefaultUserBankAccountCommand(id);
        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }
}

