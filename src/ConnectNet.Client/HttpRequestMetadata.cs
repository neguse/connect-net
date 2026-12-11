using System.Collections.Generic;
using System.Net.Http.Headers;

namespace ConnectNet.Client;

/// <summary>The caller's request metadata, as the headers of an HTTP request.</summary>
internal static class HttpRequestMetadata
{
    /// <summary>
    /// Adds <paramref name="metadata"/> to <paramref name="headers"/>, which hold the headers
    /// the call itself sets. A name must be an HTTP token, and a value may hold only horizontal
    /// tab, space and visible ASCII. The check is made here because the runtime writes a value
    /// as it is given: a line break in one ends the header and starts whatever follows it.
    /// <para>
    /// Metadata is sent as given or not at all. A name the call has set (its protocol headers)
    /// would get a second value, and a name of the request body's headers (<c>Content-Type</c>)
    /// is one the request headers do not take; both are refused.
    /// </para>
    /// </summary>
    /// <exception cref="ConnectException">A name or a value cannot be sent as an HTTP header of the call.</exception>
    public static void AddTo(HttpRequestHeaders headers, IDictionary<string, string>? metadata)
    {
        if (metadata == null)
            return;

        // All of it is checked against the call's headers before any of it is added: two names
        // that differ only in case are one header with two values, not a clash.
        foreach (var entry in metadata)
        {
            if (!ConnectWebSocket.IsMetadataKey(entry.Key.ToLowerInvariant()) || !ConnectWebSocket.IsMetadataValue(entry.Value ?? ""))
                throw CannotBeSent(entry.Key);
            if (headers.TryGetValues(entry.Key, out _))
            {
                throw new ConnectException(ConnectCode.InvalidArgument,
                    $"request header \"{entry.Key}\" is set by the call");
            }
        }

        foreach (var entry in metadata)
        {
            if (!headers.TryAddWithoutValidation(entry.Key, entry.Value ?? ""))
                throw CannotBeSent(entry.Key);
        }
    }

    private static ConnectException CannotBeSent(string name)
        => new ConnectException(ConnectCode.InvalidArgument, $"request header \"{name}\" cannot be sent over HTTP");
}
