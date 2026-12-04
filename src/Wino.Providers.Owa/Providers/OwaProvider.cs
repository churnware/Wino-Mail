#nullable enable
using System;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Accounts;
using Wino.Core.Helpers;
using Wino.Providers.Owa.Authentication;
using Wino.Providers.Owa.Integration.Processors;
using Wino.Providers.Owa.Protocol;
using Wino.Providers.Owa.Synchronizers;
using Wino.Providers.Owa.Synchronizers.Errors;
using Wino.Services.Interfaces;

namespace Wino.Providers.Owa.Providers;

public sealed class OwaProviderModule(
    IMessenger messenger,
    RequestUiChangeCoordinator uiChanges,
    Func<IOwaAuthenticator> authenticator,
    IOwaSessionStore sessionStore,
    IOwaChangeProcessor changeProcessor,
    IOwaSynchronizerErrorHandlerFactory errorHandlerFactory,
    IMailCategoryService mailCategoryService,
    IContactService contactService,
    ITaskService? taskService) : IMailProviderModule
{
    public MailProviderType ProviderType => MailProviderType.OutlookWebAccess;

    public MailProviderTraits Traits { get; } = new()
    {
        UsesInteractiveOAuth = true,
        ServesModesFromProvider = true,
        ProviderContactSource = ContactSourceKind.Outlook,
        ProviderTaskSource = TaskSourceKind.Local,
        ManagesProviderContactCollections = false,
        ManagesProviderTaskSteps = false,
        AnswersInvitationsThroughProvider = true,
        ArchiveRequiresArchiveFolder = true,
        SupportsCategorySync = true,
        SynchronizesCategoryAssignments = true,
        CategorySource = MailCategorySource.Outlook,
        SupportsContactPhotoWrite = false,
        SupportsAliasSync = true,
        SupportsProfileInfoSync = true,
        SupportsFocusedInbox = true,
        SupportsProviderMailFilters = false,
        SupportsAutomaticReplies = true,
        SupportsServerScheduledSend = true,
        RunsLocalMailRules = true,
        MailImportRequiresAuthorization = true,
        RemovesDeclinedEvents = true,
        AppliesMailSynchronizationRange = true,
        SupportsMailSynchronizationRangeChange = true,
        LiveCoverage = LiveCoverageKind.None
    };

    public IAuthenticator CreateAuthenticator() => authenticator();

    public IWinoSynchronizerBase CreateSynchronizer(MailAccount account)
        => new OwaSynchronizer(
            account,
            messenger,
            uiChanges,
            authenticator(),
            sessionStore,
            changeProcessor,
            errorHandlerFactory,
            mailCategoryService,
            contactService,
            taskService);

    public bool CanReuseSynchronizer(IWinoSynchronizerBase existing, MailAccount account) => true;

    public bool IsAuthorizationFailure(Exception exception)
        => exception is OwaAuthenticationException;
}

public static class OwaProviderRegistration
{
    public static IServiceCollection AddOwaProvider(this IServiceCollection services)
    {
        services.AddSingleton<IOwaSessionStore, OwaSessionStore>();
        services.AddTransient<IOwaAuthenticator>(provider => new OwaAuthenticator(
            provider.GetRequiredService<IOwaSessionStore>(),
            () => provider.GetService<IOwaSessionBroker>()));

        services.AddTransient<IOwaChangeProcessor, OwaChangeProcessor>();
        services.AddTransient<OwaAuthenticationFailedHandler>();
        services.AddTransient<OwaRateLimitHandler>();
        services.AddTransient<OwaSyncStateExpiredHandler>();
        services.AddTransient<IOwaSynchronizerErrorHandlerFactory, OwaSynchronizerErrorHandlingFactory>();

        services.AddSingleton<IMailProviderModule>(provider => new OwaProviderModule(
            provider.GetRequiredService<IMessenger>(),
            provider.GetRequiredService<RequestUiChangeCoordinator>(),
            () => provider.GetRequiredService<IOwaAuthenticator>(),
            provider.GetRequiredService<IOwaSessionStore>(),
            provider.GetRequiredService<IOwaChangeProcessor>(),
            provider.GetRequiredService<IOwaSynchronizerErrorHandlerFactory>(),
            provider.GetRequiredService<IMailCategoryService>(),
            provider.GetRequiredService<IContactService>(),
            provider.GetService<ITaskService>()));

        return services;
    }
}
