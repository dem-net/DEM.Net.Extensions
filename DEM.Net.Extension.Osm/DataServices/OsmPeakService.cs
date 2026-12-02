using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DEM.Net.Core;
using DEM.Net.Core.Panorama;
using DEM.Net.Extension.Osm.PMTiles;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;

namespace DEM.Net.Extension.Osm;

/// <summary>A named summit from OpenStreetMap (natural=peak or natural=volcano).</summary>
public sealed record OsmPeak(string Name, double Latitude, double Longitude, float? Elevation, string Kind);

/// <summary>
/// Summits around a viewpoint, from the Protomaps basemap archive ("pois" layer, kind peak or volcano). Zoom 13
/// has every named summit, zoom 12 the main ones, zoom 11 the major ones: <see cref="DetailedRadius"/> is read at
/// zoom 13, then zoom 12 to <see cref="MainRadius"/>, zoom 11 beyond. Wide views shrink these radii to stay within
/// <see cref="MaxTiles"/>. Peaks are cached per tile.
/// </summary>
public class OsmPeakService(PMTilesReaderProvider readerProvider, TileMemoryCache cache, IOptions<OsmElevationOptions> options,
    ILogger<OsmPeakService> logger)
{
    public const int DetailedZoom = 13, MainZoom = 12, MajorZoom = 11;

    /// <summary>Distance within which every named summit is read, meters.</summary>
    public static double DetailedRadius { get; set; } = 40_000;

    /// <summary>Distance within which the main summits (zoom 12) are read, meters; only the major ones (zoom 11) beyond.</summary>
    public static double MainRadius { get; set; } = 100_000;

    /// <summary>Maximum tiles read for one view (safety net).</summary>
    public static int MaxTiles { get; set; } = 1500;

    private const string PoisLayer = "pois";
    private static readonly HashSet<string> PoisLayers = new(StringComparer.Ordinal) { PoisLayer };
    private static readonly HashSet<string> PeakKinds = new(StringComparer.Ordinal) { "peak", "volcano" };
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);
    private static readonly GeometryFactory WorldFactory = new();

    private readonly OsmElevationOptions _options = options.Value;

    /// <summary>A Protomaps archive is configured.</summary>
    public bool IsAvailable => _options.DataServiceType == OsmDataServiceType.PMTiles && !string.IsNullOrWhiteSpace(_options.PMTilesFilePath);

    /// <summary>
    /// Named summits in the view sector, out to <paramref name="maxDistance"/> (and a little beyond: callers filter
    /// by distance and frame). Empty when no archive is configured.
    /// </summary>
    /// <param name="maxDistance">Meters</param>
    public IReadOnlyList<OsmPeak> GetPeaks(double latitude, double longitude, double azimuth, double fov, double maxDistance,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return [];

        var reader = readerProvider.Reader;
        int z13 = Math.Min(reader.Header.MaxZoom, DetailedZoom);
        int z12 = Math.Min(z13, MainZoom), z11 = Math.Min(z12, MajorZoom);

        var view = new PanoramaRequest { Latitude = latitude, Longitude = longitude, Azimuth = azimuth, Fov = Math.Clamp(fov, PanoramaRequest.MinFov, PanoramaRequest.MaxFov) };
        // every named summit near the viewpoint, fewer and fewer further away: wide views get smaller bands
        double scale = 1;
        HashSet<TileKey> tiles;
        while (true)
        {
            var bands = new List<(int zoom, double end)> { (z13, DetailedRadius * scale), (z12, MainRadius * scale), (z11, maxDistance) };
            tiles = Tiles(view, bands, maxDistance);
            if (tiles.Count <= MaxTiles || DetailedRadius * scale < 2000) break;
            scale /= 1.5;
        }
        if (tiles.Count > MaxTiles)
            throw new InvalidOperationException($"Peaks: {tiles.Count} tiles needed (maximum {MaxTiles}).");
        logger.LogDebug("Peaks: {Count} tiles, every named summit within {Radius:F0} m", tiles.Count, DetailedRadius * scale);

        var peaks = new ConcurrentBag<OsmPeak>();
        // local file reads and vector tile decoding: CPU work, every core
        Parallel.ForEach(tiles, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, key =>
        {
            foreach (var peak in GetTilePeaks(reader, key))
                peaks.Add(peak);
        });

        // the same summit can come from both zooms
        return [.. peaks
            .GroupBy(p => (p.Name, Math.Round(p.Latitude, 4), Math.Round(p.Longitude, 4)))
            .Select(g => g.First())];
    }

    /// <summary>Tiles of consecutive distance bands, one zoom each, up to <paramref name="maxDistance"/>.</summary>
    internal static HashSet<TileKey> Tiles(PanoramaRequest view, List<(int zoom, double end)> bands, double maxDistance)
    {
        var distances = new List<double>();
        var zooms = new List<int>();
        double start = 1;
        foreach (var (zoom, end) in bands)
        {
            double e = Math.Min(end, maxDistance);
            if (e <= start) continue;
            distances.AddRange([start, e]);
            zooms.AddRange([zoom, zoom]);
            start = e + 1;
        }
        return PanoramaTileEnumerator.Tiles(view, [.. distances], [.. zooms], 256);
    }

    private IReadOnlyList<OsmPeak> GetTilePeaks(PMTilesReader reader, TileKey key)
    {
        string cacheKey = $"osm-peaks:{reader.FilePath}:{key}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<OsmPeak>? cached) && cached != null)
            return cached;

        var peaks = ReadTilePeaks(reader.GetTile(key.Z, key.X, key.Y), key);
        cache.Set(cacheKey, peaks, TileMemoryCache.SmallEntrySize + 96L * peaks.Count, CacheDuration);
        return peaks;
    }

    /// <summary>Named summits of a Protomaps tile, only those inside the tile (tile buffers repeat them).</summary>
    internal static List<OsmPeak> ReadTilePeaks(byte[]? data, TileKey key)
    {
        var peaks = new List<OsmPeak>();
        if (data == null) return peaks;

        double worldSize = MvtDecoder.WorldUnitsPerTile * (1L << key.Z);
        double x0 = key.X * MvtDecoder.WorldUnitsPerTile, y0 = key.Y * MvtDecoder.WorldUnitsPerTile;

        foreach (var layer in MvtDecoder.Decode(data, PoisLayers))
        {
            foreach (var feature in layer.Features)
            {
                if (feature.Type != MvtGeometryType.Point) continue;
                var p = layer.GetProperties(feature);
                if (ProtomapsSchema.Kind(p) is not string kind || !PeakKinds.Contains(kind)) continue;
                string? name = ProtomapsSchema.Str(p, "name");
                if (name == null) continue;

                if (MvtDecoder.ToGeometry(feature, key.X, key.Y, layer.Extent, WorldFactory) is not Point point) continue;
                if (point.X < x0 || point.X >= x0 + MvtDecoder.WorldUnitsPerTile || point.Y < y0 || point.Y >= y0 + MvtDecoder.WorldUnitsPerTile) continue;

                var (lon, lat) = TileMath.WorldToLonLat(point.X, point.Y, worldSize);
                peaks.Add(new OsmPeak(name, lat, lon, Elevation(p), kind));
            }
        }
        return peaks;
    }

    private static float? Elevation(IReadOnlyDictionary<string, object> p)
    {
        foreach (var key in new[] { "elevation", "ele", "pmap:elevation" })
        {
            if (!p.TryGetValue(key, out var v) || v == null) continue;
            double e = v switch
            {
                double d => d,
                long l => l,
                ulong u => u,
                bool => double.NaN,
                // OSM ele tags are free text: "4807", "4807 m"
                _ => double.TryParse(new string(Convert.ToString(v, CultureInfo.InvariantCulture)!.TakeWhile(c => char.IsDigit(c) || c is '.' or '-').ToArray()),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : double.NaN,
            };
            if (double.IsFinite(e) && e > -500 && e < 9000) return (float)e;
        }
        return null;
    }
}
