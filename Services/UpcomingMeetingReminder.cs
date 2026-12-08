using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;

namespace ProjectTracking.Services;

public sealed record UpcomingMeetingReminder(int Id, string Title, DateTime MeetingDate, TimeSpan StartTime)
{
    public string When => $"{MeetingDate.ToString("d MMM", CultureInfo.GetCultureInfo("th-TH"))} {StartTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture)} น.";

    public const int DefaultLeadDays = 3;
    public const int MaxLeadDays = 30;

    public const string LoginSessionKey = "ShowLoginMeetingPopup";

    public static Task<List<UpcomingMeetingReminder>> ReadAsync(AppDbContext db, int employeeId, int leadDays, CancellationToken ct)
    {
        var today = AttendancePolicyService.ThailandToday;
        var lastDay = today.AddDays(leadDays);
        return db.Meetings.AsNoTracking()
            .Where(meeting => meeting.MeetingDate >= today && meeting.MeetingDate <= lastDay
                && meeting.Status != "CANCELLED" && meeting.Status != "COMPLETED" && meeting.Status != "DONE"
                && meeting.Attendees.Any(attendee => attendee.UserId == employeeId
                    && attendee.Status != "rejected" && attendee.Status != "REJECTED"))
            .OrderBy(meeting => meeting.MeetingDate).ThenBy(meeting => meeting.StartTime).ThenBy(meeting => meeting.Id)
            .Select(meeting => new UpcomingMeetingReminder(meeting.Id, meeting.Title, meeting.MeetingDate, meeting.StartTime))
            .ToListAsync(ct);
    }

    public static string PreferenceCookie(int userId) => $"pt-meeting-popup-{userId}";

    public static string LeadDaysCookie(int userId) => $"pt-meeting-lead-days-{userId}";

    public static int GetLeadDays(HttpRequest request, int userId) =>
        int.TryParse(request.Cookies[LeadDaysCookie(userId)], NumberStyles.None, CultureInfo.InvariantCulture, out var days)
        && days is >= 0 and <= MaxLeadDays ? days : DefaultLeadDays;

    public static bool IsPopupEnabled(HttpRequest request, int userId) =>
        request.Cookies[PreferenceCookie(userId)] != "off";
}
