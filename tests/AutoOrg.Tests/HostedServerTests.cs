using System.Net;
using System.Security.Cryptography;
using AutoOrg.Core;
using AutoOrg.Server;
using Xunit;

namespace AutoOrg.Tests;

/// <summary>What a server for several people must get right in one place. The rest is covered against real processes in tests/desktop/phase3.test.mjs.</summary>
public sealed class HostedServerTests
{
    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.15.0.1", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("64:ff9b::808:808", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.9.9.9", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::10.0.0.1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:0a00:0001::1", false)]
    [InlineData("2001:0:53aa::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fec0::1", false)]
    [InlineData("ff02::1", false)]
    public void Only_the_public_internet_is_public(string address, bool isPublic) => Assert.Equal(isPublic, OutboundHttp.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("10.0.0.7")]
    [InlineData("127.0.0.1")]
    [InlineData("8.8.8.8", "169.254.169.254")]
    public async Task A_name_that_leads_inside_is_refused_when_connecting(params string[] addresses)
    {
        var asked = 0;
        var outbound = new OutboundHttp(publicOnly: true, resolve: (_, _) =>
        {
            asked++;
            return Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());
        });
        // Nothing about the name gives it away beforehand.
        outbound.Check(new Uri("https://service.example/"));
        using var http = outbound.Create(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync("https://service.example/"));
        Assert.Contains("internal network address", error.ToString());
        Assert.Equal(1, asked);
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("http://localhost/")]
    [InlineData("https://127.1/")]
    [InlineData("https://0x7f000001/")]
    [InlineData("https://2130706433/")]
    [InlineData("https://[::ffff:127.0.0.1]/")]
    [InlineData("https://user:pass@example.com/")]
    public void An_address_that_is_plainly_wrong_is_refused_at_once(string url)
        => Assert.Throws<InvalidOperationException>(() => new OutboundHttp(publicOnly: true).Check(new Uri(url)));

    [Fact]
    public void A_sealed_secret_opens_only_for_what_it_was_sealed_for()
    {
        var (old, next) = (NewKey(), NewKey());
        var sealer = new SecretSealer([old]);
        var box = sealer.Seal("the value", "ana\nbank");
        Assert.Equal("the value", sealer.Open(box, "ana\nbank"));
        Assert.NotEqual(box, sealer.Seal("the value", "ana\nbank"));
        foreach (var other in new[] { "ben\nbank", "ana\nother" }) Assert.ThrowsAny<CryptographicException>(() => sealer.Open(box, other));
        var (id, data) = (box[..(box.IndexOf('.') + 1)], Convert.FromBase64String(box[(box.IndexOf('.') + 1)..]));
        data[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => sealer.Open(id + Convert.ToBase64String(data), "ana\nbank"));

        var rotated = new SecretSealer([next, old]);
        Assert.Equal("the value", rotated.Open(box, "ana\nbank"));
        Assert.False(rotated.IsCurrent(box));
        Assert.True(rotated.IsCurrent(rotated.Seal("x", "y")));
        Assert.Contains("isn't in", Assert.Throws<InvalidOperationException>(() => new SecretSealer([next]).Open(box, "ana\nbank")).Message);
        foreach (var bad in new[] { "", "short", Convert.ToBase64String(new byte[31]) }) Assert.Throws<ArgumentException>(() => new SecretSealer([bad]));
        Assert.Throws<ArgumentException>(() => new SecretSealer([old, old]));
    }

    [Fact]
    public async Task Text_that_is_left_out_is_found_however_it_is_split()
    {
        const string prefix = "abcdefghij234567abcd-";
        var text = $"{{\"orgId\":\"{prefix}desk\",\"a\":\"abcdefghij\",\"b\":\"{prefix}{prefix}x abcdefghij234567abcd";
        foreach (var size in new[] { 1, 2, 5, 13, 1000 })
        {
            var sent = new MemoryStream();
            await using (var stream = new RemovingStream(System.Text.Encoding.UTF8.GetBytes(prefix), sent))
            {
                foreach (var chunk in System.Text.Encoding.UTF8.GetBytes(text).Chunk(size)) await stream.WriteAsync(chunk);
                await stream.FinishAsync();
            }
            Assert.Equal(text.Replace(prefix, ""), System.Text.Encoding.UTF8.GetString(sent.ToArray()));
        }
    }

    [Theory]
    [InlineData("/owner/history", "/owner/history")]
    [InlineData("//evil.example", "/owner/approvals")]
    [InlineData("/\\evil.example", "/owner/approvals")]
    [InlineData("https://evil.example", "/owner/approvals")]
    [InlineData(".evil.example", "/owner/approvals")]
    [InlineData("/a\r\nSet-Cookie: x", "/owner/approvals")]
    [InlineData(null, "/owner/approvals")]
    public void A_sign_in_only_leads_back_to_this_server(string? next, string expected) => Assert.Equal(expected, HostedAccess.LocalPath(next));

    [Fact]
    public async Task One_approval_carries_a_proposal_out_and_an_interrupted_one_is_not_repeated()
    {
        var directory = Directory.CreateTempSubdirectory("aorg-hosted-").FullName;
        try
        {
            var proposals = new ChangeProposalStore(new FileHostStore(directory));
            var made = proposals.Add(new ChangeProposal(ChangeProposalStore.NewId(), "desk", "go_live", "Take it live", [], "POST", "/x", "", 1, "i", DateTimeOffset.UtcNow));
            var claims = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => proposals.TryApply(made.Id))));
            Assert.Single(claims, claimed => claimed);
            Assert.Equal(ChangeProposal.Applying, proposals.Find(made.Id)!.Status);
            Assert.Null(proposals.Close(made.Id, ChangeProposal.Declined));

            var store = new FileHostStore(directory);
            store.Update<ChangeProposal>($"proposals/{made.Id}", p => p! with { ApplyingSince = DateTimeOffset.UtcNow.AddHours(-1) });
            Assert.Equal(ChangeProposal.Failed, proposals.Find(made.Id)!.Status);
            Assert.False(proposals.TryApply(made.Id));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
