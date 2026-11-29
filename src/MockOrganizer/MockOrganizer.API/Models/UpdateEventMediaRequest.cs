namespace MockOrganizer.API.Models;

/// <summary>
/// Yêu cầu cập nhật hình ảnh truyền thông sự kiện từ Organizer Portal.
/// </summary>
public class UpdateEventMediaRequest
{
    public string? PosterUrl { get; set; }
    public string? BannerUrl { get; set; }
    public string? StageLayoutUrl { get; set; }
}
