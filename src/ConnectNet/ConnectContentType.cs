using System;

namespace ConnectNet;

internal static class ConnectContentType
{
    /// <summary>
    /// Reduces a Content-Type value to the media type that selects a codec. Parameters are
    /// dropped, with one exception: JSON is UTF-8, so a JSON media type that declares another
    /// charset keeps it (<c>application/json; charset=iso-8859-1</c>) and matches no codec.
    /// </summary>
    internal static string Canonicalize(string contentType)
    {
        var semi = contentType.IndexOf(';');
        if (semi < 0)
            return contentType.Trim();

        var mediaType = contentType.Substring(0, semi).Trim();
        if (!IsJson(mediaType))
            return mediaType;

        if (!TryFindCharset(contentType.AsSpan(semi + 1), out var charset)
            || charset.Equals("utf-8".AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return mediaType;
        }
        return mediaType + "; charset=" + charset.ToString().ToLowerInvariant();
    }

    private static bool IsJson(string mediaType)
        => mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);

    // Walks `name=value` parameters separated by ';'. A value is a token or a quoted string,
    // and only a quoted string may contain ';'.
    private static bool TryFindCharset(ReadOnlySpan<char> parameters, out ReadOnlySpan<char> charset)
    {
        charset = default;
        while (!parameters.IsEmpty)
        {
            var equals = parameters.IndexOf('=');
            var semi = parameters.IndexOf(';');
            if (equals < 0)
                return false;
            if (semi >= 0 && semi < equals)
            {
                parameters = parameters.Slice(semi + 1);
                continue;
            }

            var name = parameters.Slice(0, equals).Trim();
            var rest = parameters.Slice(equals + 1).TrimStart();
            ReadOnlySpan<char> value;
            if (!rest.IsEmpty && rest[0] == '"')
            {
                var end = 1;
                while (end < rest.Length && rest[end] != '"')
                    end += rest[end] == '\\' ? 2 : 1;
                value = rest.Slice(1, Math.Min(end, rest.Length) - 1);
                rest = end < rest.Length ? rest.Slice(end + 1) : default;
                semi = rest.IndexOf(';');
            }
            else
            {
                semi = rest.IndexOf(';');
                value = (semi < 0 ? rest : rest.Slice(0, semi)).Trim();
            }

            if (name.Equals("charset".AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                charset = value;
                return true;
            }
            parameters = semi < 0 ? default : rest.Slice(semi + 1);
        }
        return false;
    }
}
