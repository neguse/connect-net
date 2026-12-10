using Xunit;

namespace ConnectNet.Tests;

public class ConnectContentTypeTests
{
    [Theory]
    [InlineData("application/json", "application/json")]
    [InlineData(" application/json ", "application/json")]
    [InlineData("application/json; charset=utf-8", "application/json")]
    [InlineData("application/json; charset=UTF-8", "application/json")]
    [InlineData("application/json; charset=\"utf-8\"", "application/json")]
    [InlineData("application/json; charset=utf-8; foo=bar", "application/json")]
    [InlineData("application/json; foo=bar", "application/json")]
    [InlineData("application/json; foo=\"a;b\"; charset=utf-8", "application/json")]
    [InlineData("application/json;", "application/json")]
    [InlineData("application/connect+json; foo=bar; charset=utf-8", "application/connect+json")]
    [InlineData("application/proto; charset=iso-8859-1", "application/proto")]
    [InlineData("application/connect+proto; foo=bar", "application/connect+proto")]
    public void Canonicalize_DropsParametersThatDoNotSelectACodec(string contentType, string expected)
    {
        Assert.Equal(expected, ConnectContentType.Canonicalize(contentType));
    }

    [Theory]
    [InlineData("application/json; charset=iso-8859-1", "application/json; charset=iso-8859-1")]
    [InlineData("application/json; foo=bar; charset=ISO-8859-1", "application/json; charset=iso-8859-1")]
    [InlineData("application/json; foo=\"a;b\"; charset=\"latin1\"", "application/json; charset=latin1")]
    [InlineData("application/json; charset=", "application/json; charset=")]
    [InlineData("application/connect+json; charset=iso-8859-1", "application/connect+json; charset=iso-8859-1")]
    public void Canonicalize_KeepsANonUtf8CharsetOnJson(string contentType, string expected)
    {
        Assert.Equal(expected, ConnectContentType.Canonicalize(contentType));
    }
}
