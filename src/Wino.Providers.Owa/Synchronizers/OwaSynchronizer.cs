#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using MailKit;
using MimeKit;
using Serilog;
using Wino.Core.Domain.Entities.Calendar;
using Wino.Core.Domain.Entities.Mail;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Extensions;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Accounts;
using Wino.Core.Domain.Models.AutomaticReplies;
using Wino.Core.Domain.Models.Calendar;
using Wino.Core.Domain.Models.Contacts;
using Wino.Core.Domain.Models.Folders;
using Wino.Core.Domain.Models.MailItem;
using Wino.Core.Domain.Models.Synchronization;
using Wino.Core.Helpers;
using Wino.Core.Requests.Bundles;
using Wino.Core.Synchronizers;
using Wino.Providers.Owa.Authentication;
using Wino.Providers.Owa.Integration.Processors;
using Wino.Providers.Owa.Protocol;
using Wino.Providers.Owa.Synchronizers.Errors;
using Wino.Services.Interfaces;
using Wino.Services.Models.MailItem;

namespace Wino.Providers.Owa.Synchronizers;

public sealed partial class OwaSynchronizer
    : WinoSynchronizer<OwaRequest, OwaMessageItem, OwaCalendarItem, OwaContactItem>,
      IProviderAutomaticReplySynchronizer
{
    private const int SyncPageSize = 100;

    private readonly ILogger _logger = Log.ForContext<OwaSynchronizer>();
    private readonly IOwaAuthenticator _authenticator;
    private readonly IOwaSessionStore _sessionStore;
    private readonly IOwaChangeProcessor _changeProcessor;
    private readonly IOwaSynchronizerErrorHandlerFactory _errorHandlerFactory;
    private readonly IMailCategoryService _mailCategoryService;
    private readonly IContactService _contactService;
    private readonly LocalContactSynchronizer _localContactSynchronizer;
    private readonly LocalTaskSynchronizer _localTaskSynchronizer;
    private readonly OwaServiceClient _client;
    private readonly SemaphoreSlim _folderSyncLock = new(1, 1);

    public override uint BatchModificationSize => 50;
    public override uint InitialMessageDownloadCountPerFolder => 250;
    protected override bool DelaysResynchronizationAfterRequests => true;

    public OwaSynchronizer(
        MailAccount account,
        IMessenger messenger,
        RequestUiChangeCoordinator uiChanges,
        IOwaAuthenticator authenticator,
        IOwaSessionStore sessionStore,
        IOwaChangeProcessor changeProcessor,
        IOwaSynchronizerErrorHandlerFactory errorHandlerFactory,
        IMailCategoryService mailCategoryService,
        IContactService contactService,
        ITaskService? taskService)
        : base(account, messenger, uiChanges)
    {
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _changeProcessor = changeProcessor ?? throw new ArgumentNullException(nameof(changeProcessor));
        _errorHandlerFactory = errorHandlerFactory ?? throw new ArgumentNullException(nameof(errorHandlerFactory));
        _mailCategoryService = mailCategoryService ?? throw new ArgumentNullException(nameof(mailCategoryService));
        _contactService = contactService ?? throw new ArgumentNullException(nameof(contactService));
        _localContactSynchronizer = new LocalContactSynchronizer(contactService);
        _localTaskSynchronizer = new LocalTaskSynchronizer(taskService!);
        _client = new OwaServiceClient(_sessionStore, account.Id, account.AuthenticationAddress ?? account.Address);
    }

    public override async Task<ProfileInformation> GetProfileInformationAsync()
    {
        var session = await _authenticator.GetValidSessionAsync(Account, activeSynchronizationCancellationToken).ConfigureAwait(false);

        OwaSessionData? sessionData = null;
        try
        {
            sessionData = await _client.GetSessionDataAsync(activeSynchronizationCancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OwaAuthenticationException)
        {
            _logger.Warning(ex, "OWA sessiondata.ashx unavailable for {AccountId}; using cached session identity.", Account.Id);
        }

        var address = !string.IsNullOrWhiteSpace(sessionData?.MailboxAddress)
            ? sessionData.MailboxAddress
            : (!string.IsNullOrWhiteSpace(session.MailboxAddress) ? session.MailboxAddress : Account.Address);
        var displayName = !string.IsNullOrWhiteSpace(sessionData?.DisplayName)
            ? sessionData.DisplayName
            : (!string.IsNullOrWhiteSpace(session.DisplayName) ? session.DisplayName : Account.SenderName);

        var photoResult = ProfilePictureFetchResult.ConfirmedAbsent;
        try
        {
            var photoBytes = await _client.GetProfilePhotoAsync(address, activeSynchronizationCancellationToken).ConfigureAwait(false);
            if (photoBytes is { Length: > 0 })
                photoResult = ProfilePictureFetchResult.Downloaded(photoBytes);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Debug(ex, "Could not fetch OWA profile photo for {AccountId}.", Account.Id);
            photoResult = ProfilePictureFetchResult.FetchFailed;
        }

        return new ProfileInformation(displayName, photoResult, address);
    }

    protected override async Task SynchronizeAliasesAsync()
    {
        var session = await _authenticator.GetValidSessionAsync(Account, activeSynchronizationCancellationToken).ConfigureAwait(false);
        OwaSessionData? sessionData = null;
        try
        {
            sessionData = await _client.GetSessionDataAsync(activeSynchronizationCancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OwaAuthenticationException)
        {
            _logger.Debug(ex, "OWA sessiondata.ashx unavailable during alias sync; using primary mailbox address.");
        }

        var rawAliases = sessionData?.Aliases is { Count: > 0 }
            ? sessionData.Aliases
            : [!string.IsNullOrWhiteSpace(session.MailboxAddress) ? session.MailboxAddress : Account.Address];

        var aliases = new List<RemoteAccountAlias>();
        bool isFirst = true;
        foreach (var addr in rawAliases.Where(a => !string.IsNullOrWhiteSpace(a)))
        {
            aliases.Add(new RemoteAccountAlias
            {
                AliasAddress = addr,
                ReplyToAddress = addr,
                IsPrimary = string.Equals(addr, Account.Address, StringComparison.OrdinalIgnoreCase) || isFirst,
                IsVerified = true
            });
            isFirst = false;
        }

        if (aliases.Count > 0)
        {
            await _changeProcessor.UpdateRemoteAliasInformationAsync(Account, aliases).ConfigureAwait(false);
        }
    }

    protected override async Task SynchronizeCategoriesAsync(CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);
        var remoteCategories = await _client.GetCategoryListAsync(cancellationToken).ConfigureAwait(false);

        var mapped = remoteCategories.Select(c => new MailCategory
        {
            Id = Guid.NewGuid(),
            MailAccountId = Account.Id,
            RemoteId = c.Id,
            Name = c.Name,
            BackgroundColorHex = MapOutlookColorIndexToHex(c.ColorIndex),
            Source = MailCategorySource.Outlook
        }).ToList();

        await _mailCategoryService.ReplaceCategoriesAsync(Account.Id, mapped).ConfigureAwait(false);
    }

    protected override async Task<MailSynchronizationResult> SynchronizeMailsInternalAsync(
        MailSynchronizationOptions options,
        CancellationToken cancellationToken = default)
    {
        var downloadedMessageIds = new List<string>();

        try
        {
            await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);

            if (options.Type == MailSynchronizationType.ExecuteRequests)
            {
                return MailSynchronizationResult.Empty;
            }

            if (options.Type == MailSynchronizationType.UpdateProfile)
            {
                var profile = await SynchronizeProfileInformationInternalAsync().ConfigureAwait(false);
                return new MailSynchronizationResult
                {
                    CompletedState = SynchronizationCompletedState.Success,
                    ProfileInformation = profile
                };
            }

            if (options.Type == MailSynchronizationType.Alias)
            {
                await SynchronizeAliasesAsync().ConfigureAwait(false);
                return MailSynchronizationResult.Empty;
            }

            if (options.Type == MailSynchronizationType.Categories)
            {
                await SynchronizeCategoriesAsync(cancellationToken).ConfigureAwait(false);
                return MailSynchronizationResult.Empty;
            }

            if (options.Type is MailSynchronizationType.FoldersOnly or MailSynchronizationType.FullFolders)
            {
                await SynchronizeFoldersAsync(cancellationToken).ConfigureAwait(false);
                if (options.Type == MailSynchronizationType.FoldersOnly)
                    return MailSynchronizationResult.Empty;
            }

            var folders = await _changeProcessor.GetSynchronizationFoldersAsync(options).ConfigureAwait(false);
            if (folders.Count == 0)
            {
                await SynchronizeFoldersAsync(cancellationToken).ConfigureAwait(false);
                folders = await _changeProcessor.GetSynchronizationFoldersAsync(options).ConfigureAwait(false);
            }

            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(folder.RemoteFolderId))
                    continue;

                var folderDownloaded = await SynchronizeSingleFolderAsync(folder, cancellationToken).ConfigureAwait(false);
                downloadedMessageIds.AddRange(folderDownloaded);
            }

            var unreadNew = await _changeProcessor.GetDownloadedUnreadMailsAsync(Account.Id, downloadedMessageIds).ConfigureAwait(false);
            return MailSynchronizationResult.Completed(unreadNew);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorContext = new SynchronizerErrorContext
            {
                Account = Account,
                Exception = ex,
                OperationType = options.Type.ToString()
            };

            await HandleRequestErrorAsync(_errorHandlerFactory, errorContext).ConfigureAwait(false);
            throw;
        }
    }

    private async Task SynchronizeFoldersAsync(CancellationToken cancellationToken)
    {
        await _folderSyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var remoteFolders = await _client.FindFoldersAsync(cancellationToken).ConfigureAwait(false);
            var localFolders = await _changeProcessor.GetLocalFoldersAsync(Account.Id).ConfigureAwait(false);
            var localByRemoteId = localFolders
                .Where(f => !string.IsNullOrWhiteSpace(f.RemoteFolderId))
                .ToDictionary(f => f.RemoteFolderId, StringComparer.Ordinal);

            var remoteIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var remote in remoteFolders)
            {
                remoteIds.Add(remote.Id);
                var specialType = ResolveSpecialFolderType(remote);
                var isSystem = specialType != SpecialFolderType.Other;

                if (localByRemoteId.TryGetValue(remote.Id, out var existing))
                {
                    bool changed = false;
                    if (!string.Equals(existing.FolderName, remote.DisplayName, StringComparison.Ordinal))
                    {
                        existing.FolderName = remote.DisplayName;
                        changed = true;
                    }
                    if (!string.Equals(existing.ParentRemoteFolderId, remote.ParentFolderId, StringComparison.Ordinal))
                    {
                        existing.ParentRemoteFolderId = remote.ParentFolderId ?? string.Empty;
                        changed = true;
                    }
                    if (existing.SpecialFolderType != specialType && isSystem)
                    {
                        existing.SpecialFolderType = specialType;
                        existing.IsSystemFolder = true;
                        changed = true;
                    }

                    if (changed)
                    {
                        await _changeProcessor.UpdateFolderAsync(existing).ConfigureAwait(false);
                    }
                }
                else
                {
                    var newFolder = new MailItemFolder
                    {
                        Id = Guid.NewGuid(),
                        MailAccountId = Account.Id,
                        RemoteFolderId = remote.Id,
                        ParentRemoteFolderId = remote.ParentFolderId ?? string.Empty,
                        FolderName = remote.DisplayName,
                        SpecialFolderType = specialType,
                        IsSystemFolder = isSystem,
                        IsSticky = isSystem && specialType is SpecialFolderType.Inbox or SpecialFolderType.Sent or SpecialFolderType.Draft or SpecialFolderType.Deleted or SpecialFolderType.Junk or SpecialFolderType.Archive,
                        IsSynchronizationEnabled = true,
                        ShowUnreadCount = specialType is SpecialFolderType.Inbox or SpecialFolderType.Junk or SpecialFolderType.Other,
                        IsCountedInAccountTotal = specialType == SpecialFolderType.Inbox
                    };

                    await _changeProcessor.InsertFolderAsync(newFolder).ConfigureAwait(false);
                }
            }

            foreach (var local in localFolders)
            {
                if (!string.IsNullOrWhiteSpace(local.RemoteFolderId) && !remoteIds.Contains(local.RemoteFolderId))
                {
                    await _changeProcessor.DeleteFolderAsync(Account.Id, local.RemoteFolderId).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _folderSyncLock.Release();
        }
    }

    private async Task<List<string>> SynchronizeSingleFolderAsync(MailItemFolder folder, CancellationToken cancellationToken)
    {
        var downloadedIds = new List<string>();
        var currentSyncState = folder.DeltaToken;

        try
        {
            // Initial folder sync uses FindItem (ordered newest-first) so existing mail populates immediately,
            // then establishes a SyncFolderItems SyncState cursor for fast incremental delta syncs.
            if (string.IsNullOrWhiteSpace(currentSyncState))
            {
                var initialItems = await _client.FindItemsAsync(
                    folder.RemoteFolderId,
                    offset: 0,
                    maxItems: (int)Math.Min(InitialMessageDownloadCountPerFolder, 250),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                foreach (var msg in initialItems)
                {
                    var packages = await CreateNewMailPackagesAsync(msg, folder, cancellationToken).ConfigureAwait(false);
                    foreach (var pkg in packages)
                    {
                        var inserted = await _changeProcessor.CreateMailAsync(Account.Id, pkg).ConfigureAwait(false);
                        if (inserted && pkg.Copy is not null)
                        {
                            downloadedIds.Add(pkg.Copy.Id);
                        }
                    }
                }
            }

            bool includesLast;
            int safetyPages = 0;

            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                var syncResult = await _client.SyncFolderItemsAsync(folder.RemoteFolderId, currentSyncState, SyncPageSize, cancellationToken).ConfigureAwait(false);

                foreach (var change in syncResult.Changes)
                {
                    if (change.ChangeType == "Delete" && !string.IsNullOrWhiteSpace(change.DeletedItemId))
                    {
                        await _changeProcessor.DeleteMailAsync(Account.Id, change.DeletedItemId).ConfigureAwait(false);
                    }
                    else if (change.ChangeType == "ReadFlagChange" && !string.IsNullOrWhiteSpace(change.ReadFlagItemId) && change.ReadFlagValue.HasValue)
                    {
                        await _changeProcessor.ChangeMailReadStatusAsync(change.ReadFlagItemId, change.ReadFlagValue.Value).ConfigureAwait(false);
                    }
                    else if (change.Message is not null)
                    {
                        var packages = await CreateNewMailPackagesAsync(change.Message, folder, cancellationToken).ConfigureAwait(false);
                        foreach (var pkg in packages)
                        {
                            var inserted = await _changeProcessor.CreateMailAsync(Account.Id, pkg).ConfigureAwait(false);
                            if (inserted && pkg.Copy is not null)
                            {
                                downloadedIds.Add(pkg.Copy.Id);
                            }
                        }
                    }
                }

                currentSyncState = syncResult.SyncState;
                includesLast = syncResult.IncludesLastItemInRange;
                safetyPages++;

                if (!string.IsNullOrWhiteSpace(currentSyncState))
                {
                    folder.DeltaToken = currentSyncState;
                    await _changeProcessor.UpdateFolderDeltaSynchronizationIdentifierAsync(folder.Id, currentSyncState).ConfigureAwait(false);
                }
            }
            while (!includesLast && safetyPages < 25);

            await _changeProcessor.UpdateFolderLastSyncDateAsync(folder.Id).ConfigureAwait(false);
        }
        catch (OwaSyncStateExpiredException ex)
        {
            var errorContext = new SynchronizerErrorContext
            {
                Account = Account,
                FolderId = folder.Id,
                Exception = ex,
                OperationType = "SyncFolderItems"
            };
            await HandleRequestErrorAsync(_errorHandlerFactory, errorContext).ConfigureAwait(false);
        }

        return downloadedIds;
    }

    public override Task<List<NewMailItemPackage>> CreateNewMailPackagesAsync(
        OwaMessageItem message,
        MailItemFolder assignedFolder,
        CancellationToken cancellationToken = default)
    {
        var copy = MapMessageToMailCopy(message, assignedFolder);
        var package = new NewMailItemPackage(copy, null!, assignedFolder.RemoteFolderId);
        return Task.FromResult(new List<NewMailItemPackage> { package });
    }

    private MailCopy MapMessageToMailCopy(OwaMessageItem message, MailItemFolder assignedFolder)
    {
        var creationDate = (message.DateTimeReceived ?? message.DateTimeSent ?? message.DateTimeCreated ?? DateTimeOffset.UtcNow).UtcDateTime;

        return new MailCopy
        {
            UniqueId = Guid.NewGuid(),
            Id = message.Id,
            FolderId = assignedFolder.Id,
            ThreadId = message.ConversationId ?? string.Empty,
            MessageId = message.InternetMessageId ?? string.Empty,
            InReplyTo = message.InReplyTo ?? string.Empty,
            References = message.References ?? string.Empty,
            FromName = message.From?.Name ?? message.From?.Address ?? string.Empty,
            FromAddress = message.From?.Address ?? string.Empty,
            Subject = message.Subject ?? string.Empty,
            PreviewText = message.Preview ?? string.Empty,
            CreationDate = creationDate,
            Importance = message.Importance,
            IsRead = message.IsRead,
            IsFlagged = message.IsFlagged,
            IsFocused = message.IsFocused,
            IsDraft = message.IsDraft || assignedFolder.SpecialFolderType == SpecialFolderType.Draft,
            HasAttachments = message.HasAttachments,
            IsReadReceiptRequested = message.IsReadReceiptRequested,
            FileId = Guid.NewGuid(),
            AssignedAccount = Account,
            AssignedFolder = assignedFolder
        };
    }

    public override async Task DownloadMissingMimeMessageAsync(
        MailCopy mailItem,
        ITransferProgress? transferProgress = null,
        CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);
        var mimeBytes = await _client.GetItemMimeAsync(mailItem.Id, cancellationToken).ConfigureAwait(false);

        using var stream = new MemoryStream(mimeBytes);
        var mimeMessage = await MimeMessage.LoadAsync(stream, cancellationToken).ConfigureAwait(false);

        await _changeProcessor.SaveMimeFileAsync(mailItem.FileId, mimeMessage, Account.Id).ConfigureAwait(false);
    }

    public override async Task<List<MailCopy>> OnlineSearchAsync(
        RemoteMailSearchCriteria criteria,
        List<IMailItemFolder> folders,
        CancellationToken cancellationToken = default)
    {
        await _authenticator.GetValidSessionAsync(Account, cancellationToken).ConfigureAwait(false);
        var query = criteria?.Query?.Trim();
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var results = new List<MailCopy>();
        var targetFolders = folders is { Count: > 0 }
            ? folders.OfType<MailItemFolder>().ToList()
            : await _changeProcessor.GetLocalFoldersAsync(Account.Id).ConfigureAwait(false);

        foreach (var folder in targetFolders.Where(f => !string.IsNullOrWhiteSpace(f.RemoteFolderId)).Take(5))
        {
            var found = await _client.FindItemsAsync(folder.RemoteFolderId, offset: 0, maxItems: 50, queryString: query, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var msg in found)
            {
                results.Add(MapMessageToMailCopy(msg, folder));
            }
        }

        return results;
    }

    public override Task KillSynchronizerAsync()
    {
        _client.Dispose();
        _folderSyncLock.Dispose();
        return base.KillSynchronizerAsync();
    }

    private static SpecialFolderType ResolveSpecialFolderType(OwaFolderItem folder)
    {
        var distinguished = folder.DistinguishedFolderId?.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(distinguished))
        {
            return distinguished switch
            {
                "inbox" => SpecialFolderType.Inbox,
                "sentitems" => SpecialFolderType.Sent,
                "drafts" => SpecialFolderType.Draft,
                "deleteditems" => SpecialFolderType.Deleted,
                "junkemail" => SpecialFolderType.Junk,
                "archive" => SpecialFolderType.Archive,
                _ => SpecialFolderType.Other
            };
        }

        return folder.DisplayName.Trim().ToLowerInvariant() switch
        {
            "inbox" => SpecialFolderType.Inbox,
            "sent items" => SpecialFolderType.Sent,
            "drafts" => SpecialFolderType.Draft,
            "deleted items" => SpecialFolderType.Deleted,
            "junk email" => SpecialFolderType.Junk,
            "archive" => SpecialFolderType.Archive,
            _ => SpecialFolderType.Other
        };
    }

    private static string MapOutlookColorIndexToHex(int colorIndex) => colorIndex switch
    {
        0 => "#E74856",
        1 => "#FF8C00",
        2 => "#F7630C",
        3 => "#FFB900",
        4 => "#10893E",
        5 => "#00B294",
        6 => "#8E8CD8",
        7 => "#0078D7",
        8 => "#8764B8",
        9 => "#C239B3",
        _ => "#0078D4"
    };
}
