using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using DEM.Net.Core;
using DEM.Net.Extension.Osm;
using DEM.Net.Extension.Osm.PMTiles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using Xunit;

namespace DEM.Net.Extension.Tests;

public class PMTilesTests
{
    const int Z = 15, TX = 16000, TY = 11000; // two adjacent tiles: (TX, TY) and (TX + 1, TY)

    [Theory]
    [InlineData(0, 0, 0, 0UL)]
    [InlineData(1, 0, 0, 1UL)]
    [InlineData(1, 0, 1, 2UL)]
    [InlineData(1, 1, 1, 3UL)]
    [InlineData(1, 1, 0, 4UL)]
    [InlineData(2, 0, 0, 5UL)]
    [InlineData(12, 3423, 1763, 19078479UL)]
    public void TileId_MatchesSpec(int z, int x, int y, ulong expected)
    {
        Assert.Equal(expected, PMTilesTileId.FromZxy(z, x, y));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reader_ReadsTilesFromRootAndLeafDirectories(bool useLeafDirectory)
    {
        string path = WriteTestArchive(useLeafDirectory);
        try
        {
            using var reader = new PMTilesReader(path);
            Assert.Equal(PMTilesTileType.Mvt, reader.Header.TileType);
            Assert.Equal(15, reader.Header.MaxZoom);
            Assert.NotNull(reader.GetTile(Z, TX, TY));
            Assert.NotNull(reader.GetTile(Z, TX + 1, TY));
            Assert.Null(reader.GetTile(Z, TX + 2, TY));
            Assert.Null(reader.GetTile(Z, TX, TY + 1));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DataService_StitchesBuildingsAcrossTileSeam()
    {
        string path = WriteTestArchive(useLeafDirectory: true);
        try
        {
            var service = CreateService(path);
            var features = service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("buildings")).ToList();

            // one building fully inside tile A + one building split across the seam => 2 buildings
            Assert.Equal(2, features.Count);
            Assert.All(features, f => Assert.Equal("yes", f.Attributes["building"]));
            Assert.All(features, f => Assert.IsType<Polygon>(f.Geometry));
            Assert.All(features, f => Assert.True(Orientation.IsCCW(((Polygon)f.Geometry).ExteriorRing.CoordinateSequence)));

            var stitched = features.Single(f => (string)f.Attributes.GetOptionalValue("height") == "12.5");
            var env = stitched.Geometry.EnvelopeInternal;
            double seamLon = TileLon(TX + 1);
            Assert.True(env.MinX < seamLon && env.MaxX > seamLon, "Stitched building should span the tile seam");
            Assert.Equal(5, stitched.Geometry.NumPoints); // a clean rectangle: seam vertices removed by the union
            Assert.Equal(160d / 4096 / (1 << Z) * 360, env.Width, 9);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DataService_MergesRoadsAndMapsTags()
    {
        string path = WriteTestArchive(useLeafDirectory: false);
        try
        {
            var service = CreateService(path);
            var roads = service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("highways")).ToList();

            var road = Assert.Single(roads);
            Assert.IsType<LineString>(road.Geometry);
            Assert.Equal("primary", road.Attributes["highway"]);
            Assert.Equal("Rue Test", road.Attributes["name"]);
            Assert.Equal("yes", road.Attributes["bridge"]);
            Assert.False(road.Attributes.Exists("tunnel"));
            Assert.NotNull(road.Attributes["osmid"]);

            // world px 3000 in tile A -> px 500 in tile B
            double expectedLength = (4096 - 3000 + 500) / 4096d / (1 << Z) * 360;
            Assert.Equal(expectedLength, road.Geometry.EnvelopeInternal.Width, 9);

            // rail features in the roads layer must not leak into highways
            var rails = service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("railway")).ToList();
            Assert.Equal("rail", Assert.Single(rails).Attributes["railway"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DataService_UnmappedLayerReturnsEmpty()
    {
        string path = WriteTestArchive(useLeafDirectory: false);
        try
        {
            var service = CreateService(path);
            Assert.Empty(service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("unknown-layer")));
            Assert.Equal(0, service.GetOsmDataCount(TestBbox(), new TestFilter("unknown-layer")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DataStats_CountsVerticesAndLengthWithoutBuildingGeometries()
    {
        string path = WriteTestArchive(useLeafDirectory: false);
        try
        {
            var service = CreateService(path);

            // buildings: a rectangle in tile A (4 vertices, ClosePath not counted) + the seam building (2 vertices on each
            // side: the copies in the tile buffers are not counted), once (no ids: in the tile holding its centre)
            Assert.Equal(8, service.GetOsmDataStats(TestBbox(), new TestFilter("buildings")).Vertices);
            Assert.Equal(2, service.GetOsmDataStats(TestBbox(), new TestFilter("buildings")).Features);
            Assert.Equal(0, service.GetOsmDataStats(TestBbox(), new TestFilter("buildings")).ColoredFeatures); // Protomaps has no colours
            // the road: one vertex in each tile (its end in the other tile's buffer is not counted); the rail stays out of highways
            var roads = service.GetOsmDataStats(TestBbox(), new TestFilter("highways"));
            Assert.Equal(2, roads.Vertices);
            Assert.Equal(1, roads.Features);
            // both road parts clipped to their own tile: (4096 - 3000) + 500 world px at z15, the length of the road
            var bbox = TestBbox();
            double metersPerPx = 40075016.686 * Math.Cos((bbox.yMin + bbox.yMax) / 2 * Math.PI / 180) / (4096d * (1 << Z));
            Assert.Equal(1596 * metersPerPx, roads.LengthMeters!.Value, 6);
            Assert.Equal(2, service.GetOsmDataStats(TestBbox(), new TestFilter("railway")).Vertices);
            Assert.Equal(new OsmDataStats(0, 0), service.GetOsmDataStats(TestBbox(), new TestFilter("unknown-layer")));
            // historical scale kept for GetOsmDataCount
            Assert.Equal(16, service.GetOsmDataCount(TestBbox(), new TestFilter("buildings")));

            // the full query has the same vertices (+ one closing point per ring) once the seam building is merged
            var queried = service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("buildings")).ToList();
            Assert.Equal(2, queried.Count);
            Assert.Equal(8 + 2, queried.Sum(f => f.Geometry.NumPoints));

            // partial bbox: only the small building of tile A (px 1000-1100)
            var small = new BoundingBox(TileLon(TX + 0.2), TileLon(TX + 0.3), TileLat(TY + 0.3), TileLat(TY + 0.2));
            Assert.Equal(4, service.GetOsmDataStats(small, new TestFilter("buildings")).Vertices);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(100, 100, 200, 100, 100)]       // inside
    [InlineData(4000, 0, 4200, 0, 96)]          // leaves through the right border
    [InlineData(-100, 50, -10, 50, 0)]          // outside
    [InlineData(-100, -100, 4196, 4196, 5792.6)] // diagonal across the whole tile: 4096 √2
    [InlineData(0, 4096, 4096, 4096, 4096)]     // on the border
    public void ClippedLength_KeepsTheSegmentInsideTheTile(long x0, long y0, long x1, long y1, double expected)
    {
        Assert.Equal(expected, MvtDecoder.ClippedLength(x0, y0, x1, y1, 4096), 1);
    }

    [Fact]
    public void Measure_ReadsTheExteriorAreaAndTheHoles()
    {
        // A 100 × 100 outline with a 20 × 20 hole (reversed: negative area), at z15 with a 4096 extent: 1 unit = 1 world unit
        var geometry = Rings([(0, 0), (100, 0), (100, 100), (0, 100)], [(20, 20), (20, 40), (40, 40), (40, 20)]);
        var feature = MvtDecoder.Decode(Mvt(Layer("buildings", Feature(3, geometry))), null).Single().Features.Single();

        var size = MvtDecoder.Measure(feature, TX, TY, 4096);
        Assert.Equal(8, size.Vertices);
        Assert.Equal(10000, size.Area, 6); // holes are not subtracted
        Assert.Equal(1, size.Holes);
        Assert.Equal(TX * 4096d, size.Envelope.MinX);
        Assert.Equal(100, size.Envelope.Width);
    }

    [Fact]
    public void DataStats_CountsExpectedPitchedRoofs()
    {
        string basemap = WriteTestArchive(useLeafDirectory: false);
        string overture = WriteOvertureArchive();
        try
        {
            // No roof prior: the chalet's mapped gabled roof; the part stays flat; the seam building (about 48 × 30 m
            // at z15) is too large for the default gabled roof
            var stats = CreateService(basemap, buildingsPath: overture).GetOsmDataStats(TestBbox(), new TestFilter("buildings"));
            Assert.Equal(1, stats.PitchedRoofs, 6);
            // roads have none
            Assert.Equal(0, CreateService(basemap).GetOsmDataStats(TestBbox(), new TestFilter("highways")).PitchedRoofs);
        }
        finally
        {
            File.Delete(basemap);
            File.Delete(overture);
        }
    }

    [Fact]
    public void DataService_TooManyTilesThrowsTooLarge()
    {
        string path = WriteTestArchive(useLeafDirectory: false);
        try
        {
            var service = CreateService(path, maxTiles: 1);
            var ex = Assert.Throws<OsmQueryTooLargeException>(() => service.GetOsmDataStats(TestBbox(), new TestFilter("buildings")));
            Assert.Equal(2, ex.TileCount);
            Assert.Throws<OsmQueryTooLargeException>(() => service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("buildings")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PanoramaBuildings_FromTheBuildingsArchive()
    {
        string basemap = WriteTestArchive(useLeafDirectory: false);
        string overture = WriteOvertureArchive();
        try
        {
            var options = Options.Create(new OsmElevationOptions
            {
                DataServiceType = OsmDataServiceType.PMTiles,
                PMTilesFilePath = basemap,
                BuildingsPMTilesFilePath = overture,
            });
            var service = new OsmPanoramaBuildingService(new SingleServiceFactory(CreateService(basemap, buildingsPath: overture)), new MeshService(),
                options, NullLogger<OsmPanoramaBuildingService>.Instance);
            Assert.True(service.IsAvailable);
            Assert.True(service.FromOverture);

            // from the seam between the two tiles, all around
            var buildings = service.GetBuildings(TileLat(TY + 0.5), TileLon(TX + 1), 0, 360, 2000);

            // chalet, part and the seam building; not the underground one
            Assert.Equal(3, buildings.Count);
            var chalet = Assert.Single(buildings, b => b.Colors != null);
            Assert.Equal(15.5, chalet.Heights.Max(), 3); // a mapped height includes the gabled roof
            Assert.Contains(0x525F65u, chalet.Colors!);
            var part = Assert.Single(buildings, b => b.Heights.Max() > 29);
            Assert.Equal(6, part.Heights.Min(), 3); // min_floor 2: from 6 m up
            Assert.Single(buildings, b => Math.Abs(b.Heights.Max() - 12.5) < 0.01);
        }
        finally { File.Delete(basemap); File.Delete(overture); }
    }

    private sealed class SingleServiceFactory(IOsmDataService service) : IOsmDataServiceFactory
    {
        public IOsmDataService Create(OsmDataServiceType dataService) => service;
    }

    [Fact]
    public void Overture_BuildingsComeFromTheBuildingsArchiveWithTheirTags()
    {
        string basemap = WriteTestArchive(useLeafDirectory: false);
        string overture = WriteOvertureArchive();
        try
        {
            var service = CreateService(basemap, buildingsPath: overture);
            var features = service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("buildings")).ToList();

            // chalet + part + the seam building stitched by its id; the underground one is skipped
            Assert.Equal(3, features.Count);
            Assert.DoesNotContain(features, f => (string)f.Attributes.GetOptionalValue("building") == "transportation");

            var chalet = features.Single(f => (string)f.Attributes.GetOptionalValue("name") == "Chalet Test");
            Assert.Equal("apartments", chalet.Attributes["building"]);
            Assert.Equal("15.5", chalet.Attributes["height"]);
            Assert.Equal("5", chalet.Attributes["building:levels"]);
            Assert.Equal("#9C8272", chalet.Attributes["building:colour"]);
            Assert.Equal("#525F65", chalet.Attributes["roof:colour"]);
            Assert.Equal("gabled", chalet.Attributes["roof:shape"]);
            Assert.Equal("3", chalet.Attributes["roof:height"]);
            Assert.Equal("209", chalet.Attributes["roof:direction"]);
            Assert.Equal("along", chalet.Attributes["roof:orientation"]);
            Assert.Equal("brick", chalet.Attributes["building:material"]);
            Assert.Equal("roof_tiles", chalet.Attributes["roof:material"]);
            Assert.Equal("11", chalet.Attributes["osmid"]);
            Assert.False(chalet.Attributes.Exists("building:part"));

            var part = features.Single(f => f.Attributes.Exists("building:part"));
            Assert.Equal("yes", part.Attributes["building:part"]);
            Assert.Equal("yes", part.Attributes["building"]);
            Assert.Equal("2", part.Attributes["building:min_level"]);

            var stitched = features.Single(f => (string)f.Attributes.GetOptionalValue("height") == "12.5");
            Assert.Equal(5, stitched.Geometry.NumPoints);
            Assert.Equal(160d / 4096 / (1 << Z) * 360, stitched.Geometry.EnvelopeInternal.Width, 9);

            // other layers still come from the Protomaps archive
            Assert.Equal("primary", Assert.Single(service.GetOsmDataAsGeoJson(TestBbox(), new TestFilter("highways"))).Attributes["highway"]);
            // estimates read the buildings archive too: chalet + part (4 vertices each) + the seam building (2 on each
            // side), not the underground one
            var stats = service.GetOsmDataStats(TestBbox(), new TestFilter("buildings"));
            Assert.Equal(12, stats.Vertices);
            Assert.Equal(3, stats.Features);        // the seam building once, by its id
            Assert.Equal(1, stats.ColoredFeatures); // the chalet
        }
        finally
        {
            File.Delete(basemap);
            File.Delete(overture);
        }
    }

    private static PMTilesDataService CreateService(string path, int maxTiles = 2500, string? buildingsPath = null)
    {
        var options = Options.Create(new OsmElevationOptions
        {
            DataServiceType = OsmDataServiceType.PMTiles,
            PMTilesFilePath = path,
            BuildingsPMTilesFilePath = buildingsPath,
            PMTilesMaxTilesPerQuery = maxTiles,
        });
        var provider = new PMTilesReaderProvider(options, NullLogger<PMTilesReaderProvider>.Instance);
        return new PMTilesDataService(NullLogger<PMTilesDataService>.Instance, provider, options);
    }

    private static double TileLon(double x) => x / (1 << Z) * 360d - 180d;
    private static double TileLat(double y) => Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y / (1 << Z)))) * 180d / Math.PI;

    // Inside both tiles, a bit away from the outer borders
    private static BoundingBox TestBbox() => new(TileLon(TX + 0.05), TileLon(TX + 1.95), TileLat(TY + 0.95), TileLat(TY + 0.05));

    private sealed class TestFilter(string id) : IOsmDataSettings
    {
        public string FilterIdentifier { get; } = id;
        public bool ComputeElevations { get; set; }
    }

    private static string WriteTestArchive(bool useLeafDirectory)
    {
        // Tile A: a complete building, the left part of a building and of a road (both with a 64px buffer beyond the seam)
        byte[] tileA = Mvt(
            Layer("buildings",
                Feature(3, Rect(1000, 1000, 1100, 1100), ("kind", "building")),
                Feature(3, Rect(4000, 1000, 4160, 1100), ("kind", "building"), ("height", 12.5))),
            Layer("roads",
                Feature(2, Line((3000, 2000), (4200, 2000)), ("kind", "major_road"), ("kind_detail", "primary"), ("name", "Rue Test"), ("is_bridge", true)),
                Feature(2, Line((3000, 3000), (3500, 3000)), ("kind", "rail"), ("kind_detail", "rail"))));

        // Tile B: right part of the same building and road, in tile B coordinates (buffer extends to negative x)
        byte[] tileB = Mvt(
            Layer("buildings",
                Feature(3, Rect(-96, 1000, 64, 1100), ("kind", "building"), ("height", 12.5))),
            Layer("roads",
                Feature(2, Line((-1096, 2000), (500, 2000)), ("kind", "major_road"), ("kind_detail", "primary"), ("name", "Rue Test"), ("is_bridge", true))));

        return WriteArchive(tileA, tileB, useLeafDirectory);
    }

    // Overture buildings archive: outlines and parts with MVT ids, one outline cut by the seam
    private static string WriteOvertureArchive()
    {
        byte[] tileA = Mvt(
            Layer("building",
                Feature(3, Rect(1000, 1000, 1100, 1100), 11, ("class", "apartments"), ("height", 15.5), ("num_floors", 5.0), ("facade_color", "#9C8272"),
                    ("roof_color", "#525F65"), ("roof_shape", "gabled"), ("roof_height", 3.0), ("roof_direction", 209.0), ("roof_orientation", "along"),
                    ("facade_material", "brick"), ("roof_material", "roof_tiles"), ("@name", "Chalet Test"), ("has_parts", false), ("is_underground", false)),
                Feature(3, Rect(2000, 1000, 2100, 1100), 12, ("subtype", "transportation"), ("is_underground", true)),
                Feature(3, Rect(4000, 1000, 4160, 1100), 13, ("height", 12.5), ("is_underground", false))),
            Layer("building_part",
                Feature(3, Rect(1000, 2000, 1050, 2050), 21, ("building_id", "outline-1"), ("height", 30.0), ("min_floor", 2.0))));
        byte[] tileB = Mvt(
            Layer("building",
                Feature(3, Rect(-96, 1000, 64, 1100), 13, ("height", 12.5), ("is_underground", false))));
        return WriteArchive(tileA, tileB, useLeafDirectory: false);
    }

    private static string WriteArchive(byte[] tileA, byte[] tileB, bool useLeafDirectory)
    {
        var tiles = new[] { (Id: PMTilesTileId.FromZxy(Z, TX, TY), Data: Gzip(tileA)), (Id: PMTilesTileId.FromZxy(Z, TX + 1, TY), Data: Gzip(tileB)) }
            .OrderBy(t => t.Id).ToArray();

        var tileEntries = new List<(ulong TileId, ulong Offset, ulong Length, ulong RunLength)>();
        var tileData = new MemoryStream();
        foreach (var t in tiles)
        {
            tileEntries.Add((t.Id, (ulong)tileData.Length, (ulong)t.Data.Length, 1));
            tileData.Write(t.Data);
        }

        byte[] leaf = [];
        byte[] root;
        if (useLeafDirectory)
        {
            leaf = Gzip(EncodeDirectory(tileEntries));
            root = Gzip(EncodeDirectory([(tiles[0].Id, 0, (ulong)leaf.Length, 0)]));
        }
        else root = Gzip(EncodeDirectory(tileEntries));

        ulong rootOffset = 127, leafOffset = rootOffset + (ulong)root.Length, tileOffset = leafOffset + (ulong)leaf.Length;
        var header = new byte[127];
        Encoding.ASCII.GetBytes("PMTiles").CopyTo(header, 0);
        header[7] = 3;
        void U64(int at, ulong v) => BitConverter.GetBytes(v).CopyTo(header, at);
        void I32(int at, double deg) => BitConverter.GetBytes((int)Math.Round(deg * 1e7)).CopyTo(header, at);
        U64(8, rootOffset); U64(16, (ulong)root.Length);
        U64(24, tileOffset); U64(32, 0);                      // no metadata
        U64(40, leafOffset); U64(48, (ulong)leaf.Length);
        U64(56, tileOffset); U64(64, (ulong)tileData.Length);
        U64(72, 2); U64(80, 2); U64(88, 2);
        header[96] = 1; header[97] = 2; header[98] = 2; header[99] = 1; header[100] = 0; header[101] = 15;
        I32(102, TileLon(TX)); I32(106, TileLat(TY + 1)); I32(110, TileLon(TX + 2)); I32(114, TileLat(TY));

        string path = Path.Combine(Path.GetTempPath(), $"pmtiles-test-{Guid.NewGuid():N}.pmtiles");
        using (var fs = File.Create(path))
        {
            fs.Write(header);
            fs.Write(root);
            fs.Write(leaf);
            tileData.Position = 0;
            tileData.CopyTo(fs);
        }
        return path;
    }

    private static byte[] EncodeDirectory(List<(ulong TileId, ulong Offset, ulong Length, ulong RunLength)> entries)
    {
        var ms = new MemoryStream();
        WriteVarint(ms, (ulong)entries.Count);
        ulong last = 0;
        foreach (var e in entries) { WriteVarint(ms, e.TileId - last); last = e.TileId; }
        foreach (var e in entries) WriteVarint(ms, e.RunLength);
        foreach (var e in entries) WriteVarint(ms, e.Length);
        foreach (var e in entries) WriteVarint(ms, e.Offset + 1);
        return ms.ToArray();
    }

    private static byte[] Gzip(byte[] data)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(data);
        return ms.ToArray();
    }

    [Fact]
    public void Peaks_NamedSummitsInsideTheTile()
    {
        static List<uint> Pt(int x, int y) => [(1 & 7) | (1 << 3), ZigZag(x), ZigZag(y)];
        byte[] tile = Mvt(Layer("pois",
            Feature(1, Pt(1024, 2048), ("kind", "peak"), ("name", "Pic A"), ("elevation", 3000.5)),
            Feature(1, Pt(2048, 1024), ("kind", "volcano"), ("name", "Volcan"), ("ele", "1234 m")),
            Feature(1, Pt(100, 100), ("kind", "peak")),                                   // unnamed
            Feature(1, Pt(200, 200), ("kind", "restaurant"), ("name", "Chez Pic")),       // not a summit
            Feature(1, Pt(-50, 100), ("kind", "peak"), ("name", "Neighbour"))),           // tile buffer: in the next tile
            Layer("roads", Feature(2, Line((0, 0), (4096, 4096)), ("kind", "peak"), ("name", "Not a point"))));

        var key = new DEM.Net.Core.Panorama.TileKey(13, 4250, 2920);
        var peaks = OsmPeakService.ReadTilePeaks(Osm.PMTiles.PMTilesReader.Decompress(Gzip(tile), PMTilesCompression.Gzip), key);

        Assert.Equal(["Pic A", "Volcan"], peaks.Select(p => p.Name).OrderBy(n => n));
        var a = peaks.Single(p => p.Name == "Pic A");
        Assert.Equal(3000.5f, a.Elevation);
        Assert.Equal("peak", a.Kind);
        // (1024, 2048) of 4096: a quarter across, half way down the tile
        Assert.Equal((4250 + 0.25) / 8192 * 360 - 180, a.Longitude, 9);
        Assert.Equal(1234f, peaks.Single(p => p.Name == "Volcan").Elevation);
        Assert.Empty(OsmPeakService.ReadTilePeaks(null, key));
    }

    [Fact]
    public void Places_CitiesAndTownsInsideTheTile()
    {
        static List<uint> Pt(int x, int y) => [(1 & 7) | (1 << 3), ZigZag(x), ZigZag(y)];
        byte[] tile = Mvt(Layer("places",
            Feature(1, Pt(1024, 2048), ("kind", "locality"), ("kind_detail", "city"), ("name", "Grande Ville"), ("population", 150_000L)),
            Feature(1, Pt(2048, 1024), ("kind", "locality"), ("kind_detail", "town"), ("name", "Bourg"), ("population", "8642")),
            Feature(1, Pt(300, 300), ("kind", "locality"), ("kind_detail", "town"), ("name", "Sans Population")),
            Feature(1, Pt(100, 100), ("kind", "locality"), ("kind_detail", "village"), ("name", "Hameau")),      // not a town
            Feature(1, Pt(150, 150), ("kind", "neighbourhood"), ("kind_detail", "suburb"), ("name", "Quartier")),
            Feature(1, Pt(200, 200), ("kind", "locality"), ("kind_detail", "city")),                            // unnamed
            Feature(1, Pt(-50, 100), ("kind", "locality"), ("kind_detail", "city"), ("name", "Voisine"))),      // tile buffer
            Layer("pois", Feature(1, Pt(500, 500), ("kind", "locality"), ("kind_detail", "city"), ("name", "Not a place layer"))));

        var key = new DEM.Net.Core.Panorama.TileKey(10, 531, 365);
        var places = OsmPlaceService.ReadTilePlaces(Osm.PMTiles.PMTilesReader.Decompress(Gzip(tile), PMTilesCompression.Gzip), key);

        Assert.Equal(["Bourg", "Grande Ville", "Sans Population"], places.Select(p => p.Name).OrderBy(n => n));
        var city = places.Single(p => p.Name == "Grande Ville");
        Assert.Equal("city", city.Kind);
        Assert.Equal(150_000, city.Population);
        Assert.Equal((531 + 0.25) / 1024 * 360 - 180, city.Longitude, 9);
        Assert.Equal("town", places.Single(p => p.Name == "Bourg").Kind);
        Assert.Equal(8642, places.Single(p => p.Name == "Bourg").Population);
        Assert.Null(places.Single(p => p.Name == "Sans Population").Population);
        Assert.Empty(OsmPlaceService.ReadTilePlaces(null, key));
    }

    [Fact]
    public void Places_SamePlaceFromSeveralZoomsIsKeptOnce()
    {
        var detailed = new OsmPlace("Bourg", 45.9200, 6.8700, "town", 8642);
        var coarse = new OsmPlace("Bourg", 45.9230, 6.8650, "town", 8642);      // 500 m away: the same town, from zoom 8
        var namesake = new OsmPlace("Bourg", 46.2000, 6.1000, "town", 2000);    // far away: another town
        var places = OsmPlaceService.Distinct([(coarse, 8), (namesake, 9), (detailed, 10)]);

        Assert.Equal(2, places.Count);
        Assert.Contains(detailed, places);
        Assert.Contains(namesake, places);
    }

    // --- Minimal MVT encoder ---

    private sealed class TestFeature
    {
        public int Type;
        public ulong? Id;
        public List<uint> Geometry = null!;
        public (string Key, object Value)[] Props = null!;
    }

    private static TestFeature Feature(int type, List<uint> geometry, params (string, object)[] props)
        => new()
        { Type = type, Geometry = geometry, Props = props };

    private static TestFeature Feature(int type, List<uint> geometry, ulong id, params (string, object)[] props)
        => new()
        { Type = type, Id = id, Geometry = geometry, Props = props };

    private static (string Name, TestFeature[] Features) Layer(string name, params TestFeature[] features) => (name, features);

    private static byte[] Mvt(params (string Name, TestFeature[] Features)[] layers)
    {
        var tile = new MemoryStream();
        foreach (var (name, features) in layers)
        {
            var keys = new List<string>();
            var values = new List<object>();
            var layer = new MemoryStream();
            WriteKey(layer, 15, 0); WriteVarint(layer, 2);
            WriteString(layer, 1, name);
            foreach (var f in features)
            {
                var tags = new List<uint>();
                foreach (var (k, v) in f.Props)
                {
                    if (!keys.Contains(k)) keys.Add(k);
                    int vi = values.FindIndex(x => x.Equals(v));
                    if (vi < 0) { values.Add(v); vi = values.Count - 1; }
                    tags.Add((uint)keys.IndexOf(k));
                    tags.Add((uint)vi);
                }
                var feature = new MemoryStream();
                if (f.Id.HasValue) { WriteKey(feature, 1, 0); WriteVarint(feature, f.Id.Value); }
                WritePacked(feature, 2, tags);
                WriteKey(feature, 3, 0); WriteVarint(feature, (ulong)f.Type);
                WritePacked(feature, 4, f.Geometry);
                WriteBytes(layer, 2, feature.ToArray());
            }
            foreach (var k in keys) WriteString(layer, 3, k);
            foreach (var v in values)
            {
                var value = new MemoryStream();
                switch (v)
                {
                    case string s: WriteString(value, 1, s); break;
                    case double d: WriteKey(value, 3, 1); value.Write(BitConverter.GetBytes(d)); break;
                    case long l: WriteKey(value, 4, 0); WriteVarint(value, (ulong)l); break;
                    case bool b: WriteKey(value, 7, 0); WriteVarint(value, b ? 1UL : 0UL); break;
                    default: throw new NotSupportedException(v.GetType().Name);
                }
                WriteBytes(layer, 4, value.ToArray());
            }
            WriteKey(layer, 5, 0); WriteVarint(layer, 4096);
            WriteBytes(tile, 3, layer.ToArray());
        }
        return tile.ToArray();
    }

    // Clockwise on screen (y down) => positive surveyor area => exterior ring per MVT spec
    private static List<uint> Rect(int x0, int y0, int x1, int y1)
        => Commands(true, (x0, y0), (x1, y0), (x1, y1), (x0, y1));

    private static List<uint> Line(params (int X, int Y)[] pts) => Commands(false, pts);

    /// <summary>Closed rings in one geometry (the cursor carries over from one ring to the next).</summary>
    private static List<uint> Rings(params (int X, int Y)[][] rings)
    {
        var g = new List<uint>();
        int cx = 0, cy = 0;
        void Add((int X, int Y) p) { g.Add(ZigZag(p.X - cx)); g.Add(ZigZag(p.Y - cy)); cx = p.X; cy = p.Y; }
        foreach (var ring in rings)
        {
            g.Add((1 & 7) | (1 << 3));
            Add(ring[0]);
            g.Add((uint)((2 & 7) | ((ring.Length - 1) << 3)));
            foreach (var p in ring.Skip(1)) Add(p);
            g.Add((7 & 7) | (1 << 3));
        }
        return g;
    }

    private static List<uint> Commands(bool close, params (int X, int Y)[] pts)
    {
        var g = new List<uint> { (1 & 7) | (1 << 3) };
        int cx = 0, cy = 0;
        void Add((int X, int Y) p) { g.Add(ZigZag(p.X - cx)); g.Add(ZigZag(p.Y - cy)); cx = p.X; cy = p.Y; }
        Add(pts[0]);
        g.Add((uint)((2 & 7) | ((pts.Length - 1) << 3)));
        foreach (var p in pts.Skip(1)) Add(p);
        if (close) g.Add((7 & 7) | (1 << 3));
        return g;
    }

    private static uint ZigZag(int n) => (uint)((n << 1) ^ (n >> 31));

    private static void WriteVarint(Stream s, ulong v)
    {
        while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; }
        s.WriteByte((byte)v);
    }

    private static void WriteKey(Stream s, int field, int wire) => WriteVarint(s, (ulong)((field << 3) | wire));

    private static void WriteBytes(Stream s, int field, byte[] data)
    {
        WriteKey(s, field, 2);
        WriteVarint(s, (ulong)data.Length);
        s.Write(data);
    }

    private static void WriteString(Stream s, int field, string str) => WriteBytes(s, field, Encoding.UTF8.GetBytes(str));

    private static void WritePacked(Stream s, int field, List<uint> values)
    {
        var ms = new MemoryStream();
        foreach (var v in values) WriteVarint(ms, v);
        WriteBytes(s, field, ms.ToArray());
    }

}
