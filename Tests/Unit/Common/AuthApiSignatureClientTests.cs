using Microsoft.Extensions.Configuration;
using TruLoad.Backend.Services.Implementations.Auth;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Common;

public class AuthApiSignatureClientTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void Endpoint_needs_both_url_and_key()
    {
        Assert.False(AuthApiEndpoint.TryGet(Config(("Auth:BaseUrl", "https://sso.example")), out _, out _));
        Assert.False(AuthApiEndpoint.TryGet(Config(("INTERNAL_SERVICE_KEY", "k")), out _, out _));
    }

    [Fact]
    public void Endpoint_falls_back_to_the_issuer_and_trims_the_slash()
    {
        Assert.True(AuthApiEndpoint.TryGet(Config(("Auth:SsoIssuer", "https://sso.example/ "), ("INTERNAL_SERVICE_KEY", " k ")), out var url, out var key));
        Assert.Equal("https://sso.example", url);
        Assert.Equal("k", key);
    }

    [Theory]
    [InlineData(1, 250)]
    [InlineData(2, 500)]
    [InlineData(3, 1000)]
    [InlineData(9, 2000)]
    public void Backoff_is_jittered_and_capped(int attempt, int ceilingMs)
    {
        for (var i = 0; i < 50; i++)
        {
            var delay = AuthApiSignatureClient.Backoff(attempt).TotalMilliseconds;
            Assert.InRange(delay, 50, ceilingMs);
        }
    }
}
