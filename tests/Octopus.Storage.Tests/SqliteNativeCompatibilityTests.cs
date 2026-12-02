using Microsoft.Data.Sqlite;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class SqliteNativeCompatibilityTests
{
    [Fact]
    public void Bundled_sqlite_is_the_patched_glibc_compatible_build()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "select sqlite_version()";

        Assert.Equal("3.54.0", command.ExecuteScalar());
    }
}
