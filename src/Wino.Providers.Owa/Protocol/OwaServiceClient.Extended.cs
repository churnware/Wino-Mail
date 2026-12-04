#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Wino.Providers.Owa.Protocol;

public sealed partial class OwaServiceClient
{
    public async Task<List<OwaCategoryItem>> GetCategoryListAsync(CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "GetUserConfigurationRequest:#Exchange",
            ["UserConfigurationName"] = new JsonObject
            {
                ["__type"] = "UserConfigurationNameType:#Exchange",
                ["Name"] = "CategoryList",
                ["BaseFolderId"] = new JsonObject
                {
                    ["__type"] = "DistinguishedFolderId:#Exchange",
                    ["Id"] = "calendar"
                }
            },
            ["UserConfigurationProperties"] = "XmlData"
        };

        using var doc = await InvokeActionAsync("GetUserConfiguration", "GetUserConfigurationJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        return ParseCategoryListResponse(doc.RootElement);
    }

    public static List<OwaCategoryItem> ParseCategoryListResponse(JsonElement root)
    {
        var categories = new List<OwaCategoryItem>();
        if (!TryGetResponseMessages(root, out var items))
            return categories;

        foreach (var resp in items.EnumerateArray())
        {
            var code = GetString(resp, "ResponseCode");
            if (string.Equals(code, "ErrorItemNotFound", StringComparison.OrdinalIgnoreCase))
                return categories;

            ThrowIfErrorResponse(resp);

            if (TryGetProperty(resp, "UserConfiguration", out var cfg))
            {
                var xmlBase64 = GetString(cfg, "XmlData");
                if (string.IsNullOrWhiteSpace(xmlBase64))
                    continue;

                var xmlBytes = Convert.FromBase64String(xmlBase64);
                var xmlText = Encoding.UTF8.GetString(xmlBytes).TrimStart('\uFEFF');
                var xdoc = XDocument.Parse(xmlText);

                foreach (var el in xdoc.Descendants().Where(e => e.Name.LocalName == "category"))
                {
                    var name = el.Attribute("name")?.Value;
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var guid = el.Attribute("guid")?.Value ?? Guid.NewGuid().ToString("B");
                    var color = int.TryParse(el.Attribute("color")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) ? idx : -1;
                    categories.Add(new OwaCategoryItem(guid, name, color));
                }
            }
        }

        return categories;
    }

    public async Task SaveCategoryListAsync(IEnumerable<OwaCategoryItem> categories, CancellationToken cancellationToken = default)
    {
        XNamespace ns = "CategoryList.xsd";
        var rootEl = new XElement(ns + "categories",
            categories.Select(c => new XElement(ns + "category",
                new XAttribute("name", c.Name),
                new XAttribute("color", c.ColorIndex.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("keyboardShortcut", "0"),
                new XAttribute("guid", string.IsNullOrWhiteSpace(c.Id) ? Guid.NewGuid().ToString("B") : c.Id))));

        var xmlBytes = Encoding.UTF8.GetBytes(new XDocument(new XDeclaration("1.0", "utf-8", "yes"), rootEl).ToString(SaveOptions.DisableFormatting));

        var body = new JsonObject
        {
            ["__type"] = "UpdateUserConfigurationRequest:#Exchange",
            ["UserConfiguration"] = new JsonObject
            {
                ["__type"] = "UserConfiguration:#Exchange",
                ["UserConfigurationName"] = new JsonObject
                {
                    ["__type"] = "UserConfigurationNameType:#Exchange",
                    ["Name"] = "CategoryList",
                    ["BaseFolderId"] = new JsonObject
                    {
                        ["__type"] = "DistinguishedFolderId:#Exchange",
                        ["Id"] = "calendar"
                    }
                },
                ["XmlData"] = Convert.ToBase64String(xmlBytes)
            }
        };

        using var doc = await InvokeActionAsync("UpdateUserConfiguration", "UpdateUserConfigurationJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task<List<OwaCalendarFolder>> FindCalendarFoldersAsync(CancellationToken cancellationToken = default)
    {
        var result = new List<OwaCalendarFolder>();

        var getDefaultBody = new JsonObject
        {
            ["__type"] = "GetFolderRequest:#Exchange",
            ["FolderShape"] = new JsonObject
            {
                ["__type"] = "FolderResponseShape:#Exchange",
                ["BaseShape"] = "Default"
            },
            ["FolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "DistinguishedFolderId:#Exchange",
                    ["Id"] = "calendar"
                }
            })
        };

        using (var defaultDoc = await InvokeActionAsync("GetFolder", "GetFolderJsonRequest:#Exchange", getDefaultBody, cancellationToken).ConfigureAwait(false))
        {
            if (TryGetResponseMessages(defaultDoc.RootElement, out var items))
            {
                foreach (var resp in items.EnumerateArray())
                {
                    ThrowIfErrorResponse(resp);
                    if (TryGetProperty(resp, "Folders", out var folders) && folders.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in folders.EnumerateArray())
                        {
                            var id = GetNestedString(f, "FolderId", "Id");
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                result.Add(new OwaCalendarFolder(id, GetNestedString(f, "FolderId", "ChangeKey"), GetString(f, "DisplayName") ?? "Calendar", true, null));
                            }
                        }
                    }
                }
            }
        }

        var findSubBody = new JsonObject
        {
            ["__type"] = "FindFolderRequest:#Exchange",
            ["Traversal"] = "Shallow",
            ["FolderShape"] = new JsonObject
            {
                ["__type"] = "FolderResponseShape:#Exchange",
                ["BaseShape"] = "Default"
            },
            ["ParentFolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "DistinguishedFolderId:#Exchange",
                    ["Id"] = "calendar"
                }
            }),
            ["Paging"] = new JsonObject
            {
                ["__type"] = "IndexedPageView:#Exchange",
                ["BasePoint"] = "Beginning",
                ["Offset"] = 0,
                ["MaxEntriesReturned"] = 50
            },
            ["ReturnParentFolder"] = true
        };

        using (var subDoc = await InvokeActionAsync("FindFolder", "FindFolderJsonRequest:#Exchange", findSubBody, cancellationToken).ConfigureAwait(false))
        {
            if (TryGetResponseMessages(subDoc.RootElement, out var items))
            {
                foreach (var resp in items.EnumerateArray())
                {
                    ThrowIfErrorResponse(resp);
                    if (TryGetProperty(resp, "RootFolder", out var rootFolder) &&
                        TryGetProperty(rootFolder, "Folders", out var folders) &&
                        folders.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in folders.EnumerateArray())
                        {
                            var id = GetNestedString(f, "FolderId", "Id");
                            if (!string.IsNullOrWhiteSpace(id) && result.All(c => c.Id != id))
                            {
                                result.Add(new OwaCalendarFolder(id, GetNestedString(f, "FolderId", "ChangeKey"), GetString(f, "DisplayName") ?? "Calendar", false, null));
                            }
                        }
                    }
                }
            }
        }

        return result;
    }

    public async Task<List<OwaCalendarItem>> FindCalendarEventsAsync(
        string calendarFolderId,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "FindItemRequest:#Exchange",
            ["Traversal"] = "Shallow",
            ["ItemShape"] = new JsonObject
            {
                ["__type"] = "ItemResponseShape:#Exchange",
                ["BaseShape"] = "AllProperties"
            },
            ["ParentFolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = calendarFolderId
                }
            }),
            ["Paging"] = new JsonObject
            {
                ["__type"] = "CalendarPageView:#Exchange",
                ["StartDate"] = startUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["EndDate"] = endUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["MaxEntriesReturned"] = 250
            }
        };

        using var doc = await InvokeActionAsync("FindItem", "FindItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        return ParseCalendarItemsResponse(doc.RootElement, calendarFolderId);
    }

    public static List<OwaCalendarItem> ParseCalendarItemsResponse(JsonElement root, string? calendarFolderId = null)
    {
        var result = new List<OwaCalendarItem>();
        if (!TryGetResponseMessages(root, out var items))
            return result;

        foreach (var resp in items.EnumerateArray())
        {
            ThrowIfErrorResponse(resp);
            if (!TryGetProperty(resp, "RootFolder", out var rootFolder) ||
                !TryGetProperty(rootFolder, "Items", out var events) ||
                events.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var ev in events.EnumerateArray())
            {
                var id = GetNestedString(ev, "ItemId", "Id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                var start = GetDateTimeOffset(ev, "Start") ?? DateTimeOffset.UtcNow;
                var end = GetDateTimeOffset(ev, "End") ?? start.AddHours(1);

                var attendees = new List<OwaCalendarAttendee>();
                ParseAttendees(ev, "RequiredAttendees", isOptional: false, attendees);
                ParseAttendees(ev, "OptionalAttendees", isOptional: true, attendees);

                string? organizerName = null;
                string? organizerEmail = null;
                if (TryGetProperty(ev, "Organizer", out var org) && TryGetProperty(org, "Mailbox", out var orgMailbox))
                {
                    organizerName = GetString(orgMailbox, "Name");
                    organizerEmail = GetString(orgMailbox, "EmailAddress");
                }

                string? bodyHtml = null;
                if (TryGetProperty(ev, "Body", out var bodyEl))
                {
                    bodyHtml = GetString(bodyEl, "Value");
                }

                string? location = null;
                if (TryGetProperty(ev, "Location", out var locEl))
                {
                    location = locEl.ValueKind == JsonValueKind.String
                        ? locEl.GetString()
                        : GetString(locEl, "DisplayName");
                }

                result.Add(new OwaCalendarItem(
                    id,
                    GetNestedString(ev, "ItemId", "ChangeKey"),
                    calendarFolderId,
                    GetString(ev, "Subject") ?? string.Empty,
                    bodyHtml,
                    location,
                    start,
                    end,
                    GetNestedString(ev, "StartTimeZone", "Id"),
                    GetNestedString(ev, "EndTimeZone", "Id"),
                    GetBool(ev, "IsAllDayEvent"),
                    GetBool(ev, "IsCancelled"),
                    GetBool(ev, "IsOrganizer", defaultValue: true),
                    organizerName,
                    organizerEmail,
                    GetString(ev, "MyResponseType"),
                    GetString(ev, "LegacyFreeBusyStatus"),
                    GetString(ev, "Sensitivity"),
                    GetBool(ev, "ReminderIsSet"),
                    GetInt(ev, "ReminderMinutesBeforeStart", 15),
                    GetString(ev, "JoinOnlineMeetingUrl"),
                    GetString(ev, "CalendarItemType"),
                    GetString(ev, "UID"),
                    attendees));
            }
        }

        return result;
    }

    private static void ParseAttendees(JsonElement ev, string propertyName, bool isOptional, List<OwaCalendarAttendee> output)
    {
        if (!TryGetProperty(ev, propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        foreach (var att in arr.EnumerateArray())
        {
            if (TryGetProperty(att, "Mailbox", out var mailbox))
            {
                var email = GetString(mailbox, "EmailAddress");
                if (string.IsNullOrWhiteSpace(email))
                    continue;

                var name = GetString(mailbox, "Name") ?? email;
                var response = GetString(att, "ResponseType") ?? "Unknown";
                output.Add(new OwaCalendarAttendee(name, email, response, isOptional));
            }
        }
    }

    public async Task<(string Id, string? ChangeKey)> CreateCalendarEventAsync(
        string calendarFolderId,
        string subject,
        string? bodyHtml,
        string? location,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        bool isAllDay,
        IEnumerable<string>? requiredAttendees,
        bool hasReminder,
        int reminderMinutes,
        CancellationToken cancellationToken = default)
    {
        var item = new JsonObject
        {
            ["__type"] = "CalendarItem:#Exchange",
            ["Subject"] = subject ?? string.Empty,
            ["Start"] = startUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["End"] = endUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["IsAllDayEvent"] = isAllDay,
            ["ReminderIsSet"] = hasReminder,
            ["ReminderMinutesBeforeStart"] = reminderMinutes
        };

        if (!string.IsNullOrWhiteSpace(bodyHtml))
        {
            item["Body"] = new JsonObject
            {
                ["__type"] = "BodyContentType:#Exchange",
                ["BodyType"] = "HTML",
                ["Value"] = bodyHtml
            };
        }

        if (!string.IsNullOrWhiteSpace(location))
        {
            item["Location"] = new JsonObject
            {
                ["__type"] = "EnhancedLocation:#Exchange",
                ["DisplayName"] = location
            };
        }

        var attendeeList = requiredAttendees?.Where(a => !string.IsNullOrWhiteSpace(a)).ToList();
        if (attendeeList is { Count: > 0 })
        {
            var attArray = new JsonArray();
            foreach (var email in attendeeList)
            {
                attArray.Add((JsonNode)new JsonObject
                {
                    ["__type"] = "AttendeeType:#Exchange",
                    ["Mailbox"] = new JsonObject
                    {
                        ["__type"] = "EmailAddress:#Exchange",
                        ["EmailAddress"] = email,
                        ["RoutingType"] = "SMTP"
                    }
                });
            }
            item["RequiredAttendees"] = attArray;
        }

        var body = new JsonObject
        {
            ["__type"] = "CreateItemRequest:#Exchange",
            ["SendMeetingInvitations"] = attendeeList is { Count: > 0 } ? "SendToAllAndSaveCopy" : "SendToNone",
            ["SavedItemFolderId"] = new JsonObject
            {
                ["__type"] = "TargetFolderId:#Exchange",
                ["BaseFolderId"] = string.IsNullOrWhiteSpace(calendarFolderId)
                    ? new JsonObject { ["__type"] = "DistinguishedFolderId:#Exchange", ["Id"] = "calendar" }
                    : new JsonObject { ["__type"] = "FolderId:#Exchange", ["Id"] = calendarFolderId }
            },
            ["Items"] = new JsonArray(new JsonNode?[] { item })
        };

        using var doc = await InvokeActionAsync("CreateItem", "CreateItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        return ExtractSingleCreatedItemId(doc.RootElement);
    }

    public async Task RespondToCalendarEventAsync(
        string remoteEventId,
        string responseType,
        string? messageBody,
        bool sendResponse,
        CancellationToken cancellationToken = default)
    {
        var typeName = responseType switch
        {
            "Accept" => "AcceptItem:#Exchange",
            "Decline" => "DeclineItem:#Exchange",
            _ => "TentativelyAcceptItem:#Exchange"
        };

        var responseItem = new JsonObject
        {
            ["__type"] = typeName,
            ["ReferenceItemId"] = new JsonObject
            {
                ["__type"] = "ItemId:#Exchange",
                ["Id"] = remoteEventId
            }
        };

        if (!string.IsNullOrWhiteSpace(messageBody))
        {
            responseItem["Body"] = new JsonObject
            {
                ["__type"] = "BodyContentType:#Exchange",
                ["BodyType"] = "Text",
                ["Value"] = messageBody
            };
        }

        var body = new JsonObject
        {
            ["__type"] = "CreateItemRequest:#Exchange",
            ["MessageDisposition"] = sendResponse ? "SendAndSaveCopy" : "SaveOnly",
            ["Items"] = new JsonArray(new JsonNode?[] { responseItem })
        };

        using var doc = await InvokeActionAsync("CreateItem", "CreateItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task<List<OwaContactItem>> FindContactsAsync(int offset = 0, int maxEntries = 200, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "FindItemRequest:#Exchange",
            ["Traversal"] = "Shallow",
            ["ItemShape"] = new JsonObject
            {
                ["__type"] = "ItemResponseShape:#Exchange",
                ["BaseShape"] = "AllProperties"
            },
            ["ParentFolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "DistinguishedFolderId:#Exchange",
                    ["Id"] = "contacts"
                }
            }),
            ["Paging"] = new JsonObject
            {
                ["__type"] = "IndexedPageView:#Exchange",
                ["BasePoint"] = "Beginning",
                ["Offset"] = Math.Max(0, offset),
                ["MaxEntriesReturned"] = Math.Clamp(maxEntries, 1, 250)
            }
        };

        using var doc = await InvokeActionAsync("FindItem", "FindItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        var contacts = new List<OwaContactItem>();

        if (!TryGetResponseMessages(doc.RootElement, out var items))
            return contacts;

        foreach (var resp in items.EnumerateArray())
        {
            ThrowIfErrorResponse(resp);
            if (!TryGetProperty(resp, "RootFolder", out var rootFolder) ||
                !TryGetProperty(rootFolder, "Items", out var entries) ||
                entries.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var c in entries.EnumerateArray())
            {
                var id = GetNestedString(c, "ItemId", "Id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                string? email1 = null;
                string? email2 = null;
                if (TryGetProperty(c, "EmailAddresses", out var emailArr) && emailArr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var e in emailArr.EnumerateArray())
                    {
                        var val = GetString(e, "EmailAddress") ?? GetString(e, "Value");
                        if (string.IsNullOrWhiteSpace(val))
                            continue;

                        if (idx == 0) email1 = val;
                        else if (idx == 1) email2 = val;
                        idx++;
                    }
                }

                string? businessPhone = null;
                string? mobilePhone = null;
                string? homePhone = null;
                if (TryGetProperty(c, "PhoneNumbers", out var phones) && phones.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in phones.EnumerateArray())
                    {
                        var key = GetString(p, "Key");
                        var val = GetString(p, "Value");
                        if (string.Equals(key, "BusinessPhone", StringComparison.OrdinalIgnoreCase)) businessPhone = val;
                        else if (string.Equals(key, "MobilePhone", StringComparison.OrdinalIgnoreCase)) mobilePhone = val;
                        else if (string.Equals(key, "HomePhone", StringComparison.OrdinalIgnoreCase)) homePhone = val;
                    }
                }

                contacts.Add(new OwaContactItem(
                    id,
                    GetNestedString(c, "ItemId", "ChangeKey"),
                    GetString(c, "DisplayName") ?? string.Empty,
                    GetString(c, "GivenName"),
                    GetString(c, "Surname"),
                    email1,
                    email2,
                    businessPhone,
                    mobilePhone,
                    homePhone,
                    GetString(c, "CompanyName"),
                    GetString(c, "JobTitle"),
                    GetString(c, "Department"),
                    GetNestedString(c, "Body", "Value")));
            }
        }

        return contacts;
    }

    public async Task<OwaOofSettings> GetOofSettingsAsync(CancellationToken cancellationToken = default)
    {
        var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
        var body = new JsonObject
        {
            ["__type"] = "GetUserOofSettingsRequest:#Exchange",
            ["Mailbox"] = new JsonObject
            {
                ["__type"] = "EmailAddress:#Exchange",
                ["Address"] = session.MailboxAddress
            }
        };

        using var doc = await InvokeActionAsync("GetUserOofSettings", "GetUserOofSettingsJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        var root = doc.RootElement;
        if (TryGetProperty(root, "Body", out var bodyEl) && TryGetProperty(bodyEl, "OofSettings", out var oof))
        {
            DateTimeOffset? start = null;
            DateTimeOffset? end = null;
            if (TryGetProperty(oof, "Duration", out var dur))
            {
                start = GetDateTimeOffset(dur, "StartTime");
                end = GetDateTimeOffset(dur, "EndTime");
            }

            return new OwaOofSettings(
                GetString(oof, "OofState") ?? "Disabled",
                GetString(oof, "ExternalAudience") ?? "All",
                start,
                end,
                GetNestedString(oof, "InternalReply", "Message") ?? string.Empty,
                GetNestedString(oof, "ExternalReply", "Message") ?? string.Empty);
        }

        return new OwaOofSettings("Disabled", "All", null, null, string.Empty, string.Empty);
    }

    public async Task SetOofSettingsAsync(OwaOofSettings settings, CancellationToken cancellationToken = default)
    {
        var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);

        var oofObj = new JsonObject
        {
            ["__type"] = "UserOofSettings:#Exchange",
            ["OofState"] = settings.State,
            ["ExternalAudience"] = settings.ExternalAudience,
            ["InternalReply"] = new JsonObject
            {
                ["__type"] = "ReplyBody:#Exchange",
                ["Message"] = settings.InternalReplyHtml ?? string.Empty
            },
            ["ExternalReply"] = new JsonObject
            {
                ["__type"] = "ReplyBody:#Exchange",
                ["Message"] = settings.ExternalReplyHtml ?? string.Empty
            }
        };

        if (settings.StartTimeUtc.HasValue && settings.EndTimeUtc.HasValue)
        {
            oofObj["Duration"] = new JsonObject
            {
                ["__type"] = "Duration:#Exchange",
                ["StartTime"] = settings.StartTimeUtc.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["EndTime"] = settings.EndTimeUtc.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            };
        }

        var body = new JsonObject
        {
            ["__type"] = "SetUserOofSettingsRequest:#Exchange",
            ["Mailbox"] = new JsonObject
            {
                ["__type"] = "EmailAddress:#Exchange",
                ["Address"] = session.MailboxAddress
            },
            ["UserOofSettings"] = oofObj
        };

        using var doc = await InvokeActionAsync("SetUserOofSettings", "SetUserOofSettingsJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task<byte[]?> GetProfilePhotoAsync(string emailAddress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(emailAddress))
            return null;

        var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
        var endpoint = new Uri(new Uri(session.BaseUri), $"/owa/service.svc/s/GetPersonaPhoto?email={Uri.EscapeDataString(emailAddress)}&size=HR240x240");

        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.TryAddWithoutValidation("X-OWA-CANARY", session.CanaryToken);

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return bytes.Length > 0 ? bytes : null;
    }
}
