#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Models.Authentication;

namespace Wino.Core.Domain.Interfaces;

/// <summary>
/// Persists encrypted Outlook Web Access session state (cookies, anti-CSRF canary, resolved OWA host)
/// backed by <see cref="ISecureItemStore"/>.
/// </summary>
public interface IOwaSessionStore
{
    Task<OwaSessionState?> GetAsync(Guid accountId, string? mailboxAddress = null, CancellationToken cancellationToken = default);

    Task SaveAsync(Guid accountId, OwaSessionState session, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid accountId, string? mailboxAddress = null, CancellationToken cancellationToken = default);
}
