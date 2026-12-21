using System.Net;

namespace FinanceManager.Tests;

public sealed class WebAppTests
{
    [Theory]
    [InlineData("/", "Übersicht")]
    [InlineData("/transactions", "Buchungen")]
    [InlineData("/settings", "Einstellungen")]
    [InlineData("/notifications", "Mitteilungen")]
    [InlineData("/recurring", "Fixkosten")]
    public async Task Pages_render(string path, string heading)
    {
        await using var server = new TestServer();
        var html = await server.CreateClient().GetStringAsync(path);
        Assert.Contains(heading, html);
    }

    [Fact]
    public async Task Unknown_page_is_not_found()
    {
        await using var server = new TestServer();
        var response = await server.CreateClient().GetAsync("/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Seite nicht gefunden", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/manifest.webmanifest")]
    [InlineData("/service-worker.js")]
    [InlineData("/offline.html")]
    [InlineData("/icons/icon-192.png")]
    [InlineData("/icons/icon-512.png")]
    [InlineData("/icons/maskable-512.png")]
    [InlineData("/icons/badge-96.png")]
    public async Task Pwa_assets_are_served(string path)
    {
        await using var server = new TestServer();
        var response = await server.CreateClient().GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
