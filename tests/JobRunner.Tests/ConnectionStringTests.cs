using JobRunner.Api.Data;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace JobRunner.Tests;

public class ConnectionStringTests
{
    [Fact]
    public void Normalize_converts_a_postgres_url_to_key_value_form()
    {
        var result = ConnectionString.Normalize("postgres://jobuser:s3cret@db.internal:5432/jobrunner");

        var builder = new NpgsqlConnectionStringBuilder(result);
        Assert.Equal("db.internal", builder.Host);
        Assert.Equal(5432, builder.Port);
        Assert.Equal("jobrunner", builder.Database);
        Assert.Equal("jobuser", builder.Username);
        Assert.Equal("s3cret", builder.Password);
    }

    [Fact]
    public void Normalize_uses_the_default_port_when_the_url_omits_it()
    {
        var builder = new NpgsqlConnectionStringBuilder(
            ConnectionString.Normalize("postgresql://u:p@db.internal/jobrunner"));

        Assert.Equal(5432, builder.Port);
    }

    [Fact]
    public void Normalize_decodes_an_encoded_password()
    {
        var builder = new NpgsqlConnectionStringBuilder(
            ConnectionString.Normalize("postgres://u:p%40ss%3Aword@host:5432/db"));

        Assert.Equal("p@ss:word", builder.Password);
    }

    [Fact]
    public void Normalize_keeps_sslmode_from_the_query_string()
    {
        var builder = new NpgsqlConnectionStringBuilder(
            ConnectionString.Normalize("postgres://u:p@host:5432/db?sslmode=require"));

        Assert.Equal(SslMode.Require, builder.SslMode);
    }

    [Fact]
    public void Normalize_leaves_a_plain_key_value_string_alone()
    {
        const string plain = "Host=localhost;Database=jobrunner;Username=postgres;Password=postgres";

        Assert.Equal(plain, ConnectionString.Normalize(plain));
    }

    [Fact]
    public void FromConfiguration_falls_back_to_DATABASE_URL_when_the_configured_value_is_a_placeholder()
    {
        var previous = Environment.GetEnvironmentVariable("DATABASE_URL");
        try
        {
            Environment.SetEnvironmentVariable("DATABASE_URL", "postgres://envuser:envpass@envhost:5432/envdb");

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = "Host=CHANGE_ME;Database=x"
                })
                .Build();

            var builder = new NpgsqlConnectionStringBuilder(ConnectionString.FromConfiguration(configuration));

            Assert.Equal("envhost", builder.Host);
            Assert.Equal("envdb", builder.Database);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DATABASE_URL", previous);
        }
    }

    [Fact]
    public void FromConfiguration_clamps_the_connection_pool()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Database=x;Maximum Pool Size=100"
            })
            .Build();

        var builder = new NpgsqlConnectionStringBuilder(ConnectionString.FromConfiguration(configuration));

        Assert.Equal(20, builder.MaxPoolSize);
    }

    [Fact]
    public void FromConfiguration_throws_when_nothing_is_configured()
    {
        var previous = Environment.GetEnvironmentVariable("DATABASE_URL");
        try
        {
            Environment.SetEnvironmentVariable("DATABASE_URL", null);

            var configuration = new ConfigurationBuilder().Build();

            Assert.Throws<InvalidOperationException>(() => ConnectionString.FromConfiguration(configuration));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DATABASE_URL", previous);
        }
    }
}
