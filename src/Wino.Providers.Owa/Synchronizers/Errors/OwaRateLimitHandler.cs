#nullable enable
using System;
using System.Threading.Tasks;
using Serilog;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Synchronization;
using Wino.Core.Interfaces;
using Wino.Providers.Owa.Protocol;

namespace Wino.Providers.Owa.Synchronizers.Errors;

public sealed class OwaRateLimitHandler : ISynchronizerErrorHandler
{
    private readonly ILogger _logger = Log.ForContext<OwaRateLimitHandler>();

    public bool CanHandle(SynchronizerErrorContext error)
        => error.Exception is OwaRateLimitException;

    public Task<bool> HandleAsync(SynchronizerErrorContext error)
    {
        var retryAfter = (error.Exception as OwaRateLimitException)?.RetryAfter ?? TimeSpan.FromSeconds(15);

        _logger.Warning(error.Exception,
            "OWA rate limit hit for account {AccountName} ({AccountId}). Retry after {Seconds}s.",
            error.Account?.Name, error.Account?.Id, retryAfter.TotalSeconds);

        error.Severity = SynchronizerErrorSeverity.Transient;
        error.Category = SynchronizerErrorCategory.RateLimit;
        error.RetryDelay = retryAfter;

        return Task.FromResult(true);
    }
}
