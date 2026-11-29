using MySqlConnector;
using SriSakthiLodge_API.DB;
using SriSakthiLodge_API.Model;
using System.Data;
using System.Security.Cryptography;
using System.Text;

namespace SriSakthiLodge_API.Services
{
    public class PaymentService
    {
        private readonly DbConnection _dbFactory;
        private readonly IConfiguration _config;
        private readonly ILogger<PaymentService> _logger;

        public PaymentService(DbConnection dbFactory, IConfiguration config, ILogger<PaymentService> logger)
        {
            _dbFactory = dbFactory;
            _config = config;
            _logger = logger;
        }

        public async Task<RazorpayOrderResponse?> CreateOrderAsync(CreateOrderRequest req)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Bookings_GetByReference_Public", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_Reference", req.BookingReference);
            cmd.Parameters.AddWithValue("p_Token", DBNull.Value);

            using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;

            var totalAmount = r.GetDecimal("TotalAmount");
            var amountPaid = r.GetDecimal("AmountPaid");
            var balanceAmount = totalAmount - amountPaid;
            var bookingId = r.GetInt32("Id");

            if (!r.IsClosed) await r.CloseAsync();

            var orderId = "order_mock_" + Guid.NewGuid().ToString("N")[..12];

            using var cmd2 = new MySqlCommand("sp_Payments_CreateOrder", conn) { CommandType = CommandType.StoredProcedure };
            cmd2.Parameters.AddWithValue("p_BookingId", bookingId);
            cmd2.Parameters.AddWithValue("p_RazorpayOrderId", orderId);
            cmd2.Parameters.AddWithValue("p_Amount", balanceAmount);
            await cmd2.ExecuteNonQueryAsync();

            return new RazorpayOrderResponse
            {
                OrderId = orderId,
                Amount = balanceAmount,
                Currency = "INR",
                BookingReference = req.BookingReference,
                KeyId = _config["Razorpay:KeyId"] ?? ""
            };
        }

        public async Task<bool> VerifyPaymentAsync(VerifyPaymentRequest req)
        {
            var keySecret = _config["Razorpay:KeySecret"] ?? "";
            var text = $"{req.RazorpayOrderId}|{req.RazorpayPaymentId}";
            var valid = true;

            if (!string.IsNullOrEmpty(keySecret) && keySecret != "YourSecretHere")
            {
                using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(keySecret));
                var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(text));
                var generatedSignature = Convert.ToHexString(hash).ToLower();
                valid = generatedSignature.Equals(req.RazorpaySignature, StringComparison.OrdinalIgnoreCase);
            }

            if (!valid) return false;

            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Payments_Verify", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_RazorpayOrderId", req.RazorpayOrderId);
            cmd.Parameters.AddWithValue("p_RazorpayPaymentId", req.RazorpayPaymentId);
            cmd.Parameters.AddWithValue("p_BookingReference", req.BookingReference);

            return await cmd.ExecuteNonQueryAsync() > 0;
        }

        public async Task<PaymentStatusResponse?> GetStatusAsync(string bookingReference)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Payments_GetStatus", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_BookingReference", bookingReference);

            using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return new PaymentStatusResponse
                {
                    BookingReference = bookingReference,
                    PaymentStatus = r.GetString("PaymentStatus"),
                    AmountPaid = r.GetDecimal("AmountPaid"),
                    TotalAmount = r.GetDecimal("TotalAmount")
                };
            }
            return null;
        }

        public async Task<UpiSettingsModel> GetUpiSettingsAsync()
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            string? val = null;
            try
            {
                using var cmd = new MySqlCommand("SELECT ValueJson FROM SiteContent WHERE ContentKey = 'upi_settings' LIMIT 1", conn);
                val = await cmd.ExecuteScalarAsync() as string;
            }
            catch
            {
                try
                {
                    using var cmd = new MySqlCommand("SELECT ValueJson FROM sitecontent WHERE ContentKey = 'upi_settings' LIMIT 1", conn);
                    val = await cmd.ExecuteScalarAsync() as string;
                }
                catch { }
            }

            if (!string.IsNullOrEmpty(val))
            {
                try
                {
                    return System.Text.Json.JsonSerializer.Deserialize<UpiSettingsModel>(val, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                           ?? new UpiSettingsModel();
                }
                catch { }
            }

            return new UpiSettingsModel();
        }

        public async Task<bool> UpdateUpiSettingsAsync(UpiSettingsModel model, string username)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            var json = System.Text.Json.JsonSerializer.Serialize(model);
            var safeUser = string.IsNullOrWhiteSpace(username) ? "admin" : username;

            // Ensure SiteContent table exists safely so queries never throw 500
            try
            {
                using var ensureCmd = new MySqlCommand(@"
                    CREATE TABLE IF NOT EXISTS SiteContent (
                        Id INT AUTO_INCREMENT PRIMARY KEY,
                        ContentKey VARCHAR(100) NOT NULL UNIQUE,
                        ValueJson LONGTEXT NOT NULL,
                        IsDraft TINYINT(1) NOT NULL DEFAULT 0,
                        UpdatedAt DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
                        UpdatedBy VARCHAR(100) NULL
                    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;", conn);
                await ensureCmd.ExecuteNonQueryAsync();
            }
            catch { }

            try
            {
                using var cmd = new MySqlCommand(@"
                    INSERT INTO SiteContent (ContentKey, ValueJson, IsDraft, UpdatedAt, UpdatedBy)
                    VALUES ('upi_settings', @json, 0, NOW(), @username)
                    ON DUPLICATE KEY UPDATE ValueJson = @json, IsDraft = 0, UpdatedAt = NOW(), UpdatedBy = @username", conn);

                cmd.Parameters.AddWithValue("@json", json);
                cmd.Parameters.AddWithValue("@username", safeUser);

                return await cmd.ExecuteNonQueryAsync() > 0;
            }
            catch (MySqlException)
            {
                // Fallback for case-insensitive setups
                using var cmd = new MySqlCommand(@"
                    INSERT INTO sitecontent (ContentKey, ValueJson, IsDraft, UpdatedAt, UpdatedBy)
                    VALUES ('upi_settings', @json, 0, NOW(), @username)
                    ON DUPLICATE KEY UPDATE ValueJson = @json, IsDraft = 0, UpdatedAt = NOW(), UpdatedBy = @username", conn);

                cmd.Parameters.AddWithValue("@json", json);
                cmd.Parameters.AddWithValue("@username", safeUser);

                return await cmd.ExecuteNonQueryAsync() > 0;
            }
        }

        public async Task<bool> SubmitUpiPaymentAsync(SubmitUpiPaymentRequest req)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var cmd = new MySqlCommand("sp_Payments_SubmitUpi", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("p_BookingReference", req.BookingReference.Trim());
            cmd.Parameters.AddWithValue("p_Utr", req.Utr.Trim());
            cmd.Parameters.AddWithValue("p_Amount", req.Amount);

            using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync())
            {
                return r.GetInt32("Success") == 1;
            }
            return false;
        }

        public async Task<bool> VerifyUpiPaymentAdminAsync(int bookingId, VerifyUpiPaymentAdminRequest req, string username)
        {
            using var conn = (MySqlConnection)_dbFactory.CreateConnection();
            await conn.OpenAsync();

            using var tx = await conn.BeginTransactionAsync();
            try
            {
                if (req.Approved)
                {
                    // 1. Mark this payment as paid
                    using var payCmd = new MySqlCommand(
                        "UPDATE Payments SET Status = 'paid', PaidAt = NOW() WHERE Id = @payId AND BookingId = @bId;",
                        conn, tx);
                    payCmd.Parameters.AddWithValue("@payId", req.PaymentId);
                    payCmd.Parameters.AddWithValue("@bId", bookingId);
                    await payCmd.ExecuteNonQueryAsync();

                    // 2. Compute exact sum of verified payments
                    using var sumCmd = new MySqlCommand(
                        "SELECT COALESCE(SUM(Amount), 0.00) FROM Payments WHERE BookingId = @bId AND Status = 'paid';",
                        conn, tx);
                    sumCmd.Parameters.AddWithValue("@bId", bookingId);
                    var sumObj = await sumCmd.ExecuteScalarAsync();
                    var totalPaid = sumObj != null && sumObj != DBNull.Value ? Convert.ToDecimal(sumObj) : 0.00m;

                    // 3. Get total booking amount
                    using var totalCmd = new MySqlCommand(
                        "SELECT TotalAmount FROM Bookings WHERE Id = @bId;",
                        conn, tx);
                    totalCmd.Parameters.AddWithValue("@bId", bookingId);
                    var totalObj = await totalCmd.ExecuteScalarAsync();
                    var totalAmount = totalObj != null && totalObj != DBNull.Value ? Convert.ToDecimal(totalObj) : 0.00m;

                    // 4. Determine status: totalPaid >= totalAmount => paid (Fully paid), totalPaid > 0 => partial (Advance paid), else unpaid
                    var newPaymentStatus = (totalPaid >= totalAmount && totalAmount > 0)
                        ? "paid"
                        : (totalPaid > 0 ? "partial" : "unpaid");

                    // 5. Update Bookings with accurate AmountPaid and PaymentStatus
                    using var updateCmd = new MySqlCommand(@"
                        UPDATE Bookings
                        SET AmountPaid = @totalPaid,
                            PaymentStatus = @paymentStatus,
                            Status = 'confirmed'
                        WHERE Id = @bId;", conn, tx);
                    updateCmd.Parameters.AddWithValue("@totalPaid", totalPaid);
                    updateCmd.Parameters.AddWithValue("@paymentStatus", newPaymentStatus);
                    updateCmd.Parameters.AddWithValue("@bId", bookingId);
                    await updateCmd.ExecuteNonQueryAsync();

                    // 6. Record status history
                    var noteText = string.IsNullOrWhiteSpace(req.Notes) ? "OK" : req.Notes.Trim();
                    using var histCmd = new MySqlCommand(@"
                        INSERT INTO BookingStatusHistory (BookingId, Status, ChangedBy)
                        VALUES (@bId, 'confirmed', @changedBy);", conn, tx);
                    histCmd.Parameters.AddWithValue("@bId", bookingId);
                    histCmd.Parameters.AddWithValue("@changedBy", $"{username} (UPI Approved: {noteText})");
                    await histCmd.ExecuteNonQueryAsync();
                }
                else
                {
                    // 1. Mark this payment as failed
                    using var payCmd = new MySqlCommand(
                        "UPDATE Payments SET Status = 'failed' WHERE Id = @payId AND BookingId = @bId;",
                        conn, tx);
                    payCmd.Parameters.AddWithValue("@payId", req.PaymentId);
                    payCmd.Parameters.AddWithValue("@bId", bookingId);
                    await payCmd.ExecuteNonQueryAsync();

                    // 2. Re-calculate total paid from any remaining verified payments
                    using var sumCmd = new MySqlCommand(
                        "SELECT COALESCE(SUM(Amount), 0.00) FROM Payments WHERE BookingId = @bId AND Status = 'paid';",
                        conn, tx);
                    sumCmd.Parameters.AddWithValue("@bId", bookingId);
                    var sumObj = await sumCmd.ExecuteScalarAsync();
                    var totalPaid = sumObj != null && sumObj != DBNull.Value ? Convert.ToDecimal(sumObj) : 0.00m;

                    using var totalCmd = new MySqlCommand(
                        "SELECT TotalAmount FROM Bookings WHERE Id = @bId;",
                        conn, tx);
                    totalCmd.Parameters.AddWithValue("@bId", bookingId);
                    var totalObj = await totalCmd.ExecuteScalarAsync();
                    var totalAmount = totalObj != null && totalObj != DBNull.Value ? Convert.ToDecimal(totalObj) : 0.00m;

                    var newPaymentStatus = (totalPaid >= totalAmount && totalAmount > 0)
                        ? "paid"
                        : (totalPaid > 0 ? "partial" : "unpaid");

                    using var updateCmd = new MySqlCommand(@"
                        UPDATE Bookings
                        SET AmountPaid = @totalPaid,
                            PaymentStatus = @paymentStatus
                        WHERE Id = @bId;", conn, tx);
                    updateCmd.Parameters.AddWithValue("@totalPaid", totalPaid);
                    updateCmd.Parameters.AddWithValue("@paymentStatus", newPaymentStatus);
                    updateCmd.Parameters.AddWithValue("@bId", bookingId);
                    await updateCmd.ExecuteNonQueryAsync();

                    var noteText = string.IsNullOrWhiteSpace(req.Notes) ? "Rejected" : req.Notes.Trim();
                    using var histCmd = new MySqlCommand(@"
                        INSERT INTO BookingStatusHistory (BookingId, Status, ChangedBy)
                        VALUES (@bId, 'pending', @changedBy);", conn, tx);
                    histCmd.Parameters.AddWithValue("@bId", bookingId);
                    histCmd.Parameters.AddWithValue("@changedBy", $"{username} (UPI Rejected: {noteText})");
                    await histCmd.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
                return true;
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                _logger.LogError(ex, "Failed to verify UPI payment for booking {BookingId}", bookingId);
                return false;
            }
        }
    }
}

