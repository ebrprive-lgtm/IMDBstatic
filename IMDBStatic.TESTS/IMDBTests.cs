using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Xunit;
using FluentAssertions;
using FluentAssertions.Execution;
namespace IMDBStatic.TESTS;

    public class IMDBTests
    {
        private static string CreateTempDb()
        {
            string path = Path.Combine(Path.GetTempPath(), "imdb_test_" + Guid.NewGuid().ToString("N") + ".db");
            // Create empty file so File.Exists succeeds before opening
            using (File.Create(path)) { }

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
CREATE TABLE title_basics(
  tconst TEXT PRIMARY KEY,
  titleType TEXT,
  primaryTitle TEXT,
  originalTitle TEXT
);
CREATE TABLE title_ratings(
  tconst TEXT PRIMARY KEY,
  averageRating TEXT,
  numVotes TEXT
);
INSERT INTO title_basics(tconst,titleType,primaryTitle,originalTitle) VALUES
 ('tt0000001','short','Movie One','Le Film Un'),
 ('tt0000002','movie','Second','Second Original');
INSERT INTO title_ratings(tconst,averageRating,numVotes) VALUES
 ('tt0000001','7.1','1234');
";
                    cmd.ExecuteNonQuery();
                }
            }
            return path;
        }

        [Fact]
        public void Get_ByExistingTConst_ReturnsData()
        {
            var db = CreateTempDb();
            try
            {
                IMDB.UseDatabase(db);
                var info = IMDB.Get("tt0000001");

                // Act + Assert
                using (new AssertionScope())
                {
                    info.Should().NotBeNull();
                    info.TConst.Should().Be("tt0000001");
                    info.PrimaryTitle.Should().Be("Movie One");
                    info.OriginalTitle.Should().Be("Le Film Un");
                    info.TitleType.Should().Be("short");

                    // Rating + aliases
                    info.AverageRating.Should().Be("7.1");
                    info.averageRating.Should().Be("7.1", "alias property should mirror AverageRating");
                    info.NumVotes.Should().Be("1234");
                    info.numVotes.Should().Be("1234", "alias property should mirror NumVotes");
                }
            }
            finally { TryDelete(db); }
        }

        [Fact]
        public void Get_ByMissingTConst_ReturnsShell()
        {
            var db = CreateTempDb();
            try
            {
                IMDB.UseDatabase(db);
                var info = IMDB.Get("tt9999999");
                using (new AssertionScope())
                {
                    info.TConst.Should().Be("tt9999999");
                    info.PrimaryTitle.Should().BeNull();
                    info.AverageRating.Should().BeNull();
                }
            }
            finally { TryDelete(db); }
        }

        [Fact]
        public void Cache_ReturnsSameInstanceOnRepeatedCalls()
        {
            var db = CreateTempDb();
            try
            {
                IMDB.UseDatabase(db);
                var a = IMDB.Get("tt0000001");
                var b = IMDB.Get("tt0000001");
                a.Should().BeSameAs(b);
            }
            finally { TryDelete(db); }
        }


        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

