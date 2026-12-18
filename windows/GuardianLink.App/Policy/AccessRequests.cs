using System;
using System.Collections.Generic;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Policy
{
    /// <summary>
    /// Access requests ("Ask Parent" from the lock screen). A pending request raises a push
    /// alert on the phone; the parent approves (grants a time pass / unlocks) or denies from the
    /// Android Access Requests screen. All decisions are recorded.
    /// </summary>
    public static class AccessRequests
    {
        public static void Create(string targetItem, string reason)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO AccessRequests (Timestamp, TargetItem, Reason, Status) VALUES ($t, $item, $r, 'Pending')";
                cmd.Parameters.AddWithValue("$t", DateTime.Now.ToString("o")); // local offset — Android parses ISO-8601
                cmd.Parameters.AddWithValue("$item", string.IsNullOrWhiteSpace(targetItem) ? "Computer Lock" : targetItem);
                cmd.Parameters.AddWithValue("$r", (object?)reason ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            catch { }

            Database.InsertAlert(DateTime.UtcNow.ToString("o"), "AccessRequest",
                $"The child is asking for access — {(string.IsNullOrWhiteSpace(targetItem) ? "Computer Lock" : targetItem)}: \"{reason}\"");
        }

        public static List<(int Id, string Timestamp, string TargetItem, string Reason, string Status)> GetAll(bool pendingOnly)
        {
            var list = new List<(int, string, string, string, string)>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = pendingOnly
                    ? "SELECT Id, Timestamp, TargetItem, Reason, Status FROM AccessRequests WHERE Status = 'Pending' ORDER BY Id DESC LIMIT 50"
                    : "SELECT Id, Timestamp, TargetItem, Reason, Status FROM AccessRequests ORDER BY Id DESC LIMIT 100";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add((
                        reader.GetInt32(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? "" : reader.GetString(2),
                        reader.IsDBNull(3) ? "" : reader.GetString(3),
                        reader.GetString(4)));
                }
            }
            catch { }
            return list;
        }

        /// <summary>
        /// Approves or denies a pending request. Approving grants a bedtime pass when the
        /// bedtime schedule is the lock that is up; otherwise it fully unlocks the computer
        /// (parent override of the mature-content / violation lock).
        /// </summary>
        public static bool Respond(int id, bool approve, int minutes = 30)
        {
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Status FROM AccessRequests WHERE Id = $id";
                cmd.Parameters.AddWithValue("$id", id);
                var status = cmd.ExecuteScalar()?.ToString();
                if (string.IsNullOrEmpty(status) || status != "Pending") return false;

                var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE AccessRequests SET Status = $s WHERE Id = $id";
                upd.Parameters.AddWithValue("$s", approve ? "Approved" : "Denied");
                upd.Parameters.AddWithValue("$id", id);
                upd.ExecuteNonQuery();
            }
            catch { return false; }

            ActivityLogger.Log("ParentAction", $"Access request #{id} {(approve ? "approved" : "denied")}");
            if (approve)
            {
                bool bedtimeOnly = BedtimePolicy.BedtimeScheduleActiveNow() &&
                                   !ViolationEngine.IsPornRestrictionActive() &&
                                   !ViolationEngine.IsLongRestrictionActive();
                if (bedtimeOnly)
                {
                    ViolationEngine.GrantBedtimePass(Math.Max(10, minutes));
                }
                else
                {
                    // The lock that is up is a violation/mature lock. The parent approved the
                    // child's REQUEST, so lift the screen lock — but keep the game ban: approving
                    // "may I use the computer" is not forgiving the 2-hour no-games consequence.
                    ViolationEngine.UnlockLocksKeepGameBan();
                }
            }
            else
            {
                Database.InsertAlert(DateTime.UtcNow.ToString("o"), "AccessRequest",
                    $"Access request #{id} was denied by the parent.");
            }
            return true;
        }
    }
}
