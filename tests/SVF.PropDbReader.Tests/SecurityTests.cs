using System.IO.Compression;
using APSToolkit;
using Microsoft.Data.Sqlite;

namespace SVF.PropDbReader.Tests;

public class SecurityTests
{
    [Fact]
    public void GetCacheFileName_DiffersForUrnsThatDifferOnlyInCase()
    {
        Assert.NotEqual(DbDownloader.GetCacheFileName("dXJuOmFi"), DbDownloader.GetCacheFileName("dXJuOmFI"));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/etc/passwd")]
    public void ResolveInside_RejectsPathsOutsideTheFolder(string relative)
    {
        var folder = Path.Combine(Path.GetTempPath(), "svf-root");
        Assert.Throws<InvalidDataException>(() => Derivatives.ResolveInside(folder, relative));
    }

    [Fact]
    public void ResolveInside_AllowsNestedPaths()
    {
        var folder = Path.Combine(Path.GetTempPath(), "svf-root");
        var result = Derivatives.ResolveInside(folder, "a/b.pack");
        Assert.StartsWith(Path.GetFullPath(folder), result);
    }

    [Fact]
    public void DecompressBuffer_StopsAtTheSizeLimit()
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(new byte[200_000]);

        Assert.Equal(200_000, PackFileReader.DecompressBuffer(compressed.ToArray()).Length);
        Assert.Throws<InvalidDataException>(() => PackFileReader.DecompressBuffer(compressed.ToArray(), 100_000));
    }

    [Fact]
    public async Task GetMergedPropertiesAsync_TerminatesOnAParentCycle()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cycle;{Guid.NewGuid():N}.sdb");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        try
        {
            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = @"
                    CREATE TABLE _objects_id (id INTEGER PRIMARY KEY);
                    CREATE TABLE _objects_attr (id INTEGER PRIMARY KEY, category TEXT, display_name TEXT);
                    CREATE TABLE _objects_val (id INTEGER PRIMARY KEY, value);
                    CREATE TABLE _objects_eav (entity_id INTEGER, attribute_id INTEGER, value_id INTEGER);
                    INSERT INTO _objects_id VALUES (1), (2);
                    INSERT INTO _objects_attr VALUES (1, '__parent__', '');
                    INSERT INTO _objects_val VALUES (1, 2), (2, 1);
                    INSERT INTO _objects_eav VALUES (1, 1, 1), (2, 1, 2);";
                command.ExecuteNonQuery();
            }

            using var reader = new PropDbReader(path);
            var properties = await reader.GetMergedPropertiesAsync(1);

            Assert.Equal(2L, properties["__parent___"]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
