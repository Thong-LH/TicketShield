namespace MockOrganizer.API.Services;

using System.Collections.Concurrent;
using MockOrganizer.API.Models;

/// <summary>
/// Quản lý trạng thái hình ảnh truyền thông sự kiện (In-Memory Concurrent Dictionary).
/// Hỗ trợ nạp cấu hình mặc định và ghi nhận cập nhật trực tiếp từ Organizer Portal.
/// </summary>
public class EventMediaStore : IEventMediaStore
{
    private readonly ConcurrentDictionary<string, EventMediaDto> _store = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, (string Poster, string Banner, string Stage)> DefaultAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["atsh-2026"] = (
            "/images/storefront/atsh-poster.jpg",
            "/images/storefront/hero-discovery.jpg",
            "/images/storefront/atsh-stage.jpg"
        ),
        ["mixtape-hanoi-2026"] = (
            "/images/storefront/hero-discovery.jpg",
            "/images/storefront/concert-stage.jpg",
            "/images/storefront/venue-map.jpg"
        ),
        ["westlife-vn-2026"] = (
            "/images/storefront/concert-lights.jpg",
            "/images/storefront/concert-hero.jpg",
            "/images/storefront/atsh-stage.jpg"
        )
    };

    public EventMediaStore()
    {
        SeedDefaults();
    }

    private void SeedDefaults()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kvp in DefaultAssets)
        {
            _store[kvp.Key] = new EventMediaDto(
                kvp.Key,
                kvp.Value.Poster,
                kvp.Value.Banner,
                kvp.Value.Stage,
                now
            );
        }
    }

    private EventMediaDto GetDefaultMedia(string eventId)
    {
        var key = eventId.Trim();
        if (DefaultAssets.TryGetValue(key, out var assets))
        {
            return new EventMediaDto(key, assets.Poster, assets.Banner, assets.Stage, DateTimeOffset.UtcNow);
        }

        // Generic fallback for any arbitrary event ID
        return new EventMediaDto(
            key,
            "/images/storefront/atsh-poster.jpg",
            "/images/storefront/hero-discovery.jpg",
            "/images/storefront/atsh-stage.jpg",
            DateTimeOffset.UtcNow
        );
    }

    public EventMediaDto GetMedia(string eventId)
    {
        var key = eventId.Trim();
        return _store.GetOrAdd(key, GetDefaultMedia);
    }

    public EventMediaDto UpdateMedia(string eventId, UpdateEventMediaRequest request)
    {
        var key = eventId.Trim();
        var current = GetMedia(key);

        var updated = new EventMediaDto(
            key,
            string.IsNullOrWhiteSpace(request.PosterUrl) ? current.PosterUrl : request.PosterUrl.Trim(),
            string.IsNullOrWhiteSpace(request.BannerUrl) ? current.BannerUrl : request.BannerUrl.Trim(),
            string.IsNullOrWhiteSpace(request.StageLayoutUrl) ? current.StageLayoutUrl : request.StageLayoutUrl.Trim(),
            DateTimeOffset.UtcNow
        );

        _store[key] = updated;
        return updated;
    }

    public EventMediaDto ResetMedia(string eventId)
    {
        var key = eventId.Trim();
        var defaultMedia = GetDefaultMedia(key);
        _store[key] = defaultMedia;
        return defaultMedia;
    }

    public IReadOnlyDictionary<string, EventMediaDto> GetAllMedia()
    {
        return _store;
    }
}
