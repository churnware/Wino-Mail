#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Models.Authentication;

namespace Wino.Core.Domain.Interfaces;

/// <summary>
/// Presents Microsoft-hosted Outlook Web Access sign-in (supporting organisational SSO, MFA and Conditional Access)
/// and returns the captured authenticated OWA session cookies and anti-CSRF canary token.
/// </summary>
public interface IOwaSessionBroker
{
    Task<OwaSessionCaptureResult> SignInAsync(
        string? loginHint,
        Uri? initialEndpoint = null,
        CancellationToken cancellationToken = default);
}
