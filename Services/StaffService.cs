using Microsoft.AspNetCore.Identity;
using MySqlConnector;
using SriSakthiLodge_API.DB;
using SriSakthiLodge_API.Model;
using System.Data;

namespace SriSakthiLodge_API.Services
{
    public class StaffService
    {
        private readonly DbConnection _dbFactory;
        private readonly IPasswordHasher<object> _passwordHasher;

        public StaffService(DbConnection dbFactory, IPasswordHasher<object> passwordHasher)
        {
            _dbFactory = dbFactory;
            _passwordHasher = passwordHasher;
        }

        public async Task<List<StaffMember>> GetAllAsync()
        {
            var list = new List<StaffMember>();
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();
            using var cmd = new MySqlCommand("sp_Staff_GetAll", conn) { CommandType = CommandType.StoredProcedure };
            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new StaffMember
                {
                    Id = r.GetInt32("Id"),
                    Username = r.GetString("Username"),
                    Name = r.GetString("Name"),
                    Role = r.GetString("Role"),
                    IsActive = r.GetBoolean("IsActive"),
                    CreatedAt = r.GetDateTime("CreatedAt")
                });
            }
            return list;
        }

        public async Task<int?> CreateAsync(CreateStaffRequest req, int createdByUserId)
        {
            var passwordHash = _passwordHasher.HashPassword(new object(), req.Password);
            var role = string.IsNullOrWhiteSpace(req.Role) ? "owner" : req.Role;
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();
            using var cmd = new MySqlCommand("sp_Staff_Create", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Username", req.Username.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("p_PasswordHash", passwordHash);
            cmd.Parameters.AddWithValue("p_Name", req.Name.Trim());
            cmd.Parameters.AddWithValue("p_Role", role);
            var res = await cmd.ExecuteScalarAsync();
            return res != null && int.TryParse(res.ToString(), out int id) ? id : null;
        }

        public async Task<bool> UpdateAsync(int id, UpdateStaffRequest req, int updatedByUserId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            var setClauses = new List<string>();
            using var cmd = new MySqlCommand();
            cmd.Connection = conn;
            cmd.Parameters.AddWithValue("@Id", id);

            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                setClauses.Add("Name = @Name");
                cmd.Parameters.AddWithValue("@Name", req.Name.Trim());
            }
            if (!string.IsNullOrWhiteSpace(req.Username))
            {
                setClauses.Add("Username = @Username");
                cmd.Parameters.AddWithValue("@Username", req.Username.Trim().ToLowerInvariant());
            }
            if (!string.IsNullOrWhiteSpace(req.Password))
            {
                var passwordHash = _passwordHasher.HashPassword(new object(), req.Password);
                setClauses.Add("PasswordHash = @PasswordHash");
                cmd.Parameters.AddWithValue("@PasswordHash", passwordHash);
            }
            if (req.IsActive.HasValue)
            {
                setClauses.Add("IsActive = @IsActive");
                cmd.Parameters.AddWithValue("@IsActive", req.IsActive.Value ? 1 : 0);
            }
            if (!string.IsNullOrWhiteSpace(req.Role))
            {
                setClauses.Add("Role = @Role");
                cmd.Parameters.AddWithValue("@Role", req.Role.Trim().ToLowerInvariant());
            }

            if (setClauses.Count == 0) return true;

            setClauses.Add("UpdatedAt = NOW()");
            cmd.CommandText = $"UPDATE Users SET {string.Join(", ", setClauses)} WHERE Id = @Id";

            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<bool> DeleteAsync(int id, int currentUserId)
        {
            if (id == currentUserId) return false;
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using (var cmdToken = new MySqlCommand("DELETE FROM RefreshTokens WHERE UserId = @UserId", conn))
            {
                cmdToken.Parameters.AddWithValue("@UserId", id);
                await cmdToken.ExecuteNonQueryAsync();
            }

            using var cmd = new MySqlCommand("DELETE FROM Users WHERE Id = @Id", conn);
            cmd.Parameters.AddWithValue("@Id", id);
            return await cmd.ExecuteNonQueryAsync() > 0;
        }
    }
}

