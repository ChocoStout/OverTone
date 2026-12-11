using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OverTone.Tests;
using Xunit;

namespace OverTone.Api.Tests;

public class ApiTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    // Three wide bands of clearly different colors: red, green, blue.
    private static readonly byte[] Stripes = SyntheticImage.VerticalStripes(90, 30,
        ((220, 40, 40), 1), ((40, 180, 60), 1), ((40, 70, 220), 1));

    private static ByteArrayContent Image(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/bmp");
        return content;
    }

    private HttpClient With(params (string Key, string Value)[] settings) =>
        factory.WithWebHostBuilder(b =>
        {
            foreach (var (k, v) in settings) b.UseSetting(k, v);
        }).CreateClient();

    [Fact]
    public async Task Health_answers_ok()
    {
        var res = await factory.CreateClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Fact]
    public async Task Colors_from_an_upload_returns_the_palette_and_spectrum()
    {
        var res = await factory.CreateClient().PostAsync("/colors?count=3", Image(Stripes));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var body = await res.Content.ReadFromJsonAsync<ColorsResponse>();
        Assert.NotNull(body);
        Assert.Equal(3, body.Colors.Count);
        Assert.All(body.Colors, c => Assert.Matches("^#[0-9A-F]{6}$", c.Hex));
        Assert.InRange(body.Colors.Sum(c => c.Share), 0.99, 1.01);
        Assert.Contains(body.Colors, c => c.Rgb.R > 150 && c.Rgb.G < 100);   // the red band
        Assert.Contains(body.Colors, c => c.Rgb.B > 150 && c.Rgb.R < 100);   // the blue band
        Assert.NotEmpty(body.Spectrum);
    }

    [Theory]
    [InlineData("salient")]
    [InlineData("dominant")]
    [InlineData("diverse")]
    public async Task Colors_accepts_every_selection_mode(string mode)
    {
        var res = await factory.CreateClient().PostAsync($"/colors?count=3&mode={mode}", Image(Stripes));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("salient")]
    [InlineData("dominant")]
    [InlineData("diverse")]
    public async Task Share_is_a_fraction_of_the_whole_image_in_every_mode(string mode)
    {
        // Blue covers half the picture, red and green a quarter each.
        var image = SyntheticImage.VerticalStripes(120, 30, ((220, 40, 40), 1), ((40, 180, 60), 1), ((40, 70, 220), 2));
        var body = await (await factory.CreateClient().PostAsync($"/colors?count=3&mode={mode}", Image(image)))
            .Content.ReadFromJsonAsync<ColorsResponse>();

        Assert.NotNull(body);
        Assert.InRange(body.Colors.Sum(c => c.Share), 0.99, 1.01);
        var blue = Assert.Single(body.Colors, c => c.Rgb.B > 150 && c.Rgb.R < 100);
        Assert.InRange(blue.Share, 0.45, 0.55);
    }

    [Fact]
    public async Task Spectrum_weights_are_fractions_of_the_whole_image()
    {
        // Half red, half grey: grey has no spectrum stop, so red's weight is about half, not all.
        var image = SyntheticImage.VerticalStripes(80, 30, ((220, 40, 40), 1), ((128, 128, 128), 1));
        var body = await (await factory.CreateClient().PostAsync("/colors?count=2", Image(image)))
            .Content.ReadFromJsonAsync<ColorsResponse>();

        Assert.NotNull(body);
        var red = Assert.Single(body.Spectrum);
        Assert.InRange(red.Weight, 0.4, 0.6);
    }

    [Fact]
    public async Task Results_are_cached_by_default()
    {
        var app = factory.WithWebHostBuilder(_ => { });
        await app.CreateClient().PostAsync("/colors", Image(Stripes));
        Assert.Equal(1, ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Count);
    }

    [Fact]
    public async Task Cache_entries_zero_disables_the_cache()
    {
        var app = factory.WithWebHostBuilder(b => b.UseSetting("OverTone:CacheEntries", "0"));
        var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/colors", Image(Stripes))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/colors", Image(Stripes))).StatusCode);
        Assert.Equal(0, ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Count);
    }

    [Theory]
    [InlineData("/to-allowed", HttpStatusCode.OK)]            // 127.0.0.1 → 127.0.0.1: allowed host, follows
    [InlineData("/to-other-host", HttpStatusCode.BadRequest)] // 127.0.0.1 → localhost: not on the allow list
    [InlineData("/loop", HttpStatusCode.BadGateway)]          // redirects forever: gives up after three hops
    public async Task Redirects_are_checked_against_the_allow_list(string path, HttpStatusCode expected)
    {
        using var server = new TinyServer(p => p switch
        {
            "/image" => (200, null, Stripes),
            "/to-allowed" => (302, "/image", []),
            "/to-other-host" => (302, $"http://localhost:{ServerPort}/image", []),
            "/loop" => (302, "/loop", []),
            _ => (404, null, []),
        });
        ServerPort = server.Port;

        // Private networks are allowed here only so the test can use a local server; the host
        // allow list is what's under test.
        var client = With(("OverTone:AllowPrivateNetworks", "true"), ("OverTone:AllowedImageHosts:0", "127.0.0.1"));
        var res = await client.GetAsync("/colors?url=" + Uri.EscapeDataString($"http://127.0.0.1:{server.Port}{path}"));
        Assert.Equal(expected, res.StatusCode);
    }

    private static int ServerPort;

    [Fact]
    public async Task Theme_returns_light_and_dark_schemes_with_on_colors()
    {
        var res = await factory.CreateClient().PostAsync("/theme", Image(Stripes));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        foreach (var mode in new[] { "light", "dark" })
        {
            var roles = doc.RootElement.GetProperty(mode).GetProperty("roles");
            Assert.Matches("^#[0-9A-F]{6}$", roles.GetProperty("primary").GetProperty("color").GetString()!);
            Assert.Matches("^#[0-9A-F]{6}$", roles.GetProperty("background").GetProperty("on").GetString()!);
        }
    }

    [Fact]
    public async Task Theme_dark_only_omits_light()
    {
        var res = await factory.CreateClient().PostAsync("/theme?mode=dark", Image(Stripes));
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.TryGetProperty("light", out _));
        Assert.True(doc.RootElement.TryGetProperty("dark", out _));
    }

    [Fact]
    public async Task Theme_as_css_returns_custom_properties()
    {
        var res = await factory.CreateClient().PostAsync("/theme?mode=dark&format=css", Image(Stripes));
        Assert.Equal("text/css", res.Content.Headers.ContentType?.MediaType);
        Assert.Contains("--color-primary", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Not_an_image_is_415()
    {
        var res = await factory.CreateClient().PostAsync("/colors", Image("definitely not an image"u8.ToArray()));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, res.StatusCode);
    }

    [Theory]
    [InlineData("/colors?count=0")]
    [InlineData("/colors?mode=loudest")]
    [InlineData("/theme?harmony=chaotic")]
    [InlineData("/theme?format=xml")]
    public async Task Bad_parameters_are_400(string path)
    {
        var res = await factory.CreateClient().PostAsync(path, Image(Stripes));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Get_without_url_is_400()
    {
        var res = await factory.CreateClient().GetAsync("/colors");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Theory]
    [InlineData("http://127.0.0.1/cover.jpg")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[::1]/cover.jpg")]
    [InlineData("http://localhost/cover.jpg")]
    [InlineData("file:///etc/passwd")]
    public async Task Urls_to_local_or_private_places_are_refused(string url)
    {
        var res = await factory.CreateClient().GetAsync($"/colors?url={Uri.EscapeDataString(url)}");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Hosts_outside_the_allow_list_are_refused()
    {
        var client = With(("OverTone:AllowedImageHosts:0", "*.scdn.co"));
        var res = await client.GetAsync("/colors?url=" + Uri.EscapeDataString("https://example.com/a.jpg"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Oversized_uploads_are_413()
    {
        var client = With(("OverTone:MaxImageBytes", "1000"));
        var res = await client.PostAsync("/colors", Image(Stripes));   // ~8 KB
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
    }

    [Fact]
    public async Task Api_key_is_enforced_when_set_but_not_on_health()
    {
        var client = With(("OverTone:ApiKey", "s3cret-for-tests"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/colors", Image(Stripes))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);

        var req = new HttpRequestMessage(HttpMethod.Post, "/colors") { Content = Image(Stripes) };
        req.Headers.Add("X-Api-Key", "s3cret-for-tests");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(req)).StatusCode);
    }
}

public class NetworkGuardTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("151.101.1.1", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    public void Classifies_addresses(string address, bool isPublic) =>
        Assert.Equal(isPublic, NetworkGuard.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("i.scdn.co", "*.scdn.co", true)]
    [InlineData("scdn.co", "*.scdn.co", false)]
    [InlineData("evilscdn.co", "*.scdn.co", false)]
    [InlineData("I.SCDN.CO", "i.scdn.co", true)]
    public void Matches_host_patterns(string host, string pattern, bool expected) =>
        Assert.Equal(expected, ImageSource.HostMatches(host, pattern));
}
