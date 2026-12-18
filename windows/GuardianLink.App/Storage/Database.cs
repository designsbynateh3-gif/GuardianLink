using System;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using Microsoft.Data.Sqlite;

namespace GuardianLink.App.Storage
{
    /// <summary>
    /// Everything GuardianLink stores lives in one local, encrypted-at-rest-by-OS-ACL SQLite file
    /// under %ProgramData%\GuardianLink. Nothing here is uploaded anywhere - this is a local
    /// parent/child device, no cloud component.
    /// </summary>
    public static class Database
    {
        private static readonly string PrimaryFolder =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GuardianLink");
        private static readonly string FallbackFolder =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GuardianLink");

        // NOTE: the former GUARDIANLINK_DATA_FOLDER env-var redirect is intentionally GONE. A
        // student could set it (HKCU\Environment) and run GuardianLink against a fresh, clean DB
        // with no schedules, no rules and no password — a total bypass of every restriction. The
        // only sanctioned redirect seam is SetDataFolderForTesting, which is exclusive to the
        // automated tests in this repository.
        public static string DataFolder { get; private set; } = PrimaryFolder;

        public static string DbPath => Path.Combine(DataFolder, "guardianlink.db");
        public static string ConnectionString => $"Data Source={DbPath}";

        /// <summary>
        /// Test seam: lets unit tests redirect the data folder to an isolated temp directory so
        /// they never touch (or fight for access to) the real %ProgramData%\GuardianLink store.
        /// </summary>
        public static void SetDataFolderForTesting(string folder)
        {
            DataFolder = folder;
        }

        public static void EnsureCreated()
        {
            try
            {
                Directory.CreateDirectory(DataFolder);
            }
            catch
            {
                if (DataFolder == PrimaryFolder)
                {
                    DataFolder = FallbackFolder;
                    try { Directory.CreateDirectory(DataFolder); }
                    catch (Exception ex2)
                    {
                        MessageBox.Show(
                            $"GuardianLink cannot create a data folder.\n\n{ex2.Message}",
                            "GuardianLink - Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                }
                else
                {
                    MessageBox.Show(
                        $"GuardianLink cannot create the data folder {DataFolder}.\n\nEnsure it is writable.",
                        "GuardianLink - Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }

            // Repair data-folder permissions and, if needed, migrate the DB file itself to a
            // writable one. Both run BEFORE the schema batch so a locked-down install self-heals
            // instead of failing the schema write. Separate methods so the installer, service
            // host and tests can invoke the same repair logic.
            EnsureDataFolderPermissions();
            EnsureDataWritable();

            try
            {
                using var conn = new SqliteConnection(ConnectionString);
                conn.Open();

                // Detect up-front whether the schema batch below is about to seed the ViolationState
                // row. If it is, the seed row must be signed at the end of this method; otherwise a
                // brand-new database would carry a NULL StateSignature that reads exactly like an
                // attack wiping the state — and the fresh install would lock the parent out on boot.
                bool stateNeedsSeeding = true;
                try
                {
                    using (var pre = conn.CreateCommand())
                    {
                        pre.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'ViolationState'";
                        if (Convert.ToInt64(pre.ExecuteScalar()) == 0)
                        {
                            stateNeedsSeeding = true;
                        }
                        else
                        {
                            pre.CommandText = "SELECT COUNT(*) FROM ViolationState";
                            stateNeedsSeeding = Convert.ToInt64(pre.ExecuteScalar()) == 0;
                        }
                    }
                }
                catch { stateNeedsSeeding = true; }

                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS Settings (
                        Key TEXT PRIMARY KEY,
                        Value TEXT
                    );

                    CREATE TABLE IF NOT EXISTS Schedules (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Name TEXT NOT NULL,
                        DaysOfWeek TEXT NOT NULL,
                        StartTime TEXT NOT NULL,
                        EndTime TEXT NOT NULL,
                        BlockGames INTEGER NOT NULL DEFAULT 1,
                        BlockVideo INTEGER NOT NULL DEFAULT 1,
                        BlockSocial INTEGER NOT NULL DEFAULT 1,
                        BlockInternet INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS BlockedSites (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Domain TEXT NOT NULL UNIQUE,
                        AlwaysBlocked INTEGER NOT NULL DEFAULT 1
                    );

                    -- Domains a parent deliberately unblocked. Kept as a tombstone so the
                    -- adult-site auto-learn path cannot silently re-block a site the parent just
                    -- removed (which made the parent's Remove Website Block action look broken).
                    CREATE TABLE IF NOT EXISTS UnblockedSites (
                        Domain TEXT PRIMARY KEY,
                        UnblockedAt TEXT
                    );

                    CREATE TABLE IF NOT EXISTS AppRules (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ProcessName TEXT NOT NULL UNIQUE,
                        FriendlyName TEXT,
                        Category TEXT NOT NULL,
                        RestrictedDuringSchedules INTEGER NOT NULL DEFAULT 1,
                        AlwaysBlocked INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS ActivityLog (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        EventType TEXT NOT NULL,
                        Detail TEXT
                    );

                    CREATE TABLE IF NOT EXISTS ParentDevices (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        DeviceName TEXT,
                        TokenHash TEXT NOT NULL,
                        PairedAt TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS ViolationState (
                        Id INTEGER PRIMARY KEY CHECK (Id = 1),
                        WarningCount INTEGER NOT NULL DEFAULT 0,
                        OneHourRestrictionCount INTEGER NOT NULL DEFAULT 0,
                        RestrictedUntil TEXT,
                        LongRestrictionActive INTEGER NOT NULL DEFAULT 0
                    );

                    INSERT OR IGNORE INTO ViolationState (Id, WarningCount, OneHourRestrictionCount, LongRestrictionActive)
                    VALUES (1, 0, 0, 0);

                    CREATE TABLE IF NOT EXISTS YouTubeRules (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ChannelName TEXT NOT NULL UNIQUE,
                        Status TEXT NOT NULL DEFAULT 'Blocked'
                    );

                    CREATE TABLE IF NOT EXISTS CategoryRules (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        CategoryName TEXT NOT NULL UNIQUE,
                        Action TEXT NOT NULL DEFAULT 'Block'
                    );

                    -- Resolved YouTube video id -> channel, so channel-level filtering does not
                    -- hit the oEmbed endpoint again for a video it has already identified.
                    CREATE TABLE IF NOT EXISTS YouTubeChannelCache (
                        VideoId TEXT PRIMARY KEY,
                        ChannelName TEXT,
                        ChannelUrl TEXT,
                        ResolvedAt TEXT
                    );

                    CREATE TABLE IF NOT EXISTS ProfanityTerms (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Term TEXT NOT NULL UNIQUE,
                        Category TEXT NOT NULL DEFAULT 'Profanity',
                        Severity TEXT NOT NULL DEFAULT 'Minor'
                    );

                    CREATE TABLE IF NOT EXISTS Alerts (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        Type TEXT NOT NULL,
                        Message TEXT NOT NULL,
                        IsRead INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS AccessRequests (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        TargetItem TEXT NOT NULL,
                        Reason TEXT,
                        Status TEXT NOT NULL DEFAULT 'Pending'
                    );

                    CREATE TABLE IF NOT EXISTS ScreenTime (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Date TEXT NOT NULL,
                        Category TEXT NOT NULL,
                        DurationSeconds INTEGER NOT NULL DEFAULT 0,
                        UNIQUE(Date, Category)
                    );

                    CREATE TABLE IF NOT EXISTS Screenshots (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Filename TEXT NOT NULL,
                        FullPath TEXT NOT NULL,
                        CapturedAt TEXT NOT NULL,
                        Type TEXT NOT NULL DEFAULT 'auto'
                    );

                    CREATE TABLE IF NOT EXISTS BrowserHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Browser TEXT NOT NULL,
                        Url TEXT NOT NULL,
                        Title TEXT,
                        VisitCount INTEGER DEFAULT 1,
                        SearchTerm TEXT,
                        Flagged INTEGER NOT NULL DEFAULT 0,
                        LastVisitTime TEXT NOT NULL,
                        CapturedAt TEXT NOT NULL,
                        UNIQUE(Browser, Url, LastVisitTime)
                    );

                    CREATE TABLE IF NOT EXISTS ChatMessages (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        App TEXT NOT NULL,
                        ChannelId TEXT NOT NULL DEFAULT '',
                        Sender TEXT NOT NULL,
                        Message TEXT NOT NULL,
                        Timestamp TEXT,
                        Flagged INTEGER NOT NULL DEFAULT 0,
                        CapturedAt TEXT NOT NULL,
                        UNIQUE(App, ChannelId, Sender, Message, Timestamp)
                    );

                    CREATE TABLE IF NOT EXISTS FileEvents (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FileName TEXT NOT NULL,
                        FilePath TEXT NOT NULL,
                        EventType TEXT NOT NULL,
                        SizeBytes INTEGER NOT NULL DEFAULT 0,
                        Timestamp TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS NetworkHits (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        Host TEXT NOT NULL,
                        Ip TEXT,
                        Process TEXT,
                        ProcessPath TEXT,
                        QueryType TEXT,
                        Source TEXT NOT NULL DEFAULT 'dns_cache'
                    );

                    CREATE TABLE IF NOT EXISTS NetworkEvents (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        Type TEXT NOT NULL,
                        Detail TEXT,
                        InBytes REAL NOT NULL DEFAULT 0,
                        OutBytes REAL NOT NULL DEFAULT 0,
                        Ssid TEXT
                    );

                    CREATE TABLE IF NOT EXISTS TypingLog (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        Process TEXT,
                        WindowTitle TEXT,
                        Text TEXT NOT NULL,
                        Flagged INTEGER NOT NULL DEFAULT 0,
                        IsBrowser INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS Connections (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Timestamp TEXT NOT NULL,
                        Process TEXT,
                        RemoteIp TEXT,
                        RemotePort INTEGER,
                        LocalPort INTEGER,
                        State TEXT,
                        Direction TEXT
                    );
                ";
                cmd.ExecuteNonQuery();

                // Migration: add LockEscapeCount and StateSignature to ViolationState. The state
                // row is now HMAC-signed (see Security/IntegrityGuard) so clearing locks or
                // escalating counters out-of-band leaves a verifiable tamper trail.
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(ViolationState)";
                    bool hasEscape = false, hasSig = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var col = r.GetString(1);
                            if (col == "LockEscapeCount") hasEscape = true;
                            if (col == "StateSignature") hasSig = true;
                        }
                    }
                    if (!hasEscape)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN LockEscapeCount INTEGER NOT NULL DEFAULT 0";
                        alter.ExecuteNonQuery();
                    }
                    if (!hasSig)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN StateSignature TEXT";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Migration: add AlwaysBlocked column to AppRules if missing
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(AppRules)";
                    bool hasAlwaysBlocked = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (r.GetString(1) == "AlwaysBlocked") { hasAlwaysBlocked = true; break; }
                        }
                    }
                    if (!hasAlwaysBlocked)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE AppRules ADD COLUMN AlwaysBlocked INTEGER NOT NULL DEFAULT 0";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Migration: add PendingTimeoutHours and SchoolWasActive to ViolationState if missing
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(ViolationState)";
                    bool hasPending = false, hasSchool = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var col = r.GetString(1);
                            if (col == "PendingTimeoutHours") hasPending = true;
                            if (col == "SchoolWasActive") hasSchool = true;
                        }
                    }
                    if (!hasPending)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN PendingTimeoutHours INTEGER NOT NULL DEFAULT 0";
                        alter.ExecuteNonQuery();
                    }
                    if (!hasSchool)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN SchoolWasActive INTEGER NOT NULL DEFAULT 0";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Migration: add SearchTerm and Flagged to BrowserHistory if missing (used by the
                // aggressive search/site keyword monitor so flagged entries are visible to the phone).
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(BrowserHistory)";
                    bool hasSearch = false, hasFlagged = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            var col = r.GetString(1);
                            if (col == "SearchTerm") hasSearch = true;
                            if (col == "Flagged") hasFlagged = true;
                        }
                    }
                    if (!hasSearch)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE BrowserHistory ADD COLUMN SearchTerm TEXT";
                        alter.ExecuteNonQuery();
                    }
                    if (!hasFlagged)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE BrowserHistory ADD COLUMN Flagged INTEGER NOT NULL DEFAULT 0";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Migration: add PornRestrictedUntil to ViolationState (30-minute mature-content lock).
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(ViolationState)";
                    bool hasPornUntil = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (r.GetString(1) == "PornRestrictedUntil") { hasPornUntil = true; break; }
                        }
                    }
                    if (!hasPornUntil)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN PornRestrictedUntil TEXT";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Migration: add GameBanUntil to ViolationState. Any violation that carries the
                // "2 hours no games" consequence (mature content, restriction triggers, school
                // timeout activation) sets this; while it is set the monitor blocks game apps and
                // kills heavy browser tabs that are likely browser games.
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(ViolationState)";
                    bool hasGameBan = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (r.GetString(1) == "GameBanUntil") { hasGameBan = true; break; }
                        }
                    }
                    if (!hasGameBan)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN GameBanUntil TEXT";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Migration: add BedtimePassUntil to ViolationState. A parent-approved bedtime
                // pass (granted from the phone or by unlocking with the parent password) lifts the
                // bedtime lockdown until this time.
                try
                {
                    var checkCmd = conn.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info(ViolationState)";
                    bool hasPass = false;
                    using (var r = checkCmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (r.GetString(1) == "BedtimePassUntil") { hasPass = true; break; }
                        }
                    }
                    if (!hasPass)
                    {
                        var alter = conn.CreateCommand();
                        alter.CommandText = "ALTER TABLE ViolationState ADD COLUMN BedtimePassUntil TEXT";
                        alter.ExecuteNonQuery();
                    }
                }
                catch { }

                // Sign the ViolationState row ONLY when this connection just seeded it (a brand-new
                // database). This is the one moment the row exists but carries no HMAC signature; if
                // the app read it right now, that NULL StateSignature would look exactly like wiped
                // state and false-lock the parent out on a fresh install. Re-signing an existing row
                // is deliberately NOT done: a cleared or corrupted signature is an evasion signal and
                // must keep tripping the tamper check (see Security/ViolationEngine).
                if (stateNeedsSeeding)
                {
                    try { SignViolationStateRow(); }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"GuardianLink could not initialize its database:\n\n{ex.Message}\n\n" +
                    $"Path: {DbPath}\n\nIf the data folder is locked to Administrators only, run the " +
                    $"installer once (or launch GuardianLink as Administrator) so GuardianLink can " +
                    $"repair the folder permissions — otherwise it cannot record activity, browser " +
                    $"history, screenshots or screen time.",
                    "GuardianLink - Database Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        /// <summary>
        /// Keeps the data folder writable by the account that actually runs the app (which is
        /// normally a standard user account). An earlier version locked the folder to
        /// Administrators + SYSTEM only; when the app then ran non-elevated every write
        /// (browser history, screenshots, activity log, screen time) failed silently and the
        /// phone received empty data. We grant the Users group Modify + Delete-subfolders-and-
        /// files (inherited) so the app can always write — and can replace a DB file that an
        /// old elevated run locked down — while still restricting ACL-control to
        /// Administrators/SYSTEM.
        /// </summary>
        public static void EnsureDataFolderPermissions() => EnsureDataFolderPermissions(DataFolder);

        public static void EnsureDataFolderPermissions(string folder)
        {
            try
            {
                var security = new System.Security.AccessControl.DirectorySecurity();
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    "Administrators", System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    "SYSTEM", System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    "Users", System.Security.AccessControl.FileSystemRights.Modify | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
                new DirectoryInfo(folder).SetAccessControl(security);
            }
            catch { }

            // Repair the DB file itself. Succeeds when the process owns the file or runs elevated;
            // otherwise it is a no-op and the installer's icacls step covers it.
            try
            {
                var file = new FileInfo(Path.Combine(folder, "guardianlink.db"));
                if (!file.Exists) return;
                var fs = file.GetAccessControl();
                if (!HasUsersWrite(fs.GetAccessRules(true, true, typeof(System.Security.Principal.NTAccount))))
                {
                    fs.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                        "Users", System.Security.AccessControl.FileSystemRights.Modify,
                        System.Security.AccessControl.AccessControlType.Allow));
                    file.SetAccessControl(fs);
                }
            }
            catch { }

            // Propagate the Users-write grant to EXISTING children (e.g. the screenshots
            // subfolder and any files) that were created while an old build had the folder
            // locked — inheritance only affects new children. Works when the process runs
            // elevated or owns the objects; otherwise the installer's icacls /T covers it.
            try
            {
                foreach (var dir in Directory.GetDirectories(folder))
                {
                    try
                    {
                        var ds = new DirectoryInfo(dir).GetAccessControl();
                        if (!HasUsersWrite(ds.GetAccessRules(true, true, typeof(System.Security.Principal.NTAccount))))
                        {
                            ds.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                                "Users", System.Security.AccessControl.FileSystemRights.Modify | System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles,
                                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                                System.Security.AccessControl.PropagationFlags.None,
                                System.Security.AccessControl.AccessControlType.Allow));
                            new DirectoryInfo(dir).SetAccessControl(ds);
                        }
                    }
                    catch { }
                }
                foreach (var file in Directory.GetFiles(folder))
                {
                    try
                    {
                        var fs = new FileInfo(file).GetAccessControl();
                        if (!HasUsersWrite(fs.GetAccessRules(true, true, typeof(System.Security.Principal.NTAccount))))
                        {
                            fs.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                                "Users", System.Security.AccessControl.FileSystemRights.Modify,
                                System.Security.AccessControl.AccessControlType.Allow));
                            new FileInfo(file).SetAccessControl(fs);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool HasUsersWrite(System.Security.AccessControl.AuthorizationRuleCollection rules)
        {
            foreach (var rule in rules)
            {
                if (rule is System.Security.AccessControl.FileSystemAccessRule fr &&
                    fr.AccessControlType == System.Security.AccessControl.AccessControlType.Allow &&
                    fr.IdentityReference.Value.Contains("Users", StringComparison.OrdinalIgnoreCase) &&
                    (fr.FileSystemRights & System.Security.AccessControl.FileSystemRights.Write) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// If the DB file exists but cannot be written (an older elevated run may have locked its
        /// ACL to Administrators/SYSTEM), migrate the data into a fresh file via VACUUM INTO and
        /// swap it in. VACUUM INTO only reads the source, and the new file inherits the folder's
        /// (now repaired) ACL, so a standard-user run can self-heal. If anything fails, the
        /// original file is left untouched.
        /// </summary>
        public static void EnsureDataWritable() => EnsureDataWritable(DataFolder);

        public static void EnsureDataWritable(string folder)
        {
            string dbPath = Path.Combine(folder, "guardianlink.db");
            if (!File.Exists(dbPath)) return;
            if (CanWrite(dbPath)) return;

            string newPath = dbPath + ".repair";
            try
            {
                if (File.Exists(newPath)) File.Delete(newPath);

                // Pooling must be off here: a pooled connection would keep the file handle open
                // and the File.Delete below would fail with "in use by another process".
                using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
                {
                    conn.Open();
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "VACUUM INTO '" + newPath.Replace("'", "''") + "'";
                    cmd.ExecuteNonQuery();
                }

                // Verify the copy is a complete database before touching the original.
                using (var check = new SqliteConnection($"Data Source={newPath};Mode=ReadOnly;Pooling=False"))
                {
                    check.Open();
                    var c2 = check.CreateCommand();
                    c2.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table'";
                    if ((long)c2.ExecuteScalar()! < 10)
                        throw new InvalidOperationException("Repair copy is incomplete.");
                }

                // Replace the old (read-only) file. MoveFileEx REPLACE_EXISTING needs DELETE on
                // the target itself, which the locked file doesn't grant — but the folder's
                // delete-child right lets us delete it, then move the verified copy into place.
                // The verified .repair copy doubles as a backup if anything fails in between.
                File.Delete(dbPath);
                File.Move(newPath, dbPath);

                // Drop stale WAL/journal sidecars so SQLite doesn't replay them against the fresh file.
                foreach (var sidecar in new[] { dbPath + "-wal", dbPath + "-shm", dbPath + "-journal" })
                {
                    try { if (File.Exists(sidecar)) File.Delete(sidecar); } catch { }
                }
            }
            catch
            {
                try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
            }
        }

        private static bool CanWrite(string dbPath)
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
                conn.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE IF NOT EXISTS __WrProbe (Id INTEGER); DROP TABLE IF EXISTS __WrProbe";
                cmd.ExecuteNonQuery();
                return true;
            }
            catch { return false; }
        }

        public static SqliteConnection Open()
        {
            var conn = new SqliteConnection(ConnectionString);
            conn.Open();
            return conn;
        }

        /// <summary>
        /// Parses a timestamp that was stored with DateTime.ToString("o") (ends in "Z" for UTC
        /// values) back to a DateTime whose Kind matches the stored string. Plain
        /// DateTime.TryParse converts a "Z" string into LOCAL time, which silently shifts values
        /// by the timezone offset and breaks "later than DateTime.UtcNow" checks on every machine
        /// west of Greenwich (the 30-minute porn lock, game ban and bedtime pass all depend on
        /// this comparison). RoundtripKind keeps a "Z" value as UTC.
        /// </summary>
        public static DateTime? TryParseUtc(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var dt))
                return dt;
            return null;
        }

        public static void InsertAlert(string timestamp, string type, string message)
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO Alerts (Timestamp, Type, Message, IsRead) VALUES ($ts, $type, $msg, 0)";
                cmd.Parameters.AddWithValue("$ts", timestamp);
                cmd.Parameters.AddWithValue("$type", type);
                cmd.Parameters.AddWithValue("$msg", message);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        public static List<(int Id, string Timestamp, string Type, string Message, bool IsRead)> GetAlerts(int count = 50)
        {
            var list = new List<(int, string, string, string, bool)>();
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, Timestamp, Type, Message, IsRead FROM Alerts ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4) == 1));
            }
            catch { }
            return list;
        }

        /// <summary>
        /// Alerts with an Id greater than <paramref name="sinceId"/> (newest first). Used by the
        /// Android push service which polls /alerts?since_id=N and keeps a per-computer cursor,
        /// so each alert is notified exactly once.
        /// </summary>
        public static List<(int Id, string Timestamp, string Type, string Message, bool IsRead)> GetAlertsSince(long sinceId, int count = 100)
        {
            var list = new List<(int, string, string, string, bool)>();
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, Timestamp, Type, Message, IsRead FROM Alerts WHERE Id > $since ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$since", sinceId);
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    list.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4) == 1));
            }
            catch { }
            return list;
        }

        public static string? GetSetting(string key)
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $k";
                cmd.Parameters.AddWithValue("$k", key);
                var result = cmd.ExecuteScalar()?.ToString();
                return string.IsNullOrEmpty(result) ? null : result;
            }
            catch { return null; }
        }

        public static void SetSetting(string key, string value)
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO Settings (Key, Value) VALUES ($k, $v)
                    ON CONFLICT(Key) DO UPDATE SET Value = $v";
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        // ── Network monitoring store ──────────────────────────────────────────────────────────

        public static void InsertNetworkHit(string host, string? ip, string? process, string? processPath,
            string queryType, string source = "dns_cache")
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO NetworkHits (Timestamp, Host, Ip, Process, ProcessPath, QueryType, Source)
                    VALUES ($ts, $host, $ip, $proc, $ppath, $qtype, $src)";
                cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("$host", host);
                cmd.Parameters.AddWithValue("$ip", (object?)ip ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$proc", (object?)process ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$ppath", (object?)processPath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$qtype", queryType);
                cmd.Parameters.AddWithValue("$src", source);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        public static List<(DateTime Timestamp, string Host, string? Ip, string? Process, string QueryType, string Source)>
            GetRecentNetworkHits(int sinceId, int count = 200)
        {
            var list = new List<(DateTime, string, string?, string?, string, string)>();
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT Timestamp, Host, Ip, Process, QueryType, Source FROM NetworkHits
                    WHERE Id > $since ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$since", sinceId);
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add((
                        Database.TryParseUtc(reader.GetString(0)) ?? DateTime.MinValue,
                        reader.IsDBNull(1) ? "" : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? "" : reader.GetString(4),
                        reader.IsDBNull(5) ? "dns_cache" : reader.GetString(5)));
                }
            }
            catch { }
            return list;
        }

        public static int MaxNetworkHitId()
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COALESCE(MAX(Id),0) FROM NetworkHits";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch { return 0; }
        }

        public static void InsertNetworkEvent(string type, string detail, double inBytes, double outBytes, string? ssid)
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO NetworkEvents (Timestamp, Type, Detail, InBytes, OutBytes, Ssid)
                    VALUES ($ts, $type, $detail, $in, $out, $ssid)";
                cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("$type", type);
                cmd.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$in", inBytes);
                cmd.Parameters.AddWithValue("$out", outBytes);
                cmd.Parameters.AddWithValue("$ssid", (object?)ssid ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        public static List<(DateTime Timestamp, string Type, string? Detail, double InBytes, double OutBytes, string? Ssid)>
            GetRecentNetworkEvents(int count = 100)
        {
            var list = new List<(DateTime, string, string?, double, double, string?)>();
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Timestamp, Type, Detail, InBytes, OutBytes, Ssid FROM NetworkEvents ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add((
                        Database.TryParseUtc(reader.GetString(0)) ?? DateTime.MinValue,
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.GetDouble(3),
                        reader.GetDouble(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5)));
                }
            }
            catch { }
            return list;
        }

        // ── Keystroke store (safe-scoped; see Monitoring/KeyLogMonitor) ───────────────────────

        public static void InsertTypingEntry(string process, string windowTitle, string text, bool flagged, bool isBrowser)
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO TypingLog (Timestamp, Process, WindowTitle, Text, Flagged, IsBrowser)
                    VALUES ($ts, $proc, $title, $text, $flagged, $isBrowser)";
                cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
                cmd.Parameters.AddWithValue("$proc", (object?)process ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$title", (object?)windowTitle ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$text", text);
                cmd.Parameters.AddWithValue("$flagged", flagged ? 1 : 0);
                cmd.Parameters.AddWithValue("$isBrowser", isBrowser ? 1 : 0);
                cmd.ExecuteNonQuery();
            }
            catch { }
        }

        public static List<(DateTime Timestamp, string? Process, string? WindowTitle, string Text, bool Flagged, bool IsBrowser)>
            GetRecentTyping(int count = 100)
        {
            var list = new List<(DateTime, string?, string?, string, bool, bool)>();
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Timestamp, Process, WindowTitle, Text, Flagged, IsBrowser FROM TypingLog ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add((
                        Database.TryParseUtc(reader.GetString(0)) ?? DateTime.MinValue,
                        reader.IsDBNull(1) ? null : reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.GetString(3),
                        reader.GetInt32(4) == 1,
                        reader.GetInt32(5) == 1));
                }
            }
            catch { }
            return list;
        }

        // ── Connection table store (per-minute samples; see Monitoring/NetworkActivityMonitor) ─

        public static void InsertConnectionSample(DateTime sampleTime, Dictionary<string, (string RemoteIp, int RemotePort, int LocalPort, string State)> rows)
        {
            if (rows.Count == 0) return;
            try
            {
                using var conn = Open();
                using var tx = conn.BeginTransaction();
                foreach (var kv in rows)
                {
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = @"INSERT INTO Connections (Timestamp, Process, RemoteIp, RemotePort, LocalPort, State, Direction)
                        VALUES ($ts, $proc, $ip, $rport, $lport, $state, 'outbound')";
                    cmd.Parameters.AddWithValue("$ts", sampleTime.ToString("o"));
                    cmd.Parameters.AddWithValue("$proc", kv.Key);
                    cmd.Parameters.AddWithValue("$ip", kv.Value.RemoteIp);
                    cmd.Parameters.AddWithValue("$rport", kv.Value.RemotePort);
                    cmd.Parameters.AddWithValue("$lport", kv.Value.LocalPort);
                    cmd.Parameters.AddWithValue("$state", kv.Value.State);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch { }
        }

        public static List<(DateTime Timestamp, string Process, string RemoteIp, int RemotePort, string State)>
            GetRecentConnections(int count = 200)
        {
            var list = new List<(DateTime, string, string, int, string)>();
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Timestamp, Process, RemoteIp, RemotePort, State FROM Connections ORDER BY Id DESC LIMIT $count";
                cmd.Parameters.AddWithValue("$count", count);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add((
                        Database.TryParseUtc(reader.GetString(0)) ?? DateTime.MinValue,
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetInt32(3),
                        reader.GetString(4)));
                }
            }
            catch { }
            return list;
        }

        // ── Lock-escape counter (signed; tampering re-locks via ViolationEngine) ──────────────

        /// <summary>
        /// Canonical serialization of the whole ViolationState row. THE single source of truth:
        /// ViolationEngine.ResignSignature signs this, GetState verifies this, and the lock-escape
        /// counter reads/verifies the SAME string. (Historically the escape counter was signed on
        /// its own "LockEscapeCount|N" string while ResignSignature overwrote StateSignature with
        /// a whole-row signature — the two schemes fought and the FIRST escape tripped a false
        /// tamper. All writers now share one format.)
        /// </summary>
        public static string ViolationStateCanonical(
            int warnings, int oneHourCount, string? restrictedUntil, bool longLock,
            int pendingTimeoutHours, bool schoolWasActive, string? pornUntil,
            string? gameBanUntil, string? bedtimePassUntil, int lockEscapeCount)
            => $"v2|{warnings}|{oneHourCount}|{restrictedUntil ?? "-"}|{(longLock ? 1 : 0)}|" +
               $"{pendingTimeoutHours}|{(schoolWasActive ? 1 : 0)}|{pornUntil ?? "-"}|{gameBanUntil ?? "-"}|" +
               $"{bedtimePassUntil ?? "-"}|{lockEscapeCount}";

        /// <summary>
        /// Reads the current row and re-signs StateSignature with the whole-row canonical. Called
        /// after EVERY ViolationState write so no code path leaves a stale/partial signature behind.
        /// </summary>
        public static void SignViolationStateRow()
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT WarningCount, OneHourRestrictionCount, COALESCE(RestrictedUntil,''), LongRestrictionActive,
                    PendingTimeoutHours, SchoolWasActive, COALESCE(PornRestrictedUntil,''), COALESCE(GameBanUntil,''),
                    COALESCE(BedtimePassUntil,''), LockEscapeCount FROM ViolationState WHERE Id = 1";
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return;
                string canonical = ViolationStateCanonical(
                    reader.GetInt32(0), reader.GetInt32(1),
                    reader.GetString(2).Length == 0 ? null : reader.GetString(2),
                    reader.GetInt32(3) == 1, reader.GetInt32(4), reader.GetInt32(5) == 1,
                    reader.GetString(6).Length == 0 ? null : reader.GetString(6),
                    reader.GetString(7).Length == 0 ? null : reader.GetString(7),
                    reader.GetString(8).Length == 0 ? null : reader.GetString(8),
                    reader.GetInt32(9));
                reader.Close();
                string sig = Security.IntegrityGuard.Sign(canonical);
                var update = conn.CreateCommand();
                update.CommandText = "UPDATE ViolationState SET StateSignature = $sig WHERE Id = 1";
                update.Parameters.AddWithValue("$sig", sig);
                update.ExecuteNonQuery();
            }
            catch { }
        }

        /// <summary>Read the signed lock-escape counter. Invalid/absent signature => tampering, returns 3 (max tier).</summary>
        public static int GetLockEscapeCount()
        {
            try
            {
                using var conn = Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT WarningCount, OneHourRestrictionCount, COALESCE(RestrictedUntil,''), LongRestrictionActive,
                    PendingTimeoutHours, SchoolWasActive, COALESCE(PornRestrictedUntil,''), COALESCE(GameBanUntil,''),
                    COALESCE(BedtimePassUntil,''), LockEscapeCount, COALESCE(StateSignature,'')
                    FROM ViolationState WHERE Id = 1";
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return 0;
                int count = reader.GetInt32(9);
                string sig = reader.GetString(10);
                string canonical = ViolationStateCanonical(
                    reader.GetInt32(0), reader.GetInt32(1),
                    reader.GetString(2).Length == 0 ? null : reader.GetString(2),
                    reader.GetInt32(3) == 1, reader.GetInt32(4), reader.GetInt32(5) == 1,
                    reader.GetString(6).Length == 0 ? null : reader.GetString(6),
                    reader.GetString(7).Length == 0 ? null : reader.GetString(7),
                    reader.GetString(8).Length == 0 ? null : reader.GetString(8),
                    count);
                if (Security.IntegrityGuard.Verify(canonical, sig)) return count;
            }
            catch { }
            return 3; // unsigned or forged count: treat as worst case
        }

        public static void SaveLockEscapeCount(int count)
        {
            using var conn = Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE ViolationState SET LockEscapeCount = $c WHERE Id = 1";
            cmd.Parameters.AddWithValue("$c", count);
            cmd.ExecuteNonQuery();
            // Re-sign the WHOLE row (same canonical GetState/GetLockEscapeCount verify).
            SignViolationStateRow();
        }
    }
}
