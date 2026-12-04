#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Exceptions;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Authentication;
using Wino.Providers.Owa.Protocol;

namespace Wino.Providers.Owa.Authentication;

public interface IOwaAuthenticator : IAuthenticator
{
    Task<OwaSessionState> GetValidSessionAsync(MailAccount account, CancellationToken cancellationToken = default);
}

public sealed class OwaAuthenticator : IOwaAuthenticator
{
    private readonly IOwaSessionStore _sessionStore;
    private readonly Func<IOwaSessionBroker?> _sessionBrokerFactory;

    public OwaAuthenticator(
        IOwaSessionStore sessionStore,
        Func<IOwaSessionBroker?> sessionBrokerFactory)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _sessionBrokerFactory = sessionBrokerFactory ?? throw new ArgumentNullException(nameof(sessionBrokerFactory));
    }

    public MailProviderType ProviderType => MailProviderType.OutlookWebAccess;

    public async Task<TokenInformationEx> GetTokenInformationAsync(
        MailAccount account,
        IReadOnlyCollection<ProviderFeature>? requiredFeatures = null,
        CancellationToken cancellationToken = default)
    {
        var session = await GetValidSessionAsync(account, cancellationToken).ConfigureAwait(false);
        return new TokenInformationEx(
            !string.IsNullOrWhiteSpace(session.CanaryToken) ? session.CanaryToken : (session.AccessToken ?? string.Empty),
            session.MailboxAddress);
    }

    public async Task<TokenInformationEx> GenerateTokenInformationAsync(
        MailAccount account,
        IReadOnlyCollection<ProviderFeature>? requestedFeatures = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        var broker = _sessionBrokerFactory()
            ?? throw new NotSupportedException("Interactive Outlook Web Access sign-in is not available on this host.");

        var loginHint = !string.IsNullOrWhiteSpace(account.AuthenticationAddress)
            ? account.AuthenticationAddress
            : account.Address;

        var capture = await broker.SignInAsync(loginHint, initialEndpoint: null, cancellationToken).ConfigureAwait(false);

        if (capture.Outcome == OwaSessionCaptureOutcome.Canceled)
            throw new OperationCanceledException("Outlook Web Access sign-in was cancelled.");

        if (capture.Outcome != OwaSessionCaptureOutcome.Succeeded || capture.Session is null)
            throw new AuthenticationAttentionException(account, capture.ErrorMessage ?? "Outlook Web Access sign-in failed.", innerException: null);

        var session = capture.Session;

        using (var client = new OwaServiceClient(_sessionStore, account.Id, session.MailboxAddress))
        {
            client.ApplySession(session);
            try
            {
                var sessionData = await client.GetSessionDataAsync(cancellationToken).ConfigureAwait(false);
                var resolvedAddress = !string.IsNullOrWhiteSpace(sessionData.MailboxAddress)
                    ? sessionData.MailboxAddress
                    : (!string.IsNullOrWhiteSpace(session.MailboxAddress) ? session.MailboxAddress : loginHint ?? string.Empty);
                var resolvedName = !string.IsNullOrWhiteSpace(sessionData.DisplayName)
                    ? sessionData.DisplayName
                    : session.DisplayName;

                session = session with
                {
                    MailboxAddress = resolvedAddress,
                    DisplayName = resolvedName
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (string.IsNullOrWhiteSpace(session.MailboxAddress) && !string.IsNullOrWhiteSpace(loginHint))
                {
                    session = session with { MailboxAddress = loginHint };
                }
            }
        }

        await _sessionStore.SaveAsync(account.Id, session, cancellationToken).ConfigureAwait(false);

        return new TokenInformationEx(
            !string.IsNullOrWhiteSpace(session.CanaryToken) ? session.CanaryToken : (session.AccessToken ?? string.Empty),
            session.MailboxAddress);
    }

    public async Task<OwaSessionState> GetValidSessionAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        var session = await _sessionStore.GetAsync(account.Id, account.AuthenticationAddress ?? account.Address, cancellationToken).ConfigureAwait(false);
        if (session is null || (string.IsNullOrWhiteSpace(session.CanaryToken) && string.IsNullOrWhiteSpace(session.AccessToken)) || session.Cookies.Count == 0)
        {
            throw new AuthenticationAttentionException(account, "Outlook Web Access session expired. Please sign in again.", innerException: null);
        }

        return session;
    }

    public Task DeleteTokenInformationAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        return _sessionStore.DeleteAsync(account.Id, account.AuthenticationAddress ?? account.Address, cancellationToken);
    }
}
