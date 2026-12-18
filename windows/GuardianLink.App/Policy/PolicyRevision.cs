using System;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Policy
{
    /// <summary>
    /// A single monotonically increasing revision number for the enforced policy.
    ///
    /// Purpose (the missing piece behind "the change looked applied but never was"):
    /// Every parent-visible change to an enforced rule bumps this. The value is persisted with the
    /// policy itself, reported by the enforcement host in /rules and in every command
    /// acknowledgement, so a parent interface can tell whether the computer it is talking to has
    /// actually caught up - and whether the answer it just received reflects the change it asked
    /// for, rather than a stale cached rule that came back later.
    ///
    /// This is intentionally a plain counter, not a full policy document: the policy stays where it
    /// already lives (the local SQLite store plus the hosts file) and the revision is the version of
    /// that state. Old revisions can never be replayed over a newer one because every mutation must
    /// go through a compare-free "bump and apply" path that publishes the new number only after the
    /// enforcement layer accepted the change.
    /// </summary>
    public static class PolicyRevision
    {
        private const string SettingKey = "PolicyRevision";
        private const int FirstRevision = 1;

        private static readonly object Sync = new();
        private static int _current = -1;

        /// <summary>The revision currently loaded and enforced by this process.</summary>
        public static int Current
        {
            get
            {
                lock (Sync)
                {
                    if (_current < 0) _current = ReadStored();
                    return _current;
                }
            }
        }

        /// <summary>
        /// Records that an enforced rule changed and returns the new revision. Callers must bump
        /// only after the change has actually been applied - a revision that outran enforcement is
        /// exactly the stale-acknowledgement bug this counter exists to prevent.
        /// </summary>
        public static int Bump()
        {
            int next;
            lock (Sync)
            {
                if (_current < 0) _current = ReadStored();
                next = _current + 1;
                _current = next;
                Database.SetSetting(SettingKey, next.ToString());
            }

            try { ActivityLogger.Log("PolicyChange", $"Policy revision {next} published"); } catch { }
            return next;
        }

        /// <summary>Test seam: forget the cached value so the stored revision is re-read.</summary>
        internal static void ResetCacheForTesting()
        {
            lock (Sync) _current = -1;
        }

        private static int ReadStored()
        {
            try
            {
                var raw = Database.GetSetting(SettingKey);
                if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out int stored) && stored > 0)
                    return stored;
            }
            catch { }
            return FirstRevision;
        }
    }
}
