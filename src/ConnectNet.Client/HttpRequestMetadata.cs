using System.Collections.Generic;
using System.Net.Http.Headers;

namespace ConnectNet.Client;

/// <summary>The caller's request metadata, as the headers of an HTTP request.</summary>
internal static class HttpRequestMetadata
{
    /// <summary>
    /// Adds <paramref name="metadata"/> to <paramref name="headers"/>. A name must be an HTTP
    /// token, and a value may hold only horizontal tab, space and visible ASCII. The check is
    /// made here because the runtime writes a value as it is given: a line break in one ends
    /// the header and starts whatever follows it.
    /// </summary>
    /// <exception cref="ConnectException">A name or a value cannot be sent as an HTTP header.</exception>
    public static void AddTo(HttpRequestHeaders headers, IDictionary<string, string>? metadata)
    {
        if (metadata == null)
            return;

        foreach (var entry in metadata)
        {
            var value = entry.Value ?? "";
            if (!ConnectWebSocket.IsMetadataKey(entry.Key.ToLowerInvariant()) || !ConnectWebSocket.IsMetadataValue(value))
            {
                throw new ConnectException(ConnectCode.InvalidArgument,
                    $"request header \"{entry.Key}\" cannot be sent over HTTP");
            }
            headers.TryAddWithoutValidation(entry.Key, value);
        }
    }
}
