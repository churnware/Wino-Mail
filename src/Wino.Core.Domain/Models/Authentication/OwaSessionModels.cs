#nullable enable
using System;
using System.Collections.Generic;

namespace Wino.Core.Domain.Models.Authentication;

public sealed record OwaSessionCookie(
    string Name,
    string Value,
    string Domain,
    string Path,
    DateTimeOffset? ExpiresUtc,
    bool IsSecure,
    bool IsHttpOnly);

public sealed record OwaSessionState(
    string BaseUri,
    string CanaryToken,
    string MailboxAddress,
    string DisplayName,
    DateTimeOffset CapturedAtUtc,
    List<OwaSessionCookie> Cookies,
    string? AccessToken = null);

public enum OwaSessionCaptureOutcome
{
    Succeeded,
    Canceled,
    Failed
}

public sealed record OwaSessionCaptureResult(
    OwaSessionCaptureOutcome Outcome,
    OwaSessionState? Session = null,
    string? ErrorMessage = null)
{
    public static OwaSessionCaptureResult Succeeded(OwaSessionState session)
        => new(OwaSessionCaptureOutcome.Succeeded, session);

    public static OwaSessionCaptureResult Canceled { get; } = new(OwaSessionCaptureOutcome.Canceled);

    public static OwaSessionCaptureResult Failed(string? errorMessage = null)
        => new(OwaSessionCaptureOutcome.Failed, ErrorMessage: errorMessage);
}
