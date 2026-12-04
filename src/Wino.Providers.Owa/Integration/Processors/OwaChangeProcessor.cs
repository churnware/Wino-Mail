#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Wino.Core.Domain.Entities.Calendar;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Calendar;
using Wino.Core.Integration.Processors;
using Wino.Providers.Owa.Protocol;
using Wino.Services;
using Wino.Services.Interfaces;

namespace Wino.Providers.Owa.Integration.Processors;

public sealed class OwaChangeProcessor(
    IDatabaseService databaseService,
    IMessenger messenger,
    IFolderService folderService,
    ICalendarService calendarService,
    IMailService mailService,
    IAccountService accountService,
    IMimeFileService mimeFileService,
    IContactService contactService = null!,
    ITaskService taskService = null!)
    : DefaultChangeProcessor(databaseService, messenger, folderService, mailService, calendarService, accountService, mimeFileService, contactService, taskService),
      IOwaChangeProcessor
{
    public Task UpdateFolderDeltaSynchronizationIdentifierAsync(Guid folderId, string synchronizationIdentifier)
        => Connection.ExecuteAsync("UPDATE MailItemFolder SET DeltaToken = ? WHERE Id = ?", synchronizationIdentifier, folderId);

    public async Task<string> ResetFolderDeltaTokenAsync(Guid folderId)
    {
        var folder = await FolderService.GetFolderAsync(folderId).ConfigureAwait(false);
        if (folder is not null)
        {
            folder.DeltaToken = string.Empty;
            await FolderService.UpdateFolderAsync(folder).ConfigureAwait(false);
        }

        return string.Empty;
    }

    public async Task ManageCalendarEventAsync(OwaCalendarItem calendarEvent, AccountCalendar assignedCalendar, MailAccount organizerAccount)
    {
        var savingItem = await CalendarService.GetCalendarItemAsync(assignedCalendar.Id, calendarEvent.Id).ConfigureAwait(false);
        bool isNewItem = savingItem is null;

        if (savingItem is null)
        {
            savingItem = new CalendarItem { Id = Guid.NewGuid() };
        }

        var startLocal = calendarEvent.Start.LocalDateTime;
        var endLocal = calendarEvent.End.LocalDateTime;
        var durationInSeconds = Math.Max(0, (endLocal - startLocal).TotalSeconds);

        savingItem.RemoteEventId = calendarEvent.Id;
        savingItem.StartDate = startLocal;
        savingItem.DurationInSeconds = durationInSeconds;
        savingItem.StartTimeZone = calendarEvent.StartTimeZone ?? string.Empty;
        savingItem.EndTimeZone = calendarEvent.EndTimeZone ?? string.Empty;
        savingItem.Title = calendarEvent.Subject;
        savingItem.Description = calendarEvent.BodyHtml ?? string.Empty;
        savingItem.Location = calendarEvent.Location ?? string.Empty;
        savingItem.CalendarId = assignedCalendar.Id;
        savingItem.AssignedCalendar = assignedCalendar;
        savingItem.OrganizerEmail = calendarEvent.OrganizerEmail ?? string.Empty;
        savingItem.OrganizerDisplayName = calendarEvent.OrganizerName ?? string.Empty;
        savingItem.DirectJoinLink = CalendarJoinLinkResolver.ResolveDirectJoinLink(calendarEvent.OnlineMeetingUrl ?? string.Empty, calendarEvent.BodyHtml ?? string.Empty);
        savingItem.IsHidden = calendarEvent.IsCancelled;
        savingItem.IsLocked = !calendarEvent.IsOrganizer;

        savingItem.Visibility = calendarEvent.Sensitivity switch
        {
            "Personal" or "Private" => CalendarItemVisibility.Private,
            "Confidential" => CalendarItemVisibility.Confidential,
            _ => CalendarItemVisibility.Public
        };

        savingItem.ShowAs = calendarEvent.LegacyFreeBusyStatus switch
        {
            "Free" => CalendarItemShowAs.Free,
            "Tentative" => CalendarItemShowAs.Tentative,
            "OOF" => CalendarItemShowAs.OutOfOffice,
            "WorkingElsewhere" => CalendarItemShowAs.WorkingElsewhere,
            _ => CalendarItemShowAs.Busy
        };

        savingItem.Status = calendarEvent.MyResponseType switch
        {
            "NoResponseReceived" or "Unknown" => CalendarItemStatus.NotResponded,
            "Tentative" => CalendarItemStatus.Tentative,
            "Decline" => CalendarItemStatus.Cancelled,
            _ => CalendarItemStatus.Accepted
        };

        if (savingItem.Status == CalendarItemStatus.Cancelled)
        {
            savingItem.IsHidden = true;
        }

        List<CalendarEventAttendee> attendees = calendarEvent.Attendees.Count > 0
            ? calendarEvent.Attendees.Select(a => new CalendarEventAttendee
            {
                Id = Guid.NewGuid(),
                CalendarItemId = savingItem.Id,
                Name = a.Name,
                Email = a.Email,
                IsOptionalAttendee = a.IsOptional,
                IsOrganizer = string.Equals(a.Email, calendarEvent.OrganizerEmail, StringComparison.OrdinalIgnoreCase),
                AttendenceStatus = a.ResponseType switch
                {
                    "Accept" => AttendeeStatus.Accepted,
                    "Decline" => AttendeeStatus.Declined,
                    "Tentative" => AttendeeStatus.Tentative,
                    _ => AttendeeStatus.NeedsAction
                }
            }).ToList()
            : [];

        if (isNewItem)
        {
            await CalendarService.CreateNewCalendarItemAsync(savingItem, attendees).ConfigureAwait(false);
        }
        else
        {
            await CalendarService.UpdateCalendarItemAsync(savingItem, attendees).ConfigureAwait(false);
        }

        if (calendarEvent.IsReminderSet && calendarEvent.ReminderMinutesBeforeStart >= 0)
        {
            var reminders = new List<Reminder>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    CalendarItemId = savingItem.Id,
                    DurationInSeconds = calendarEvent.ReminderMinutesBeforeStart * 60,
                    ReminderType = CalendarItemReminderType.Popup
                }
            };

            if (isNewItem)
            {
                await CalendarService.SaveRemindersAsync(savingItem.Id, reminders).ConfigureAwait(false);
            }
            else
            {
                var stored = await CalendarService.GetRemindersAsync(savingItem.Id).ConfigureAwait(false);
                var reconciled = ReminderSyncPlan.Reconcile(stored, reminders, CalendarCapabilities.Outlook, savingItem.Id);
                if (reconciled is not null)
                    await CalendarService.SaveRemindersAsync(savingItem.Id, reconciled).ConfigureAwait(false);
            }
        }
    }
}
