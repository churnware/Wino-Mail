#nullable enable
using System;
using System.Net;

namespace Wino.Providers.Owa.Protocol;

public sealed class OwaAuthenticationException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public OwaAuthenticationException(string message, HttpStatusCode? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }
}

public sealed class OwaRateLimitException : Exception
{
    public TimeSpan? RetryAfter { get; }

    public OwaRateLimitException(string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RetryAfter = retryAfter;
    }
}

public sealed class OwaSyncStateExpiredException : Exception
{
    public string? FolderId { get; }

    public OwaSyncStateExpiredException(string message, string? folderId = null)
        : base(message)
    {
        FolderId = folderId;
    }
}

public sealed class OwaServiceException : Exception
{
    public string? ResponseCode { get; }
    public HttpStatusCode? StatusCode { get; }

    public OwaServiceException(string message, string? responseCode = null, HttpStatusCode? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ResponseCode = responseCode;
        StatusCode = statusCode;
    }
}
