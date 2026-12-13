using System.Net;

namespace Zenmanage.Exceptions;

/// <summary>
/// Raised when flag rules cannot be retrieved from the API.
/// </summary>
public sealed class FetchRulesException : ZenmanageException
{
    public FetchRulesException(string message)
        : base(message)
    {
    }

    public FetchRulesException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// The HTTP status of the response that failed the request, or <c>null</c> when the
    /// failure was not an HTTP status, such as a network error.
    /// </summary>
    public HttpStatusCode? StatusCode { get; init; }
}