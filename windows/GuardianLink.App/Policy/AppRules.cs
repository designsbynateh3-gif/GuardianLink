using System.Collections.Generic;
using System.Linq;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Policy
{
    public enum AppCategory { Game, Video, Social, Browser, Education, Other }

    public class AppRule
    {
        public int Id { get; set; }
        public string ProcessName { get; set; } = "";
        public string FriendlyName { get; set; } = "";
        public AppCategory Category { get; set; } = AppCategory.Other;
        public bool RestrictedDuringSchedules { get; set; } = true;
        public bool AlwaysBlocked { get; set; } = false;
    }

    public static class AppRuleRepository
    {
        private static readonly string[] RobloxProcesses = new[]
        {
            "RobloxPlayerBeta.exe",
            "RobloxStudioBeta.exe",
            "RobloxStudioLauncher.exe",
            "RobloxStudio.exe",
            "RobloxVersion.exe",
            "RobloxProxy.exe",
            "RobloxRecorder.exe",
            "RobloxLocale.exe",
            "RobloxPlayerLauncher.exe",
            "RobloxStudioProtocolHandler.exe",
        };

        private static readonly string[] RobloxDomains = new[]
        {
            "roblox.com",
            "www.roblox.com",
            "api.roblox.com",
            "assetdelivery.roblox.com",
            "auth.roblox.com",
            "avatar.roblox.com",
            "catalog.roblox.com",
            "chat.roblox.com",
            "create.roblox.com",
            "data.roblox.com",
            "develop.roblox.com",
            "economy.roblox.com",
            "friends.roblox.com",
            "gameinternals.roblox.com",
            "groups.roblox.com",
            "inventory.roblox.com",
            "launch.roblox.com",
            "locale.roblox.com",
            "logging.roblox.com",
            "marketplace.roblox.com",
            "messaging.roblox.com",
            "personal.roblox.com",
            "presence.roblox.com",
            "publish.roblox.com",
            "search.roblox.com",
            "sitemaps.roblox.com",
            "thumbnails.roblox.com",
            "trades.roblox.com",
            "users.roblox.com",
            "www.roblox.com",
            "voice.roblox.com",
            "roblox.org",
            "roblox-api.com",
            "rbxcdn.com",
            "robloxdownloader.com",
            "robloxstudiosetup.com",
            "robloxplayer.exe",
            "roblox.com",
        };

        private static readonly Dictionary<string, (string Friendly, AppCategory Cat)> KnownApps = new(System.StringComparer.OrdinalIgnoreCase)
        {
            { "Minecraft.Windows.exe", ("Minecraft", AppCategory.Game) },
            { "javaw.exe", ("Minecraft (Java)", AppCategory.Game) },
            { "FortniteClient-Win64-Shipping.exe", ("Fortnite", AppCategory.Game) },
            { "steam.exe", ("Steam", AppCategory.Game) },
            { "EpicGamesLauncher.exe", ("Epic Games", AppCategory.Game) },
            { "Discord.exe", ("Discord", AppCategory.Social) },
            { "vlc.exe", ("VLC", AppCategory.Video) },
            { "Netflix.exe", ("Netflix", AppCategory.Video) },
            { "chrome.exe", ("Chrome", AppCategory.Browser) },
            { "msedge.exe", ("Edge", AppCategory.Browser) },
            { "firefox.exe", ("Firefox", AppCategory.Browser) },
            { "WINWORD.EXE", ("Microsoft Word", AppCategory.Education) },
            { "EXCEL.EXE", ("Microsoft Excel", AppCategory.Education) },
        };

        public static void SeedDefaults()
        {
            using var conn = Database.Open();

            foreach (var proc in RobloxProcesses)
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR IGNORE INTO AppRules (ProcessName, FriendlyName, Category, RestrictedDuringSchedules, AlwaysBlocked)
                    VALUES ($p, $f, $c, 1, 1)";
                cmd.Parameters.AddWithValue("$p", proc);
                cmd.Parameters.AddWithValue("$f", "Roblox");
                cmd.Parameters.AddWithValue("$c", AppCategory.Game.ToString());
                cmd.ExecuteNonQuery();
            }

            foreach (var kv in KnownApps)
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT OR IGNORE INTO AppRules (ProcessName, FriendlyName, Category, RestrictedDuringSchedules, AlwaysBlocked)
                    VALUES ($p, $f, $c, $r, 0)";
                cmd.Parameters.AddWithValue("$p", kv.Key);
                cmd.Parameters.AddWithValue("$f", kv.Value.Friendly);
                cmd.Parameters.AddWithValue("$c", kv.Value.Cat.ToString());
                cmd.Parameters.AddWithValue("$r", (kv.Value.Cat is AppCategory.Browser or AppCategory.Education) ? 0 : 1);
                cmd.ExecuteNonQuery();
            }

            foreach (var domain in RobloxDomains)
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT OR IGNORE INTO BlockedSites (Domain, AlwaysBlocked) VALUES ($d, 1)";
                cmd.Parameters.AddWithValue("$d", domain.ToLowerInvariant());
                cmd.ExecuteNonQuery();
            }
        }

        public static List<AppRule> GetAll()
        {
            var list = new List<AppRule>();
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, ProcessName, FriendlyName, Category, RestrictedDuringSchedules, AlwaysBlocked FROM AppRules";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new AppRule
                {
                    Id = reader.GetInt32(0),
                    ProcessName = reader.GetString(1),
                    FriendlyName = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Category = System.Enum.Parse<AppCategory>(reader.GetString(3)),
                    RestrictedDuringSchedules = reader.GetInt32(4) == 1,
                    AlwaysBlocked = reader.GetInt32(5) == 1
                });
            }
            return list;
        }

        public static void SetRestricted(string processName, bool restricted)
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AppRules SET RestrictedDuringSchedules = $r WHERE ProcessName = $p";
            cmd.Parameters.AddWithValue("$r", restricted ? 1 : 0);
            cmd.Parameters.AddWithValue("$p", processName);
            cmd.ExecuteNonQuery();
        }

        /// <summary>Hard-block (AlwaysBlocked) one process from /command set_app_blocked.</summary>
        public static void SetAlwaysBlocked(string processName, bool alwaysBlocked)
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = @"INSERT INTO AppRules (ProcessName, FriendlyName, Category, RestrictedDuringSchedules, AlwaysBlocked)
                VALUES ($p, $p, 'Game', 1, $a)
                ON CONFLICT(ProcessName) DO UPDATE SET AlwaysBlocked = $a";
            cmd.Parameters.AddWithValue("$p", processName.Trim());
            cmd.Parameters.AddWithValue("$a", alwaysBlocked ? 1 : 0);
            cmd.ExecuteNonQuery();
            // Re-assert immediately so the block takes effect without waiting for the next tick.
            if (alwaysBlocked)
            {
                foreach (var proc in System.Diagnostics.Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(processName.Trim())))
                {
                    try { proc.Kill(); } catch { }
                }
            }
        }

        public static void Add(string processName, string friendlyName, AppCategory category, bool restricted)
        {
            using var conn = Database.Open();
            var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO AppRules (ProcessName, FriendlyName, Category, RestrictedDuringSchedules, AlwaysBlocked)
                VALUES ($p, $f, $c, $r, 0)
                ON CONFLICT(ProcessName) DO UPDATE SET FriendlyName=$f, Category=$c, RestrictedDuringSchedules=$r";
            cmd.Parameters.AddWithValue("$p", processName);
            cmd.Parameters.AddWithValue("$f", friendlyName);
            cmd.Parameters.AddWithValue("$c", category.ToString());
            cmd.Parameters.AddWithValue("$r", restricted ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        public static List<string> GetRobloxDomains() => RobloxDomains.ToList();
    }
}
