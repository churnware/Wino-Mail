#nullable enable
using System;
using System.Collections.Generic;
using Wino.Core.Domain.Enums;

namespace Wino.Providers.Owa.Protocol;

public sealed record OwaSessionData(
    string? MailboxAddress,
    string? DisplayName,
    List<string> Aliases);

public sealed record OwaFolderItem(
    string Id,
    string? ChangeKey,
    string? ParentFolderId,
    string DisplayName,
    string? FolderClass,
    string? DistinguishedFolderId,
    int TotalCount,
    int UnreadCount,
    int ChildFolderCount);

public sealed record OwaEmailAddress(string Name, string Address);

public sealed record OwaMessageItem(
    string Id,
    string? ChangeKey,
    string? ParentFolderId,
    string? ConversationId,
    string? InternetMessageId,
    string? Subject,
    string? Preview,
    OwaEmailAddress? From,
    List<OwaEmailAddress> ToRecipients,
    List<OwaEmailAddress> CcRecipients,
    List<OwaEmailAddress> BccRecipients,
    DateTimeOffset? DateTimeReceived,
    DateTimeOffset? DateTimeSent,
    DateTimeOffset? DateTimeCreated,
    bool IsRead,
    bool IsDraft,
    bool HasAttachments,
    bool IsFlagged,
    bool IsFocused,
    bool IsReadReceiptRequested,
    MailImportance Importance,
    List<string> Categories,
    string? InReplyTo,
    string? References,
    string? ItemClass);

public sealed record OwaSyncChange(
    string ChangeType,
    OwaMessageItem? Message,
    string? DeletedItemId,
    string? ReadFlagItemId,
    bool? ReadFlagValue);

public sealed record OwaSyncFolderItemsResult(
    string SyncState,
    bool IncludesLastItemInRange,
    List<OwaSyncChange> Changes);

public sealed record OwaCategoryItem(
    string Id,
    string Name,
    int ColorIndex);

public sealed record OwaCalendarFolder(
    string Id,
    string? ChangeKey,
    string Name,
    bool IsDefault,
    string? ColorHex);

public sealed record OwaCalendarAttendee(
    string Name,
    string Email,
    string ResponseType,
    bool IsOptional);

public sealed record OwaCalendarItem(
    string Id,
    string? ChangeKey,
    string? CalendarFolderId,
    string Subject,
    string? BodyHtml,
    string? Location,
    DateTimeOffset Start,
    DateTimeOffset End,
    string? StartTimeZone,
    string? EndTimeZone,
    bool IsAllDay,
    bool IsCancelled,
    bool IsOrganizer,
    string? OrganizerName,
    string? OrganizerEmail,
    string? MyResponseType,
    string? LegacyFreeBusyStatus,
    string? Sensitivity,
    bool IsReminderSet,
    int ReminderMinutesBeforeStart,
    string? OnlineMeetingUrl,
    string? CalendarItemType,
    string? Uid,
    List<OwaCalendarAttendee> Attendees);

public sealed record OwaContactItem(
    string Id,
    string? ChangeKey,
    string DisplayName,
    string? GivenName,
    string? Surname,
    string? EmailAddress1,
    string? EmailAddress2,
    string? BusinessPhone,
    string? MobilePhone,
    string? HomePhone,
    string? CompanyName,
    string? JobTitle,
    string? Department,
    string? Notes);

public sealed record OwaOofSettings(
    string State,
    string ExternalAudience,
    DateTimeOffset? StartTimeUtc,
    DateTimeOffset? EndTimeUtc,
    string InternalReplyHtml,
    string ExternalReplyHtml);

public sealed record OwaInboxRule(
    string RuleId,
    string DisplayName,
    int Priority,
    bool IsEnabled,
    List<string> FromAddresses,
    List<string> ContainsSubjectStrings,
    List<string> ContainsBodyStrings,
    List<string> ContainsSenderStrings,
    bool HasAttachment,
    string? MoveToFolderId,
    bool MarkAsRead,
    bool Delete,
    bool StopProcessingRules);

public sealed record OwaAttachmentPayload(
    string Name,
    string ContentType,
    byte[] ContentBytes,
    bool IsInline,
    string? ContentId);

public enum OwaRequestKind
{
    MarkRead,
    ChangeFlag,
    Move,
    Archive,
    ChangeJunkState,
    Delete,
    MoveToFocused,
    UpdateCategories,
    CreateCategory,
    UpdateCategory,
    DeleteCategory,
    CreateDraft,
    SendDraft,
    SendReadReceipt,
    RenameFolder,
    EmptyFolder,
    MarkFolderAsRead,
    DeleteFolder,
    CreateSubFolder,
    CreateRootFolder,
    CreateCalendarEvent,
    UpdateCalendarEvent,
    ChangeStartAndEndDate,
    DeleteCalendarEvent,
    AcceptEvent,
    DeclineEvent,
    TentativeEvent
}

public sealed record OwaRequest(OwaRequestKind Kind, object Payload);
