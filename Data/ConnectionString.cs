using Npgsql;

namespace JobRunner.Api.Data;

public static class ConnectionString
{
    /// <summary>
    /// Resolves the database connection. Prefers ConnectionStrings:Default (what the app already
    /// used), falls back to DATABASE_URL, and converts the postgres:// URL that a managed host
    /// hands to a service into the key=value form Npgsql wants.
    /// </summary>
    public static string FromConfiguration(IConfiguration configuration)
    {
        var configured = configuration.GetConnectionString("Default");

        var usable = !string.IsNullOrWhiteSpace(configured)
                     && !configured.Contains("CHANGE_ME", StringComparison.Ordinal);

        var raw = usable ? configured : Environment.GetEnvironmentVariable("DATABASE_URL");

        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                "No database configured. Set ConnectionStrings__Default or DATABASE_URL.");

        // A free managed database caps its connections, and this app opens one per worker loop
        // plus one per heartbeat. Clamping the pool keeps a small instance well inside that cap.
        var builder = new NpgsqlConnectionStringBuilder(Normalize(raw));
        if (builder.MaxPoolSize > 20)
            builder.MaxPoolSize = 20;

        return builder.ConnectionString;
    }

    public static string Normalize(string value)
    {
        var text = value.Trim();

        var isUrl = text.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
                    || text.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase);

        if (!isUrl)
            return text;

        var uri = new Uri(text);
        var userInfo = uri.UserInfo.Split(':', 2);

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort ? 5432 : uri.Port,
            Database = uri.AbsolutePath.TrimStart('/'),
            Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : "postgres",
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : ""
        };

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var raw = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";

            // Managed hosts add ?sslmode=require for the external address. Anything else in the
            // query string is left alone rather than guessed at.
            if (key.Equals("sslmode", StringComparison.OrdinalIgnoreCase))
                builder["sslmode"] = raw;
        }

        return builder.ConnectionString;
    }
}
