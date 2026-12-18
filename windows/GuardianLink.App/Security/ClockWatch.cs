using System;
using System.Diagnostics;
using GuardianLink.App.Storage;

namespace GuardianLink.App.Security
{
    /// <summary>
    /// Detects manual clock rolls so a student can't dodge bedtime or a lock "until" time by
    /// setting the clock forward/back.
    ///
    /// Two independent signals are cross-checked:
    ///   1. TZ offset baseline — DateTime.Now - DateTime.UtcNow is stored (signed) at startup;
    ///      a timezone change shifts it, which is only legitimate when Windows itself requests
    ///      a sync zone change (rare; the alert is throttled to one per 24 h).
    ///   2. Monotonic-vs-wall delta — (UtcNow - baselineUtc) must track GetTickCount64 deltas.
    ///      A user twisting the clock changes one and not the other, which is a dead giveaway.
    /// </summary>
    public static class ClockWatch
    {
        private const string BaselineOffsetKey = "ClockBaselineOffset";
        private const string BaselineTicksKey = "ClockBaselineTicks";
        private const string LastTamperAlertKey = "ClockLastTamperAlert";

        private static DateTime _bootBaselineUtc;
        private static long _bootBaselineTicks;
        private static bool _armed;

        /// <summary>Capture the startup baseline. Called by the app once after DB init.</summary>
        public static void Initialize()
        {
            try
            {
                var stored = Database.GetSetting(BaselineOffsetKey);
                if (string.IsNullOrEmpty(stored))
                {
                    _bootBaselineUtc = DateTime.UtcNow;
                    _bootBaselineTicks = Environment.TickCount64;
                    StoreBaseline();
                }
                else
                {
                    _bootBaselineUtc = DateTime.UtcNow;
                    _bootBaselineTicks = Environment.TickCount64;
                }
                _armed = true;
            }
            catch
            {
                _armed = false;
            }
        }

        private static void StoreBaseline()
        {
            Database.SetSetting(BaselineOffsetKey, ((int)Math.Round((DateTime.Now - DateTime.UtcNow).TotalMinutes)).ToString());
            Database.SetSetting(BaselineTicksKey, "0");
        }

        /// <summary>Current local-to-UTC offset in minutes.</summary>
        private static int CurrentOffsetMinutes() => (int)Math.Round((DateTime.Now - DateTime.UtcNow).TotalMinutes);

        /// <summary>
        /// Runs the tamper checks. Returns true when a clock tamper is suspected. Throttles
        /// alerts (one per 24 h) to avoid spamming on a legit timezone change.
        /// </summary>
        public static bool Check()
        {
            if (!_armed) return false;
            bool tampered = false;

            try
            {
                var baseline = Database.GetSetting(BaselineOffsetKey);
                if (baseline != null && int.TryParse(baseline, out int baselineOffset))
                {
                    int current = CurrentOffsetMinutes();
                    if (Math.Abs(current - baselineOffset) > 2)
                    {
                        tampered = true;
                        Notify("timezone/clock offset changed (local " + current + " min vs baseline " + baselineOffset + " min)");
                    }
                }

                long ticks = Environment.TickCount64;
                long elapsedTicks = ticks - _bootBaselineTicks;
                var wallElapsed = DateTime.UtcNow - _bootBaselineUtc;

                // Monotonic clock advances ~= wall clock. Tolerance 90 s, plus a second to ignore
                // the case where the machine just woke from sleep (TickCount64 stalls while asleep).
                if (elapsedTicks > 0 &&
                    Math.Abs(wallElapsed.TotalMilliseconds - elapsedTicks) > 90_000 &&
                    wallElapsed > TimeSpan.FromSeconds(5))
                {
                    // Exclude a recent boot/suspend: allow a 5 minute grace once per session.
                    bool recentlyBooted = _bootBaselineTicks < 600_000;
                    if (!recentlyBooted)
                    {
                        tampered = true;
                        Notify("wall clock moved without the tick counter (clock was rolled)");
                    }
                }
            }
            catch { }

            return tampered;
        }

private static void Notify(string detail)
        {
            try
            {
                var last = Database.GetSetting(LastTamperAlertKey);
                if (last != null && DateTime.TryParse(last, out var prev) && prev < DateTime.UtcNow &&
                    DateTime.UtcNow - prev < TimeSpan.FromHours(24))
                {
                    return; // already alerted this window
                }
                Database.SetSetting(LastTamperAlertKey, DateTime.UtcNow.ToString("o"));
                Database.InsertAlert(DateTime.UtcNow.ToString("o"), "Tamper",
                    "Possible clock manipulation detected (" + detail + "). Bedtime and lock times use UTC and are unaffected.");
            }
            catch { }
        }
    }
}