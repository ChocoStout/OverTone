using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OverTone;
using OverTone.Api;
using OverTone.Processing;
using OverTone.Theming;

// OverTone over HTTP: palettes and WCAG-aware themes for an image, from any language. Images come from
// ?url= (GET) or the request body (POST). Extraction is CPU-bound, so it runs behind a concurrency gate
// and results are cached by URL / image content — an album cover asked for every few seconds costs one
// extraction.
var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ApiOptions>(builder.Configuration.GetSection("OverTone"));
// The parameterless constructor wires every built-in extractor (DI would pick the IEnumerable overload
// and hand it an empty list).
builder.Services.AddSingleton(_ => new PaletteGenerator());
builder.Services.AddSingleton<ImageSource>();
builder.Services.AddSingleton<ExtractionGate>();
builder.Services.AddSingleton<Handler>();
builder.Services.AddSingleton<IMemoryCache>(sp =>
    new MemoryCache(new MemoryCacheOptions { SizeLimit = Math.Max(1, sp.GetRequiredService<IOptions<ApiOptions>>().Value.CacheEntries) }));
builder.Services.AddHttpClient(ImageSource.ClientName, c => c.DefaultRequestHeaders.UserAgent.ParseAdd("OverTone.Api"))
    .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
    {
        // Private networks are refused on the address actually dialled (redirects and DNS rebinding included).
        ConnectCallback = sp.GetRequiredService<IOptions<ApiOptions>>().Value.AllowPrivateNetworks ? null : NetworkGuard.ConnectPublicOnlyAsync,
        // ImageSource follows redirects itself, so every hop passes the scheme and host-allow-list checks.
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    });
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull);
builder.Services.AddProblemDetails();

var app = builder.Build();
var options = app.Services.GetRequiredService<IOptions<ApiOptions>>().Value;

if (string.IsNullOrEmpty(options.ApiKey))
    app.Logger.LogWarning("OverTone:ApiKey is not set — anyone who can reach this service can use it.");

// Optional shared key. /health stays open for container health checks.
app.Use(async (ctx, next) =>
{
    if (!string.IsNullOrEmpty(options.ApiKey) && !ctx.Request.Path.StartsWithSegments("/health"))
    {
        var sent = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Api-Key"].ToString());
        if (!CryptographicOperations.FixedTimeEquals(sent, Encoding.UTF8.GetBytes(options.ApiKey)))
        {
            await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Missing or wrong X-Api-Key header.").ExecuteAsync(ctx);
            return;
        }
    }
    await next(ctx);
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", version = typeof(PaletteGenerator).Assembly.GetName().Version?.ToString(3) }));

// /colors — the palette. mode: main (default; region-aware, ordered by coverage), salient (vivid,
// "nameable" colors first), dominant, diverse. count: 1–16, default 6.
app.MapGet("/colors", (string? url, int? count, string? mode, ImageSource images, Handler h, CancellationToken ct) =>
    h.Run(() => Required(url), u => images.DownloadAsync(u!, ct), $"colors|{count}|{mode}", bytes => h.ColorsAsync(bytes, count, mode, ct), ct));
app.MapPost("/colors", (HttpRequest req, int? count, string? mode, ImageSource images, Handler h, CancellationToken ct) =>
    h.Run(() => null, _ => images.ReadBodyAsync(req, ct), $"colors|{count}|{mode}", bytes => h.ColorsAsync(bytes, count, mode, ct), ct));

// /theme — a WCAG-aware scheme seeded from the image. mode: both (default), light, dark.
// harmony: analogous (default), complementary, triadic, splitcomplementary. format: json (default) or css.
app.MapGet("/theme", (string? url, string? mode, string? harmony, string? format, ImageSource images, Handler h, CancellationToken ct) =>
    h.Run(() => Required(url), u => images.DownloadAsync(u!, ct), $"theme|{mode}|{harmony}|{format}", bytes => h.ThemeAsync(bytes, mode, harmony, format, ct), ct));
app.MapPost("/theme", (HttpRequest req, string? mode, string? harmony, string? format, ImageSource images, Handler h, CancellationToken ct) =>
    h.Run(() => null, _ => images.ReadBodyAsync(req, ct), $"theme|{mode}|{harmony}|{format}", bytes => h.ThemeAsync(bytes, mode, harmony, format, ct), ct));

app.Run();

static string Required(string? url) =>
    string.IsNullOrWhiteSpace(url) ? throw new ImageRequestException(StatusCodes.Status400BadRequest, "Pass ?url= (or POST the image).") : url;

/// <summary>The program entry point; public so integration tests can host it.</summary>
public partial class Program;

/// <summary>Limits how many extractions run at once; the rest wait their turn.</summary>
public sealed class ExtractionGate(IOptions<ApiOptions> options)
{
    private readonly SemaphoreSlim _slots = new(Slots(options.Value), Slots(options.Value));

    /// <summary>Worker threads each extraction may use, so the gate's total stays near the processor count.</summary>
    public int Parallelism { get; } = Math.Max(1, Environment.ProcessorCount / Slots(options.Value));

    private static int Slots(ApiOptions o) => o.MaxConcurrentExtractions > 0 ? o.MaxConcurrentExtractions : Environment.ProcessorCount;

    /// <summary>Runs <paramref name="work"/> once a slot is free.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        try { return await work(); }
        finally { _slots.Release(); }
    }
}

/// <summary>Shared request flow: load the image, consult the cache, extract, map errors to problems.</summary>
public sealed class Handler(PaletteGenerator generator, ExtractionGate gate, IMemoryCache cache, IOptions<ApiOptions> options)
{
    private readonly bool _caching = options.Value.CacheEntries > 0;

    /// <summary>Runs one request. <paramref name="url"/> returns the URL for GET (null for an upload);
    /// the cache key is the URL, or the image's SHA-256 for uploads.</summary>
    public async Task<IResult> Run(Func<string?> url, Func<string?, Task<byte[]>> load, string op, Func<byte[], Task<IResult>> work, CancellationToken ct)
    {
        try
        {
            var u = url();
            byte[]? bytes = null;
            if (u is null) bytes = await load(null);
            var key = $"{op}|{u ?? Convert.ToHexString(SHA256.HashData(bytes!))}";
            if (_caching && cache.TryGetValue(key, out IResult? hit) && hit is not null) return hit;

            bytes ??= await load(u);
            var result = await work(bytes);
            if (_caching)
                cache.Set(key, result, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromHours(12) });
            return result;
        }
        catch (ImageRequestException e)
        {
            return Results.Problem(statusCode: e.Status, title: e.Message);
        }
        catch (UnsupportedImageFormatException e)
        {
            return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, title: e.Message);
        }
        catch (ArgumentException e)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: e.Message);
        }
    }

    /// <summary>Extracts the palette.</summary>
    public Task<IResult> ColorsAsync(byte[] bytes, int? count, string? mode, CancellationToken ct)
    {
        var n = count ?? 6;
        if (n is < 1 or > 16) throw new ArgumentException("count must be between 1 and 16.");
        PaletteSelectionMode? selection = (mode ?? "main").ToLowerInvariant() switch
        {
            "main" => null,
            "salient" => PaletteSelectionMode.Salient,
            "dominant" => PaletteSelectionMode.Dominant,
            "diverse" => PaletteSelectionMode.Diverse,
            _ => throw new ArgumentException("mode must be main, salient, dominant or diverse."),
        };
        return gate.RunAsync(async () =>
        {
            List<ColorPalette> colors;
            if (selection is { } s)
            {
                colors = await generator.ExtractColorPaletteAsync(bytes, n, selection: s, maxDegreeOfParallelism: gate.Parallelism, cancellationToken: ct);
                // The selection modes report their candidates' cluster sizes, and the candidates they
                // dropped took part of the image with them, so those counts aren't image coverage.
                // Recount every pixel against the chosen colors (the same step GetColorsAsync ends with)
                // so share means the same thing in every mode. Counts are rewritten in place; the
                // mode's own order is kept.
                PaletteQuality.AssignCoverage(bytes, colors, gate.Parallelism, ct);
            }
            else
            {
                colors = await generator.GetColorsAsync(bytes, n, gate.Parallelism, ct);
            }
            return Results.Ok(Mapping.ToResponse(colors));
        }, ct);
    }

    /// <summary>Builds the theme.</summary>
    public Task<IResult> ThemeAsync(byte[] bytes, string? mode, string? harmony, string? format, CancellationToken ct)
    {
        var which = (mode ?? "both").ToLowerInvariant();
        if (which is not ("both" or "light" or "dark")) throw new ArgumentException("mode must be both, light or dark.");
        var css = (format ?? "json").ToLowerInvariant() switch
        {
            "json" => false,
            "css" => true,
            _ => throw new ArgumentException("format must be json or css."),
        };
        var opts = new SchemeOptions
        {
            Harmony = Enum.TryParse<Harmony>(harmony ?? nameof(Harmony.Analogous), ignoreCase: true, out var hm)
                ? hm : throw new ArgumentException("harmony must be analogous, complementary, triadic or splitcomplementary."),
        };
        return gate.RunAsync(async () =>
        {
            var pair = await generator.GetThemePairAsync(bytes, opts, maxDegreeOfParallelism: gate.Parallelism, cancellationToken: ct);
            if (css)
                return Results.Text(which switch { "light" => pair.Light.AsCss(), "dark" => pair.Dark.AsCss(), _ => pair.AsCss() }, "text/css");
            return Results.Ok(new ThemeResponse(
                which == "dark" ? null : Mapping.ToDto(pair.Light),
                which == "light" ? null : Mapping.ToDto(pair.Dark)));
        }, ct);
    }
}
