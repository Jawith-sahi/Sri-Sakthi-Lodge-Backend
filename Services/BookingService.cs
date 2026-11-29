using MySqlConnector;
using SriSakthiLodge_API.DB;
using SriSakthiLodge_API.Model;
using System.Data;

namespace SriSakthiLodge_API.Services
{
    public class BookingService
    {
        private readonly DbConnection _dbFactory;
        private readonly ILogger<BookingService> _logger;

        public BookingService(DbConnection dbFactory, ILogger<BookingService> logger)
        {
            _dbFactory = dbFactory;
            _logger = logger;
        }

        public async Task<Booking?> CreateAsync(CreateBookingRequest req)
        {
            if (req.RoomNumbers != null && req.RoomNumbers.Count > 0)
            {
                req.RoomNumber = string.Join(", ", req.RoomNumbers);
                req.Rooms = Math.Max(req.Rooms, req.RoomNumbers.Count);
            }
            else if (!string.IsNullOrWhiteSpace(req.RoomNumber))
            {
                var parts = req.RoomNumber.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    req.Rooms = Math.Max(req.Rooms, parts.Length);
                }
            }

            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_Create", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_RoomId", req.RoomId);
            cmd.Parameters.AddWithValue("p_CheckIn", req.CheckIn);
            cmd.Parameters.AddWithValue("p_CheckOut", req.CheckOut);
            cmd.Parameters.AddWithValue("p_Adults", req.Adults);
            cmd.Parameters.AddWithValue("p_Children", req.Children);
            cmd.Parameters.AddWithValue("p_Rooms", req.Rooms);
            cmd.Parameters.AddWithValue("p_GuestName", req.GuestName);
            cmd.Parameters.AddWithValue("p_GuestPhone", req.GuestPhone);
            cmd.Parameters.AddWithValue("p_GuestEmail", (object?)req.GuestEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_IdType", (object?)req.IdType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_Notes", (object?)req.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_IdempotencyKey", (object?)req.IdempotencyKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_RoomNumber", (object?)req.RoomNumber ?? DBNull.Value);

            Booking? booking = null;
            using (var r = await cmd.ExecuteReaderAsync())
            {
                booking = await ReadFullBooking(r);
            }

            if (booking != null)
            {
                var (advancePct, upiEnabled, allowPayAtHotel) = await GetUpiSettingsAsync(conn);

                // If user selected payAtHotel but allowPayAtHotel is disabled, force online advance payment
                var requestedMethod = req.PaymentMethod?.Trim();
                if (string.Equals(requestedMethod, "payAtHotel", StringComparison.OrdinalIgnoreCase) && !allowPayAtHotel)
                {
                    requestedMethod = "online";
                }

                if (string.Equals(requestedMethod, "online", StringComparison.OrdinalIgnoreCase)
                    && booking.TotalAmount > 0)
                {
                    booking.PaymentMethod = "online";
                    if (advancePct <= 0 || advancePct >= 100)
                    {
                        booking.AdvanceAmount = booking.TotalAmount; // 0% means full payment
                    }
                    else
                    {
                        booking.AdvanceAmount = Math.Round(booking.TotalAmount * (advancePct / 100.0m), 2);
                    }
                    booking.CanPay = true;
                }
                else
                {
                    booking.PaymentMethod = "payAtHotel";
                    booking.AdvanceAmount = 0;
                    booking.CanPay = false;
                }
            }

            return booking;
        }

        private static async Task<(int advancePercent, bool enabled, bool allowPayAtHotel)> GetUpiSettingsAsync(MySqlConnection conn)
        {
            try
            {
                string? val = null;
                try
                {
                    using var cmd = new MySqlCommand("SELECT ValueJson FROM SiteContent WHERE ContentKey = 'upi_settings' LIMIT 1", conn);
                    val = await cmd.ExecuteScalarAsync() as string;
                }
                catch
                {
                    using var cmd = new MySqlCommand("SELECT ValueJson FROM sitecontent WHERE ContentKey = 'upi_settings' LIMIT 1", conn);
                    val = await cmd.ExecuteScalarAsync() as string;
                }

                if (!string.IsNullOrEmpty(val))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(val);
                    var enabled = !doc.RootElement.TryGetProperty("Enabled", out var eProp) || eProp.GetBoolean();
                    var allowPay = doc.RootElement.TryGetProperty("AllowPayAtHotel", out var aProp) ? aProp.GetBoolean() : true;
                    var pct = doc.RootElement.TryGetProperty("AdvancePercent", out var pProp) ? pProp.GetInt32() : 30;
                    return (pct, enabled, allowPay);
                }
            }
            catch { }
            return (30, true, true);
        }

        public async Task<Booking?> GetByReferencePublicAsync(string reference, string? token)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_GetByReference_Public", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Reference", reference);
            cmd.Parameters.AddWithValue("p_Token", (object?)token ?? DBNull.Value);

            using var r = await cmd.ExecuteReaderAsync();
            return await ReadFullBooking(r);
        }

        public async Task<Booking?> LookupAsync(LookupBookingRequest req)
        {
            var rawRef = req.Reference?.Trim() ?? "";
            var rawPhone = req.Phone?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(rawRef) && string.IsNullOrWhiteSpace(rawPhone))
            {
                return null;
            }

            var phoneDigits = new string(rawPhone.Where(char.IsDigit).ToArray());
            var phoneLast10 = phoneDigits.Length >= 10 ? phoneDigits.Substring(phoneDigits.Length - 10) : phoneDigits;

            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            int? foundId = null;

            // 1. Primary search: Match by reference (Booking Ref, UTR in Payments, UTR in Notes, IdempotencyKey) AND phone (exact or last 10 digits)
            using (var cmd = new MySqlCommand(@"
                SELECT b.Id
                FROM Bookings b
                INNER JOIN Guests g ON g.Id = b.GuestId
                LEFT JOIN Payments p ON p.BookingId = b.Id
                WHERE (
                    LOWER(b.Reference) = LOWER(@rawRef)
                    OR LOWER(b.Reference) LIKE CONCAT('%', LOWER(@rawRef), '%')
                    OR (p.Reference IS NOT NULL AND (LOWER(p.Reference) = LOWER(@rawRef) OR LOWER(p.Reference) LIKE CONCAT('%', LOWER(@rawRef), '%')))
                    OR (b.Notes IS NOT NULL AND LOWER(b.Notes) LIKE CONCAT('%', LOWER(@rawRef), '%'))
                    OR (b.IdempotencyKey IS NOT NULL AND LOWER(b.IdempotencyKey) = LOWER(@rawRef))
                )
                AND (
                    @rawPhone = ''
                    OR g.Phone = @rawPhone
                    OR (@phoneLast10 != '' AND (
                        RIGHT(REGEXP_REPLACE(g.Phone, '[^0-9]', ''), 10) = @phoneLast10
                        OR g.Phone LIKE CONCAT('%', @phoneLast10)
                    ))
                )
                ORDER BY b.Id DESC
                LIMIT 1;", conn))
            {
                cmd.Parameters.AddWithValue("@rawRef", rawRef);
                cmd.Parameters.AddWithValue("@rawPhone", rawPhone);
                cmd.Parameters.AddWithValue("@phoneLast10", phoneLast10);

                var obj = await cmd.ExecuteScalarAsync();
                if (obj != null && obj != DBNull.Value)
                {
                    foundId = Convert.ToInt32(obj);
                }
            }

            // 2. Secondary fallback: If user entered exact booking reference or UPI UTR reference
            if (!foundId.HasValue && !string.IsNullOrWhiteSpace(rawRef))
            {
                using var cmd2 = new MySqlCommand(@"
                    SELECT b.Id
                    FROM Bookings b
                    LEFT JOIN Payments p ON p.BookingId = b.Id
                    WHERE (
                        LOWER(b.Reference) = LOWER(@rawRef)
                        OR (p.Reference IS NOT NULL AND LOWER(p.Reference) = LOWER(@rawRef))
                        OR (b.Notes IS NOT NULL AND LOWER(b.Notes) LIKE CONCAT('%', LOWER(@rawRef), '%'))
                    )
                    ORDER BY b.Id DESC
                    LIMIT 1;", conn);
                cmd2.Parameters.AddWithValue("@rawRef", rawRef);

                var obj2 = await cmd2.ExecuteScalarAsync();
                if (obj2 != null && obj2 != DBNull.Value)
                {
                    foundId = Convert.ToInt32(obj2);
                }
            }

            // 3. Third fallback: If user entered phone number and reference was slightly off
            if (!foundId.HasValue && !string.IsNullOrWhiteSpace(phoneLast10))
            {
                using var cmd3 = new MySqlCommand(@"
                    SELECT b.Id
                    FROM Bookings b
                    INNER JOIN Guests g ON g.Id = b.GuestId
                    WHERE (
                        g.Phone = @rawPhone
                        OR RIGHT(REGEXP_REPLACE(g.Phone, '[^0-9]', ''), 10) = @phoneLast10
                        OR g.Phone LIKE CONCAT('%', @phoneLast10)
                    )
                    ORDER BY b.Id DESC
                    LIMIT 1;", conn);
                cmd3.Parameters.AddWithValue("@rawPhone", rawPhone);
                cmd3.Parameters.AddWithValue("@phoneLast10", phoneLast10);

                var obj3 = await cmd3.ExecuteScalarAsync();
                if (obj3 != null && obj3 != DBNull.Value)
                {
                    foundId = Convert.ToInt32(obj3);
                }
            }

            if (!foundId.HasValue)
            {
                return null;
            }

            // Load full booking with details, payments, and history
            using var getCmd = new MySqlCommand("sp_Bookings_GetById_Admin", conn) { CommandType = CommandType.StoredProcedure };
            getCmd.Parameters.AddWithValue("p_Id", foundId.Value);

            using var r = await getCmd.ExecuteReaderAsync();
            return await ReadFullBooking(r);
        }

        public async Task<bool> CancelPublicAsync(string reference, CancelBookingRequest req)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_Cancel_Public", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Reference", reference);
            cmd.Parameters.AddWithValue("p_Reason", (object?)req.Reason ?? DBNull.Value);

            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<PagedResult<BookingListItem>> GetAllAdminAsync(
            int page,
            int pageSize,
            string? status = null,
            string? search = null,
            string? paymentStatus = null,
            string? checkInFrom = null,
            string? checkInTo = null,
            string? sortKey = null,
            string? sortDir = null)
        {
            var result = new PagedResult<BookingListItem> { Page = page, PageSize = pageSize };
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_GetAll_Admin", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Page", page);
            cmd.Parameters.AddWithValue("p_PageSize", pageSize);
            cmd.Parameters.AddWithValue("p_Status", string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim());
            cmd.Parameters.AddWithValue("p_Search", string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim());
            cmd.Parameters.AddWithValue("p_PaymentStatus", string.IsNullOrWhiteSpace(paymentStatus) ? DBNull.Value : paymentStatus.Trim());

            object pFrom = DateTime.TryParse(checkInFrom, out var dFrom) ? dFrom.ToString("yyyy-MM-dd") : DBNull.Value;
            object pTo = DateTime.TryParse(checkInTo, out var dTo) ? dTo.ToString("yyyy-MM-dd") : DBNull.Value;
            cmd.Parameters.AddWithValue("p_CheckInFrom", pFrom);
            cmd.Parameters.AddWithValue("p_CheckInTo", pTo);

            cmd.Parameters.AddWithValue("p_SortKey", string.IsNullOrWhiteSpace(sortKey) ? DBNull.Value : sortKey.Trim());
            cmd.Parameters.AddWithValue("p_SortDir", string.IsNullOrWhiteSpace(sortDir) ? DBNull.Value : sortDir.Trim());

            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var totalAmount = r.GetDecimal("TotalAmount");
                var balanceAmount = r.GetDecimal("BalanceAmount");
                decimal amountPaid = totalAmount - balanceAmount;
                try
                {
                    var ord = r.GetOrdinal("AmountPaid");
                    if (ord >= 0) amountPaid = r.GetDecimal(ord);
                }
                catch { }

                string? paymentRef = null;
                try
                {
                    var ordP = r.GetOrdinal("PaymentRef");
                    if (ordP >= 0 && !r.IsDBNull(ordP)) paymentRef = r.GetString(ordP);
                }
                catch { }

                string? roomNumber = null;
                try
                {
                    var ordR = r.GetOrdinal("RoomNumber");
                    if (ordR >= 0 && !r.IsDBNull(ordR)) roomNumber = r.GetString(ordR);
                }
                catch { }

                var rawPaymentStatus = r.GetString("PaymentStatus");
                var resolvedPaymentStatus = (rawPaymentStatus == "paid" && totalAmount > amountPaid && amountPaid > 0)
                    ? "partial"
                    : rawPaymentStatus;

                result.Items.Add(new BookingListItem
                {
                    Id = r.GetInt32("Id"),
                    Reference = r.GetString("Reference"),
                    RoomNumber = roomNumber,
                    PaymentRef = paymentRef,
                    GuestName = r.GetString("GuestName"),
                    GuestPhone = r.GetString("GuestPhone"),
                    RoomName = r.GetString("RoomName"),
                    CheckIn = r.GetDateTime("CheckIn").ToString("yyyy-MM-dd"),
                    CheckOut = r.GetDateTime("CheckOut").ToString("yyyy-MM-dd"),
                    Nights = r.GetInt32("Nights"),
                    Status = r.GetString("Status"),
                    PaymentStatus = resolvedPaymentStatus,
                    TotalAmount = totalAmount,
                    AmountPaid = amountPaid,
                    BalanceAmount = balanceAmount,
                    Source = r.GetString("Source"),
                    CreatedAt = r.GetDateTime("CreatedAt")
                });
            }

            if (await r.NextResultAsync() && await r.ReadAsync())
            {
                result.TotalCount = r.GetInt32("TotalCount");
                result.TotalPages = (int)Math.Ceiling((double)result.TotalCount / pageSize);
            }

            return result;
        }

        public async Task<Booking?> GetByIdAdminAsync(int id)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_GetById_Admin", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Id", id);

            using var r = await cmd.ExecuteReaderAsync();
            return await ReadFullBooking(r);
        }

        public async Task<Booking?> CreateAdminAsync(CreateBookingRequest req, int staffUserId, string staffUsername)
        {
            if (req.RoomNumbers != null && req.RoomNumbers.Count > 0)
            {
                req.RoomNumber = string.Join(", ", req.RoomNumbers);
                req.Rooms = Math.Max(req.Rooms, req.RoomNumbers.Count);
            }
            else if (!string.IsNullOrWhiteSpace(req.RoomNumber))
            {
                var parts = req.RoomNumber.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    req.Rooms = Math.Max(req.Rooms, parts.Length);
                }
            }

            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_Create_Admin", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_RoomId", req.RoomId);
            cmd.Parameters.AddWithValue("p_CheckIn", req.CheckIn);
            cmd.Parameters.AddWithValue("p_CheckOut", req.CheckOut);
            cmd.Parameters.AddWithValue("p_Adults", req.Adults);
            cmd.Parameters.AddWithValue("p_Children", req.Children);
            cmd.Parameters.AddWithValue("p_Rooms", req.Rooms);
            cmd.Parameters.AddWithValue("p_GuestName", req.GuestName);
            cmd.Parameters.AddWithValue("p_GuestPhone", req.GuestPhone);
            cmd.Parameters.AddWithValue("p_GuestEmail", (object?)req.GuestEmail ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_IdType", (object?)req.IdType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_Notes", (object?)req.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_StaffUserId", staffUserId);
            cmd.Parameters.AddWithValue("p_StaffUsername", staffUsername);
            cmd.Parameters.AddWithValue("p_RoomNumber", (object?)req.RoomNumber ?? DBNull.Value);

            using var r = await cmd.ExecuteReaderAsync();
            return await ReadFullBooking(r);
        }

        public async Task<bool> UpdateStatusAsync(int id, UpdateBookingStatusRequest req, string staffUsername)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            if (string.Equals(req.Status, "checked_out", StringComparison.OrdinalIgnoreCase))
            {
                using var checkCmd = new MySqlCommand("SELECT PaymentStatus FROM Bookings WHERE Id = @Id", conn);
                checkCmd.Parameters.AddWithValue("@Id", id);
                var payStatus = (await checkCmd.ExecuteScalarAsync())?.ToString();
                if (!string.Equals(payStatus, "paid", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Checkout cannot be completed until the booking has a fully paid payment status.");
                }
            }

            using var cmd = new MySqlCommand("sp_Bookings_UpdateStatus", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Id", id);
            cmd.Parameters.AddWithValue("p_Status", req.Status);
            cmd.Parameters.AddWithValue("p_Notes", (object?)req.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_RoomNumber", (object?)req.RoomNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_ChangedBy", staffUsername);

            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<bool> UpdatePaymentStatusAsync(int id, UpdateBookingPaymentStatusRequest req, string staffUsername)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var tx = await conn.BeginTransactionAsync();
            try
            {
                // 1. Fetch current booking details
                using var fetchCmd = new MySqlCommand(
                    "SELECT TotalAmount, PaymentStatus, IFNULL(AmountPaid, 0.00), Status, Source FROM Bookings WHERE Id = @Id;",
                    conn, tx);
                fetchCmd.Parameters.AddWithValue("@Id", id);

                decimal totalAmount = 0m;
                string oldStatus = "unpaid";
                decimal oldPaid = 0m;
                string bookingStatus = "confirmed";
                string source = "online";

                using (var r = await fetchCmd.ExecuteReaderAsync())
                {
                    if (!await r.ReadAsync())
                    {
                        return false;
                    }
                    totalAmount = r.GetDecimal(0);
                    oldStatus = r.IsDBNull(1) ? "unpaid" : r.GetString(1);
                    oldPaid = r.IsDBNull(2) ? 0.00m : r.GetDecimal(2);
                    bookingStatus = r.IsDBNull(3) ? "confirmed" : r.GetString(3);
                    source = r.IsDBNull(4) ? "online" : r.GetString(4);
                }

                // 2. Calculate target AmountPaid
                decimal targetAmountPaid = 0m;
                string targetPaymentStatus = req.PaymentStatus?.Trim().ToLowerInvariant() ?? "unpaid";

                if (targetPaymentStatus == "paid")
                {
                    targetAmountPaid = (req.AmountPaid.HasValue && req.AmountPaid.Value > 0)
                        ? req.AmountPaid.Value
                        : totalAmount;
                }
                else if (targetPaymentStatus == "partial")
                {
                    if (req.AmountPaid.HasValue && req.AmountPaid.Value > 0)
                    {
                        targetAmountPaid = req.AmountPaid.Value;
                    }
                    else
                    {
                        targetAmountPaid = Math.Round(totalAmount * 0.30m, 2);
                    }
                }
                else
                {
                    targetPaymentStatus = "unpaid";
                    targetAmountPaid = 0.00m;
                }

                // 3. Update Bookings table
                using var updateCmd = new MySqlCommand(@"
                    UPDATE Bookings
                    SET PaymentStatus = @PaymentStatus,
                        AmountPaid = @AmountPaid,
                        UpdatedAt = NOW()
                    WHERE Id = @Id;", conn, tx);
                updateCmd.Parameters.AddWithValue("@PaymentStatus", targetPaymentStatus);
                updateCmd.Parameters.AddWithValue("@AmountPaid", targetAmountPaid);
                updateCmd.Parameters.AddWithValue("@Id", id);
                await updateCmd.ExecuteNonQueryAsync();

                // 4. Record payment difference if newly paid
                decimal diff = targetAmountPaid - oldPaid;
                if (diff > 0)
                {
                    var payLabel = targetPaymentStatus == "paid" ? "Full Payment" : "Advance Payment";
                    using var payCmd = new MySqlCommand(@"
                        INSERT INTO Payments (BookingId, Method, Amount, Status, Reference, PaidAt, CreatedAt)
                        VALUES (@BookingId, 'manual', @Amount, 'paid', @Reference, NOW(), NOW());", conn, tx);
                    payCmd.Parameters.AddWithValue("@BookingId", id);
                    payCmd.Parameters.AddWithValue("@Amount", diff);
                    payCmd.Parameters.AddWithValue("@Reference", $"Manual Payment ({payLabel})");
                    await payCmd.ExecuteNonQueryAsync();
                }

                // 5. Record status history
                var safeUser = string.IsNullOrWhiteSpace(staffUsername) ? "admin" : staffUsername;
                var noteSuffix = !string.IsNullOrWhiteSpace(req.Notes) ? $" - {req.Notes.Trim()}" : "";
                var historyText = $"{safeUser} [Payment: {targetPaymentStatus}, Paid: ₹{targetAmountPaid}{noteSuffix}]";
                if (historyText.Length > 100) historyText = historyText.Substring(0, 100);

                using var histCmd = new MySqlCommand(@"
                    INSERT INTO BookingStatusHistory (BookingId, Status, ChangedBy)
                    VALUES (@BookingId, @Status, @ChangedBy);", conn, tx);
                histCmd.Parameters.AddWithValue("@BookingId", id);
                histCmd.Parameters.AddWithValue("@Status", bookingStatus);
                histCmd.Parameters.AddWithValue("@ChangedBy", historyText);
                await histCmd.ExecuteNonQueryAsync();

                await tx.CommitAsync();
                return true;
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                _logger.LogError(ex, "Failed to update payment status for booking {BookingId}", id);
                return false;
            }
        }

        public async Task<bool> CancelAdminAsync(int id, CancelBookingRequest req, string staffUsername)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_Cancel_Admin", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Id", id);
            cmd.Parameters.AddWithValue("p_Reason", (object?)req.Reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("p_ChangedBy", staffUsername);

            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<(bool Success, string? Error)> DeleteAsync(int id)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var checkCmd = new MySqlCommand("SELECT Status FROM Bookings WHERE Id = @Id;", conn);
            checkCmd.Parameters.AddWithValue("@Id", id);
            var statusObj = await checkCmd.ExecuteScalarAsync();
            if (statusObj == null)
            {
                return (false, "Booking not found.");
            }

            var status = statusObj.ToString()?.Trim().ToLowerInvariant();
            if (status != "cancelled" && status != "checked_out")
            {
                return (false, "Only Cancelled or Checked-out bookings can be deleted.");
            }

            using var delCmd = new MySqlCommand("DELETE FROM Bookings WHERE Id = @Id;", conn);
            delCmd.Parameters.AddWithValue("@Id", id);
            var rows = await delCmd.ExecuteNonQueryAsync();
            return (rows > 0, null);
        }

        private static async Task<Booking?> ReadFullBooking(MySqlDataReader r)
        {
            if (!await r.ReadAsync()) return null;

            var totalAmount = r.GetDecimal("TotalAmount");
            var balanceAmount = r.GetDecimal("BalanceAmount");
            decimal amountPaid = totalAmount - balanceAmount;
            try
            {
                var ord = r.GetOrdinal("AmountPaid");
                if (ord >= 0) amountPaid = r.GetDecimal(ord);
            }
            catch { }

            var rawPaymentStatus = r.GetString("PaymentStatus");
            var resolvedPaymentStatus = (rawPaymentStatus == "paid" && totalAmount > amountPaid && amountPaid > 0)
                ? "partial"
                : rawPaymentStatus;

            var booking = new Booking
            {
                Id = r.GetInt32("Id"),
                Reference = r.GetString("Reference"),
                Status = r.GetString("Status"),
                PaymentStatus = resolvedPaymentStatus,
                Source = r.GetString("Source"),
                RoomId = r.GetInt32("RoomId"),
                RoomName = r.GetString("RoomName"),
                RoomNumber = r.IsDBNull("RoomNumber") ? null : r.GetString("RoomNumber"),
                CheckIn = r.GetDateTime("CheckIn").ToString("yyyy-MM-dd"),
                CheckOut = r.GetDateTime("CheckOut").ToString("yyyy-MM-dd"),
                Nights = r.GetInt32("Nights"),
                Adults = r.GetInt32("Adults"),
                Children = r.GetInt32("Children"),
                RoomsCount = r.GetInt32("RoomsCount"),
                TotalAmount = totalAmount,
                AdvanceAmount = amountPaid > 0 ? amountPaid : (totalAmount - balanceAmount > 0 ? totalAmount - balanceAmount : totalAmount),
                AmountPaid = amountPaid,
                BalanceAmount = balanceAmount,
                Currency = r.GetString("Currency"),
                Notes = r.IsDBNull("Notes") ? null : r.GetString("Notes"),
                CreatedAt = r.GetDateTime("CreatedAt"),
                Guest = new GuestInfo
                {
                    Id = r.GetInt32("GuestId"),
                    Name = r.GetString("GuestName"),
                    Phone = r.GetString("GuestPhone"),
                    Email = r.IsDBNull("GuestEmail") ? null : r.GetString("GuestEmail"),
                    IdType = r.IsDBNull("GuestIdType") ? null : r.GetString("GuestIdType"),
                    Notes = r.IsDBNull("GuestNotes") ? null : r.GetString("GuestNotes")
                }
            };

            if (await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    booking.Payments.Add(new PaymentRecord
                    {
                        Id = r.GetInt32("Id"),
                        Method = r.GetString("Method"),
                        Amount = r.GetDecimal("Amount"),
                        Status = r.GetString("Status"),
                        Reference = r.IsDBNull("Reference") ? null : r.GetString("Reference"),
                        PaidAt = r.IsDBNull("PaidAt") ? null : r.GetDateTime("PaidAt")
                    });
                }
            }

            if (await r.NextResultAsync())
            {
                while (await r.ReadAsync())
                {
                    booking.History.Add(new StatusHistoryItem
                    {
                        Status = r.GetString("Status"),
                        At = r.GetDateTime("ChangedAt"),
                        By = r.GetString("ChangedBy")
                    });
                }
            }

            return booking;
        }
    }
}

