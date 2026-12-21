using System.Net;
using Hubertech.Pulse.Api.Infrastructure.Security;

namespace Hubertech.Pulse.Tests;

public class SafeUrlValidatorTests
{
    private static SafeUrlValidator WithDns(params string[] addresses) =>
        new((_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray()));

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://127.1.2.3:8080/admin")]
    [InlineData("http://[::1]/")]
    [InlineData("http://localhost/")]
    [InlineData("http://api.localhost/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    public void Blocks_loopback(string url) => Assert.False(SafeUrlValidator.ValidateSyntax(url).IsAllowed);

    [Theory]
    [InlineData("http://10.0.0.1/")]
    [InlineData("http://10.255.255.255/")]
    [InlineData("http://172.16.0.1/")]
    [InlineData("http://172.31.255.254/")]
    [InlineData("https://192.168.1.10/")]
    [InlineData("http://[::ffff:192.168.0.1]/")]
    [InlineData("http://[fd00::1]/")]
    public void Blocks_private_ranges(string url) => Assert.False(SafeUrlValidator.ValidateSyntax(url).IsAllowed);

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://169.254.0.1/")]
    [InlineData("http://[fe80::1]/")]
    public void Blocks_link_local(string url) => Assert.False(SafeUrlValidator.ValidateSyntax(url).IsAllowed);

    [Theory]
    [InlineData("http://0.0.0.0/")]
    [InlineData("http://[::]/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("http://[ff02::1]/")]
    [InlineData("http://255.255.255.255/")]
    public void Blocks_unspecified_multicast_and_broadcast(string url) =>
        Assert.False(SafeUrlValidator.ValidateSyntax(url).IsAllowed);

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("file://C:/Windows/win.ini")]
    [InlineData("ftp://example.com/")]
    [InlineData("gopher://example.com/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    public void Blocks_non_http_schemes(string url)
    {
        var result = SafeUrlValidator.ValidateSyntax(url);
        Assert.False(result.IsAllowed);
        Assert.NotNull(result.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("/relative/path")]
    [InlineData("not a url")]
    [InlineData("https://user:pass@example.com/")]
    public void Blocks_malformed_or_credentialed_urls(string? url) =>
        Assert.False(SafeUrlValidator.ValidateSyntax(url).IsAllowed);

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://www.autodesk.com/products/")]
    [InlineData("http://example.org:8080/path?q=1#frag")]
    [InlineData("https://8.8.8.8/")]
    [InlineData("https://[2606:4700:4700::1111]/")]
    [InlineData("https://172.32.0.1/")]
    public void Allows_public_http_and_https_syntax(string url)
    {
        var result = SafeUrlValidator.ValidateSyntax(url);
        Assert.True(result.IsAllowed, result.Reason);
        Assert.NotNull(result.Uri);
    }

    [Fact]
    public async Task ValidateAsync_allows_host_resolving_to_public_addresses()
    {
        var result = await WithDns("93.184.215.14", "2606:2800:21f:cb07:6820:80da:af6b:8b2c")
            .ValidateAsync("https://example.com/feed.xml");
        Assert.True(result.IsAllowed, result.Reason);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    public async Task ValidateAsync_blocks_host_resolving_to_non_public_address(string resolved)
    {
        var result = await WithDns(resolved).ValidateAsync("https://rebind.attacker.test/");
        Assert.False(result.IsAllowed);
        Assert.Contains(resolved, result.Reason);
    }

    [Fact]
    public async Task ValidateAsync_blocks_when_any_resolved_address_is_private()
    {
        var result = await WithDns("8.8.8.8", "192.168.0.5").ValidateAsync("https://mixed.test/");
        Assert.False(result.IsAllowed);
    }

    [Fact]
    public async Task ValidateAsync_blocks_unresolvable_host()
    {
        var result = await WithDns().ValidateAsync("https://nowhere.test/");
        Assert.False(result.IsAllowed);
    }

    [Theory]
    [InlineData("http://127.0.0.1:9/")]
    [InlineData("http://rebind.attacker.test:9/")]
    public async Task Hardened_handler_refuses_to_connect_to_non_public_addresses(string url)
    {
        // The resolver returns loopback for any hostname, simulating a DNS-rebinding answer at connect time.
        using var handler = WithDns("127.0.0.1").CreateHandler();
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(url));
        Assert.Contains("blocked", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("100.64.0.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("64:ff9b::7f00:1", false)]
    [InlineData("::7f00:1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2001:4860:4860::8888", true)]
    public void IsPublicAddress_classifies_edge_ranges(string address, bool expected) =>
        Assert.Equal(expected, SafeUrlValidator.IsPublicAddress(IPAddress.Parse(address)));
}
