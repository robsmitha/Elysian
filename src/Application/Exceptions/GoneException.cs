namespace Elysian.Application.Exceptions
{
    /// <summary>
    /// What was asked for existed and has been closed on purpose, e.g. a client gallery that expired or was
    /// archived. Becomes HTTP 410, so the page can say so rather than "not found".
    /// </summary>
    public class GoneException(string message) : Exception(message);
}
