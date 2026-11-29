namespace MockOrganizer.API.Controllers;

using Microsoft.AspNetCore.Mvc;
using MockOrganizer.API.Models;
using MockOrganizer.API.Services;

/// <summary>
/// Controller xử lý truy vấn và cập nhật hình ảnh truyền thông (Poster, Banner, Sơ đồ) cho sự kiện từ Organizer Portal.
/// </summary>
[ApiController]
[Route("api/organizer/events")]
public class EventMediaController(IEventMediaStore mediaStore) : ControllerBase
{
    /// <summary>
    /// GET /api/organizer/events/{id}/media
    /// Lấy cấu hình hình ảnh hiện tại của sự kiện.
    /// </summary>
    [HttpGet("{id}/media")]
    public IActionResult GetEventMedia([FromRoute] string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return BadRequest(new { message = "Event ID is required." });

        var media = mediaStore.GetMedia(id);
        return Ok(media);
    }

    /// <summary>
    /// PUT /api/organizer/events/{id}/media
    /// Cập nhật hình ảnh truyền thông (Poster, Banner, Sơ đồ) cho sự kiện.
    /// </summary>
    [HttpPut("{id}/media")]
    public IActionResult UpdateEventMedia([FromRoute] string id, [FromBody] UpdateEventMediaRequest request)
    {
        if (string.IsNullOrWhiteSpace(id))
            return BadRequest(new { message = "Event ID is required." });

        if (request == null)
            return BadRequest(new { message = "Request body is required." });

        var updated = mediaStore.UpdateMedia(id, request);
        return Ok(updated);
    }

    /// <summary>
    /// POST /api/organizer/events/{id}/media/reset
    /// Khôi phục cấu hình hình ảnh mặc định của sự kiện.
    /// </summary>
    [HttpPost("{id}/media/reset")]
    public IActionResult ResetEventMedia([FromRoute] string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return BadRequest(new { message = "Event ID is required." });

        var reset = mediaStore.ResetMedia(id);
        return Ok(reset);
    }

    /// <summary>
    /// GET /api/organizer/events/media
    /// Lấy toàn bộ danh sách cấu hình hình ảnh các sự kiện.
    /// </summary>
    [HttpGet("media")]
    public IActionResult GetAllMedia()
    {
        var all = mediaStore.GetAllMedia();
        return Ok(all);
    }
}
