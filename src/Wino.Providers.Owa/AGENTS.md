# Wino.Providers.Owa

Organisational Microsoft 365 mailboxes over Outlook Web Access (OWA) using Microsoft-hosted authentication (supporting SSO, MFA and Conditional Access) and direct Native AOT HTTP calls to `service.svc` and `sessiondata.ashx`. It references `Wino.Core` only. Read [Wino.Core](../Wino.Core/AGENTS.md) first for the request pipeline and the provider registry.

## Hard stops

- **Zero persistent browser processes.** WebView2 is used strictly during interactive sign-in (`IOwaSessionBroker`) to satisfy Microsoft-hosted authentication, MFA and Conditional Access, then closed immediately. All synchronization and mutations run over plain `HttpClient`.
- **Encrypted session storage only.** Cookies and `X-OWA-CANARY` tokens live only in `IOwaSessionStore` (backed by `ISecureItemStore`, DPAPI on Windows). Never log cookie values or canary tokens.
- **No reflection-based JSON.** Every serializer and deserializer uses source-generated `System.Text.Json` or `JsonDocument`/`Utf8JsonWriter`; the Windows app is Native AOT.
- **No other provider.** This project never references another `Wino.Providers.*` project, and nothing outside the hosts references this one.
- **Server-confirmed writes only.** Route all mutations through Wino's request pipeline (`ApplyUIChanges` / `RevertUIChanges`) and write to SQLite only after `service.svc` confirms success.

## Always

- Register OWA services in `AddOwaProvider` ([Providers/OwaProvider.cs](Providers/OwaProvider.cs)).
- Every file's namespace is `Wino.Providers.Owa` plus its folder path.
- Keep `X-OWA-CANARY` rotation and HTTP 449 retry inside `OwaServiceClient`.
- Surface expired sessions (HTTP 401/440 or redirect to Microsoft login) as `OwaAuthenticationException`, which `OwaProviderModule.IsAuthorizationFailure` recognizes so Wino triggers its standard re-authentication flow.
