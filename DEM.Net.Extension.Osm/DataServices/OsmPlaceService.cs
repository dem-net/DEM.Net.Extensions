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

/// <summary>A named place from OpenStreetMap (place=city or place=town).</summary>
public sealed record OsmPlace(string Name, double Latitude, double Longitude, string Kind, long? Population);

/// <summary>
/// Cities and towns around a viewpoint, from the Protomaps basemap archive ("places" layer, kind locality with
/// kind_detail city or town). Every town is in the tiles from zoom 8 (min_zoom), but lower zooms thin them out:
/// zoom 10 is read to <see cref="DetailedRadius"/>, zoom 9 to <see cref="MainRadius"/>, zoom 8 beyond. Wide views
/// shrink these radii to stay within <see cref="MaxTiles"/>. Places are cached per tile.
/// </summary>
public class OsmPlaceService(PMTilesReaderProvider readerProvider, TileMemoryCache cache, IOptions<OsmElevationOptions> options,
    ILogger<OsmPlaceService> logger)
{
    public const int DetailedZoom = 10, MainZoom = 9, MajorZoom = 8;

    /// <summary>Distance within which every city and town is read, meters.</summary>
    public static double DetailedRadius { get; set; } = 40_000;

    /// <summary>Distance within which zoom 9 is read, meters; zoom 8 beyond.</summary>
    public static double MainRadius { get; set; } = 100_000;

    /// <summary>Maximum tiles read for one view (safety net).</summary>
    public static int MaxTiles { get; set; } = 400;

    private const string PlacesLayer = "places";
    private static readonly HashSet<string> PlacesLayers = new(StringComparer.Ordinal) { PlacesLayer };
    private static readonly HashSet<string> PlaceKinds = new(StringComparer.Ordinal) { "city", "town" };
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);
    private static readonly GeometryFactory WorldFactory = new();

    private readonly OsmElevationOptions _options = options.Value;

    /// <summary>A Protomaps archive is configured.</summary>
    public bool IsAvailable => _options.DataServiceType == OsmDataServiceType.PMTiles && !string.IsNullOrWhiteSpace(_options.PMTilesFilePath);

    /// <summary>
    /// Cities and towns in the view sector, out to <paramref name="maxDistance"/> (and a little beyond: callers
    /// filter by distance and frame). Empty when no archive is configured.
    /// </summary>
    /// <param name="maxDistance">Meters</param>
    public IReadOnlyList<OsmPlace> GetPlaces(double latitude, double longitude, double azimuth, double fov, double maxDistance,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return [];

        var reader = readerProvider.Reader;
        int z10 = Math.Min(reader.Header.MaxZoom, DetailedZoom);
        int z9 = Math.Min(z10, MainZoom), z8 = Math.Min(z9, MajorZoom);

        var view = new PanoramaRequest { Latitude = latitude, Longitude = longitude, Azimuth = azimuth, Fov = Math.Clamp(fov, PanoramaRequest.MinFov, PanoramaRequest.MaxFov) };
        double scale = 1;
        HashSet<TileKey> tiles;
        while (true)
        {
            var bands = new List<(int zoom, double end)> { (z10, DetailedRadius * scale), (z9, MainRadius * scale), (z8, maxDistance) };
            tiles = OsmPeakService.Tiles(view, bands, maxDistance);
            if (tiles.Count <= MaxTiles || DetailedRadius * scale < 5000) break;
            scale /= 1.5;
        }
        if (tiles.Count > MaxTiles)
            throw new InvalidOperationException($"Places: {tiles.Count} tiles needed (maximum {MaxTiles}).");
        logger.LogDebug("Places: {Count} tiles, every town within {Radius:F0} m", tiles.Count, DetailedRadius * scale);

        var places = new ConcurrentBag<(OsmPlace place, int zoom)>();
        Parallel.ForEach(tiles, new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount }, key =>
        {
            foreach (var place in GetTilePlaces(reader, key))
                places.Add((place, key.Z));
        });
        return Distinct(places);
    }

    /// <summary>Distance under which two places of the same name are one, meters.</summary>
    private const double SamePlaceDistance = 3000;

    /// <summary>
    /// One entry per place: the same town comes from several zooms, at slightly different points (lower zooms move
    /// label points). The most detailed zoom wins.
    /// </summary>
    internal static List<OsmPlace> Distinct(IEnumerable<(OsmPlace place, int zoom)> places)
    {
        var kept = new List<OsmPlace>();
        foreach (var (place, _) in places.OrderByDescending(p => p.zoom).ThenBy(p => p.place.Name, StringComparer.Ordinal))
        {
            bool seen = kept.Any(k => k.Name == place.Name && k.Kind == place.Kind
                && PanoramaGeometry.Distance(k.Latitude, k.Longitude, place.Latitude, place.Longitude) < SamePlaceDistance);
            if (!seen) kept.Add(place);
        }
        return kept;
    }

    private IReadOnlyList<OsmPlace> GetTilePlaces(PMTilesReader reader, TileKey key)
    {
        string cacheKey = $"osm-places:{reader.FilePath}:{key}";
        if (cache.TryGetValue(cacheKey, out IReadOnlyList<OsmPlace>? cached) && cached != null)
            return cached;

        var places = ReadTilePlaces(reader.GetTile(key.Z, key.X, key.Y), key);
        cache.Set(cacheKey, places, TileMemoryCache.SmallEntrySize + 96L * places.Count, CacheDuration);
        return places;
    }

    /// <summary>Cities and towns of a Protomaps tile, only those inside the tile (tile buffers repeat them).</summary>
    internal static List<OsmPlace> ReadTilePlaces(byte[]? data, TileKey key)
    {
        var places = new List<OsmPlace>();
        if (data == null) return places;

        double worldSize = MvtDecoder.WorldUnitsPerTile * (1L << key.Z);
        double x0 = key.X * MvtDecoder.WorldUnitsPerTile, y0 = key.Y * MvtDecoder.WorldUnitsPerTile;

        foreach (var layer in MvtDecoder.Decode(data, PlacesLayers))
        {
            foreach (var feature in layer.Features)
            {
                if (feature.Type != MvtGeometryType.Point) continue;
                var p = layer.GetProperties(feature);
                if (ProtomapsSchema.Kind(p) != "locality") continue;
                if (ProtomapsSchema.Str(p, "kind_detail") is not string kind || !PlaceKinds.Contains(kind)) continue;
                string? name = ProtomapsSchema.Str(p, "name");
                if (name == null) continue;

                if (MvtDecoder.ToGeometry(feature, key.X, key.Y, layer.Extent, WorldFactory) is not Point point) continue;
                if (point.X < x0 || point.X >= x0 + MvtDecoder.WorldUnitsPerTile || point.Y < y0 || point.Y >= y0 + MvtDecoder.WorldUnitsPerTile) continue;

                var (lon, lat) = TileMath.WorldToLonLat(point.X, point.Y, worldSize);
                places.Add(new OsmPlace(name, lat, lon, kind, Population(p)));
            }
        }
        return places;
    }

    private static long? Population(IReadOnlyDictionary<string, object> p)
    {
        if (!p.TryGetValue("population", out var v) || v == null) return null;
        return v switch
        {
            long l when l >= 0 => l,
            ulong u when u <= long.MaxValue => (long)u,
            double d when double.IsFinite(d) && d >= 0 => (long)d,
            string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 => parsed,
            _ => null,
        };
    }
}
