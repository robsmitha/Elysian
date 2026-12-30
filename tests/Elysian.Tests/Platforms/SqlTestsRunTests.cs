using Microsoft.Data.SqlClient;

namespace Elysian.Tests.Platforms
{
    /// <summary>
    /// The tests named *SqlTests need a real SQL Server and pass without doing anything when
    /// ELYSIAN_TEST_SQL names none, so a developer without one is not held up. Where a database is expected (CI
    /// sets ELYSIAN_TEST_SQL_REQUIRED), a run that has none is a failure, not a quiet pass: several of those
    /// tests went stale unnoticed because nothing ran them.
    /// </summary>
    public class SqlTestsRunTests
    {
        [Fact]
        public void Where_a_database_is_expected_there_is_one_and_it_answers()
        {
            if (Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL_REQUIRED") is not ("1" or "true"))
            {
                return;
            }

            var server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");
            Assert.False(string.IsNullOrWhiteSpace(server), "ELYSIAN_TEST_SQL_REQUIRED is set, and ELYSIAN_TEST_SQL names no server: the real-database tests would pass without running.");

            using var connection = new SqlConnection(server);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            Assert.Equal(1, command.ExecuteScalar());
        }
    }
}
