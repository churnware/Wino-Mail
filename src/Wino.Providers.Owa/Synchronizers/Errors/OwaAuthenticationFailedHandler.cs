#nullable enable
using System.Threading.Tasks;
using Serilog;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Exceptions;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Synchronization;
using Wino.Core.Interfaces;
using Wino.Providers.Owa.Protocol;

namespace Wino.Providers.Owa.Synchronizers.Errors;

public sealed class OwaAuthenticationFailedHandler : ISynchronizerErrorHandler
{
    private readonly ILogger _logger = Log.ForContext<OwaAuthenticationFailedHandler>();
    private readonly IAccountService _accountService;

    public OwaAuthenticationFailedHandler(IAccountService accountService)
    {
        _accountService = accountService;
    }

    public bool CanHandle(SynchronizerErrorContext error)
        => error.Exception is OwaAuthenticationException or AuthenticationAttentionException;

    public async Task<bool> HandleAsync(SynchronizerErrorContext error)
    {
        _logger.Warning(error.Exception,
            "OWA session expired or authentication failed for account {AccountName} ({AccountId}).",
            error.Account?.Name, error.Account?.Id);

        if (error.Account is not null)
        {
            await PersistInvalidCredentialAttentionAsync(error.Account).ConfigureAwait(false);
        }

        error.Severity = SynchronizerErrorSeverity.AuthRequired;
        error.Category = SynchronizerErrorCategory.Authentication;
        error.RetryDelay = null;

        return true;
    }

    private async Task PersistInvalidCredentialAttentionAsync(MailAccount account)
    {
        var persisted = await _accountService.GetAccountAsync(account.Id).ConfigureAwait(false);
        if (persisted is null || persisted.AttentionReason == AccountAttentionReason.InvalidCredentials)
            return;

        persisted.AttentionReason = AccountAttentionReason.InvalidCredentials;
        await _accountService.UpdateAccountAsync(persisted).ConfigureAwait(false);
    }
}
