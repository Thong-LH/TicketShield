namespace MockOrganizer.API.Models;

/// <summary>
/// DTO chứa cấu hình hình ảnh truyền thông (Poster, Banner, Bản đồ sơ đồ sân khấu) của một sự kiện.
/// </summary>
public record EventMediaDto(
    string EventId,
    string PosterUrl,
    string BannerUrl,
    string StageLayoutUrl,
    DateTimeOffset UpdatedAt
);
