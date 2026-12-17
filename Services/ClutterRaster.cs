using System.Text.Json;
using MaxRev.Gdal.Core;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using OSGeo.GDAL;
using OSGeo.OSR;
using SkiaSharp;

namespace SignalTracker.Services;

internal static class ClutterRaster
{
    private static readonly Lazy<bool> Initialized = new(() =>
    {
        GdalBase.ConfigureAll();
        if (Gdal.GetDriverByName("NWT_GRC") == null || Gdal.GetDriverByName("COG") == null)
            throw new InvalidDataException("GDAL must include the Northwood classified grid and COG drivers.");
        return true;
    });

    internal static object Import(string source, string target)
    {
        using var raster = Open(source);
        if (raster.GetDriver().ShortName != "NWT_GRC" || raster.RasterCount != 1 ||
            (long)raster.RasterXSize * raster.RasterYSize > 250_000_000)
            throw new InvalidDataException("Expected a single classified Northwood grid within the pixel limit.");
        using var band = raster.GetRasterBand(1);
        using var colors = band.GetColorTable();
        if (colors == null) throw new InvalidDataException("The clutter grid has no class palette.");
        var palette = new Dictionary<int, int[]>();
        for (var i = 0; i < colors.GetCount(); i++)
        {
            using var color = colors.GetColorEntry(i);
            if (color != null) palette[i] = [color.c1, color.c2, color.c3, color.c4];
        }
        band.GetNoDataValue(out var noData, out var hasNoData);
        if (hasNoData != 0 && noData is >= 0 and <= int.MaxValue && palette.TryGetValue((int)noData, out var transparent))
            transparent[3] = 0;
        var categories = band.GetCategoryNames() ?? [];
        using var sourceCrs = new SpatialReference(raster.GetProjectionRef());
        sourceCrs.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        using var wgs84 = Crs(4326);
        using var conversion = new CoordinateTransformation(sourceCrs, wgs84);
        var transform = new double[6];
        raster.GetGeoTransform(transform);
        var extent = new Envelope();
        // Densify the edges before projecting the footprint into longitude/latitude.
        for (var i = 0; i <= 42; i++)
        {
            var x = raster.RasterXSize * i / 42d;
            var y = raster.RasterYSize * i / 42d;
            Include(x, 0);
            Include(x, raster.RasterYSize);
            Include(0, y);
            Include(raster.RasterXSize, y);
        }
        if (extent.MinX < -180 || extent.MaxX > 180 || extent.MinY < -90 || extent.MaxY > 90)
            throw new InvalidDataException("Clutter grid coverage is outside the supported geographic bounds.");
        var resolution = sourceCrs.IsProjected() != 0
            ? Math.Max(Math.Sqrt(transform[1] * transform[1] + transform[4] * transform[4]),
                Math.Sqrt(transform[2] * transform[2] + transform[5] * transform[5])) * sourceCrs.GetLinearUnits()
            : Math.Max(extent.Height / raster.RasterYSize,
                extent.Width / raster.RasterXSize * Math.Cos((extent.MinY + extent.MaxY) * Math.PI / 360)) * 111_320;
        if (!double.IsFinite(resolution) || resolution <= 0)
            throw new InvalidDataException("Invalid clutter resolution.");
        using var driver = Gdal.GetDriverByName("COG");
        using (var result = driver.CreateCopy(target, raster, 0, ["COMPRESS=DEFLATE", "OVERVIEW_RESAMPLING=NEAREST"], null, null))
            if (result == null) throw new InvalidDataException("GDAL could not write the optimized clutter grid.");
        return new
        {
            bounds = new[] { extent.MinX, extent.MinY, extent.MaxX, extent.MaxY },
            crs = sourceCrs.GetAuthorityCode(null) is { } code ? $"{sourceCrs.GetAuthorityName(null)}:{code}" : raster.GetProjectionRef(),
            resolutionM = resolution, noData = hasNoData != 0 && double.IsFinite(noData) ? (double?)noData : null,
            palette, categories
        };

        void Include(double column, double row)
        {
            var point = new double[3];
            conversion.TransformPoint(point, transform[0] + column * transform[1] + row * transform[2],
                transform[3] + column * transform[4] + row * transform[5], 0);
            if (!double.IsFinite(point[0]) || !double.IsFinite(point[1]))
                throw new InvalidDataException("Clutter grid coordinates could not be transformed.");
            extent.ExpandToInclude(point[0], point[1]);
        }
    }

    internal static byte[] Render(JsonElement manifest, CancellationToken cancellationToken)
    {
        var bounds = manifest.GetProperty("bounds").Deserialize<double[]>()!;
        var extent = new Envelope(bounds[0], bounds[2], bounds[1], bounds[3]);
        var scale = 1024 / Math.Max(extent.Width, extent.Height);
        var preview = manifest.GetProperty("preview").GetBoolean();
        var grid = new Grid(extent, preview ? Math.Max(1, (int)Math.Round(extent.Width * scale)) : 256,
            preview ? Math.Max(1, (int)Math.Round(extent.Height * scale)) : 256, 3857);
        var selected = manifest.TryGetProperty("classes", out var filter) && filter.ValueKind == JsonValueKind.Array
            ? filter.Deserialize<HashSet<string>>()! : [];
        var remaining = Mask(manifest, grid, cancellationToken);
        var pixels = new SKColor[remaining.Length];
        Composite(manifest, grid, remaining, cancellationToken, (index, name, color) =>
        {
            if (selected.Count == 0 || selected.Contains(name))
                pixels[index] = new SKColor((byte)color[0], (byte)color[1], (byte)color[2], (byte)color[3]);
        });
        using var bitmap = new SKBitmap(grid.Width, grid.Height);
        bitmap.Pixels = pixels;
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    internal static object Statistics(JsonElement manifest, CancellationToken cancellationToken)
    {
        var extent = new Envelope();
        foreach (var area in ProjectAreas(manifest, 6933)) extent.ExpandToInclude(area.EnvelopeInternal);
        if (extent.IsNull || extent.Width <= 0 || extent.Height <= 0)
            throw new InvalidDataException("Project coverage has no usable raster extent.");
        var resolution = manifest.GetProperty("layers").EnumerateArray()
            .Select(layer => layer.GetProperty("resolutionM").GetDouble()).DefaultIfEmpty(5).Min();
        resolution = Math.Max(resolution, Math.Max(Math.Sqrt(extent.Area / 2_000_000),
            Math.Max(extent.Width, extent.Height) / 4096));
        var grid = new Grid(extent, Math.Max(1, (int)Math.Ceiling(extent.Width / resolution)),
            Math.Max(1, (int)Math.Ceiling(extent.Height / resolution)), 6933);
        var remaining = Mask(manifest, grid, cancellationToken);
        var projectCount = remaining.Count(pixel => pixel);
        var classes = new Dictionary<string, (int Count, int[] Color)>();
        Composite(manifest, grid, remaining, cancellationToken, (_, name, color) =>
        {
            classes.TryGetValue(name, out var entry);
            classes[name] = (entry.Count + 1, entry.Color ?? color);
        });
        var pixelArea = grid.Dx * grid.Dy;
        return new
        {
            projectAreaM2 = projectCount * pixelArea,
            classifiedAreaM2 = classes.Values.Sum(entry => entry.Count) * pixelArea,
            analysisResolutionM = Math.Max(grid.Dx, grid.Dy),
            classes = classes.OrderByDescending(entry => entry.Value.Count).ThenBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => new { name = entry.Key, color = entry.Value.Color, areaM2 = entry.Value.Count * pixelArea }).ToArray()
        };
    }

    private static void Composite(JsonElement manifest, Grid grid, bool[] remaining,
        CancellationToken cancellationToken, Action<int, string, int[]> visit)
    {
        foreach (var layer in manifest.GetProperty("layers").EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!remaining.Contains(true)) break;
            using var source = Open(layer.GetProperty("path").GetString()!);
            var bounds = grid.Bounds;
            var arguments = FormattableString.Invariant($"-of MEM -ot Int32 -dstnodata -1 -r near -t_srs EPSG:{grid.Srid} -te {bounds.MinX:R} {bounds.MinY:R} {bounds.MaxX:R} {bounds.MaxY:R} -ts {grid.Width} {grid.Height}");
            using var options = new GDALWarpAppOptions(arguments.Split(' '));
            using var warped = Gdal.Warp("", [source], options, null, null)
                ?? throw new InvalidDataException("GDAL could not reproject the clutter raster.");
            using var band = warped.GetRasterBand(1);
            var values = new int[remaining.Length];
            Check(band.ReadRaster(0, 0, grid.Width, grid.Height, values, grid.Width, grid.Height, 0, 0));
            var palette = layer.GetProperty("palette").Deserialize<Dictionary<int, int[]>>()!;
            var categories = layer.TryGetProperty("categories", out var categoryJson)
                ? categoryJson.Deserialize<string?[]>() ?? [] : [];
            var classes = palette.Where(entry => entry.Value[3] != 0).ToDictionary(entry => entry.Key, entry =>
                (Name: entry.Key < categories.Length && !string.IsNullOrEmpty(categories[entry.Key])
                    ? categories[entry.Key]! : $"Class {entry.Key}", Color: entry.Value));
            for (var index = 0; index < values.Length; index++)
            {
                if ((index & 16383) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!remaining[index] || !classes.TryGetValue(values[index], out var category)) continue;
                remaining[index] = false;
                visit(index, category.Name, category.Color);
            }
        }
    }

    private static bool[] Mask(JsonElement manifest, Grid grid, CancellationToken cancellationToken)
    {
        var mask = new bool[grid.Width * grid.Height];
        var areas = ProjectAreas(manifest, grid.Srid);
        if (areas.Length == 0)
        {
            Array.Fill(mask, true);
            return mask;
        }
        var prepared = areas.Select(PreparedGeometryFactory.Prepare).ToArray();
        var factory = new GeometryFactory();
        for (var y = 0; y < grid.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < grid.Width; x++)
            {
                var point = factory.CreatePoint(new Coordinate(grid.Bounds.MinX + (x + 0.5) * grid.Dx,
                    grid.Bounds.MaxY - (y + 0.5) * grid.Dy));
                foreach (var polygon in prepared)
                {
                    if (!polygon.Covers(point)) continue;
                    mask[y * grid.Width + x] = true;
                    break;
                }
            }
        }
        return mask;
    }

    private static Polygon[] ProjectAreas(JsonElement manifest, int srid)
    {
        _ = Initialized.Value;
        using var from = Crs(4326);
        using var to = Crs(srid);
        using var conversion = new CoordinateTransformation(from, to);
        var factory = new GeometryFactory();
        return manifest.GetProperty("areas").EnumerateArray().Select(area =>
        {
            var rings = area.GetProperty("coordinates").EnumerateArray().Select(ring =>
                factory.CreateLinearRing(ring.EnumerateArray().Select(coordinate =>
                {
                    var converted = new double[3];
                    conversion.TransformPoint(converted, coordinate[0].GetDouble(), coordinate[1].GetDouble(), 0);
                    return new Coordinate(converted[0], converted[1]);
                }).ToArray())).ToArray();
            return factory.CreatePolygon(rings[0], rings.Skip(1).ToArray());
        }).ToArray();
    }

    private static Dataset Open(string path)
    {
        _ = Initialized.Value;
        return Gdal.Open(path, Access.GA_ReadOnly) ?? throw new InvalidDataException("GDAL could not open the clutter raster.");
    }

    private static SpatialReference Crs(int srid)
    {
        var projection = new SpatialReference("");
        projection.ImportFromEPSG(srid);
        projection.SetAxisMappingStrategy(AxisMappingStrategy.OAMS_TRADITIONAL_GIS_ORDER);
        return projection;
    }

    private static void Check(CPLErr result)
    {
        if (result != CPLErr.CE_None) throw new InvalidDataException($"GDAL raster error: {Gdal.GetLastErrorMsg()}");
    }

    private sealed record Grid(Envelope Bounds, int Width, int Height, int Srid)
    {
        public double Dx => Bounds.Width / Width;
        public double Dy => Bounds.Height / Height;
    }
}
