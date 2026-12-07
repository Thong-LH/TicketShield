namespace MockOrganizer.API.Services;

using MockOrganizer.API.Models;

/// <summary>
/// Giao diện quản lý trạng thái hình ảnh truyền thông của sự kiện tại Mock Organizer.
/// </summary>
public interface IEventMediaStore
{
    EventMediaDto GetMedia(string eventId);
    EventMediaDto UpdateMedia(string eventId, UpdateEventMediaRequest request);
    EventMediaDto ResetMedia(string eventId);
    IReadOnlyDictionary<string, EventMediaDto> GetAllMedia();
}
