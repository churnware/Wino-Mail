#nullable enable
using Wino.Core.Domain.Interfaces;
using Wino.Core.Services;
using Wino.Core.Synchronizers.Errors;

namespace Wino.Providers.Owa.Synchronizers.Errors;

public interface IOwaSynchronizerErrorHandlerFactory : ISynchronizerErrorHandlerFactory;

public sealed class OwaSynchronizerErrorHandlingFactory : SynchronizerErrorHandlingFactory, IOwaSynchronizerErrorHandlerFactory
{
    public OwaSynchronizerErrorHandlingFactory(
        OwaAuthenticationFailedHandler authenticationFailedHandler,
        OwaRateLimitHandler rateLimitHandler,
        OwaSyncStateExpiredHandler syncStateExpiredHandler,
        EntityNotFoundHandler entityNotFoundHandler)
    {
        RegisterHandler(authenticationFailedHandler);
        RegisterHandler(rateLimitHandler);
        RegisterHandler(syncStateExpiredHandler);
        RegisterHandler(entityNotFoundHandler);
    }
}
