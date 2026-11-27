using Dapper;
using MySqlConnector;
using SuaveApi.Helpers;

namespace SuaveApi.Data;

public static class Db
{
    // Built with MySqlConnectionStringBuilder instead of string concatenation: the builder escapes
    // special characters in values, so a password containing ";" or "=" or quotes can no longer
    // break the connection string (that used to make the app crash on startup).
    public static string ConnectionString => new MySqlConnectionStringBuilder
    {
        Server = Config.DbHost,
        UserID = Config.DbUser,
        Password = Config.DbPassword,
        Database = Config.DbName,
        AllowPublicKeyRetrieval = true,
        SslMode = MySqlSslMode.Preferred,
        DateTimeKind = MySqlDateTimeKind.Utc
    }.ConnectionString;

    public static MySqlConnection Open()
    {
        var conn = new MySqlConnection(ConnectionString);
        conn.Open();
        return conn;
    }

    private record ColumnInfo(string column_type, string data_type);

    /// <summary>
    /// Direct port of ensureSchema() from server.js: brings an existing suave_db up to date with
    /// whatever columns this API expects, changing only what's actually out of date. Safe to run
    /// against the exact same database your Node server was using.
    /// </summary>
    public static async Task EnsureSchemaAsync()
    {
        using var db = Open();

        async Task<ColumnInfo?> GetColumn(string table, string column)
        {
            return await db.QueryFirstOrDefaultAsync<ColumnInfo>(
                @"SELECT COLUMN_TYPE AS column_type, DATA_TYPE AS data_type
                  FROM information_schema.COLUMNS
                  WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @table AND COLUMN_NAME = @column",
                new { db = Config.DbName, table, column });
        }

        async Task AddIfMissing(string table, string column, string definition)
        {
            if (await GetColumn(table, column) is null)
            {
                await db.ExecuteAsync($"ALTER TABLE {table} ADD COLUMN {column} {definition}");
                Console.WriteLine($"[DB] Added {table}.{column}");
            }
        }

        // users.role must accept 'osas'
        var role = await GetColumn("users", "role");
        if (role is not null && !role.column_type.Contains("'osas'"))
        {
            await db.ExecuteAsync("ALTER TABLE users MODIFY COLUMN role ENUM('student','adviser','admin','osas') NOT NULL DEFAULT 'student'");
            Console.WriteLine("[DB] users.role now accepts 'osas'");
        }

        // bookings.status must accept the two-step approval statuses (old ENUM silently stored blanks)
        var status = await GetColumn("bookings", "status");
        if (status is not null && status.data_type != "varchar")
        {
            await db.ExecuteAsync("ALTER TABLE bookings MODIFY COLUMN status VARCHAR(50) NOT NULL DEFAULT 'Under Review - OSAS'");
            Console.WriteLine("[DB] bookings.status converted to VARCHAR(50)");
        }
        var fixedRows = await db.ExecuteAsync(
            "UPDATE bookings SET status = 'Under Review - OSAS' WHERE status IS NULL OR status = '' OR status = 'Under Review'");
        if (fixedRows > 0)
            Console.WriteLine($"[DB] Reset {fixedRows} proposal(s) with a blank/legacy status to 'Under Review - OSAS'");

        // Columns used by proposals and post-event compliance
        await AddIfMissing("bookings", "start_time", "TIME NULL");
        await AddIfMissing("bookings", "end_time", "TIME NULL");
        await AddIfMissing("bookings", "rejection_reason", "TEXT NULL");
        await AddIfMissing("bookings", "resources_needed", "TEXT NULL");
        await AddIfMissing("bookings", "proposal_file", "VARCHAR(255) NULL");
        await AddIfMissing("bookings", "cleanliness_proof", "VARCHAR(255) NULL");
        await AddIfMissing("bookings", "cleanliness_photos", "TEXT NULL");
        await AddIfMissing("bookings", "resources_returned", "TINYINT(1) NOT NULL DEFAULT 0");
        await AddIfMissing("bookings", "compliance_submitted_at", "DATETIME NULL");
        await AddIfMissing("bookings", "equipment_checklist", "TEXT NULL");
        await AddIfMissing("bookings", "compliance_remarks", "TEXT NULL");
        await AddIfMissing("bookings", "compliance_verified_by", "INT NULL");
        await AddIfMissing("bookings", "compliance_verified_at", "DATETIME NULL");
        await AddIfMissing("bookings", "compliance_rejection_reason", "TEXT NULL");
        await AddIfMissing("bookings", "compliance_status", "VARCHAR(20) NOT NULL DEFAULT 'Pending'");

        var compliance = await GetColumn("bookings", "compliance_status");
        if (compliance is not null && compliance.data_type != "varchar")
        {
            await db.ExecuteAsync("ALTER TABLE bookings MODIFY COLUMN compliance_status VARCHAR(20) NOT NULL DEFAULT 'Pending'");
            await db.ExecuteAsync("UPDATE bookings SET compliance_status = 'Pending' WHERE compliance_status IN ('N/A', '')");
            Console.WriteLine("[DB] bookings.compliance_status converted to VARCHAR(20)");
        }

        await AddIfMissing("users", "token_version", "INT NOT NULL DEFAULT 0");

        var hadEmailVerified = await GetColumn("users", "email_verified_at") is not null;
        await AddIfMissing("users", "email_verified_at", "DATETIME NULL");
        await AddIfMissing("users", "email_verify_hash", "VARCHAR(64) NULL");
        await AddIfMissing("users", "email_verify_expires", "DATETIME NULL");
        if (!hadEmailVerified)
        {
            await db.ExecuteAsync("UPDATE users SET email_verified_at = COALESCE(created_at, NOW()) WHERE email_verified_at IS NULL");
            Console.WriteLine("[DB] Existing accounts marked as already verified (one-time migration).");
        }

        await db.ExecuteAsync(@"
            CREATE TABLE IF NOT EXISTS survey_responses (
                id INT AUTO_INCREMENT PRIMARY KEY,
                user_id INT NOT NULL UNIQUE,
                sus_answers TEXT NOT NULL,
                fs_answers TEXT NOT NULL,
                sus_score DECIMAL(5,1) NOT NULL,
                functional_score DECIMAL(5,1) NOT NULL,
                created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                FOREIGN KEY (user_id) REFERENCES users(id) ON DELETE CASCADE
            )");
    }
}