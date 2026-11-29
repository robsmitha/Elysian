using System.Globalization;
using System.Net;
using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Google;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Google.Apis.Calendar.v3 against GoogleCalendar:CalendarId. A rejected access token is refreshed and retried once.
    /// </summary>
    public class GoogleCalendarService(IGoogleAccessTokenProvider tokenProvider, ITenantSettings<GoogleCalendarSettings> options) : IGoogleCalendarService
    {
        private const string ApplicationName = "Elysian";

        private string CalendarId => string.IsNullOrWhiteSpace(options.Value.CalendarId) ? "primary" : options.Value.CalendarId;

        public Task<List<CalendarEvent>> GetEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
            ExecuteAsync(async service =>
            {
                var events = new List<CalendarEvent>();
                string? pageToken = null;
                do
                {
                    var request = service.Events.List(CalendarId);
                    request.TimeMinDateTimeOffset = from;
                    request.TimeMaxDateTimeOffset = to;
                    request.SingleEvents = true;
                    request.ShowDeleted = false;
                    request.MaxResults = 2500;
                    request.PageToken = pageToken;
                    request.Fields = "nextPageToken,items(status,start,end,transparency,extendedProperties/private,attendees(self,responseStatus))";

                    var page = await request.ExecuteAsync(cancellationToken);
                    foreach (var item in page.Items ?? [])
                    {
                        if (item.Status == "cancelled" || item.Attendees?.Any(a => a.Self == true && a.ResponseStatus == "declined") == true)
                        {
                            continue;
                        }

                        if (ToCalendarEvent(item) is CalendarEvent calendarEvent)
                        {
                            events.Add(calendarEvent with
                            {
                                IsBooking = item.ExtendedProperties?.Private__ != null
                                    && item.ExtendedProperties.Private__.TryGetValue(Application.Features.Booking.Commands.CreateBookingCommandHandler.SourceProperty, out var booked)
                                    && booked == "true",
                                IsFree = item.Transparency == "transparent",
                            });
                        }
                    }
                    pageToken = page.NextPageToken;
                }
                while (pageToken != null);

                return events;
            }, cancellationToken);

        public Task<List<TaggedCalendarEvent>> GetTaggedEventsAsync(DateTimeOffset from, DateTimeOffset to, string propertyName,
            string propertyValue, CancellationToken cancellationToken = default) =>
            ExecuteAsync(async service =>
            {
                var events = new List<TaggedCalendarEvent>();
                string? pageToken = null;
                do
                {
                    var request = service.Events.List(CalendarId);
                    request.TimeMinDateTimeOffset = from;
                    request.TimeMaxDateTimeOffset = to;
                    request.SingleEvents = true;
                    request.ShowDeleted = false;
                    request.OrderBy = EventsResource.ListRequest.OrderByEnum.StartTime;
                    request.PrivateExtendedProperty = $"{propertyName}={propertyValue}";
                    request.MaxResults = 250;
                    request.PageToken = pageToken;
                    request.Fields = "nextPageToken,items(id,summary,status,start,end)";

                    var page = await request.ExecuteAsync(cancellationToken);
                    foreach (var item in page.Items ?? [])
                    {
                        if (item.Status != "cancelled"
                            && item.Start?.DateTimeDateTimeOffset is DateTimeOffset start
                            && item.End?.DateTimeDateTimeOffset is DateTimeOffset end)
                        {
                            events.Add(new TaggedCalendarEvent(item.Id, item.Summary ?? string.Empty, start, end, item.Status == "tentative"));
                        }
                    }
                    pageToken = page.NextPageToken;
                }
                while (pageToken != null);

                return events;
            }, cancellationToken);

        public Task<bool> CreateEventAsync(NewCalendarEvent calendarEvent, CancellationToken cancellationToken = default) =>
            ExecuteAsync(async service =>
            {
                var body = new Event
                {
                    Id = calendarEvent.Id,
                    Summary = calendarEvent.Summary,
                    Description = calendarEvent.Description,
                    Start = new EventDateTime { DateTimeDateTimeOffset = calendarEvent.Start, TimeZone = calendarEvent.TimeZone },
                    End = new EventDateTime { DateTimeDateTimeOffset = calendarEvent.End, TimeZone = calendarEvent.TimeZone },
                    Status = calendarEvent.Tentative ? "tentative" : "confirmed",
                    ExtendedProperties = new Event.ExtendedPropertiesData { Private__ = calendarEvent.PrivateProperties },
                };

                try
                {
                    await service.Events.Insert(body, CalendarId).ExecuteAsync(cancellationToken);
                    return true;
                }
                catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Conflict)
                {
                    // The id is derived from the booking, so this is the same booking submitted twice
                    return false;
                }
            }, cancellationToken);

        public Task<bool> UpdateEventAsync(string id, CalendarEventChange change, CancellationToken cancellationToken = default) =>
            ExecuteAsync(async service =>
            {
                // A patch: only what is named here changes, so the time the photographer may have moved it to stays
                var body = new Event
                {
                    Summary = change.Summary,
                    Description = change.Description,
                    Status = change.Tentative ? "tentative" : "confirmed",
                };

                try
                {
                    var existing = await service.Events.Get(CalendarId, id).ExecuteAsync(cancellationToken);
                    if (existing.Status == "cancelled")
                    {
                        // Deleted events stay readable for a while, and patching one would bring it back
                        return false;
                    }

                    await service.Events.Patch(body, CalendarId, id).ExecuteAsync(cancellationToken);
                    return true;
                }
                catch (GoogleApiException ex) when (ex.HttpStatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    return false;
                }
            }, cancellationToken);

        public Task<bool> DeleteEventAsync(string id, CancellationToken cancellationToken = default) =>
            ExecuteAsync(async service =>
            {
                try
                {
                    await service.Events.Delete(CalendarId, id).ExecuteAsync(cancellationToken);
                    return true;
                }
                catch (GoogleApiException ex) when (ex.HttpStatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    return false;
                }
            }, cancellationToken);

        public Task<string> VerifyAccessAsync(CancellationToken cancellationToken = default) =>
            ExecuteAsync(service => GetCalendarNameAsync(service, cancellationToken), cancellationToken);

        public async Task<string> VerifyAccessAsync(string accessToken, CancellationToken cancellationToken = default)
        {
            using var service = CreateService(accessToken);
            try
            {
                return await GetCalendarNameAsync(service, cancellationToken);
            }
            catch (GoogleApiException ex) when (IsAuthFailure(ex))
            {
                throw Forbidden(ex);
            }
        }

        /// <summary>
        /// Reads through the events list, since that is all the events scope allows: asking for the calendar itself
        /// (calendars.get) needs a broader grant than a photographer is asked for.
        /// </summary>
        private async Task<string> GetCalendarNameAsync(CalendarService service, CancellationToken cancellationToken)
        {
            var request = service.Events.List(CalendarId);
            request.MaxResults = 1;
            request.Fields = "summary";
            var events = await request.ExecuteAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(events.Summary) ? CalendarId : events.Summary;
        }

        private async Task<T> ExecuteAsync<T>(Func<CalendarService, Task<T>> action, CancellationToken cancellationToken)
        {
            var accessToken = await tokenProvider.GetAccessTokenAsync(cancellationToken: cancellationToken);
            try
            {
                using var service = CreateService(accessToken);
                return await action(service);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Unauthorized)
            {
                // The cached access token was revoked early; a refresh also proves whether the refresh token still works
                accessToken = await tokenProvider.GetAccessTokenAsync(forceRefresh: true, cancellationToken);
            }

            try
            {
                using var service = CreateService(accessToken);
                return await action(service);
            }
            catch (GoogleApiException ex) when (IsAuthFailure(ex))
            {
                throw Forbidden(ex);
            }
        }

        private static CalendarService CreateService(string accessToken) => new(new BaseClientService.Initializer
        {
            HttpClientInitializer = GoogleCredential.FromAccessToken(accessToken),
            ApplicationName = ApplicationName,
        });

        private static bool IsAuthFailure(GoogleApiException ex) =>
            ex.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            && ex.Error?.Errors?.Any(e => e.Reason is "rateLimitExceeded" or "userRateLimitExceeded" or "quotaExceeded") != true;

        private CalendarAuthorizationException Forbidden(GoogleApiException ex) =>
            new(CalendarAuthorizationFailure.Forbidden,
                $"Google refused access to calendar \"{CalendarId}\" ({(int)ex.HttpStatusCode}). Reconnect it in the admin app under "
                + "Integrations > Google Calendar, leaving the calendar permission ticked on Google's screen.", ex);

        private static CalendarEvent? ToCalendarEvent(Event item)
        {
            if (item.Start?.DateTimeDateTimeOffset is DateTimeOffset start && item.End?.DateTimeDateTimeOffset is DateTimeOffset end)
            {
                return CalendarEvent.Timed(start, end);
            }

            if (TryParseDate(item.Start?.Date, out var startDate))
            {
                return CalendarEvent.AllDay(startDate, TryParseDate(item.End?.Date, out var endDate) ? endDate : startDate.AddDays(1));
            }

            return null;
        }

        private static bool TryParseDate(string? value, out DateOnly date) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
