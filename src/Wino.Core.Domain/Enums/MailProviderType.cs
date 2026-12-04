namespace Wino.Core.Domain.Enums;

public enum MailProviderType
{
    Outlook,
    Gmail,
    IMAP4 = 4, // 2-3 were removed after release. Don't change for backward compatibility.
    POP3 = 5,

    /// <summary>
    /// On-premises Exchange Server over MAPI over HTTP, with Exchange Web Services as the fallback transport.
    /// </summary>
    Exchange = 6,

    /// <summary>
    /// Organisational Microsoft 365 mailbox over Outlook Web Access (OWA) with Microsoft-hosted authentication.
    /// </summary>
    OutlookWebAccess = 7
}
