namespace Elysian.Application.Exceptions
{
    /// <summary>
    /// Square returned an error or couldn't be reached. Messages never include a token.
    /// </summary>
    public class SquareApiException(string message, int? statusCode = null, string? code = null, Exception? innerException = null) : Exception(message, innerException)
    {
        /// <summary>HTTP status code, or null when no response was received</summary>
        public int? StatusCode { get; } = statusCode;

        /// <summary>Square's own code from the response body, such as ACCESS_TOKEN_REVOKED</summary>
        public string? Code { get; } = code;

        /// <summary>The shop has to connect again: its access was taken away, has run out, or doesn't allow this</summary>
        public bool IsRefused => StatusCode is 401 or 403;
    }
}
