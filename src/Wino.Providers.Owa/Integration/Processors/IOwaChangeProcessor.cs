#nullable enable
using System;
using System.Threading.Tasks;
using Wino.Core.Domain.Entities.Calendar;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Integration.Processors;
using Wino.Providers.Owa.Protocol;

namespace Wino.Providers.Owa.Integration.Processors;

public interface IOwaChangeProcessor : IDefaultChangeProcessor
{
    Task UpdateFolderDeltaSynchronizationIdentifierAsync(Guid folderId, string synchronizationIdentifier);

    Task<string> ResetFolderDeltaTokenAsync(Guid folderId);

    Task ManageCalendarEventAsync(OwaCalendarItem calendarEvent, AccountCalendar assignedCalendar, MailAccount organizerAccount);
}
