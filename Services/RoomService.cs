using MySqlConnector;
using SriSakthiLodge_API.DB;
using SriSakthiLodge_API.Model;
using System.Data;
using System.Text.Json;

namespace SriSakthiLodge_API.Services
{
    public class RoomService
    {
        private readonly DbConnection _dbFactory;
        private readonly ILogger<RoomService> _logger;

        public RoomService(DbConnection dbFactory, ILogger<RoomService> logger)
        {
            _dbFactory = dbFactory;
            _logger = logger;
        }

        /// <summary>
        /// Cleans up orphan room units / slugs from soft-deleted rooms and ensures active rooms
        /// have their physical room units provisioned and synchronized.
        /// </summary>
        private async Task EnsureRoomUnitsSyncedAsync(MySqlConnection conn)
        {
            try
            {
                // 1. Release slugs of soft-deleted rooms so they never clash
                using (var cleanDeletedCmd = new MySqlCommand(
                    "UPDATE Rooms SET Slug = CONCAT(Slug, '-deleted-', Id, '-', UNIX_TIMESTAMP()) WHERE IsDeleted = 1 AND Slug NOT LIKE '%-deleted-%'", conn))
                {
                    await cleanDeletedCmd.ExecuteNonQueryAsync();
                }

                // 2. Clean orphan RoomUnits from soft-deleted rooms so room numbers are free
                using (var cleanUnitsCmd = new MySqlCommand(
                    "DELETE ru FROM RoomUnits ru INNER JOIN Rooms r ON r.Id = ru.RoomId WHERE r.IsDeleted = 1", conn))
                {
                    await cleanUnitsCmd.ExecuteNonQueryAsync();
                }

                // 3. Find active rooms that currently have 0 rows in RoomUnits
                var missingUnitsRooms = new List<(int Id, string Slug, string NameEn, int TotalUnits)>();
                using (var checkCmd = new MySqlCommand(
                    @"SELECT r.Id, r.Slug, r.NameEn, r.TotalUnits 
                      FROM Rooms r 
                      WHERE r.IsDeleted = 0 
                        AND NOT EXISTS (SELECT 1 FROM RoomUnits ru WHERE ru.RoomId = r.Id AND ru.IsActive = 1)", conn))
                {
                    using var r = await checkCmd.ExecuteReaderAsync();
                    while (await r.ReadAsync())
                    {
                        missingUnitsRooms.Add((
                            r.GetInt32("Id"),
                            r.GetString("Slug"),
                            r.GetString("NameEn"),
                            r.GetInt32("TotalUnits")
                        ));
                    }
                }

                if (missingUnitsRooms.Count > 0)
                {
                    // Fetch all currently used room numbers across active rooms to prevent collision
                    var usedNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    using (var usedCmd = new MySqlCommand("SELECT RoomNumber FROM RoomUnits", conn))
                    {
                        using var r = await usedCmd.ExecuteReaderAsync();
                        while (await r.ReadAsync())
                        {
                            usedNumbers.Add(r.GetString("RoomNumber"));
                        }
                    }

                    foreach (var rm in missingUnitsRooms)
                    {
                        var targetCount = rm.TotalUnits > 0 && rm.TotalUnits < 999 ? rm.TotalUnits : 4;
                        var candidateNumbers = new List<string>();

                        if (rm.Id == 8 || rm.Slug.Contains("single"))
                        {
                            // Single Bed Room matches physical units 301..304
                            candidateNumbers = new List<string> { "301", "302", "303", "304" };
                        }
                        else if (rm.Id == 9 || rm.Slug.Contains("double"))
                        {
                            // Double Bed Room matches physical units 201..205
                            candidateNumbers = new List<string> { "201", "202", "203", "204", "205" };
                        }
                        else
                        {
                            var floorStarts = new int[] { 101, 201, 301, 401, 501, 601, 701 };
                            foreach (var start in floorStarts)
                            {
                                var testRange = Enumerable.Range(start, targetCount).Select(n => n.ToString()).ToList();
                                if (!testRange.Any(n => usedNumbers.Contains(n)))
                                {
                                    candidateNumbers = testRange;
                                    break;
                                }
                            }
                            if (candidateNumbers.Count == 0)
                            {
                                candidateNumbers = Enumerable.Range(rm.Id * 100 + 1, targetCount).Select(n => n.ToString()).ToList();
                            }
                        }

                        foreach (var n in candidateNumbers) usedNumbers.Add(n);
                        await SyncRoomUnitsAsync(conn, rm.Id, candidateNumbers, targetCount);
                    }
                }

                // 4. Auto-heal broken/missing room photos for active rooms so "Photo coming soon" never happens
                try
                {
                    using (var createTableCmd = new MySqlCommand(@"
                        CREATE TABLE IF NOT EXISTS UploadedFiles (
                            FileName VARCHAR(255) PRIMARY KEY,
                            ContentType VARCHAR(100),
                            FileData LONGBLOB,
                            CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
                        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;", conn))
                    {
                        await createTableCmd.ExecuteNonQueryAsync();
                    }

                    using (var update1Cmd = new MySqlCommand(@"
                        UPDATE RoomImages 
                        SET Url = '/uploads/221e2a50-e06a-46e9-adc0-781413bd7f5d_1 bed.jpeg',
                            AltEn = 'Single Bed Room',
                            AltTa = 'ஒற்றை படுக்கை அறை'
                        WHERE RoomId = 8 AND (Url LIKE '%WhatsApp%' OR Url LIKE '%placeholder%' OR Url = '' OR Url IS NULL);", conn))
                    {
                        await update1Cmd.ExecuteNonQueryAsync();
                    }

                    using (var update2Cmd = new MySqlCommand(@"
                        UPDATE RoomImages 
                        SET Url = '/uploads/22b98666-6742-4733-b7d2-ffee98102a37_2 bed.jpeg',
                            AltEn = 'Double Bed Room',
                            AltTa = 'இரட்டை படுக்கை அறை'
                        WHERE RoomId = 9 AND (Url LIKE '%WhatsApp%' OR Url LIKE '%placeholder%' OR Url = '' OR Url IS NULL);", conn))
                    {
                        await update2Cmd.ExecuteNonQueryAsync();
                    }

                    using (var insert1Cmd = new MySqlCommand(@"
                        INSERT INTO RoomImages (RoomId, Url, AltEn, AltTa, SortOrder)
                        SELECT 8, '/uploads/221e2a50-e06a-46e9-adc0-781413bd7f5d_1 bed.jpeg', 'Single Bed Room', 'ஒற்றை படுக்கை அறை', 0
                        FROM DUAL WHERE NOT EXISTS (SELECT 1 FROM RoomImages WHERE RoomId = 8);", conn))
                    {
                        await insert1Cmd.ExecuteNonQueryAsync();
                    }

                    using (var insert2Cmd = new MySqlCommand(@"
                        INSERT INTO RoomImages (RoomId, Url, AltEn, AltTa, SortOrder)
                        SELECT 9, '/uploads/22b98666-6742-4733-b7d2-ffee98102a37_2 bed.jpeg', 'Double Bed Room', 'இரட்டை படுக்கை அறை', 0
                        FROM DUAL WHERE NOT EXISTS (SELECT 1 FROM RoomImages WHERE RoomId = 9);", conn))
                    {
                        await insert2Cmd.ExecuteNonQueryAsync();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Photo auto-heal error");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "EnsureRoomUnitsSyncedAsync warning");
            }
        }

        /// <summary>
        /// Directly synchronizes physical room units for a specific room ID using robust parameterized queries
        /// with ON DUPLICATE KEY UPDATE so old references or duplicate collisions never fail.
        /// </summary>
        private async Task SyncRoomUnitsAsync(MySqlConnection conn, int roomId, List<string>? roomNumbers, int totalUnits)
        {
            try
            {
                // Clear any units held by soft-deleted rooms
                using (var cleanCmd = new MySqlCommand(
                    "DELETE ru FROM RoomUnits ru INNER JOIN Rooms r ON r.Id = ru.RoomId WHERE r.IsDeleted = 1", conn))
                {
                    await cleanCmd.ExecuteNonQueryAsync();
                }

                var cleanList = (roomNumbers ?? new List<string>())
                    .Select(s => s?.Trim() ?? "")
                    .Where(s => !string.IsNullOrEmpty(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // If empty but totalUnits > 0, generate fallback sequential units
                if (cleanList.Count == 0 && totalUnits > 0 && totalUnits < 999)
                {
                    var startNum = roomId == 8 ? 301 : roomId == 9 ? 201 : (roomId * 100 + 1);
                    cleanList = Enumerable.Range(startNum, totalUnits).Select(n => n.ToString()).ToList();
                }

                // Upsert each room number
                foreach (var num in cleanList)
                {
                    var floor = "Ground Floor";
                    if (num.StartsWith("1")) floor = "1st Floor";
                    else if (num.StartsWith("2")) floor = "2nd Floor";
                    else if (num.StartsWith("3")) floor = "3rd Floor";
                    else if (num.StartsWith("4")) floor = "4th Floor";
                    else if (num.StartsWith("5")) floor = "5th Floor";

                    using var upsertCmd = new MySqlCommand(@"
                        INSERT INTO RoomUnits (RoomId, RoomNumber, Floor, IsActive)
                        VALUES (@roomId, @num, @floor, 1)
                        ON DUPLICATE KEY UPDATE RoomId = @roomId, Floor = @floor, IsActive = 1;", conn);
                    upsertCmd.Parameters.AddWithValue("@roomId", roomId);
                    upsertCmd.Parameters.AddWithValue("@num", num);
                    upsertCmd.Parameters.AddWithValue("@floor", floor);
                    await upsertCmd.ExecuteNonQueryAsync();
                }

                // Delete any room units for this room that are no longer in the list
                if (cleanList.Count > 0)
                {
                    var paramNames = new List<string>();
                    using var delCmd = new MySqlCommand();
                    delCmd.Connection = conn;
                    for (int i = 0; i < cleanList.Count; i++)
                    {
                        var pName = $"@p{i}";
                        paramNames.Add(pName);
                        delCmd.Parameters.AddWithValue(pName, cleanList[i]);
                    }
                    delCmd.CommandText = $"DELETE FROM RoomUnits WHERE RoomId = {roomId} AND RoomNumber NOT IN ({string.Join(",", paramNames)})";
                    await delCmd.ExecuteNonQueryAsync();
                }

                // Keep TotalUnits count in sync
                using (var updateUnitsCmd = new MySqlCommand(
                    "UPDATE Rooms SET TotalUnits = (SELECT COUNT(*) FROM RoomUnits WHERE RoomId = @roomId AND IsActive = 1) WHERE Id = @roomId AND TotalUnits < 999", conn))
                {
                    updateUnitsCmd.Parameters.AddWithValue("@roomId", roomId);
                    await updateUnitsCmd.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to sync room units for roomId: {RoomId}", roomId);
            }
        }

        public async Task<List<Room>> GetAllPublicAsync()
        {
            var rooms = new List<Room>();
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            await EnsureRoomUnitsSyncedAsync(conn);

            using (var cmd = new MySqlCommand("sp_Rooms_GetAll_Public", conn) { CommandType = CommandType.StoredProcedure })
            {
                using var r = await cmd.ExecuteReaderAsync();

                while (await r.ReadAsync())
                {
                    rooms.Add(ReadRoom(r));
                }

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        var roomId = r.GetInt32("RoomId");
                        var room = rooms.FirstOrDefault(x => x.Id == roomId);
                        if (room != null)
                        {
                            room.Images.Add(new RoomImage
                            {
                                Id = r.GetInt32("Id"),
                                Url = r.GetString("Url"),
                                Alt = new LocalizedString
                                {
                                    En = r.IsDBNull("AltEn") ? "" : r.GetString("AltEn"),
                                    Ta = r.IsDBNull("AltTa") ? "" : r.GetString("AltTa")
                                },
                                SortOrder = r.GetInt32("SortOrder")
                            });
                        }
                    }
                }

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        var roomId = r.GetInt32("RoomId");
                        var room = rooms.FirstOrDefault(x => x.Id == roomId);
                        if (room != null)
                        {
                            room.Amenities.Add(new RoomAmenity
                            {
                                Key = r.GetString("AmenityKey"),
                                Label = new LocalizedString
                                {
                                    En = r.GetString("LabelEn"),
                                    Ta = r.GetString("LabelTa")
                                }
                            });
                        }
                    }
                }
            }

            // Populate room numbers for all public rooms
            if (rooms.Count > 0)
            {
                var roomIds = string.Join(",", rooms.Select(x => x.Id));
                using var unitsCmd = new MySqlCommand(
                    $"SELECT RoomId, RoomNumber FROM RoomUnits WHERE RoomId IN ({roomIds}) AND IsActive = 1 ORDER BY CAST(RoomNumber AS UNSIGNED), RoomNumber ASC",
                    conn);
                using var unitsReader = await unitsCmd.ExecuteReaderAsync();
                var dict = rooms.ToDictionary(x => x.Id, x => x.RoomNumbers);
                while (await unitsReader.ReadAsync())
                {
                    var roomId = unitsReader.GetInt32("RoomId");
                    var num = unitsReader.GetString("RoomNumber");
                    if (dict.TryGetValue(roomId, out var list))
                    {
                        list.Add(num);
                    }
                }
            }

            return rooms;
        }

        public async Task<Room?> GetBySlugAsync(string slug)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            await EnsureRoomUnitsSyncedAsync(conn);

            Room? room = null;
            using (var cmd = new MySqlCommand("sp_Rooms_GetBySlug", conn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("p_Slug", slug);

                using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return null;

                room = ReadRoom(r);

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        room.Images.Add(new RoomImage
                        {
                            Id = r.GetInt32("Id"),
                            Url = r.GetString("Url"),
                            Alt = new LocalizedString
                            {
                                En = r.IsDBNull("AltEn") ? "" : r.GetString("AltEn"),
                                Ta = r.IsDBNull("AltTa") ? "" : r.GetString("AltTa")
                            },
                            SortOrder = r.GetInt32("SortOrder")
                        });
                    }
                }

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        room.Amenities.Add(new RoomAmenity
                        {
                            Key = r.GetString("AmenityKey"),
                            Label = new LocalizedString
                            {
                                En = r.GetString("LabelEn"),
                                Ta = r.GetString("LabelTa")
                            }
                        });
                    }
                }
            }

            if (room != null)
            {
                using var unitsCmd = new MySqlCommand(
                    "SELECT RoomNumber FROM RoomUnits WHERE RoomId = @roomId AND IsActive = 1 ORDER BY CAST(RoomNumber AS UNSIGNED), RoomNumber ASC",
                    conn);
                unitsCmd.Parameters.AddWithValue("@roomId", room.Id);
                using var unitsReader = await unitsCmd.ExecuteReaderAsync();
                while (await unitsReader.ReadAsync())
                {
                    room.RoomNumbers.Add(unitsReader.GetString("RoomNumber"));
                }
            }

            return room;
        }

        public async Task<List<AvailableRoom>> CheckAvailabilityAsync(RoomAvailabilityRequest req)
        {
            var list = new List<AvailableRoom>();
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            await EnsureRoomUnitsSyncedAsync(conn);

            using (var cmd = new MySqlCommand("sp_Rooms_CheckAvailability", conn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("p_CheckIn", req.CheckIn);
                cmd.Parameters.AddWithValue("p_CheckOut", req.CheckOut);
                cmd.Parameters.AddWithValue("p_Adults", req.Adults);
                cmd.Parameters.AddWithValue("p_Children", req.Children);
                cmd.Parameters.AddWithValue("p_Rooms", req.Rooms);

                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    var allUnitsRaw = "";
                    var availUnitsRaw = "";
                    var bookedUnitsRaw = "";
                    var blockedUnitsRaw = "";
                    try
                    {
                        var ordAll = r.GetOrdinal("AllRoomNumbers");
                        if (ordAll >= 0 && !r.IsDBNull(ordAll)) allUnitsRaw = r.GetString(ordAll);
                    }
                    catch { }

                    try
                    {
                        var ordAvail = r.GetOrdinal("AvailableRoomNumbers");
                        if (ordAvail >= 0 && !r.IsDBNull(ordAvail)) availUnitsRaw = r.GetString(ordAvail);
                    }
                    catch { }

                    try
                    {
                        var ordBooked = r.GetOrdinal("BookedRoomNumbers");
                        if (ordBooked >= 0 && !r.IsDBNull(ordBooked)) bookedUnitsRaw = r.GetString(ordBooked);
                    }
                    catch { }

                    try
                    {
                        var ordBlocked = r.GetOrdinal("BlockedRoomNumbers");
                        if (ordBlocked >= 0 && !r.IsDBNull(ordBlocked)) blockedUnitsRaw = r.GetString(ordBlocked);
                    }
                    catch { }

                    list.Add(new AvailableRoom
                    {
                        Id = r.GetInt32("Id"),
                        Slug = r.GetString("Slug"),
                        Name = new LocalizedString { En = r.GetString("NameEn"), Ta = r.GetString("NameTa") },
                        ShortDescription = new LocalizedString
                        {
                            En = r.IsDBNull(r.GetOrdinal("ShortDescEn")) ? "" : r.GetString("ShortDescEn"),
                            Ta = r.IsDBNull(r.GetOrdinal("ShortDescTa")) ? "" : r.GetString("ShortDescTa")
                        },
                        IsAc = r.GetBoolean("IsAc"),
                        MaxOccupancy = r.GetInt32("MaxOccupancy"),
                        ImageUrl = r.IsDBNull(r.GetOrdinal("ImageUrl")) ? null : r.GetString("ImageUrl"),
                        PricePerNight = r.GetDecimal("PricePerNight"),
                        TaxPercent = r.IsDBNull(r.GetOrdinal("TaxPercent")) ? null : r.GetDecimal("TaxPercent"),
                        AvailableUnits = r.GetInt32("AvailableUnits"),
                        Currency = r.GetString("Currency"),
                        AllRoomNumbers = !string.IsNullOrWhiteSpace(allUnitsRaw)
                            ? allUnitsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                            : new List<string>(),
                        AvailableRoomNumbers = !string.IsNullOrWhiteSpace(availUnitsRaw)
                            ? availUnitsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                            : new List<string>(),
                        BookedRoomNumbers = !string.IsNullOrWhiteSpace(bookedUnitsRaw)
                            ? bookedUnitsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                            : new List<string>(),
                        BlockedRoomNumbers = !string.IsNullOrWhiteSpace(blockedUnitsRaw)
                            ? blockedUnitsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
                            : new List<string>()
                    });
                }
            }

            // Direct fallback sync if sp_Rooms_CheckAvailability returned empty AllRoomNumbers
            foreach (var av in list)
            {
                if (av.AllRoomNumbers.Count == 0)
                {
                    using var unitsCmd = new MySqlCommand(
                        "SELECT RoomNumber FROM RoomUnits WHERE RoomId = @roomId AND IsActive = 1 ORDER BY CAST(RoomNumber AS UNSIGNED), RoomNumber ASC", conn);
                    unitsCmd.Parameters.AddWithValue("@roomId", av.Id);
                    using var unitsR = await unitsCmd.ExecuteReaderAsync();
                    while (await unitsR.ReadAsync())
                    {
                        av.AllRoomNumbers.Add(unitsR.GetString("RoomNumber"));
                    }
                    if (av.AvailableRoomNumbers.Count == 0 && av.AllRoomNumbers.Count > 0)
                    {
                        av.AvailableRoomNumbers = av.AllRoomNumbers
                            .Where(n => !av.BookedRoomNumbers.Contains(n) && !av.BlockedRoomNumbers.Contains(n))
                            .ToList();
                        av.AvailableUnits = av.AvailableRoomNumbers.Count;
                    }
                }
            }

            return list;
        }

        public async Task<List<Room>> GetAllAdminAsync()
        {
            var rooms = new List<Room>();
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            await EnsureRoomUnitsSyncedAsync(conn);

            using var cmd = new MySqlCommand("sp_Rooms_GetAll_Admin", conn) { CommandType = CommandType.StoredProcedure };
            using var r = await cmd.ExecuteReaderAsync();

            while (await r.ReadAsync())
            {
                rooms.Add(ReadRoom(r));
            }
            return rooms;
        }

        public async Task<PagedResult<Room>> GetAllAdminPagedAsync(int page = 1, int pageSize = 10, string? search = null, string? status = null, string? sort = null, string? dir = null)
        {
            var paged = new PagedResult<Room> { Page = page, PageSize = pageSize };
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            await EnsureRoomUnitsSyncedAsync(conn);

            var where = "WHERE r.IsDeleted = 0";
            if (!string.IsNullOrWhiteSpace(search))
            {
                where += " AND (r.NameEn LIKE @search OR r.NameTa LIKE @search OR r.Slug LIKE @search OR r.ShortDescEn LIKE @search)";
            }
            if (!string.IsNullOrWhiteSpace(status))
            {
                var s = status.Trim().ToLowerInvariant();
                if (s == "active") where += " AND r.IsActive = 1";
                else if (s == "inactive") where += " AND r.IsActive = 0";
            }

            using (var countCmd = new MySqlCommand($"SELECT COUNT(*) FROM Rooms r {where}", conn))
            {
                if (!string.IsNullOrWhiteSpace(search)) countCmd.Parameters.AddWithValue("@search", $"%{search.Trim()}%");
                paged.TotalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync());
                paged.TotalPages = pageSize > 0 ? (int)Math.Ceiling((double)paged.TotalCount / pageSize) : 0;
            }

            var offset = Math.Max(0, (page - 1) * pageSize);
            var orderBy = "ORDER BY r.SortOrder ASC, r.Id ASC";
            if (!string.IsNullOrWhiteSpace(sort))
            {
                var direction = string.Equals(dir, "desc", StringComparison.OrdinalIgnoreCase) ? "DESC" : "ASC";
                if (sort.Equals("name", StringComparison.OrdinalIgnoreCase)) orderBy = $"ORDER BY r.NameEn {direction}";
                else if (sort.Equals("startingPrice", StringComparison.OrdinalIgnoreCase) || sort.Equals("price", StringComparison.OrdinalIgnoreCase)) orderBy = $"ORDER BY r.StartingPrice {direction}";
                else if (sort.Equals("totalUnits", StringComparison.OrdinalIgnoreCase)) orderBy = $"ORDER BY r.TotalUnits {direction}";
                else if (sort.Equals("maxOccupancy", StringComparison.OrdinalIgnoreCase)) orderBy = $"ORDER BY r.MaxOccupancy {direction}";
            }

            var sql = $@"
                SELECT r.Id, r.Slug, r.NameEn, r.NameTa, r.ShortDescEn, r.ShortDescTa, r.DescriptionEn, r.DescriptionTa,
                       r.IsAc, r.MaxOccupancy,
                       COALESCE(NULLIF((SELECT MIN(t.BaseRate) FROM Tariffs t WHERE t.RoomId = r.Id AND t.IsActive = 1), 0), r.StartingPrice, 0.00) AS StartingPrice,
                       r.Currency, r.TotalUnits, r.IsActive, r.SortOrder
                FROM Rooms r
                {where}
                {orderBy}
                LIMIT @offset, @pageSize";

            using (var cmd = new MySqlCommand(sql, conn))
            {
                if (!string.IsNullOrWhiteSpace(search)) cmd.Parameters.AddWithValue("@search", $"%{search.Trim()}%");
                cmd.Parameters.AddWithValue("@offset", offset);
                cmd.Parameters.AddWithValue("@pageSize", pageSize);

                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    paged.Items.Add(ReadRoom(r));
                }
            }

            if (paged.Items.Count > 0)
            {
                var roomIds = string.Join(",", paged.Items.Select(x => x.Id));
                using var unitsCmd = new MySqlCommand(
                    $"SELECT RoomId, RoomNumber FROM RoomUnits WHERE RoomId IN ({roomIds}) AND IsActive = 1 ORDER BY CAST(RoomNumber AS UNSIGNED), RoomNumber ASC",
                    conn);
                using var unitsReader = await unitsCmd.ExecuteReaderAsync();
                var dict = paged.Items.ToDictionary(x => x.Id, x => x.RoomNumbers);
                while (await unitsReader.ReadAsync())
                {
                    var roomId = unitsReader.GetInt32("RoomId");
                    var num = unitsReader.GetString("RoomNumber");
                    if (dict.TryGetValue(roomId, out var list))
                    {
                        list.Add(num);
                    }
                }
            }

            return paged;
        }

        public async Task<Room?> GetByIdAdminAsync(int id)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            await EnsureRoomUnitsSyncedAsync(conn);

            Room? room = null;
            using (var cmd = new MySqlCommand("sp_Rooms_GetById", conn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("p_Id", id);

                using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return null;

                room = ReadRoom(r);

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        room.Images.Add(new RoomImage
                        {
                            Id = r.GetInt32("Id"),
                            Url = r.GetString("Url"),
                            Alt = new LocalizedString { En = r.IsDBNull("AltEn") ? "" : r.GetString("AltEn"), Ta = r.IsDBNull("AltTa") ? "" : r.GetString("AltTa") },
                            SortOrder = r.GetInt32("SortOrder")
                        });
                    }
                }

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        room.Amenities.Add(new RoomAmenity
                        {
                            Key = r.GetString("AmenityKey"),
                            Label = new LocalizedString { En = r.GetString("LabelEn"), Ta = r.GetString("LabelTa") }
                        });
                    }
                }

                if (await r.NextResultAsync())
                {
                    while (await r.ReadAsync())
                    {
                        room.RoomNumbers.Add(r.GetString("RoomNumber"));
                    }
                }
            }

            // Direct check from RoomUnits if empty
            if (room != null && room.RoomNumbers.Count == 0)
            {
                using var unitsCmd = new MySqlCommand(
                    "SELECT RoomNumber FROM RoomUnits WHERE RoomId = @id AND IsActive = 1 ORDER BY CAST(RoomNumber AS UNSIGNED), RoomNumber ASC", conn);
                unitsCmd.Parameters.AddWithValue("@id", id);
                using var unitsReader = await unitsCmd.ExecuteReaderAsync();
                while (await unitsReader.ReadAsync())
                {
                    room.RoomNumbers.Add(unitsReader.GetString("RoomNumber"));
                }
            }

            return room;
        }

        public async Task<int?> CreateAsync(CreateRoomRequest req, int userId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            // 1. Release any slug or room units held by soft-deleted rooms so it never blocks creating a new room
            try
            {
                using var cleanDeletedCmd = new MySqlCommand(
                    "UPDATE Rooms SET Slug = CONCAT(Slug, '-deleted-', Id, '-', UNIX_TIMESTAMP()) WHERE (Slug = @slug OR NameEn = @nameEn) AND IsDeleted = 1", conn);
                cleanDeletedCmd.Parameters.AddWithValue("@slug", req.Slug);
                cleanDeletedCmd.Parameters.AddWithValue("@nameEn", req.NameEn);
                await cleanDeletedCmd.ExecuteNonQueryAsync();

                // Clean orphan RoomUnits for soft-deleted rooms so their room numbers can be re-assigned
                using var cleanUnitsCmd = new MySqlCommand(
                    "DELETE ru FROM RoomUnits ru INNER JOIN Rooms r ON r.Id = ru.RoomId WHERE r.IsDeleted = 1", conn);
                await cleanUnitsCmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Soft-deleted room cleanup warning");
            }

            // 2. Guarantee unique slug against active rooms
            var finalSlug = req.Slug;
            var counter = 2;
            while (true)
            {
                using var checkCmd = new MySqlCommand("SELECT COUNT(*) FROM Rooms WHERE Slug = @slug AND IsDeleted = 0", conn);
                checkCmd.Parameters.AddWithValue("@slug", finalSlug);
                var count = Convert.ToInt32(await checkCmd.ExecuteScalarAsync());
                if (count == 0) break;
                finalSlug = $"{req.Slug}-{counter++}";
            }

            using var cmd = new MySqlCommand("sp_Rooms_Create", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Slug", finalSlug);
            cmd.Parameters.AddWithValue("p_NameEn", req.NameEn);
            cmd.Parameters.AddWithValue("p_NameTa", req.NameTa);
            cmd.Parameters.AddWithValue("p_ShortDescEn", (object?)req.ShortDescEn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_ShortDescTa", (object?)req.ShortDescTa ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_DescriptionEn", (object?)req.DescriptionEn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_DescriptionTa", (object?)req.DescriptionTa ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_IsAc", req.IsAc);
            cmd.Parameters.AddWithValue("p_MaxOccupancy", req.MaxOccupancy);
            cmd.Parameters.AddWithValue("p_StartingPrice", req.StartingPrice);
            cmd.Parameters.AddWithValue("p_TotalUnits", req.TotalUnits);
            cmd.Parameters.AddWithValue("p_IsActive", req.IsActive);
            cmd.Parameters.AddWithValue("p_SortOrder", req.SortOrder);
            cmd.Parameters.AddWithValue("p_AmenitiesJson", JsonSerializer.Serialize(req.Amenities));
            cmd.Parameters.AddWithValue("p_RoomNumbersJson", JsonSerializer.Serialize(req.RoomNumbers));

            var result = await cmd.ExecuteScalarAsync();
            if (result != null && int.TryParse(result.ToString(), out int id))
            {
                await SyncRoomUnitsAsync(conn, id, req.RoomNumbers, req.TotalUnits);
                return id;
            }
            return null;
        }

        public async Task<bool> UpdateAsync(int id, UpdateRoomRequest req, int userId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Rooms_Update", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Id", id);
            cmd.Parameters.AddWithValue("p_Slug", req.Slug);
            cmd.Parameters.AddWithValue("p_NameEn", req.NameEn);
            cmd.Parameters.AddWithValue("p_NameTa", req.NameTa);
            cmd.Parameters.AddWithValue("p_ShortDescEn", (object?)req.ShortDescEn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_ShortDescTa", (object?)req.ShortDescTa ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_DescriptionEn", (object?)req.DescriptionEn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_DescriptionTa", (object?)req.DescriptionTa ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_IsAc", req.IsAc);
            cmd.Parameters.AddWithValue("p_MaxOccupancy", req.MaxOccupancy);
            cmd.Parameters.AddWithValue("p_StartingPrice", req.StartingPrice);
            cmd.Parameters.AddWithValue("p_TotalUnits", req.TotalUnits);
            cmd.Parameters.AddWithValue("p_IsActive", req.IsActive);
            cmd.Parameters.AddWithValue("p_SortOrder", req.SortOrder);
            cmd.Parameters.AddWithValue("p_AmenitiesJson", JsonSerializer.Serialize(req.Amenities));
            cmd.Parameters.AddWithValue("p_RoomNumbersJson", JsonSerializer.Serialize(req.RoomNumbers));

            await cmd.ExecuteNonQueryAsync();

            // Directly sync RoomUnits in C#
            await SyncRoomUnitsAsync(conn, id, req.RoomNumbers, req.TotalUnits);
            return true;
        }

        public async Task<bool> SetActiveAsync(int id, bool isActive, int userId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Rooms_SetActive", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Id", id);
            cmd.Parameters.AddWithValue("p_IsActive", isActive);
            await cmd.ExecuteNonQueryAsync();
            return true;
        }

        public async Task<bool> DeleteAsync(int id, int userId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Rooms_Delete", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Id", id);
            await cmd.ExecuteNonQueryAsync();

            try
            {
                // Free up slug and remove units so room numbers/slug are immediately available
                using (var freeSlugCmd = new MySqlCommand(
                    "UPDATE Rooms SET Slug = CONCAT(Slug, '-deleted-', Id, '-', UNIX_TIMESTAMP()) WHERE Id = @id AND Slug NOT LIKE '%-deleted-%'", conn))
                {
                    freeSlugCmd.Parameters.AddWithValue("@id", id);
                    await freeSlugCmd.ExecuteNonQueryAsync();
                }

                using (var delUnitsCmd = new MySqlCommand("DELETE FROM RoomUnits WHERE RoomId = @id", conn))
                {
                    delUnitsCmd.Parameters.AddWithValue("@id", id);
                    await delUnitsCmd.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Post-delete room unit/slug cleanup error");
            }

            return true;
        }

        public async Task<(string FileName, string Url)> SaveUploadedFileAsync(IFormFile file)
        {
            var rawName = Path.GetFileName(file.FileName);
            var safeName = System.Text.RegularExpressions.Regex.Replace(rawName, @"[^a-zA-Z0-9_\.-]", "_");
            var fileName = $"{Guid.NewGuid()}_{safeName}";

            var uploadsDir = Path.Combine(Directory.GetCurrentDirectory(), "Uploads");
            if (!Directory.Exists(uploadsDir)) Directory.CreateDirectory(uploadsDir);

            var filePath = Path.Combine(uploadsDir, fileName);
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms);
            var bytes = ms.ToArray();

            // 1. Write to local disk cache
            await File.WriteAllBytesAsync(filePath, bytes);

            // 2. Persist to MySQL database table UploadedFiles
            try
            {
                using var conn = (MySqlConnection)_dbFactory.CreateConnection();
                await conn.OpenAsync();

                using (var createTableCmd = new MySqlCommand(@"
                    CREATE TABLE IF NOT EXISTS UploadedFiles (
                        FileName VARCHAR(255) PRIMARY KEY,
                        ContentType VARCHAR(100),
                        FileData LONGBLOB,
                        CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
                    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;", conn))
                {
                    await createTableCmd.ExecuteNonQueryAsync();
                }

                using (var insertCmd = new MySqlCommand(@"
                    INSERT INTO UploadedFiles (FileName, ContentType, FileData)
                    VALUES (@name, @type, @data)
                    ON DUPLICATE KEY UPDATE FileData = @data, ContentType = @type;", conn))
                {
                    insertCmd.Parameters.AddWithValue("@name", fileName);
                    insertCmd.Parameters.AddWithValue("@type", file.ContentType ?? "image/jpeg");
                    insertCmd.Parameters.AddWithValue("@data", bytes);
                    await insertCmd.ExecuteNonQueryAsync();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to persist uploaded file to MySQL UploadedFiles table");
            }

            return (fileName, $"/uploads/{fileName}");
        }

        public async Task<int?> AddImageAsync(int roomId, string url, string? altEn, string? altTa)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_RoomImages_Add", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_RoomId", roomId);
            cmd.Parameters.AddWithValue("p_Url", url);
            cmd.Parameters.AddWithValue("p_AltEn", (object?)altEn ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_AltTa", (object?)altTa ?? DBNull.Value);

            var res = await cmd.ExecuteScalarAsync();
            return res != null && int.TryParse(res.ToString(), out int id) ? id : null;
        }

        public async Task<bool> DeleteImageAsync(int imageId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_RoomImages_Delete", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_ImageId", imageId);
            await cmd.ExecuteNonQueryAsync();
            return true;
        }

        public async Task<bool> ReorderImagesAsync(int roomId, List<ImageOrderItem> items)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_RoomImages_Reorder", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_RoomId", roomId);
            cmd.Parameters.AddWithValue("p_ItemsJson", JsonSerializer.Serialize(items));
            await cmd.ExecuteNonQueryAsync();
            return true;
        }

        public async Task<List<BlockedDate>> GetBlockedDatesAsync(int roomId)
        {
            var list = new List<BlockedDate>();
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            try
            {
                using var cmd = new MySqlCommand("sp_BlockedDates_Get", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("p_RoomId", roomId);

                using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new BlockedDate
                    {
                        Id = r.GetInt32("Id"),
                        RoomId = r.GetInt32("RoomId"),
                        RoomNumber = r.IsDBNull("RoomNumber") ? null : r.GetString("RoomNumber"),
                        From = r.GetDateTime("FromDate").ToString("yyyy-MM-dd"),
                        To = r.GetDateTime("ToDate").ToString("yyyy-MM-dd"),
                        Reason = r.IsDBNull("Reason") ? null : r.GetString("Reason")
                    });
                }
                return list;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "sp_BlockedDates_Get stored proc error, falling back to direct SELECT");
            }

            // Fallback direct SELECT
            using (var directCmd = new MySqlCommand(
                "SELECT Id, RoomId, RoomNumber, FromDate, ToDate, Reason FROM BlockedDates WHERE RoomId = @roomId ORDER BY FromDate ASC", conn))
            {
                directCmd.Parameters.AddWithValue("@roomId", roomId);
                using var r = await directCmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new BlockedDate
                    {
                        Id = r.GetInt32("Id"),
                        RoomId = r.GetInt32("RoomId"),
                        RoomNumber = r.IsDBNull("RoomNumber") ? null : r.GetString("RoomNumber"),
                        From = r.GetDateTime("FromDate").ToString("yyyy-MM-dd"),
                        To = r.GetDateTime("ToDate").ToString("yyyy-MM-dd"),
                        Reason = r.IsDBNull("Reason") ? null : r.GetString("Reason")
                    });
                }
            }
            return list;
        }

        public async Task<int?> AddBlockedDateAsync(int roomId, BlockDateRequest req)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            try
            {
                using var cmd = new MySqlCommand("sp_BlockedDates_Add", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("p_RoomId", roomId);
                cmd.Parameters.AddWithValue("p_FromDate", req.From);
                cmd.Parameters.AddWithValue("p_ToDate", req.To);
                cmd.Parameters.AddWithValue("p_Reason", (object?)req.Reason ?? DBNull.Value);
                cmd.Parameters.AddWithValue("p_RoomNumber", (object?)req.RoomNumber ?? DBNull.Value);

                var res = await cmd.ExecuteScalarAsync();
                if (res != null && int.TryParse(res.ToString(), out int id)) return id;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "sp_BlockedDates_Add stored proc failed, attempting direct INSERT");
            }

            // Fallback direct SQL insert in case stored proc is outdated or throws parameter mismatch
            using (var directCmd = new MySqlCommand(@"
                INSERT INTO BlockedDates (RoomId, RoomNumber, FromDate, ToDate, Reason)
                VALUES (@roomId, NULLIF(TRIM(@roomNum), ''), @fromDate, @toDate, @reason);
                SELECT LAST_INSERT_ID();", conn))
            {
                directCmd.Parameters.AddWithValue("@roomId", roomId);
                directCmd.Parameters.AddWithValue("@roomNum", (object?)req.RoomNumber ?? DBNull.Value);
                directCmd.Parameters.AddWithValue("@fromDate", req.From);
                directCmd.Parameters.AddWithValue("@toDate", req.To);
                directCmd.Parameters.AddWithValue("@reason", (object?)req.Reason ?? DBNull.Value);

                var directRes = await directCmd.ExecuteScalarAsync();
                return directRes != null && int.TryParse(directRes.ToString(), out int id2) ? id2 : null;
            }
        }

        public async Task<bool> RemoveBlockedDateAsync(int blockId)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            try
            {
                using var cmd = new MySqlCommand("sp_BlockedDates_Remove", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("p_BlockId", blockId);
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "sp_BlockedDates_Remove stored proc failed, attempting direct DELETE");
            }

            using var delCmd = new MySqlCommand("DELETE FROM BlockedDates WHERE Id = @id", conn);
            delCmd.Parameters.AddWithValue("@id", blockId);
            await delCmd.ExecuteNonQueryAsync();
            return true;
        }

        public async Task<List<RoomType>> GetRoomTypesAsync(bool activeOnly = true)
        {
            var list = new List<RoomType>();
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_RoomTypes_GetAll", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_ActiveOnly", activeOnly ? 1 : 0);

            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var nameEn = r.GetString("NameEn");
                var nameTa = r.GetString("NameTa");

                // Auto-correct corrupted '????' question marks from legacy non-UTF8 DB inserts
                if (string.IsNullOrWhiteSpace(nameTa) || nameTa.Contains("???") || nameTa.StartsWith("?"))
                {
                    nameTa = nameEn switch
                    {
                        "Standard A/C Room" or "Standard A/C" => "ஸ்டாண்டர்டு ஏசி அறை",
                        "A/C Suite Room" or "A/C Suite" => "ஏசி சூட் அறை",
                        "Deluxe A/C Room" or "Deluxe A/C" => "டீலக்ஸ் ஏசி அறை",
                        "Single Bed Room" => "ஒற்றை படுக்கை அறை",
                        "Double Bed Room" => "இரட்டை படுக்கை அறை",
                        "Three Bed Room" => "மூன்று படுக்கை அறை",
                        "Five Bed Room" => "ஐந்து படுக்கை அறை",
                        _ => nameEn
                    };
                }

                list.Add(new RoomType
                {
                    Id = r.GetInt32("Id"),
                    NameEn = nameEn,
                    NameTa = nameTa,
                    Name = new LocalizedString { En = nameEn, Ta = nameTa },
                    IsAc = r.GetBoolean("IsAc"),
                    DefaultOccupancy = r.GetInt32("DefaultOccupancy"),
                    IsActive = r.GetBoolean("IsActive"),
                    SortOrder = r.GetInt32("SortOrder")
                });
            }
            return list;
        }

        public async Task<RoomType?> CreateRoomTypeAsync(CreateRoomTypeRequest req)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_RoomTypes_Create", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_NameEn", req.NameEn);
            cmd.Parameters.AddWithValue("p_NameTa", (object?)req.NameTa ?? req.NameEn);
            cmd.Parameters.AddWithValue("p_IsAc", req.IsAc ? 1 : 0);
            cmd.Parameters.AddWithValue("p_DefaultOccupancy", req.DefaultOccupancy);
            cmd.Parameters.AddWithValue("p_IsActive", req.IsActive ? 1 : 0);

            using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return new RoomType
                {
                    Id = r.GetInt32("Id"),
                    NameEn = r.GetString("NameEn"),
                    NameTa = r.GetString("NameTa"),
                    Name = new LocalizedString { En = r.GetString("NameEn"), Ta = r.GetString("NameTa") },
                    IsAc = r.GetBoolean("IsAc"),
                    DefaultOccupancy = r.GetInt32("DefaultOccupancy"),
                    IsActive = r.GetBoolean("IsActive"),
                    SortOrder = r.GetInt32("SortOrder")
                };
            }
            return null;
        }

        private static Room ReadRoom(MySqlDataReader r)
        {
            return new Room
            {
                Id = r.GetInt32("Id"),
                Slug = r.GetString("Slug"),
                Name = new LocalizedString { En = r.GetString("NameEn"), Ta = r.GetString("NameTa") },
                ShortDescription = new LocalizedString
                {
                    En = r.IsDBNull("ShortDescEn") ? "" : r.GetString("ShortDescEn"),
                    Ta = r.IsDBNull("ShortDescTa") ? "" : r.GetString("ShortDescTa")
                },
                Description = new LocalizedString
                {
                    En = r.IsDBNull("DescriptionEn") ? "" : r.GetString("DescriptionEn"),
                    Ta = r.IsDBNull("DescriptionTa") ? "" : r.GetString("DescriptionTa")
                },
                IsAc = r.GetBoolean("IsAc"),
                MaxOccupancy = r.GetInt32("MaxOccupancy"),
                StartingPrice = r.GetDecimal("StartingPrice"),
                Currency = r.GetString("Currency"),
                TotalUnits = r.GetInt32("TotalUnits"),
                IsActive = r.GetBoolean("IsActive"),
                SortOrder = r.GetInt32("SortOrder")
            };
        }
    }
}
