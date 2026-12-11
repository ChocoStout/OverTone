using OverTone.Processing;
using OverTone.Theming;

namespace OverTone.Api;

/// <summary>One extracted color.</summary>
/// <param name="Hex">#RRGGBB.</param>
/// <param name="Rgb">Channels, 0–255.</param>
/// <param name="Hsl">Hue in degrees, saturation and lightness 0–1.</param>
/// <param name="Name">The nearest named color.</param>
/// <param name="Share">The fraction of the image's visible pixels closest to this color, 0–1 (the colors'
/// shares add up to 1). Measured the same way in every mode.</param>
public sealed record ColorDto(string Hex, RgbDto Rgb, HslDto Hsl, string Name, double Share);

/// <summary>Red, green and blue, 0–255.</summary>
public sealed record RgbDto(byte R, byte G, byte B);

/// <summary>Hue in degrees; saturation and lightness 0–1.</summary>
public sealed record HslDto(double H, double S, double L);

/// <summary>A stop of the hue-ordered spectrum; <paramref name="Weight"/> is its share of the whole image, 0–1.
/// Near-neutral colors have no stop, so the weights add up to less than 1 on images with greys.</summary>
public sealed record SpectrumStopDto(string Hex, double Weight);

/// <summary>Response of <c>/colors</c>.</summary>
/// <param name="Colors">The palette, in the order the selection mode ranks them.</param>
/// <param name="Spectrum">The image's distinct hues as an area-weighted, hue-ordered gradient ramp
/// (<see cref="SpectrumBuilder"/>); empty when the image is near-neutral.</param>
public sealed record ColorsResponse(IReadOnlyList<ColorDto> Colors, IReadOnlyList<SpectrumStopDto> Spectrum);

/// <summary>A theme role: the color itself and the WCAG-checked color to put on top of it.</summary>
public sealed record RoleDto(string Color, string On, IReadOnlyList<ShadeDto>? Ramp);

/// <summary>A tonal ramp step.</summary>
public sealed record ShadeDto(int Step, string Color);

/// <summary>A light or dark scheme, keyed by camelCase role name (primary, onPrimary lives in <c>on</c>).</summary>
public sealed record SchemeDto(string Mode, IReadOnlyDictionary<string, RoleDto> Roles);

/// <summary>Response of <c>/theme</c>: one or both schemes, depending on <c>?mode=</c>.</summary>
public sealed record ThemeResponse(SchemeDto? Light, SchemeDto? Dark);

internal static class Mapping
{
    public static ColorsResponse ToResponse(IReadOnlyList<ColorPalette> colors)
    {
        var total = Math.Max(1L, colors.Sum(c => (long)c.PixelCount));
        var list = colors.Select(c =>
        {
            var (h, s, l) = c.ToHsl();
            return new ColorDto(c.AsHex, new RgbDto(c.R, c.G, c.B), new HslDto(Math.Round(h, 1), Math.Round(s, 3), Math.Round(l, 3)),
                ColorNaming.NearestName(c.R, c.G, c.B), Math.Round(c.PixelCount / (double)total, 4));
        }).ToList();

        // Same denominator as the colors: the whole image, not just what the spectrum kept.
        var spectrum = SpectrumBuilder.Build(colors)
            .Select(s => new SpectrumStopDto(s.AsHex, Math.Round(s.Weight / (double)total, 4))).ToList();
        return new ColorsResponse(list, spectrum);
    }

    public static SchemeDto ToDto(ColorScheme scheme) => new(
        scheme.Mode == ThemeMode.Dark ? "dark" : "light",
        scheme.Roles.ToDictionary(
            r => char.ToLowerInvariant(r.Key.ToString()[0]) + r.Key.ToString()[1..],
            r => new RoleDto(r.Value.Color.Hex, r.Value.On.Hex, r.Value.Ramp?.Select(s => new ShadeDto(s.Step, s.Color.Hex)).ToList())));
}
