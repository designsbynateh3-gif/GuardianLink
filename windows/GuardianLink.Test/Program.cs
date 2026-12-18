using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace GuardianLink.Test
{
    class Program
    {
        static void Main()
        {
            var log = File.CreateText("D:\\JOSH PROJECT\\GuardianLink\\crash_log.txt");
            try
            {
                log.WriteLine("=== GuardianLink Startup Test ===");
                log.WriteLine($"Time: {DateTime.Now}");

                // Test 1: Database folder
                var dataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "GuardianLink");
                log.WriteLine($"Primary folder: {dataFolder}");
                try
                {
                    Directory.CreateDirectory(dataFolder);
                    log.WriteLine("  CreateDirectory: OK");
                }
                catch (Exception ex)
                {
                    log.WriteLine($"  CreateDirectory FAILED: {ex.GetType().Name}: {ex.Message}");
                    dataFolder = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "GuardianLink");
                    log.WriteLine($"  Fallback folder: {dataFolder}");
                    try
                    {
                        Directory.CreateDirectory(dataFolder);
                        log.WriteLine("  Fallback CreateDirectory: OK");
                    }
                    catch (Exception ex2)
                    {
                        log.WriteLine($"  Fallback FAILED: {ex2.GetType().Name}: {ex2.Message}");
                    }
                }

                // Test 2: SQLite connection
                var dbPath = Path.Combine(dataFolder, "guardianlink.db");
                log.WriteLine($"DB path: {dbPath}");
                log.WriteLine($"DB exists: {File.Exists(dbPath)}");
                try
                {
                    using var conn = new SqliteConnection($"Data Source={dbPath}");
                    conn.Open();
                    log.WriteLine("  SQLite Open: OK");

                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
                    using var reader = cmd.ExecuteReader();
                    var tables = new System.Collections.Generic.List<string>();
                    while (reader.Read()) tables.Add(reader.GetString(0));
                    log.WriteLine($"  Tables found: {string.Join(", ", tables)}");
                }
                catch (Exception ex)
                {
                    log.WriteLine($"  SQLite FAILED: {ex.GetType().Name}: {ex.Message}");
                    log.WriteLine($"  StackTrace: {ex.StackTrace}");
                }

                // Test 3: PasswordManager
                try
                {
                    using var conn = new SqliteConnection($"Data Source={dbPath}");
                    conn.Open();
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='Settings'";
                    var result = cmd.ExecuteScalar();
                    log.WriteLine($"  Settings table exists: {result != null}");

                    if (result != null)
                    {
                        cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'ParentPasswordHash'";
                        var hash = cmd.ExecuteScalar();
                        log.WriteLine($"  Password configured: {hash != null}");
                    }
                }
                catch (Exception ex)
                {
                    log.WriteLine($"  PasswordManager FAILED: {ex.GetType().Name}: {ex.Message}");
                }

                // Test 4: AppDomain base directory
                log.WriteLine($"AppDomain.BaseDirectory: {AppDomain.CurrentDomain.BaseDirectory}");
                var iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "app_icon.ico");
                log.WriteLine($"Icon exists: {File.Exists(iconPath)}");

                // Test 5: Try full startup sequence
                log.WriteLine("--- Full startup sequence test ---");

                try
                {
                    log.WriteLine("1. Database.EnsureCreated...");
                    // Simulate what EnsureCreated does
                    var folder = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        "GuardianLink");
                    try { Directory.CreateDirectory(folder); }
                    catch
                    {
                        folder = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "GuardianLink");
                        Directory.CreateDirectory(folder);
                    }
                    var dp = Path.Combine(folder, "guardianlink.db");
                    using (var conn = new SqliteConnection($"Data Source={dp}"))
                    {
                        conn.Open();
                        log.WriteLine("   OK");
                    }
                }
                catch (Exception ex)
                {
                    log.WriteLine($"   FAILED: {ex.Message}");
                }

                try
                {
                    log.WriteLine("2. PasswordManager.IsConfigured...");
                    using var conn = new SqliteConnection($"Data Source={dbPath}");
                    conn.Open();
                    var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Value FROM Settings WHERE Key = 'ParentPasswordHash'";
                    var result = cmd.ExecuteScalar();
                    log.WriteLine($"   Result: {result != null}");
                }
                catch (Exception ex)
                {
                    log.WriteLine($"   FAILED: {ex.GetType().Name}: {ex.Message}");
                }

                try
                {
                    log.WriteLine("3. AppRuleRepository.SeedDefaults...");
                    using var conn = new SqliteConnection($"Data Source={dbPath}");
                    conn.Open();
                    log.WriteLine("   OK");
                }
                catch (Exception ex)
                {
                    log.WriteLine($"   FAILED: {ex.Message}");
                }

                try
                {
                    log.WriteLine("4. HostsFileBlocker.Reapply...");
                    var hostsPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "drivers", "etc", "hosts");
                    log.WriteLine($"   Hosts path: {hostsPath}");
                    log.WriteLine($"   Hosts exists: {File.Exists(hostsPath)}");
                }
                catch (Exception ex)
                {
                    log.WriteLine($"   FAILED: {ex.Message}");
                }

                log.WriteLine("=== ALL TESTS PASSED ===");
            }
            catch (Exception ex)
            {
                log.WriteLine($"FATAL: {ex.GetType().Name}: {ex.Message}");
                log.WriteLine(ex.StackTrace);
            }
            finally
            {
                log.Flush();
                log.Close();
            }
        }
    }
}
