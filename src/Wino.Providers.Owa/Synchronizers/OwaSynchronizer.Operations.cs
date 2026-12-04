#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MimeKit;
using Wino.Core.Domain.Entities.Calendar;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Extensions;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.AutomaticReplies;
using Wino.Core.Domain.Models.Calendar;
using Wino.Core.Domain.Models.Contacts;
using Wino.Core.Domain.Models.Synchronization;
using Wino.Core.Domain.Models.Tasks;
using Wino.Core.Requests.Bundles;
using Wino.Core.Requests.Calendar;
using Wino.Core.Requests.Category;
using Wino.Core.Requests.Folder;
using Wino.Core.Requests.Mail;
using Wino.Providers.Owa.Protocol;

namespace Wino.Providers.Owa.Synchronizers;

public sealed partial class OwaSynchronizer
{
    public override List<IRequestBundle<OwaRequest>> MarkRead(BatchMarkReadRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.MarkRead, item));

    public override List<IRequestBundle<OwaRequest>> ChangeFlag(BatchChangeFlagRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.ChangeFlag, item));

    public override List<IRequestBundle<OwaRequest>> Move(BatchMoveRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.Move, item));

    public override List<IRequestBundle<OwaRequest>> Archive(BatchArchiveRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.Archive, item));

    public override List<IRequestBundle<OwaRequest>> ChangeJunkState(BatchChangeJunkStateRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.ChangeJunkState, item));

    public override List<IRequestBundle<OwaRequest>> Delete(BatchDeleteRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.Delete, item));

    public override List<IRequestBundle<OwaRequest>> MoveToFocused(BatchMoveToFocusedRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.MoveToFocused, item));

    public override List<IRequestBundle<OwaRequest>> UpdateCategories(BatchMailCategoryAssignmentRequest request)
        => ForEachRequest(request, item => new OwaRequest(OwaRequestKind.UpdateCategories, item));

    public override List<IRequestBundle<OwaRequest>> CreateDraft(CreateDraftRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.CreateDraft, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> SendDraft(SendDraftRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.SendDraft, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> RenameFolder(RenameFolderRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.RenameFolder, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> EmptyFolder(EmptyFolderRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.EmptyFolder, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> MarkFolderAsRead(MarkFolderAsReadRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.MarkFolderAsRead, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> DeleteFolder(DeleteFolderRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.DeleteFolder, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> CreateSubFolder(CreateSubFolderRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.CreateSubFolder, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> CreateRootFolder(CreateRootFolderRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.CreateRootFolder, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> CreateCalendarEvent(CreateCalendarEventRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.CreateCalendarEvent, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> DeleteCalendarEvent(DeleteCalendarEventRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.DeleteCalendarEvent, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> AcceptEvent(AcceptEventRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.AcceptEvent, request), request, request)];

    public override List<IRequestBundle<OwaRequest>> TentativeEvent(TentativeEventRequest request)
        => [new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.TentativeEvent, request), request, request)];

    protected override IEnumerable<IRequestBundle<OwaRequest>> CreateDeclineEventBundles(IEnumerable<IRequestBase> requests)
        => requests.Select(r => (IRequestBundle<OwaRequest>)new HttpRequestBundle<OwaRequest>(new OwaRequest(OwaRequestKind.DeclineEvent, r), r, r));

    public override async Task ExecuteNativeRequestsAsync(
        List<IRequestBundle<OwaRequest>> batchedRequests,
        CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);

        foreach (var bundle in batchedRequests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await ExecuteSingleRequestAsync(bundle.NativeRequest, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                UiChanges.RevertBundle(bundle);

                var errorContext = new SynchronizerErrorContext
                {
                    Account = Account,
                    Exception = ex,
                    OperationType = bundle.NativeRequest.Kind.ToString(),
                    RequestBundle = bundle
                };

                var handled = await HandleRequestErrorAsync(_errorHandlerFactory, errorContext).ConfigureAwait(false);
                if (!handled)
                    throw;
            }
        }
    }

    private async Task ExecuteSingleRequestAsync(OwaRequest request, CancellationToken cancellationToken)
    {
        switch (request.Kind)
        {
            case OwaRequestKind.MarkRead when request.Payload is MarkReadRequest markRead:
                await _client.MarkReadAsync([markRead.Item.Id], markRead.IsRead, cancellationToken).ConfigureAwait(false);
                await _changeProcessor.ChangeMailReadStatusAsync(markRead.Item.Id, markRead.IsRead).ConfigureAwait(false);
                break;

            case OwaRequestKind.ChangeFlag when request.Payload is ChangeFlagRequest changeFlag:
                await _client.SetFlagAsync([changeFlag.Item.Id], changeFlag.IsFlagged, cancellationToken).ConfigureAwait(false);
                await _changeProcessor.ChangeFlagStatusAsync(changeFlag.Item.Id, changeFlag.IsFlagged).ConfigureAwait(false);
                break;

            case OwaRequestKind.Move when request.Payload is MoveRequest move:
                await _client.MoveItemsAsync([move.Item.Id], move.ToFolder.RemoteFolderId, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.Archive when request.Payload is ArchiveRequest archive:
                await _client.MoveItemsAsync([archive.Item.Id], archive.ToFolder.RemoteFolderId, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.ChangeJunkState when request.Payload is ChangeJunkStateRequest junk:
                if (junk.TargetFolder is not null)
                    await _client.MoveItemsAsync([junk.Item.Id], junk.TargetFolder.RemoteFolderId, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.Delete when request.Payload is DeleteRequest delete:
                await _client.DeleteItemsAsync([delete.Item.Id], hardDelete: true, cancellationToken).ConfigureAwait(false);
                await _changeProcessor.DeleteMailAsync(Account.Id, delete.Item.Id).ConfigureAwait(false);
                break;

            case OwaRequestKind.MoveToFocused when request.Payload is MoveToFocusedRequest focused:
                await _client.SetFocusedAsync([focused.Item.Id], focused.MoveToFocused, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.UpdateCategories when request.Payload is MailCategoryAssignmentRequest itemReq:
                var currentNames = await _mailCategoryService.GetCategoryNamesForMailAsync(itemReq.Item.UniqueId).ConfigureAwait(false);
                var updatedNames = new HashSet<string>(currentNames, StringComparer.OrdinalIgnoreCase);
                if (itemReq.IsAssigned)
                    updatedNames.Add(itemReq.CategoryName);
                else
                    updatedNames.Remove(itemReq.CategoryName);

                await _client.SetCategoriesAsync([itemReq.Item.Id], updatedNames, cancellationToken).ConfigureAwait(false);
                await _mailCategoryService.ReplaceMailAssignmentsAsync(Account.Id, itemReq.Item.UniqueId, updatedNames).ConfigureAwait(false);
                break;

            case OwaRequestKind.CreateDraft when request.Payload is CreateDraftRequest draftReq:
                var draftMime = draftReq.DraftPreperationRequest.CreatedLocalDraftMimeMessage;
                var draftTo = ExtractAddresses(draftMime?.To);
                var draftCc = ExtractAddresses(draftMime?.Cc);
                var draftBcc = ExtractAddresses(draftMime?.Bcc);
                var (createdId, _) = await _client.CreateMessageAsync(
                    draftMime?.Subject ?? string.Empty,
                    draftMime?.HtmlBody ?? draftMime?.TextBody ?? string.Empty,
                    draftTo,
                    draftCc,
                    draftBcc,
                    MailImportance.Normal,
                    sendImmediately: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(createdId))
                {
                    await _changeProcessor.MapLocalDraftAsync(Account.Id, draftReq.DraftPreperationRequest.CreatedLocalDraftCopy.UniqueId, createdId, draftReq.DraftPreperationRequest.CreatedLocalDraftCopy.Id, string.Empty).ConfigureAwait(false);
                }
                break;

            case OwaRequestKind.SendDraft when request.Payload is SendDraftRequest sendReq:
                var mime = sendReq.Request.Mime;
                var to = ExtractAddresses(mime?.To);
                var cc = ExtractAddresses(mime?.Cc);
                var bcc = ExtractAddresses(mime?.Bcc);
                var attachments = ExtractAttachments(mime);
                DateTimeOffset? deferredUtc = sendReq.Request.DeferredSendUtc.HasValue
                    ? new DateTimeOffset(DateTime.SpecifyKind(sendReq.Request.DeferredSendUtc.Value, DateTimeKind.Utc))
                    : null;

                await _client.CreateMessageAsync(
                    mime?.Subject ?? string.Empty,
                    mime?.HtmlBody ?? mime?.TextBody ?? string.Empty,
                    to,
                    cc,
                    bcc,
                    MailImportance.Normal,
                    sendImmediately: true,
                    deferredSendUtc: deferredUtc,
                    attachments: attachments,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                await _changeProcessor.DeleteMailAsync(Account.Id, sendReq.Request.MailItem.Id).ConfigureAwait(false);
                break;

            case OwaRequestKind.CreateRootFolder when request.Payload is CreateRootFolderRequest createRoot:
                await _client.CreateFolderAsync(createRoot.NewFolderName, parentFolderId: null, cancellationToken).ConfigureAwait(false);
                await SynchronizeFoldersAsync(cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.CreateSubFolder when request.Payload is CreateSubFolderRequest createSub:
                await _client.CreateFolderAsync(createSub.NewFolderName, createSub.Folder.RemoteFolderId, cancellationToken).ConfigureAwait(false);
                await SynchronizeFoldersAsync(cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.RenameFolder when request.Payload is RenameFolderRequest rename:
                await _client.RenameFolderAsync(rename.Folder.RemoteFolderId, rename.NewFolderName, cancellationToken).ConfigureAwait(false);
                rename.Folder.FolderName = rename.NewFolderName;
                await _changeProcessor.UpdateFolderAsync(rename.Folder).ConfigureAwait(false);
                break;

            case OwaRequestKind.DeleteFolder when request.Payload is DeleteFolderRequest delFolder:
                await _client.DeleteFolderAsync(delFolder.Folder.RemoteFolderId, cancellationToken).ConfigureAwait(false);
                await _changeProcessor.DeleteFolderAsync(Account.Id, delFolder.Folder.RemoteFolderId).ConfigureAwait(false);
                break;

            case OwaRequestKind.EmptyFolder when request.Payload is EmptyFolderRequest empty:
                await _client.EmptyFolderAsync(empty.Folder.RemoteFolderId, deleteSubFolders: false, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.MarkFolderAsRead when request.Payload is MarkFolderAsReadRequest markAll:
                await _client.MarkFolderAsReadAsync(markAll.Folder.RemoteFolderId, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.CreateCalendarEvent when request.Payload is CreateCalendarEventRequest createEv:
                var prepared = createEv.PreparedItem;
                var startUtc = prepared.StartDate.ToUniversalTime();
                var endUtc = prepared.EndDate.ToUniversalTime();
                var attendeeEmails = createEv.PreparedEvent.Attendees?.Select(a => a.Email).Where(e => !string.IsNullOrWhiteSpace(e));
                var (createdEventId, _) = await _client.CreateCalendarEventAsync(
                    createEv.AssignedCalendar?.RemoteCalendarId ?? string.Empty,
                    prepared.Title ?? string.Empty,
                    prepared.Description,
                    prepared.Location,
                    startUtc,
                    endUtc,
                    prepared.IsAllDayEvent,
                    attendeeEmails,
                    createEv.PreparedEvent.Reminders is { Count: > 0 },
                    createEv.PreparedEvent.Reminders is { Count: > 0 } ? (int)(createEv.PreparedEvent.Reminders[0].DurationInSeconds / 60) : 15,
                    cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(createdEventId))
                {
                    await _changeProcessor.PersistCreatedCalendarEventAsync(
                        prepared,
                        createEv.PreparedEvent.Attendees ?? [],
                        createEv.PreparedEvent.Reminders ?? [],
                        createdEventId).ConfigureAwait(false);
                }
                break;

            case OwaRequestKind.DeleteCalendarEvent when request.Payload is DeleteCalendarEventRequest delEv:
                await _client.DeleteItemsAsync([delEv.Item.RemoteEventId], hardDelete: false, cancellationToken).ConfigureAwait(false);
                await _changeProcessor.DeleteCalendarItemAsync(delEv.Item.RemoteEventId, delEv.Item.CalendarId).ConfigureAwait(false);
                break;

            case OwaRequestKind.AcceptEvent when request.Payload is AcceptEventRequest acceptEv:
                await _client.RespondToCalendarEventAsync(acceptEv.Item.RemoteEventId, "Accept", acceptEv.ResponseMessage, sendResponse: true, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.TentativeEvent when request.Payload is TentativeEventRequest tentEv:
                await _client.RespondToCalendarEventAsync(tentEv.Item.RemoteEventId, "Tentative", tentEv.ResponseMessage, sendResponse: true, cancellationToken).ConfigureAwait(false);
                break;

            case OwaRequestKind.DeclineEvent when request.Payload is DeclineEventRequest declineEv:
                await _client.RespondToCalendarEventAsync(declineEv.Item.RemoteEventId, "Decline", declineEv.ResponseMessage, sendResponse: true, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    protected override async Task<CalendarSynchronizationResult> SynchronizeCalendarEventsInternalAsync(
        CalendarSynchronizationOptions options,
        CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);

        var remoteCalendars = await _client.FindCalendarFoldersAsync(cancellationToken).ConfigureAwait(false);
        var localCalendars = await _changeProcessor.GetAccountCalendarsAsync(Account.Id).ConfigureAwait(false);
        var localByRemoteId = localCalendars
            .Where(c => !string.IsNullOrWhiteSpace(c.RemoteCalendarId))
            .ToDictionary(c => c.RemoteCalendarId, StringComparer.Ordinal);

        var activeCalendars = new List<AccountCalendar>();

        foreach (var remote in remoteCalendars)
        {
            if (localByRemoteId.TryGetValue(remote.Id, out var existing))
            {
                activeCalendars.Add(existing);
            }
            else
            {
                var created = new AccountCalendar
                {
                    Id = Guid.NewGuid(),
                    AccountId = Account.Id,
                    RemoteCalendarId = remote.Id,
                    Name = remote.Name,
                    IsPrimary = remote.IsDefault,
                    IsSynchronizationEnabled = true,
                    BackgroundColorHex = remote.ColorHex ?? "#0078D4"
                };
                await _changeProcessor.InsertAccountCalendarAsync(created).ConfigureAwait(false);
                activeCalendars.Add(created);
            }
        }

        if (options.Type == CalendarSynchronizationType.CalendarMetadata)
            return CalendarSynchronizationResult.Empty;

        var startUtc = DateTimeOffset.UtcNow.AddMonths(-2);
        var endUtc = DateTimeOffset.UtcNow.AddMonths(6);

        foreach (var cal in activeCalendars.Where(c => c.IsSynchronizationEnabled && !string.IsNullOrWhiteSpace(c.RemoteCalendarId)))
        {
            var events = await _client.FindCalendarEventsAsync(cal.RemoteCalendarId, startUtc, endUtc, cancellationToken).ConfigureAwait(false);
            foreach (var ev in events)
            {
                await _changeProcessor.ManageCalendarEventAsync(ev, cal, Account).ConfigureAwait(false);
            }
        }

        return CalendarSynchronizationResult.Empty;
    }

    protected override async Task<ContactSynchronizationResult> SynchronizeContactsInternalAsync(
        ContactSynchronizationOptions options,
        CancellationToken cancellationToken = default)
    {
        if (Account.ContactIntegrationSource == AccountIntegrationSource.Local)
            return await _localContactSynchronizer.SynchronizeAsync(options, cancellationToken).ConfigureAwait(false);

        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);
        var addressBook = await _contactService.GetOrCreateProviderAddressBookAsync(
            Account.Id,
            ContactSourceKind.Outlook,
            "owa:contacts",
            "Contacts",
            isDefault: true).ConfigureAwait(false);

        var remoteContacts = await _client.FindContactsAsync(offset: 0, maxEntries: 200, cancellationToken).ConfigureAwait(false);

        var contacts = remoteContacts
            .Select(c => new { Contact = c, Email = c.EmailAddress1 ?? c.EmailAddress2 })
            .Where(x => !string.IsNullOrWhiteSpace(x.Email))
            .Select(x => new AccountContact
            {
                Id = Guid.NewGuid(),
                AddressBookId = addressBook.Id,
                RemoteId = x.Contact.Id,
                Address = x.Email!,
                Name = string.IsNullOrWhiteSpace(x.Contact.DisplayName) ? x.Email! : x.Contact.DisplayName,
                GivenName = x.Contact.GivenName ?? string.Empty,
                Surname = x.Contact.Surname ?? string.Empty,
                CompanyName = x.Contact.CompanyName ?? string.Empty,
                JobTitle = x.Contact.JobTitle ?? string.Empty,
                Department = x.Contact.Department ?? string.Empty
            })
            .ToList();

        await _contactService.ReplaceAddressBookAsync(addressBook.Id, contacts, string.Empty).ConfigureAwait(false);
        return ContactSynchronizationResult.Empty;
    }

    protected override Task<TaskSynchronizationResult> SynchronizeTasksInternalAsync(
        TaskSynchronizationOptions options,
        CancellationToken cancellationToken = default)
        => _localTaskSynchronizer.SynchronizeAsync(options, cancellationToken);

    public async Task<AutomaticReplySettings> GetAutomaticRepliesAsync(CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);
        var oof = await _client.GetOofSettingsAsync(cancellationToken).ConfigureAwait(false);

        return new AutomaticReplySettings
        {
            Status = oof.State switch
            {
                "Enabled" => AutomaticReplyStatus.AlwaysEnabled,
                "Scheduled" => AutomaticReplyStatus.Scheduled,
                _ => AutomaticReplyStatus.Disabled
            },
            ExternalAudience = oof.ExternalAudience switch
            {
                "Known" => AutomaticReplyExternalAudience.ContactsOnly,
                "None" => AutomaticReplyExternalAudience.None,
                _ => AutomaticReplyExternalAudience.All
            },
            InternalMessageHtml = oof.InternalReplyHtml,
            ExternalMessageHtml = oof.ExternalReplyHtml,
            ScheduledStartUtc = oof.StartTimeUtc,
            ScheduledEndUtc = oof.EndTimeUtc,
            SupportsExternalAudience = true,
            SupportsSeparateExternalMessage = true
        };
    }

    public async Task<AutomaticReplySettings> SetAutomaticRepliesAsync(AutomaticReplyUpdate update, CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);

        var oof = new OwaOofSettings(
            update.Status switch
            {
                AutomaticReplyStatus.AlwaysEnabled => "Enabled",
                AutomaticReplyStatus.Scheduled => "Scheduled",
                _ => "Disabled"
            },
            update.ExternalAudience switch
            {
                AutomaticReplyExternalAudience.ContactsOnly => "Known",
                AutomaticReplyExternalAudience.None => "None",
                _ => "All"
            },
            update.ScheduledStartUtc,
            update.ScheduledEndUtc,
            update.InternalMessageHtml ?? string.Empty,
            update.ExternalMessageHtml ?? string.Empty);

        await _client.SetOofSettingsAsync(oof, cancellationToken).ConfigureAwait(false);
        return await GetAutomaticRepliesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static List<OwaEmailAddress> ExtractAddresses(InternetAddressList? list)
    {
        var result = new List<OwaEmailAddress>();
        if (list is null)
            return result;

        foreach (var mailbox in list.Mailboxes)
        {
            if (!string.IsNullOrWhiteSpace(mailbox.Address))
            {
                result.Add(new OwaEmailAddress(mailbox.Name ?? mailbox.Address, mailbox.Address));
            }
        }

        return result;
    }

    private static List<OwaAttachmentPayload> ExtractAttachments(MimeMessage? mime)
    {
        var result = new List<OwaAttachmentPayload>();
        if (mime is null)
            return result;

        foreach (var part in mime.Attachments.OfType<MimePart>())
        {
            using var ms = new System.IO.MemoryStream();
            part.Content?.DecodeTo(ms);
            result.Add(new OwaAttachmentPayload(
                part.FileName ?? "attachment",
                part.ContentType?.MimeType ?? "application/octet-stream",
                ms.ToArray(),
                part.ContentDisposition?.Disposition == ContentDisposition.Inline,
                part.ContentId));
        }

        return result;
    }
}
