using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;

namespace DidComm.Transports;

/// <summary>
/// Reads an address that somebody else wrote: in a DID document, a message or an HTTP header. Text
/// that is no address is a plain <c>false</c>, never an exception.
/// </summary>
/// <remarks>
/// <see cref="Uri.TryCreate(string, UriKind, out Uri)"/> promises that too, but on .NET 10 it throws an
/// <see cref="IndexOutOfRangeException"/> for some text, such as <c>file://</c> followed by only a
/// bidirectional control character (U+200F, for one): https://github.com/dotnet/runtime/issues/1487.
/// .NET 11 has the fix (https://github.com/dotnet/runtime/pull/121653) and reads that text as a
/// <c>file:</c> address, which no caller here takes, so both end the same. Once this library no longer
/// runs on .NET 10, this class can go and its callers can use <see cref="Uri"/> directly.
/// </remarks>
internal static class UntrustedUri
{
    /// <summary>Read an absolute address.</summary>
    /// <param name="text">What the other side wrote.</param>
    /// <param name="uri">The address, or <c>null</c> when there is none to use.</param>
    internal static bool TryCreate([NotNullWhen(true)] string? text, [NotNullWhen(true)] out Uri? uri)
    {
        try
        {
            return Uri.TryCreate(text, UriKind.Absolute, out uri);
        }
        catch (IndexOutOfRangeException)
        {
            uri = null;
            return false;
        }
    }

    /// <summary>
    /// Read the <c>Location</c> of a redirect and resolve it against the address that answered. The
    /// header is parsed when it is read, so reading it can throw too.
    /// </summary>
    /// <param name="current">The address that answered.</param>
    /// <param name="headers">The headers of its answer.</param>
    /// <param name="next">Where the redirect points, or <c>null</c> when it names no usable address.</param>
    internal static bool TryReadLocation(Uri current, HttpResponseHeaders headers, [NotNullWhen(true)] out Uri? next)
    {
        next = null;
        try
        {
            return headers.Location is { } location && Uri.TryCreate(current, location, out next);
        }
        catch (IndexOutOfRangeException)
        {
            return false;
        }
    }
}
