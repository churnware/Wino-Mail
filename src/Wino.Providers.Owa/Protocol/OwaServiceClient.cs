#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Serilog;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Authentication;

namespace Wino.Providers.Owa.Protocol;

public sealed partial class OwaServiceClient : IDisposable
{
    private const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36 Edg/134.0.0.0";
    private const string ExchangeServerVersion = "Exchange2016";

    private static readonly ILogger Logger = Log.ForContext<OwaServiceClient>();

    private readonly IOwaSessionStore _sessionStore;
    private readonly Guid _accountId;
    private readonly string? _mailboxAddress;
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private readonly HttpClient _httpClient;
    private readonly CookieContainer _cookieContainer;
    private OwaSessionState? _session;
    private bool _disposed;

    public OwaServiceClient(IOwaSessionStore sessionStore, Guid accountId, string? mailboxAddress = null, HttpMessageHandler? customHandler = null)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _accountId = accountId;
        _mailboxAddress = mailboxAddress;
        _cookieContainer = new CookieContainer();

        HttpMessageHandler handler = customHandler ?? new SocketsHttpHandler
        {
            CookieContainer = _cookieContainer,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 8
        };

        _httpClient = new HttpClient(handler, disposeHandler: customHandler is null)
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
    }

    public async Task<OwaSessionState> EnsureSessionAsync(CancellationToken cancellationToken = default)
    {
        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is not null)
                return _session;

            var stored = await _sessionStore.GetAsync(_accountId, _mailboxAddress, cancellationToken).ConfigureAwait(false);
            if (stored is null || string.IsNullOrWhiteSpace(stored.BaseUri) || stored.Cookies.Count == 0)
            {
                throw new OwaAuthenticationException("No Outlook Web Access session is stored for this account.");
            }

            LoadSessionLocked(stored);
            return stored;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    public void ApplySession(OwaSessionState session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessionLock.Wait();
        try
        {
            LoadSessionLocked(session);
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private void LoadSessionLocked(OwaSessionState session)
    {
        _session = session;
        if (!Uri.TryCreate(session.BaseUri, UriKind.Absolute, out var baseUri))
            return;

        foreach (var cookie in session.Cookies)
        {
            if (string.IsNullOrWhiteSpace(cookie.Name))
                continue;

            try
            {
                var domain = string.IsNullOrWhiteSpace(cookie.Domain) ? baseUri.Host : cookie.Domain;
                var path = string.IsNullOrWhiteSpace(cookie.Path) ? "/" : cookie.Path;
                var netCookie = new Cookie(cookie.Name, cookie.Value ?? string.Empty, path, domain)
                {
                    Secure = cookie.IsSecure,
                    HttpOnly = cookie.IsHttpOnly
                };

                if (cookie.ExpiresUtc.HasValue)
                {
                    netCookie.Expires = cookie.ExpiresUtc.Value.UtcDateTime;
                }

                _cookieContainer.Add(baseUri, netCookie);
            }
            catch (CookieException)
            {
                // Ignore malformed third-party cookies that do not match the OWA origin.
            }
        }
    }

    public async Task<OwaSessionData> GetSessionDataAsync(CancellationToken cancellationToken = default)
    {
        var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
        var endpoint = new Uri(new Uri(session.BaseUri), "/owa/sessiondata.ashx?app=Mail");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        if (!string.IsNullOrWhiteSpace(session.CanaryToken))
            request.Headers.TryAddWithoutValidation("X-OWA-CANARY", session.CanaryToken);
        if (!string.IsNullOrWhiteSpace(session.AccessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");

        using var response = await SendWithCanaryRetryAsync(request, endpoint, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        return ParseSessionData(body, session);
    }

    public static OwaSessionData ParseSessionData(string json, OwaSessionState? fallbackSession = null)
    {
        string? email = fallbackSession?.MailboxAddress;
        string? displayName = fallbackSession?.DisplayName;
        var aliases = new List<string>();

        if (!string.IsNullOrWhiteSpace(json))
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (TryGetProperty(root, "owaUserConfig", out var userConfig) ||
                TryGetProperty(root, "OwaUserConfig", out userConfig))
            {
                if (TryGetProperty(userConfig, "SessionSettings", out var settings))
                {
                    email = GetString(settings, "UserEmailAddress") ?? email;
                    displayName = GetString(settings, "UserDisplayName") ?? displayName;

                    if (TryGetProperty(settings, "UserProxyAddresses", out var proxyAddresses) &&
                        proxyAddresses.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var proxy in proxyAddresses.EnumerateArray())
                        {
                            var raw = proxy.GetString();
                            if (string.IsNullOrWhiteSpace(raw))
                                continue;

                            var addr = raw.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase)
                                ? raw[5..]
                                : raw;
                            if (addr.Contains('@') && !aliases.Contains(addr, StringComparer.OrdinalIgnoreCase))
                            {
                                aliases.Add(addr);
                            }
                        }
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(email) && !aliases.Contains(email, StringComparer.OrdinalIgnoreCase))
        {
            aliases.Insert(0, email);
        }

        return new OwaSessionData(email, displayName, aliases);
    }

    public async Task<List<OwaFolderItem>> FindFoldersAsync(CancellationToken cancellationToken = default)
    {
        var distinguishedIds = await ResolveDistinguishedFolderIdsAsync(cancellationToken).ConfigureAwait(false);

        var body = new JsonObject
        {
            ["__type"] = "FindFolderRequest:#Exchange",
            ["Traversal"] = "Deep",
            ["FolderShape"] = new JsonObject
            {
                ["__type"] = "FolderResponseShape:#Exchange",
                ["BaseShape"] = "Default"
            },
            ["ParentFolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "DistinguishedFolderId:#Exchange",
                    ["Id"] = "msgfolderroot"
                }
            }),
            ["Paging"] = new JsonObject
            {
                ["__type"] = "IndexedPageView:#Exchange",
                ["BasePoint"] = "Beginning",
                ["Offset"] = 0,
                ["MaxEntriesReturned"] = 200
            },
            ["ReturnParentFolder"] = true
        };

        using var doc = await InvokeActionAsync("FindFolder", "FindFolderJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        return ParseFindFolderResponse(doc.RootElement, distinguishedIds);
    }

    private async Task<Dictionary<string, string>> ResolveDistinguishedFolderIdsAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] known = ["inbox", "sentitems", "drafts", "deleteditems", "junkemail", "archive", "outbox"];

        var folderIds = new JsonArray();
        foreach (var id in known)
        {
            folderIds.Add((JsonNode)new JsonObject
            {
                ["__type"] = "DistinguishedFolderId:#Exchange",
                ["Id"] = id
            });
        }

        var body = new JsonObject
        {
            ["__type"] = "GetFolderRequest:#Exchange",
            ["FolderShape"] = new JsonObject
            {
                ["__type"] = "FolderResponseShape:#Exchange",
                ["BaseShape"] = "IdOnly"
            },
            ["FolderIds"] = folderIds
        };

        try
        {
            using var doc = await InvokeActionAsync("GetFolder", "GetFolderJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
            if (TryGetResponseMessages(doc.RootElement, out var items))
            {
                int index = 0;
                foreach (var item in items.EnumerateArray())
                {
                    if (index >= known.Length)
                        break;

                    var distinguishedName = known[index++];
                    if (TryGetProperty(item, "Folders", out var folders) &&
                        folders.ValueKind == JsonValueKind.Array &&
                        folders.GetArrayLength() > 0)
                    {
                        var folderId = GetNestedString(folders[0], "FolderId", "Id");
                        if (!string.IsNullOrWhiteSpace(folderId))
                        {
                            map[folderId] = distinguishedName;
                        }
                    }
                }
            }
        }
        catch (OwaServiceException ex)
        {
            Logger.Debug(ex, "Could not resolve all OWA distinguished folder IDs; falling back to name matching.");
        }

        return map;
    }

    public static List<OwaFolderItem> ParseFindFolderResponse(JsonElement root, IReadOnlyDictionary<string, string>? distinguishedIds = null)
    {
        var result = new List<OwaFolderItem>();
        if (!TryGetResponseMessages(root, out var items))
            return result;

        foreach (var responseItem in items.EnumerateArray())
        {
            ThrowIfErrorResponse(responseItem);

            if (!TryGetProperty(responseItem, "RootFolder", out var rootFolder) ||
                !TryGetProperty(rootFolder, "Folders", out var folders) ||
                folders.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var folder in folders.EnumerateArray())
            {
                var id = GetNestedString(folder, "FolderId", "Id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;

                var changeKey = GetNestedString(folder, "FolderId", "ChangeKey");
                var parentId = GetNestedString(folder, "ParentFolderId", "Id");
                var displayName = GetString(folder, "DisplayName") ?? string.Empty;
                var folderClass = GetString(folder, "FolderClass");

                // Skip non-mail folders (calendar, contacts, tasks, notes) in the mail folder tree.
                if (!string.IsNullOrWhiteSpace(folderClass) &&
                    !folderClass.StartsWith("IPF.Note", StringComparison.OrdinalIgnoreCase) &&
                    !folderClass.Equals("IPF", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var distinguished = GetString(folder, "DistinguishedFolderId");
                if (string.IsNullOrWhiteSpace(distinguished) && distinguishedIds is not null)
                {
                    distinguishedIds.TryGetValue(id, out distinguished);
                }

                result.Add(new OwaFolderItem(
                    id,
                    changeKey,
                    parentId,
                    displayName,
                    folderClass,
                    distinguished,
                    GetInt(folder, "TotalCount"),
                    GetInt(folder, "UnreadCount"),
                    GetInt(folder, "ChildFolderCount")));
            }
        }

        return result;
    }

    public async Task<OwaSyncFolderItemsResult> SyncFolderItemsAsync(
        string remoteFolderId,
        string? syncState,
        int maxChanges = 100,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "SyncFolderItemsRequest:#Exchange",
            ["ItemShape"] = BuildMailItemShape(),
            ["SyncFolderId"] = new JsonObject
            {
                ["__type"] = "TargetFolderId:#Exchange",
                ["BaseFolderId"] = new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = remoteFolderId
                }
            },
            ["MaxChangesReturned"] = Math.Clamp(maxChanges, 1, 512)
        };

        if (!string.IsNullOrWhiteSpace(syncState))
        {
            body["SyncState"] = syncState;
        }

        using var doc = await InvokeActionAsync("SyncFolderItems", "SyncFolderItemsJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        return ParseSyncFolderItemsResponse(doc.RootElement, remoteFolderId);
    }

    public static OwaSyncFolderItemsResult ParseSyncFolderItemsResponse(JsonElement root, string? remoteFolderId = null)
    {
        var changes = new List<OwaSyncChange>();
        var newSyncState = string.Empty;
        var includesLast = true;

        if (!TryGetResponseMessages(root, out var items))
            return new OwaSyncFolderItemsResult(newSyncState, includesLast, changes);

        foreach (var responseItem in items.EnumerateArray())
        {
            var responseCode = GetString(responseItem, "ResponseCode");
            if (string.Equals(responseCode, "ErrorInvalidSyncStateData", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(responseCode, "ErrorSyncFolderItemsError", StringComparison.OrdinalIgnoreCase))
            {
                throw new OwaSyncStateExpiredException(GetString(responseItem, "MessageText") ?? "OWA SyncState expired.", remoteFolderId);
            }

            ThrowIfErrorResponse(responseItem);

            newSyncState = GetString(responseItem, "SyncState") ?? newSyncState;
            includesLast = GetBool(responseItem, "IncludesLastItemInRange", defaultValue: true);

            if (!TryGetProperty(responseItem, "Changes", out var changesNode) ||
                changesNode.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var change in changesNode.EnumerateArray())
            {
                var changeType = GetString(change, "__type") ?? string.Empty;

                if (changeType.Contains("Delete", StringComparison.OrdinalIgnoreCase))
                {
                    var deletedId = GetNestedString(change, "ItemId", "Id");
                    if (!string.IsNullOrWhiteSpace(deletedId))
                        changes.Add(new OwaSyncChange("Delete", null, deletedId, null, null));
                }
                else if (changeType.Contains("ReadFlag", StringComparison.OrdinalIgnoreCase))
                {
                    var itemId = GetNestedString(change, "ItemId", "Id");
                    if (!string.IsNullOrWhiteSpace(itemId))
                        changes.Add(new OwaSyncChange("ReadFlagChange", null, null, itemId, GetBool(change, "IsRead")));
                }
                else if (TryGetProperty(change, "Item", out var itemEl))
                {
                    var parsed = ParseMessageItem(itemEl, remoteFolderId);
                    if (parsed is not null)
                    {
                        var kind = changeType.Contains("Update", StringComparison.OrdinalIgnoreCase) ? "Update" : "Create";
                        changes.Add(new OwaSyncChange(kind, parsed, null, null, null));
                    }
                }
            }
        }

        return new OwaSyncFolderItemsResult(newSyncState, includesLast, changes);
    }

    public async Task<List<OwaMessageItem>> FindItemsAsync(
        string remoteFolderId,
        int offset = 0,
        int maxItems = 100,
        string? queryString = null,
        DateTimeOffset? receivedAfterUtc = null,
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "FindItemRequest:#Exchange",
            ["Traversal"] = "Shallow",
            ["ItemShape"] = BuildMailItemShape(),
            ["ParentFolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = remoteFolderId
                }
            }),
            ["Paging"] = new JsonObject
            {
                ["__type"] = "IndexedPageView:#Exchange",
                ["BasePoint"] = "Beginning",
                ["Offset"] = Math.Max(0, offset),
                ["MaxEntriesReturned"] = Math.Clamp(maxItems, 1, 250)
            },
            ["SortOrder"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "SortResults:#Exchange",
                    ["Order"] = "Descending",
                    ["Path"] = new JsonObject
                    {
                        ["__type"] = "PropertyUri:#Exchange",
                        ["FieldURI"] = "DateTimeReceived"
                    }
                }
            })
        };

        if (!string.IsNullOrWhiteSpace(queryString))
        {
            body["QueryString"] = new JsonObject
            {
                ["__type"] = "QueryStringType:#Exchange",
                ["Value"] = queryString
            };
        }
        else if (receivedAfterUtc.HasValue)
        {
            body["Restriction"] = new JsonObject
            {
                ["__type"] = "RestrictionType:#Exchange",
                ["Item"] = new JsonObject
                {
                    ["__type"] = "IsGreaterThanOrEqualToType:#Exchange",
                    ["Item"] = new JsonObject
                    {
                        ["__type"] = "PropertyUri:#Exchange",
                        ["FieldURI"] = "DateTimeReceived"
                    },
                    ["FieldURIOrConstant"] = new JsonObject
                    {
                        ["__type"] = "FieldURIOrConstantType:#Exchange",
                        ["Item"] = new JsonObject
                        {
                            ["__type"] = "ConstantValueType:#Exchange",
                            ["Value"] = receivedAfterUtc.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                        }
                    }
                }
            };
        }

        using var doc = await InvokeActionAsync("FindItem", "FindItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        return ParseFindItemsResponse(doc.RootElement, remoteFolderId);
    }

    public static List<OwaMessageItem> ParseFindItemsResponse(JsonElement root, string? fallbackFolderId = null)
    {
        var result = new List<OwaMessageItem>();
        if (!TryGetResponseMessages(root, out var items))
            return result;

        foreach (var responseItem in items.EnumerateArray())
        {
            ThrowIfErrorResponse(responseItem);

            if (!TryGetProperty(responseItem, "RootFolder", out var rootFolder) ||
                !TryGetProperty(rootFolder, "Items", out var messages) ||
                messages.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var message in messages.EnumerateArray())
            {
                var parsed = ParseMessageItem(message, fallbackFolderId);
                if (parsed is not null)
                    result.Add(parsed);
            }
        }

        return result;
    }

    public async Task<byte[]> GetItemMimeAsync(string remoteItemId, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "GetItemRequest:#Exchange",
            ["ItemShape"] = new JsonObject
            {
                ["__type"] = "ItemResponseShape:#Exchange",
                ["BaseShape"] = "IdOnly",
                ["IncludeMimeContent"] = true
            },
            ["ItemIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "ItemId:#Exchange",
                    ["Id"] = remoteItemId
                }
            })
        };

        using var doc = await InvokeActionAsync("GetItem", "GetItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        if (!TryGetResponseMessages(doc.RootElement, out var items))
            throw new OwaServiceException("OWA GetItem returned no response messages.");

        foreach (var responseItem in items.EnumerateArray())
        {
            ThrowIfErrorResponse(responseItem);

            if (TryGetProperty(responseItem, "Items", out var messages) &&
                messages.ValueKind == JsonValueKind.Array &&
                messages.GetArrayLength() > 0)
            {
                var mimeNode = messages[0];
                if (TryGetProperty(mimeNode, "MimeContent", out var mimeContent))
                {
                    var base64 = mimeContent.ValueKind == JsonValueKind.String
                        ? mimeContent.GetString()
                        : GetString(mimeContent, "Value");

                    if (!string.IsNullOrWhiteSpace(base64))
                    {
                        return Convert.FromBase64String(base64);
                    }
                }
            }
        }

        throw new OwaServiceException("OWA GetItem response did not contain MIME content.");
    }

    public async Task UpdateItemFieldsAsync(
        IEnumerable<string> itemIds,
        Func<JsonArray> buildUpdates,
        CancellationToken cancellationToken = default)
    {
        var itemChanges = new JsonArray();
        foreach (var id in itemIds)
        {
            itemChanges.Add((JsonNode)new JsonObject
            {
                ["__type"] = "ItemChange:#Exchange",
                ["ItemId"] = new JsonObject
                {
                    ["__type"] = "ItemId:#Exchange",
                    ["Id"] = id
                },
                ["Updates"] = buildUpdates()
            });
        }

        if (itemChanges.Count == 0)
            return;

        var body = new JsonObject
        {
            ["__type"] = "UpdateItemRequest:#Exchange",
            ["ConflictResolution"] = "AlwaysOverwrite",
            ["MessageDisposition"] = "SaveOnly",
            ["SendMeetingInvitationsOrCancellations"] = "SendToNone",
            ["ItemChanges"] = itemChanges
        };

        using var doc = await InvokeActionAsync("UpdateItem", "UpdateItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public Task MarkReadAsync(IEnumerable<string> itemIds, bool isRead, CancellationToken cancellationToken = default)
        => UpdateItemFieldsAsync(itemIds, () => new JsonArray(new JsonNode?[] {
            new JsonObject
            {
                ["__type"] = "SetItemField:#Exchange",
                ["Path"] = new JsonObject
                {
                    ["__type"] = "PropertyUri:#Exchange",
                    ["FieldURI"] = "IsRead"
                },
                ["Item"] = new JsonObject
                {
                    ["__type"] = "Message:#Exchange",
                    ["IsRead"] = isRead
                }
            }
        }), cancellationToken);

    public Task SetFlagAsync(IEnumerable<string> itemIds, bool isFlagged, CancellationToken cancellationToken = default)
        => UpdateItemFieldsAsync(itemIds, () => new JsonArray(new JsonNode?[] {
            new JsonObject
            {
                ["__type"] = "SetItemField:#Exchange",
                ["Path"] = new JsonObject
                {
                    ["__type"] = "PropertyUri:#Exchange",
                    ["FieldURI"] = "Flag"
                },
                ["Item"] = new JsonObject
                {
                    ["__type"] = "Message:#Exchange",
                    ["Flag"] = new JsonObject
                    {
                        ["__type"] = "FlagType:#Exchange",
                        ["FlagStatus"] = isFlagged ? "Flagged" : "NotFlagged"
                    }
                }
            }
        }), cancellationToken);

    public Task SetCategoriesAsync(IEnumerable<string> itemIds, IEnumerable<string> categories, CancellationToken cancellationToken = default)
    {
        var categoryList = categories.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return UpdateItemFieldsAsync(itemIds, () =>
        {
            var catArray = new JsonArray();
            foreach (var c in categoryList)
                catArray.Add((JsonNode?)JsonValue.Create(c));

            return new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "SetItemField:#Exchange",
                    ["Path"] = new JsonObject
                    {
                        ["__type"] = "PropertyUri:#Exchange",
                        ["FieldURI"] = "Categories"
                    },
                    ["Item"] = new JsonObject
                    {
                        ["__type"] = "Message:#Exchange",
                        ["Categories"] = catArray
                    }
                }
            });
        }, cancellationToken);
    }

    public Task SetFocusedAsync(IEnumerable<string> itemIds, bool isFocused, CancellationToken cancellationToken = default)
        => UpdateItemFieldsAsync(itemIds, () => new JsonArray(new JsonNode?[] {
            new JsonObject
            {
                ["__type"] = "SetItemField:#Exchange",
                ["Path"] = new JsonObject
                {
                    ["__type"] = "ExtendedPropertyUri:#Exchange",
                    ["PropertySetId"] = "00020329-0000-0000-C000-000000000046",
                    ["PropertyName"] = "InferenceClassification",
                    ["PropertyType"] = "String"
                },
                ["Item"] = new JsonObject
                {
                    ["__type"] = "Message:#Exchange",
                    ["ExtendedProperty"] = new JsonArray(new JsonNode?[] {
                        new JsonObject
                        {
                            ["__type"] = "ExtendedPropertyType:#Exchange",
                            ["ExtendedFieldURI"] = new JsonObject
                            {
                                ["__type"] = "ExtendedPropertyUri:#Exchange",
                                ["PropertySetId"] = "00020329-0000-0000-C000-000000000046",
                                ["PropertyName"] = "InferenceClassification",
                                ["PropertyType"] = "String"
                            },
                            ["Value"] = isFocused ? "Focused" : "Other"
                        }
                    })
                }
            }
        }), cancellationToken);

    public async Task<Dictionary<string, string>> MoveItemsAsync(
        IEnumerable<string> itemIds,
        string destinationFolderId,
        CancellationToken cancellationToken = default)
    {
        var idList = itemIds.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        var movedMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (idList.Count == 0)
            return movedMap;

        var itemsArray = new JsonArray();
        foreach (var id in idList)
        {
            itemsArray.Add((JsonNode)new JsonObject
            {
                ["__type"] = "ItemId:#Exchange",
                ["Id"] = id
            });
        }

        var body = new JsonObject
        {
            ["__type"] = "MoveItemRequest:#Exchange",
            ["ToFolderId"] = new JsonObject
            {
                ["__type"] = "TargetFolderId:#Exchange",
                ["BaseFolderId"] = new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = destinationFolderId
                }
            },
            ["ItemIds"] = itemsArray
        };

        using var doc = await InvokeActionAsync("MoveItem", "MoveItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        if (TryGetResponseMessages(doc.RootElement, out var responses))
        {
            int idx = 0;
            foreach (var resp in responses.EnumerateArray())
            {
                ThrowIfErrorResponse(resp);
                if (idx < idList.Count &&
                    TryGetProperty(resp, "Items", out var movedItems) &&
                    movedItems.ValueKind == JsonValueKind.Array &&
                    movedItems.GetArrayLength() > 0)
                {
                    var newId = GetNestedString(movedItems[0], "ItemId", "Id");
                    if (!string.IsNullOrWhiteSpace(newId))
                        movedMap[idList[idx]] = newId;
                }
                idx++;
            }
        }

        return movedMap;
    }

    public async Task DeleteItemsAsync(
        IEnumerable<string> itemIds,
        bool hardDelete,
        CancellationToken cancellationToken = default)
    {
        var itemsArray = new JsonArray();
        foreach (var id in itemIds.Where(i => !string.IsNullOrWhiteSpace(i)))
        {
            itemsArray.Add((JsonNode)new JsonObject
            {
                ["__type"] = "ItemId:#Exchange",
                ["Id"] = id
            });
        }

        if (itemsArray.Count == 0)
            return;

        var body = new JsonObject
        {
            ["__type"] = "DeleteItemRequest:#Exchange",
            ["DeleteType"] = hardDelete ? "HardDelete" : "MoveToDeletedItems",
            ["SendMeetingCancellations"] = "SendToNone",
            ["ItemIds"] = itemsArray
        };

        using var doc = await InvokeActionAsync("DeleteItem", "DeleteItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task<(string Id, string? ChangeKey)> CreateMessageAsync(
        string subject,
        string htmlBody,
        IEnumerable<OwaEmailAddress> to,
        IEnumerable<OwaEmailAddress> cc,
        IEnumerable<OwaEmailAddress> bcc,
        MailImportance importance,
        bool sendImmediately,
        string? draftsFolderId = null,
        DateTimeOffset? deferredSendUtc = null,
        IEnumerable<OwaAttachmentPayload>? attachments = null,
        CancellationToken cancellationToken = default)
    {
        var message = new JsonObject
        {
            ["__type"] = "Message:#Exchange",
            ["Subject"] = subject ?? string.Empty,
            ["Body"] = new JsonObject
            {
                ["__type"] = "BodyContentType:#Exchange",
                ["BodyType"] = "HTML",
                ["Value"] = htmlBody ?? string.Empty
            },
            ["Importance"] = importance switch
            {
                MailImportance.High => "High",
                MailImportance.Low => "Low",
                _ => "Normal"
            },
            ["ToRecipients"] = BuildAddressArray(to),
            ["CcRecipients"] = BuildAddressArray(cc),
            ["BccRecipients"] = BuildAddressArray(bcc)
        };

        if (deferredSendUtc.HasValue)
        {
            // PidTagDeferredSendTime (0x3FEF, SystemTime)
            message["ExtendedProperty"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "ExtendedPropertyType:#Exchange",
                    ["ExtendedFieldURI"] = new JsonObject
                    {
                        ["__type"] = "ExtendedPropertyUri:#Exchange",
                        ["PropertyTag"] = "0x3FEF",
                        ["PropertyType"] = "SystemTime"
                    },
                    ["Value"] = deferredSendUtc.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                }
            });
        }

        var attachmentList = attachments?.ToList();
        var hasAttachments = attachmentList is { Count: > 0 };

        var body = new JsonObject
        {
            ["__type"] = "CreateItemRequest:#Exchange",
            ["MessageDisposition"] = (sendImmediately && !hasAttachments) ? "SendAndSaveCopy" : "SaveOnly",
            ["SavedItemFolderId"] = new JsonObject
            {
                ["__type"] = "TargetFolderId:#Exchange",
                ["BaseFolderId"] = string.IsNullOrWhiteSpace(draftsFolderId)
                    ? new JsonObject { ["__type"] = "DistinguishedFolderId:#Exchange", ["Id"] = "drafts" }
                    : new JsonObject { ["__type"] = "FolderId:#Exchange", ["Id"] = draftsFolderId }
            },
            ["Items"] = new JsonArray(new JsonNode?[] { message })
        };

        using var doc = await InvokeActionAsync("CreateItem", "CreateItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        var (id, changeKey) = ExtractSingleCreatedItemId(doc.RootElement);

        if (hasAttachments && !string.IsNullOrWhiteSpace(id))
        {
            await CreateAttachmentsAsync(id, attachmentList!, cancellationToken).ConfigureAwait(false);
            if (sendImmediately)
            {
                await SendItemAsync(id, changeKey, cancellationToken).ConfigureAwait(false);
            }
        }

        return (id, changeKey);
    }

    public async Task CreateAttachmentsAsync(
        string parentItemId,
        IEnumerable<OwaAttachmentPayload> attachments,
        CancellationToken cancellationToken = default)
    {
        var attArray = new JsonArray();
        foreach (var att in attachments)
        {
            var attObj = new JsonObject
            {
                ["__type"] = "FileAttachment:#Exchange",
                ["Name"] = att.Name,
                ["ContentType"] = string.IsNullOrWhiteSpace(att.ContentType) ? "application/octet-stream" : att.ContentType,
                ["Content"] = Convert.ToBase64String(att.ContentBytes),
                ["IsInline"] = att.IsInline
            };

            if (!string.IsNullOrWhiteSpace(att.ContentId))
                attObj["ContentId"] = att.ContentId;

            attArray.Add((JsonNode)attObj);
        }

        if (attArray.Count == 0)
            return;

        var body = new JsonObject
        {
            ["__type"] = "CreateAttachmentRequest:#Exchange",
            ["ParentItemId"] = new JsonObject
            {
                ["__type"] = "ItemId:#Exchange",
                ["Id"] = parentItemId
            },
            ["Attachments"] = attArray
        };

        using var doc = await InvokeActionAsync("CreateAttachment", "CreateAttachmentJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task SendItemAsync(string itemId, string? changeKey = null, CancellationToken cancellationToken = default)
    {
        var itemIdObj = new JsonObject
        {
            ["__type"] = "ItemId:#Exchange",
            ["Id"] = itemId
        };
        if (!string.IsNullOrWhiteSpace(changeKey))
            itemIdObj["ChangeKey"] = changeKey;

        var body = new JsonObject
        {
            ["__type"] = "SendItemRequest:#Exchange",
            ["SaveItemToFolder"] = true,
            ["SavedItemFolderId"] = new JsonObject
            {
                ["__type"] = "TargetFolderId:#Exchange",
                ["BaseFolderId"] = new JsonObject
                {
                    ["__type"] = "DistinguishedFolderId:#Exchange",
                    ["Id"] = "sentitems"
                }
            },
            ["ItemIds"] = new JsonArray(new JsonNode?[] { itemIdObj })
        };

        using var doc = await InvokeActionAsync("SendItem", "SendItemJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task<string> CreateFolderAsync(string displayName, string? parentFolderId = null, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "CreateFolderRequest:#Exchange",
            ["ParentFolderId"] = new JsonObject
            {
                ["__type"] = "TargetFolderId:#Exchange",
                ["BaseFolderId"] = string.IsNullOrWhiteSpace(parentFolderId)
                    ? new JsonObject { ["__type"] = "DistinguishedFolderId:#Exchange", ["Id"] = "msgfolderroot" }
                    : new JsonObject { ["__type"] = "FolderId:#Exchange", ["Id"] = parentFolderId }
            },
            ["Folders"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "Folder:#Exchange",
                    ["DisplayName"] = displayName
                }
            })
        };

        using var doc = await InvokeActionAsync("CreateFolder", "CreateFolderJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        if (TryGetResponseMessages(doc.RootElement, out var items))
        {
            foreach (var resp in items.EnumerateArray())
            {
                ThrowIfErrorResponse(resp);
                if (TryGetProperty(resp, "Folders", out var folders) &&
                    folders.ValueKind == JsonValueKind.Array &&
                    folders.GetArrayLength() > 0)
                {
                    var id = GetNestedString(folders[0], "FolderId", "Id");
                    if (!string.IsNullOrWhiteSpace(id))
                        return id;
                }
            }
        }

        return string.Empty;
    }

    public async Task RenameFolderAsync(string remoteFolderId, string newDisplayName, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "UpdateFolderRequest:#Exchange",
            ["FolderChanges"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "FolderChange:#Exchange",
                    ["FolderId"] = new JsonObject
                    {
                        ["__type"] = "FolderId:#Exchange",
                        ["Id"] = remoteFolderId
                    },
                    ["Updates"] = new JsonArray(new JsonNode?[] {
                        new JsonObject
                        {
                            ["__type"] = "SetFolderField:#Exchange",
                            ["Path"] = new JsonObject
                            {
                                ["__type"] = "PropertyUri:#Exchange",
                                ["FieldURI"] = "DisplayName"
                            },
                            ["Folder"] = new JsonObject
                            {
                                ["__type"] = "Folder:#Exchange",
                                ["DisplayName"] = newDisplayName
                            }
                        }
                    })
                }
            })
        };

        using var doc = await InvokeActionAsync("UpdateFolder", "UpdateFolderJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task DeleteFolderAsync(string remoteFolderId, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "DeleteFolderRequest:#Exchange",
            ["DeleteType"] = "HardDelete",
            ["FolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = remoteFolderId
                }
            })
        };

        using var doc = await InvokeActionAsync("DeleteFolder", "DeleteFolderJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task EmptyFolderAsync(string remoteFolderId, bool deleteSubFolders = false, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "EmptyFolderRequest:#Exchange",
            ["DeleteType"] = "HardDelete",
            ["DeleteSubFolders"] = deleteSubFolders,
            ["FolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = remoteFolderId
                }
            })
        };

        using var doc = await InvokeActionAsync("EmptyFolder", "EmptyFolderJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    public async Task MarkFolderAsReadAsync(string remoteFolderId, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["__type"] = "MarkAllItemsAsReadRequest:#Exchange",
            ["ReadFlag"] = true,
            ["SuppressReadReceipts"] = true,
            ["FolderIds"] = new JsonArray(new JsonNode?[] {
                new JsonObject
                {
                    ["__type"] = "FolderId:#Exchange",
                    ["Id"] = remoteFolderId
                }
            })
        };

        using var doc = await InvokeActionAsync("MarkAllItemsAsRead", "MarkAllItemsAsReadJsonRequest:#Exchange", body, cancellationToken).ConfigureAwait(false);
        ValidateResponseMessages(doc.RootElement);
    }

    internal async Task<JsonDocument> InvokeActionAsync(
        string action,
        string requestType,
        JsonObject bodyPayload,
        CancellationToken cancellationToken)
    {
        var session = await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
        var endpoint = new Uri(new Uri(session.BaseUri), $"/owa/service.svc?action={Uri.EscapeDataString(action)}");

        var envelope = new JsonObject
        {
            ["__type"] = requestType,
            ["Header"] = new JsonObject
            {
                ["__type"] = "JsonRequestHeaders:#Exchange",
                ["RequestServerVersion"] = ExchangeServerVersion,
                ["TimeZoneContext"] = new JsonObject
                {
                    ["__type"] = "TimeZoneContext:#Exchange",
                    ["TimeZoneDefinition"] = new JsonObject
                    {
                        ["__type"] = "TimeZoneDefinitionType:#Exchange",
                        ["Id"] = "UTC"
                    }
                }
            },
            ["Body"] = bodyPayload
        };

        var payloadJson = envelope.ToJsonString();

        using var request = BuildActionHttpRequest(endpoint, action, session.CanaryToken, session.AccessToken, payloadJson);
        using var response = await SendWithCanaryRetryAsync(request, endpoint, cancellationToken, () => BuildActionHttpRequest(endpoint, action, _session?.CanaryToken ?? session.CanaryToken, _session?.AccessToken ?? session.AccessToken, payloadJson)).ConfigureAwait(false);

        var responseText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(responseText))
        {
            throw new OwaServiceException($"OWA action '{action}' returned an empty response.", statusCode: response.StatusCode);
        }

        try
        {
            return JsonDocument.Parse(responseText);
        }
        catch (JsonException ex)
        {
            // A non-JSON HTML login page indicates the OWA session expired.
            if (responseText.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) ||
                responseText.Contains("<html", StringComparison.OrdinalIgnoreCase))
            {
                throw new OwaAuthenticationException("OWA session expired and returned a login page.", response.StatusCode, ex);
            }

            throw new OwaServiceException($"OWA action '{action}' returned invalid JSON.", statusCode: response.StatusCode, innerException: ex);
        }
    }

    private static HttpRequestMessage BuildActionHttpRequest(Uri endpoint, string action, string canaryToken, string? accessToken, string payloadJson)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("Action", action);
        if (!string.IsNullOrWhiteSpace(canaryToken))
            request.Headers.TryAddWithoutValidation("X-OWA-CANARY", canaryToken);
        if (!string.IsNullOrWhiteSpace(accessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        // Exchange Online OWA service.svc reads small JSON request envelopes from x-owa-urlpostdata
        // (URL-encoded header) rather than the POST body for read/query actions.
        if (UseUrlPostDataHeader(action) && payloadJson.Length <= 6000)
        {
            request.Headers.TryAddWithoutValidation("x-owa-urlpostdata", Uri.EscapeDataString(payloadJson));
            request.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");
        }
        else
        {
            request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static bool UseUrlPostDataHeader(string action)
        => action is "FindFolder" or "GetFolder" or "FindItem" or "GetItem" or "SyncFolderItems" or "GetUserConfiguration" or "GetUserOofSettings";

    private async Task<HttpResponseMessage> SendWithCanaryRetryAsync(
        HttpRequestMessage initialRequest,
        Uri endpoint,
        CancellationToken cancellationToken,
        Func<HttpRequestMessage>? rebuildForRetry = null)
    {
        var response = await _httpClient.SendAsync(initialRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        await CaptureUpdatedCookiesAsync(endpoint, response, cancellationToken).ConfigureAwait(false);

        // Follow up to 3 same-ecosystem OWA redirects (e.g. outlook.office.com -> outlook.cloud.microsoft)
        // while immediately rejecting redirects to Microsoft/IdP login pages.
        int redirects = 0;
        while ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 &&
               !IsAuthenticationRedirectOrFailure(response) &&
               response.Headers.Location is { } location &&
               redirects < 3)
        {
            var nextUri = location.IsAbsoluteUri ? location : new Uri(endpoint, location);
            response.Dispose();
            redirects++;

            using var redirected = new HttpRequestMessage(initialRequest.Method, nextUri);
            foreach (var h in initialRequest.Headers)
                redirected.Headers.TryAddWithoutValidation(h.Key, h.Value);
            if (initialRequest.Method == HttpMethod.Post)
                redirected.Content = new StringContent(string.Empty, Encoding.UTF8, "application/json");

            endpoint = nextUri;
            response = await _httpClient.SendAsync(redirected, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            await CaptureUpdatedCookiesAsync(endpoint, response, cancellationToken).ConfigureAwait(false);
        }

        if (IsCanaryError(response) && rebuildForRetry is not null)
        {
            response.Dispose();
            using var retryRequest = rebuildForRetry();
            response = await _httpClient.SendAsync(retryRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            await CaptureUpdatedCookiesAsync(endpoint, response, cancellationToken).ConfigureAwait(false);
        }

        if (IsAuthenticationRedirectOrFailure(response))
        {
            var code = response.StatusCode;
            response.Dispose();
            throw new OwaAuthenticationException($"OWA session expired or unauthorized (HTTP {(int)code}).", code);
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(15);
            response.Dispose();
            throw new OwaRateLimitException("OWA service throttled the request.", retryAfter);
        }

        if (!response.IsSuccessStatusCode)
        {
            var code = response.StatusCode;
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            response.Dispose();
            throw new OwaServiceException($"OWA request failed with HTTP {(int)code}: {Truncate(errorBody, 240)}", statusCode: code);
        }

        return response;
    }

    private async Task CaptureUpdatedCookiesAsync(Uri endpoint, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out _))
            return;

        await _sessionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null)
                return;

            var cookies = _cookieContainer.GetCookies(endpoint);
            if (cookies.Count == 0)
                return;

            var newCanary = _session.CanaryToken;
            var updatedCookies = new List<OwaSessionCookie>(cookies.Count);
            foreach (Cookie c in cookies)
            {
                if (string.Equals(c.Name, "X-OWA-CANARY", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.Value))
                {
                    newCanary = c.Value;
                }

                updatedCookies.Add(new OwaSessionCookie(
                    c.Name,
                    c.Value,
                    c.Domain,
                    c.Path,
                    c.Expires == DateTime.MinValue ? null : new DateTimeOffset(DateTime.SpecifyKind(c.Expires, DateTimeKind.Utc)),
                    c.Secure,
                    c.HttpOnly));
            }

            if (!string.Equals(newCanary, _session.CanaryToken, StringComparison.Ordinal) ||
                updatedCookies.Count != _session.Cookies.Count)
            {
                _session = _session with
                {
                    CanaryToken = newCanary,
                    Cookies = updatedCookies,
                    CapturedAtUtc = DateTimeOffset.UtcNow
                };

                await _sessionStore.SaveAsync(_accountId, _session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private static bool IsCanaryError(HttpResponseMessage response)
    {
        if ((int)response.StatusCode == 449)
            return true;

        if (response.Headers.TryGetValues("X-OWA-Error", out var values))
        {
            foreach (var v in values)
            {
                if (v.Contains("Canary", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static bool IsAuthenticationRedirectOrFailure(HttpResponseMessage response)
    {
        var code = (int)response.StatusCode;
        if (code is 401 or 440)
            return true;

        if (code is >= 300 and < 400)
        {
            var location = response.Headers.Location?.ToString() ?? string.Empty;
            if (location.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) ||
                location.Contains("login.live.com", StringComparison.OrdinalIgnoreCase) ||
                location.Contains("login.windows.net", StringComparison.OrdinalIgnoreCase) ||
                location.Contains("auth/logon", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonObject BuildMailItemShape() => new()
    {
        ["__type"] = "ItemResponseShape:#Exchange",
        ["BaseShape"] = "IdOnly",
        ["AdditionalProperties"] = new JsonArray(new JsonNode?[] {
            FieldUri("ItemId"),
            FieldUri("ParentFolderId"),
            FieldUri("ConversationId"),
            FieldUri("InternetMessageId"),
            FieldUri("Subject"),
            FieldUri("Preview"),
            FieldUri("From"),
            FieldUri("ToRecipients"),
            FieldUri("CcRecipients"),
            FieldUri("BccRecipients"),
            FieldUri("DateTimeReceived"),
            FieldUri("DateTimeSent"),
            FieldUri("DateTimeCreated"),
            FieldUri("IsRead"),
            FieldUri("IsDraft"),
            FieldUri("HasAttachments"),
            FieldUri("Flag"),
            FieldUri("Importance"),
            FieldUri("Categories"),
            FieldUri("InReplyTo"),
            FieldUri("References"),
            FieldUri("ItemClass"),
            FieldUri("IsReadReceiptRequested"),
            new JsonObject
            {
                ["__type"] = "ExtendedPropertyUri:#Exchange",
                ["PropertySetId"] = "00020329-0000-0000-C000-000000000046",
                ["PropertyName"] = "InferenceClassification",
                ["PropertyType"] = "String"
            }
        })
    };

    private static JsonObject FieldUri(string uri) => new()
    {
        ["__type"] = "PropertyUri:#Exchange",
        ["FieldURI"] = uri
    };

    private static JsonArray BuildAddressArray(IEnumerable<OwaEmailAddress> addresses)
    {
        var array = new JsonArray();
        foreach (var addr in addresses)
        {
            if (string.IsNullOrWhiteSpace(addr.Address))
                continue;

            array.Add((JsonNode)new JsonObject
            {
                ["__type"] = "EmailAddress:#Exchange",
                ["Name"] = string.IsNullOrWhiteSpace(addr.Name) ? addr.Address : addr.Name,
                ["EmailAddress"] = addr.Address,
                ["RoutingType"] = "SMTP"
            });
        }
        return array;
    }

    internal static OwaMessageItem? ParseMessageItem(JsonElement item, string? fallbackFolderId = null)
    {
        var id = GetNestedString(item, "ItemId", "Id");
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var changeKey = GetNestedString(item, "ItemId", "ChangeKey");
        var parentFolderId = GetNestedString(item, "ParentFolderId", "Id") ?? fallbackFolderId;
        var conversationId = GetNestedString(item, "ConversationId", "Id");
        var internetMessageId = GetString(item, "InternetMessageId");
        var subject = GetString(item, "Subject");
        var preview = GetString(item, "Preview");

        OwaEmailAddress? from = null;
        if (TryGetProperty(item, "From", out var fromEl) && TryGetProperty(fromEl, "Mailbox", out var mailboxEl))
        {
            from = ParseEmailAddress(mailboxEl);
        }

        var to = ParseAddressList(item, "ToRecipients");
        var cc = ParseAddressList(item, "CcRecipients");
        var bcc = ParseAddressList(item, "BccRecipients");

        var isFlagged = string.Equals(GetNestedString(item, "Flag", "FlagStatus"), "Flagged", StringComparison.OrdinalIgnoreCase);

        var importance = GetString(item, "Importance") switch
        {
            "High" => MailImportance.High,
            "Low" => MailImportance.Low,
            _ => MailImportance.Normal
        };

        var categories = new List<string>();
        if (TryGetProperty(item, "Categories", out var catEl) && catEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in catEl.EnumerateArray())
            {
                var val = c.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                    categories.Add(val);
            }
        }

        var isFocused = true;
        if (TryGetProperty(item, "ExtendedProperty", out var extProps) && extProps.ValueKind == JsonValueKind.Array)
        {
            foreach (var prop in extProps.EnumerateArray())
            {
                var propName = GetNestedString(prop, "ExtendedFieldURI", "PropertyName");
                if (string.Equals(propName, "InferenceClassification", StringComparison.OrdinalIgnoreCase))
                {
                    var val = GetString(prop, "Value");
                    isFocused = !string.Equals(val, "Other", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return new OwaMessageItem(
            id,
            changeKey,
            parentFolderId,
            conversationId,
            internetMessageId,
            subject,
            preview,
            from,
            to,
            cc,
            bcc,
            GetDateTimeOffset(item, "DateTimeReceived"),
            GetDateTimeOffset(item, "DateTimeSent"),
            GetDateTimeOffset(item, "DateTimeCreated"),
            GetBool(item, "IsRead"),
            GetBool(item, "IsDraft"),
            GetBool(item, "HasAttachments"),
            isFlagged,
            isFocused,
            GetBool(item, "IsReadReceiptRequested"),
            importance,
            categories,
            GetString(item, "InReplyTo"),
            GetString(item, "References"),
            GetString(item, "ItemClass"));
    }

    internal static OwaEmailAddress? ParseEmailAddress(JsonElement mailbox)
    {
        var address = GetString(mailbox, "EmailAddress");
        var name = GetString(mailbox, "Name") ?? address ?? string.Empty;
        if (string.IsNullOrWhiteSpace(address))
            return null;

        return new OwaEmailAddress(name, address);
    }

    internal static List<OwaEmailAddress> ParseAddressList(JsonElement parent, string propertyName)
    {
        var result = new List<OwaEmailAddress>();
        if (!TryGetProperty(parent, propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var entry in arr.EnumerateArray())
        {
            var addr = ParseEmailAddress(entry);
            if (addr is not null)
                result.Add(addr);
        }

        return result;
    }

    internal static (string Id, string? ChangeKey) ExtractSingleCreatedItemId(JsonElement root)
    {
        if (TryGetResponseMessages(root, out var items))
        {
            foreach (var resp in items.EnumerateArray())
            {
                ThrowIfErrorResponse(resp);
                if (TryGetProperty(resp, "Items", out var created) &&
                    created.ValueKind == JsonValueKind.Array &&
                    created.GetArrayLength() > 0)
                {
                    var id = GetNestedString(created[0], "ItemId", "Id") ?? string.Empty;
                    var changeKey = GetNestedString(created[0], "ItemId", "ChangeKey");
                    return (id, changeKey);
                }
            }
        }

        return (string.Empty, null);
    }

    internal static bool TryGetResponseMessages(JsonElement root, out JsonElement items)
    {
        if (TryGetProperty(root, "Body", out var body) &&
            TryGetProperty(body, "ResponseMessages", out var responseMessages) &&
            TryGetProperty(responseMessages, "Items", out items) &&
            items.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        items = default;
        return false;
    }

    internal static void ValidateResponseMessages(JsonElement root)
    {
        if (!TryGetResponseMessages(root, out var items))
            return;

        foreach (var item in items.EnumerateArray())
        {
            ThrowIfErrorResponse(item);
        }
    }

    internal static void ThrowIfErrorResponse(JsonElement responseItem)
    {
        var responseClass = GetString(responseItem, "ResponseClass");
        if (string.Equals(responseClass, "Error", StringComparison.OrdinalIgnoreCase))
        {
            var code = GetString(responseItem, "ResponseCode");
            var message = GetString(responseItem, "MessageText") ?? $"OWA error: {code}";

            if (string.Equals(code, "ErrorServerBusy", StringComparison.OrdinalIgnoreCase))
                throw new OwaRateLimitException(message, TimeSpan.FromSeconds(15));

            throw new OwaServiceException(message, code);
        }
    }

    internal static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value))
                return true;

            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    internal static string? GetString(JsonElement element, string name)
        => TryGetProperty(element, name, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    internal static string? GetNestedString(JsonElement element, string parent, string child)
        => TryGetProperty(element, parent, out var parentEl) ? GetString(parentEl, child) : null;

    internal static int GetInt(JsonElement element, string name, int defaultValue = 0)
        => TryGetProperty(element, name, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var num)
            ? num
            : defaultValue;

    internal static bool GetBool(JsonElement element, string name, bool defaultValue = false)
        => TryGetProperty(element, name, out var val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? val.GetBoolean()
            : defaultValue;

    internal static DateTimeOffset? GetDateTimeOffset(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    private static string Truncate(string? value, int maxLength)
        => string.IsNullOrEmpty(value) ? string.Empty : (value.Length <= maxLength ? value : value[..maxLength]);

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _httpClient.Dispose();
        _sessionLock.Dispose();
    }
}
