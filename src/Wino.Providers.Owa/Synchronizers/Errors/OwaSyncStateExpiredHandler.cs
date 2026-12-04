#nullable enable
using System.Threading.Tasks;
using Serilog;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Synchronization;
using Wino.Core.Interfaces;
using Wino.Providers.Owa.Integration.Processors;
using Wino.Providers.Owa.Protocol;

namespace Wino.Providers.Owa.Synchronizers.Errors;

public sealed class OwaSyncStateExpiredHandler : ISynchronizerErrorHandler
{
    private readonly ILogger _logger = Log.ForContext<OwaSyncStateExpiredHandler>();
    private readonly IOwaChangeProcessor _changeProcessor;

    public OwaSyncStateExpiredHandler(IOwaChangeProcessor changeProcessor)
    {
        _changeProcessor = changeProcessor;
    }

    public bool CanHandle(SynchronizerErrorContext error)
        => error.Exception is OwaSyncStateExpiredException;

    public async Task<bool> HandleAsync(SynchronizerErrorContext error)
    {
        _logger.Warning("OWA SyncState expired for account {AccountName} ({AccountId}). Resetting folder cursor.",
            error.Account?.Name, error.Account?.Id);

        if (error.FolderId.HasValue)
        {
            await _changeProcessor.ResetFolderDeltaTokenAsync(error.FolderId.Value).ConfigureAwait(false);
        }

        return true;
    }
}
