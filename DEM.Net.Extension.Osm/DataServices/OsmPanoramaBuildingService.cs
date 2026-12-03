using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using DEM.Net.Core;
using DEM.Net.Core.Panorama;
using DEM.Net.Extension.Osm.Buildings;
using DEM.Net.glTF.SharpglTF;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DEM.Net.Extension.Osm;

/// <summary>
/// 3D buildings around a viewpoint, for a panorama: footprints from the PMTiles archives (the buildings archive when
/// configured), triangulated like the glTF export (building parts, heights, pitched roofs) in true meters, with
/// their heights measured from their own ground (the panorama seats them on its terrain).
/// </summary>
public class OsmPanoramaBuildingService(IOsmDataServiceFactory dataServiceFactory, MeshService meshService, IOptions<OsmElevationOptions> options,
    ILogger<OsmPanoramaBuildingService> logger, RoofPriorProvider? roofPrior = null)
{
    /// <summary>At most this many buildings, the nearest ones, are drawn.</summary>
    public static int MaxBuildings { get; set; } = 60_000;

    /// <summary>Walls without a colour of their own, when the roof has one (white is too bright in a landscape).</summary>
    internal const uint DefaultWallColor = 0xE2DACA;

    private readonly OsmElevationOptions _options = options.Value;

    /// <summary>A PMTiles archive is configured.</summary>
    public bool IsAvailable => _options.DataServiceType == OsmDataServiceType.PMTiles
        && (!string.IsNullOrWhiteSpace(_options.PMTilesFilePath) || !string.IsNullOrWhiteSpace(_options.BuildingsPMTilesFilePath));

    /// <summary>The buildings come from the Overture buildings archive.</summary>
    public bool FromOverture => !string.IsNullOrWhiteSpace(_options.BuildingsPMTilesFilePath);

    /// <summary>
    /// Buildings in the view sector, out to <paramref name="maxDistance"/>, nearest first. Empty when no archive is
    /// configured.
    /// </summary>
    /// <param name="maxDistance">Meters</param>
    public IReadOnlyList<PanoramaBuilding> GetBuildings(double latitude, double longitude, double azimuth, double fov, double maxDistance,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable) return [];

        var processor = CreateProcessor(latitude, longitude);
        var bbox = SectorBoundingBox(latitude, longitude, azimuth, fov, maxDistance);
        var features = dataServiceFactory.Create(_options.DataServiceType).GetOsmDataAsGeoJson(bbox, processor.DataSettings);
        cancellationToken.ThrowIfCancellationRequested();
        var models = processor.CreateModelsFromGeoJson(features, processor.ModelFactory).ToList();
        cancellationToken.ThrowIfCancellationRequested();

        var buildings = ToPanoramaBuildings(processor, models, latitude, longitude, azimuth, fov, maxDistance, cancellationToken);
        logger.LogDebug("Panorama buildings: {Count} of {Footprints} footprints in the view", buildings.Count, models.Count);
        return buildings;
    }

    internal OsmBuildingProcessor CreateProcessor(double latitude, double longitude)
    {
        // building:colour and roof:colour are read; buildings without them get the panorama's colours
        var processor = new OsmBuildingProcessor(new LocalMetricTransform(latitude, longitude), withBuildingsColors: true, defaultBuildingsColor: null, roofPrior?.Prior);
        processor.Init(null!, null!, meshService, null!, logger);
        processor.DataSettings.Apply(_options);
        return processor;
    }

    /// <summary>
    /// The footprints in the view sector, nearest first, triangulated: vertex positions back to latitude and
    /// longitude, heights from the building's ground.
    /// </summary>
    internal static IReadOnlyList<PanoramaBuilding> ToPanoramaBuildings(OsmBuildingProcessor processor, List<BuildingModel> models,
        double latitude, double longitude, double azimuth, double fov, double maxDistance, CancellationToken cancellationToken = default)
    {
        var inView = new List<(BuildingModel model, double distance)>();
        foreach (var m in models)
        {
            if (m.ExteriorRing.Count < 4) continue;
            if (InSector(m.ExteriorRing, latitude, longitude, azimuth, fov, maxDistance, out double distance))
                inView.Add((m, distance));
        }
        // nearest first: building parts keep their outline's place, they are close to it
        var kept = inView.OrderBy(b => b.distance).Take(MaxBuildings).Select(b => b.model);

        var transform = (LocalMetricTransform)processor.Transform;
        var prepared = processor.PrepareWithoutTerrain(kept);
        var result = new PanoramaBuilding?[prepared.Count];
        Parallel.For(0, prepared.Count, new ParallelOptions { CancellationToken = cancellationToken }, i =>
        {
            try
            {
                result[i] = ToPanoramaBuilding(processor.Triangulate(prepared[i]), prepared[i], transform);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NetTopologySuite.Geometries.TopologyException)
            {
                // a footprint the tesselation rejects: left out
            }
        });
        return [.. result.Where(b => b != null).Select(b => b!)];
    }

    private static PanoramaBuilding? ToPanoramaBuilding(TriangulationList<GeoPoint> triangulation, BuildingModel model, LocalMetricTransform transform)
    {
        int n = triangulation.Positions.Count;
        if (n < 3 || triangulation.Indices.Count < 3) return null;

        var lats = new double[n];
        var lons = new double[n];
        var heights = new float[n];
        for (int i = 0; i < n; i++)
        {
            var p = triangulation.Positions[i];
            (lats[i], lons[i]) = transform.ToGeographic(p.Longitude, p.Latitude);
            heights[i] = (float)(p.Elevation ?? 0);
        }

        uint[]? colors = null;
        if ((model.Color.HasValue || model.RoofColor.HasValue) && triangulation.Colors?.Count == n)
            colors = [.. triangulation.Colors.Select(ToRgb)];

        return new PanoramaBuilding
        {
            Latitudes = lats,
            Longitudes = lons,
            Heights = heights,
            Indices = [.. triangulation.Indices],
            Colors = colors,
        };
    }

    /// <summary>0xRRGGBB; white (the processor's default, walls without a colour) is <see cref="DefaultWallColor"/>.</summary>
    internal static uint ToRgb(Vector4 color)
    {
        if (color == Vector4.One) return DefaultWallColor;
        static uint C(float v) => (uint)Math.Clamp(MathF.Round(v * 255), 0, 255);
        return (C(color.X) << 16) | (C(color.Y) << 8) | C(color.Z);
    }

    /// <summary>
    /// The footprint is within <paramref name="maxDistance"/> and its azimuths overlap the view (the view's edges
    /// cut through it, or it is wider than the view).
    /// </summary>
    /// <param name="distance">Distance of its nearest vertex, meters</param>
    internal static bool InSector(List<GeoPoint> ring, double latitude, double longitude, double azimuth, double fov, double maxDistance, out double distance)
    {
        distance = double.PositiveInfinity;
        double first = double.NaN, lo = 0, hi = 0;
        foreach (var p in ring)
        {
            double d = PanoramaGeometry.Distance(latitude, longitude, p.Latitude, p.Longitude);
            distance = Math.Min(distance, d);
            double b = PanoramaGeometry.Bearing(latitude, longitude, p.Latitude, p.Longitude);
            if (double.IsNaN(first)) { first = b; continue; }
            double rel = b - first;
            if (rel > 180) rel -= 360;
            else if (rel < -180) rel += 360;
            lo = Math.Min(lo, rel);
            hi = Math.Max(hi, rel);
        }
        if (distance > maxDistance) return false;
        // the viewpoint inside (or right next to) the footprint, or a full turn
        if (fov >= 360 || distance < 1 || hi - lo >= 180) return true;

        // the footprint's azimuths [first + lo, first + hi] against the view's [azimuth ± fov / 2]
        double start = PanoramaGeometry.NormalizeDegrees(first + lo - (azimuth - fov / 2));
        double width = hi - lo;
        return start <= fov || start + width >= 360;
    }

    /// <summary>Bounding box of the view sector (the whole circle for wide views), WGS84.</summary>
    internal static BoundingBox SectorBoundingBox(double latitude, double longitude, double azimuth, double fov, double maxDistance)
    {
        double minLat = latitude, maxLat = latitude, minLon = 0, maxLon = 0;
        void Add(double lat, double lon)
        {
            minLat = Math.Min(minLat, lat);
            maxLat = Math.Max(maxLat, lat);
            double rel = lon - longitude;
            if (rel > 180) rel -= 360;
            else if (rel < -180) rel += 360;
            minLon = Math.Min(minLon, rel);
            maxLon = Math.Max(maxLon, rel);
        }

        double from = fov >= 180 ? 0 : azimuth - fov / 2 - 1;
        double to = fov >= 180 ? 360 : azimuth + fov / 2 + 1;
        for (double a = from; ; a = Math.Min(to, a + 5))
        {
            var (lat, lon) = PanoramaGeometry.Destination(latitude, longitude, a, maxDistance);
            Add(lat, lon);
            if (a >= to) break;
        }
        // a little margin: a footprint is read when its tile touches the box, its vertices may be just outside
        double margin = 100 / (PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad);
        double lonMargin = margin / Math.Cos(latitude * PanoramaGeometry.DegToRad);
        return new BoundingBox(longitude + minLon - lonMargin, longitude + maxLon + lonMargin, minLat - margin, maxLat + margin) { SRID = Reprojection.SRID_GEODETIC };
    }
}

/// <summary>
/// Local east and north meters around a point (equirectangular, exact inverse): footprints keep their true sizes
/// for the roof shapes. X is east (longitude), Y north (latitude), elevations unchanged.
/// </summary>
internal sealed class LocalMetricTransform : GeoTransformPipeline
{
    private readonly double _lat0, _lon0, _metersPerDegreeLat, _metersPerDegreeLon;

    public LocalMetricTransform(double latitude, double longitude)
    {
        _lat0 = latitude;
        _lon0 = longitude;
        _metersPerDegreeLat = PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad;
        _metersPerDegreeLon = _metersPerDegreeLat * Math.Cos(latitude * PanoramaGeometry.DegToRad);
        TransformPoints = points => points.Select(p =>
        {
            double dLon = p.Longitude - _lon0;
            if (dLon > 180) dLon -= 360;
            else if (dLon < -180) dLon += 360;
            return new GeoPoint((p.Latitude - _lat0) * _metersPerDegreeLat, dLon * _metersPerDegreeLon, p.Elevation);
        });
        TransformHeightMap = h => h;
    }

    /// <summary>Latitude and longitude of a local position, degrees.</summary>
    public (double lat, double lon) ToGeographic(double east, double north)
        => (_lat0 + north / _metersPerDegreeLat, PanoramaGeometry.NormalizeLongitude(_lon0 + east / _metersPerDegreeLon));
}
