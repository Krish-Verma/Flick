using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using LocalClip.Core.Sharing;
using Xunit;

namespace LocalClip.Core.Tests;

public class WebhookTimeoutTests
{
    [Fact]
    public void TimeoutFor_ScalesWithSize()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), DiscordWebhookClient.TimeoutFor(0));
        Assert.Equal(TimeSpan.FromSeconds(30), DiscordWebhookClient.TimeoutFor(1_000_000)); // 19 s -> floor
        Assert.Equal(TimeSpan.FromSeconds(115), DiscordWebhookClient.TimeoutFor(25_000_000)); // 15 + 100
        Assert.Equal(TimeSpan.FromMinutes(15), DiscordWebhookClient.TimeoutFor(10_000_000_000));
    }

    [Fact]
    public async Task Webhook413_MapsToFriendlyMessage()
    {
        var handler = new MockHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge)
        {
            Content = new StringContent("{\"message\":\"Request entity too large\"}")
        });
        using var client = new HttpClient(handler);
        var webhook = new DiscordWebhookClient(client);
        string tmp = Path.Combine(Path.GetTempPath(), $"t_{Guid.NewGuid():N}.mp4");
        File.WriteAllText(tmp, "x");
        try
        {
            var r = await webhook.PostClipAsync("https://discord.com/api/webhooks/1234567890/abc123XYZ_-", tmp);
            Assert.False(r.Success);
            Assert.Equal(413, r.StatusCode);
            Assert.Equal("Too large for this server. Pick a smaller size.", r.ErrorMessage);
        }
        finally { File.Delete(tmp); }
    }
}
