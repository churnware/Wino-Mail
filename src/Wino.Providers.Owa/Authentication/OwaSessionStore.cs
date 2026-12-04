#nullable enable
using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Authentication;

namespace Wino.Providers.Owa.Authentication;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OwaSessionState))]
internal sealed partial class OwaSessionJsonContext : JsonSerializerContext;

public sealed class OwaSessionStore : IOwaSessionStore
{
    private const string Scope = "owa-session";

    private readonly ISecureItemStore _secureItemStore;

    public OwaSessionStore(ISecureItemStore secureItemStore)
    {
        _secureItemStore = secureItemStore ?? throw new ArgumentNullException(nameof(secureItemStore));
    }

    public Task<OwaSessionState?> GetAsync(Guid accountId, string? mailboxAddress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (accountId != Guid.Empty)
        {
            var byId = ReadByKey(GetAccountKey(accountId));
            if (byId is not null)
                return Task.FromResult<OwaSessionState?>(byId);
        }

        if (!string.IsNullOrWhiteSpace(mailboxAddress))
        {
            var byAddress = ReadByKey(GetAddressKey(mailboxAddress));
            if (byAddress is not null)
            {
                if (accountId != Guid.Empty)
                {
                    WriteSession(accountId, byAddress);
                }

                return Task.FromResult<OwaSessionState?>(byAddress);
            }
        }

        return Task.FromResult<OwaSessionState?>(null);
    }

    public Task SaveAsync(Guid accountId, OwaSessionState session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();

        WriteSession(accountId, session);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid accountId, string? mailboxAddress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (accountId != Guid.Empty)
        {
            _secureItemStore.Delete(Scope, GetAccountKey(accountId));
        }

        if (!string.IsNullOrWhiteSpace(mailboxAddress))
        {
            _secureItemStore.Delete(Scope, GetAddressKey(mailboxAddress));
        }

        return Task.CompletedTask;
    }

    private void WriteSession(Guid accountId, OwaSessionState session)
    {
        var serialized = JsonSerializer.Serialize(session, OwaSessionJsonContext.Default.OwaSessionState);
        var bytes = Encoding.UTF8.GetBytes(serialized);
        try
        {
            if (accountId != Guid.Empty)
            {
                _secureItemStore.Write(Scope, GetAccountKey(accountId), bytes);
            }

            if (!string.IsNullOrWhiteSpace(session.MailboxAddress))
            {
                _secureItemStore.Write(Scope, GetAddressKey(session.MailboxAddress), bytes);
            }
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private OwaSessionState? ReadByKey(string key)
    {
        var bytes = _secureItemStore.Read(Scope, key);
        if (bytes is null || bytes.Length == 0)
            return null;

        try
        {
            var raw = Encoding.UTF8.GetString(bytes);
            return JsonSerializer.Deserialize(raw, OwaSessionJsonContext.Default.OwaSessionState);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    private static string GetAccountKey(Guid accountId) => $"id:{accountId:N}";

    private static string GetAddressKey(string mailboxAddress) => $"addr:{mailboxAddress.Trim().ToLowerInvariant()}";
}
