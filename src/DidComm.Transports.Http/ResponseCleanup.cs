namespace DidComm.Transports.Http;

/// <summary>
/// Cleaning up an HTTP answer without changing what it said. The content of a response can be the
/// host's own (a handler of the <c>"didcomm"</c> client puts it there), and disposing it runs that code.
/// </summary>
internal static class ResponseCleanup
{
    /// <summary>
    /// Dispose <paramref name="response"/>; never throws. The endpoint has answered by now, so a cleanup
    /// that fails must not replace that answer, or the exception that is already on its way.
    /// </summary>
    /// <param name="response">The response to dispose.</param>
    internal static void DisposeQuietly(this HttpResponseMessage response)
    {
        try
        {
            response.Dispose();
        }
        catch
        {
            // The content is host code; it must not change the send's outcome.
        }
    }
}
