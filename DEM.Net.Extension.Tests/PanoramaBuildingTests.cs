using System;
using System.Collections.Generic;
using System.Linq;
using DEM.Net.Core;
using DEM.Net.Core.Panorama;
using DEM.Net.Extension.Osm;
using DEM.Net.Extension.Osm.Buildings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DEM.Net.Extension.Tests;

/// <summary>Buildings for panoramas (offline)</summary>
public class PanoramaBuildingTests
{
    private const double Lat0 = 45.92, Lon0 = 6.87;

    private static OsmPanoramaBuildingService Service(OsmElevationOptions? options = null)
        => new(null!, new MeshService(), Options.Create(options ?? new OsmElevationOptions()), NullLogger<OsmPanoramaBuildingService>.Instance);

    /// <summary>A closed rectangular footprint, <paramref name="width"/> m east-west and <paramref name="depth"/> m north-south, centred <paramref name="distance"/> m away.</summary>
    private static List<GeoPoint> Footprint(double azimuth, double distance, double width, double depth)
    {
        var (lat, lon) = PanoramaGeometry.Destination(Lat0, Lon0, azimuth, distance);
        double dLat = depth / 2 / (PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad);
        double dLon = width / 2 / (PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad * Math.Cos(lat * PanoramaGeometry.DegToRad));
        return [new(lat - dLat, lon - dLon), new(lat - dLat, lon + dLon), new(lat + dLat, lon + dLon), new(lat + dLat, lon - dLon), new(lat - dLat, lon - dLon)];
    }

    [Theory(DisplayName = "Footprints in the view sector")]
    [InlineData(0, 1000, 0, 60, 5000, true)]
    [InlineData(0, 1000, 180, 60, 5000, false)]
    [InlineData(0, 6000, 0, 60, 5000, false)]
    [InlineData(31, 1000, 0, 60, 5000, true)] // just outside the edge, but 60 m wide: it reaches into the view
    [InlineData(35, 1000, 0, 60, 5000, false)]
    [InlineData(359, 1000, 10, 30, 5000, true)] // across north
    [InlineData(200, 1000, 0, 360, 5000, true)]
    public void InSector(double buildingAzimuth, double distance, double azimuth, double fov, double maxDistance, bool expected)
    {
        Assert.Equal(expected, OsmPanoramaBuildingService.InSector(Footprint(buildingAzimuth, distance, 60, 20), Lat0, Lon0, azimuth, fov, maxDistance, out double d));
        Assert.InRange(d, distance - 40, distance);
    }

    [Fact(DisplayName = "The viewpoint inside a footprint keeps it")]
    public void ViewpointInside()
        => Assert.True(OsmPanoramaBuildingService.InSector(Footprint(0, 0, 40, 40), Lat0, Lon0, 180, 30, 5000, out _));

    [Fact(DisplayName = "Local meters round trip, true scale")]
    public void LocalMeters()
    {
        var transform = new LocalMetricTransform(Lat0, Lon0);
        var (lat, lon) = PanoramaGeometry.Destination(Lat0, Lon0, 90, 1000);
        var p = transform.TransformPoints([new GeoPoint(lat, lon, 12)]).Single();
        Assert.Equal(1000, p.Longitude, 0); // east
        Assert.Equal(0, p.Latitude, 0);
        Assert.Equal(12, p.Elevation);
        var (lat2, lon2) = transform.ToGeographic(p.Longitude, p.Latitude);
        Assert.Equal(lat, lat2, 10);
        Assert.Equal(lon, lon2, 10);
    }

    [Fact(DisplayName = "Buildings: positions back in degrees, heights from their ground, pitched roofs, nearest first")]
    public void Triangulated()
    {
        var service = Service();
        var processor = service.CreateProcessor(Lat0, Lon0);
        var house = new BuildingModel(Footprint(0, 500, 12, 8), null) { Id = "house" };         // no tags: 9 m, default gabled roof
        var tower = new BuildingModel(Footprint(10, 300, 20, 20), null) { Id = "tower", Height = 60, RoofShape = "flat" };
        var behind = new BuildingModel(Footprint(180, 300, 20, 20), null) { Id = "behind", Height = 10 };
        var coloured = new BuildingModel(Footprint(-10, 800, 20, 20), null) { Id = "coloured", Height = 10, RoofShape = "flat", RoofColor = new(1, 0, 0, 1) };

        var buildings = OsmPanoramaBuildingService.ToPanoramaBuildings(processor, [house, tower, behind, coloured], Lat0, Lon0, 0, 60, 5000);

        Assert.Equal(3, buildings.Count);
        var (t, h, c) = (buildings[0], buildings[1], buildings[2]); // nearest first

        Assert.Equal(0, t.Heights.Min(), 3);
        Assert.Equal(60, t.Heights.Max(), 3);
        var towerCentre = PanoramaGeometry.Destination(Lat0, Lon0, 10, 300);
        Assert.All(t.Latitudes, lat => Assert.InRange(lat, towerCentre.lat - 0.0002, towerCentre.lat + 0.0002));
        Assert.All(t.Longitudes, lon => Assert.InRange(lon, towerCentre.lon - 0.0002, towerCentre.lon + 0.0002));
        Assert.Null(t.Colors);
        Assert.Equal(0, t.Indices.Length % 3);

        // walls, eaves at 9 m, a ridge above
        Assert.Equal(0, h.Heights.Min(), 3);
        Assert.True(h.Heights.Max() > 9.5f, $"{h.Heights.Max()}");
        Assert.Contains(h.Heights, z => Math.Abs(z - 9) < 0.01);

        // a red roof on walls of the default colour
        Assert.NotNull(c.Colors);
        Assert.Contains(0xFF0000u, c.Colors!);
        Assert.Contains(OsmPanoramaBuildingService.DefaultWallColor, c.Colors!);
    }

    [Fact(DisplayName = "Buildings: at most the nearest MaxBuildings")]
    public void Capped()
    {
        int saved = OsmPanoramaBuildingService.MaxBuildings;
        try
        {
            OsmPanoramaBuildingService.MaxBuildings = 2;
            var processor = Service().CreateProcessor(Lat0, Lon0);
            var models = new[] { 900, 300, 600, 100 }.Select(d => new BuildingModel(Footprint(0, d, 10, 10), null) { Id = $"{d}", Height = 10 }).ToList();
            var buildings = OsmPanoramaBuildingService.ToPanoramaBuildings(processor, models, Lat0, Lon0, 0, 60, 5000);
            Assert.Equal(2, buildings.Count);
            Assert.InRange(PanoramaGeometry.Distance(Lat0, Lon0, buildings[0].Latitudes[0], buildings[0].Longitudes[0]), 90, 110);
            Assert.InRange(PanoramaGeometry.Distance(Lat0, Lon0, buildings[1].Latitudes[0], buildings[1].Longitudes[0]), 290, 310);
        }
        finally { OsmPanoramaBuildingService.MaxBuildings = saved; }
    }

    [Fact(DisplayName = "Sector bounding box: the circle for wide views, the sector otherwise")]
    public void SectorBox()
    {
        var circle = OsmPanoramaBuildingService.SectorBoundingBox(Lat0, Lon0, 0, 360, 5000);
        var north = OsmPanoramaBuildingService.SectorBoundingBox(Lat0, Lon0, 0, 60, 5000);
        double km = PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad / 1000;
        Assert.InRange((circle.yMax - circle.yMin) * km, 10, 10.5);
        Assert.InRange((Lat0 - north.yMin) * km, 0, 0.2); // nothing south of the viewpoint
        Assert.InRange((north.yMax - Lat0) * km, 5, 5.2);
        Assert.True(north.xMin < Lon0 && north.xMax > Lon0);
    }
}
