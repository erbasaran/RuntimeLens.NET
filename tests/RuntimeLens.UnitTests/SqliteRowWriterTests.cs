using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using RuntimeLens.Storage.SQLite;
using Xunit;

namespace RuntimeLens.UnitTests;

public sealed class SqliteRowWriterTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public SqliteRowWriterTests()
    {
        _connection.Open();
        Execute("CREATE TABLE sample (id TEXT PRIMARY KEY, text TEXT NOT NULL, number INTEGER, real REAL NOT NULL, data BLOB NOT NULL, slot INTEGER);");
    }

    public void Dispose() => _connection.Dispose();

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private object?[] Read(string id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT text, number, real, data, slot FROM sample WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        reader.Read().Should().BeTrue();
        var values = new object[reader.FieldCount];
        reader.GetValues(values);
        return values;
    }

    [Fact]
    public void Rows_ShouldKeepTheirValues()
    {
        var longText = new string('x', 5000) + " Sipariş çözüldü – 漢字 😀";
        using (var writer = new SqliteRowWriter(_connection, "sample", replace: true, "id", "text", "number", "real", "data", "slot"))
        {
            writer.Text("long").Text(longText).Integer(long.MaxValue).Real(1.5).Blob([1, 0, 2]).Integer(7).WriteRow();
            writer.Text("empty").Text(null).Integer(null).Real(double.NaN).Blob([]).Integer(0).WriteRow();
            writer.Text("replaced").Text("old").Integer(1).Real(1).Blob([1]).Integer(1).WriteRow();
            writer.Text("replaced").Text("new").Integer(2).Real(2).Blob([2]).Integer(2).WriteRow();
        }

        Read("long").Should().BeEquivalentTo(new object[] { longText, long.MaxValue, 1.5, new byte[] { 1, 0, 2 }, 7L });
        Read("empty").Should().BeEquivalentTo(new object[] { string.Empty, DBNull.Value, 0.0, Array.Empty<byte>(), 0L });
        Read("replaced")[0].Should().Be("new");
    }

    [Fact]
    public void MissingLastColumn_ShouldIgnoreItsValue()
    {
        using (var writer = new SqliteRowWriter(_connection, "sample", replace: true, "id", "text", "number", "real", "data", null))
        {
            writer.Text("1").Text("a").Integer(1).Real(1).Blob([1]).Integer(99).WriteRow();
            writer.Text("2").Text("b").Integer(2).Real(2).Blob([2]).Integer(99).WriteRow();
        }

        Read("1")[4].Should().Be(DBNull.Value);
        Read("2")[0].Should().Be("b");
    }

    [Fact]
    public void Errors_ShouldBeReported()
    {
        using var writer = new SqliteRowWriter(_connection, "sample", replace: true, "id", "text");
        writer.Text("1");
        writer.Invoking(w => w.WriteRow()).Should().Throw<InvalidOperationException>();

        // The table requires values for the columns this statement does not contain.
        writer.Text("a").Invoking(w => w.WriteRow()).Should().Throw<SqliteException>();
        FluentActions.Invoking(() => new SqliteRowWriter(_connection, "missing", replace: true, "id")).Should().Throw<SqliteException>();
    }
}
