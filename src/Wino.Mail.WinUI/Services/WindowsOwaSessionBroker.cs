#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Authentication;
using Wino.Mail.WinUI.Interfaces;

namespace Wino.Mail.WinUI.Services;

public sealed class WindowsOwaSessionBroker : IOwaSessionBroker
{
    private readonly IDispatcher _dispatcher;
    private readonly Lazy<IWinoDialogService> _dialogService;

    public WindowsOwaSessionBroker(IDispatcher dispatcher, Lazy<IWinoDialogService> dialogService)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));
    }

    public async Task<OwaSessionCaptureResult> SignInAsync(
        string? loginHint,
        Uri? initialEndpoint = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var presentation = Task.FromResult(OwaSessionCaptureResult.Failed());
        await _dispatcher.ExecuteOnUIThread(() =>
            presentation = _dialogService.Value.ShowOwaSignInDialogAsync(loginHint, initialEndpoint, cancellationToken)).ConfigureAwait(false);

        var result = await presentation.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        return result;
    }
}
