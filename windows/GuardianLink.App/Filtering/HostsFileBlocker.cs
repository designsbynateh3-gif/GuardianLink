using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using GuardianLink.App.Policy;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Filtering
{
    /// <summary>
    /// Blocks whole domains by redirecting them to 127.0.0.1 in the Windows hosts file.
    ///
    /// HONEST LIMITATION (documented, not hidden): this blocks a domain entirely - it cannot
    /// block a single URL path like "youtube.com/watch?v=X" while allowing the rest of the
    /// site, because that would require inspecting encrypted HTTPS traffic, which this app
    /// does not do. "Block YouTube" means all of youtube.com is blocked, not specific videos.
    /// That's the real, achievable behavior - not the URL-path-blocking that was originally
    /// asked for, which isn't honestly implementable at this layer.
    ///
    /// RELIABILITY CONTRACT (why the "Remove Website Block" button used to lie):
    /// The old implementation deleted the database row first and then rewrote the hosts file in a
    /// best-effort call that swallowed every failure. If the rewrite failed (no administrator
    /// rights, the file locked by antivirus, a non-canonical hosts file) the parent list no longer
    /// showed the domain while the machine kept blocking it - the UI showed success for a change
    /// that never happened. Every mutation here is now:
    ///   1. validated (a typo can never wipe the list or inject a hosts line),
    ///   2. applied to the file,
    ///   3. re-read and verified against the intended state,
    ///   4. rolled back in the database if the file could not be made to match,
    /// and the caller gets a real error message when any step fails.
    /// </summary>
    public static class HostsFileBlocker
    {
        /// <summary>
        /// Test seam: unit tests point this at a temp file so they never touch the real system
        /// hosts file. Null means "use the real one".
        /// </summary>
        internal static string? HostsPathOverride { get; set; }

        private static string DefaultHostsPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "drivers", "etc", "hosts");

        public static string HostsPath => HostsPathOverride ?? DefaultHostsPath;

        private const string MarkerStart = "# --- GuardianLink Managed Block List (do not edit below) ---";
        private const string MarkerEnd = "# --- End GuardianLink Managed Block List ---";

        private const string InvalidDomainMessage =
            "That is not a valid website address. Enter a domain such as example.com.";

        /// <summary>
        /// A host label (RFC 1123 style): letters/digits/hyphens, dot-separated, at least one dot.
        /// Deliberately strict - it also makes hosts-file line injection impossible.
        /// </summary>
        private static readonly Regex DomainPattern = new(
            @"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)+$",
            RegexOptions.Compiled);

        // ─────────────────────────────────────────────────────────────────────────────────────
        // Applying the list
        // ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Applies the persisted + ephemeral block list. Throws on failure.</summary>
        public static void ApplyBlockList(IEnumerable<string> domains, IEnumerable<string>? mediaDomains = null,
            IEnumerable<string>? categoryDomains = null)
        {
            var desired = BuildEntries(domains, mediaDomains, categoryDomains);
            var lines = File.Exists(HostsPath) ? File.ReadAllLines(HostsPath).ToList() : new List<string>();

            // Drop EVERY managed region, not just the first: a hosts file that ever ended up with
            // two regions (an interrupted write, a start marker without its end marker) used to keep
            // the second copy of every stale block forever, so "unblock" silently did nothing.
            StripManagedRegions(lines);

            if (desired.Count > 0)
            {
                if (lines.Count > 0 && lines[^1].Length > 0) lines.Add(string.Empty);
                lines.Add(MarkerStart);
                lines.AddRange(desired);
                lines.Add(MarkerEnd);
            }

            WriteHosts(lines);
            VerifyApplied(desired);
        }

        /// <summary>
        /// Rebuilds the managed block region from the persisted list plus the live bedtime media
        /// layer. Returns false (and reports why) instead of pretending the change was applied.
        /// </summary>
        public static bool Reapply(out string? error)
        {
            try
            {
                ApplyBlockList(GetBlockedDomains(), VideoHosts.ActiveBlockDomains(),
                    ContentCategories.ActiveBlockDomains());
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                ActivityLogger.Log("MonitoringGap", $"Could not update the hosts file: {ex.Message}");
                return false;
            }
        }

        /// <summary>Best-effort reapply for background paths (schedule ticks, startup).</summary>
        public static bool Reapply() => Reapply(out _);

        /// <summary>Removes every GuardianLink-managed block line. Returns false on failure.</summary>
        public static bool ClearBlockList(out string? error)
        {
            try
            {
                if (!File.Exists(HostsPath)) { error = null; return true; }
                var lines = File.ReadAllLines(HostsPath).ToList();
                int before = lines.Count;
                StripManagedRegions(lines);
                if (lines.Count != before)
                {
                    WriteHosts(lines);
                    VerifyApplied(new List<string>());
                }
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                ActivityLogger.Log("MonitoringGap", $"Could not clear the hosts file block list: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Turns the requested domains into the exact hosts lines the managed region must contain.
        /// Entries are normalized (scheme/path/port/trailing dot/leading "www." stripped) and the
        /// region is written in a stable sorted order so verification can compare it exactly.
        /// </summary>
        internal static List<string> BuildEntries(IEnumerable<string>? domains, IEnumerable<string>? mediaDomains,
            IEnumerable<string>? categoryDomains = null)
        {
            var entries = new SortedSet<string>(StringComparer.Ordinal);

            void AddOne(string? raw)
            {
                var domain = NormalizeDomain(raw);
                if (domain == null) return;
                entries.Add($"127.0.0.1 {domain}");
                entries.Add($"127.0.0.1 www.{domain}");
            }

            if (domains != null) foreach (var d in domains) AddOne(d);
            if (mediaDomains != null) foreach (var d in mediaDomains) AddOne(d);
            if (categoryDomains != null) foreach (var d in categoryDomains) AddOne(d);
            return entries.ToList();
        }

        /// <summary>
        /// Removes every managed block region from <paramref name="lines"/>, including duplicate
        /// regions, a start marker with no end marker (removed to end of file) and orphaned end
        /// markers. Only GuardianLink's own marker lines are ever touched.
        /// </summary>
        internal static void StripManagedRegions(List<string> lines)
        {
            int i = 0;
            while (i < lines.Count)
            {
                if (lines[i].Trim() == MarkerStart)
                {
                    int end = i + 1;
                    while (end < lines.Count && lines[end].Trim() != MarkerEnd) end++;
                    int count = end < lines.Count ? end - i + 1 : lines.Count - i;
                    lines.RemoveRange(i, count);
                    continue; // a second region may now sit at the same index
                }
                i++;
            }

            lines.RemoveAll(l => l.Trim() == MarkerEnd);
        }

        private static void WriteHosts(List<string> lines)
        {
            try
            {
                var dir = Path.GetDirectoryName(HostsPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllLines(HostsPath, lines);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException(
                    "GuardianLink could not write the Windows hosts file (access denied). " +
                    "Changing website blocking requires administrator rights.", ex);
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or System.Security.SecurityException)
            {
                throw new InvalidOperationException(
                    $"GuardianLink could not write the Windows hosts file: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Re-reads the file and confirms the managed region matches the intended entry set
        /// exactly. A write can "succeed" and still be reverted by another agent (antivirus,
        /// Group Policy, a second GuardianLink copy), so this is the only proof of application.
        /// </summary>
        private static void VerifyApplied(List<string> desired)
        {
            var lines = File.ReadAllLines(HostsPath);
            var actual = new List<string>();
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim() != MarkerStart) continue;
                int end = i + 1;
                while (end < lines.Length && lines[end].Trim() != MarkerEnd) end++;
                for (int j = i + 1; j < end && j < lines.Length; j++) actual.Add(lines[j].Trim());
                i = end;
            }

            var expected = new SortedSet<string>(desired, StringComparer.Ordinal);
            var found = new SortedSet<string>(actual, StringComparer.Ordinal);
            if (expected.SetEquals(found)) return;

            var missing = expected.Except(found).ToList();
            var extra = found.Except(expected).ToList();
            throw new InvalidOperationException(
                "The website block list did not apply - the Windows hosts file was changed by something else " +
                $"(missing: {(missing.Count == 0 ? "none" : string.Join(", ", missing.Take(5)))}, " +
                $"unexpected: {(extra.Count == 0 ? "none" : string.Join(", ", extra.Take(5)))}).");
        }

        private static void FlushDnsCache()
        {
            // Never run the real ipconfig flush while pointed at a test file.
            if (HostsPathOverride != null) return;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("ipconfig", "/flushdns")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p != null && !p.WaitForExit(5000))
                {
                    try { p.Kill(); } catch { }
                }
            }
            catch { /* DNS flushing is a courtesy; the block itself is already written */ }
        }

        // ─────────────────────────────────────────────────────────────────────────────────────
        // Persisted block list management
        // ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Adds a domain to the persisted block list and applies it. Returns false with a reason
        /// when the domain is invalid or the hosts file could not be made to match.
        /// </summary>
        public static bool AddDomain(string domain) => AddDomain(domain, out _);

        public static bool AddDomain(string domain, out string? error)
        {
            var normalized = NormalizeDomain(domain);
            if (normalized == null)
            {
                error = InvalidDomainMessage;
                return false;
            }

            bool alreadyPresent;
            try
            {
                using var conn = Database.Open();
                using (var check = conn.CreateCommand())
                {
                    check.CommandText = "SELECT COUNT(*) FROM BlockedSites WHERE Domain = $d";
                    check.Parameters.AddWithValue("$d", normalized);
                    alreadyPresent = Convert.ToInt64(check.ExecuteScalar()) > 0;
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "INSERT OR IGNORE INTO BlockedSites (Domain, AlwaysBlocked) VALUES ($d, 1)";
                    cmd.Parameters.AddWithValue("$d", normalized);
                    cmd.ExecuteNonQuery();
                }

                // A deliberate parent block also clears any earlier "parent unblocked this" note,
                // so the auto-learn safety net may still protect the domain again later.
                using (var clear = conn.CreateCommand())
                {
                    clear.CommandText = "DELETE FROM UnblockedSites WHERE Domain = $d";
                    clear.Parameters.AddWithValue("$d", normalized);
                    clear.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                error = $"GuardianLink could not save the website block: {ex.Message}";
                return false;
            }

            if (!Reapply(out var applyError))
            {
                // Roll back so the stored policy always matches what is actually enforced.
                if (!alreadyPresent)
                {
                    try
                    {
                        using var conn = Database.Open();
                        using var undo = conn.CreateCommand();
                        undo.CommandText = "DELETE FROM BlockedSites WHERE Domain = $d";
                        undo.Parameters.AddWithValue("$d", normalized);
                        undo.ExecuteNonQuery();
                    }
                    catch { }
                }
                error = applyError ?? "GuardianLink could not apply the website block.";
                return false;
            }

            FlushDnsCache();
            PolicyRevision.Bump();
            error = null;
            return true;
        }

        /// <summary>
        /// Removes a domain (and its legacy "www." row) from the persisted block list and applies
        /// the change. Reports a real reason when the removal cannot be enforced.
        /// </summary>
        public static bool RemoveDomain(string domain) => RemoveDomain(domain, out _);

        public static bool RemoveDomain(string domain, out string? error)
        {
            var normalized = NormalizeDomain(domain);
            if (normalized == null)
            {
                error = InvalidDomainMessage;
                return false;
            }

            // A domain enforced by a parent-controlled website category is not a standalone row
            // either: removing it would only be re-applied on the next hosts rebuild, so explain
            // how to really allow it instead of reporting a removal that will not hold.
            if (ContentCategories.IsBlockedByCategory(normalized, out var blockedCategory))
            {
                error = $"That site is blocked by the {blockedCategory} website category. " +
                        "Turn that category off (Rules screen on the parent phone, or Website categories " +
                        "in Settings) to allow it.";
                return false;
            }

            // A domain currently blocked by the bedtime media layer is not a persisted row the
            // parent can remove - say so instead of reporting a success that will not hold.
            try
            {
                if (VideoHosts.ActiveBlockDomains().Any(d =>
                        string.Equals(NormalizeDomain(d), normalized, StringComparison.Ordinal)))
                {
                    error = "That site is blocked by the bedtime/media schedule, so it cannot be removed right now. " +
                            "It will unblock on its own when the schedule ends.";
                    return false;
                }
            }
            catch { }

            List<string> removedRows;
            try
            {
                removedRows = DeleteRows(normalized);
            }
            catch (Exception ex)
            {
                error = $"GuardianLink could not update the website block list: {ex.Message}";
                return false;
            }

            if (removedRows.Count == 0)
            {
                // No stored row was blocking it. If the hosts file still blocks it anyway (a stale
                // entry left by an older build), reapply pulls the region back in line with the
                // stored policy - and we check, so we never report a removal that did not happen.
                if (IsDomainApplied(normalized))
                {
                    if (!Reapply(out var strayError))
                    {
                        error = strayError ?? "GuardianLink could not update the website block list.";
                        return false;
                    }
                    if (IsDomainApplied(normalized))
                    {
                        error = "The site is still blocked in the Windows hosts file and is not part of the stored " +
                                "block list. Check that GuardianLink can write the hosts file.";
                        return false;
                    }
                }
                error = null;
                return true;
            }

            if (!Reapply(out var applyError))
            {
                // Restore exactly the rows that were deleted - never the whole list, so removing
                // one site can never disturb another block.
                try { RestoreRows(removedRows); } catch { }
                error = applyError ?? "GuardianLink could not apply the website change.";
                return false;
            }

            FlushDnsCache();
            PolicyRevision.Bump();
            error = null;
            return true;
        }

        private static List<string> DeleteRows(string baseDomain)
        {
            var rows = new List<string>();
            using var conn = Database.Open();

            using (var select = conn.CreateCommand())
            {
                select.CommandText = "SELECT Domain FROM BlockedSites WHERE Domain = $d OR Domain = $w";
                select.Parameters.AddWithValue("$d", baseDomain);
                select.Parameters.AddWithValue("$w", "www." + baseDomain);
                using var reader = select.ExecuteReader();
                while (reader.Read()) rows.Add(reader.GetString(0));
            }

            using (var delete = conn.CreateCommand())
            {
                delete.CommandText = "DELETE FROM BlockedSites WHERE Domain = $d OR Domain = $w";
                delete.Parameters.AddWithValue("$d", baseDomain);
                delete.Parameters.AddWithValue("$w", "www." + baseDomain);
                delete.ExecuteNonQuery();
            }

            // Remember the parent's decision so the adult-site auto-learn path cannot silently
            // undo it the next time the site is visited.
            using (var tombstone = conn.CreateCommand())
            {
                tombstone.CommandText =
                    "INSERT OR REPLACE INTO UnblockedSites (Domain, UnblockedAt) VALUES ($d, $t)";
                tombstone.Parameters.AddWithValue("$d", baseDomain);
                tombstone.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
                tombstone.ExecuteNonQuery();
            }

            return rows;
        }

        private static void RestoreRows(IEnumerable<string> rows)
        {
            using var conn = Database.Open();
            foreach (var row in rows)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT OR IGNORE INTO BlockedSites (Domain, AlwaysBlocked) VALUES ($d, 1)";
                cmd.Parameters.AddWithValue("$d", row);
                cmd.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// The persisted block list as the parent interface should see it: normalized to the base
        /// domain and de-duplicated, so "example.com" and a legacy "www.example.com" row never show
        /// up as two entries that behave like one.
        /// </summary>
        public static List<string> GetBlockedDomains()
        {
            var list = new List<string>();
            try
            {
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Domain FROM BlockedSites";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var normalized = NormalizeDomain(reader.GetString(0));
                    if (normalized != null && !list.Contains(normalized)) list.Add(normalized);
                }
            }
            catch { }
            return list;
        }

        /// <summary>
        /// True when a parent deliberately unblocked this domain and the adult-site auto-learn
        /// path must not silently re-add it.
        /// </summary>
        public static bool IsParentUnblocked(string? host)
        {
            var normalized = NormalizeDomain(host);
            if (normalized == null) return false;
            try
            {
                // Match the domain and any subdomain of it (e.g. a hit on "porn.example.com"
                // against a parent unblock of "example.com").
                using var conn = Database.Open();
                var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Domain FROM UnblockedSites";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var blocked = reader.GetString(0);
                    if (normalized == blocked || normalized.EndsWith("." + blocked, StringComparison.Ordinal))
                        return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Normalizes user input to the base domain that this component stores and blocks:
        /// lowercase, no scheme, no path/query/port, no trailing dot, no leading "www.".
        /// Returns null when the input is not a usable domain.
        /// </summary>
        public static string? NormalizeDomain(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var value = raw.Trim().ToLowerInvariant();

            int scheme = value.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0) value = value.Substring(scheme + 3);

            foreach (var separator in new[] { '/', '?', '#' })
            {
                int idx = value.IndexOf(separator);
                if (idx >= 0) value = value.Substring(0, idx);
            }

            int port = value.IndexOf(':');
            if (port >= 0) value = value.Substring(0, port);

            value = value.Trim().Trim('.');
            if (value.StartsWith("www.", StringComparison.Ordinal)) value = value.Substring(4);
            if (value.Length == 0 || value.Length > 253) return null;
            if (!DomainPattern.IsMatch(value)) return null;
            return value;
        }

        // ─────────────────────────────────────────────────────────────────────────────────────
        // Diagnostics
        // ─────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The hosts-file entries GuardianLink currently has applied. Used by the diagnostics view
        /// to prove that a stored block is actually being enforced.
        /// </summary>
        public static List<string> GetAppliedHostsEntries()
        {
            var applied = new List<string>();
            try
            {
                if (!File.Exists(HostsPath)) return applied;
                var lines = File.ReadAllLines(HostsPath);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].Trim() != MarkerStart) continue;
                    for (int j = i + 1; j < lines.Length && lines[j].Trim() != MarkerEnd; j++)
                    {
                        var parts = lines[j].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length != 2) continue;
                        // Reported per domain, not per hosts line, so a parent sees one entry per
                        // blocked site (the file carries both the bare and the www. host).
                        var host = parts[1];
                        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host.Substring(4);
                        if (!applied.Contains(host)) applied.Add(host);
                    }
                }
            }
            catch { }
            return applied;
        }

        /// <summary>
        /// True when the stored policy blocks this host: a manual block-list entry, an auto-learned
        /// adult domain, an active website category, or the live bedtime media layer. Used to spot a
        /// visit attempt for a blocked site in browser history (the page itself cannot load, but the
        /// attempt is still worth reporting to the parent).
        /// </summary>
        public static bool IsPolicyBlocked(string? host)
        {
            var normalized = NormalizeDomain(host);
            if (normalized == null) return false;

            if (ContentCategories.IsBlockedByCategory(normalized, out _)) return true;

            bool Matches(IEnumerable<string> list) => list.Any(d =>
            {
                var candidate = NormalizeDomain(d);
                return candidate != null &&
                       (normalized == candidate || normalized.EndsWith("." + candidate, StringComparison.Ordinal));
            });

            try { if (Matches(GetBlockedDomains())) return true; } catch { }
            try { if (Matches(VideoHosts.ActiveBlockDomains())) return true; } catch { }
            return false;
        }

        /// <summary>
        /// True when a stored block for <paramref name="domain"/> is really present in the hosts
        /// file right now. This is the check behind the "applied" acknowledgement.
        /// </summary>
        public static bool IsDomainApplied(string? domain)
        {
            var normalized = NormalizeDomain(domain);
            if (normalized == null) return false;
            var applied = GetAppliedHostsEntries();
            return applied.Any(d =>
                string.Equals(d, normalized, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d, "www." + normalized, StringComparison.OrdinalIgnoreCase));
        }
    }
}
