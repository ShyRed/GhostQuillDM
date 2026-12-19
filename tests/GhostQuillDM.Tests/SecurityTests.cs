using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Web;
using Microsoft.AspNetCore.Builder;

namespace GhostQuillDM.Tests;

public sealed class SecurityTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static HttpRequestMessage Unlock(long id, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/users/{id}/unlock");
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }
        return request;
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")] // a sibling subdomain still gets the SameSite=Lax cookie
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Origin", "null")]
    public async Task Api_requests_from_other_origins_are_rejected(string header, string value)
    {
        var (admin, _) = await _app.Admin();
        var player = await _app.Browser().RegisterOk("mira");

        var response = await admin.SendAsync(Unlock(player.Id, (header, value)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(CrossOriginGuard.ErrorCode, await response.ErrorCode());
        Assert.Equal("pending", (await admin.GetFromJsonAsync<List<UserRow>>("/api/admin/users"))!.Single(u => u.Id == player.Id).Status);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "same-origin")]
    [InlineData("Sec-Fetch-Site", "none")]
    [InlineData("Origin", "http://localhost")]
    public async Task Api_requests_from_the_same_origin_are_allowed(string header, string value)
    {
        var (admin, _) = await _app.Admin();
        var player = await _app.Browser().RegisterOk("mira");

        var response = await admin.SendAsync(Unlock(player.Id, (header, value)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public void Trusted_proxies_accept_addresses_and_networks()
    {
        var options = new ForwardedHeadersOptions();

        ProxySetup.Configure(options, "172.16.0.0/12, 10.1.2.3;fd00::/8");

        Assert.Contains(IPAddress.Parse("10.1.2.3"), options.KnownProxies);
        Assert.Contains(options.KnownIPNetworks, n => n.Contains(IPAddress.Parse("172.20.0.5")));
        Assert.Contains(options.KnownIPNetworks, n => n.Contains(IPAddress.Parse("fd00::1")));
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("10.0.0.0/99")]
    public void Invalid_trusted_proxies_fail_at_startup(string value)
    {
        Assert.Throws<InvalidOperationException>(() => ProxySetup.Configure(new ForwardedHeadersOptions(), value));
    }
}
