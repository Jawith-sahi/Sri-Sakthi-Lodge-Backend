using MySqlConnector;
using SriSakthiLodge_API.DB;
using SriSakthiLodge_API.Model;
using System.Data;

namespace SriSakthiLodge_API.Services
{
    public class ContentService
    {
        private readonly DbConnection _dbFactory;
        public ContentService(DbConnection dbFactory) => _dbFactory = dbFactory;

        private static async Task EnsureTableAsync(MySqlConnection conn)
        {
            try
            {
                using var cmd = new MySqlCommand(@"
                    CREATE TABLE IF NOT EXISTS SiteContent (
                        Id INT AUTO_INCREMENT PRIMARY KEY,
                        ContentKey VARCHAR(100) NOT NULL UNIQUE,
                        ValueJson LONGTEXT NOT NULL,
                        IsDraft TINYINT(1) NOT NULL DEFAULT 0,
                        UpdatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
                        UpdatedBy VARCHAR(100) NULL
                    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;", conn);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { }
        }

        public async Task<string> GetPublicAsync()
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();
            await EnsureTableAsync(conn);

            try
            {
                using var cmd = new MySqlCommand("sp_Content_Get_Public", conn) { CommandType = CommandType.StoredProcedure };
                var res = await cmd.ExecuteScalarAsync();
                if (res != null) return res.ToString() ?? "{}";
            }
            catch
            {
                // Direct query fallback
                try
                {
                    using var directCmd = new MySqlCommand("SELECT ValueJson FROM SiteContent WHERE ContentKey = 'main' LIMIT 1;", conn);
                    var res = await directCmd.ExecuteScalarAsync();
                    if (res != null) return res.ToString() ?? "{}";
                }
                catch
                {
                    using var lowerCmd = new MySqlCommand("SELECT ValueJson FROM sitecontent WHERE ContentKey = 'main' LIMIT 1;", conn);
                    var res = await lowerCmd.ExecuteScalarAsync();
                    if (res != null) return res.ToString() ?? "{}";
                }
            }
            return "{}";
        }

        public async Task<string> GetAdminAsync()
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();
            await EnsureTableAsync(conn);

            try
            {
                using var cmd = new MySqlCommand("sp_Content_Get_Admin", conn) { CommandType = CommandType.StoredProcedure };
                var res = await cmd.ExecuteScalarAsync();
                if (res != null) return res.ToString() ?? "{}";
            }
            catch
            {
                // Direct query fallback
                try
                {
                    using var directCmd = new MySqlCommand("SELECT ValueJson FROM SiteContent WHERE ContentKey = 'main' LIMIT 1;", conn);
                    var res = await directCmd.ExecuteScalarAsync();
                    if (res != null) return res.ToString() ?? "{}";
                }
                catch
                {
                    using var lowerCmd = new MySqlCommand("SELECT ValueJson FROM sitecontent WHERE ContentKey = 'main' LIMIT 1;", conn);
                    var res = await lowerCmd.ExecuteScalarAsync();
                    if (res != null) return res.ToString() ?? "{}";
                }
            }
            return "{}";
        }

        public async Task<bool> UpdateAsync(UpdateContentRequest req, string username)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();
            await EnsureTableAsync(conn);

            var key = string.IsNullOrWhiteSpace(req.ContentKey) ? "main" : req.ContentKey;
            var json = req.ValueJson ?? "{}";
            var user = string.IsNullOrWhiteSpace(username) ? "admin" : username;

            try
            {
                using var cmd = new MySqlCommand("sp_Content_Update", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("p_ContentKey", key);
                cmd.Parameters.AddWithValue("p_ValueJson", json);
                cmd.Parameters.AddWithValue("p_UpdatedBy", user);
                return await cmd.ExecuteNonQueryAsync() > 0;
            }
            catch
            {
                // Direct query fallback
                try
                {
                    using var directCmd = new MySqlCommand(@"
                        INSERT INTO SiteContent (ContentKey, ValueJson, IsDraft, UpdatedBy)
                        VALUES (@k, @v, 1, @u)
                        ON DUPLICATE KEY UPDATE ValueJson = @v, IsDraft = 1, UpdatedBy = @u, UpdatedAt = NOW();", conn);
                    directCmd.Parameters.AddWithValue("@k", key);
                    directCmd.Parameters.AddWithValue("@v", json);
                    directCmd.Parameters.AddWithValue("@u", user);
                    return await directCmd.ExecuteNonQueryAsync() > 0;
                }
                catch
                {
                    using var lowerCmd = new MySqlCommand(@"
                        INSERT INTO sitecontent (ContentKey, ValueJson, IsDraft, UpdatedBy)
                        VALUES (@k, @v, 1, @u)
                        ON DUPLICATE KEY UPDATE ValueJson = @v, IsDraft = 1, UpdatedBy = @u, UpdatedAt = NOW();", conn);
                    lowerCmd.Parameters.AddWithValue("@k", key);
                    lowerCmd.Parameters.AddWithValue("@v", json);
                    lowerCmd.Parameters.AddWithValue("@u", user);
                    return await lowerCmd.ExecuteNonQueryAsync() > 0;
                }
            }
        }

        public async Task<bool> PublishAsync(string username)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();
            await EnsureTableAsync(conn);

            var user = string.IsNullOrWhiteSpace(username) ? "admin" : username;

            try
            {
                using var cmd = new MySqlCommand("sp_Content_Publish", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("p_UpdatedBy", user);
                return await cmd.ExecuteNonQueryAsync() > 0;
            }
            catch
            {
                // Direct query fallback
                try
                {
                    using var directCmd = new MySqlCommand("UPDATE SiteContent SET IsDraft = 0, UpdatedBy = @u, UpdatedAt = NOW() WHERE ContentKey = 'main';", conn);
                    directCmd.Parameters.AddWithValue("@u", user);
                    return await directCmd.ExecuteNonQueryAsync() > 0;
                }
                catch
                {
                    using var lowerCmd = new MySqlCommand("UPDATE sitecontent SET IsDraft = 0, UpdatedBy = @u, UpdatedAt = NOW() WHERE ContentKey = 'main';", conn);
                    lowerCmd.Parameters.AddWithValue("@u", user);
                    return await lowerCmd.ExecuteNonQueryAsync() > 0;
                }
            }
        }
    }
}

